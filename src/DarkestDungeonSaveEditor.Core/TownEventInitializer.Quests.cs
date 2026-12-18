using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private readonly HashSet<uint> _generatedProgressionDungeons = [];
    private readonly HashSet<uint> _generatedRetentionDungeons = [];
    private enum QuestSource { TownEvent, BoardPlot, BoardGenerated }

    private IEnumerable<JsonObject> ReadPlotQuestDefinitions() => ReadResources("campaign/quest", NativeReferenceJsonKind.PlotQuests)
        .SelectMany(root => IdentifiedQuestRows(root["plot_quests"], "plot_quests"))
        .DistinctBy(item => Hash(Text(item, "id")));

    private void AddPlotQuests(IReadOnlyDictionary<string, JsonObject> saves, IReadOnlyList<TownEventEffect> effects,
        List<string> changes, List<string> warnings)
    {
        if (effects.Count == 0) return;
        var requested = effects.Select(effect => Hash(effect.StringData)).ToHashSet();
        var definitions = ReadPlotQuestDefinitions().Where(item => requested.Contains(Hash(Text(item, "id"))))
            .Select(item => (JsonObject)item.DeepClone()).ToArray();
        foreach (var effect in effects)
            if (!definitions.Any(item => Hash(Text(item, "id")) == Hash(effect.StringData)))
                throw new InvalidDataException($"Unresolved event quest: {effect.StringData}.");
        if (definitions.Any(quest => JsonSupport.ReadInt(quest, "trinket_retention_count") > 0))
            ReserveExistingRecoveryQuests(saves);
        // The native quest callback walks definitions, not effect rows. A
        // duplicate effect must not create a second copy or change precedence.
        foreach (var definition in definitions)
            AddPlotQuest(saves, definition, changes, warnings);
    }

    private void ReserveExistingRecoveryQuests(IReadOnlyDictionary<string, JsonObject> saves)
    {
        // Preserve the board and report when manual generation bypasses the
        // native recovery slot limit. An ordinary trinket reward is not a recovery.
        foreach (var quest in SavedObjects(Root(saves, "quest")["quests"]))
            if (SavedObjects(quest["completion_reward"]?["trinket_retention_ids"]?["items"])
                .Any(item => JsonSupport.ReadInt(item, "amount") > 0))
                _generatedRetentionDungeons.Add(Hash(Text(quest, "dungeon")));
    }

    private void AddPlotQuest(IReadOnlyDictionary<string, JsonObject> saves, JsonObject definition,
        List<string> changes, List<string> warnings, QuestSource source = QuestSource.TownEvent)
    {
        var id = Text(definition, "id");
        var board = JsonSupport.RequireObject(Root(saves, "quest"), "quests");
        if (SavedObjects(board).Any(quest => Hash(Text(quest, "id")) == Hash(id)))
        {
            var warning = EditorText.Format("TownEvent_QuestAlreadyPresent", id);
            changes.Add(warning);
            warnings.Add(warning);
            return;
        }
        // Both entry points are explicit manual edits. Natural generation
        // predicates are advisory; identity and initialization guards still apply.
        var (template, goals, progressionGoals, requestedModifiers) = ValidateQuestTemplate(definition);
        var unavailable = source == QuestSource.TownEvent ? PlotQuestUnavailableReason(saves, definition) : string.Empty;
        if (unavailable.Length > 0)
        {
            var warning = EditorText.Format("TownEvent_QuestEligibilityBypassed", id, unavailable);
            changes.Add(warning);
            warnings.Add(warning);
        }
        var quest = new JsonObject
        {
            ["id"] = id,
            ["map_name"] = Text(template, "map_name"),
            ["torch_setting"] = Text(template, "torch_setting"),
            ["raid_rules_override"] = Text(template, "raid_rules_override"),
            ["is_plot_quest"] = IsPlotQuest(template),
            ["type"] = Text(template, "type"),
            ["dungeon"] = Text(template, "dungeon"),
            ["difficulty"] = TownEventSaveEditor.RequiredInt(template, "difficulty"),
            ["length"] = TownEventSaveEditor.RequiredInt(template, "length"),
            ["counted_in_generation"] = Flag(template, "counted_in_generation", true),
            ["goal_ids"] = StringArray(goals),
            ["progression_goal_ids"] = StringArray(progressionGoals),
            ["use_default_progression_goals"] = Flag(definition, "is_town_progression_goals_enabled", true),
            ["completion_threshold"] = JsonSupport.ReadInt(template, "completion_threshold") ?? 0,
            // CreatePlotQuest (0x1405771C1) explicitly clears this flag even
            // for plots selected by the current event's generation predicate.
            ["is_from_town_event"] = false
        };
        var owned = CountOwnedTrinkets(saves);
        var rewardTemplate = source == QuestSource.BoardGenerated
            ? BoardGeneratedReward(template, owned) : template["completion_reward"]?.AsObject() ?? new JsonObject();
        var reward = BuildQuestReward(rewardTemplate, owned, isCompletion: true);
        var items = JsonSupport.RequireObject(reward, "items_definition", "items");
        foreach (var additional in AdditionalTrinketRewards(definition))
        {
            var rarity = Hash(Text(additional, "rarity"));
            var dungeon = Hash(Text(template, "dungeon"));
            var eligible = EventTrinkets.Values.Where(trinket => !trinket.Definition.HasProviderConflict &&
                (rarity == 0 || Hash(trinket.Definition.Rarity) == 0 || Hash(trinket.Definition.Rarity) == rarity) &&
                (dungeon == 0 || Hash(trinket.Dungeon) == 0 || Hash(trinket.Dungeon) == dungeon) &&
                !TrinketLimitReached(trinket.Definition, owned)).ToArray();
            if (eligible.Length == 0) continue;
            // Each row grants one draw regardless of its amount. The unfinished
            // quest is outside the native ownership count until all draws finish.
            var chosen = eligible[_random.Next(eligible.Length)].Definition;
            NativeInventoryIdentity.RequireWritable(chosen.SaveIdentityIssue);
            AddCompletionReward(items, TrinketSaveEditor.CreatePristineInstance(chosen));
        }
        var retentionCount = JsonSupport.ReadInt(definition, "trinket_retention_count") ?? 0;
        if (retentionCount < 0) throw new InvalidDataException("Negative quest trinket retention count.");
        if (retentionCount > 0)
        {
            var rewards = new JsonObject();
            foreach (var retained in OrderedRetainedTrinkets(saves).Take(retentionCount))
            {
                // Native 0x14057726C-0x140577280 copies the existing inventory
                // instance, preserving counters and other saved item state.
                rewards[NextKey(rewards)] = retained.DeepClone();
            }
            // The top-level retention list remains unchanged until settlement.
            if (rewards.Count > 0) reward["trinket_retention_ids"] = new JsonObject { ["items"] = rewards };
        }
        quest["completion_reward"] = reward;
        var thresholds = new JsonObject();
        foreach (var pair in RewardSlots(template["threshold_rewards"], "threshold_rewards"))
            thresholds[pair.Key] = BuildQuestReward(pair.Value, owned, isCompletion: false);
        quest["threshold_rewards"] = thresholds;
        if (requestedModifiers.Length > 0)
        {
            var modifiers = new Dictionary<uint, string>();
            foreach (var root in ReadMatchingResources("campaign/quest", "quest.modifiers.json"))
            foreach (var item in DefinitionRows(root, "modifiers"))
            {
                var modifier = Text(item, "id");
                modifiers[Hash(modifier)] = modifier;
            }
            var eligible = requestedModifiers.Where(value => modifiers.ContainsKey(Hash(value))).ToArray();
            if (eligible.Length > 0) quest["modifier"] = modifiers[Hash(eligible[_random.Next(eligible.Length)])];
        }
        board[NextKey(board)] = quest;
        var dungeonHash = Hash(Text(template, "dungeon"));
        if (Flag(definition, "is_progression", false)) _generatedProgressionDungeons.Add(dungeonHash);
        if (retentionCount > 0) _generatedRetentionDungeons.Add(dungeonHash);
        changes.Add(EditorText.Format("TownEvent_QuestCreated", id));
    }

    private string PlotQuestUnavailableReason(IReadOnlyDictionary<string, JsonObject> saves, JsonObject definition)
    {
        if (!Flag(definition, "is_enabled", true)) return EditorText.Get("TownEvent_QuestDisabled");
        var dungeon = Text(definition["quest"]!.AsObject(), "dungeon");
        var dungeonHash = Hash(dungeon);
        if (Flag(definition, "is_progression", false) && _generatedProgressionDungeons.Contains(dungeonHash))
            return EditorText.Format("TownEvent_QuestProgressionReserved", dungeon);
        var progression = Root(saves, "progression");
        var completed = SavedObjects(progression["completed_plot_quests_data"])
            .Select(item => unchecked((uint)TownEventSaveEditor.RequiredInt(item, "plot_quest_id"))).ToHashSet();
        var id = Hash(Text(definition, "id"));
        if (completed.Contains(id) && (!Flag(definition, "is_repeatable", false) || Flag(definition, "is_progression", false)))
            return EditorText.Get(!Flag(definition, "is_repeatable", false)
                ? "TownEvent_QuestCompletedNonRepeatable" : "TownEvent_QuestCompletedProgression");
        var dependencyId = Text(definition, "plot_quest_dependency");
        var dependency = Hash(dependencyId);
        if (dependency != 0 && !completed.Contains(dependency))
            return EditorText.Format("TownEvent_QuestDependencyIncomplete", dependencyId);
        var requiredLevel = JsonSupport.ReadInt(definition, "dungeon_level") ?? 0;
        if (requiredLevel > 0)
        {
            var dungeonState = (progression["dungeon"] as JsonObject)?.FirstOrDefault(pair => Hash(pair.Key) == Hash(dungeon)).Value as JsonObject;
            var xp = dungeonState is null ? 0 : JsonSupport.ReadInt(dungeonState, "xp") ?? 0;
            var thresholds = OpenResource("campaign/progression/progression.json")["dungeon"]?["level_threshold_table"] as JsonArray
                ?? throw new InvalidDataException("Missing dungeon level thresholds.");
            var level = thresholds.Count(value => value!.GetValue<int>() <= xp) - 1;
            if (level < requiredLevel) return EditorText.Format("TownEvent_QuestDungeonLevel", dungeon, requiredLevel, level);
        }
        var requiredHeroLevel = JsonSupport.ReadInt(definition, "highest_hero_resolve_level_dependency") ?? 0;
        if (requiredHeroLevel > 0)
        {
            // Native quest generation (0x14057661C) converts the saved roster
            // high-water XP to a level. Recomputing from living heroes can
            // incorrectly revoke a dependency after a death or dismissal.
            var highestXp = TownEventSaveEditor.RequiredInt(Root(saves, "roster"), "highest_resolve_xp");
            var highestLevel = Math.Max(0, Heroes.ResolveLevelThresholds.Count(threshold => threshold <= highestXp) - 1);
            if (highestLevel < requiredHeroLevel)
                return EditorText.Format("TownEvent_QuestHeroLevel", requiredHeroLevel, highestLevel);
        }
        var requiredRetained = JsonSupport.ReadInt(definition, "trinket_retention_count") ?? 0;
        if (requiredRetained > 0)
        {
            var retainedCount = RetainedTrinkets(saves).Count();
            if (requiredRetained > retainedCount)
                return EditorText.Format("TownEvent_QuestRetainedCount", requiredRetained, retainedCount);
            if (_generatedRetentionDungeons.Contains(dungeonHash))
                return EditorText.Format("TownEvent_QuestRecoveryReserved", dungeon);
            var rarity = Text(definition, "trinket_retention_minimum_rarity");
            var threshold = RarityRank(rarity);
            // Lower rarity indices are more valuable. The native predicate
            // requires at least one retained trinket at the minimum rarity.
            if (!RetainedTrinkets(saves).Any(item => RetainedTrinketRarity(item) <= threshold))
                return EditorText.Format("TownEvent_QuestRetainedRarity", rarity);
        }
        var infestationDependencyId = Text(definition, "infestation_sequence_element_dependency");
        var infestationDependency = Hash(infestationDependencyId);
        if (infestationDependency != 0)
        {
            var sequence = DefinitionRows(OpenResource("campaign/progression/infestation.progression.json")["infestation"], "sequence_elements")
                .Select(item => Hash(Text(item, "id"))).ToArray();
            var current = unchecked((uint)(JsonSupport.ReadInt(progression["infestation"] as JsonObject ?? new JsonObject(), "sequence_element_id") ?? 0));
            var dependencyIndex = Array.LastIndexOf(sequence, infestationDependency);
            if (dependencyIndex < 0) return EditorText.Format("TownEvent_QuestInfestationUnknown", infestationDependencyId);
            if (Array.LastIndexOf(sequence, current) <= dependencyIndex)
                return EditorText.Format("TownEvent_QuestInfestationProgress", infestationDependencyId);
        }
        if (definition["estate_inventory_dependency"] is JsonObject inventory && !Flag(inventory, "consume_on_attempt", false))
        {
            var requirements = RewardItems(inventory).ToArray();
            var required = InventoryAmounts(requirements);
            var available = InventoryAmounts(SavedObjects(Root(saves, "estate")["estate_items"]?["items"]));
            foreach (var pair in required)
            {
                var amount = available.GetValueOrDefault(pair.Key);
                if (amount >= pair.Value) continue;
                var item = requirements.First(item =>
                    JsonSupport.ReadInt(item, "amount") > 0 &&
                    NativeInventoryIdentity.HashSavedField(Text(item, "type")) == pair.Key.Type &&
                    NativeInventoryIdentity.HashSavedField(Text(item, "id")) == pair.Key.Id);
                var itemId = Text(item, "id");
                var itemName = Text(item, "type") + (itemId.Length == 0 ? string.Empty : "/" + itemId);
                return EditorText.Format("TownEvent_QuestInventoryMissing", itemName, pair.Value, amount);
            }
        }
        return string.Empty;
    }

    private static Dictionary<(uint Type, uint Id), long> InventoryAmounts(IEnumerable<JsonObject> items) => items
        .Where(item => JsonSupport.ReadInt(item, "amount") > 0)
        .GroupBy(item => (NativeInventoryIdentity.HashSavedField(Text(item, "type")), NativeInventoryIdentity.HashSavedField(Text(item, "id"))))
        .ToDictionary(group => group.Key, group => group.Sum(item => (long)TownEventSaveEditor.RequiredInt(item, "amount")));

    private HashSet<NativeQuantityItemIdentity>? _rewardItems;

    private TrinketDefinition? RequireQuestRewardItem(string type, string id)
    {
        if (string.IsNullOrWhiteSpace(type)) throw InvalidRewardField("items_definition.items.type");
        NativeInventoryIdentity.RequireWritable(NativeInventoryIdentity.GetSaveIssue(type, id));
        var typeHash = Hash(type);
        if (typeHash == Hash("trinket") || typeHash == Hash("trinket_unlock"))
        {
            if (!EventTrinkets.TryGetValue(Hash(id), out var trinket) || trinket.Definition.HasProviderConflict)
                throw new InvalidDataException(EditorText.Format("QuestBoard_MissingTrinket", id));
            NativeInventoryIdentity.RequireWritable(trinket.Definition.SaveIdentityIssue);
            // plot_darkest_dungeon_1 grants three unlocks. Validate the referenced
            // trinket, but keep the unlock type and count on the inventory entry.
            return typeHash == Hash("trinket") ? trinket.Definition : null;
        }

        // Quest rewards are inventory instances. The town wallet would merge
        // typed IDs and omit supplies and other expedition-only definitions.
        _rewardItems ??= QuantityItemCatalog.LoadDefinitions(content, QuantityItemSaveContext.Raid)
            .Where(item => !item.HasProviderConflict && item.SaveIdentityIssue.Length == 0)
            .Select(NativeQuantityItemIdentity.FromDefinition).ToHashSet();
        if (!_rewardItems.Contains(NativeQuantityItemIdentity.FromSaved(QuantityItemStorageKind.RaidInventory, type, id)))
            throw new InvalidDataException(EditorText.Format("QuestBoard_MissingItem", type, id));
        return null;
    }

    // Native quest_rewards stacks fixed and rolled items by type and ID.
    // With .use_stack_limits false only the signed amount field bounds a stack.
    private static void AddCompletionReward(JsonObject items, JsonObject item)
    {
        var identity = NativeQuantityItemIdentity.FromSaved(QuantityItemStorageKind.RaidInventory, Text(item, "type"), Text(item, "id"));
        var remaining = TownEventSaveEditor.RequiredInt(item, "amount");
        foreach (var slot in SavedObjects(items).Where(identity.Matches))
        {
            var amount = TownEventSaveEditor.RequiredInt(slot, "amount");
            var added = Math.Min(remaining, int.MaxValue - amount);
            slot["amount"] = amount + added;
            remaining -= added;
            if (remaining == 0) return;
        }
        item["amount"] = remaining;
        items[NextKey(items)] = item;
    }

    private JsonObject BuildQuestReward(JsonObject template, IReadOnlyDictionary<uint, int> owned, bool isCompletion)
    {
        var items = new JsonObject();
        foreach (var item in RewardItems(template))
        {
            var id = Text(item, "id");
            var type = Text(item, "type");
            var amount = TownEventSaveEditor.RequiredInt(item, "amount");
            if (amount <= 0) continue;
            JsonObject saved;
            // Generated reward cells and rolled heirlooms only exist at preview time.
            if (RequireQuestRewardItem(type, id) is { } trinket)
            {
                if (TrinketLimitReached(trinket, owned)) continue;
                saved = TrinketSaveEditor.CreatePristineInstance(trinket);
            }
            else
            {
                saved = new JsonObject { ["id"] = id, ["type"] = type, ["added_buffs"] = 0,
                    ["hero_name"] = "", ["previous_trinket_id"] = "", ["did_transform"] = false, ["trinkets_gained_count"] = 0 };
            }
            saved["amount"] = amount;
            if (isCompletion) AddCompletionReward(items, saved);
            else items[NextKey(items)] = saved;
        }
        return CreateQuestRewardRecord(template, items);
    }

    private static JsonObject CreateQuestRewardRecord(JsonObject template, JsonObject items)
    {
        var reward = new JsonObject
        {
            ["resolve_xp"] = JsonSupport.ReadInt(template, "resolve_xp") ?? 0,
            ["resolve_xp_per_wave_kill"] = TownEventSaveEditor.Float(template["resolve_xp_per_wave_kill"]?.GetValue<double>() ?? 0),
            ["items_definition"] = new JsonObject { ["items"] = items },
            ["max_times_dungeon_xp_awarded"] = JsonSupport.ReadInt(template, "max_times_dungeon_xp_awarded") ?? 0
        };
        var additional = new JsonObject();
        foreach (var pair in RewardSlots(template["additional_threshold_trinket_rewards"], "additional_threshold_trinket_rewards"))
        {
            var row = pair.Value;
            var rarities = new JsonObject();
            foreach (var rarity in RewardSlots(row["rarity_table"], "rarity_table"))
                rarities[rarity.Key] = new JsonObject { ["chance"] = RewardChance(rarity.Value, "chance"),
                    ["rarity"] = Text(rarity.Value, "rarity") };
            additional[pair.Key] = new JsonObject { ["chance_of_loot"] = RewardChance(row, "chance_of_loot"),
                ["rarity_table"] = rarities };
        }
        reward["additional_threshold_trinket_rewards"] = additional;
        if (template["other_dungeon_xp"] is JsonObject xp && xp.Count > 0) reward["other_dungeon_xp"] = xp.DeepClone();
        return reward;
    }

    // A fixed-ID quest can explicitly request the same presentation as a generated quest.
    private static bool IsPlotQuest(JsonObject template) => Flag(template, "is_plot_quest", true);
    private static bool Flag(JsonObject node, string key, bool fallback) => node[key]?.GetValue<bool>() ?? fallback;
    private static string Text(JsonObject node, string key) => NativeJsonReader.CString(JsonSupport.ReadRawString(node, key));
    private static string[] QuestIds(JsonObject parent, string field, string errorKey = "QuestBoard_InvalidIdList")
    {
        if (!parent.TryGetPropertyValue(field, out var value)) return [];
        InvalidDataException InvalidList() => new(EditorText.Format(errorKey, field));
        if (value is not JsonArray ids) throw InvalidList();
        return ids.Select(id => ReadQuestId(id) is { } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw InvalidList()).ToArray();
    }

    private static JsonArray StringArray(IEnumerable<string> ids) =>
        new(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());

    private static IEnumerable<JsonObject> AdditionalTrinketRewards(JsonObject definition) =>
        DefinitionRows(definition, "additional_trinket_completion_rewards", "QuestBoard_InvalidRewardField");

    private static IEnumerable<JsonObject> RewardItems(JsonObject reward) => reward["items_definition"] switch
    {
        null => [],
        JsonObject definition => RewardSlots(definition["items"], "items_definition.items").Select(pair => pair.Value),
        _ => throw InvalidRewardField("items_definition")
    };

    private static IEnumerable<KeyValuePair<string, JsonObject>> RewardSlots(JsonNode? node, string field)
    {
        if (node is null) yield break;
        if (node is not JsonObject slots) throw InvalidRewardField(field);
        foreach (var (key, value) in slots)
        {
            if (!NativeJsonReader.IsSlotKey(key) || value is not JsonObject row)
                throw InvalidRewardField($"{field}[{key}]");
            yield return new(key, row);
        }
    }

    private static InvalidDataException InvalidRewardField(string field) =>
        new(EditorText.Format("QuestBoard_InvalidRewardField", field));

    private static JsonNode RewardChance(JsonObject row, string field) =>
        row[field] is JsonValue value && value.TryGetValue<double>(out var number)
            ? TownEventSaveEditor.Float(number) : throw InvalidRewardField(field);
}
