using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private readonly HashSet<uint> _generatedProgressionDungeons = [];
    private readonly HashSet<uint> _generatedRetentionDungeons = [];
    private enum QuestSource { TownEvent, BoardPlot, BoardGenerated }

    private IEnumerable<JsonObject> ReadPlotQuestDefinitions() => ReadResources("campaign/quest", NativeReferenceJsonKind.PlotQuests)
        .SelectMany(root => IdentifiedQuestRows(QuestField(root, "plot_quests"), "plot_quests"))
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
            ReserveExistingRecoveryQuests(saves, changes, warnings);
        // The native quest callback walks definitions, not effect rows. A
        // duplicate effect must not create a second copy or change precedence.
        foreach (var definition in definitions)
            AddPlotQuest(saves, definition, changes, warnings);
    }

    private void ReserveExistingRecoveryQuests(IReadOnlyDictionary<string, JsonObject> saves,
        List<string> changes, List<string> warnings)
    {
        // Preserve the board and report when manual generation bypasses the
        // native recovery slot limit. An ordinary trinket reward is not a recovery.
        foreach (var quest in JsonSupport.SavedObjects(Root(saves, "quest")["quests"]))
            if (SavedQuestTrinkets(quest, "trinket_retention_ids", changes, warnings).Count > 0)
                _generatedRetentionDungeons.Add(Hash(Text(quest, "dungeon")));
    }

    private JsonObject AddPlotQuest(IReadOnlyDictionary<string, JsonObject> saves, JsonObject definition,
        List<string> changes, List<string> warnings, QuestSource source = QuestSource.TownEvent)
    {
        var board = JsonSupport.RequireObject(Root(saves, "quest"), "quests");
        var quests = JsonSupport.SavedObjects(board);
        var id = Text(definition, "id");
        if (source == QuestSource.BoardGenerated)
        {
            // The first free generated_N must also be free of native-hash aliases.
            var identities = quests.Select(quest => Hash(Text(quest, "id"))).ToHashSet();
            for (var index = 0; ; index = checked(index + 1))
            {
                id = "generated_" + index.ToString(CultureInfo.InvariantCulture);
                if (!identities.Contains(Hash(id))) break;
            }
            definition["id"] = id;
        }
        else if (quests.FirstOrDefault(quest => Hash(Text(quest, "id")) == Hash(id)) is { } existing)
        {
            if (source == QuestSource.BoardPlot)
                throw new InvalidOperationException(EditorText.Format("QuestBoard_Duplicate", id));
            var warning = EditorText.Format("TownEvent_QuestAlreadyPresent", id);
            changes.Add(warning);
            warnings.Add(warning);
            return existing;
        }
        // Both entry points are explicit manual edits. Natural generation
        // predicates are advisory; identity and initialization guards still apply.
        var (template, goals, progressionGoals, requestedModifiers, retentionCount, threshold) =
            ValidateQuestTemplate(definition, checkGatherItems: source != QuestSource.TownEvent);
        var losses = ReadTrinkets(RetainedTrinketItems(saves), () => RetentionInventory.MaxSlots, changes, warnings);
        var unavailable = source == QuestSource.TownEvent
            ? PlotQuestUnavailableReason(saves, definition, retentionCount, losses) : string.Empty;
        if (unavailable.Length > 0)
        {
            var warning = EditorText.Format("TownEvent_QuestEligibilityBypassed", id, unavailable.TrimEnd('.', '。'));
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
            ["completion_threshold"] = threshold,
            // CreatePlotQuest (0x1405771C1) explicitly clears this flag even
            // for plots selected by the current event's generation predicate.
            ["is_from_town_event"] = false
        };
        var owned = CountOwnedTrinkets(saves, losses, changes, warnings);
        var rewardTemplate = source == QuestSource.BoardGenerated
            ? BoardGeneratedReward(template, owned, warnings) : OptionalRewardObject(template, "completion_reward") ?? new JsonObject();
        var omitted = new Dictionary<(string Type, string Id), long>();
        var reward = BuildQuestReward(rewardTemplate, owned, omitted);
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
            AddCompletionReward(items, TrinketSaveEditor.CreatePristineInstance(chosen), omitted);
        }
        if (retentionCount > 0)
        {
            var rewards = new JsonObject();
            // Native 0x140580DD4 initializes a separate quest_rewards inventory.
            foreach (var retained in OrderedRetainedTrinkets(losses).Take(retentionCount))
                AddCompletionReward(rewards, retained, omitted);
            // The top-level retention list remains unchanged until settlement.
            if (rewards.Count > 0) reward["trinket_retention_ids"] = new JsonObject { ["items"] = rewards };
        }
        quest["completion_reward"] = reward;
        var thresholds = new JsonObject();
        foreach (var pair in RewardSlots(template, "threshold_rewards"))
            thresholds[pair.Key] = BuildQuestReward(pair.Value, owned, completionOverflow: null);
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
        foreach (var (item, amount) in omitted)
        {
            var name = item.Id.Length == 0 ? item.Type : $"{item.Type}/{item.Id}";
            var warning = EditorText.Format("QuestBoard_RewardOverflow", id, RewardInventory.MaxSlots, name, amount);
            changes.Add(warning);
            warnings.Add(warning);
        }
        return quest;
    }

    private int? _estateCapacity;

    private string PlotQuestUnavailableReason(IReadOnlyDictionary<string, JsonObject> saves, JsonObject definition,
        int requiredRetained, IReadOnlyList<JsonObject> losses)
    {
        if (!Flag(definition, "is_enabled", true)) return EditorText.Get("TownEvent_QuestDisabled");
        var dungeon = Text(definition["quest"]!.AsObject(), "dungeon");
        var dungeonHash = Hash(dungeon);
        if (Flag(definition, "is_progression", false) && _generatedProgressionDungeons.Contains(dungeonHash))
            return EditorText.Format("TownEvent_QuestProgressionReserved", dungeon);
        var progression = Root(saves, "progression");
        var completed = JsonSupport.SavedObjects(progression["completed_plot_quests_data"])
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
            if (progression["dungeon"] is not JsonObject entries) return JsonSupport.InvalidField(progression, "dungeon");
            if (QuestBoardSnapshotReader.ReadDungeonExperience(entries, dungeon, out var issue) is not uint xp) return issue;
            var thresholds = OpenResource("campaign/progression/progression.json")["dungeon"]?["level_threshold_table"] as JsonArray
                ?? throw new InvalidDataException("Missing dungeon level thresholds.");
            if (thresholds.Count == 0) throw new InvalidDataException("Empty dungeon progression thresholds.");
            var levels = thresholds.Select(value => JsonSupport.ReadInt(value) is int threshold
                ? unchecked((uint)threshold) : throw new InvalidDataException("Invalid dungeon progression threshold."));
            var level = QuestBoardSnapshotReader.DungeonLevel(xp, levels.ToArray());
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
        if (requiredRetained > 0)
        {
            if (requiredRetained > losses.Count)
                return EditorText.Format("TownEvent_QuestRetainedCount", requiredRetained, losses.Count);
            if (_generatedRetentionDungeons.Contains(dungeonHash))
                return EditorText.Format("TownEvent_QuestRecoveryReserved", dungeon);
            var rarity = Text(definition, "trinket_retention_minimum_rarity");
            var threshold = RarityRank(rarity);
            // Lower rarity indices are more valuable. The native predicate
            // requires at least one retained trinket at the minimum rarity.
            if (!losses.Any(item => RetainedTrinketRarity(item) <= threshold))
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
            if (required.Count == 0) return string.Empty;
            _estateCapacity ??= InventorySystemConfigCatalog.ReadCapacity(content.Sources, "estate", [])?.MaxSlots;
            if (_estateCapacity is null) return EditorText.Get("Inventory_EstateUnavailable");
            var available = InventoryAmounts(InventorySlots.Read(Root(saves, "estate")["estate_items"]?["items"], _estateCapacity));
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

    private EffectiveInventoryCapacity? _rewardInventory;
    private EffectiveInventoryCapacity RewardInventory => _rewardInventory ??=
        ReadQuestInventory("quest_rewards", "QuestBoard_RewardInventoryUnavailable");
    private Dictionary<NativeQuantityItemIdentity, int?>? _questItemLimits;

    // The town wallet would merge typed IDs and omit supplies and expedition-only definitions.
    private Dictionary<NativeQuantityItemIdentity, int?> QuestItemLimits => _questItemLimits ??=
        QuantityItemCatalog.LoadDefinitions(content, QuantityItemSaveContext.Raid)
            .Where(item => !item.HasProviderConflict && item.SaveIdentityIssue.Length == 0)
            .ToDictionary(NativeQuantityItemIdentity.FromDefinition, item => item.BaseStackLimit);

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

        if (!QuestItemLimits.ContainsKey(NativeQuantityItemIdentity.FromSaved(QuantityItemStorageKind.RaidInventory, type, id)))
            throw new InvalidDataException(EditorText.Format("QuestBoard_MissingItem", type, id));
        return null;
    }

    private EffectiveInventoryCapacity ReadQuestInventory(string type, string errorKey)
    {
        var issues = new List<string>();
        return InventorySystemConfigCatalog.ReadCapacity(content.Sources, type, issues)
            ?? throw new InvalidDataException(EditorText.Format(errorKey, string.Join(" ", issues.Select(CatalogIssueCode.DiscoveryMessage))));
    }

    private void AddCompletionReward(JsonObject items, JsonObject item, Dictionary<(string Type, string Id), long> omitted)
    {
        var inventory = RewardInventory;
        var type = Text(item, "type");
        var id = Text(item, "id");
        var identity = NativeQuantityItemIdentity.FromSaved(QuantityItemStorageKind.RaidInventory, type, id);
        var limit = int.MaxValue;
        if (inventory.UseStackLimits)
        {
            // The game creates trinket and unlock inventory definitions with a stack size of one.
            if (identity.Type == Hash("trinket") || identity.Type == Hash("trinket_unlock")) limit = 1;
            else if (QuestItemLimits[identity] is > 0 and int size) limit = size;
            else throw new InvalidDataException(EditorText.Format("QuestBoard_RewardStackUnavailable", type, id));
        }

        // 0x1405DFD9B matches type and ID. 0x1405E1496 adds units to the existing
        // instance, retaining its owner, counters, buffs and transformation state.
        var remaining = TownEventSaveEditor.RequiredInt(item, "amount");
        // The per-unit unlock flag travels with the first unit transferred (0x1405E14A7).
        var unlocked = item["unlocked"]?.GetValue<bool>() == true;
        foreach (var slot in JsonSupport.SavedObjects(items).Where(identity.Matches))
        {
            var amount = TownEventSaveEditor.RequiredInt(slot, "amount");
            if (amount >= limit) continue;
            var added = Math.Min(remaining, limit - amount);
            slot["amount"] = amount + added;
            if (unlocked) slot["unlocked"] = true;
            unlocked = false;
            remaining -= added;
            if (remaining == 0) return;
        }
        while (remaining > 0 && items.Count < inventory.MaxSlots)
        {
            var stack = item.DeepClone().AsObject();
            var added = Math.Min(remaining, limit);
            stack["amount"] = added;
            if (!unlocked) stack.Remove("unlocked");
            unlocked = false;
            items[items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)] = stack;
            remaining -= added;
        }
        if (remaining > 0) omitted[(type, id)] = omitted.GetValueOrDefault((type, id)) + remaining;
    }

    private JsonObject BuildQuestReward(JsonObject template, IReadOnlyDictionary<uint, int> owned,
        Dictionary<(string Type, string Id), long>? completionOverflow)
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
            if (completionOverflow is null) items[NextKey(items)] = saved; // Authored threshold slots.
            else AddCompletionReward(items, saved, completionOverflow);
        }
        return CreateQuestRewardRecord(template, items);
    }

    private static JsonObject CreateQuestRewardRecord(JsonObject template, JsonObject items)
    {
        var reward = new JsonObject
        {
            ["resolve_xp"] = OptionalRewardInt(template, "resolve_xp"),
            ["resolve_xp_per_wave_kill"] = template.ContainsKey("resolve_xp_per_wave_kill")
                ? RewardFloat(template, "resolve_xp_per_wave_kill") : TownEventSaveEditor.Float(0),
            ["items_definition"] = new JsonObject { ["items"] = items },
            ["max_times_dungeon_xp_awarded"] = OptionalRewardInt(template, "max_times_dungeon_xp_awarded")
        };
        var additional = new JsonObject();
        foreach (var pair in RewardSlots(template, "additional_threshold_trinket_rewards"))
        {
            var row = pair.Value;
            var rarities = new JsonObject();
            foreach (var rarity in RewardSlots(row, "rarity_table"))
                rarities[rarity.Key] = new JsonObject { ["chance"] = RewardFloat(rarity.Value, "chance"),
                    ["rarity"] = Text(rarity.Value, "rarity") };
            additional[pair.Key] = new JsonObject { ["chance_of_loot"] = RewardFloat(row, "chance_of_loot"),
                ["rarity_table"] = rarities };
        }
        reward["additional_threshold_trinket_rewards"] = additional;
        if (OptionalRewardObject(template, "other_dungeon_xp") is { Count: > 0 } xp)
        {
            foreach (var (dungeon, _) in xp)
                if (JsonSupport.ReadInt(xp, dungeon) is null)
                    throw InvalidRewardField($"other_dungeon_xp.{dungeon}");
            reward["other_dungeon_xp"] = xp.DeepClone();
        }
        return reward;
    }

    // A fixed-ID quest can explicitly request the same presentation as a generated quest.
    private static bool IsPlotQuest(JsonObject template) => Flag(template, "is_plot_quest", true);
    private static bool Flag(JsonObject node, string key, bool fallback) => node[key]?.GetValue<bool>() ?? fallback;
    private static string Text(JsonObject node, string key) => NativeJsonReader.CString(JsonSupport.ReadRawString(node, key));
    private static JsonArray StringArray(IEnumerable<string> ids) =>
        new(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());

    private static IEnumerable<JsonObject> AdditionalTrinketRewards(JsonObject definition)
    {
        const string field = "additional_trinket_completion_rewards";
        if (definition.TryGetPropertyValue(field, out var rows) && rows is null) throw InvalidRewardField(field);
        return DefinitionRows(definition, field, "QuestBoard_InvalidRewardField");
    }

    private static JsonObject? OptionalRewardObject(JsonObject parent, string field, string? path = null) =>
        !parent.TryGetPropertyValue(field, out var node) ? null :
            node as JsonObject ?? throw InvalidRewardField(path ?? field);

    private static IEnumerable<JsonObject> RewardItems(JsonObject reward) =>
        OptionalRewardObject(reward, "items_definition") is { } definition
            ? RewardSlots(definition, "items", "items_definition.items").Select(pair => pair.Value) : [];

    private static IEnumerable<KeyValuePair<string, JsonObject>> RewardSlots(JsonObject parent, string field, string? path = null)
    {
        if (OptionalRewardObject(parent, field, path) is not { } slots) yield break;
        foreach (var (key, value) in slots)
        {
            if (!NativeJsonReader.IsSlotKey(key) || value is not JsonObject row)
                throw InvalidRewardField($"{path ?? field}[{key}]");
            yield return new(key, row);
        }
    }

    private static InvalidDataException InvalidRewardField(string field) =>
        new(EditorText.Format("QuestBoard_InvalidRewardField", field));

    private static int OptionalRewardInt(JsonObject row, string field) =>
        !row.ContainsKey(field) ? 0 : JsonSupport.ReadInt(row, field) ?? throw InvalidRewardField(field);

    private static JsonNode RewardFloat(JsonObject row, string field) =>
        row[field] is JsonValue value && value.TryGetValue<double>(out var number) && float.IsFinite((float)number)
            ? TownEventSaveEditor.Float(number) : throw InvalidRewardField(field);
}
