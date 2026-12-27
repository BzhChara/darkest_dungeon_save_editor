using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DarkestDungeonSaveEditor.Core;

/// <summary>Reads the already-generated board. Never generates rewards or changes a save.</summary>
public static partial class QuestBoardSnapshotReader
{
    private const string QuestArt = "campaign/town/quest_select/";

    public static QuestBoardSnapshot Read(ActiveContentSnapshot content, JsonObject document, string sourceSha256,
        JsonObject? progression = null)
    {
        using var buildScope = CatalogBuild.BeginIfNeeded();
        var board = ReadData(content, document, sourceSha256, progression);
        return QuestBoardArtwork.Refresh(content.Sources, board, null).Board;
    }

    // A committed edit binds the saved board and the picker to the same image
    // set after reading the new rewards. Avoid a separate lookup for the board.
    internal static QuestBoardSnapshot ReadData(ActiveContentSnapshot content, JsonObject document, string sourceSha256,
        JsonObject? progression, ResourceCache? shared = null, QuestTrinketDefinitions? rewardDefinitions = null)
    {
        var issues = new List<string>();
        var board = JsonSupport.RequireObject(document, "base_root", "quests");
        var entries = board.Select(pair => (Key: pair.Key, Value: pair.Value as JsonObject
            ?? throw new InvalidDataException(EditorText.Format("QuestLog_SaveEntry", pair.Key)))).ToArray();
        var cache = shared ?? new ResourceCache();
        var resourceIssues = cache.Issues.ToList();
        var resources = new QuestBoardResources(content, resourceIssues);
        var goals = cache.Goals ??= resources.ReadGoals(QuestBoardResources.ReadBoardGoal, resourceIssues.Add);
        // Runtime provision lookup scans the entire plot vector and retains its last match.
        var plots = cache.Plots ??= resources.ReadPlots();
        var trinkets = cache.Trinkets ??= (rewardDefinitions ?? new QuestTrinketDefinitions(content)).ForDisplay(resourceIssues);
        // A published board can gain its first reward during a local refresh.
        // Bind its capacity to the checked definitions even when every slot is empty.
        if (shared is not null) cache.RewardCapacity(content, resourceIssues);
        var rewardsByQuest = entries.ToDictionary(pair => pair.Key,
            pair => resources.RewardItems(pair.Value, cache, issues).ToArray());
        var monsterSharedHealth = resources.MonsterSharedHealth(entries.SelectMany(pair => SavedStrings(pair.Value, "goal_ids"))
            .Where(id => goals.ContainsKey(HashSaved(id))).Select(id => goals[HashSaved(id)])
            .SelectMany(goal => goal.Monsters), cache);
        var savedRegions = entries.Select(pair => RequiredText(pair.Value, "dungeon")).ToHashSet(StringComparer.Ordinal);
        var definitions = cache.Regions ??= resources.ReadRegions(shared is null ? savedRegions : null, plots.Values);
        var regions = resources.Progression(QuestBoardResources.Regions(definitions, savedRegions, issues), progression, cache, issues);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var camping = entries.ToDictionary(pair => pair.Key, pair => resources.Camping(
            RequiredText(pair.Value, "type"), RequiredInt(pair.Value, "length"), RequiredBool(pair.Value, "is_plot_quest"),
            plots.GetValueOrDefault(HashSaved(RequiredText(pair.Value, "id"))),
            SavedStrings(pair.Value, "goal_ids").Where(id => goals.ContainsKey(HashSaved(id))).Select(id => goals[HashSaved(id)]), cache));
        string CampingKey((int Count, bool IsRandom) camp) => "town_quest_number_of_camps" +
            (camp.IsRandom ? "_random" : camp.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var camp in camping.Values) keys.Add(CampingKey(camp));
        foreach (var region in regions) keys.Add("dungeon_name_" + region.Id);
        foreach (var (saveKey, quest) in entries)
        {
            var identity = LocalizationIdentity(quest);
            keys.Add("town_quest_name_" + identity);
            keys.Add("town_quest_description_" + identity);
            foreach (var reward in rewardsByQuest[saveKey])
            {
                var type = RequiredText(reward.Item, "type");
                var id = JsonSupport.ReadRawString(reward.Item, "id");
                if (type == "trinket" && trinkets.TryGetValue(HashSaved(id), out var trinket)) id = trinket.Id;
                foreach (var key in ContentLocalizationCatalog.GetInventoryItemKeys(type, id)) keys.Add(key);
            }
            foreach (var goalId in SavedStrings(quest, "goal_ids"))
                if (goals.TryGetValue(HashSaved(goalId), out var goal)) AddGoalKeys(goal, keys);
        }
        cache.Issues = resourceIssues;
        cache.ReadBlocked = resources.ReadBlocked;
        issues.AddRange(resourceIssues);
        var localization = cache.Localize(content, keys);
        issues.AddRange(localization.Issues);
        var result = new List<QuestBoardQuest>();
        foreach (var (key, quest) in entries)
        {
            var id = RequiredText(quest, "id");
            var type = RequiredText(quest, "type");
            var dungeon = RequiredText(quest, "dungeon");
            var level = RequiredInt(quest, "difficulty");
            var length = RequiredInt(quest, "length");
            var isPlot = RequiredBool(quest, "is_plot_quest");
            var goalIds = SavedStrings(quest, "goal_ids");
            var objectives = goalIds.Select(goalId =>
            {
                if (!goals.TryGetValue(HashSaved(goalId), out var goal))
                    issues.Add(EditorText.Format("QuestBoard_UnresolvedGoal", id, goalId));
                else if (goal.Error is { } error) issues.Add(error);
                else return DescribeGoal(goalId, goal, localization, monsterSharedHealth);
                return new BilingualContentName(goalId, goalId);
            }).ToArray();
            var rewards = rewardsByQuest[key].Select(saved =>
            {
                var rewardType = RequiredText(saved.Item, "type");
                var rewardId = JsonSupport.ReadRawString(saved.Item, "id");
                var rarity = string.Empty;
                if (rewardType == "trinket")
                {
                    if (trinkets.TryGetValue(HashSaved(rewardId), out var trinket))
                    {
                        rewardId = trinket.Id;
                        rarity = trinket.Rarity;
                    }
                    else issues.Add(CatalogIssueCode.QuestTrinket + rewardId);
                }
                var icon = $"panels/icons_equip/{rewardType}/inv_{rewardType}+{rewardId}.png";
                if (rewardType == "gold" && rewardId.Length == 0) icon = "panels/icons_equip/gold/inv_gold+_3.png";
                return new QuestBoardReward(rewardType, rewardId, saved.Amount, icon, rarity,
                    localization.GetInventoryItemName(rewardType, rewardId), saved.Recovery);
            }).ToArray();
            var identity = LocalizationIdentity(quest);
            result.Add(new(key, id, type, dungeon, level, length, isPlot, goalIds,
                localization.GetQuestText("town_quest_name_" + identity),
                localization.GetQuestText("town_quest_description_" + identity),
                new(string.Join("\n", objectives.Select(text => text.Chinese)),
                    string.Join("\n", objectives.Select(text => text.English))), rewards)
            {
                Category = ReadCategory(type, goalIds, goals),
                Firewood = camping[key].Count,
                HasRandomCamping = camping[key].IsRandom,
                LocalizedCampingTooltip = localization.GetQuestText(CampingKey(camping[key])),
                IconPath = QuestArt + $"quest_select_{type}_{level}.png",
                LengthIconPath = QuestArt + $"quest_select_length_{(isPlot ? "plot" : "generated")}_{length}.png"
            });
        }
        return new(content.Profile.ProfileDirectory, sourceSha256, result,
            regions.Select(region => region with { LocalizedName = localization.GetQuestText("dungeon_name_" + region.Id) }).ToArray(),
            new Dictionary<string, string>(), issues.Distinct(StringComparer.Ordinal).ToArray()) { Layout = definitions.Layout };
    }

    private static string LocalizationIdentity(JsonObject quest) => RequiredBool(quest, "is_plot_quest")
        ? RequiredText(quest, "id")
        : string.Join("+", new[] { RequiredText(quest, "type"), RequiredInt(quest, "length").ToString(CultureInfo.InvariantCulture),
            RequiredText(quest, "dungeon") }.Concat(SavedStrings(quest, "goal_ids")));

    private static string RequiredText(JsonObject node, string name) => node[name]?.GetValue<string>()
        ?? throw new InvalidDataException(EditorText.Format("QuestLog_MissingField", name));
    private static int RequiredInt(JsonObject node, string name) => JsonSupport.ReadInt(node, name)
        ?? throw new InvalidDataException(EditorText.Format("QuestLog_Integer", name));
    private static bool RequiredBool(JsonObject node, string name) => node[name]?.GetValue<bool>()
        ?? throw new InvalidDataException(EditorText.Format("QuestLog_MissingField", name));
    private static string[] SavedStrings(JsonObject node, string name) => node[name] is JsonArray list
        ? list.Select(value => value?.GetValue<string>() ?? throw new InvalidDataException(EditorText.Format("QuestLog_Entry", name))).ToArray()
        : throw new InvalidDataException(EditorText.Format("QuestLog_Array", name));
    private static uint HashSaved(string id) => NativeInventoryIdentity.HashSavedField(id);
    private static string Text(JsonElement node, string name) => NativeJsonReader.ReadCString(node, name);
    private static JsonElement Child(JsonElement node, string name) => NativeJsonReader.TryGetProperty(node, name, out var child) ? child : default;

    private static void AddGoalKeys(BoardGoal goal, HashSet<string> keys)
    {
        keys.Add("town_quest_goal_start_plural_" + goal.Type);
        keys.Add("town_quest_goal_start_single_" + goal.Type);
        foreach (var monster in goal.Monsters) keys.Add(ContentLocalizationCatalog.GetMonsterNameKey(monster));
        keys.Add(ContentLocalizationCatalog.GetCurioTitleKey(goal.Curio));
        foreach (var key in ContentLocalizationCatalog.GetInventoryItemKeys(goal.ItemType, goal.ItemId)) keys.Add(key);
    }

    private static BilingualContentName DescribeGoal(string id, BoardGoal goal, ContentLocalizationCatalog localization,
        IReadOnlyDictionary<uint, uint> monsterSharedHealth)
    {
        var type = goal.Type;
        var amount = goal.Amount;
        BilingualContentName target = BilingualContentName.Empty;
        if (type == "gather")
            target = WithFallback(localization.GetInventoryItemName(goal.ItemType, goal.ItemId), goal.ItemId);
        else if (type == "activate") target = WithFallback(localization.GetCurioTitle(goal.Curio), goal.Curio);
        else if (type == "kill_monster")
        {
            var targets = goal.Monsters;
            var groups = targets.Select(NativeResourceIdentity.HashCString).Where(monsterSharedHealth.ContainsKey)
                .Select(hash => monsterSharedHealth[hash]).ToArray();
            // Native includes zero in the set, then additionally counts every
            // ungrouped monster, and caps the requested amount at that total.
            var count = groups.Distinct().Count() + groups.Count(group => group == 0);
            amount = Math.Min(unchecked((uint)(int)amount), (uint)count);
            if (targets.LastOrDefault() is { } monster)
                target = WithFallback(localization.GetMonsterName(monster), monster);
        }
        // Survival's single/plural keys mean finite/endless, not one/many enemies.
        var single = type != "kill_monster" && (type == "survival" ? amount != 0 : amount == 1);
        var template = localization.GetQuestText($"town_quest_goal_start_{(single ? "single" : "plural")}_{type}");
        var plural = localization.GetQuestText("town_quest_goal_start_plural_" + type);
        var supportsPercentage = SupportsPercentage(type);
        var number = (supportsPercentage && amount == 0 ? goal.Percentage * 100 : amount).ToString("0", CultureInfo.InvariantCulture);
        string Format(string text, string alternate, string targetText, string language)
        {
            if (text.Length == 0) text = alternate;
            text = Regex.Replace(text, @"\{\?[^}]*\}", string.Empty);
            var hasNumber = false;
            text = Regex.Replace(text, @"%%|%[-+0-9.]*[dfs]", match =>
            {
                if (match.Value == "%%") return "%";
                if (match.Value.EndsWith('s')) return targetText;
                hasNumber = true;
                return number;
            });
            // A localized template can express either a count or a percentage for the same goal type.
            if (supportsPercentage && (!hasNumber || (amount == 0) != (text.Contains('%') || text.Contains('％'))))
            {
                var key = (type, amount) switch
                {
                    ("explore_room", 0) => "QuestBoard_ExploreRoomPercentage",
                    ("explore_room", 1) => "QuestBoard_ExploreOneRoom",
                    ("explore_room", _) => "QuestBoard_ExploreRooms",
                    ("battle", 0) => "QuestBoard_BattlePercentage",
                    ("battle", 1) => "QuestBoard_OneBattle",
                    ("battle", _) => "QuestBoard_Battles",
                    (_, 0) => "QuestBoard_RoomBattlePercentage",
                    (_, 1) => "QuestBoard_OneRoomBattle",
                    _ => "QuestBoard_RoomBattles"
                };
                return EditorText.Format(CultureInfo.GetCultureInfo(language), key, number);
            }
            return text.Length == 0 ? id : text;
        }
        return new(Format(template.Chinese, plural.Chinese, target.Chinese, "zh-CN"),
            Format(template.English, plural.English, target.English, "en"));
    }

    private static BilingualContentName WithFallback(BilingualContentName name, string id) =>
        new(name.Chinese.Length > 0 ? name.Chinese : name.English.Length > 0 ? name.English : id,
            name.English.Length > 0 ? name.English : name.Chinese.Length > 0 ? name.Chinese : id);
}
