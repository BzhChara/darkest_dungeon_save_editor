using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// One board build or preview. Keep only the display lookup in the published board.
internal sealed class QuestTrinketDefinitions(ActiveContentSnapshot content)
{
    private readonly List<string> _issues = [];
    private IReadOnlyList<TrinketDefinition>? _entries;
    internal IReadOnlyList<TrinketDefinition> Entries => _entries ??= TrinketCatalog.LoadDefinitions(content, _issues);

    internal IReadOnlyDictionary<uint, (string Id, string Rarity)> ForDisplay(List<string> issues)
    {
        var entries = Entries;
        issues.AddRange(_issues);
        return entries.Where(definition => !definition.HasProviderConflict && definition.Id[0] != '\0')
            .ToDictionary(definition => NativeResourceIdentity.HashCString(definition.Id),
                definition => (NativeJsonReader.CString(definition.Id), NativeJsonReader.CString(definition.Rarity)));
    }
}

public static partial class QuestBoardSnapshotReader
{
    // Browsing, manual edits and event quests must agree on the last definition
    // of each goal, including an error that affects only its users.
    internal static void AddBoardGoals(JsonElement root, Dictionary<uint, BoardGoal> goals) =>
        QuestBoardResources.AddGoals(root, goals, QuestBoardResources.ReadBoardGoal);

    internal static uint? ReadDungeonExperience(JsonObject entries, string id, out string issue)
    {
        var hash = HashSaved(id);
        var (key, entry) = entries.LastOrDefault(pair => HashSaved(pair.Key) == hash);
        issue = string.Empty;
        // Only a missing region starts at zero. A saved entry must supply its own XP.
        if (key is null) return 0;
        if (entry is not JsonObject saved)
        {
            issue = JsonSupport.InvalidObjectEntry(entries, key);
            return null;
        }
        if (JsonSupport.ReadInt(saved, "xp") is int xp) return unchecked((uint)xp);
        issue = JsonSupport.InvalidField(saved, "xp");
        return null;
    }

    // Native 0x140564F70 stops at the first greater threshold, in file order.
    internal static int DungeonLevel(uint xp, IReadOnlyList<uint> thresholds)
    {
        var level = 0;
        for (var index = 0; index < thresholds.Count && xp >= thresholds[index]; index++) level = index;
        return level;
    }

    private static bool SupportsPercentage(string type) => type is "explore_room" or "battle_room" or "battle";

    // A board can start using a cached goal after a language switch.
    internal sealed record GoalIssue(string Key, string Id)
    {
        internal string Message => EditorText.Format(Key, Id);
    }

    internal readonly record struct GoalTarget(int? Count, float Percentage,
        string ItemType = "", string ItemId = "", GoalIssue? DefinitionIssue = null, GoalIssue? ItemIssue = null);

    internal static GoalTarget ReadGoalTarget(string id, string type, JsonElement data)
    {
        GoalTarget Invalid(string key) => new(null, 0, DefinitionIssue: new(key, id));
        if (string.IsNullOrWhiteSpace(type)) return Invalid("QuestBoard_InvalidGoalType");
        var usesPercentage = SupportsPercentage(type);
        if (!usesPercentage && type is not ("kill_monster" or "activate" or "encounter_monster"
            or "deaths_door" or "trait_applied" or "gather")) return new(null, 0);

        var item = Child(data, "item");
        if (type == "gather" && item.ValueKind != JsonValueKind.Object)
            return Invalid("QuestBoard_InvalidGoalItem");
        var count = 0;
        var hasCount = NativeJsonReader.TryGetProperty(type == "gather" ? item : data, "amount", out var value);
        if ((!hasCount && !usesPercentage) ||
            (hasCount && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out count) || count < 0)))
            return Invalid("QuestBoard_InvalidGoalAmount");
        if (type == "gather")
        {
            var itemType = Text(item, "type");
            if (string.IsNullOrWhiteSpace(itemType) || Child(item, "id").ValueKind != JsonValueKind.String)
                return Invalid("QuestBoard_InvalidGoalItem");
            var itemId = Text(item, "id");
            // Item::LoadFromJsonValue copies each field into a 64-byte C buffer.
            // A split UTF-8 character must not turn into a different, shorter ID.
            try
            {
                return new(count, 0,
                    NativeJsonReader.BoundedCString(itemType, NativeInventoryIdentity.MaximumSaveBytes),
                    NativeJsonReader.BoundedCString(itemId, NativeInventoryIdentity.MaximumSaveBytes));
            }
            catch (System.Text.DecoderFallbackException)
            {
                return new(count, 0, ItemIssue: new("QuestBoard_TruncatedGoalItem", id));
            }
        }

        // Native startup uses a fixed count first. Only the zero-count branch
        // multiplies by the room/battle percentage (0x140583BDE, 0x140584399).
        var percentage = NativeJsonReader.ReadFloat(data, "percentage") ?? 0;
        if (usesPercentage && count == 0 && percentage is not (> 0 and <= 1))
            return Invalid("QuestBoard_InvalidGoalPercentage");
        return new(count, (float)percentage);
    }

    internal static IReadOnlyDictionary<uint, QuestCompletionSaveEditor.Goal> ReadGoalDefinitions(ActiveContentSnapshot content)
    {
        var issues = new List<string>();
        var goals = new QuestBoardResources(content, issues).ReadGoals(QuestCompletionSaveEditor.Goal.Read);
        if (issues.Count > 0)
            throw new InvalidDataException(EditorText.Format("QuestCompletion_Definitions", string.Join(Environment.NewLine, issues.Select(CatalogIssueCode.DiscoveryMessage))));
        return goals;
    }

    // Shared by the saved board and the picker for one checked content version.
    // Referenced collections are read-only after publication. A commit extends
    // a shallow copy so cancellation cannot change the published definitions.
    internal sealed record ResourceCache
    {
        internal IReadOnlyDictionary<uint, BoardGoal>? Goals { get; set; }
        internal IReadOnlyDictionary<uint, PlotDefinition>? Plots { get; set; }
        internal IReadOnlyDictionary<uint, (string Id, string Rarity)>? Trinkets { get; set; }
        internal IReadOnlyDictionary<int, int>? FirewoodByLength { get; set; }
        internal IReadOnlySet<uint> MonsterIds { get; set; } = new HashSet<uint>();
        internal IReadOnlyDictionary<uint, uint> SharedHealth { get; set; } = new Dictionary<uint, uint>();
        internal RegionDefinitions? Regions { get; set; }
        internal uint[]? Thresholds { get; set; }
        internal IReadOnlyList<string> Issues { get; set; } = [];
        internal bool ReadBlocked { get; set; }
        // Goals, plots, trinkets and regions always exist on a published board.
        // Only the on-demand lookups below can extend it during a save-only read.
        internal bool Extended { get; set; }
        private bool _rewardCapacityRead;
        private int? _rewardCapacity;

        internal int? RewardCapacity(ActiveContentSnapshot content, List<string> issues)
        {
            // An unresolved capacity is also a result for this set of definitions.
            if (_rewardCapacityRead) return _rewardCapacity;
            Extended = true;
            _rewardCapacity = InventorySystemConfigCatalog.ReadCapacity(content.Sources, "quest_rewards", issues)?.MaxSlots;
            _rewardCapacityRead = true;
            return _rewardCapacity;
        }

        private ContentLocalizationCatalog? _localization;
        private IReadOnlySet<string> _textKeys = new HashSet<string>(StringComparer.Ordinal);

        internal ContentLocalizationCatalog Localize(ActiveContentSnapshot content, HashSet<string> keys)
        {
            // Include previously missing keys. A save edit cannot change their translations.
            keys.ExceptWith(_textKeys);
            if (_localization is not null && keys.Count == 0) return _localization;
            Extended = true;
            _localization = _localization is null
                ? ContentLocalizationCatalog.Load(content, keys)
                : _localization.WithAdditionalKeys(content, keys);
            ReadBlocked |= _localization.ReadBlocked;
            keys.UnionWith(_textKeys);
            _textKeys = keys;
            return _localization;
        }
    }

    internal sealed record RegionDefinitions(QuestBoardLayout Layout,
        IReadOnlyDictionary<string, QuestBoardRegionSnapshot> Layouts, IReadOnlySet<string> VisibleWhenEmpty);

    internal sealed record BoardGoal(string Type, double Amount, double Percentage, string ItemType, string ItemId, string Curio,
        string[] Monsters, bool HasQuestItem, int Firewood, bool RandomSurvival,
        GoalIssue? DefinitionIssue = null, GoalIssue? ItemIssue = null)
    {
        internal static BoardGoal Invalid(GoalIssue issue) => new("", 0, 0, "", "", "", [], false, 0, false, issue);
        public string? DefinitionError => DefinitionIssue?.Message;
        public string? Error => DefinitionError ?? ItemIssue?.Message;
    }
    internal sealed record PlotDefinition(string Dungeon, bool DisableFirewood, int Firewood);

    private sealed class QuestBoardResources(ActiveContentSnapshot content, List<string> issues)
    {
        internal bool ReadBlocked { get; private set; }
        internal QuestBoardLayout Layout { get; private set; } = new();

        private void ReadLayout(string kind, string body, string path)
        {
            QuestBoardPoint Read(string field, QuestBoardPoint current, bool positive = false)
            {
                var slots = NativeDarkestReader.ReadRawStringSlots(body, field, 2).ToArray();
                if (slots.Length == 0) return current;
                if (slots.Length == 2 && double.TryParse(slots[0], CultureInfo.InvariantCulture, out var x) &&
                    double.TryParse(slots[1], CultureInfo.InvariantCulture, out var y) && double.IsFinite(x) && double.IsFinite(y) &&
                    (!positive || x > 0 && y > 0)) return new(x, y);
                issues.Add(EditorText.Format("QuestBoard_InvalidLayoutField", path, field));
                return current;
            }
            double Number(string field, double current)
            {
                var slots = NativeDarkestReader.ReadRawStringSlots(body, field, 1).ToArray();
                if (slots.Length == 0) return current;
                if (double.TryParse(slots[0], CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value > 0)
                    return value;
                issues.Add(EditorText.Format("QuestBoard_InvalidLayoutField", path, field));
                return current;
            }
            if (kind == "town_quest_select_dungeon_layout")
                Layout = Layout with
                {
                    BackgroundOffset = Read(".background_offset", Layout.BackgroundOffset),
                    NameOffset = Read(".dungeon_name_offset", Layout.NameOffset),
                    LevelOffset = Read(".dungeon_level_offset", Layout.LevelOffset),
                    ProgressOffset = Read(".dungeon_xp_bar_offset", Layout.ProgressOffset),
                    ProgressSize = Read(".dungeon_xp_bar_size", Layout.ProgressSize, positive: true),
                    QuestStart = Read(".quest_button_start_offset", Layout.QuestStart),
                    QuestSpacing = Read(".quest_button_spacing", Layout.QuestSpacing)
                };
            else if (kind == "town_quest_select_quest_button_layout")
                Layout = Layout with
                {
                    LengthIconOffset = Read(".length_icon_offset", Layout.LengthIconOffset),
                    TypeIconOffset = Read(".type_icon_offset", Layout.TypeIconOffset),
                    SelectionOffset = Read(".selected_background_offset", Layout.SelectionOffset)
                };
            else if (kind == "town_quest_select_quest_layout")
                Layout = Layout with { Details = Layout.Details with
                {
                    Name = Read(".name_text_offset", Layout.Details.Name),
                    Description = Read(".description_text_offset", Layout.Details.Description),
                    DescriptionWidth = Number(".description_text_width", Layout.Details.DescriptionWidth),
                    Specifics = Read(".specifics_text_offset", Layout.Details.Specifics),
                    Camping = Read(".camping_text_offset", Layout.Details.Camping),
                    Goals = Read(".goals_text_offset", Layout.Details.Goals),
                    GoalDescription = Read(".goal_description_text_start_offset", Layout.Details.GoalDescription),
                    RewardHeading = Read(".rewards_text_offset", Layout.Details.RewardHeading),
                    RewardInventory = Read(".rewards_inventory_system_offset", Layout.Details.RewardInventory)
                } };
            else if (kind == "town_quest_rewards_inventory_system_grid_layout")
            {
                var columns = NativeDarkestReader.ReadInt(body, ".number_of_columns") ?? Layout.Rewards.Columns;
                if (columns <= 0)
                {
                    issues.Add(EditorText.Format("QuestBoard_InvalidLayoutField", path, ".number_of_columns"));
                    columns = Layout.Rewards.Columns;
                }
                Layout = Layout with { Rewards = Layout.Rewards with
                {
                    Columns = columns,
                    Start = Read(".start_pos", Layout.Rewards.Start),
                    Spacing = Read(".offset", Layout.Rewards.Spacing, positive: true),
                    Centered = (NativeDarkestReader.ReadInt(body, ".is_centred") ?? (Layout.Rewards.Centered ? 1 : 0)) != 0
                } };
            }
        }

        private IReadOnlyList<EffectiveContentFile> Files(string directory, Func<string, bool, IReadOnlyList<string>, bool> accepts)
            => ContentFileDiscovery.ResolveFiles(content.Sources, new(directory, "*"), accepts, "Quest board", issues);

        private void ReadJson(IEnumerable<EffectiveContentFile> files, Action<JsonElement> read, bool allowEmpty = false)
        {
            foreach (var file in files)
            {
                try
                {
                    using var document = NativeJsonReader.OpenDefinition(file.Path, allowEmpty);
                    if (document is null) continue;
                    if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException(EditorText.Get("Resource_InvalidRoot"));
                    read(document.RootElement);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    ReadBlocked |= error is UnauthorizedAccessException or (IOException and not FileNotFoundException and not DirectoryNotFoundException);
                    issues.Add(EditorText.Format("QuestBoard_ReadResource", file.Path, EditorText.ReadError(error)));
                }
            }
        }

        private void ReadJson(NativeReferenceJsonKind kind, Action<JsonElement> read)
        {
            var directory = kind == NativeReferenceJsonKind.Provision ? "campaign/provision" : "campaign/quest";
            ReadJson(Files(directory, (path, mod, prefixes) =>
                NativeResourceFileRules.ReferenceJsonKind(path, mod ? prefixes : [], mod) == kind), read,
                allowEmpty: kind == NativeReferenceJsonKind.QuestTypes);
        }

        private static string DefinitionId(JsonElement row, string field = "id")
        {
            try { return Text(row, field); }
            catch (InvalidOperationException) { return string.Empty; }
        }

        // File failures go to issues. Ignored entries are display warnings only:
        // completion validates the IDs selected by the current expedition.
        internal Dictionary<uint, T> ReadGoals<T>(Func<JsonElement, T> read, Action<string>? warn = null)
        {
            var result = new Dictionary<uint, T>();
            ReadJson(NativeReferenceJsonKind.QuestTypes, root => AddGoals(root, result, read, warn));
            return result;
        }

        internal static void AddGoals<T>(JsonElement root, Dictionary<uint, T> result,
            Func<JsonElement, T> read, Action<string>? warn = null)
        {
            if (!NativeJsonReader.TryGetProperty(root, "goals", out var goals)) return;
            if (goals.ValueKind != JsonValueKind.Array)
            {
                warn?.Invoke(EditorText.Format("QuestBoard_ExpectedArray", "goals"));
                return;
            }
            foreach (var goal in goals.EnumerateArray())
            {
                var id = DefinitionId(goal);
                if (id.Length == 0)
                {
                    warn?.Invoke(EditorText.Format("QuestBoard_InvalidId", "goals"));
                    continue;
                }
                // LoadTypes replaces the entire goal at an existing ID (x64 0x14045DEE8).
                result[NativeResourceIdentity.HashCString(id)] = read(goal);
            }
        }

        internal static BoardGoal ReadBoardGoal(JsonElement goal)
        {
            try { return ReadBoardFields(goal); }
            catch (InvalidOperationException) { return BoardGoal.Invalid(new("QuestBoard_InvalidGoalText", DefinitionId(goal))); }
        }

        private static BoardGoal ReadBoardFields(JsonElement goal)
        {
            var type = DefinitionId(goal, "type");
            var data = Child(goal, "data");
            var target = ReadGoalTarget(DefinitionId(goal), type, data);
            if (target.DefinitionIssue is { } issue) return BoardGoal.Invalid(issue);
            var amount = target.Count ?? NativeJsonReader.ReadFloat(data, "amount") ?? 0;
            var starting = NativeJsonReader.Array(goal, "starting_items");
            string[] monsters = [];
            if (NativeJsonReader.TryGetProperty(data, "monster_class_ids", out var ids))
            {
                BoardGoal InvalidIds() => BoardGoal.Invalid(new("QuestBoard_InvalidMonsterIds", DefinitionId(goal)));
                if (ids.ValueKind != JsonValueKind.Array) return InvalidIds();
                monsters = new string[ids.GetArrayLength()];
                var index = 0;
                foreach (var value in ids.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.String) return InvalidIds();
                    var id = NativeJsonReader.CString(value.GetString()!);
                    if (string.IsNullOrWhiteSpace(id)) return InvalidIds();
                    monsters[index++] = id;
                }
            }
            return new(type, amount, target.Percentage,
                target.ItemType, target.ItemId, Text(data, "curio_name"), monsters,
                starting.Any(entry => HashSaved(Text(entry, "type")) == NativeResourceIdentity.HashCString("quest_item") && ItemAmount(entry) > 0),
                ExtraFirewood(starting), type == "survival" && ItemAmount(data) == 0, ItemIssue: target.ItemIssue);
        }

        internal Dictionary<uint, PlotDefinition> ReadPlots()
        {
            var result = new Dictionary<uint, PlotDefinition>();
            ReadJson(NativeReferenceJsonKind.PlotQuests, root =>
            {
                foreach (var plot in NativeJsonReader.Array(root, "plot_quests"))
                {
                    var id = DefinitionId(plot);
                    if (id.Length == 0) continue;
                    var hash = NativeResourceIdentity.HashCString(id);
                    // The quest constructor uses the first dungeon. Runtime provisions use the last plot.
                    var dungeon = result.TryGetValue(hash, out var prior) ? prior.Dungeon : DefinitionId(Child(plot, "quest"), "dungeon");
                    var disabled = NativeJsonReader.Array(plot, "disabled_provisions")
                        .Any(entry => IsFirewood(entry, "item_type", "item_id"));
                    var items = Child(Child(plot, "additional_provisions"), "items");
                    var extra = ExtraFirewood(NativeJsonReader.Slots(items));
                    result[hash] = new(dungeon, disabled, extra);
                }
            });
            return result;
        }

        internal IEnumerable<(JsonObject Item, int Amount, bool Recovery)> RewardItems(JsonObject quest,
            ResourceCache cache, List<string> boardIssues)
        {
            var reward = quest["completion_reward"] as JsonObject;
            foreach (var field in new[] { "items_definition", "trinket_retention_ids" })
            {
                var items = reward?[field]?["items"];
                if (items is null or JsonObject { Count: 0 }) continue;
                var capacity = cache.RewardCapacity(content, issues);
                foreach (var item in InventorySlots.Read(items, capacity, boardIssues.Add))
                {
                    var amount = RequiredInt(item, "amount");
                    if (amount > 0) yield return (item, amount, field == "trinket_retention_ids");
                }
            }
        }

        internal IReadOnlyDictionary<uint, uint> MonsterSharedHealth(IEnumerable<string> requestedIds, ResourceCache cache)
        {
            var requested = requestedIds.Select(NativeResourceIdentity.HashCString).ToHashSet();
            requested.ExceptWith(cache.MonsterIds);
            if (requested.Count == 0) return cache.SharedHealth;
            cache.Extended = true;
            var result = new Dictionary<uint, uint>(cache.SharedHealth);
            var ids = NativeContentFileResolver.DiscoverActorIds(content.Sources, "monsters", issues)
                .Where(id => id.Length >= 2 && requested.Contains(HashSaved(id)))
                .DistinctBy(HashSaved).ToArray();
            var files = NativeContentFileResolver.ResolveOpenRequests(content.Sources,
                ids.SelectMany(id => NativeContentFileResolver.ActorOpenPaths("monsters", id)), "Quest monsters", issues);
            foreach (var id in ids)
            {
                uint shared = 0;
                // Native actor loading opens canonical info, then art. A later record
                // with this field replaces the earlier value, using the normal parser.
                foreach (var path in NativeContentFileResolver.ActorOpenPaths("monsters", id))
                {
                    if (!files.TryGetValue(path, out var file)) continue;
                    try
                    {
                        foreach (var (kind, body) in NativeDarkestReader.ReadRecords(file.Path))
                            if (kind == "shared_health" && NativeDarkestReader.ReadString(body, ".id") is { } group)
                                shared = NativeResourceIdentity.HashCString(group);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        ReadBlocked = true;
                        issues.Add(EditorText.Format("QuestBoard_ReadMonster", file.Path, EditorText.ReadError(error)));
                    }
                }
                result[HashSaved(id)] = shared;
            }
            requested.UnionWith(cache.MonsterIds);
            cache.MonsterIds = requested;
            cache.SharedHealth = result;
            return result;
        }

        internal RegionDefinitions ReadRegions(IReadOnlySet<string>? skipEmptyCheck, IEnumerable<PlotDefinition> plots)
        {
            var layouts = new Dictionary<string, QuestBoardRegionSnapshot>(StringComparer.Ordinal);
            foreach (var file in Files("campaign/town/quest_select", (path, mod, prefixes) =>
                         NativeResourceFileRules.IsInDirectory(path, "campaign/town/quest_select", mod ? prefixes : [], mod) &&
                         path.EndsWith("quest_select.layout.darkest", StringComparison.Ordinal)))
            {
                try
                {
                    foreach (var (kind, body) in NativeDarkestReader.ReadRecords(file.Path))
                    {
                        ReadLayout(kind, body, file.Path);
                        const string prefix = "quest_select_dungeon_layout_";
                        if (!kind.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var coordinates = NativeDarkestReader.ReadRawStringSlots(body, ".quest_map_pos", 2).ToArray();
                        if (coordinates.Length != 2 || !double.TryParse(coordinates[0], CultureInfo.InvariantCulture, out var x) ||
                            !double.TryParse(coordinates[1], CultureInfo.InvariantCulture, out var y) || !double.IsFinite(x) || !double.IsFinite(y)) continue;
                        var id = kind[prefix.Length..];
                        var columns = NativeDarkestReader.ReadInt(body, ".quest_number_of_quests_in_row") ?? 4;
                        layouts[id] = new(id, x, y, Math.Max(1, columns), BilingualContentName.Empty)
                        { HasVisibleProgression = NativeDarkestReader.ReadInt(body, ".has_visible_progression") is not 0 and not null };
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    issues.Add(EditorText.Format("QuestBoard_ReadLayout", file.Path, EditorText.ReadError(error)));
                }
            }
            // A local deletion can empty any formerly occupied region.
            var visible = new HashSet<string>(StringComparer.Ordinal);
            var destinations = QuestDestinations(plots);
            var requests = layouts.Keys.Where(id => skipEmptyCheck?.Contains(id) != true && id.Length > 0 &&
                    id is not ("." or "..") && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                .ToDictionary(id => $"dungeons/{id}/{id}.dungeon.json", id => id, StringComparer.Ordinal);
            var definitions = NativeContentFileResolver.ResolveOpenRequests(content.Sources, requests.Keys,
                "Quest board region", issues);
            foreach (var (path, file) in definitions)
            {
                ReadJson([file], definition =>
                {
                    var requiresQuest = Child(definition, "requires_quest_to_display");
                    if (requiresQuest.ValueKind is not (JsonValueKind.False or JsonValueKind.True))
                        issues.Add(EditorText.Format("QuestBoard_InvalidDisplayFlag", file.Path));
                    else if (requiresQuest.ValueKind is JsonValueKind.False ||
                             destinations.Contains(NativeResourceIdentity.HashCString(requests[path])))
                        visible.Add(requests[path]);
                });
            }
            return new(Layout, layouts, visible);
        }

        internal static IReadOnlyList<QuestBoardRegionSnapshot> Regions(RegionDefinitions definitions,
            IReadOnlySet<string> savedRegions, List<string> boardIssues)
        {
            var regions = definitions.Layouts.Values.Where(region =>
                savedRegions.Contains(region.Id) || definitions.VisibleWhenEmpty.Contains(region.Id)).ToList();
            foreach (var id in savedRegions.Where(id => !definitions.Layouts.ContainsKey(id)))
            {
                regions.Add(new(id, 0, 0, 4, BilingualContentName.Empty) { HasLayout = false });
                boardIssues.Add(EditorText.Format("QuestBoard_NoRegionLayout", id));
            }
            return regions;
        }

        private HashSet<uint> QuestDestinations(IEnumerable<PlotDefinition> plots)
        {
            var result = plots.Select(plot => plot.Dungeon).Where(id => id.Length > 0)
                .Select(NativeResourceIdentity.HashCString).ToHashSet();
            ReadJson(NativeReferenceJsonKind.QuestGeneration, root =>
            {
                foreach (var region in NativeJsonReader.Array(Child(Child(root, "generation"), "type"), "available_quests_table"))
                {
                    if (!NativeJsonReader.Array(region, "generated_quest_table")
                        .Where(table => table.ValueKind == JsonValueKind.Array)
                        .SelectMany(table => table.EnumerateArray()).Any(quest => DefinitionId(quest, "type").Length > 0)) continue;
                    var id = DefinitionId(region, "dungeon");
                    if (id.Length > 0) result.Add(NativeResourceIdentity.HashCString(id));
                }
            });
            return result;
        }

        private uint[] ReadThresholds()
        {
            try
            {
                const string path = "campaign/progression/progression.json";
                var files = NativeContentFileResolver.ResolveOpenRequests(content.Sources, [path], "Quest board progression", issues);
                if (!files.TryGetValue(path, out var file)) throw new InvalidDataException(EditorText.Get("QuestBoard_MissingThresholds"));
                uint[] thresholds = [];
                ReadJson([file], root => thresholds = NativeJsonReader.Array(Child(root, "dungeon"), "level_threshold_table")
                    .Select(value => unchecked((uint)value.GetInt32())).ToArray());
                if (thresholds.Length == 0) throw new InvalidDataException(EditorText.Get("QuestBoard_EmptyThresholds"));
                return thresholds;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                issues.Add(EditorText.Format("QuestBoard_ReadProgression", error.Message));
                return [];
            }
        }

        internal IReadOnlyList<QuestBoardRegionSnapshot> Progression(IReadOnlyList<QuestBoardRegionSnapshot> regions,
            JsonObject? document, ResourceCache cache, List<string> boardIssues)
        {
            if (document is null || !regions.Any(region => region.HasVisibleProgression)) return regions;
            try
            {
                var saved = JsonSupport.RequireObject(document, "base_root", "dungeon");
                if (cache.Thresholds is null) cache.Extended = true;
                var thresholds = cache.Thresholds ??= ReadThresholds();
                if (thresholds.Length == 0) return regions;
                return regions.Select(region =>
                {
                    if (!region.HasVisibleProgression) return region;
                    if (ReadDungeonExperience(saved, region.Id, out var issue) is not uint xp)
                    {
                        boardIssues.Add(issue);
                        return region;
                    }
                    var level = DungeonLevel(xp, thresholds);
                    var span = level + 1 < thresholds.Length ? (double)thresholds[level + 1] - thresholds[level] : 0;
                    var fraction = span <= 0 ? 1 : Math.Clamp(((double)xp - thresholds[level]) / span, 0, 1);
                    return region with { ProgressionLevel = level, ProgressionFraction = fraction };
                }).ToArray();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                boardIssues.Add(EditorText.Format("QuestBoard_ReadProgression", error.Message));
                return regions;
            }
        }

        private static bool IsFirewood(JsonElement item, string typeField = "type", string idField = "id") =>
            HashSaved(DefinitionId(item, typeField)) == NativeResourceIdentity.HashCString("supply") &&
            HashSaved(DefinitionId(item, idField)) == NativeResourceIdentity.HashCString("firewood");

        private static int ExtraFirewood(IEnumerable<JsonElement> items)
        {
            var count = 0;
            foreach (var item in items)
            {
                var amount = ItemAmount(item);
                if (amount > 0 && IsFirewood(item)) count = unchecked(count + amount);
            }
            return count;
        }

        private Dictionary<int, int> ReadLengthFirewood()
        {
            var counts = new Dictionary<int, int>();
            ReadJson(NativeReferenceJsonKind.Provision, root =>
            {
                var length = 0;
                foreach (var list in NativeJsonReader.Array(root, "raid_starting_length_inventory_item_lists"))
                {
                    if (list.ValueKind == JsonValueKind.Array)
                        foreach (var item in list.EnumerateArray())
                            if (IsFirewood(item)) counts[length] = unchecked(counts.GetValueOrDefault(length) + ItemAmount(item));
                    length++;
                }
            });
            return counts;
        }

        internal (int Count, bool IsRandom) Camping(string type, int length, bool isPlot, PlotDefinition? plot,
            IEnumerable<BoardGoal> goals, ResourceCache cache)
        {
            var wave = isPlot && HashSaved(type) == NativeResourceIdentity.HashCString("wave");
            var random = false;
            var extra = isPlot ? plot?.Firewood ?? 0 : 0;
            foreach (var goal in goals)
            {
                random |= wave && goal.RandomSurvival;
                extra = unchecked(extra + goal.Firewood);
            }
            if (isPlot && plot?.DisableFirewood == true) return (0, random);
            if (cache.FirewoodByLength is null) cache.Extended = true;
            var counts = cache.FirewoodByLength ??= ReadLengthFirewood();
            return (unchecked(counts.GetValueOrDefault(length) + extra), random);
        }

        private static int ItemAmount(JsonElement item) => Child(item, "amount") is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetInt32(out var amount) ? amount : 0;
    }
}
