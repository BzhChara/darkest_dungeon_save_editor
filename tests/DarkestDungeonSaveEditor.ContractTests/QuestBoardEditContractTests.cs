using System.Security.Cryptography;
using System.Text.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    public static async Task RunQuestBoardEditsAsync(string repositoryRoot, string? nativeProfile = null)
    {
        var root = Path.Combine(repositoryRoot, "artifacts", "quest-board-edits-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (nativeProfile is not null) { await RunNativeQuestBoardEditsAsync(root, nativeProfile); return; }
        var fixture = await BuildTownEventFixtureAsync(Path.Combine(root, "fixture"));
        var game = fixture.Content.Sources[0].Directory;
        WriteMultiMash(game, "inventory/board.inventory.items.darkest",
            $"inventory_item: .type quest_item .id {new string('g', 63)} .base_stack_limit 1\n");
        WriteMultiMash(game, "dungeons/weald/weald.dungeon.json", """{"requires_quest_to_display":false}""");
        WriteMultiMash(game, "campaign/quest/board.quest.types.json", """
        {"types":[{"id":"explore","goal_lists":[{"dungeon":"all","goals":[["explore_all_rooms"]]},
          {"dungeon":"weald","goals":[["regional_goal"]]}]},{"id":"kill_boss","goal_lists":[]},
          {"id":"explore","goal_lists":[{"dungeon":"all","goals":[["discarded"]]}]}],
         "goals":[{"id":"explore_all_rooms","type":"explore_room","data":{"percentage":0.9}},
          {"id":"regional_goal","type":"activate","data":{"amount":1}},{"id":"kill_board_boss","type":"kill_monster","data":{"amount":1}}]}
        """);
        // Reduced shipped generation tables. The extra region goal and locked
        // plot below are explicit synthetic controls, not claimed live Mod cases.
        WriteMultiMash(game, "campaign/quest/board.quest.generation.json", """
        {"generation":{
          "type":{"available_quests_table":[{"dungeon":"weald","generated_quest_table":[[
            {"type":"explore","length":1,"chance":1,"difficulty_override":0},{"type":"explore","length":2,"chance":1}]]}]},
          "rewards":{"item_table":[[],[[],[{"type":"gold","id":"","amount":2000},{"type":"gold","id":"","amount":1000}],[{"type":"gold","id":"","amount":4500}]]],
            "resolve_xp_table":[[],[0,2,3]],"heirloom_type_map":[{"dungeon":"weald","types":["crest"]}],
            "heirloom_amount_table":[{"type":"crest","amounts":[[],[0,3,5]]}],
            "trinket_chance_table":[{"rarity":"common","chances":[[],[0,1,1]]}]}}}
        """);
        // A separate generation file can supply the levels for earlier regions.
        WriteMultiMash(game, "campaign/quest/z_levels.quest.generation.json", """
        {"generation":{"difficulty":{"generated_resolve_level_difficulties":[{"difficulty":1,"resolve_levels":[0,1,2]}]}}}
        """);
        WriteMultiMash(game, "trinkets/board.rarities.trinkets.json", """{"rarities":[{"id":"event_rarity","award_category":"quest"},{"id":"common","award_category":"universal"}]}""");
        WriteMultiMash(game, "campaign/quest/board.quest.plot_quests.json", """
        {"plot_quests":[{"id":"locked_board_plot","is_enabled":false,"is_repeatable":false,"plot_quest_dependency":"uncompleted",
          "is_started_by_event":true,"highest_hero_resolve_level_dependency":6,"dungeon_level":7,
          "additional_trinket_completion_rewards":[{"rarity":"event_rarity","amount":1},{"rarity":"event_rarity","amount":1}],
          "quest":{"is_plot_quest":true,"type":"kill_boss","dungeon":"weald","difficulty":5,"length":3,"goal_ids":["kill_board_boss"],
            "completion_reward":{"resolve_xp":16,"items_definition":{"items":{"0":{"id":"","type":"gold","amount":15000},
              "1":{"id":"quest_prize","type":"trinket","amount":1},"2":{"id":"quest_prize","type":"trinket_unlock","amount":3},
              "3":{"id":"old_owned","type":"trinket","amount":1}}}},
            "threshold_rewards":{"2":{"items_definition":{"items":{"0":{"id":"","type":"gold","amount":400}}},
              "additional_threshold_trinket_rewards":{"1":{"chance_of_loot":1.0,"rarity_table":{"3":{"rarity":"common","chance":0.5}}}}}}}},
         {"id":"recover_board_plot","trinket_retention_count":8,"trinket_retention_minimum_rarity":"event_rarity",
          "quest":{"is_plot_quest":true,"type":"kill_boss","dungeon":"weald","difficulty":3,"length":1,"goal_ids":["kill_board_boss"]}},
         {"id":"invalid_board_plot","quest":{"is_plot_quest":true,"type":"missing_type","dungeon":"weald","difficulty":1,"length":1,"goal_ids":[]}},
         {"id":"missing_reward_plot","quest":{"is_plot_quest":true,"type":"kill_boss","dungeon":"weald","difficulty":1,"length":1,"goal_ids":["kill_board_boss"],
           "completion_reward":{"items_definition":{"items":{"0":{"type":"trinket","id":"missing_reward","amount":1}}}}}}]}
        """);
        var document = fixture.Saves["persist.quest.json"];
        document["base_root"]!["quests"] = new JsonObject
        {
            ["0"] = BoardTestQuest("generated_0"), ["1"] = BoardTestQuest("generated_1"), ["2"] = BoardTestQuest("generated_2")
        };
        var profile = fixture.Content.Profile;
        var codec = DsonSaveCodec.CreateNative();
        async Task Save(string name, JsonObject value) => await codec.EncodeAsync(
            WriteMultiMash(root, "inputs/" + name, value.ToJsonString()), Path.Combine(profile.ProfileDirectory, name), null);
        await Save("persist.quest.json", document);
        var original = ProfileFilesHash(profile.ProfileDirectory);
        var catalog = QuestBoardEditCatalog.Load(fixture.Content);
        Assert(catalog.Templates.Count >= 5, "Board catalog includes native-shaped generated and plot definitions.");
        Assert(catalog.Templates.Where(item => !item.Quest.IsPlotQuest).All(item => item.Quest.Difficulty == 1),
            "An explicit zero difficulty override and an omitted override both retain generated difficulty, as in the native branch.");
        Assert(catalog.Templates.Single(item => item.Quest.Id == "invalid_board_plot").UnavailableReason.Length > 0,
            "Keep the unresolved type in the catalog for diagnostics.");
        var excluded = catalog.Templates.Single(item => item.Quest.Id == "missing_reward_plot");
        Assert(excluded.UnavailableReason.Contains("missing_reward") &&
               catalog.Issues.Contains(EditorText.Format("QuestBoard_ExcludedTemplate", excluded.Quest.Id, excluded.UnavailableReason)),
            "A skipped template must log its quest and missing reward ID.");
        var ordinary = catalog.Templates.Single(item => !item.Quest.IsPlotQuest && item.Quest.Length == 1);
        Assert(ordinary.Quest.Difficulty == 1 && ordinary.Quest.GoalIds.SequenceEqual(new[] { "explore_all_rooms", "regional_goal" }),
            "Use levels across files and concatenate all and regional goals from the first matching type.");
        await VerifyQuestDefinitionIsolationAsync(fixture.Content, fixture.Service, catalog, original["persist.quest.json"]);
        var locked = catalog.Templates.Single(item => item.Quest.Id == "locked_board_plot");
        VerifyBoardTrinketReuse(fixture, locked.Key);
        var identitySaves = fixture.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        var existing = identitySaves["persist.quest.json"]["base_root"]!["quests"]!.AsObject();
        Assert(TownEventInitializer.Hash("h0nerated_0") == TownEventInitializer.Hash("generated_0"), "Expected a native ID alias.");
        existing["0"]!["id"] = "h0nerated_0";
        var identityMaker = new TownEventInitializer(fixture.Content, 13);
        var next = identityMaker.CreateBoardQuest(identitySaves, ordinary.Key, []);
        Assert(next["id"]!.GetValue<string>() == "generated_3" && ReferenceEquals(existing["3"], next),
            "A generated task must skip both aliases and exact IDs and return the inserted row.");
        identityMaker.CreateBoardQuest(identitySaves, locked.Key, []);
        var duplicate = CaptureSaveFailure(() => identityMaker.CreateBoardQuest(identitySaves, locked.Key, []));
        Assert(duplicate is InvalidOperationException && duplicate.Message == EditorText.Format("QuestBoard_Duplicate", locked.Quest.Id)
            && existing.Count == 5, "A repeated manual plot must leave the board unchanged.");
        await VerifyBoardPreviewReadsAsync(fixture, locked.Key, original["persist.quest.json"]);
        await VerifyQuestRewardInventoryAsync(fixture, ordinary.Key, locked.Key, original["persist.quest.json"]);
        var deleted = await fixture.Service.PrepareQuestBoardEditAsync(profile, new(QuestBoardEditKind.Delete, original["persist.quest.json"], "1"), fixture.Content);
        Assert(deleted.Preview is { Previous.Id: "generated_1", Result: null }, "Deletion previews only the previous quest.");
        foreach (var directory in new[] { "source", "decoded" })
            Assert(Directory.GetFiles(Path.Combine(deleted.WorkspaceDirectory, directory)).Select(Path.GetFileName)
                .Order(StringComparer.Ordinal).SequenceEqual(["persist.game.json", "persist.quest.json"]),
                "A deletion only needs the game and quest documents.");
        var staleTown = new Dictionary<string, string?>(deleted.SourceHashes) { ["persist.town.json"] = new string('0', 64) };
        var staleDependency = await CaptureSaveFailureAsync(() => fixture.Service.CommitAsync(deleted with { SourceHashes = staleTown }));
        Assert(deleted.SourceHashes.Count == 5 && staleDependency.Message == EditorText.Get("QuestBoard_SaveChanged"),
            "Skipped ownership documents are still guarded at commit.");
        var staleHashes = new Dictionary<string, string?>(deleted.SourceHashes) { ["persist.game.json"] = new string('0', 64) };
        var staleBoard = await CaptureSaveFailureAsync(() => fixture.Service.CommitAsync(deleted with { SourceHashes = staleHashes }));
        Assert(staleBoard is InvalidOperationException && staleBoard.Message == EditorText.Get("QuestBoard_SaveChanged"),
            "The main save must match both the active content and the prepared board guard.");
        Assert(ProfileFilesHash(profile.ProfileDirectory).OrderBy(pair => pair.Key).SequenceEqual(original.OrderBy(pair => pair.Key)), "Preparing a deletion never changes the profile.");
        var proposal = JsonSupport.ReadObject(deleted.File.ProposedDecodedPath);
        Assert(proposal["base_root"]!["quests"]!.AsObject().Select(pair => pair.Key).SequenceEqual(new[] { "0", "2" }) &&
            JsonNode.DeepEquals(proposal["base_root"]!["quests"]!["2"], document["base_root"]!["quests"]!["2"]) &&
            proposal["base_root"]!["plot_quest_total"]!.GetValue<int>() == 77,
            "Deletion preserves other entries, slot identities and plot definition bookkeeping.");
        var reader = new ProfileCatalogSnapshotReader(fixture.Content, codec, game, null, null, root);
        var initial = await reader.ReadAsync();
        var result = await fixture.Service.CommitAsync(deleted);
        VerifySaveJournal(result.BackupDirectory, "edit-quest-board");
        var updated = await reader.RefreshCommittedAsync(new ProfileCatalogCommit(result), initial.FileHashes);
        Assert(updated?.QuestBoard?.Quests.Count == 2 &&
            updated.QuestBoard.SourceSha256 == updated.FileHashes["persist.quest.json"] &&
            ReferenceEquals(updated.QuantityItems, initial.QuantityItems) &&
            ReferenceEquals(updated.QuestBoard, (await reader.ReadAsync(refreshContent: true)).QuestBoard),
            "A board deletion must publish its new quests and artwork and keep the next preflight unchanged.");
        Assert(File.Exists(Path.Combine(result.BackupDirectory, "persist.quest.json")), "Quest commits keep the original full-profile backup.");
        foreach (var pair in original.Where(pair => pair.Key != "persist.quest.json"))
            Assert(ProfileFilesHash(profile.ProfileDirectory)[pair.Key] == pair.Value, "Deletion changes only the quest save: " + pair.Key);
        var created = await fixture.Service.PrepareQuestBoardEditAsync(profile,
            new(QuestBoardEditKind.Create, ProfileFilesHash(profile.ProfileDirectory)["persist.quest.json"], TemplateKey: ordinary.Key), fixture.Content);
        Assert(created.Preview.Previous is null && created.Preview.Result is { Id: "generated_1", Difficulty: 1, Length: 1 } &&
            created.Preview.Result.Rewards.Where(item => item.Type == "gold").Select(item => item.Amount).SequenceEqual([3000]) &&
            created.Preview.Result.Rewards.Any(item => item.Id == "crest" && item.Amount == 3),
            "Generated quests combine empty-ID gold in the selected reward cell and keep the rolled heirloom separate.");
        var replacement = await fixture.Service.PrepareQuestBoardEditAsync(profile,
            new(QuestBoardEditKind.Replace, created.File.OriginalSha256, "0", locked.Key), fixture.Content);
        var proposedBoard = JsonSupport.ReadObject(replacement.File.ProposedDecodedPath)["base_root"]!["quests"]!.AsObject();
        var items = proposedBoard["0"]!["completion_reward"]!["items_definition"]!["items"]!.AsObject();
        Assert(items.Count == 4 && items["1"]!["id"]!.GetValue<string>() == "quest_prize" &&
            items["1"]!["type"]!.GetValue<string>() == "trinket" && items["1"]!["amount"]!.GetValue<int>() == 3 &&
            items["3"]!["id"]!.GetValue<string>() == "old_owned" &&
            replacement.Preview.Result!.Rewards.Select(item => (item.Type, item.Id, item.Amount)).SequenceEqual(
                [("gold", "", 15000), ("trinket", "quest_prize", 3), ("trinket_unlock", "quest_prize", 3), ("trinket", "old_owned", 1)]),
            "Fixed and repeated limit-one draws share the first matching slot in the save and preview. Type and ID both matter.");
        var threshold = proposedBoard["0"]!["threshold_rewards"]!["2"]!;
        Assert(threshold["items_definition"]!["items"]!["0"]!["amount"]!.GetValue<int>() == 400 &&
            threshold["additional_threshold_trinket_rewards"]!["1"]!["rarity_table"]!["3"]!["rarity"]!.GetValue<string>() == "common",
            "A plot reward keeps its numbered thresholds and nested rarity slots through the binary preview.");
        Assert(replacement.Preview.Previous?.Id == "generated_0" && replacement.Preview.Result?.Id == "locked_board_plot" &&
            proposedBoard.Select(pair => pair.Key).SequenceEqual(new[] { "0", "2" }),
            "Manual replacement bypasses natural eligibility and preserves board position.");
        var initializer = new TownEventInitializer(fixture.Content, 13);
        var copies = fixture.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        var generationPath = Path.Combine(game, "campaign", "quest", "board.quest.generation.json");
        var generation = File.ReadAllText(generationPath);
        var limited = JsonNode.Parse(generation)!;
        limited["generation"]!["rewards"]!["trinket_chance_table"]![0]!["rarity"] = "event_rarity";
        File.WriteAllText(generationPath, limited.ToJsonString());
        bool RollPrize() => initializer.CreateBoardQuest(copies, ordinary.Key, [])["completion_reward"]!["items_definition"]!["items"]!
            .AsObject().Any(item => item.Value!["id"]!.GetValue<string>() == "quest_prize");
        Assert(RollPrize() && !RollPrize(), "A new quest roll must count the previous quest's limited trinket reward.");
        File.WriteAllText(generationPath, generation);
        copies["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!["0"] =
            new JsonObject { ["type"] = "trinket", ["id"] = "old_owned", ["amount"] = 1, ["added_buffs"] = 7 };
        var recovery = initializer.CreateBoardQuest(copies, catalog.Templates.Single(item => item.Quest.Id == "recover_board_plot").Key, []);
        Assert(recovery["completion_reward"]!["trinket_retention_ids"]!["items"]!.AsObject().Count == 1 &&
            recovery["completion_reward"]!["trinket_retention_ids"]!["items"]!["0"]!["added_buffs"]!.GetValue<int>() == 7 &&
            copies["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!.AsObject().Count == 1,
            "Manual recovery bypasses eight-item threshold, copies the one actual loss intact, and does not consume it.");
        await AssertBoardRejectedAsync(() => fixture.Service.CommitAsync(deleted), "Stale board preview must be rejected.");
        var questHash = ProfileFilesHash(profile.ProfileDirectory)["persist.quest.json"];
        fixture.Service.AfterTargetReplace = _ => throw new IOException("Injected replacement failure");
        await AssertBoardRejectedAsync(() => fixture.Service.CommitAsync(replacement), "An interrupted commit must recover.");
        fixture.Service.AfterTargetReplace = null;
        Assert(ProfileFilesHash(profile.ProfileDirectory)["persist.quest.json"] == questHash, "Commit recovery restores the original quest save.");
        await VerifyBoardBackupChecksAsync(root, codec, replacement, Path.Combine(game, "campaign/quest/board.quest.types.json"));
        File.AppendAllText(Path.Combine(game, "campaign/quest/board.quest.types.json"), "\n");
        await AssertBoardRejectedAsync(() => fixture.Service.CommitAsync(created), "Changed resources invalidate a prepared board.");
        File.WriteAllText(generationPath, File.ReadAllText(generationPath).Replace("\"crest\"", "\"missing_crest\"", StringComparison.Ordinal));
        var missingReward = await CaptureSaveFailureAsync(() => fixture.Service.PrepareQuestBoardEditAsync(profile,
            new(QuestBoardEditKind.Create, questHash, TemplateKey: ordinary.Key), fixture.Content));
        Assert(missingReward is InvalidDataException &&
            missingReward.Message == EditorText.Format("QuestBoard_MissingItem", "heirloom", "missing_crest") &&
            ProfileFilesHash(profile.ProfileDirectory)["persist.quest.json"] == questHash,
            "A rolled reward must resolve before a generated quest preview can be written.");
        var boardSnapshot = QuestBoardSnapshotReader.Read(fixture.Content, document, original["persist.quest.json"]);
        WriteMultiMash(game, "campaign/quest/z_bad.quest.types.json", """{"goals":[{"id":1},{"id":"\ud800"}]}""");
        var invalidGoal = QuestBoardEditCatalog.Load(fixture.Content);
        Assert(invalidGoal.Templates.Select(item => item.Key).SequenceEqual(catalog.Templates.Select(item => item.Key)) &&
               invalidGoal.Templates.Single(item => item.Key == ordinary.Key).UnavailableReason.Length == 0 &&
               invalidGoal.Issues.Any(issue => issue.Contains(EditorText.Format("QuestBoard_InvalidId", "goals"), StringComparison.Ordinal)),
            "An invalid goal ID is reported without disabling unrelated templates.");
        var typesFile = Path.Combine(game, "campaign/quest/board.quest.types.json");
        var originalTypes = File.ReadAllText(typesFile);
        File.WriteAllText(typesFile, originalTypes.Replace("{\"id\":\"regional_goal\"", "{\"id\":23", StringComparison.Ordinal));
        WriteMultiMash(game, "campaign/quest/z_bad.quest.types.json", """{"goals":{"0":{"id":"regional_goal"}}}""");
        var missingGoal = QuestBoardEditCatalog.Load(fixture.Content);
        Assert(missingGoal.Templates.Single(item => item.Key == ordinary.Key).UnavailableReason ==
               EditorText.Format("QuestBoard_MissingGoal", "regional_goal") &&
               !missingGoal.Issues.Contains(EditorText.Format("QuestBoard_UnresolvedGoal", ordinary.Quest.Id, "regional_goal")) &&
               missingGoal.Templates.Single(item => item.Quest.Id == "locked_board_plot").UnavailableReason.Length == 0,
            "Object-shaped goals cannot replace a missing goal. Only dependent quests are unavailable.");
        var savedQuest = BoardTestQuest("existing_quest");
        savedQuest["goal_ids"] = new JsonArray("regional_goal");
        var savedBoard = QuestBoardSnapshotReader.ReadData(fixture.Content, new JsonObject
            { ["base_root"] = new JsonObject { ["quests"] = new JsonObject { ["0"] = savedQuest } } }, "", null);
        Assert(savedBoard.Quests.Single().Objective == "regional_goal" &&
               savedBoard.Issues.Contains(EditorText.Format("QuestBoard_UnresolvedGoal", "existing_quest", "regional_goal")),
            "A quest already on the board keeps its missing objective ID and reports it separately from excluded candidates.");
        File.WriteAllText(typesFile, originalTypes, new System.Text.UTF8Encoding(true));
        WriteMultiMash(game, "campaign/quest/z_bad.quest.generation.json", """
            {"generation":{"type":{"available_quests_table":[{"dungeon":"weald","generated_quest_table":[[
              {"type":"explore","length":1},{"type":"explore","length":"bad"},{"type":"explore","length":false}]]}]}}}
            """);
        var withBadRows = QuestBoardEditCatalog.Load(fixture.Content);
        Assert(withBadRows.Templates.Count == catalog.Templates.Count + 1 &&
               withBadRows.Templates.Last().UnavailableReason.Length > 0 &&
               withBadRows.Templates.Take(catalog.Templates.Count).Select(item => (item.Key, item.UnavailableReason))
                   .SequenceEqual(catalog.Templates.Select(item => (item.Key, item.UnavailableReason))),
            "Repeated templates merge, bad lengths are unavailable, and valid keys, order and availability stay stable.");
        await RunWpfContractsAsync(() =>
        {
            RunQuestBoardEditUiContracts(root, boardSnapshot, catalog);
            return Task.CompletedTask;
        });
        Console.WriteLine("PASS: Quest board catalog, native-shaped generation, manual eligibility, deletion/replacement, DSON, backup and guarded recovery.");
        Console.WriteLine("Artifacts: " + root);
    }

    private static async Task VerifyQuestRewardInventoryAsync(TownEventFixture fixture,
        string generatedKey, string plotKey, string questHash)
    {
        var mod = new ActiveContentSource("reward-inventory", "Quest rewards", "local",
            Path.Combine(fixture.Root, "reward-mod"), 1000);
        var content = fixture.Content with { Sources = [.. fixture.Content.Sources, mod], Resolution = null };
        const string config = "inventory_system_config: .type \"quest_rewards\" ";
        var path = WriteMultiMash(mod.Directory, "inventory/rewards.inventory.system_configs.darkest",
            config + ".use_stack_limits true\n" + config + ".max_slots 16");
        WriteFixtureManifest(mod.Directory);
        Task<PreparedQuestBoardEdit> Preview(string key) => fixture.Service.PrepareQuestBoardEditAsync(content.Profile,
            new(QuestBoardEditKind.Create, questHash, TemplateKey: key), content);
        var generated = await Preview(generatedKey);
        Assert(generated.Preview.Result!.Rewards.Where(item => item.Type == "gold").Select(item => item.Amount)
                .SequenceEqual([1750, 1250]) && generated.Preview.Warnings.Count == 0,
            "With stack limits, generated gold fills existing stacks before opening another slot.");
        var plot = await Preview(plotKey);
        var stacks = plot.Preview.Result!.Rewards;
        Assert(stacks.Count == 16 && stacks.Where(item => item.Type == "gold").Sum(item => item.Amount) == 15000 &&
            stacks.Count(item => item.Type == "trinket_unlock" && item.Amount == 1) == 3 &&
            stacks.Count(item => item.Type == "trinket" && item.Id == "quest_prize" && item.Amount == 1) == 3 &&
            plot.Preview.Warnings.Count == 0, "Trinkets, repeated draws and unlocks occupy individual slots when stacking is limited.");

        File.WriteAllText(path, config + ".max_slots 1 .use_stack_limits true");
        var limited = await Preview(generatedKey);
        Assert(limited.Preview.Result!.Rewards is [{ Type: "gold", Amount: 1750 }] &&
            limited.Preview.Warnings.Count(line => line == EditorText.Format("QuestBoard_RewardOverflow",
                limited.Preview.Result.Id, 1, "gold", 1250)) == 1,
            "Overflow reports the total omitted amount for each reward after binary roundtrip.");
        File.WriteAllText(path, config + ".max_slots 2");
        await AssertBoardRejectedAsync(() => fixture.Service.CommitAsync(limited),
            "A changed quest inventory config must invalidate an existing preview.");
        var full = await Preview(plotKey);
        Assert(full.Preview.Result!.Rewards is [{ Type: "gold", Amount: 15000 }, { Id: "quest_prize", Amount: 3 }] &&
            full.Preview.Warnings.Count == 2, "A full inventory still accepts additional units in an existing stack.");

        File.WriteAllText(path, config + ".max_slots 1");
        var recover = fixture.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        var pool = recover["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!.AsObject();
        pool["0"] = new JsonObject { ["id"] = "old_owned", ["type"] = "trinket", ["amount"] = 1, ["hero_name"] = "Dismas" };
        pool["1"] = new JsonObject { ["id"] = "old_owned", ["type"] = "trinket", ["amount"] = 1, ["hero_name"] = "Reynauld" };
        var recoverKey = QuestBoardEditCatalog.Load(content).Templates.Single(t => t.Quest.Id == "recover_board_plot").Key;
        var preview = SaveEditService.BuildQuestBoardPreview(content,
            new(QuestBoardEditKind.Create, questHash, TemplateKey: recoverKey), recover, new CatalogBuild());
        Assert(preview.Result!.Rewards is [{ IsRecovery: true, Amount: 2, Id: "old_owned" }] &&
            preview.Warnings.Count == 0 && pool.Count == 2, "Manual recovery displays a single stack for two lost owners.");
        pool["99"] = pool["0"]!.DeepClone();
        var originalPool = pool.DeepClone();
        var replacement = SaveEditService.BuildQuestBoardPreview(content,
            new(QuestBoardEditKind.Replace, questHash, preview.Result.SaveKey, recoverKey), recover, new CatalogBuild());
        Assert(replacement.Result!.Rewards is [{ IsRecovery: true, Amount: 2, Id: "old_owned" }] &&
            replacement.Warnings.SequenceEqual([InventorySlots.InvalidSlot(pool, "99", 99)]) &&
            JsonNode.DeepEquals(originalPool, pool),
            "Manual replacement checks the loss pool against loot capacity independently of the one-slot quest reward.");

        File.WriteAllText(path, config + ".max_slots 2\ninventory_system_config: .type \"trinket_storage\" .max_slots 3");
        foreach (var (source, slot, amount, accepted) in new[]
        {
            ("estate", "2", 1, true), ("estate", "3", 1, false), ("estate", "02", 1, false),
            ("quest", "1", 1, true), ("quest", "2", 1, false), ("quest", "01", 1, false), ("quest", "1", 0, false)
        })
        {
            var saves = fixture.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            var document = saves["persist.quest.json"];
            var reward = document["base_root"]!["quests"]!["0"]!["completion_reward"]!.AsObject();
            var items = (source == "estate" ? saves["persist.estate.json"]["base_root"]!["trinkets"]!["items"]
                : reward["items_definition"]!["items"])!.AsObject();
            items[slot] = new JsonObject { ["type"] = "trinket", ["id"] = "quest_prize", ["amount"] = amount };
            if (source == "quest") reward["trinket_retention_ids"] = reward["items_definition"]!.DeepClone();
            var before = items.DeepClone();
            var board = QuestBoardSnapshotReader.Read(content, document, "");
            if (source == "quest")
            {
                var displayed = board.Quests[0].Rewards;
                Assert(displayed.Count == (accepted ? 2 : 0) && displayed.Count(item => item.IsRecovery) == (accepted ? 1 : 0),
                    "Ordinary and recovery items must each fit their own effective quest reward inventory.");
                if (!accepted && amount > 0)
                    Assert(board.Issues.Contains(InventorySlots.InvalidSlot(items, slot, 2)) &&
                        board.Issues.Contains(InventorySlots.InvalidSlot(reward["trinket_retention_ids"]!["items"]!.AsObject(), slot, 2)),
                        "Both inaccessible reward slots should have their own diagnostic.");
            }
            var result = SaveEditService.BuildQuestBoardPreview(content,
                new(QuestBoardEditKind.Create, questHash, TemplateKey: plotKey), saves, new CatalogBuild());
            Assert(result.Result!.Rewards.Any(item => item.Type == "trinket" && item.Id == "quest_prize") == !accepted &&
                JsonNode.DeepEquals(items, before) && (accepted || amount == 0 ||
                result.Warnings.Contains(InventorySlots.InvalidSlot(items, slot, source == "estate" ? 3 : 2))),
                $"Only an addressable, positive {source} slot {slot} may suppress a limited reward.");
        }
        File.WriteAllText(path, config + ".max_slots 0");
        var invalid = await CaptureSaveFailureAsync(() => Preview(plotKey));
        Assert(invalid is InvalidDataException && invalid.Message.Contains("quest_rewards") &&
            ProfileFilesHash(content.Profile.ProfileDirectory)["persist.quest.json"] == questHash,
            "An invalid effective reward capacity rejects generation without changing the board.");
    }

    private static void VerifyBoardTrinketReuse(TownEventFixture fixture, string templateKey)
    {
        var content = fixture.Content;
        var definitions = new QuestTrinketDefinitions(content);
        var cache = new QuestBoardSnapshotReader.ResourceCache();
        var document = fixture.Saves["persist.quest.json"].DeepClone().AsObject();
        document["base_root"]!["quests"]!["0"]!["completion_reward"]!["items_definition"]!["items"]!["0"] =
            new JsonObject { ["type"] = "trinket", ["id"] = "quest_prize", ["amount"] = 1 };
        var saved = QuestBoardSnapshotReader.ReadData(content, document, "", null, cache, definitions);
        Assert(saved.Quests[0].Rewards is [{ Id: "quest_prize", Rarity: "event_rarity" }],
            "The board needs the effective reward identity and rarity.");

        var path = Path.Combine(content.Sources[0].Directory, "trinkets", "event.entries.trinkets.json");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var picker = QuestBoardEditCatalog.Load(content, cache, definitions);
            Assert(picker.Templates.Single(item => item.Key == templateKey).UnavailableReason.Length == 0 &&
                picker.Templates.Single(item => item.Quest.Id == "missing_reward_plot").UnavailableReason.Contains("missing_reward"),
                "Template validation must reuse the saved board's definitions while still rejecting unknown rewards.");
            var saves = fixture.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            new TownEventInitializer(content, 7, definitions).CreateBoardQuest(saves, templateKey, []);
            var after = QuestBoardSnapshotReader.ReadData(content, saves["persist.quest.json"], "", null, null, definitions);
            Assert(after.Quests.Last().Rewards.Any(item => item is { Id: "quest_prize", Rarity: "event_rarity" }),
                "Generation and the preview display can use the same definitions without a published cache.");
            Assert(QuestBoardEditCatalog.Load(content).Templates.Single(item => item.Key == templateKey).UnavailableReason.Length > 0,
                "A separate board load must check its own sources.");
        }
    }

    private static async Task VerifyBoardPreviewReadsAsync(TownEventFixture fixture, string templateKey, string questHash)
    {
        var mod = new ActiveContentSource("board", "Board", "local", Path.Combine(fixture.Root, "board-mod"), 1000);
        var xml = WriteMultiMash(mod.Directory, "localization/board.string_table.xml", """
            <root><language id="english">
            <entry id="town_quest_name_explore+1+weald+explore_all_rooms">Previous</entry>
            <entry id="town_quest_name_locked_board_plot">Replacement</entry>
            </language></root>
            """);
        const string plotIcon = "campaign/town/quest_select/quest_select_locked_board_plot.png";
        WriteMultiMash(mod.Directory, plotIcon, "plot icon");
        WriteFixtureManifest(mod.Directory);
        var content = fixture.Content with { Sources = [.. fixture.Content.Sources, mod], Resolution = null };
        var manifest = Path.Combine(mod.Directory, "modfiles.txt");
        var build = new CatalogBuild();
        ProfileCatalogContentFingerprint.Capture(content.Sources, default, build.StartCheck());
        using (build.EnterRead())
            ContentLocalizationCatalog.Load(content, ["town_quest_name_locked_board_plot"]);

        var saves = fixture.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(xml, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var preview = SaveEditService.BuildQuestBoardPreview(content,
                new(QuestBoardEditKind.Replace, "", "0", templateKey), saves, build);
            Assert(preview.Previous?.LocalizedName.English == "Previous" && preview.Result?.LocalizedName.English == "Replacement"
                && CatalogBuild.Current is null, "Both views and generation must reuse the preview batch, then release it.");
            Assert(preview.Result!.IconPath != plotIcon, "Text confirmation skips dedicated artwork lookup.");
        }
        Assert(QuestBoardSnapshotReader.Read(content, saves["persist.quest.json"], "").Quests.Single(q => q.SaveKey == "0").IconPath == plotIcon,
            "A displayed board still resolves the dedicated plot icon.");

        // A creation must still validate existing quests, even without a separate before view.
        saves = fixture.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        saves["persist.quest.json"]["base_root"]!["quests"]!["0"]!.AsObject().Remove("difficulty");
        var error = CaptureSaveFailure(() => SaveEditService.BuildQuestBoardPreview(content,
            new(QuestBoardEditKind.Create, "", TemplateKey: templateKey), saves, build));
        Assert(error is InvalidDataException && error.Message.Contains("difficulty") && CatalogBuild.Current is null,
            "A malformed existing quest must block creation and release the preview batch.");

        await VerifyClosingManifestCheckAsync(fixture.Root, content, (service, snapshot) =>
            service.PrepareQuestBoardEditAsync(snapshot.Profile, new(QuestBoardEditKind.Delete, questHash, "0"), snapshot),
            EditorText.Get("QuestBoard_DefinitionChanged"));
    }

    private static void VerifyQuestFilePriority(ActiveContentSnapshot content, QuestBoardEditCatalog baseline)
    {
        const string file = "campaign/quest/overlay.quest.types.json";
        var missing = new ActiveContentSource("missing", "Missing", "local", Path.Combine(content.WorkspaceDirectory, "missing"), 1001);
        var present = new ActiveContentSource("present", "Present", "workshop", Path.Combine(content.WorkspaceDirectory, "present"), 1000);
        WriteMultiMash(missing.Directory, "modfiles.txt", file + " 99\n");
        WriteMultiMash(present.Directory, file, """{"goals":[{"id":"extra_room","type":"explore_room","data":{"percentage":1}}]}""");
        WriteFixtureManifest(present.Directory);
        var covered = content with { Sources = [.. content.Sources, missing, present] };
        var usable = QuestBoardEditCatalog.Load(covered);
        Assert(usable.Templates.Select(t => (t.Key, t.UnavailableReason)).SequenceEqual(
                   baseline.Templates.Select(t => (t.Key, t.UnavailableReason))) &&
               QuestBoardSnapshotReader.ReadGoalDefinitions(covered).Count == QuestBoardSnapshotReader.ReadGoalDefinitions(content).Count + 1,
            "An overridden absent file must not block the picker or forced completion. Use the higher-priority goals.");
        var exposed = content with { Sources = [.. content.Sources, missing with { LoadOrder = 999 }, present] };
        var originalCulture = EditorText.Culture;
        try
        {
            foreach (var language in new[] { "zh-CN", "en" })
            {
                EditorText.Initialize(language, EditorText.SystemCulture);
                var blocked = QuestBoardEditCatalog.Load(exposed);
                var reason = EditorText.Get("Resource_DirectoryMissing");
                Assert(blocked.Templates.Count == 0 && blocked.Issues.Any(issue =>
                           issue.Contains("overlay.quest.types.json") && issue.Contains(reason)) &&
                       CaptureSaveFailure(() => QuestBoardSnapshotReader.ReadGoalDefinitions(exposed)) is InvalidDataException error &&
                       error.Message.Contains("overlay.quest.types.json") && error.Message.Contains(reason),
                    $"Missing effective goals must report the path and cause in {language} without falling back. {string.Join(" | ", blocked.Issues)}");
            }
        }
        finally { EditorText.Initialize(originalCulture.Name, EditorText.SystemCulture); }

        WriteMultiMash(present.Directory, file, "");
        WriteFixtureManifest(present.Directory);
        var empty = QuestBoardEditCatalog.Load(covered);
        Assert(empty.Templates.Select(t => (t.Key, t.UnavailableReason)).SequenceEqual(
                   baseline.Templates.Select(t => (t.Key, t.UnavailableReason))) &&
               QuestBoardSnapshotReader.ReadGoalDefinitions(covered).Count == QuestBoardSnapshotReader.ReadGoalDefinitions(content).Count,
            "An empty effective quest library contributes no templates or goals and keeps the absent file covered.");
    }

    private static async Task VerifyPlotQuestPresentationAsync(ActiveContentSnapshot content, string plotPath,
        string plotKey, string ordinaryKey, Func<string, Task<PreparedQuestBoardEdit>> preview)
    {
        var original = File.ReadAllText(plotPath);
        var plots = JsonNode.Parse(original)!.AsObject();
        var quest = plots["plot_quests"]![0]!["quest"]!.AsObject();
        // A repeatable Mod quest can keep its fixed ID while using ordinary quest text and art.
        foreach (var flag in new bool?[] { false, true, null })
        {
            if (flag.HasValue) quest["is_plot_quest"] = flag.Value;
            else quest.Remove("is_plot_quest");
            JsonSupport.WriteObject(plotPath, plots);
            var choice = QuestBoardEditCatalog.Load(content).Templates.Single(t => t.Key == plotKey);
            var result = (await preview(plotKey)).Preview.Result!;
            Assert(choice.UnavailableReason.Length == 0 && choice.Quest.IsPlotQuest == (flag ?? true) &&
                result.IsPlotQuest == choice.Quest.IsPlotQuest && result.Id == "locked_board_plot" &&
                result.Name == choice.Quest.Name && result.Description == choice.Quest.Description &&
                result.LengthIconPath == choice.Quest.LengthIconPath && result.Rewards.Any(item => item.Amount == 15000),
                "The picker and preview must use the authored plot flag without changing fixed IDs or rewards.");
        }

        quest["is_plot_quest"] = 42;
        JsonSupport.WriteObject(plotPath, plots);
        var invalidFlag = QuestBoardEditCatalog.Load(content);
        Assert(invalidFlag.Templates.Single(t => t.Key == plotKey).UnavailableReason.Length > 0 &&
            invalidFlag.Templates.Single(t => t.Key == ordinaryKey).UnavailableReason.Length == 0,
            "A malformed plot flag cannot hide other quests.");

        quest["is_plot_quest"] = true;
        quest["dungeon"] = "invalid_utf16";
        File.WriteAllText(plotPath, plots.ToJsonString().Replace("invalid_utf16", @"\ud800", StringComparison.Ordinal));
        var reader = new ProfileCatalogSnapshotReader(content, DsonSaveCodec.CreateNative(), content.Sources[0].Directory,
            null, null, content.WorkspaceDirectory);
        var profile = await reader.ReadAsync();
        var message = EditorText.Get("QuestBoard_InvalidDungeon");
        Assert(profile.QuestBoard?.Quests.Count == 3 &&
            profile.QuestBoardCatalog!.Templates.Single(t => t.Key == plotKey).UnavailableReason == message &&
            profile.QuestBoardCatalog.Templates.Single(t => t.Key == ordinaryKey).UnavailableReason.Length == 0 &&
            await CaptureSaveFailureAsync(() => preview(plotKey)) is InvalidDataException error && error.Message == message &&
            (await preview(ordinaryKey)).Preview.Result?.Length == 1,
            "An undecodable plot destination must affect only its own template, including during full profile sync.");
        File.WriteAllText(plotPath, original);
    }

    private static async Task VerifyQuestDefinitionIsolationAsync(ActiveContentSnapshot content, SaveEditService service,
        QuestBoardEditCatalog baseline, string questHash)
    {
        var directory = Path.Combine(content.Sources[0].Directory, "campaign", "quest");
        var generationPath = Path.Combine(directory, "board.quest.generation.json");
        var typesPath = Path.Combine(directory, "board.quest.types.json");
        var plotPath = Path.Combine(directory, "board.quest.plot_quests.json");
        var levelsPath = Path.Combine(directory, "z_levels.quest.generation.json");
        var original = new[] { generationPath, typesPath, plotPath, levelsPath }.ToDictionary(path => path, File.ReadAllText);
        var shortKey = baseline.Templates.Single(t => !t.Quest.IsPlotQuest && t.Quest.Length == 1).Key;
        var longKey = baseline.Templates.Single(t => !t.Quest.IsPlotQuest && t.Quest.Length == 2).Key;
        var badPlotKey = baseline.Templates.Single(t => t.Quest.Id == "locked_board_plot").Key;
        Task<PreparedQuestBoardEdit> Preview(string key) => service.PrepareQuestBoardEditAsync(content.Profile,
            new(QuestBoardEditKind.Create, questHash, TemplateKey: key), content);
        var regional = JsonNode.Parse(original[plotPath])!.AsObject();
        regional["plot_quests"]![0]!["quest"]!["dungeon"] = "isolated";
        JsonSupport.WriteObject(plotPath, regional);
        const string regionFile = "dungeons/isolated/isolated.dungeon.json";
        var originalCulture = EditorText.Culture;
        try
        {
            foreach (var language in new[] { "en", "zh-CN" })
            {
                EditorText.Initialize(language, EditorText.SystemCulture);
                var missingRegion = QuestBoardEditCatalog.Load(content);
                var reason = missingRegion.Templates.Single(t => t.Key == badPlotKey).UnavailableReason;
                Assert(reason.Contains(regionFile) && !reason.Contains("event", StringComparison.OrdinalIgnoreCase) &&
                       !reason.Contains("事件") && missingRegion.Issues.Contains(
                           EditorText.Format("QuestBoard_ExcludedTemplate", "locked_board_plot", reason)),
                    $"The quest picker must identify the missing region without referring to an event. {reason}");
            }
        }
        finally { EditorText.Initialize(originalCulture.Name, EditorText.SystemCulture); }
        foreach (var invalid in new[] { "", "{" })
        {
            var file = WriteMultiMash(content.Sources[0].Directory, regionFile, invalid);
            var picker = QuestBoardEditCatalog.Load(content);
            // A zero-byte provider leaves the request unresolved. Malformed JSON
            // is opened and diagnosed against its physical path.
            var expected = invalid.Length == 0 ? EditorText.Format("Resource_UnresolvedFile", regionFile) : file;
            var reason = picker.Templates.Single(t => t.Key == badPlotKey).UnavailableReason;
            Assert(reason.Contains(expected, StringComparison.Ordinal) &&
                   picker.Templates.Any(t => t.Key == shortKey && t.UnavailableReason.Length == 0) &&
                   (await Preview(shortKey)).Preview.Result?.Dungeon == "weald" &&
                   (await CaptureSaveFailureAsync(() => Preview(badPlotKey))).Message.Contains(expected, StringComparison.Ordinal),
                $"An empty or malformed dungeon file must block only its own templates and direct previews. {reason}");
        }
        File.WriteAllText(plotPath, original[plotPath]);
        var gather = JsonNode.Parse(original[typesPath])!.AsObject();
        var gatherItem = new JsonObject { ["type"] = "quest_item", ["id"] = new string('g', 63) + "suffix", ["amount"] = 1 };
        gather["goals"]![1]!["type"] = "gather";
        gather["goals"]![1]!["data"] = new JsonObject { ["item"] = gatherItem };
        JsonSupport.WriteObject(typesPath, gather);
        Assert(QuestBoardEditCatalog.Load(content).Templates.Single(t => t.Key == shortKey).UnavailableReason.Length == 0 &&
               (await Preview(shortKey)).Preview.Result is not null,
            "A uniquely resolved bounded item permits selecting and previewing a gather quest.");
        var missing = new string('z', 63);
        gatherItem["id"] = missing + "suffix";
        JsonSupport.WriteObject(typesPath, gather);
        var gatherError = EditorText.Format("QuestCompletion_Item", missing);
        Assert(QuestBoardEditCatalog.Load(content).Templates.Single(t => t.Key == shortKey).UnavailableReason == gatherError &&
               await CaptureSaveFailureAsync(() => Preview(shortKey)) is InvalidDataException missingItem && missingItem.Message == gatherError &&
               (await Preview(badPlotKey)).Preview.Result?.Id == "locked_board_plot",
            "A missing bounded gather item excludes only templates using it, including direct preview.");
        var invalidExplore = JsonNode.Parse(original[typesPath])!.AsObject();
        invalidExplore["goals"]![0]!["data"]!["percentage"] = "bad";
        JsonSupport.WriteObject(typesPath, invalidExplore);
        var exploreError = EditorText.Format("QuestBoard_InvalidGoalPercentage", "explore_all_rooms");
        var invalidPicker = QuestBoardEditCatalog.Load(content);
        Assert(invalidPicker.Templates.Single(t => t.Key == shortKey).UnavailableReason == exploreError &&
            await CaptureSaveFailureAsync(() => Preview(shortKey)) is InvalidDataException invalidGoal && invalidGoal.Message == exploreError &&
            (await Preview(badPlotKey)).Preview.Result?.Id == "locked_board_plot",
            "An invalid exploration percentage only blocks previews using that goal.");
        File.WriteAllText(typesPath, original[typesPath]);
        var invalidReward = JsonNode.Parse(original[plotPath])!.AsObject();
        invalidReward["plot_quests"]![0]!["quest"]!["completion_reward"]!["resolve_xp"] = "bad";
        JsonSupport.WriteObject(plotPath, invalidReward);
        var rewardError = EditorText.Format("QuestBoard_InvalidRewardField", "resolve_xp");
        Assert(QuestBoardEditCatalog.Load(content).Templates.Single(t => t.Key == badPlotKey).UnavailableReason == rewardError &&
            await CaptureSaveFailureAsync(() => Preview(badPlotKey)) is InvalidDataException invalidXp && invalidXp.Message == rewardError &&
            (await Preview(shortKey)).Preview.Result?.Length == 1,
            "An invalid plot reward must not become zero or disable an unrelated generated quest.");
        File.WriteAllText(plotPath, original[plotPath]);
        foreach (var field in new[] { "goal_ids", "progression_goal_ids", "potential_quest_modifiers" })
        foreach (var value in new[] { "\"kill_board_boss\"", """{"0":"kill_board_boss"}""", "null", """["kill_board_boss",42]""", """["  "]""" })
        {
            var data = JsonNode.Parse(original[plotPath])!.AsObject();
            var plot = data["plot_quests"]![0]!;
            var parent = field == "potential_quest_modifiers" ? plot : plot["quest"]!;
            parent[field] = JsonNode.Parse(value);
            JsonSupport.WriteObject(plotPath, data);
            var expected = EditorText.Format("QuestBoard_InvalidIdList", field);
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(picker.Templates.Single(t => t.Key == badPlotKey).UnavailableReason == expected &&
                   picker.Templates.Single(t => t.Quest.Id == "recover_board_plot").UnavailableReason.Length == 0 &&
                   await CaptureSaveFailureAsync(() => Preview(badPlotKey)) is InvalidDataException error && error.Message == expected,
                $"Malformed {field} must disable only the affected quest, including a direct preview.");
        }
        var firstPlot = original[plotPath].IndexOf("\"locked_board_plot\"", StringComparison.Ordinal) + "\"locked_board_plot\"".Length;
        File.WriteAllText(plotPath, original[plotPath].Insert(firstPlot,
            ""","additional_provisions":{"items":{"\ud800":{},"1":{"type":"supply","id":"firewood","amount":4}}}"""));
        var supplied = QuestBoardEditCatalog.Load(content);
        Assert(supplied.Templates.Count == baseline.Templates.Count &&
               supplied.Templates.Single(t => t.Key == badPlotKey).Quest.Firewood ==
                   baseline.Templates.Single(t => t.Key == badPlotKey).Quest.Firewood + 4 &&
               (await Preview(badPlotKey)).Preview.Result?.Id == "locked_board_plot",
            "An unreadable provision slot must not hide valid firewood or block quest generation.");
        var bytes = System.Text.Encoding.UTF8.GetBytes(original[plotPath].Insert(firstPlot, ""","potential_quest_modifiers":["#"]"""));
        bytes[Array.IndexOf(bytes, (byte)'#')] = 0xff;
        File.WriteAllBytes(plotPath, bytes);
        var damagedText = QuestBoardEditCatalog.Load(content);
        Assert(damagedText.Templates.Single(t => t.Key == badPlotKey).UnavailableReason ==
                   EditorText.Format("QuestBoard_InvalidIdList", "potential_quest_modifiers") &&
               damagedText.Templates.Single(t => t.Key == shortKey).UnavailableReason.Length == 0,
            "Undecodable text in a modifier list must be validated only on the affected plot.");
        File.WriteAllText(plotPath, original[plotPath]);
        VerifyQuestFilePriority(content, baseline);
        await VerifyPlotQuestPresentationAsync(content, plotPath, badPlotKey, shortKey, Preview);
        foreach (var invalid in new[] { "42", "null", """{"goals":[["regional_goal"]]}""",
                     """{"dungeon":"  ","goals":[["regional_goal"]]}""" })
        {
            var definition = JsonNode.Parse(original[typesPath])!;
            definition["types"]![0]!["goal_lists"]![1] = JsonNode.Parse(invalid);
            JsonSupport.WriteObject(typesPath, definition.AsObject());
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(picker.Templates.Single(t => t.Key == shortKey).UnavailableReason == EditorText.Get("QuestBoard_NoGoals") &&
                await CaptureSaveFailureAsync(() => Preview(shortKey)) is InvalidDataException &&
                (await Preview(badPlotKey)).Preview.Result?.Id == "locked_board_plot",
                "An unreadable regional list must not produce a partial quest with just its universal goals.");
        }
        var otherRegion = JsonNode.Parse(original[typesPath])!.AsObject();
        otherRegion["types"]![0]!["goal_lists"]!.AsArray().Add(JsonNode.Parse("""{"dungeon":"cove","goals":[42]}"""));
        JsonSupport.WriteObject(typesPath, otherRegion);
        Assert((await Preview(shortKey)).Preview.Result!.GoalIds.SequenceEqual(new[] { "explore_all_rooms", "regional_goal" }),
            "A malformed goal group for another known region must not block this region.");
        File.WriteAllText(typesPath, original[typesPath]);
        var invalidMonsters = EditorText.Format("QuestBoard_InvalidMonsterIds", "kill_board_boss");
        var affected = BoardTestQuest("affected");
        affected["goal_ids"] = new JsonArray("kill_board_boss");
        var saved = new JsonObject { ["base_root"] = new JsonObject
            { ["quests"] = new JsonObject { ["0"] = affected, ["1"] = BoardTestQuest("unaffected") } } };
        File.WriteAllText(generationPath, """
            {"generation":{"type":{"available_quests_table":[
              {"dungeon":"\ud800","generated_quest_table":[[{"type":"explore","length":1}]]},
              {"dungeon":"weald","generated_quest_table":[[{"type":"explore","length":2}]]},
              {"dungeon":"weald","generated_quest_table":[[{"type":"\ud800","length":3}]]}]}}}
            """);
        Assert(QuestBoardSnapshotReader.Read(content, saved, "").Quests.Count == 2,
            "Unreadable generated destinations and types must not prevent loading the saved board.");
        var damagedRegion = QuestBoardEditCatalog.Load(content);
        var invalidDungeon = EditorText.Get("QuestBoard_InvalidDungeon");
        Assert(damagedRegion.Templates.Single(t => t.Key == shortKey).UnavailableReason == invalidDungeon &&
            await CaptureSaveFailureAsync(() => Preview(shortKey)) is InvalidDataException regionError && regionError.Message == invalidDungeon &&
            (await Preview(longKey)).Preview.Result is { Dungeon: "weald", Length: 2 },
            "A broken destination must not shift another region's template onto the old preview key.");
        File.WriteAllText(generationPath, original[generationPath]);
        var invalidAmount = EditorText.Format("QuestBoard_InvalidGoalAmount", "kill_board_boss");
        foreach (var value in new[] { null, "-1", "\"2\"", "1.5", "null", "2147483648" })
        {
            var definition = JsonNode.Parse(original[typesPath])!.AsObject();
            if (value is null) definition["goals"]![2]!["data"]!.AsObject().Remove("amount");
            else definition["goals"]![2]!["data"]!["amount"] = JsonNode.Parse(value);
            JsonSupport.WriteObject(typesPath, definition);
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(QuestBoardSnapshotReader.Read(content, saved, "").Issues.Contains(invalidAmount) &&
                   picker.Templates.Single(t => t.Key == badPlotKey).UnavailableReason == invalidAmount &&
                   picker.Templates.Single(t => t.Key == longKey).UnavailableReason.Length == 0 &&
                   await CaptureSaveFailureAsync(() => Preview(badPlotKey)) is InvalidDataException error && error.Message == invalidAmount,
                $"Invalid kill count {value} must affect only quests referring to that objective.");
        }
        var invalidType = EditorText.Format("QuestBoard_InvalidGoalType", "kill_board_boss");
        foreach (var value in new JsonNode?[] { null, 234, "", "   " })
        {
            var definition = JsonNode.Parse(original[typesPath])!.AsObject();
            var goal = definition["goals"]![2]!.AsObject();
            if (value is null) goal.Remove("type");
            else goal["type"] = value;
            JsonSupport.WriteObject(typesPath, definition);
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(QuestBoardSnapshotReader.Read(content, saved, "").Issues.Contains(invalidType) &&
                picker.Templates.Single(t => t.Key == badPlotKey).UnavailableReason == invalidType &&
                picker.Templates.Single(t => t.Key == shortKey).UnavailableReason.Length == 0 &&
                await CaptureSaveFailureAsync(() => Preview(badPlotKey)) is InvalidDataException error && error.Message == invalidType,
                "Only quests using the malformed goal type must be disabled, including direct previews.");
        }
        var custom = JsonNode.Parse(original[typesPath])!.AsObject();
        custom["goals"]![2]!["type"] = "mod_goal_type";
        JsonSupport.WriteObject(typesPath, custom);
        Assert((await Preview(badPlotKey)).Preview.Result?.Id == "locked_board_plot",
            "A nonempty custom objective type needs no editor whitelist.");
        foreach (var ids in new[] { "[123]", "[null]", """["event_boss",123]""", "{}", "null", """[""]""" })
        {
            var bad = JsonSupport.ReadObject(typesPath);
            bad["goals"]![2]!["data"]!["monster_class_ids"] = JsonNode.Parse(ids);
            JsonSupport.WriteObject(typesPath, bad);
            var savedBoard = QuestBoardSnapshotReader.Read(content, saved, "");
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(savedBoard.Quests.Count == 2 && savedBoard.Issues.Contains(invalidMonsters) &&
                   picker.Templates.Select(t => t.Key).SequenceEqual(baseline.Templates.Select(t => t.Key)) &&
                   picker.Templates.Single(t => t.Key == badPlotKey).UnavailableReason == invalidMonsters &&
                   picker.Templates.Single(t => t.Key == longKey).UnavailableReason.Length == 0 &&
                   await CaptureSaveFailureAsync(() => Preview(badPlotKey)) is InvalidDataException error && error.Message == invalidMonsters &&
                   (await Preview(longKey)).Preview.Result?.Length == 2,
                $"Bad monster_class_ids {ids} must affect only quests using that goal, including direct preview by key.");
        }
        File.WriteAllText(typesPath, original[typesPath]);
        var types = JsonSupport.ReadObject(typesPath);
        types["types"]!.AsArray().Insert(0, new JsonObject { ["id"] = 23 });
        JsonSupport.WriteObject(typesPath, types);
        File.WriteAllText(plotPath, original[plotPath].Insert(original[plotPath].IndexOf('[') + 1, """{"id":"\ud800"},"""));
        var mixed = QuestBoardEditCatalog.Load(content);
        Assert(mixed.Templates.Select(t => (t.Key, t.UnavailableReason))
                .SequenceEqual(baseline.Templates.Select(t => (t.Key, t.UnavailableReason))) &&
            mixed.Issues.Contains(EditorText.Format("QuestBoard_InvalidId", "types")) &&
            mixed.Issues.Contains(EditorText.Format("QuestBoard_InvalidId", "plot_quests")) &&
            (await Preview(longKey)).Preview.Result?.Length == 2,
            "A broken type ID must not hide other definitions in the same file.");

        var generation = JsonSupport.ReadObject(generationPath);
        var region = generation["generation"]!["type"]!["available_quests_table"]![0]!;
        region["generated_quest_table"]![0]![0]!["type"] = 23;
        JsonSupport.WriteObject(generationPath, generation);
        var plots = JsonNode.Parse(original[plotPath])!.AsObject();
        plots["plot_quests"]![0]!["quest"]!["type"] = 23;
        JsonSupport.WriteObject(plotPath, plots);
        var damaged = QuestBoardEditCatalog.Load(content);
        Assert(damaged.Templates.Select(t => t.Key).SequenceEqual(baseline.Templates.Select(t => t.Key)) &&
            damaged.Templates.Single(t => t.Key == longKey).UnavailableReason.Length == 0 &&
            (await Preview(longKey)).Preview.Result is { Length: 2, Type: "explore" },
            "Invalid generated and plot types cannot change the ordinal or preview of another template.");
        foreach (var key in new[] { shortKey, badPlotKey })
            Assert(damaged.Templates.Single(t => t.Key == key).UnavailableReason == EditorText.Get("QuestBoard_InvalidType") &&
                await CaptureSaveFailureAsync(() => Preview(key)) is InvalidDataException,
                "Invalid types must remain unavailable even when previewed by key.");

        foreach (var (file, text) in original) File.WriteAllText(file, text);
        foreach (var value in new[] { "\"1\"", "null", "true", "1.5", "2147483648" })
        {
            var data = JsonNode.Parse(original[generationPath])!.AsObject();
            var rows = data["generation"]!["type"]!["available_quests_table"]![0]!["generated_quest_table"]![0]!;
            rows[0]!["difficulty_override"] = JsonNode.Parse(value);
            JsonSupport.WriteObject(generationPath, data);
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(picker.Issues.Contains(EditorText.Format("QuestBoard_InvalidRow", "difficulty_override")) &&
                !picker.Templates.Any(t => t.Key == shortKey || (!t.Quest.IsPlotQuest && t.Quest.Length == 1)) &&
                picker.Templates.Single(t => t.Key == longKey).Quest.Length == 2 &&
                await CaptureSaveFailureAsync(() => Preview(shortKey)) is InvalidOperationException,
                $"A malformed override {value} must neither expand to all levels nor select the following quest.");
        }
        foreach (var invalidFirst in new[] { false, true })
        {
            var data = JsonNode.Parse(original[generationPath])!.AsObject();
            var rows = data["generation"]!["type"]!["available_quests_table"]![0]!["generated_quest_table"]![0]!.AsArray();
            var duplicate = rows[0]!.DeepClone();
            duplicate["difficulty_override"] = "1";
            rows.Insert(invalidFirst ? 0 : 1, duplicate);
            JsonSupport.WriteObject(generationPath, data);
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(picker.Templates.Select(t => t.Key).SequenceEqual(baseline.Templates.Select(t => t.Key)) &&
                (await Preview(shortKey)).Preview.Result?.Length == 1 && (await Preview(longKey)).Preview.Result?.Length == 2,
                "An invalid duplicate must not suppress a valid template or move the next key.");
        }
        var generated = JsonNode.Parse(original[generationPath])!.AsObject();
        var regions = generated["generation"]!["type"]!["available_quests_table"]!.AsArray();
        var groups = regions[0]!["generated_quest_table"]!.AsArray();
        groups[0]![0]!["difficulty_override"] = 3;
        groups[0]!.AsArray().Add(false);
        regions.Add(42);
        JsonSupport.WriteObject(generationPath, generated);
        var validRows = QuestBoardEditCatalog.Load(content);
        Assert(validRows.Issues.Contains(EditorText.Format("QuestBoard_InvalidRow", "available_quests_table")) &&
            validRows.Issues.Contains(EditorText.Format("QuestBoard_InvalidRow", "generated_quest_table")) &&
            validRows.Templates.Single(t => t.Key == shortKey).Quest.Difficulty == 3 &&
            validRows.Templates.Single(t => t.Key == longKey).Quest.Difficulty == 1,
            "Reject non-object rows while retaining both explicit and omitted difficulty overrides.");
        foreach (var value in new[] { "{}", "null", "[{}]", "[null]" })
        {
            var data = JsonNode.Parse(original[generationPath])!.AsObject();
            data["generation"]!["type"]!["available_quests_table"]![0]!["generated_quest_table"] = JsonNode.Parse(value);
            JsonSupport.WriteObject(generationPath, data);
            var picker = QuestBoardEditCatalog.Load(content);
            Assert(picker.Issues.Contains(EditorText.Format("QuestBoard_ExpectedArray", "generated_quest_table")) &&
                picker.Templates.All(t => t.Quest.IsPlotQuest) && picker.Templates.Any(t => t.Key == badPlotKey),
                $"Malformed generated quest groups {value} must be reported without losing independent plots.");
        }
        File.WriteAllText(generationPath, original[generationPath]);
        foreach (var (file, field) in new[] { (generationPath, "generation"), (generationPath, "difficulty"), (levelsPath, "type") })
        {
            var document = JsonSupport.ReadObject(file);
            var parent = field == "generation" ? document : document["generation"]!.AsObject();
            var diagnostic = EditorText.Format("QuestBoard_ExpectedObject", field);
            foreach (var invalid in new[] { "null", "[]", "23" })
            {
                parent[field] = JsonNode.Parse(invalid);
                JsonSupport.WriteObject(file, document);
                var result = QuestBoardEditCatalog.Load(content);
                Assert(result.Issues.Contains(diagnostic) && result.Templates.Any(t => t.Key == badPlotKey) &&
                    (field == "generation" || result.Templates.Any(t => t.Key == shortKey && t.UnavailableReason.Length == 0)),
                    $"Malformed {field} must be reported without dropping independent definitions.");
            }
            parent.Remove(field);
            JsonSupport.WriteObject(file, document);
            Assert(!QuestBoardEditCatalog.Load(content).Issues.Contains(diagnostic), "An omitted section is valid: " + field);
            File.WriteAllText(file, original[file]);
        }
        foreach (var (file, field) in new[] { (typesPath, "types"), (typesPath, "goal_lists"), (plotPath, "plot_quests"),
                     (generationPath, "available_quests_table"), (levelsPath, "generated_resolve_level_difficulties") })
        {
            var root = JsonSupport.ReadObject(file);
            var parent = field switch
            {
                "goal_lists" => root["types"]![0]!,
                "available_quests_table" => root["generation"]!["type"]!,
                "generated_resolve_level_difficulties" => root["generation"]!["difficulty"]!,
                _ => root
            };
            parent[field] = new JsonObject { ["0"] = parent[field]![0]!.DeepClone() };
            JsonSupport.WriteObject(file, root);
            var result = QuestBoardEditCatalog.Load(content);
            Assert(result.Issues.Contains(EditorText.Format("QuestBoard_ExpectedArray", field)) &&
                (field == "plot_quests" ? result.Templates.All(t => t.Key != badPlotKey) :
                    !result.Templates.Any(t => t.Key == shortKey && t.UnavailableReason.Length == 0)),
                $"A numeric-key object must not supply a quest definition array for {field}.");
            File.WriteAllText(file, original[file]);
        }
        var rarityPath = Path.Combine(content.Sources[0].Directory, "trinkets", "board.rarities.trinkets.json");
        var rarityText = File.ReadAllText(rarityPath);
        File.WriteAllText(rarityPath, """{"rarities":{"0":{"id":"common","award_category":"universal"}}}""");
        var rarityError = await CaptureSaveFailureAsync(() => Preview(shortKey));
        Assert(rarityError is InvalidDataException && rarityError.Message == EditorText.Format("TownEvent_InvalidDefinitionList", "rarities"),
            "An object must not qualify as a rarity list when rolling quest trinkets.");
        File.WriteAllText(rarityPath, rarityText);

        async Task InvalidTable(string field, Action<JsonObject> damage)
        {
            var generation = JsonNode.Parse(original[generationPath])!.AsObject();
            damage(generation["generation"]!["rewards"]!.AsObject());
            JsonSupport.WriteObject(generationPath, generation);
            var error = await CaptureSaveFailureAsync(() => Preview(shortKey));
            Assert(error is InvalidDataException && error.Message == EditorText.Format("QuestBoard_InvalidRewardField", field),
                $"Invalid {field} cannot be used to generate a partial reward: {error?.Message}");
        }

        await InvalidTable("item_table", tables => tables["item_table"]![1]![1] =
            JsonNode.Parse("""{"0":{"type":"gold","id":"","amount":3000}}"""));
        Assert((await Preview(longKey)).Preview.Result!.Rewards.Any(item => item.Type == "gold" && item.Amount == 4500),
            "An invalid reward cell must not affect another length's reward.");
        await InvalidTable("item_table", tables => tables["item_table"]![1]![1]!.AsArray().Add(42));
        await InvalidTable("item_table", tables => tables["item_table"]![1] = new JsonObject());
        foreach (var field in new[] { "item_table", "resolve_xp_table", "heirloom_type_map", "heirloom_amount_table", "trinket_chance_table" })
            await InvalidTable(field, tables => tables[field] = new JsonObject { ["0"] = tables[field]![0]!.DeepClone() });
        await InvalidTable("types", tables => tables["heirloom_type_map"]![0]!["types"] = new JsonObject());
        await InvalidTable("amounts", tables => tables["heirloom_amount_table"]![0]!["amounts"] = new JsonObject());
        await InvalidTable("chances", tables => tables["trinket_chance_table"]![0]!["chances"] = new JsonObject());
        await InvalidTable("resolve_xp_table", tables => tables["resolve_xp_table"]![1]![1] = new JsonObject());
        foreach (var field in new[] { "item_table", "resolve_xp_table" })
        {
            await InvalidTable(field, tables => tables[field]![1] = null);
            await InvalidTable(field, tables => tables[field]![1]![1] = null);
            Assert((await Preview(longKey)).Preview.Result!.Rewards.Any(item => item.Type == "gold" && item.Amount == 4500),
                "A null reward cell at another length should not affect the selected row.");
        }
        foreach (var (table, field) in new[] { ("heirloom_amount_table", "amounts"), ("trinket_chance_table", "chances") })
        {
            await InvalidTable(field, tables => tables[table]![0]!.AsObject().Remove(field));
            await InvalidTable(field, tables => tables[table]![0]![field] = null);
            await InvalidTable(field, tables => tables[table]![0]![field]![1] = null);
            await InvalidTable(field, tables => tables[table]![0]![field]![1]![1] = null);
        }
        await InvalidTable("types", tables => tables["heirloom_type_map"]![0]!.AsObject().Remove("types"));
        var partial = JsonNode.Parse(original[generationPath])!.AsObject();
        partial["generation"]!["rewards"]!["resolve_xp_table"] = null;
        JsonSupport.WriteObject(generationPath, partial);
        var skipped = await Preview(shortKey);
        Assert(skipped.Preview.Warnings.Contains(EditorText.Format("QuestBoard_NullRewardTable", "resolve_xp_table")) &&
            skipped.Preview.Result!.Rewards.Any(item => item.Type == "gold" && item.Amount == 3000),
            "A null optional table is skipped with a warning, preserving the other rewards.");
        var extra = JsonNode.Parse(original[levelsPath])!.AsObject();
        extra["generation"]!["rewards"] = null;
        JsonSupport.WriteObject(levelsPath, extra);
        File.WriteAllText(generationPath, original[generationPath]);
        var fromOtherSource = await Preview(shortKey);
        Assert(fromOtherSource.Preview.Warnings.Contains(EditorText.Format("QuestBoard_NullRewardTable", "rewards")) &&
            fromOtherSource.Preview.Result!.Rewards.Any(item => item.Type == "gold" && item.Amount == 3000),
            "A null rewards section in another file must not discard the loaded matrices.");
        File.WriteAllText(levelsPath, original[levelsPath]);

        var zero = JsonNode.Parse(original[generationPath])!.AsObject();
        var zeroTables = zero["generation"]!["rewards"]!;
        zeroTables["resolve_xp_table"]![1]![1] = 0;
        zeroTables["trinket_chance_table"]![0]!["chances"]![1]![1] = 0;
        zeroTables["heirloom_amount_table"]![0]!["amounts"]![1]![1] = 0;
        JsonSupport.WriteObject(generationPath, zero);
        var zeroPreview = await Preview(shortKey);
        var proposed = JsonSupport.ReadObject(zeroPreview.File.ProposedDecodedPath);
        var created = proposed["base_root"]!["quests"]![zeroPreview.Preview.Result!.SaveKey]!;
        Assert(created["completion_reward"]!["resolve_xp"]!.GetValue<int>() == 0 &&
            zeroPreview.Preview.Result.Rewards is [{ Type: "gold", Amount: 3000 }] && zeroPreview.Preview.Warnings.Count == 0,
            "Explicit zero amounts, XP and chance must remain valid.");
        var sparse = JsonNode.Parse(original[generationPath])!.AsObject();
        sparse["generation"]!["rewards"] = JsonNode.Parse("""{"item_table":[[],[]],"resolve_xp_table":[]}""");
        JsonSupport.WriteObject(generationPath, sparse);
        Assert((await Preview(shortKey)).Preview.Result!.Rewards.Count == 0,
            "Optional empty tables and absent cells still represent no rewards.");
        File.WriteAllText(generationPath, original[generationPath]);
    }

    private static async Task VerifyBoardBackupChecksAsync(string root, DsonSaveCodec codec,
        PreparedQuestBoardEdit edit, string definition)
    {
        foreach (var changeSave in new[] { true, false })
        {
            var backups = Path.Combine(root, changeSave ? "save-change" : "definition-change");
            var path = changeSave ? Path.Combine(edit.Profile.ProfileDirectory, "persist.town.json") : definition;
            var before = File.ReadAllBytes(path);
            var changed = false;
            var replaced = false;
            // The first game check after backup runs inside the pre-replacement guard.
            var service = new SaveEditService(codec, new(root, Path.Combine(root, "work"), backups), () =>
            {
                if (!changed && Directory.Exists(backups) &&
                    Directory.EnumerateFiles(backups, "backup-manifest.json", SearchOption.AllDirectories).Any())
                {
                    File.AppendAllText(path, "\n");
                    changed = true;
                }
                return false;
            }) { AfterTargetReplace = _ => replaced = true };
            Exception failure;
            try { failure = await CaptureSaveFailureAsync(() => service.CommitAsync(edit)); }
            finally { File.WriteAllBytes(path, before); }
            Assert(changed && replaced == !changeSave &&
                failure.GetBaseException().Message == EditorText.Get(changeSave ? "QuestBoard_SaveChanged" : "QuestBoard_DefinitionChanged"),
                $"After backup, reject changed saves before replacement and changed resources afterwards. Changed {path}, replaced={replaced}, error={failure}");
            Assert(ProfileFilesHash(edit.Profile.ProfileDirectory)["persist.quest.json"]
                    .Equals(edit.File.OriginalSha256, StringComparison.OrdinalIgnoreCase),
                "A failed board guard must leave the original quest bytes on disk.");
        }
    }

    private static async Task AssertBoardRejectedAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected rejection: " + message);
    }

    private static JsonObject BoardTestQuest(string id)
    {
        var result = JsonNode.Parse("""
        {"id":"placeholder","map_name":"","torch_setting":"","raid_rules_override":"","is_plot_quest":false,
         "type":"explore","dungeon":"weald","difficulty":1,"length":1,"counted_in_generation":true,
         "goal_ids":["explore_all_rooms"],"progression_goal_ids":[],"use_default_progression_goals":true,
         "completion_reward":{"resolve_xp":2,"items_definition":{"items":{}}},"threshold_rewards":{},
         "completion_threshold":0,"is_from_town_event":false}
        """)!.AsObject();
        result["id"] = id;
        return result;
    }

    private static Dictionary<string, string> ProfileFilesHash(string directory) => Directory.GetFiles(directory, "persist*.json")
        .ToDictionary(path => Path.GetFileName(path)!, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))!;

    private static void RunQuestBoardEditUiContracts(string root, QuestBoardSnapshot snapshot, QuestBoardEditCatalog catalog)
    {
        var window = new MainWindow(Path.Combine(root, "ui-language.json"), gameRunningProbe: () => false)
        { Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            window.Show();
            ((TabItem)window.FindName("BattleTab")).IsSelected = true;
            var board = (QuestBoardPreview)window.FindName("QuestBoardPanel");
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var editHandler = typeof(MainWindow).GetMethod("QuestBoardPanel_SaveEditRequested", flags)!;
            var browseHandler = typeof(MainWindow).GetMethod("CanStartProfileOperation", flags)!;
            board.SaveEditRequested -= editHandler.CreateDelegate<Func<QuestBoardEditRequest, Task>>(window);
            board.ProfileBrowseChecking -= browseHandler.CreateDelegate<Func<bool>>(window);
            var allowed = true;
            board.ProfileBrowseChecking += () => allowed;
            var requests = new List<QuestBoardEditRequest>();
            board.SaveEditRequested += request => { requests.Add(request); return Task.CompletedTask; };
            board.IsEnabled = true;
            board.SetProfileLoaded(true);
            board.SynchronizeProfile(snapshot, catalog, contentChanged: true);
            FlushLanguageBindings();
            Assert(((MenuItem)board.CreateRegionMenu().Items[0]).Items.Count ==
                catalog.Regions.Count(region => catalog.Templates.Any(item =>
                    item.Quest.Dungeon == region.Id && item.UnavailableReason.Length == 0)),
                "Empty-map creation reaches every region with verified templates, including currently hidden regions.");
            var first = board.Entries[0];
            board.SynchronizeProfile(snapshot, catalog with
            {
                Templates = catalog.Templates.Select(t => t with { UnavailableReason = "Unresolved" }).ToArray()
            }, contentChanged: false);
            var blockedMenu = board.CreateTaskMenu(first.RegionId, first.Key);
            Assert(((MenuItem)board.CreateRegionMenu().Items[0]) is { IsEnabled: false, Items.Count: 0 } &&
                ((MenuItem)blockedMenu.Items[0]) is { IsEnabled: false, Items.Count: 0 } &&
                ((MenuItem)blockedMenu.Items[1]).IsEnabled && board.Entries.Count == snapshot.Quests.Count,
                "Excluding every template disables creation and replacement without hiding or locking saved quests.");
            board.SynchronizeProfile(snapshot, catalog, contentChanged: false);
            var remove = (MenuItem)board.CreateTaskMenu(first.RegionId, first.Key).Items[1];
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(requests.Single() == new QuestBoardEditRequest(QuestBoardEditKind.Delete, snapshot.SourceSha256, first.Quest.SaveKey),
                "Deleting dispatches the exact saved slot and snapshot hash, without a fixture mutation.");
            Assert(board.Entries.Count == snapshot.Quests.Count, "Saved board stays unchanged until synchronization publishes the write result.");
            allowed = false;
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(requests.Count == 1, "The shared game/ready guard blocks dispatch from an already-open menu.");
            allowed = true;

            void Choose(Guid? previous, bool changeSnapshot)
            {
                Exception? failure = null;
                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var dialog = Application.Current.Windows.OfType<QuestBoardPreviewDialog>().Single();
                    try
                    {
                        var grid = (DataGrid)dialog.FindName("ChoiceGrid");
                        Assert(grid.Items.Cast<QuestBoardPreviewDialog.Row>().All(row => row.Template.UnavailableReason.Length == 0),
                            "Neither add nor replace may offer an unverified template.");
                        grid.SelectedIndex = 0;
                    if (changeSnapshot)
                        board.SynchronizeProfile(snapshot with { SourceSha256 = "changed" }, catalog, contentChanged: false);
                        ((Button)dialog.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    catch (Exception error) { failure = error; dialog.Close(); }
                }));
                var menu = board.CreateTaskMenu(first.RegionId, previous);
                var group = ((MenuItem)menu.Items[0]).Items.OfType<MenuItem>()
                    .Single(item => item.Tag is QuestBoardCategory.Explore);
                group.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (failure is not null) throw failure;
            }
            Choose(null, false);
            Assert(requests.Count == 2 && requests[^1].Kind == QuestBoardEditKind.Create && requests[^1].SaveKey is null &&
                catalog.Templates.Any(item => item.Key == requests[^1].TemplateKey), "The real filtered picker dispatches a catalog template, not a sample ID.");
            Choose(first.Key, false);
            Assert(requests.Count == 3 && requests[^1].Kind == QuestBoardEditKind.Replace && requests[^1].SaveKey == first.Quest.SaveKey,
                "Replacement retains the selected saved slot.");
            Choose(first.Key, true);
            Assert(requests.Count == 3, "A snapshot change while picking invalidates the selection before preview dispatch.");
            board.SetProfileLoaded(false);
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(requests.Count == 3, "Unloading prevents stale command dispatch.");
        }
        finally { window.Close(); }
    }

    private static async Task RunNativeQuestBoardEditsAsync(string root, string originalProfile)
    {
        var originalHashes = ProfileFilesHash(originalProfile);
        var directory = Path.Combine(root, "profile_0");
        Directory.CreateDirectory(directory);
        foreach (var path in Directory.GetFiles(originalProfile, "persist*.json"))
            File.Copy(path, Path.Combine(directory, Path.GetFileName(path)));
        var codec = DsonSaveCodec.CreateNative();
        var profile = SteamDiscovery.OpenProfile(directory);
        var content = await ActiveContentResolver.ResolveAsync(profile, @"E:\Steam\steamapps\common\DarkestDungeon",
            @"E:\Steam\steamapps\workshop\content\262060", @"E:\Steam\steamapps\common\DarkestDungeon\mods",
            codec, Path.Combine(root, "resolve"));
        var saves = new Dictionary<string, JsonObject>();
        foreach (var path in Directory.GetFiles(directory, "persist*.json"))
        {
            var decoded = Path.Combine(root, "decoded", Path.GetFileName(path));
            Directory.CreateDirectory(Path.GetDirectoryName(decoded)!);
            await codec.DecodeAsync(path, decoded);
            saves[Path.GetFileName(path)] = JsonSupport.ReadObject(decoded);
        }
        var catalog = QuestBoardEditCatalog.Load(content);
        var snapshot = QuestBoardSnapshotReader.Read(content, saves["persist.quest.json"], originalHashes["persist.quest.json"],
            saves.GetValueOrDefault("persist.progression.json"));
        File.WriteAllText(Path.Combine(root, "snapshot.json"), JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(root, "catalog.json"), JsonSerializer.Serialize(catalog, new JsonSerializerOptions { WriteIndented = true }));
        Assert(catalog.Templates.Count > 0, "Actual active content supplies task templates: " + string.Join(";", catalog.Issues));
        var initializer = new TownEventInitializer(content, 23);
        var results = new List<object>();
        var failed = 0;
        var unavailable = 0;
        foreach (var template in catalog.Templates)
        {
            if (template.UnavailableReason.Length > 0)
            {
                unavailable++;
                results.Add(new { template.Key, template.Quest.Id, Result = "unavailable", Reason = template.UnavailableReason });
                continue;
            }
            var copy = saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            copy["persist.quest.json"]["base_root"]!["quests"] = new JsonObject();
            try
            {
                var quest = initializer.CreateBoardQuest(copy, template.Key, []);
                var questDocument = copy["persist.quest.json"];
                var source = Path.Combine(root, "native-proposed.json");
                JsonSupport.WriteObject(source, questDocument);
                var encoded = Path.Combine(root, "native-encoded.json");
                await codec.EncodeAsync(source, encoded, Path.Combine(directory, "persist.quest.json"));
                var decoded = Path.Combine(root, "native-roundtrip.json");
                await codec.DecodeAsync(encoded, decoded);
                Assert(JsonNode.DeepEquals(questDocument, JsonSupport.ReadObject(decoded)), "Actual quest roundtrip: " + template.Key);
                results.Add(new { template.Key, Id = quest["id"]!.GetValue<string>(), Result = "passed" });
            }
            catch (Exception error) { failed++; results.Add(new { template.Key, Error = error.ToString() }); }
        }
        File.WriteAllText(Path.Combine(root, "initialization-results.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        var service = new SaveEditService(codec, new SaveEditorLocations(root, Path.Combine(root, "work"), Path.Combine(root, "backups")));
        var hash = ProfileFilesHash(directory)["persist.quest.json"];
        var slot = saves["persist.quest.json"]["base_root"]!["quests"]!.AsObject().First().Key;
        var prepared = await service.PrepareQuestBoardEditAsync(profile, new(QuestBoardEditKind.Delete, hash, slot), content);
        await service.CommitAsync(prepared);
        var generated = catalog.Templates.First(item => !item.Quest.IsPlotQuest && item.UnavailableReason.Length == 0);
        var create = await service.PrepareQuestBoardEditAsync(profile,
            new(QuestBoardEditKind.Create, ProfileFilesHash(directory)["persist.quest.json"], TemplateKey: generated.Key), content);
        await service.CommitAsync(create);
        var existingIds = saves["persist.quest.json"]["base_root"]!["quests"]!.AsObject()
            .Select(pair => pair.Value!["id"]!.GetValue<string>()).ToHashSet();
        var lockedPlot = catalog.Templates.First(item => item.Quest.Id.StartsWith("plot_darkest_dungeon_", StringComparison.Ordinal) &&
            !existingIds.Contains(item.Quest.Id));
        var replace = await service.PrepareQuestBoardEditAsync(profile,
            new(QuestBoardEditKind.Replace, ProfileFilesHash(directory)["persist.quest.json"], create.Preview.Result!.SaveKey, lockedPlot.Key), content);
        await service.CommitAsync(replace);
        foreach (var pair in originalHashes.Where(pair => pair.Key != "persist.quest.json"))
            Assert(ProfileFilesHash(directory)[pair.Key] == pair.Value, "Live-shaped board edits preserve every other save: " + pair.Key);
        Assert(ProfileFilesHash(originalProfile).OrderBy(pair => pair.Key).SequenceEqual(originalHashes.OrderBy(pair => pair.Key)), "Native source profile must remain unchanged.");
        Console.WriteLine($"Native quest templates: {catalog.Templates.Count}; explicitly unavailable: {unavailable}; unexpected initialization failures: {failed}.");
        Console.WriteLine("Artifacts: " + root);
        Assert(failed == 0, "Review actual initialization failures in initialization-results.json.");
    }
}
