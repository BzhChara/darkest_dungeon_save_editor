using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// The board and events use the same quest constructor and inventory-instance rules.
// Both manual paths bypass natural eligibility; events also report bypassed conditions.
internal sealed partial class TownEventInitializer
{
    private sealed record BoardTemplate(string Key, JsonObject Definition, bool Generated);
    private sealed record GoalList(string? Dungeon, string[]? Goals);
    private sealed record BoardTypes(Dictionary<uint, GoalList[]> Types, Dictionary<uint, QuestBoardSnapshotReader.BoardGoal> Goals);
    private sealed record GeneratedRow(string Dungeon, string Type, int? Override, int? Length,
        string Torch, string Rules);
    private BoardTypes? _boardTypes;
    private readonly HashSet<string> _validatedDungeons = new(StringComparer.Ordinal);
    private readonly List<JsonObject> _previewRewards = [];
    private readonly HashSet<string> _questIssues = new(StringComparer.Ordinal);

    // Ignore a malformed discovery list without hiding unrelated templates.
    private IEnumerable<JsonNode?> QuestEntries(JsonNode? node, string field)
    {
        if (node is JsonArray array) return array;
        _questIssues.Add(EditorText.Format("QuestBoard_ExpectedArray", field));
        return [];
    }

    private IEnumerable<JsonNode?> QuestField(JsonObject? parent, string field) =>
        parent is not null && parent.TryGetPropertyValue(field, out var value) ? QuestEntries(value, field) : [];

    private JsonObject? QuestSection(JsonObject parent, string field)
    {
        if (!parent.TryGetPropertyValue(field, out var value)) return null;
        if (value is JsonObject section) return section;
        _questIssues.Add(EditorText.Format("QuestBoard_ExpectedObject", field));
        return null;
    }

    private IEnumerable<JsonObject> QuestRows(IEnumerable<JsonNode?> entries, string field)
    {
        foreach (var entry in entries)
            if (entry is JsonObject row) yield return row;
            else _questIssues.Add(EditorText.Format("QuestBoard_InvalidRow", field));
    }

    private IEnumerable<JsonObject> IdentifiedQuestRows(IEnumerable<JsonNode?> rows, string field)
    {
        foreach (var row in QuestRows(rows, field))
        {
            if (ReadDefinitionId(row["id"]) is not null) yield return row;
            else _questIssues.Add(EditorText.Format("QuestBoard_InvalidId", field));
        }
    }

    private BoardTypes ReadBoardTypes()
    {
        if (_boardTypes is not null) return _boardTypes;
        var types = new Dictionary<uint, GoalList[]>();
        var goals = new Dictionary<uint, QuestBoardSnapshotReader.BoardGoal>();
        foreach (var file in ResourceFiles("campaign/quest", NativeReferenceJsonKind.QuestTypes))
        {
            using var document = ReadResourceFile(file.Path, NativeJsonReader.OpenDefinitionLibrary);
            if (document is null) continue;
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                throw new InvalidDataException(EditorText.Format("Resource_ReadFailed", file.Path, EditorText.Get("Resource_InvalidRoot")));
            QuestBoardSnapshotReader.AddBoardGoals(root, goals);
            if (!NativeJsonReader.TryGetProperty(root, "types", out var rows)) continue;
            foreach (var type in IdentifiedQuestRows(QuestEntries(FirstMembers(rows), "types"), "types"))
            {
                var id = Hash(Text(type, "id"));
                if (types.ContainsKey(id)) continue;
                types[id] = QuestField(type, "goal_lists").Select(list =>
                {
                    // Without a region we cannot rule out this list for any roll of this type.
                    if (list is not JsonObject) return new GoalList(null, null);
                    var dungeon = ReadDefinitionId(list["dungeon"]);
                    if (string.IsNullOrWhiteSpace(dungeon)) return new GoalList(null, null);
                    // Unused regional goals must not invalidate an unrelated quest.
                    var ids = new List<string>();
                    if (list["goals"] is not JsonArray groups) return new GoalList(dungeon, null);
                    foreach (var group in groups)
                    {
                        if (group is not JsonArray values) return new GoalList(dungeon, null);
                        foreach (var value in values)
                        {
                            if (ReadDefinitionId(value) is not { } name) return new GoalList(dungeon, null);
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
            var isPlotQuest = false;
            try
            {
                isPlotQuest = IsPlotQuest(template);
                ValidateQuestTemplate(entry.Definition, checkGatherItems: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                or InvalidDataException or InvalidOperationException or ArgumentException)
            { errors[entry.Key] = error.Message; }
            var display = new JsonObject();
            display["id"] = Text(entry.Definition, "id");
            display["is_plot_quest"] = isPlotQuest;
            display["type"] = ReadDefinitionId(template["type"]) ?? "";
            display["dungeon"] = ReadDefinitionId(template["dungeon"]) ?? "";
            display["difficulty"] = JsonSupport.ReadInt(template, "difficulty") ?? 0;
            display["length"] = JsonSupport.ReadInt(template, "length") ?? 0;
            // Rejected candidates already have a reason. Only build objective text for selectable templates.
            display["goal_ids"] = errors.ContainsKey(entry.Key) ? new JsonArray()
                : StringArray((template["goal_ids"] as JsonArray ?? []).Select(ReadDefinitionId).OfType<string>());
            // Rewards are rolled only in a guarded preview, never while browsing.
            display["completion_reward"] = new JsonObject();
            board[entry.Key] = display;
        }
        var document = new JsonObject { ["base_root"] = new JsonObject { ["quests"] = board } };
        var snapshot = QuestBoardSnapshotReader.ReadData(content, document, "", null, resources, _rewardDefinitions);
        var entries = snapshot.Quests.Select(quest => new QuestBoardTemplate(quest.SaveKey, quest,
            errors.GetValueOrDefault(quest.SaveKey, ""))).ToArray();
        var excluded = entries.Where(item => item.UnavailableReason.Length > 0)
            .Select(item => EditorText.Format("QuestBoard_ExcludedTemplate", item.Quest.Id, item.UnavailableReason));
        var catalog = new QuestBoardEditCatalog(entries, snapshot.ImagePaths, snapshot.Issues.Concat(_questIssues).Concat(excluded).ToArray())
        { Regions = snapshot.Regions };
        return resources is null ? QuestBoardArtwork.RefreshCatalog(content.Sources, catalog) : catalog;
    }

    internal JsonObject CreateBoardQuest(IReadOnlyDictionary<string, JsonObject> saves, string key, List<string> warnings)
    {
        var entry = BoardTemplates(key.StartsWith("generated:", StringComparison.Ordinal) ? warnings : null)
            .Where(item => item.Key == key)
            .Select(item => item with { Definition = (JsonObject)item.Definition.DeepClone() }).SingleOrDefault()
            ?? throw new InvalidOperationException(EditorText.Get("QuestBoard_DefinitionChanged"));
        return AddPlotQuest(saves, entry.Definition, [], warnings,
            entry.Generated ? QuestSource.BoardGenerated : QuestSource.BoardPlot);
    }

    private IEnumerable<BoardTemplate> BoardTemplates(List<string>? rewardWarnings = null)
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
            if (QuestSection(file, "generation") is not { } root) continue;
            const string levelsField = "generated_resolve_level_difficulties";
            foreach (var level in QuestRows(QuestField(QuestSection(root, "difficulty"), levelsField), levelsField))
            {
                if (JsonSupport.ReadInt(level, "difficulty") is { } difficulty) levels.Add(difficulty);
                else _questIssues.Add(EditorText.Format("QuestBoard_InvalidRow", "generated_resolve_level_difficulties"));
            }
            const string regionsField = "available_quests_table";
            const string tableField = "generated_quest_table";
            foreach (var region in QuestRows(QuestField(QuestSection(root, "type"), regionsField), regionsField))
            foreach (var table in QuestField(region, tableField))
            foreach (var row in QuestRows(QuestEntries(table, tableField), tableField))
            {
                // Keep the slot for an unreadable region or type so its key cannot select the next quest.
                try
                {
                    var level = row.ContainsKey("difficulty_override") ? JsonSupport.ReadInt(row, "difficulty_override") : 0;
                    if (level is null) _questIssues.Add(EditorText.Format("QuestBoard_InvalidRow", "difficulty_override"));
                    rows.Add(new(ReadDefinitionId(region["dungeon"]) ?? "", ReadDefinitionId(row["type"]) ?? "",
                        level, JsonSupport.ReadInt(row, "length"),
                        Text(row, "torch_setting"), Text(row, "raid_rules_override")));
                }
                catch (InvalidOperationException) { _questIssues.Add(EditorText.Format("QuestBoard_InvalidRow", "generated_quest_table")); }
            }
            // Only the write preview needs the reward tables. Detach that section
            // so its Parent cannot keep the whole resource alive.
            if (rewardWarnings is not null && root.TryGetPropertyValue("rewards", out var rewards))
            {
                // Native loading skips a null optional section or table. Keep the
                // other sources in order and make the omission visible in preview.
                if (rewards is null)
                {
                    rewardWarnings.Add(EditorText.Format("QuestBoard_NullRewardTable", "rewards"));
                    continue;
                }
                root.Remove("rewards");
                _previewRewards.Add(rewards as JsonObject ?? throw InvalidRewardField("rewards"));
            }
        }
        var difficulties = levels.Distinct().ToArray();
        var types = ReadBoardTypes().Types;
        // Native 0x140574A25 applies only a nonzero override. Number distinct
        // choices before omitting invalid rows so a duplicate cannot shift later keys.
        var choices =
            from row in rows
            from level in row.Override is int value && value != 0 ? new[] { value } : difficulties
            group row by (row.Dungeon, row.Type, Difficulty: level, row.Length, row.Torch, row.Rules);
        var ordinal = 0;
        foreach (var choice in choices)
        {
            var key = "generated:" + ordinal++.ToString(CultureInfo.InvariantCulture);
            if (!choice.Any(item => item.Override.HasValue)) continue;
            var row = choice.Key;
            var type = row.Type;
            var dungeon = row.Dungeon;
            var template = new JsonObject
            {
                ["is_plot_quest"] = false, ["type"] = type, ["dungeon"] = dungeon,
                ["difficulty"] = row.Difficulty, ["length"] = row.Length,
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
                    template["goal_ids"] = StringArray(lists.SelectMany(list => list.Goals!));
            }
            yield return new(key, new JsonObject { ["id"] = key, ["quest"] = template }, true);
        }
    }

    private (JsonObject Template, string[] Goals, string[] ProgressionGoals, string[] Modifiers,
        int RetentionCount, int CompletionThreshold)
        ValidateQuestTemplate(JsonObject definition, bool checkGatherItems)
    {
        var template = definition["quest"] as JsonObject
            ?? throw new InvalidDataException(EditorText.Format("QuestBoard_NoTemplate", Text(definition, "id")));
        var type = ReadDefinitionId(template["type"]) ?? throw new InvalidDataException(EditorText.Get("QuestBoard_InvalidType"));
        var dungeon = ReadDefinitionId(template["dungeon"]) ?? throw new InvalidDataException(EditorText.Get("QuestBoard_InvalidDungeon"));
        var types = ReadBoardTypes();
        if (!types.Types.ContainsKey(Hash(type)))
            throw new InvalidDataException(EditorText.Format("QuestBoard_MissingType", type));
        if (dungeon.IndexOfAny(['/', '\\', ':']) >= 0 || dungeon is "." or "..")
            throw new InvalidDataException(EditorText.Format("QuestBoard_MissingDungeon", dungeon));
        if (!_validatedDungeons.Contains(dungeon))
        {
            _ = ReadOpenedResource($"dungeons/{dungeon}/{dungeon}.dungeon.json");
            _validatedDungeons.Add(dungeon);
        }
        foreach (var value in new[] { Text(definition, "id"), type, dungeon, Text(template, "map_name"), Text(template, "torch_setting"), Text(template, "raid_rules_override") })
            NativeInventoryIdentity.RequireWritable(NativeInventoryIdentity.GetSaveIssue("quest", value));
        if (TownEventSaveEditor.RequiredInt(template, "difficulty") < 0 || TownEventSaveEditor.RequiredInt(template, "length") < 0)
            throw new InvalidDataException(EditorText.Get("QuestBoard_NegativeDifficultyOrLength"));
        var goals = DefinitionIds(template, "goal_ids", "QuestBoard_InvalidIdList");
        if (goals.Length == 0) throw new InvalidDataException(EditorText.Get("QuestBoard_NoGoals"));
        var progressionGoals = DefinitionIds(template, "progression_goal_ids", "QuestBoard_InvalidIdList");
        var modifiers = DefinitionIds(definition, "potential_quest_modifiers", "QuestBoard_InvalidIdList");
        foreach (var goal in goals.Concat(progressionGoals))
        {
            NativeInventoryIdentity.RequireWritable(NativeInventoryIdentity.GetSaveIssue("quest", goal));
            if (!types.Goals.TryGetValue(Hash(goal), out var target))
                throw new InvalidDataException(EditorText.Format("QuestBoard_MissingGoal", goal));
            // Events attach the goal by ID and only require a valid goal structure.
            if ((checkGatherItems ? target.Error : target.DefinitionError) is { } error)
                throw new InvalidDataException(error);
            if (checkGatherItems && target is { Type: "gather", Amount: > 0 } &&
                !QuestItemLimits.ContainsKey(NativeQuantityItemIdentity.FromSaved(
                    QuantityItemStorageKind.RaidInventory, target.ItemType, target.ItemId)))
                throw new InvalidDataException(EditorText.Format("QuestCompletion_Item", target.ItemId));
        }
        _ = AdditionalTrinketRewards(definition);
        var retentionCount = OptionalRewardInt(definition, "trinket_retention_count");
        if (retentionCount < 0) throw InvalidRewardField("trinket_retention_count");
        var completionThreshold = OptionalRewardInt(template, "completion_threshold");
        var completionReward = OptionalRewardObject(template, "completion_reward");
        foreach (var reward in RewardSlots(template, "threshold_rewards").Select(pair => pair.Value)
                     .Prepend(completionReward ?? new JsonObject()))
        {
            foreach (var item in RewardItems(reward).Where(item => TownEventSaveEditor.RequiredInt(item, "amount") > 0))
                RequireQuestRewardItem(Text(item, "type"), Text(item, "id"));
            // Check the same XP and threshold reward data without rolling owned items.
            _ = CreateQuestRewardRecord(reward, new JsonObject());
        }
        return (template, goals, progressionGoals, modifiers, retentionCount, completionThreshold);
    }

    private JsonObject BoardGeneratedReward(JsonObject quest, IReadOnlyDictionary<uint, int> owned, List<string> warnings)
    {
        var difficulty = TownEventSaveEditor.RequiredInt(quest, "difficulty");
        var length = TownEventSaveEditor.RequiredInt(quest, "length");
        var dungeon = Hash(Text(quest, "dungeon"));
        IEnumerable<JsonObject> Tables(string field)
        {
            foreach (var root in _previewRewards)
            {
                if (!root.TryGetPropertyValue(field, out var table)) continue;
                if (table is null) warnings.Add(EditorText.Format("QuestBoard_NullRewardTable", field));
                else yield return root;
            }
        }
        IEnumerable<JsonObject> GenerationRows(string field) =>
            Tables(field).SelectMany(root => DefinitionRows(root, field, "QuestBoard_InvalidRewardField"));

        // Append rows in query order, then read only the selected difficulty and length.
        // Only an index outside the matrix means no reward. An existing row
        // or cell must have the expected shape, even if its value is null.
        JsonNode? Cell(string field, IEnumerable<JsonObject>? sources = null)
        {
            var rows = (sources ?? Tables(field)).SelectMany(source =>
                source[field] as JsonArray ?? throw InvalidRewardField(field)).ToArray();
            if (difficulty >= rows.Length) return null;
            if (rows[difficulty] is not JsonArray row) throw InvalidRewardField(field);
            if (length >= row.Count) return null;
            return row[length] ?? throw InvalidRewardField(field);
        }

        T Number<T>(string field, IEnumerable<JsonObject>? sources = null) where T : struct => Cell(field, sources) switch
        {
            null => default,
            JsonValue value when value.TryGetValue<T>(out var number) => number,
            _ => throw InvalidRewardField(field)
        };

        var items = new JsonObject();
        if (Cell("item_table") is { } itemCell)
        {
            if (itemCell is not JsonArray entries) throw InvalidRewardField("item_table");
            foreach (var item in entries)
            {
                if (item is not JsonObject entry) throw InvalidRewardField("item_table");
                items[NextKey(items)] = entry.DeepClone();
            }
        }
        var heirlooms = GenerationRows("heirloom_type_map")
            .Where(row => Hash(Text(row, "dungeon")) == dungeon)
            .SelectMany(row => row.ContainsKey("types") ? DefinitionIds(row, "types", "QuestBoard_InvalidRewardField")
                : throw InvalidRewardField("types")).ToArray();
        if (heirlooms.Length > 0)
        {
            var id = heirlooms[_random.Next(heirlooms.Length)];
            var rows = GenerationRows("heirloom_amount_table").Where(row => Hash(Text(row, "type")) == Hash(id));
            var amount = Number<int>("amounts", rows);
            if (amount > 0) items[NextKey(items)] = new JsonObject { ["type"] = "heirloom", ["id"] = id, ["amount"] = amount };
        }
        var draws = new List<(TrinketDefinition Trinket, float Chance)>();
        static string? AwardCategory(JsonObject item)
        {
            try { return Text(item, "award_category"); }
            catch (InvalidOperationException) { return null; }
        }
        var rarities = ReadTrinketRarities().DistinctBy(item => Hash(Text(item, "id")))
            .Select(item => (Id: Hash(Text(item, "id")), Category: AwardCategory(item))).ToArray();
        string Category(int index) => rarities[index].Category ?? throw new InvalidDataException(EditorText.Get("QuestBoard_InvalidAwardCategory"));
        foreach (var row in GenerationRows("trinket_chance_table"))
        {
            if (Hash(Text(row, "dungeon")) is var restriction && restriction != 0 && restriction != dungeon) continue;
            var chance = (float)Number<double>("chances", [row]);
            if (!float.IsFinite(chance)) throw new InvalidDataException(EditorText.Get("QuestBoard_InvalidTrinketChance"));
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
            if (!float.IsFinite(total)) throw new InvalidDataException(EditorText.Get("QuestBoard_InvalidTrinketChanceSum"));
            var roll = (float)_random.NextDouble() * total;
            var sum = 0f;
            var chosen = draws[^1].Trinket;
            foreach (var draw in draws) { sum += draw.Chance; if (sum > roll) { chosen = draw.Trinket; break; } }
            items[NextKey(items)] = new JsonObject { ["type"] = "trinket", ["id"] = chosen.Id, ["amount"] = 1 };
        }
        return new JsonObject { ["items_definition"] = new JsonObject { ["items"] = items },
            ["resolve_xp"] = Number<int>("resolve_xp_table") };
    }
}
