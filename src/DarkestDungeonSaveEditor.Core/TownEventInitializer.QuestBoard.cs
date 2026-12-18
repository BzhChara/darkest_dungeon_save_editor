using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// The board and events use the same quest constructor and inventory-instance rules.
// Both manual paths bypass natural eligibility; events also report bypassed conditions.
internal sealed partial class TownEventInitializer
{
    private sealed record BoardTemplate(string Key, JsonObject Definition, bool Generated);
    private sealed record GoalList(string? Dungeon, string[]? Goals);
    private sealed record BoardTypes(Dictionary<uint, GoalList[]> Types, HashSet<uint> Goals);
    private sealed record GeneratedRow(string Dungeon, string Type, int Override, int? Length,
        string Torch, string Rules);
    private BoardTypes? _boardTypes;
    private readonly HashSet<string> _validatedDungeons = new(StringComparer.Ordinal);
    private readonly List<JsonObject> _previewRewards = [];

    private static string? ReadGoalId(JsonNode? node)
    {
        // A JSON string can still fail to decode. Reject the individual ID,
        // including when it occurs inside a regional goal list.
        try
        {
            return node is JsonValue value && value.TryGetValue<string>(out var text) &&
                NativeJsonReader.CString(text) is { Length: > 0 } id ? id : null;
        }
        catch (InvalidOperationException) { return null; }
    }

    private BoardTypes ReadBoardTypes()
    {
        if (_boardTypes is not null) return _boardTypes;
        var types = new Dictionary<uint, GoalList[]>();
        var goals = new HashSet<uint>();
        foreach (var root in ReadResources("campaign/quest", NativeReferenceJsonKind.QuestTypes))
        {
            // Definition arrays are distinct from the numeric-keyed collections in saves.
            // A missing ID is checked when a template actually references that goal.
            foreach (var goal in (root["goals"] as JsonArray ?? []).OfType<JsonObject>())
                if (ReadGoalId(goal["id"]) is { } name) goals.Add(Hash(name));
            foreach (var type in Objects(root["types"]))
            {
                var id = Hash(Text(type, "id"));
                if (types.ContainsKey(id)) continue;
                types[id] = Objects(type["goal_lists"]).Select(list =>
                {
                    string dungeon;
                    try { dungeon = Text(list, "dungeon"); }
                    catch (InvalidOperationException) { return new GoalList(null, null); }
                    // Unused regional goals must not invalidate an unrelated quest.
                    var ids = new List<string>();
                    if (list["goals"] is not JsonArray groups) return new GoalList(dungeon, null);
                    foreach (var group in groups)
                    {
                        if (group is not JsonArray values) return new GoalList(dungeon, null);
                        foreach (var value in values)
                        {
                            if (ReadGoalId(value) is not { } name) return new GoalList(dungeon, null);
                            ids.Add(name);
                        }
                    }
                    return new GoalList(dungeon, ids.ToArray());
                }).ToArray();
            }
        }
        return _boardTypes = new(types, goals);
    }

    internal QuestBoardEditCatalog ReadQuestBoardCatalog(QuestBoardSnapshotReader.ResourceCache? resources)
    {
        var templates = BoardTemplates();
        var board = new JsonObject();
        var errors = new Dictionary<string, string>();
        foreach (var entry in templates)
        {
            var template = entry.Definition["quest"]!.AsObject();
            try { ValidateQuestTemplate(entry.Definition); }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
            { errors[entry.Key] = error.Message; }
            var display = new JsonObject();
            display["id"] = Text(entry.Definition, "id");
            display["is_plot_quest"] = !entry.Generated;
            // Invalid definitions stay inspectable, but these display fallbacks
            // are never used by the initializer or written to a save.
            display["type"] = Text(template, "type");
            display["dungeon"] = Text(template, "dungeon");
            display["difficulty"] = JsonSupport.ReadInt(template, "difficulty") ?? 0;
            display["length"] = JsonSupport.ReadInt(template, "length") ?? 0;
            display["goal_ids"] = StringArray(template["goal_ids"]);
            // Rewards are rolled only in a guarded preview, never while browsing.
            display["completion_reward"] = new JsonObject();
            board[entry.Key] = display;
        }
        var document = new JsonObject { ["base_root"] = new JsonObject { ["quests"] = board } };
        var snapshot = resources is null ? QuestBoardSnapshotReader.Read(content, document, "") :
            QuestBoardSnapshotReader.ReadData(content, document, "", null, resources);
        return new(snapshot.Quests.Select(quest => new QuestBoardTemplate(quest.SaveKey, quest,
            errors.GetValueOrDefault(quest.SaveKey, ""))).ToArray(), snapshot.ImagePaths, snapshot.Issues)
        { Regions = snapshot.Regions };
    }

    internal JsonObject CreateBoardQuest(IReadOnlyDictionary<string, JsonObject> saves, string key)
    {
        var entry = BoardTemplates(prepareRewards: key.StartsWith("generated:", StringComparison.Ordinal))
            .Where(item => item.Key == key)
            .Select(item => item with { Definition = (JsonObject)item.Definition.DeepClone() }).SingleOrDefault()
            ?? throw new InvalidOperationException(EditorText.Get("QuestBoard_DefinitionChanged"));
        var definition = entry.Definition;
        var board = JsonSupport.RequireObject(Root(saves, "quest"), "quests");
        if (entry.Generated)
        {
            // Native uses generated_N. Keep existing IDs stable and allocate the
            // first unused identity, including native-hash aliases.
            var identities = Objects(board).Select(item => Hash(Text(item, "id"))).ToHashSet();
            var index = 0;
            while (identities.Contains(Hash("generated_" + index.ToString(CultureInfo.InvariantCulture)))) index = checked(index + 1);
            definition["id"] = "generated_" + index.ToString(CultureInfo.InvariantCulture);
        }
        var id = Text(definition, "id");
        if (Objects(board).Any(quest => Hash(Text(quest, "id")) == Hash(id)))
            throw new InvalidOperationException(EditorText.Format("QuestBoard_Duplicate", id));
        var slot = NextKey(board);
        AddPlotQuest(saves, definition, [], [], entry.Generated ? QuestSource.BoardGenerated : QuestSource.BoardPlot);
        return board[slot]?.AsObject() ?? throw new InvalidDataException("Quest initialization produced no entry.");
    }

    private IEnumerable<BoardTemplate> BoardTemplates(bool prepareRewards = false)
    {
        foreach (var definition in ReadPlotQuestDefinitions())
            if (definition["quest"] is JsonObject)
                yield return new("plot:" + Hash(Text(definition, "id")).ToString("X8"), definition, false);

        // A later file can add levels for an earlier region. Keep the rows, not
        // the generation documents, until all effective levels are known.
        var levels = new List<int>();
        var rows = new List<GeneratedRow>();
        _previewRewards.Clear();
        foreach (var file in ReadResources("campaign/quest", NativeReferenceJsonKind.QuestGeneration))
        {
            if (file["generation"] is not JsonObject root) continue;
            foreach (var level in Objects(root["difficulty"]?["generated_resolve_level_difficulties"]))
                levels.Add(TownEventSaveEditor.RequiredInt(level, "difficulty"));
            foreach (var region in Objects(root["type"]?["available_quests_table"]))
            foreach (var table in region["generated_quest_table"] as JsonArray ?? [])
            foreach (var row in Objects(table))
            {
                rows.Add(new(Text(region, "dungeon"), Text(row, "type"), JsonSupport.ReadInt(row, "difficulty_override") ?? 0,
                    JsonSupport.ReadInt(row, "length"), Text(row, "torch_setting"), Text(row, "raid_rules_override")));
            }
            // Only the write preview needs the reward tables. Detach that section
            // so its Parent cannot keep the whole resource alive.
            if (prepareRewards && root["rewards"] is JsonObject rewards)
            {
                root.Remove("rewards");
                _previewRewards.Add(rewards);
            }
        }
        var difficulties = levels.Distinct().ToArray();
        var types = ReadBoardTypes().Types;
        var ordinal = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var type = row.Type;
            var dungeon = row.Dungeon;
            // Native 0x140574A25 applies only a nonzero override.
            var overrideLevel = row.Override;
            foreach (var difficulty in overrideLevel != 0 ? new[] { overrideLevel } : difficulties)
            {
                var template = new JsonObject
                {
                    ["is_plot_quest"] = false, ["type"] = type, ["dungeon"] = dungeon,
                    ["difficulty"] = difficulty, ["length"] = row.Length,
                    ["torch_setting"] = row.Torch, ["raid_rules_override"] = row.Rules,
                    ["goal_ids"] = new JsonArray()
                };
                // GetGoalIds (0x140456900) concatenates every all-region list
                // and every matching region list; it does not randomly choose one.
                if (types.TryGetValue(Hash(type), out var typeDefinition))
                {
                    var lists = typeDefinition
                        .Where(list => list.Dungeon is null or "all" || Hash(list.Dungeon) == Hash(dungeon))
                        .OrderBy(list => list.Dungeon == "all" ? 0 : 1).ToArray();
                    // Never turn a malformed list into a partially generated quest.
                    // The normal no-goals check disables just this template.
                    if (lists.All(list => list.Goals is not null))
                        template["goal_ids"] = new JsonArray(lists.SelectMany(list => list.Goals!)
                            .Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
                }
                if (!seen.Add(template.ToJsonString())) continue;
                var key = "generated:" + ordinal++.ToString(CultureInfo.InvariantCulture);
                yield return new(key, new JsonObject { ["id"] = key, ["quest"] = template }, true);
            }
        }
    }

    private JsonObject ValidateQuestTemplate(JsonObject definition)
    {
        var template = definition["quest"] as JsonObject
            ?? throw new InvalidDataException($"Missing quest template: {Text(definition, "id")}.");
        var type = Text(template, "type");
        var dungeon = Text(template, "dungeon");
        var types = ReadBoardTypes();
        if (!types.Types.ContainsKey(Hash(type)))
            throw new InvalidDataException(EditorText.Format("QuestBoard_MissingType", type));
        if (dungeon.Length == 0 || dungeon.IndexOfAny(['/', '\\', ':']) >= 0 || dungeon is "." or "..")
            throw new InvalidDataException(EditorText.Format("QuestBoard_MissingDungeon", dungeon));
        if (!_validatedDungeons.Contains(dungeon))
        {
            _ = ReadOpenedResource($"dungeons/{dungeon}/{dungeon}.dungeon.json");
            _validatedDungeons.Add(dungeon);
        }
        foreach (var value in new[] { Text(definition, "id"), type, dungeon, Text(template, "map_name"), Text(template, "torch_setting"), Text(template, "raid_rules_override") })
            NativeInventoryIdentity.RequireWritable(NativeInventoryIdentity.GetSaveIssue("quest", value));
        if (TownEventSaveEditor.RequiredInt(template, "difficulty") < 0 || TownEventSaveEditor.RequiredInt(template, "length") < 0)
            throw new InvalidDataException("Negative quest difficulty or length.");
        var goals = types.Goals;
        if (!Strings(template["goal_ids"]).Any()) throw new InvalidDataException(EditorText.Get("QuestBoard_NoGoals"));
        foreach (var goal in Strings(template["goal_ids"]).Concat(Strings(template["progression_goal_ids"])))
        {
            NativeInventoryIdentity.RequireWritable(NativeInventoryIdentity.GetSaveIssue("quest", goal));
            if (!goals.Contains(Hash(goal))) throw new InvalidDataException(EditorText.Format("QuestBoard_MissingGoal", goal));
        }
        var completionReward = template["completion_reward"];
        if (completionReward is not (null or JsonObject))
            throw new InvalidDataException($"Invalid completion reward for quest: {Text(definition, "id")}.");
        foreach (var reward in RewardRows(template["threshold_rewards"], "threshold_rewards").Select(pair => pair.Value)
                     .Prepend(completionReward?.AsObject() ?? new JsonObject()))
        {
            foreach (var item in RewardItems(reward).Where(item => TownEventSaveEditor.RequiredInt(item, "amount") > 0))
                RequireQuestRewardItem(Text(item, "type"), Text(item, "id"));
            // Check the same XP and threshold reward data without rolling owned items.
            _ = CreateQuestRewardRecord(reward, new JsonObject());
        }
        return template;
    }

    private JsonObject BoardGeneratedReward(IReadOnlyDictionary<string, JsonObject> saves, JsonObject quest)
    {
        var difficulty = TownEventSaveEditor.RequiredInt(quest, "difficulty");
        var length = TownEventSaveEditor.RequiredInt(quest, "length");
        var dungeon = Hash(Text(quest, "dungeon"));
        var rewards = _previewRewards;
        // Native loader appends array rows in file-query order. It does not
        // replace the entire generation table with the last resource file.
        var itemRows = rewards.SelectMany(root => root["item_table"] as JsonArray ?? []).ToArray();
        var xpRows = rewards.SelectMany(root => root["resolve_xp_table"] as JsonArray ?? []).ToArray();
        var items = new JsonObject();
        if (Cell(itemRows, difficulty, length) is JsonArray itemList)
            foreach (var item in Objects(itemList)) items[NextKey(items)] = item.DeepClone();
        var heirlooms = rewards.SelectMany(root => Objects(root["heirloom_type_map"]))
            .Where(row => Hash(Text(row, "dungeon")) == dungeon).SelectMany(row => Strings(row["types"])).ToArray();
        if (heirlooms.Length > 0)
        {
            var id = heirlooms[_random.Next(heirlooms.Length)];
            var rows = rewards.SelectMany(root => Objects(root["heirloom_amount_table"]))
                .Where(row => Hash(Text(row, "type")) == Hash(id))
                .SelectMany(row => row["amounts"] as JsonArray ?? []).ToArray();
            var amount = Cell(rows, difficulty, length)?.GetValue<int>() ?? 0;
            if (amount > 0) items[NextKey(items)] = new JsonObject { ["type"] = "heirloom", ["id"] = id, ["amount"] = amount };
        }
        var owned = CountOwnedTrinkets(saves);
        var draws = new List<(TrinketDefinition Trinket, float Chance)>();
        static string? AwardCategory(JsonObject item)
        {
            try { return Text(item, "award_category"); }
            catch (InvalidOperationException) { return null; }
        }
        var rarities = ReadMatchingResources("trinkets", "\\.rarities.trinkets.json")
            .SelectMany(root => Objects(root["rarities"])).DistinctBy(item => Hash(Text(item, "id")))
            .Select(item => (Id: Hash(Text(item, "id")), Category: AwardCategory(item))).ToArray();
        string Category(int index) => rarities[index].Category ?? throw new InvalidDataException("Invalid trinket award category.");
        foreach (var row in rewards.SelectMany(root => Objects(root["trinket_chance_table"])))
        {
            if (Hash(Text(row, "dungeon")) is var restriction && restriction != 0 && restriction != dungeon) continue;
            var chance = (float)(Cell((row["chances"] as JsonArray ?? []).ToArray(), difficulty, length)?.GetValue<double>() ?? 0);
            if (!float.IsFinite(chance)) throw new InvalidDataException("Invalid quest trinket chance.");
            if (chance <= 0) continue;
            var rarityIndex = Array.FindIndex(rarities, item => item.Id == Hash(Text(row, "rarity")));
            if (rarityIndex < 0) throw new InvalidDataException(EditorText.Format("QuestBoard_MissingRarity", Text(row, "rarity")));
            var category = Category(rarityIndex);
            for (var index = rarityIndex; index < rarities.Length; index++)
            {
                if (index != rarityIndex && Category(index) != category) continue;
                var rarity = rarities[index].Id;
                var eligible = EventTrinkets.Values.Where(item => !item.Definition.HasProviderConflict &&
                    (Hash(item.Definition.Rarity) == 0 || Hash(item.Definition.Rarity) == rarity) &&
                    (Hash(item.Dungeon) == 0 || Hash(item.Dungeon) == dungeon) && !TrinketLimitReached(item.Definition, owned)).ToArray();
                if (eligible.Length == 0) continue;
                draws.Add((eligible[_random.Next(eligible.Length)].Definition, chance));
                break;
            }
        }
        if (draws.Count > 0)
        {
            var total = draws.Aggregate(0f, (sum, draw) => sum + draw.Chance);
            if (!float.IsFinite(total)) throw new InvalidDataException("Invalid quest trinket chance sum.");
            var roll = (float)_random.NextDouble() * total;
            var sum = 0f;
            var chosen = draws[^1].Trinket;
            foreach (var draw in draws) { sum += draw.Chance; if (sum > roll) { chosen = draw.Trinket; break; } }
            items[NextKey(items)] = new JsonObject { ["type"] = "trinket", ["id"] = chosen.Id, ["amount"] = 1 };
        }
        return new JsonObject { ["items_definition"] = new JsonObject { ["items"] = items },
            ["resolve_xp"] = Cell(xpRows, difficulty, length)?.GetValue<int>() ?? 0 };
    }

    private static JsonNode? Cell(JsonNode?[] rows, int row, int column) => row >= 0 && row < rows.Length &&
        rows[row] is JsonArray cells && column >= 0 && column < cells.Count ? cells[column] : null;
}
