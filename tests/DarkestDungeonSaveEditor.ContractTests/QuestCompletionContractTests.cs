using System.Text.Json;
using System.Reflection;
using System.Windows.Controls;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    public static async Task RunQuestCompletionOnlyAsync(string repositoryRoot)
    {
        var root = Path.Combine(repositoryRoot, "artifacts", "quest-completion-contracts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        // Objective data copied from installed Base/DLC definitions and the effective
        // Sunward/Vermintide definitions inspected on 2026-10-29. Composite tests below
        // are explicit transaction controls, not claims about a real combined mission.
        const string definitionsJson = """
        {"goals":[
          {"id":"explore_all_rooms","type":"explore_room","data":{"amount":0,"percentage":0.9}},
          {"id":"battle_all_rooms","type":"battle_room","data":{"amount":0,"percentage":1}},
          {"id":"farm_battle_all_rooms","type":"battle_room","data":{"amount":0,"percentage":0.6}},
          {"id":"kill_formless_flesh_A","type":"kill_monster","data":{"monster_class_ids":["formless_guard_A","formless_melee_A","formless_ranged_A","formless_weak_A"],"amount":4}},
          {"id":"kill_practitioner","type":"kill_monster","data":{"monster_class_ids":["torii_D"],"amount":2}},
          {"id":"inventory_activate_beacons","type":"activate","data":{"curio_name":"beacon","amount":3}},
          {"id":"gather_bloodcrate","type":"activate","data":{"curio_name":"cc_wine_crate_quest","additional_loot":"BLOOD_CRATE","amount":3}},
          {"id":"gather_holy_relic","type":"activate","data":{"amount":1}},
          {"id":"gather_holy_relic","type":"gather","data":{"curio_name":"reliquary","item":{"type":"quest_item","id":"holy_relic","amount":3}}},
          {"id":"gather_tome","type":"gather","data":{"curio_name":"vermintide_bone_alter","item":{"type":"quest_item","id":"vermintide_tome","amount":3}}},
          {"id":"tutorial_final_room","type":"tutorial_room","data":{"room_id":"rooB"}},
          {"id":"town_progression_battle","type":"battle","data":{"amount":2,"percentage":0}},
          {"id":"unused_bad_item","type":"gather","data":{"item":{"id":"\ud800","amount":1}}}
        ]}
        """;
        var gameDirectory = Path.Combine(root, "game");
        CreateBaseGameResources(gameDirectory);
        var definitionPath = WriteMultiMash(gameDirectory, "campaign/quest/quest.types.json", definitionsJson);
        var source = new ActiveContentSource("base", "Base game", "base", gameDirectory, 0);
        var profileRoot = Path.Combine(root, "profile_0");
        Directory.CreateDirectory(profileRoot);
        // Persistent expeditions must write the active nested pair, not stale root files.
        var profile = new SaveProfile("profile_0", profileRoot, Path.Combine(profileRoot, "persist.estate.json"), "test", DateTime.UtcNow)
            { RaidSaveRelativeDirectory = "plot_trial" };
        Directory.CreateDirectory(Path.GetDirectoryName(profile.MapSavePath)!);
        var gamePath = WriteMultiMash(profileRoot, "persist.game.json",
            """{"base_root":{"inraid":true,"raiddungeon":"weald","raid_save":"plot_trial","date":{"week":13}}}""");
        foreach (var save in new[] { "estate", "town", "roster", "upgrades" })
            File.WriteAllText(Path.Combine(profileRoot, $"persist.{save}.json"), """{"base_root":{}}""");
        WriteMultiMash(gameDirectory, "inventory/fixture.inventory.items.darkest",
            "inventory_item: .type quest_item .id holy_relic .base_stack_limit 1\n");
        WriteMultiMash(gameDirectory, "inventory/fixture.inventory.system_configs.darkest",
            "inventory_system_config: .type raid .max_slots 16\n");
        var content = new ActiveContentSnapshot(profile, "base", [source], [], root, gamePath, 0, ComputeSha256(gamePath));
        // A file that cannot be parsed can hide an effective goal and must block completion.
        // Individual invalid entries must not block unrelated goals in the same resource set.
        var otherTypes = WriteMultiMash(gameDirectory, "campaign/quest/other.quest.types.json", "{");
        var originalCulture = EditorText.Culture;
        try
        {
            foreach (var language in new[] { "zh-CN", "en" })
            foreach (var badJson in new[] { "{", "[]" })
            {
                EditorText.Initialize(language, EditorText.SystemCulture);
                File.WriteAllText(otherTypes, badJson);
                var error = CaptureSaveFailure(() => QuestBoardSnapshotReader.ReadGoalDefinitions(content));
                var reason = badJson == "[]" ? EditorText.Get("Resource_InvalidRoot") : EditorText.Format("Resource_JsonPosition", 1, 2);
                Assert(error is InvalidDataException && error.Message.Contains(
                       EditorText.Format("QuestBoard_ReadResource", otherTypes, reason), StringComparison.OrdinalIgnoreCase) &&
                       error.Message.Contains(language == "zh-CN" ? "无法读取任务板资源" : "Could not read quest board resource"),
                    $"An unreadable quest file must stop completion with a localized path and cause. {error.Message}");
            }
        }
        finally { EditorText.Initialize(originalCulture.Name, EditorText.SystemCulture); }
        File.WriteAllText(otherTypes, """{"goals":{"0":{"id":"missing_goal","type":"battle_room","data":{"percentage":1}}}}""");
        WriteMultiMash(gameDirectory, "campaign/quest/unused.quest.types.json", """{"goals":[{"id":1},{"id":"\ud800"}]}""");
        var definitions = QuestBoardSnapshotReader.ReadGoalDefinitions(content);
        Assert(!definitions.ContainsKey(NativeResourceIdentity.HashCString("missing_goal")),
            "Object-shaped goals must not supply definitions to completion.");
        var map = CompletionTestMap();
        var codec = DsonSaveCodec.CreateNative();
        var gameRunning = false;
        var locations = new SaveEditorLocations(root, Path.Combine(root, "work"), Path.Combine(root, "backups"));
        var service = new SaveEditService(codec, locations, () => gameRunning);
        var item = new QuantityItemDefinition("quest_item", "holy_relic", QuantityItemStorageKind.RaidInventory,
            1, false, 0, "base", "fixture.inventory.items.darkest", false, ["base"]);
        QuantityItemCatalogResult Inventory(JsonObject _) => new([item], [], "")
        { RaidStorage = new(16, "base", "fixture.inventory.system_configs.darkest", source, ""), SaveContext = QuantityItemSaveContext.Raid };
        BattleMapSnapshot Snapshot(JsonObject raid) => BattleMapSnapshotReader.Parse(profileRoot, profile.MapSavePath,
            profile.RaidSavePath, "", "", map, raid);
        (JsonObject Map, JsonObject Raid, QuestCompletionPreview Preview) Complete(params string[] ids)
        {
            var raid = CompletionTestRaid(ids);
            return QuestCompletionSaveEditor.Complete(map, raid, Snapshot(raid), definitions, Inventory);
        }
        JsonNode? Goal(JsonObject raid, string id) => raid["base_root"]!["raid_instance"]![id];
        var originalMap = map.ToJsonString();

        var exploration = Complete("explore_all_rooms");
        Assert(Goal(exploration.Raid, "explore_all_rooms")!["explored_room_count"]!.GetValue<int>() == 9,
            "Ten ordinary rooms at 90 percent require nine; the room with a type-2 door is excluded.");
        Assert(exploration.Map.ToJsonString() == originalMap, "Exploration counters do not rewrite the map.");
        var kill = Complete("kill_formless_flesh_A");
        Assert(Goal(kill.Raid, "kill_formless_flesh_A")!["monster_kill_count"]!.GetValue<int>() == 4 &&
               kill.Map.ToJsonString() == originalMap, "The Flesh goal uses four native kills, not its single displayed boss.");
        var modKill = Complete("kill_practitioner");
        Assert(Goal(modKill.Raid, "kill_practitioner")!["monster_kill_count"]!.GetValue<int>() == 2,
            "The actual Sunward goal requires two kills and is not classified by a quest ID containing wave.");
        foreach (var id in new[] { "inventory_activate_beacons", "gather_bloodcrate" })
        {
            var activated = Complete(id);
            Assert(Goal(activated.Raid, id)!["curios_activated_count"]!.GetValue<int>() == 3 &&
                   activated.Raid["base_root"]!["party"]!["inventory"]!["items"]!.AsObject().Count == 0,
                "Activation marks the objective without simulating interaction loot; a gather-prefixed ID is not a gather type.");
        }
        var battles = Complete("battle_all_rooms");
        var dynamic = battles.Map["base_root"]!["map"]!["static_dynamic"]!["areas"]!;
        Assert(battles.Preview.DeletedBattles == 2 && dynamic["rooB"]!["tiles"]!["tile0"]!["content"]!.GetValue<int>() == 0 &&
               dynamic["rooC"]!["tiles"]!["tile0"]!["content"]!.GetValue<int>() == 0 &&
               dynamic["rooS"]!["tiles"]!["tile0"]!["content"]!.GetValue<int>() == 1,
            "Clear-battle completion deletes ordinary required battles, leaving hidden-room battles outside the goal.");
        Assert(dynamic["rooB"]!["tiles"]!["tile0"]!["curio_prop"]!.GetValue<int>() == 0 &&
               battles.Map["base_root"]!["map"]!["static_dynamic"]!["static_save"]!["base_root"]!["areas"]!["rooB"]!["tiles"]!["tile0"]!["cur"]!.GetValue<int>() == 0,
            "Existing deletion clears treasure/curio bindings as approved.");
        Assert(Goal(battles.Raid, "battle_all_rooms")!["target_battle_count"]!.GetValue<int>() == 0,
            "The remaining ordinary battle-room count is zero, matching the native startup target.");
        var gather = Complete("gather_holy_relic");
        Assert(RaidInventorySaveEditor.CountAmount(gather.Raid, item) == 3 && gather.Preview.AddedItems == 3,
            "Gather uses actual one-per-stack relics, not a fabricated progress counter.");
        var mod = Path.Combine(root, "gather-items");
        WriteMultiMash(mod, "modfiles.txt", "inventory/missing.inventory.items.darkest\ninventory/z.inventory.items.darkest\n");
        WriteMultiMash(mod, "inventory/z.inventory.items.darkest",
            "inventory_item: .type quest_item .id vermintide_tome .base_stack_limit 1\n");
        var partial = content with { Sources = [source, new ActiveContentSource("mod", "Mod", "local", mod, -1000)] };
        QuantityItemCatalogResult PartialInventory(JsonObject raid) => QuantityItemCatalog.LoadRaid(partial, raid);
        var relicRaid = CompletionTestRaid(["gather_holy_relic"]);
        var partialInventory = PartialInventory(relicRaid);
        Assert(partialInventory.DefinitionReadFailures.Count > 0 &&
               !partialInventory.Items.Single(i => i.ItemId == "holy_relic").HasProviderConflict &&
               partialInventory.Items.Single(i => i.ItemId == "vermintide_tome").HasProviderConflict,
            "A missing file can hide an earlier definition of the tome but not of the base game relic.");
        var verified = QuestCompletionSaveEditor.Complete(map, relicRaid, Snapshot(relicRaid), definitions, PartialInventory);
        Assert(verified.Preview.AddedItems == 3 && RaidInventorySaveEditor.CountAmount(verified.Raid, item) == 3,
            "An unrelated file failure must not block a verified gather item.");
        Reject(CompletionTestRaid(["gather_tome"]), inventory: PartialInventory);
        Reject(CompletionTestRaid(["gather_holy_relic", "gather_tome"]), inventory: PartialInventory);
        Reject(relicRaid, inventory: r => Inventory(r) with { Items = [item, item] });
        Reject(relicRaid, inventory: r => Inventory(r) with { Items = [item with { SourcePath = "" }] });
        Reject(relicRaid, inventory: r => Inventory(r) with { RaidStorage = null });
        void Reject(JsonObject raid, IReadOnlyDictionary<uint, QuestCompletionSaveEditor.Goal>? goals = null,
            Func<JsonObject, QuantityItemCatalogResult>? inventory = null)
        {
            var before = raid.ToJsonString();
            var rejected = false;
            try { QuestCompletionSaveEditor.Complete(map, raid, Snapshot(raid), goals ?? definitions, inventory ?? Inventory); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException) { rejected = true; }
            Assert(rejected && raid.ToJsonString() == before && map.ToJsonString() == originalMap,
                "Unsupported or nonstationary input must fail without any partial mutation.");
        }
        var bounded = item with { InventoryType = new string('t', 63), ItemId = new string('i', 60) + "物" };
        const string gatherId = "gather_holy_relic";
        var gatherKey = NativeResourceIdentity.HashCString(gatherId);
        QuestCompletionSaveEditor.Goal ReadGather(string itemId)
        {
            var data = new { item = new { type = bounded.InventoryType + "_suffix", id = itemId, amount = 2 }, additional_loot = "bonus" };
            var doc = JsonSerializer.SerializeToElement(new { goals = new[] { new { id = gatherId, type = "gather", data } } });
            var board = new Dictionary<uint, QuestBoardSnapshotReader.BoardGoal>();
            QuestBoardSnapshotReader.AddBoardGoals(doc, board);
            var goal = QuestCompletionSaveEditor.Goal.Read(doc.GetProperty("goals")[0]);
            Assert(board[gatherKey].Error == goal.Error && board[gatherKey].ItemType == goal.ItemType && board[gatherKey].ItemId == goal.ItemId,
                "The board and force completion must read the same bounded gather item.");
            return goal;
        }
        var longReference = ReadGather(bounded.ItemId + "_suffix");
        Assert(longReference.ItemType == bounded.InventoryType && longReference.ItemId == bounded.ItemId,
            "Gather type and ID each retain 63 UTF-8 bytes, including a full final multibyte character.");
        var boundedGoals = new Dictionary<uint, QuestCompletionSaveEditor.Goal> { [gatherKey] = longReference };
        QuantityItemCatalogResult GatherInventory(params QuantityItemDefinition[] items) => Inventory(relicRaid) with { Items = items };
        var boundedResult = QuestCompletionSaveEditor.Complete(map, relicRaid, Snapshot(relicRaid), boundedGoals, _ => GatherInventory(bounded));
        Assert(boundedResult.Preview.AddedItems == 2 && RaidInventorySaveEditor.CountAmount(boundedResult.Raid, bounded) == 2,
            "A unique bounded reference must add only the required items, without extra interaction loot.");
        Reject(relicRaid, boundedGoals, _ => GatherInventory(bounded with { ItemId = bounded.ItemId + "_suffix" }));
        Reject(relicRaid, boundedGoals, _ => GatherInventory(bounded, bounded));
        Reject(relicRaid, boundedGoals, _ => GatherInventory(bounded with { HasProviderConflict = true }));
        var split = ReadGather(new string('i', 62) + "物");
        Assert(split.Error == EditorText.Format("QuestBoard_TruncatedGoalItem", gatherId),
            "A split character must not silently select a shorter item.");
        boundedGoals[gatherKey] = split;
        Reject(relicRaid, boundedGoals, _ => GatherInventory(bounded with { ItemId = new string('i', 62) }));

        foreach (var type in new[] { "kill_monster", "activate", "encounter_monster", "deaths_door", "trait_applied",
                     "gather", "explore_room", "battle_room", "battle" })
        foreach (var count in new[] { "-1", "1.5", "\"2\"", "null", "2147483648" })
        {
            var counter = new { amount = JsonSerializer.Deserialize<JsonElement>(count) };
            object data = type == "gather" ? new { amount = 2, item = counter } : counter;
            var invalid = JsonSerializer.SerializeToElement(new { goals = new[] { new { id = "bad_count", type, data } } });
            var board = new Dictionary<uint, QuestBoardSnapshotReader.BoardGoal>();
            QuestBoardSnapshotReader.AddBoardGoals(invalid, board);
            var goal = QuestCompletionSaveEditor.Goal.Read(invalid.GetProperty("goals")[0]);
            var key = NativeResourceIdentity.HashCString("bad_count");
            Assert(board[key].Error == EditorText.Format("QuestBoard_InvalidGoalAmount", "bad_count") && goal.Amount is null,
                $"Board and completion must reject {count} as a {type} counter.");
            Reject(CompletionTestRaid(["bad_count"]), new Dictionary<uint, QuestCompletionSaveEditor.Goal> { [key] = goal });
        }
        foreach (var (type, data, reason) in new[]
        {
            ("kill_monster", "{}", "QuestBoard_InvalidGoalAmount"),
            ("activate", "null", "QuestBoard_InvalidGoalAmount"),
            ("encounter_monster", "false", "QuestBoard_InvalidGoalAmount"),
            ("trait_applied", "{}", "QuestBoard_InvalidGoalAmount"),
            ("deaths_door", "{}", "QuestBoard_InvalidGoalAmount"),
            ("gather", """{"amount":3,"item":false}""", "QuestBoard_InvalidGoalItem"),
            ("gather", """{"amount":3}""", "QuestBoard_InvalidGoalItem"),
            ("gather", """{"item":{"type":"quest_item","id":"relic"}}""", "QuestBoard_InvalidGoalAmount"),
            ("gather", """{"item":{"type":"quest_item","amount":2}}""", "QuestBoard_InvalidGoalItem"),
            ("gather", """{"item":{"id":"relic","amount":2}}""", "QuestBoard_InvalidGoalItem")
        })
        {
            using var invalid = JsonDocument.Parse($$"""{"goals":[{"id":"bad_goal","type":"{{type}}","data":{{data}}}]}""");
            var board = new Dictionary<uint, QuestBoardSnapshotReader.BoardGoal>();
            QuestBoardSnapshotReader.AddBoardGoals(invalid.RootElement, board);
            var goal = QuestCompletionSaveEditor.Goal.Read(invalid.RootElement.GetProperty("goals")[0]);
            var key = NativeResourceIdentity.HashCString("bad_goal");
            Assert(board[key].Error == EditorText.Format(reason, "bad_goal") && board[key].Error == goal.Error,
                $"The board and completion must reject the same incomplete {type} definition.");
            Reject(CompletionTestRaid(["bad_goal"]), new Dictionary<uint, QuestCompletionSaveEditor.Goal> { [key] = goal });
        }
        foreach (var type in new[] { "explore_room", "battle_room", "battle" })
        foreach (var value in new[] { null, "null", "\"bad\"", "-0.5", "0", "1.1", "1e100" })
        {
            var data = value is null ? "{}" : $$"""{"percentage":{{value}}}""";
            using var invalid = JsonDocument.Parse($$"""
                {"goals":[{"id":"bad_explore","type":"{{type}}","data":{{data}}}]}
                """);
            var board = new Dictionary<uint, QuestBoardSnapshotReader.BoardGoal>();
            QuestBoardSnapshotReader.AddBoardGoals(invalid.RootElement, board);
            var key = NativeResourceIdentity.HashCString("bad_explore");
            var goal = QuestCompletionSaveEditor.Goal.Read(invalid.RootElement.GetProperty("goals")[0]);
            Assert(board[key].Error == EditorText.Format("QuestBoard_InvalidGoalPercentage", "bad_explore") &&
                goal.Error == board[key].Error, $"An invalid percentage must not result in a zero target for {type}.");
            var raid = CompletionTestRaid(["bad_explore"]);
            raid["base_root"]!["raid_instance"]!["bad_explore"] = new JsonObject { ["target_room_count"] = 9 };
            Reject(raid, new Dictionary<uint, QuestCompletionSaveEditor.Goal>
                { [key] = goal });
        }
        var fixedGoal = JsonSerializer.SerializeToElement(new
            { id = "fixed_explore", type = "explore_room", data = new { amount = 3, percentage = "unused" } });
        var fixedRaid = CompletionTestRaid(["fixed_explore"]);
        var fixedResult = QuestCompletionSaveEditor.Complete(map, fixedRaid, Snapshot(fixedRaid),
            new Dictionary<uint, QuestCompletionSaveEditor.Goal>
            { [NativeResourceIdentity.HashCString("fixed_explore")] = QuestCompletionSaveEditor.Goal.Read(fixedGoal) }, Inventory);
        Assert(Goal(fixedResult.Raid, "fixed_explore")!["target_room_count"]!.GetValue<int>() == 3,
            "Fixed room counts do not require a percentage.");
        foreach (var data in new[] { "{}", """{"percentage":null}""", """{"percentage":"bad"}""",
                     """{"percentage":-0.5}""", """{"percentage":0}""", """{"percentage":1.1}""",
                     """{"percentage":1e100}""", """{"amount":1,"percentage":1}""" })
        {
            using var invalid = JsonDocument.Parse($$"""{"id":"battle_all_rooms","type":"battle_room","data":{{data}}}""");
            var goals = new Dictionary<uint, QuestCompletionSaveEditor.Goal>(definitions)
            {
                [NativeInventoryIdentity.HashSavedField("battle_all_rooms")] = QuestCompletionSaveEditor.Goal.Read(invalid.RootElement)
            };
            Reject(CompletionTestRaid(["battle_all_rooms"]), goals);
        }
        Assert(Complete("farm_battle_all_rooms").Preview.DeletedBattles == 2,
            "A valid fractional clear-room objective still removes the required battles.");
        var wave = CompletionTestRaid(["battle_all_rooms"]); wave["base_root"]!["raid_instance"]!["type"] = "wave"; Reject(wave);
        Reject(CompletionTestRaid(["tutorial_final_room"]));
        var fighting = CompletionTestRaid(["battle_all_rooms"]); fighting["base_root"]!["inbattle"] = true; Reject(fighting);
        Reject(CompletionTestRaid(["missing_goal"]));
        Reject(CompletionTestRaid(["unused_bad_item"]));
        // A known progression definition is deliberately placed in the main list solely
        // to test refusal of the unsolved fixed-count case, not as a claimed real quest.
        Reject(CompletionTestRaid(["battle_all_rooms", "town_progression_battle"]));
        var full = CompletionTestRaid(["gather_holy_relic"]);
        for (var i = 0; i < 16; i++) full["base_root"]!["party"]!["inventory"]!["items"]![i.ToString()] =
            new JsonObject { ["type"] = "gold", ["id"] = "", ["amount"] = 100 };
        Reject(full);
        var unreachable = CompletionTestRaid(["gather_holy_relic"]);
        var bag = unreachable["base_root"]!["party"]!["inventory"]!["items"]!.AsObject();
        foreach (var slot in new[] { "0", "1", "16" })
            bag[slot] = new JsonObject { ["type"] = "quest_item", ["id"] = "holy_relic", ["amount"] = 1 };
        Reject(unreachable);
        bag.Remove("16");
        bag["15"] = new JsonObject { ["type"] = "quest_item", ["id"] = "holy_relic", ["amount"] = 1 };
        Assert(QuestCompletionSaveEditor.Complete(map, unreachable, Snapshot(unreachable), definitions, Inventory)
            .Preview.AddedItems == 0, "Three addressable items already meet the gather goal.");
        Console.WriteLine("PASS: an unreachable slot cannot satisfy gather before the inventory capacity check.");

        async Task Encode(string name, JsonObject document)
        {
            var input = WriteMultiMash(root, "input/" + name, document.ToJsonString());
            await codec.EncodeAsync(input, profile.RaidLocation.GetPath(name), null);
        }
        // Explicit composite transaction fixture: exercise a map AND a raid replacement.
        var transactionRaid = CompletionTestRaid(["battle_all_rooms", "kill_formless_flesh_A", "gather_holy_relic"]);
        await Encode("persist.map.json", map);
        await Encode("persist.raid.json", transactionRaid);
        File.WriteAllText(Path.Combine(profileRoot, "persist.map.json"), "stale root map");
        File.WriteAllText(Path.Combine(profileRoot, "persist.raid.json"), "stale root raid");
        var originals = ProfileFilesHash(profileRoot);
        var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profileRoot);
        await VerifyClosingManifestCheckAsync(root, content, (writer, active) =>
            writer.PrepareQuestCompletionAsync(profile, snapshot, active), EditorText.Get("QuestBoard_DefinitionChanged"));
        var prepared = await service.PrepareQuestCompletionAsync(profile, snapshot, content);
        var staleHashes = new Dictionary<string, string>(prepared.SourceHashes) { ["persist.game.json"] = new string('0', 64) };
        var staleGame = await CaptureSaveFailureAsync(() => service.CommitAsync(prepared with { SourceHashes = staleHashes }));
        Assert(staleGame is InvalidOperationException && staleGame.Message == EditorText.Get("QuestCompletion_Changed"),
            "A matching content snapshot cannot override the quest completion guard's main save hash.");
        Assert(prepared.Files.Count == 2 && prepared.Files.All(file => DsonSaveCodec.IsDson(file.EncodedPath)) &&
               ProfileFilesHash(profileRoot).OrderBy(p => p.Key).SequenceEqual(originals.OrderBy(p => p.Key)),
            "Preview produces a native DSON roundtrip without touching the profile.");
        var failOnce = true;
        service.BeforeTargetReplace = path => { if (path == profile.RaidSavePath && failOnce) { failOnce = false; throw new IOException("Injected second-file failure"); } };
        var failed = false;
        try { await service.CommitAsync(prepared); } catch (InvalidOperationException) { failed = true; }
        Assert(failed && ProfileFilesHash(profileRoot).OrderBy(p => p.Key).SequenceEqual(originals.OrderBy(p => p.Key)),
            "A failure on the second file restores the first file, preserving the complete original profile.");
        service.BeforeTargetReplace = path => gameRunning = path == profile.RaidSavePath;
        try { await service.CommitAsync(prepared); throw new Exception("Second replacement accepted a game launch."); }
        catch (InvalidOperationException error) when (error.InnerException?.Message == EditorText.Get("BattleMapEditService_030")) { }
        Assert(gameRunning && ProfileFilesHash(profileRoot).OrderBy(p => p.Key).SequenceEqual(originals.OrderBy(p => p.Key)),
            "A game launch at the second replacement must block that write and still permit recovery of the first.");
        gameRunning = false;
        service.BeforeTargetReplace = null;
        var blockedLocations = locations with { BackupDirectory = Path.Combine(root, "receipt-failure") };
        var blockedWriter = new SaveEditService(codec, blockedLocations, () => false);
        string BlockedBackup() => Directory.GetDirectories(ProfileBackupPaths.Root(blockedLocations, profile)).Single();
        blockedWriter.AfterTargetReplace = path =>
        {
            if (path == profile.RaidSavePath) Directory.CreateDirectory(Path.Combine(BlockedBackup(), "commit-result.json"));
        };
        var publicationError = await CaptureSaveFailureAsync(() => blockedWriter.CommitAsync(prepared));
        Assert(publicationError is InvalidOperationException &&
            !File.Exists(PendingSavePath(blockedLocations, profile, BlockedBackup())) &&
            !File.Exists(Path.Combine(BlockedBackup(), "commit-result.json")) && !Directory.EnumerateFiles(BlockedBackup(), "*.tmp").Any() &&
            ProfileFilesHash(profileRoot).OrderBy(p => p.Key).SequenceEqual(originals.OrderBy(p => p.Key)),
            "Receipt publication failure after both nested writes must roll back both files and retire the pending write.");

        var pendingLocations = locations with { ApplicationDataDirectory = Path.Combine(root, "status-data"), BackupDirectory = Path.Combine(root, "status-failure") };
        var pendingWriter = new SaveEditService(codec, pendingLocations, () => false);
        string PendingBackup() => Directory.GetDirectories(ProfileBackupPaths.Root(pendingLocations, profile)).Single();
        FileStream? heldState = null;
        pendingWriter.AfterTargetReplace = path =>
        {
            if (path == profile.RaidSavePath)
                heldState = File.OpenRead(PendingSavePath(pendingLocations, profile, PendingBackup()));
        };
        Exception statusError;
        try { statusError = await CaptureSaveFailureAsync(() => pendingWriter.CommitAsync(prepared)); }
        finally { heldState?.Dispose(); }
        Assert(statusError is InvalidOperationException &&
            statusError.Message == EditorText.Format("SaveTransaction_RestoredPending", "complete-quest-objectives",
                PendingBackup(), PendingSavePath(pendingLocations, profile, PendingBackup())) &&
            ProfileFilesHash(profileRoot).OrderBy(p => p.Key).SequenceEqual(originals.OrderBy(p => p.Key)) &&
            !File.Exists(Path.Combine(PendingBackup(), "commit-result.json")) &&
            CaptureSaveFailure(() => SaveEditService.RequireNoUnfinishedSave(pendingLocations, profile)) is InvalidOperationException,
            "A failed recovery journal update must report restored files and a pending transaction that still blocks edits.");

        prepared = await service.PrepareQuestCompletionAsync(profile, snapshot, partial);
        Assert(prepared.Preview.AddedItems == 3, "A verified gather goal must also pass the service preview.");
        var reader = new ProfileCatalogSnapshotReader(partial, codec, gameDirectory, null, null, root);
        var before = await reader.ReadAsync();
        var result = await service.CommitAsync(prepared);
        VerifySaveJournal(result.BackupDirectory, "complete-quest-objectives",
            Path.Combine("plot_trial", "persist.map.json"), Path.Combine("plot_trial", "persist.raid.json"));
        var refreshed = await reader.RefreshCommittedAsync(new ProfileCatalogCommit(result), before.FileHashes)
            ?? throw new InvalidOperationException("A completed quest must refresh both expedition files together.");
        var relics = refreshed.QuantityItems.Items.Single(entry => entry.ItemId == "holy_relic");
        Assert(result.Files.Count == 2 && ProfileCatalogSnapshotReader.HashesEqual(refreshed.FileHashes,
                ProfileCatalogSnapshotReader.CaptureHashes(profile)) && relics.CurrentAmount == 3 &&
            relics.SavedEntryCount == 3 && refreshed.QuantityItems.RaidOccupiedSlots == 3 &&
            ReferenceEquals(refreshed.QuantityItems, (await reader.ReadAsync(refreshContent: true)).QuantityItems),
            "The next check must retain the completed map and three gathered relic stacks in the backpack.");
        Assert(File.Exists(Path.Combine(result.BackupDirectory, "plot_trial", "persist.map.json")) &&
               File.ReadAllText(Path.Combine(profileRoot, "persist.raid.json")) == "stale root raid" &&
               ComputeSha256(gamePath) == originals["persist.game.json"],
            "Commit backs up the nested expedition and never changes root leftovers, week or inraid.");
        await codec.DecodeAsync(profile.RaidSavePath, Path.Combine(root, "result.raid.json"));
        var committed = JsonSupport.ReadObject(Path.Combine(root, "result.raid.json"));
        Assert(JsonNode.DeepEquals(committed["base_root"]!["raid_instance"]!["town_progression_goals"],
            transactionRaid["base_root"]!["raid_instance"]!["town_progression_goals"]), "Town progression goals stay untouched.");
        Assert(JsonNode.DeepEquals(committed["base_root"]!["raid_instance"]!["completion_reward"],
            transactionRaid["base_root"]!["raid_instance"]!["completion_reward"]), "Native completion rewards stay untouched.");

        await RunWpfContractsAsync(async () =>
        {
            var view = new BattleMapView();
            var button = (Button)view.FindName("ForceCompleteQuestButton");
            var returnButton = (Button)view.FindName("ForceTownButton");
            try
            {
                Assert(!button.IsEnabled && !returnButton.IsEnabled, "Both force actions are disabled before loading.");
                await LoadMapFixtureAsync(view, profile, codec, content);
                Assert(button.IsEnabled && returnButton.IsEnabled, "A loaded ordinary raid exposes both force actions.");
                var synchronization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                view.ProfileEditRunner = async edit =>
                {
                    await edit();
                    await synchronization.Task;
                };
                var finishing = view.RunMapEditAsync(() =>
                {
                    Assert(!button.IsEnabled && !returnButton.IsEnabled, "Both force actions are disabled during other writes.");
                    return Task.CompletedTask;
                });
                Assert(!button.IsEnabled && !returnButton.IsEnabled && !finishing.IsCompleted, "Both actions stay disabled until synchronization completes.");
                synchronization.SetResult();
                await finishing;
                Assert(button.IsEnabled && returnButton.IsEnabled, "Successful synchronization restores both force actions.");
                foreach (var language in new[] { "en", "zh-CN" })
                {
                    EditorText.Initialize(language, EditorText.SystemCulture);
                    view.RefreshLanguage();
                    RenderContractElement(view, new Size(1008, 425), Path.Combine(root, "quest-completion-" + language + ".png"));
                    Assert(button.Content?.ToString() == EditorText.Get("QuestCompletion_Button"), "The new action follows live language switching.");
                }
            }
            finally { view.ClearProfile(); }
            Assert(!button.IsEnabled && !returnButton.IsEnabled, "Clearing a profile disables both force actions.");
            await VerifyCloseDuringQuestWriteAsync(root, prepared, codec);
        });

        await Encode("persist.map.json", map); await Encode("persist.raid.json", transactionRaid);
        snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profileRoot);
        prepared = await service.PrepareQuestCompletionAsync(profile, snapshot, content);
        File.AppendAllText(definitionPath, " ");
        failed = false;
        try { await service.CommitAsync(prepared); }
        catch (InvalidOperationException error) when (error.Message == EditorText.Get("QuestBoard_DefinitionChanged")) { failed = true; }
        Assert(failed, "Changed Mod definitions invalidate the prepared completion before writing.");
        Assert(ComputeSha256(profile.MapSavePath).Equals(prepared.SourceHashes["persist.map.json"], StringComparison.OrdinalIgnoreCase),
            "Rejecting stale definitions leaves the map unchanged.");
        File.WriteAllText(definitionPath, definitionsJson);
        File.AppendAllText(gamePath, " ");
        failed = false;
        try { await service.CommitAsync(prepared); }
        catch (InvalidOperationException error) when (error.Message.Contains("configuration changed", StringComparison.Ordinal)) { failed = true; }
        Assert(failed && ComputeSha256(profile.RaidSavePath).Equals(prepared.SourceHashes["persist.raid.json"], StringComparison.OrdinalIgnoreCase),
            "Changed game/profile state invalidates the prepared completion without writing.");
        File.WriteAllText(gamePath, """{"base_root":{"inraid":true,"raiddungeon":"weald","raid_save":"plot_trial","date":{"week":13}}}""");

        var externalMap = (JsonObject)map.DeepClone();
        externalMap["base_root"]!["map"]!["static_dynamic"]!["areas"]!["rooA"]!["knowledge"] = 2;
        var externalInput = WriteMultiMash(root, "external/map.json", externalMap.ToJsonString());
        var externalBinary = Path.Combine(root, "external", "map.bin");
        await codec.EncodeAsync(externalInput, externalBinary, null);
        service.AfterTargetReplace = path =>
        {
            if (path == profile.MapSavePath) File.Copy(externalBinary, path, overwrite: true);
        };
        failed = false;
        try { await service.CommitAsync(prepared); }
        catch (AggregateException error) when (error.Message.Contains("complete-quest-objectives", StringComparison.Ordinal))
        {
            failed = true;
        }
        var pending = CaptureSaveFailure(() => SaveEditService.RequireNoUnfinishedTransaction(locations, profile));
        Assert(pending.Message.Contains("complete-quest-objectives", StringComparison.Ordinal) &&
            pending.Message.Contains("restore_failed", StringComparison.Ordinal),
            "The next edit must be blocked by the actual incomplete quest transaction.");
        Assert(failed && ComputeSha256(profile.MapSavePath) == ComputeSha256(externalBinary) &&
               ComputeSha256(profile.RaidSavePath).Equals(prepared.SourceHashes["persist.raid.json"], StringComparison.OrdinalIgnoreCase),
            "Recovery preserves a newer external map and leaves the unwritten raid untouched.");
        Console.WriteLine("PASS: Native/Mod objective types, deletion semantics, inventory, tutorial/wave rejection, DSON roundtrip, nested targets, rollback and resource invalidation.");
        Console.WriteLine("Artifacts: " + root);
    }

    private static async Task VerifyCloseDuringQuestWriteAsync(string testRoot,
        PreparedQuestCompletionEdit prepared, DsonSaveCodec codec)
    {
        foreach (var failSecondFile in new[] { true, false })
        {
            var root = Path.Combine(testRoot, failSecondFile ? "close-rollback" : "close-commit");
            var locations = new SaveEditorLocations(root, Path.Combine(root, "work"), Path.Combine(root, "backups"));
            foreach (var file in prepared.Files) File.Copy(file.SourceCopyPath, file.TargetPath, overwrite: true);
            var service = new SaveEditService(codec, locations);
            var firstReplaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            service.AfterTargetReplace = path =>
            {
                if (path != prepared.Profile.MapSavePath) return;
                firstReplaced.SetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Close did not release the writer.");
            };
            service.BeforeTargetReplace = path =>
            {
                if (failSecondFile && path == prepared.Profile.RaidSavePath) throw new IOException("Second file unavailable");
            };
            var window = new MainWindow(Path.Combine(root, "language.json"), saveLocations: locations, gameRunningProbe: () => false)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool finalizedAtClose = false;
            window.Closed += (_, _) =>
            {
                finalizedAtClose = prepared.Files.All(file => ComputeSha256(file.TargetPath).Equals(
                    failSecondFile ? file.OriginalSha256 : file.EncodedSha256, StringComparison.OrdinalIgnoreCase));
                closed.TrySetResult();
            };
            window.Show();
            var map = (BattleMapView)window.FindName("BattleMapPanel");
            await LoadMapFixtureAsync(map, prepared.Profile, codec, prepared.Content);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var generation = (int)typeof(BattleMapView).GetField("_profileGeneration", flags)!.GetValue(map)!;
            var action = typeof(BattleMapView).GetMethod("CompleteQuestAsync", flags)!;
            var confirmations = 0;
            var lateDialog = false;
            var decline = true;
            var cancelled = false;
            var reportCancellation = map.ProfileEditCancelledBeforeWrite!;
            map.ProfileEditCancelledBeforeWrite = () => { cancelled = true; reportCancellation(); };
            var dialogs = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            dialogs.Tick += (_, _) =>
            {
                foreach (var dialog in window.OwnedWindows.OfType<ThemedDialog>().ToArray())
                {
                    lateDialog |= window.CloseRequested;
                    dialog.DialogResult = !decline && !window.CloseRequested && ++confirmations == 1;
                }
            };
            dialogs.Start();
            Task RunCompletion() => map.RunMapEditAsync(() => (Task)action.Invoke(map,
                [window, prepared.Profile, map.CurrentSnapshot, prepared.Content, service, generation])!);
            await RunCompletion();
            Assert(cancelled && !firstReplaced.Task.IsCompleted &&
                prepared.Files.All(file => ComputeSha256(file.TargetPath).Equals(file.OriginalSha256, StringComparison.OrdinalIgnoreCase)),
                "Declining completion must signal a clean cancellation before either file is written.");
            decline = false;
            var writing = RunCompletion();
            try
            {
                await firstReplaced.Task.WaitAsync(TimeSpan.FromSeconds(20));
                window.Close();
                window.Close();
                Assert(!closed.Task.IsCompleted && !window.IsEnabled && !writing.IsCompleted,
                    "Closing repeatedly between map and raid replacements must leave the writer and window alive.");
                resume.Set();
                await writing;
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var receipts = Directory.EnumerateFiles(locations.BackupDirectory, "commit-result.json", SearchOption.AllDirectories).Count();
                Assert(confirmations == 1 && !lateDialog && finalizedAtClose && receipts == (failSecondFile ? 0 : 1) &&
                    !ProfileBackupPaths.Records(ProfileBackupPaths.Pending(locations, prepared.Profile, false)).Any(),
                    "The confirmed UI action must commit or roll back both files before closing without an extra modal prompt.");
            }
            finally
            {
                resume.Set();
                await writing;
                dialogs.Stop();
                if (!closed.Task.IsCompleted) window.Close();
            }
        }
        Console.WriteLine("PASS: closing between native map and raid replacements waits for both commit and rollback.");
    }

    private static JsonObject CompletionTestRaid(string[] goals) => JsonNode.Parse("""
    {"base_root":{"raid_instance":{"id":"generated_1","type":"cleanse","dungeon":"weald","difficulty":1,"length":1,
      "goal_ids":[],"completion_reward":{"resolve_xp":2},"town_progression_goals":{"town_progression_battle":{"current_battle_count":1,"target_battle_count":2}}},
      "in_area":1097822066,"areatile":1,"last_room_id":1097822066,"inbattle":false,"teleported":false,
      "camp":{"phase":0},"loot":{"queue":{},"queue_items":{"items":{}},"owned_items":{"items":{}}},
      "in_doorway":{"area_to":1701736302,"tile_to":0,"implied":true},
      "party":{"IsMovingLeft()":false,"retreat_room":1097822066,"inventory":{"items":{}}}}}
    """)!.AsObject().WithCompletionGoals(goals);

    private static JsonObject CompletionTestMap()
    {
        var areas = new JsonObject(); var dynamic = new JsonObject();
        foreach (var suffix in "ABCDEFGHIJS")
        {
            var id = "roo" + suffix;
            var room = new JsonObject { ["id"] = CompletionAreaId(id), ["kind"] = 0 };
            for (var i = 0; i < 8; i++) room["door" + i] = new JsonObject
                { ["area_to"] = 1701736302, ["tile_to"] = 0, ["implied"] = true, ["type"] = suffix == 'S' && i == 0 ? 2 : 0 };
            room["tiles"] = new JsonObject { ["tile0"] = new JsonObject
                { ["type"] = 3, ["cur"] = suffix == 'B' ? 123 : 0, ["obstacle"] = 0, ["mappos"] = new JsonArray((double)(suffix - 'A'), 0.0) } };
            areas[id] = room;
            var battle = suffix is 'B' or 'C' or 'S';
            dynamic[id] = new JsonObject { ["knowledge"] = 3, ["reversed"] = false,
                ["tiles"] = new JsonObject { ["tile0"] = new JsonObject { ["content"] = suffix == 'B' ? 10 : battle ? 1 : 0,
                    ["knowledge"] = 3, ["curio_prop"] = suffix == 'B' ? 123 : 0, ["mash_index"] = battle ? 0 : -1, ["mash_type"] = battle ? 1 : 7 } } };
        }
        return new JsonObject { ["base_root"] = new JsonObject { ["map"] = new JsonObject
        { ["bounds"] = new JsonArray(0.0, 18.0, 0.0, 0.0), ["entrance_id"] = CompletionAreaId("rooA"),
            ["final_room_id"] = CompletionAreaId("rooJ"), ["static_dynamic"] = new JsonObject
            { ["static_save"] = new JsonObject { ["base_root"] = new JsonObject { ["areas"] = areas } }, ["areas"] = dynamic } } } };
    }

    private static int CompletionAreaId(string id) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(Encoding.ASCII.GetBytes(id));
}

internal static class CompletionFixtureExtensions
{
    internal static JsonObject WithCompletionGoals(this JsonObject document, string[] goals)
    {
        document["base_root"]!["raid_instance"]!["goal_ids"] = new JsonArray(goals.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return document;
    }
}
