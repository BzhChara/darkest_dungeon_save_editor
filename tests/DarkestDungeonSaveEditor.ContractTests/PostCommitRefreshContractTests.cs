internal static partial class ContractSuite
{
    private static async Task VerifyPostCommitRefreshAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Sources[0].Directory;
        var profile = f.Content.Profile;
        var codec = DsonSaveCodec.CreateNative();
        WriteMultiMash(game, "inventory/main.inventory.system_configs.darkest",
            "inventory_system_config: .type trinket_storage .max_slots 100\n");
        var board = f.Saves["persist.quest.json"];
        board["base_root"]!["quests"] = new JsonObject();
        await codec.EncodeAsync(WriteMultiMash(root, "empty-board.json", board.ToJsonString()),
            Path.Combine(profile.ProfileDirectory, "persist.quest.json"), null);
        File.WriteAllText(profile.RaidSavePath, "{}"); // Town profiles may retain an inactive expedition.
        var quantities = await LoadQuantityCatalogAsync(f.Content, codec);
        var reader = new ProfileCatalogSnapshotReader(f.Content, quantities, codec, game, null, null, root);
        var original = await reader.ReadAsync();
        var snapshot = original;
        async Task Publish(ProfileCatalogCommit commit)
        {
            snapshot = await reader.RefreshCommittedAsync(commit, snapshot.FileHashes)
                ?? throw new InvalidOperationException("Could not publish " + string.Join(",", commit.Files.Select(file => file.FileName)));
            var next = await reader.ReadAsync(refreshContent: true);
            Assert(ProfileCatalogSnapshotReader.HashesEqual(snapshot.FileHashes, ProfileCatalogSnapshotReader.CaptureHashes(profile)) &&
                ReferenceEquals(next.QuantityItems, snapshot.QuantityItems) && ReferenceEquals(next.QuestBoard, snapshot.QuestBoard),
                "A successful local refresh must also advance the cache used by the next explicit check.");
        }

        var trinkets = TrinketCatalog.Load(f.Content);
        var trinket = await f.Service.PrepareTrinketEditAsync(profile, trinkets.Trinkets.Single(t => t.Id == "quest_prize"),
            1, trinkets.Storage, f.Content);
        var trinketCommit = new ProfileCatalogCommit(await f.Service.CommitAsync(trinket)) { TrinketOnly = true };
        await Publish(trinketCommit);
        Assert(ReferenceEquals(snapshot.QuantityItems.Items, original.QuantityItems.Items) &&
            snapshot.QuantityItems.SourceSaveSha256 == snapshot.FileHashes["persist.estate.json"] &&
            await reader.RefreshCommittedAsync(trinketCommit, snapshot.FileHashes) is null,
            "A trinket updates the estate hash once without rebuilding item rows or accepting an old commit.");

        var heroes = HeroClassCatalog.Load(f.Content);
        var candidate = StagecoachHeroCandidateFactory.Generate(heroes, heroes.HeroClasses.Single(h => h.Id == "progression"), 25, 1, []);
        var hero = await f.Service.PrepareStagecoachHeroEditAsync(profile, candidate, heroes, f.Content);
        var beforeHero = snapshot;
        await Publish(new ProfileCatalogCommit(await f.Service.CommitAsync(hero)));
        Assert(ReferenceEquals(snapshot.QuestBoard, beforeHero.QuestBoard) &&
            ReferenceEquals(snapshot.QuantityItems, beforeHero.QuantityItems),
            "Recruitment must adopt the three verified files without replacing unrelated pages.");

        var events = TownEventCatalog.Load(f.Content);
        async Task ApplyEvent(string id)
        {
            var edit = await f.Service.PrepareTownEventEditAsync(profile, events.Events.Single(e => e.Id == id), f.Content);
            await Publish(new ProfileCatalogCommit(await f.Service.CommitAsync(edit)));
        }
        await ApplyEvent("test_bonus_currency");
        Assert(snapshot.QuantityItems.Items.Single(item => item.DisplayId == "gold").CurrentAmount == 125 &&
            snapshot.QuantityItems.Issues.Count(issue => CatalogIssueCode.Code(issue) == CatalogIssueCode.TownRaidResidue) == 1 &&
            ReferenceEquals(snapshot.QuestBoard, original.QuestBoard),
            "The event grant must reach the wallet without reloading the board or losing the town raid notice.");
        var wallet = snapshot.QuantityItems;
        await ApplyEvent("test_plot_quest");
        Assert(snapshot.QuestBoard!.Quests.Any(q => q.Id == "event_plot") && ReferenceEquals(wallet, snapshot.QuantityItems),
            "A quest added by the event must refresh the board without touching the wallet.");
        Console.WriteLine("PASS: local trinket, three-file hero, event wallet/board updates and consecutive preflights.");
    }
}
