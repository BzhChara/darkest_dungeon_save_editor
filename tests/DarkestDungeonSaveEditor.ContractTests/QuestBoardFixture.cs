using DarkestDungeonSaveEditor.Core;

// Menu and layout tests publish these through the same snapshot and template APIs as a profile load.
internal static class QuestBoardFixture
{
    internal static IReadOnlyList<QuestBoardRegionSnapshot> Regions { get; } =
    [
        new("crypts", 940, 220, 4, new("遗迹", "Ruins")),
        new("weald", 1000, 525, 4, new("荒野", "Weald")),
        new("warrens", 815, 400, 4, new("兽窟", "Warrens")),
        new("cove", 1260, 400, 4, new("海湾", "Cove")),
        new("darkestdungeon", 1260, 100, 4, new("极暗地牢", "Darkest Dungeon")),
        new("town", 1260, 750, 4, new("小镇", "Hamlet")),
        new("courtyard", 570, 330, 4, new("庭院", "Courtyard")),
        new("farm", 570, 600, 4, new("农庄", "Farmstead"))
    ];

    internal sealed record Choice(string Kind, int Difficulty = 1, int Length = 1, string? PlotId = null)
    {
        public string Id => PlotId ?? $"generated_{Kind}_{Difficulty}_{Length}";
        public bool IsGenerated => PlotId is null;
        public string NativeType => Kind switch
        {
            "darkest" or "courtyard" or "invasion" or "recovery" => "kill_boss",
            "darkest_beacons" or "courtyard_intro" => "inventory_activate",
            "darkest_portal" => "activate",
            _ => Kind
        };
        private string Icon => Kind switch
        {
            "courtyard" => "plot_crimson_court_1",
            "recovery" => Id,
            _ => NativeType
        };

        public QuestBoardQuest ToQuest(string region, string slot) =>
            new(slot, Id, NativeType, region, Difficulty, Length, !IsGenerated, [], Name,
                new("探索这片区域，查明未知房间与通路。", "Scout the region and chart its unexplored passages."),
                new("探索 90% 的房间。", "Explore 90% of rooms."), Rewards(Kind == "recovery"))
            {
                Category = QuestBoardCategories.FromNativeType(NativeType),
                Firewood = IsGenerated || Kind is "kill_boss" or "darkest" ? Length - 1 : 0,
                IconPath = "campaign/town/quest_select/" + (Icon.StartsWith("plot_", StringComparison.Ordinal)
                    ? $"quest_select_{Icon}.png" : $"quest_select_{Icon}_{Difficulty}.png"),
                LengthIconPath = $"campaign/town/quest_select/quest_select_length_{(IsGenerated ? "generated" : "plot")}_{Length}.png"
            };

        private BilingualContentName Name => Kind switch
        {
            "explore" => new("探索", "Scout"),
            "cleanse" => new("肃清", "Cleanse"),
            "gather" => new("收集", "Gather"),
            "inventory_activate" => new("激活", "Activate"),
            "kill_boss" => new("击败首领", "Defeat the boss"),
            "recovery" => new("找回丢失的饰品", "Recover lost trinkets"),
            "darkest" => new("我们就是火焰", "We Are the Flame"),
            "darkest_beacons" => new("照亮前路", "Lighting the Way"),
            "darkest_portal" => new("巨怪之胃", "Belly of the Beast"),
            "courtyard_intro" => new("焚烧虫巢", "Burn the hives"),
            "invasion" => new("狼群叩门", "Wolves at the Door"),
            "courtyard" => new("击败男爵", "Defeat the Baron"),
            "wave" => new("农庄远征", "Farmstead expedition"),
            _ => throw new ArgumentOutOfRangeException(nameof(Kind))
        };
    }

    private static QuestBoardReward[] Rewards(bool recovery)
    {
        var rewards = new List<QuestBoardReward>
        {
            new("gold", "", 3000, "panels/icons_equip/gold/inv_gold+_3.png", "", BilingualContentName.Empty, false),
            new("heirloom", "crest", 6, "panels/icons_equip/heirloom/inv_heirloom+crest.png", "", BilingualContentName.Empty, false)
        };
        var trinkets = new[] { ("accuracy_stone", "very_common"), ("tough_ring", "very_rare"),
            ("speed_stone", "common"), ("stunning_satchel", "common") };
        foreach (var (id, rarity) in trinkets.Take(recovery ? trinkets.Length : 1))
            rewards.Add(new("trinket", id, 1, $"panels/icons_equip/trinket/inv_trinket+{id}.png",
                rarity, BilingualContentName.Empty, recovery));
        return rewards.ToArray();
    }

    internal static (QuestBoardSnapshot Snapshot, QuestBoardEditCatalog Catalog) Build(string root, string? game)
    {
        var quests = Samples().Select((sample, index) => sample.Choice.ToQuest(sample.RegionId, $"slot-{index}")).ToArray();
        var templates = Regions.SelectMany(region => Choices(region.Id).Select(choice =>
            new QuestBoardTemplate($"{region.Id}/{choice.Id}", choice.ToQuest(region.Id, ""), ""))).ToArray();
        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        if (game is not null)
        {
            foreach (var provider in new[] { game, Path.Combine(game, "dlc/580100_crimson_court/features/crimson_court"),
                         Path.Combine(game, "dlc/735730_color_of_madness") })
            foreach (var folder in new[] { "campaign/town/quest_select", "panels/icons_map", "panels/icons_equip/gold",
                         "panels/icons_equip/heirloom", "panels/icons_equip/trinket" })
            {
                var path = Path.Combine(provider, folder);
                if (!Directory.Exists(path)) continue;
                foreach (var file in Directory.EnumerateFiles(path, "*.png"))
                    images.TryAdd(folder + "/" + Path.GetFileName(file), file);
            }
        }
        return (new(root, "fixture-hash", quests, Regions, images, []),
            new QuestBoardEditCatalog(templates, images, []) { Regions = Regions });
    }

    internal static IReadOnlyList<Choice> Choices(string region)
    {
        if (region == "darkestdungeon") return
        [
            new("darkest", 6, 2, "plot_darkest_dungeon_1"),
            new("darkest_beacons", 6, 3, "plot_darkest_dungeon_2"),
            new("darkest_portal", 6, 4, "plot_darkest_dungeon_3")
        ];
        if (region == "town") return [new("invasion", 6, 1, "plot_town_invasion_0")];
        if (region == "courtyard") return
        [
            new("courtyard_intro", 1, 1, "plot_crimson_court_0"),
            new("courtyard", 3, 5, "plot_crimson_court_1")
        ];
        if (region == "farm") return
        [
            new("wave", 1, 1, "plot_color_of_madness_0"),
            new("wave", 3, 2, "plot_color_of_madness_1"),
            new("wave", 6, 3, "plot_color_of_madness_2")
        ];
        var boss = region switch
        {
            "crypts" => "necromancer",
            "weald" => "hag",
            "warrens" => "swine_prince",
            "cove" => "siren",
            _ => throw new ArgumentOutOfRangeException(nameof(region))
        };
        var choices = new List<Choice>();
        foreach (var level in new[] { 1, 3, 5 })
        {
            foreach (var kind in new[] { "explore", "cleanse" })
                foreach (var length in new[] { 1, 2, 3 }) choices.Add(new(kind, level, length));
            choices.Add(new("gather", level, 2));
            choices.Add(new("inventory_activate", level, 2));
            choices.Add(new("kill_boss", level, 2, $"plot_kill_{boss}_{(level + 1) / 2}"));
            if (region == "weald") choices.Add(new("recovery", level, 1, $"plot_trinket_retention_{(level - 1) / 2}"));
        }
        return choices;
    }

    internal static (string RegionId, Choice Choice)[] Samples() =>
    [
        ("crypts", new("explore")),
        ("crypts", new("cleanse", 3, 2)),
        ("crypts", new("kill_boss", 5, 2, "plot_kill_necromancer_3")),
        ("weald", new("gather", 3, 2)),
        ("weald", new("recovery", 5, 1, "plot_trinket_retention_2")),
        ("warrens", new("cleanse", 1, 1)),
        ("cove", new("inventory_activate", 3, 2)),
        ("cove", new("explore", 5, 3)),
        ("darkestdungeon", new("darkest", 6, 2, "plot_darkest_dungeon_1")),
        ("town", new("invasion", 6, 1, "plot_town_invasion_0")),
        ("courtyard", new("courtyard", 3, 5, "plot_crimson_court_1")),
        ("farm", new("wave", 6, 3, "plot_color_of_madness_2"))
    ];
}
