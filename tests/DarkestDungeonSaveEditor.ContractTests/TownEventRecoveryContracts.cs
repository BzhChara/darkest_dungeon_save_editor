internal static partial class ContractSuite
{
    private static async Task VerifyEventQuestGenerationScopeAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Resolution!.GameDirectory;
        // Reduced native recovery definitions: real IDs, thresholds, order,
        // dungeon, levels and goals. The surrounding save is a private fixture,
        // not evidence of a naturally occurring or installed Mod campaign.
        var definitions = new JsonArray();
        foreach (var (index, rarity, level, goal) in new[]
        {
            (0, "uncommon", 1, "kill_crow_A"), (1, "rare", 3, "kill_crow_B"), (2, "very_rare", 5, "kill_crow_C")
        })
            definitions.Add(new JsonObject
            {
                ["id"] = "plot_trinket_retention_" + index, ["is_repeatable"] = true,
                ["trinket_retention_count"] = 8, ["trinket_retention_minimum_rarity"] = rarity,
                ["is_town_progression_goals_enabled"] = false,
                ["quest"] = new JsonObject
                {
                    ["is_plot_quest"] = true, ["type"] = "kill_boss", ["dungeon"] = "weald",
                    ["difficulty"] = level, ["length"] = 1, ["map_name"] = "crow_map1",
                    ["goal_ids"] = new JsonArray(goal), ["completion_reward"] = new JsonObject()
                }
            });
        WriteMultiMash(game, "campaign/quest/recovery.quest.plot_quests.json",
            new JsonObject { ["plot_quests"] = definitions }.ToJsonString());
        WriteMultiMash(game, "campaign/quest/recovery.quest.types.json", """
            {"goals":[{"id":"kill_crow_A","type":"kill_monster","data":{"monster_class_ids":["crow_A"],"amount":1}},
                      {"id":"kill_crow_B","type":"kill_monster","data":{"monster_class_ids":["crow_B"],"amount":1}},
                      {"id":"kill_crow_C","type":"kill_monster","data":{"monster_class_ids":["crow_C"],"amount":1}}]}
            """);
        WriteMultiMash(game, "trinkets/recovery.rarities.trinkets.json",
            """{"rarities":[{"id":"very_rare"},{"id":"rare"},{"id":"uncommon"},{"id":"common"},{"id":"event_rarity"}]}""");

        var events = TownEventCatalog.Load(f.Content);
        var theft = events.Events.Single(item => item.Id == "test_trinket_retention_add_from_storage") with
        {
            Effects = [new TownEventEffect("trinket_retention_add_from_storage", "", 8)]
        };
        JsonObject Item(string owner = "") => new()
        {
            ["id"] = "old_owned", ["type"] = "trinket", ["amount"] = 1, ["hero_name"] = owner
        };
        JsonObject Board(Dictionary<string, JsonObject> saves) => saves["persist.quest.json"]["base_root"]!["quests"]!.AsObject();
        JsonObject Pool(Dictionary<string, JsonObject> saves) => saves["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!.AsObject();
        JsonObject Storage(Dictionary<string, JsonObject> saves) => saves["persist.estate.json"]["base_root"]!["trinkets"]!["items"]!.AsObject();
        Dictionary<string, JsonObject> Saves(string rarity, int storageCount, int lostCount = 0)
        {
            var entriesPath = Path.Combine(game, "trinkets", "event.entries.trinkets.json");
            var entries = JsonNode.Parse(File.ReadAllText(entriesPath))!.AsObject();
            entries["entries"]!.AsArray().OfType<JsonObject>().Single(item => item["id"]!.GetValue<string>() == "old_owned")["rarity"] = rarity;
            File.WriteAllText(entriesPath, entries.ToJsonString());
            var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            var storage = Storage(saves);
            storage.Clear();
            for (var i = 0; i < storageCount; i++) storage[i.ToString()] = Item();
            for (var i = 0; i < lostCount; i++) Pool(saves)[i.ToString()] = Item("Lost hero " + i);
            Board(saves)["1"] = new JsonObject
            {
                ["id"] = "plot_crow_trinket", ["dungeon"] = "weald", ["difficulty"] = 5,
                ["completion_reward"] = new JsonObject { ["items_definition"] = new JsonObject
                    { ["items"] = new JsonObject { ["0"] = new JsonObject { ["id"] = "crow_wingfeather", ["type"] = "trinket", ["amount"] = 1 } } } }
            };
            return saves;
        }
        void Apply(Dictionary<string, JsonObject> saves) =>
            TownEventSaveEditor.ReplaceCurrent(saves, theft, new TownEventInitializer(f.Content, 7).Initialize);

        var sparse = Saves("very_rare", 5);
        foreach (var key in new[] { "0", "2", "4" }) Storage(sparse)[key]!["id"] = "protected";
        Apply(sparse);
        var beforeAdd = Storage(sparse);
        var definition = TrinketCatalog.Load(f.Content).Trinkets.Single(item => item.Id == "old_owned");
        var refill = TrinketSaveEditor.AddCopies(sparse["persist.estate.json"], definition, 2, 5);
        var afterAdd = refill.UpdatedRoot["base_root"]!["trinkets"]!["items"]!.AsObject();
        Assert(beforeAdd.Count == 3 && afterAdd.Count == 5 && refill.Preview.ResultingInventoryEntries == 5 &&
            beforeAdd.All(entry => JsonNode.DeepEquals(entry.Value, afterAdd[entry.Key])) &&
            afterAdd["1"]!["id"]!.GetValue<string>() == "old_owned" && afterAdd["3"]!["id"]!.GetValue<string>() == "old_owned",
            "After theft, fill the holes in a full warehouse without moving protected trinkets or writing out of bounds.");
        var refillDir = Directory.CreateDirectory(Path.Combine(root, "refill")).FullName;
        Assert(JsonNode.DeepEquals(refill.UpdatedRoot, await RoundtripDirectoryQueryAsync(refillDir, "estate",
            refill.UpdatedRoot, DsonSaveCodec.CreateNative())), "Sparse warehouse refill must survive DSON roundtrip.");
        var ambiguous = Saves("very_rare", 1);
        Storage(ambiguous)["01"] = Item("Existing owner");
        Assert(CaptureSaveFailure(() => TrinketSaveEditor.AddCopies(ambiguous["persist.estate.json"], definition, 1, 3))
            is InvalidDataException && !Storage(ambiguous).ContainsKey("1"),
            "Do not allocate a slot already addressed by a noncanonical numeric key.");

        foreach (var rarity in new[] { "uncommon", "rare", "very_rare" })
        {
            var saves = Saves(rarity, 8);
            var oldBoard = Board(saves).DeepClone().AsObject();
            var log = saves["persist.campaign_log.json"]["base_root"]!;
            var oldWeek = log["total_weeks"]!.GetValue<int>();
            Apply(saves);
            Assert(JsonNode.DeepEquals(oldBoard, Board(saves)),
                "Theft alone leaves the quest board unchanged even when a native recovery variant is eligible.");
            Assert(Storage(saves).Count == 0 && Pool(saves).Count == 8 && log["total_weeks"]!.GetValue<int>() == oldWeek,
                "Theft still transfers stored trinkets to retention without advancing a week.");
            var roundtrip = Path.Combine(root, "roundtrip-" + rarity);
            Directory.CreateDirectory(roundtrip);
            var restored = await RoundtripDirectoryQueryAsync(roundtrip, "quest",
                saves["persist.quest.json"], DsonSaveCodec.CreateNative());
            Assert(JsonNode.DeepEquals(saves["persist.quest.json"], restored), "Theft and preserved quests survive native DSON roundtrip.");
        }
        foreach (var (rarity, count) in new[] { ("very_rare", 7), ("common", 8) })
        {
            var saves = Saves(rarity, count);
            Apply(saves);
            Assert(Board(saves).Count == 2 && Pool(saves).Count == count,
                "Insufficient count or rarity retains the loss without inventing a recovery quest.");
        }
        var combined = Saves("very_rare", 1, 7);
        var priorLosses = Pool(combined).DeepClone().AsObject();
        var combinedBoard = Board(combined).DeepClone();
        Apply(combined);
        Assert(JsonNode.DeepEquals(combinedBoard, Board(combined)) && Pool(combined).Count == 8 &&
            priorLosses.All(pair => JsonNode.DeepEquals(pair.Value, Pool(combined)[pair.Key])),
            "Theft preserves earlier retained instances without turning the combined losses into a new quest.");
        var delivered = combined["persist.quest.json"].DeepClone();
        TownEventSaveEditor.ReplaceCurrent(combined, events.Events.Single(item => item.Id == "test_free_activity"),
            new TownEventInitializer(f.Content, 8).Initialize);
        Assert(JsonNode.DeepEquals(delivered, combined["persist.quest.json"]), "Replacing the theft event retains existing quests and stolen items.");

        // Synthetic composite effects test the supported event contract. They
        // do not claim that the native theft event explicitly supplies a quest.
        var explicitPlot = Saves("very_rare", 8);
        var explicitBoard = Board(explicitPlot).DeepClone().AsObject();
        TownEventSaveEditor.ReplaceCurrent(explicitPlot, theft with
        {
            Effects = [new TownEventEffect("trinket_retention_add_from_storage", "", 8),
                new TownEventEffect("plot_quest", "event_plot", 1)]
        }, new TownEventInitializer(f.Content, 9).Initialize);
        Assert(Board(explicitPlot).Count == explicitBoard.Count + 1 &&
            Board(explicitPlot)["2"]!["id"]!.GetValue<string>() == "event_plot" &&
            explicitBoard.All(pair => JsonNode.DeepEquals(pair.Value, Board(explicitPlot)[pair.Key])) &&
            Storage(explicitPlot).Count == 0 && Pool(explicitPlot).Count == 8,
            "A composite event creates only its explicit plot, retaining theft and existing quests.");

        var explicitRecovery = Saves("very_rare", 1, 7);
        var losses = Pool(explicitRecovery);
        for (var i = 0; i < 7; i++)
        {
            var lost = losses[i.ToString()]!;
            lost["triggers_remaining"] = 2 + i;
            lost["quest_uses_remaining"] = 7 - i;
            lost["trinkets_gained_count"] = 4 + i;
            lost["used_during_quest"] = i == 0;
            lost["added_buffs"] = 9 + i;
            lost["did_transform"] = i != 0;
            lost["previous_trinket_id"] = "prior_" + i;
        }
        losses["1"]!["unlocked"] = true;
        // Member order must not decide which owner's state survives the merge.
        var firstLoss = losses["0"];
        losses.Remove("0");
        losses["0"] = firstLoss;
        var originalLosses = losses.DeepClone().AsObject();
        TownEventSaveEditor.ReplaceCurrent(explicitRecovery, theft with
        {
            Effects = [new TownEventEffect("trinket_retention_add_from_storage", "", 8),
                new TownEventEffect("plot_quest", "plot_trinket_retention_2", 1)]
        }, new TownEventInitializer(f.Content, 9).Initialize);
        var recovery = Board(explicitRecovery)["2"]!;
        var rewards = recovery["completion_reward"]!["trinket_retention_ids"]!["items"]!.AsObject();
        var firstStack = originalLosses["0"]!.DeepClone();
        firstStack["amount"] = 8;
        firstStack["unlocked"] = true;
        Assert(Board(explicitRecovery).Count == 3 && recovery["id"]!.GetValue<string>() == "plot_trinket_retention_2" &&
            rewards.Count == 1 && JsonNode.DeepEquals(rewards["0"], firstStack) && Pool(explicitRecovery).Count == 8 &&
            originalLosses.All(entry => JsonNode.DeepEquals(entry.Value, Pool(explicitRecovery)[entry.Key])),
            "Recovery keeps the first owner's counters and state while preserving each individual loss, including the new theft.");
        var recoveryDir = Directory.CreateDirectory(Path.Combine(root, "recovery")).FullName;
        Assert(JsonNode.DeepEquals(explicitRecovery["persist.quest.json"], await RoundtripDirectoryQueryAsync(recoveryDir,
            "quest", explicitRecovery["persist.quest.json"], DsonSaveCodec.CreateNative())),
            "The combined recovery stack and the original per-owner entries must both survive DSON roundtrip.");
        var explicitDelivered = explicitRecovery["persist.quest.json"].DeepClone();
        TownEventSaveEditor.ReplaceCurrent(explicitRecovery, events.Events.Single(item => item.Id == "test_free_activity"),
            new TownEventInitializer(f.Content, 8).Initialize);
        Assert(JsonNode.DeepEquals(explicitDelivered, explicitRecovery["persist.quest.json"]),
            "Replacing an event preserves its already delivered explicit quest and retained items.");

        var existing = Saves("very_rare", 8, 8);
        var alreadyGenerated = recovery.DeepClone();
        // Existing lower-tier recovery rewards must not be replaced just because
        // a later theft would now qualify for a higher-tier recovery quest.
        alreadyGenerated["id"] = "plot_trinket_retention_0";
        alreadyGenerated["difficulty"] = 1;
        Board(existing)["2"] = alreadyGenerated;
        var preserved = Board(existing).DeepClone();
        Apply(existing);
        Assert(JsonNode.DeepEquals(preserved, Board(existing)) && Pool(existing).Count == 16,
            "Theft does not replace existing recovery quests or their rewards while retaining additional lost items.");

        var composite = Saves("very_rare", 8, 8);
        Board(composite)["2"] = alreadyGenerated.DeepClone();
        var compositeBoard = Board(composite).DeepClone().AsObject();
        var compositePreview = TownEventSaveEditor.ReplaceCurrent(composite, theft with
        {
            Effects = [new TownEventEffect("trinket_retention_add_from_storage", "", 8),
                new TownEventEffect("plot_quest", "plot_trinket_retention_2", 1)]
        }, new TownEventInitializer(f.Content, 9).Initialize);
        var addedRecovery = Board(composite)["3"]!;
        Assert(Board(composite).Count == compositeBoard.Count + 1 &&
            compositeBoard.All(pair => JsonNode.DeepEquals(pair.Value, Board(composite)[pair.Key])) &&
            Pool(composite).Count == 16 && addedRecovery["id"]!.GetValue<string>() == "plot_trinket_retention_2" &&
            addedRecovery["completion_reward"]!["trinket_retention_ids"]!["items"]!["0"]!["amount"]!.GetValue<int>() == 8 &&
            compositePreview.Warnings.SequenceEqual([EditorText.Format("TownEvent_QuestEligibilityBypassed", "plot_trinket_retention_2",
                EditorText.Format("TownEvent_QuestRecoveryReserved", addedRecovery["dungeon"]!.GetValue<string>()))]),
            "An explicit distinct recovery plot may bypass the native dungeon slot with a warning, preserving old rewards and the loss pool.");
        WriteMultiMash(game, "inventory/z.inventory.system_configs.darkest",
            """inventory_system_config: .type "quest_rewards" .max_slots 2 .use_stack_limits true""");
        var limited = Saves("very_rare", 0, 8);
        var poolBefore = Pool(limited).DeepClone();
        var limitedPreview = TownEventSaveEditor.ReplaceCurrent(limited, theft with
        {
            Effects = [new TownEventEffect("plot_quest", "plot_trinket_retention_2", 1)]
        }, new TownEventInitializer(f.Content, 9).Initialize);
        var retained = Board(limited)["2"]!["completion_reward"]!["trinket_retention_ids"]!["items"]!.AsObject();
        var notice = EditorText.Format("QuestBoard_RewardOverflow", "plot_trinket_retention_2", 2, "trinket/old_owned", 6);
        Assert(retained.Count == 2 && JsonNode.DeepEquals(retained["0"], poolBefore["0"]) &&
            JsonNode.DeepEquals(retained["1"], poolBefore["1"]) && JsonNode.DeepEquals(Pool(limited), poolBefore) &&
            limitedPreview.Warnings.Contains(notice) && limitedPreview.Changes.Contains(notice),
            "Limited recovery keeps separate owners, reports overflow and never consumes omitted items.");
        Console.WriteLine("PASS: theft without automatic recovery quests, explicit event plots, preserved quests/losses and unchanged weeks.");
    }
}
