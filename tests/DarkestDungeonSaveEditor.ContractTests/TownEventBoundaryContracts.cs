using DarkestDungeonSaveEditor.Core.Dson;

internal static partial class ContractSuite
{
    private static async Task VerifyEventBoundariesAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var catalog = TownEventCatalog.Load(f.Content);
        Dictionary<string, JsonObject> Copies() => f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        var selected = catalog.Events.Single(item => item.Id == "test_quirked_recruit");
        var composite = selected with
        {
            Id = "combined_event",
            Effects = [new("event_cost", "gold", 5), new("event_cost", "gold", 7),
                new("upgrade_tag_free", "weapon", 2), new("upgrade_tag_free", "weapon", 3),
                new("roster_stress_heal", "", 50), new("bonus_currency", "gold", 12),
                new("plot_quest", "event_plot", 1), new("stage_coach_bonus_recruits", "", 1),
                new("quirked_recruit", " event_positive ", 1)]
        };
        var saves = Copies();
        TownEventSaveEditor.ReplaceCurrent(saves, composite, new TownEventInitializer(f.Content, 7).Initialize);
        var state = saves["persist.town_event.json"]["base_root"]!;
        Assert(state["event_cost"]!["count"]!.GetValue<int>() == 1 && state["event_cost"]!["0"]!["amount"]!.GetValue<int>() == 12 &&
            state["free_upgrade_tags"]!["0"]!["amount"]!.GetValue<int>() == 5, "Repeated cost/quota effects combine by native identity.");
        Assert(JsonNode.DeepEquals(saves["persist.roster.json"]["base_root"]!["heroes"], f.Saves["persist.roster.json"]["base_root"]!["heroes"]),
            "An unclaimed roster heal must not change heroes during replacement.");
        var delivered = new[] { "persist.town.json", "persist.quest.json", "persist.estate.json" }
            .ToDictionary(name => name, name => saves[name].DeepClone());
        TownEventSaveEditor.ReplaceCurrent(saves, catalog.Events.Single(item => item.Id == "test_free_activity"), new TownEventInitializer(f.Content, 8).Initialize);
        Assert(delivered.All(pair => JsonNode.DeepEquals(pair.Value, saves[pair.Key])) &&
            state["bonus_hero_entries"]!.AsObject().Count == 0 && state["event_cost"]!.AsObject().Count == 0 &&
            state["free_upgrade_tags"]!.AsObject().Count == 0 && !state["has_unclaimed_interaction"]!.GetValue<bool>(),
            "Replacing again retires pending offers and quota but retains delivered heroes, quests and currency.");

        // Event offers must not require a shard shop, even with shard_hungry.
        var direct = Copies();
        direct["persist.town_event.json"]["base_root"]!["bonus_hero_entries"] = new JsonObject();
        direct["persist.town.json"]["base_root"]!["buildings"]!["stage_coach"]!["store"]!.AsObject().Remove("shard_hero_recruit");
        var offer = new JsonObject { ["quirks"] = new JsonObject { ["shard_hungry"] = new JsonObject() } };
        StagecoachHeroSaveEditor.AddEventCandidate(direct["persist.town.json"], direct["persist.roster.json"],
            direct["persist.upgrades.json"], direct["persist.town_event.json"], offer, []);
        Assert(direct["persist.town_event.json"]["base_root"]!["bonus_hero_entries"]!["100"] is JsonObject,
            "Event-owned candidates do not route through a shop.");

        var identities = Copies();
        var savedPrefix = new string('x', NativeInventoryIdentity.MaximumSaveBytes);
        identities["persist.estate.json"]["base_root"]!["trinkets"]!["items"]!["0"]!["id"] = savedPrefix + "storage";
        identities["persist.estate.json"]["base_root"]!["trinkets"]!["items"]!["1"]!["id"] = "old_owned\0suffix";
        identities["persist.quest.json"]["base_root"]!["quests"]!["0"]!["completion_reward"]!["items_definition"]!["items"]!["0"]!["id"] = savedPrefix + "quest";
        TownEventSaveEditor.ReplaceCurrent(identities, catalog.Events.Single(item => item.Id == "test_trinket_retention_add_from_storage"),
            new TownEventInitializer(f.Content, 7).Initialize);
        Assert(identities["persist.estate.json"]["base_root"]!["trinkets"]!["items"]!.AsObject().ContainsKey("0") &&
            identities["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!["0"]!["id"]!.GetValue<string>() == "old_owned",
            "Theft and quest protection use bounded saved inventory identities, including NUL aliases.");
        var retainedBeforeReplacement = identities["persist.quest.json"].DeepClone();
        var storageBeforeReplacement = identities["persist.estate.json"].DeepClone();
        TownEventSaveEditor.ReplaceCurrent(identities, catalog.Events.Single(item => item.Id == "test_free_activity"),
            new TownEventInitializer(f.Content, 8).Initialize);
        Assert(JsonNode.DeepEquals(retainedBeforeReplacement, identities["persist.quest.json"]) &&
            JsonNode.DeepEquals(storageBeforeReplacement, identities["persist.estate.json"]),
            "Already stolen trinkets remain recoverable after replacing the event without returning or deleting them.");
        var currency = Copies();
        currency["persist.estate.json"]["base_root"]!["wallet"]!["0"]!["type"] = "gold\0suffix";
        TownEventSaveEditor.ReplaceCurrent(currency, catalog.Events.Single(item => item.Id == "test_bonus_currency"),
            new TownEventInitializer(f.Content, 7).Initialize);
        Assert(currency["persist.estate.json"]["base_root"]!["wallet"]!.AsObject().Count == 1 &&
            currency["persist.estate.json"]["base_root"]!["wallet"]!["0"]!["amount"]!.GetValue<int>() == 125,
            "Currency grants match native saved identities without adding an alias wallet entry.");
        var wallet = currency["persist.estate.json"]["base_root"]!["wallet"]!.AsObject();
        wallet["0"]!["amount"] = 100;
        wallet["1"] = new JsonObject { ["type"] = "gold", ["amount"] = 50, ["marker"] = "keep" };
        var grant = catalog.Events.Single(item => item.Id == "test_bonus_currency");
        var gold = QuantityItemCatalog.Load(f.Content, currency["persist.estate.json"]).Items.Single(item => item.PersistedType == "gold");
        var itemResult = QuantityItemSaveEditor.SetAmount(currency["persist.estate.json"], gold, 175).UpdatedRoot;
        TownEventSaveEditor.ReplaceCurrent(currency, grant, new TownEventInitializer(f.Content, 7).Initialize);
        Assert(JsonNode.DeepEquals(currency["persist.estate.json"], itemResult), "Event and item edits must preserve and count the same wallet rows.");
        wallet["0"]!["amount"] = QuantityItemSaveEditor.MaximumWalletAmount - 60;
        TownEventSaveEditor.ReplaceCurrent(currency, grant, new TownEventInitializer(f.Content, 7).Initialize);
        var capped = wallet.DeepClone();
        TownEventSaveEditor.ReplaceCurrent(currency, grant, new TownEventInitializer(f.Content, 7).Initialize);
        Assert(QuantityItemSaveEditor.CountAmount(currency["persist.estate.json"], gold) == QuantityItemSaveEditor.MaximumWalletAmount &&
               JsonNode.DeepEquals(wallet, capped), "A capped repeated grant must complete without creating more currency.");
        wallet["0"]!["amount"] = 1_800_000_000;
        wallet["1"]!["amount"] = 500_000_000;
        var overCap = wallet.DeepClone();
        TownEventSaveEditor.ReplaceCurrent(currency, grant, new TownEventInitializer(f.Content, 7).Initialize);
        Assert(JsonNode.DeepEquals(wallet, overCap), "A grant that cannot increase the effective balance must leave its saved rows intact.");
        foreach (var (amount, expectedHp) in new[] { (.5, 60.0), (-2.0, 0.0) })
        {
            var revival = Copies();
            var hero = revival["persist.roster.json"]["base_root"]!["heroes"]!["2"]!["hero_file_data"]!["raw_data"]!["base_root"]!;
            hero["actor"]!["buff_group"] = new JsonObject { ["0"] = new JsonObject
            { ["stat_sub_type"] = "max_hp", ["stat_type"] = 3, ["rule"] = 0, ["is_false_rule"] = false, ["amount"] = amount } };
            TownEventSaveEditor.ReplaceCurrent(revival, catalog.Events.Single(item => item.Id == "test_dead_recruit"),
                new TownEventInitializer(f.Content, 7).Initialize);
            Assert(hero["actor"]!["current_hp"]!.GetValue<double>() == expectedHp && hero["armour_rank"]!.GetValue<int>() == 0 &&
                hero["actor"]!["buff_group"]!.AsObject().Count == 0 && hero["roster.status"]!.GetValue<int>() == 3,
                "Revival computes clamped HP with old equipment/buffs before clearing them, without recruiting the dead hero.");
        }
        var repeatedRevival = Copies();
        var deadRoster = repeatedRevival["persist.roster.json"]["base_root"]!["heroes"]!.AsObject();
        deadRoster["3"] = deadRoster["2"]!.DeepClone();
        deadRoster["4"] = deadRoster["2"]!.DeepClone();
        TownEventSaveEditor.ReplaceCurrent(repeatedRevival, selected with { Id = "multiple_revival_rows",
            Effects = Enumerable.Repeat(new TownEventEffect("dead_recruit", "", 1), 4).ToArray() },
            new TownEventInitializer(f.Content, 0).Initialize);
        var revivalIds = repeatedRevival["persist.town_event.json"]["base_root"]!["dead_hero_entries"]!.AsArray()
            .Select(value => value!.GetValue<int>()).ToArray();
        Assert(revivalIds.Length == 4 && revivalIds.Take(3).Distinct().Count() == 3 && revivalIds.Take(3).Contains(revivalIds[3]),
            "Composite revival rows share the draw pool, then refill it only after exhaustion.");

        var prepared = await f.Service.PrepareTownEventEditAsync(f.Content.Profile, selected, f.Content);
        var originals = f.Saves.Keys.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(f.Content.Profile.ProfileDirectory, name)));
        async Task MustReject(Func<Task> action, string reason)
        {
            var rejected = false;
            try { await action(); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected, reason);
        }
        var text = File.ReadAllText(f.EventsPath);
        File.AppendAllText(f.EventsPath, " ");
        var resourceError = await CaptureSaveFailureAsync(() => f.Service.CommitAsync(prepared));
        Assert(resourceError is InvalidOperationException && resourceError.Message == EditorText.Get("TownEvent_ResourcesChanged"),
            "An event resource change after preview must invalidate the preview and request a reload.");
        File.WriteAllText(f.EventsPath, text);
        foreach (var name in new[] { "persist.game.json", "persist.town_event.json", "persist.quest.json", "persist.progression.json" })
        {
            var path = Path.Combine(f.Content.Profile.ProfileDirectory, name);
            File.AppendAllText(path, " ");
            var changed = await CaptureSaveFailureAsync(() => f.Service.CommitAsync(prepared));
            Assert(changed is InvalidOperationException && (name == "persist.game.json" ||
                   changed.Message == EditorText.Format("TownEvent_SaveChanged", name)),
                name + " changed after preview must block writing and identify the changed file unless the profile guard ran first.");
            File.WriteAllBytes(path, originals[name]);
        }
        Assert(originals.All(pair => File.ReadAllBytes(Path.Combine(f.Content.Profile.ProfileDirectory, pair.Key)).SequenceEqual(pair.Value)),
            "Rejected writes leave all other saves intact.");

        var codec = DsonSaveCodec.CreateNative();
        var raidGame = f.Saves["persist.game.json"].DeepClone().AsObject();
        raidGame["base_root"]!["inraid"] = true;
        raidGame["base_root"]!["raiddungeon"] = "weald";
        await codec.EncodeAsync(WriteMultiMash(root, "raid-game.json", raidGame.ToJsonString()),
            Path.Combine(f.Content.Profile.ProfileDirectory, "persist.game.json"), null);
        var raid = await ActiveContentResolver.ResolveAsync(f.Content.Profile, f.Content.Resolution!.GameDirectory, null, codec, Path.Combine(root, "raid-resolve"));
        await MustReject(() => f.Service.PrepareTownEventEditAsync(raid.Profile, selected, raid), "Event preview is town-only.");
        var heroes = HeroClassCatalog.Load(raid);
        var generated = StagecoachHeroCandidateFactory.Generate(heroes, heroes.HeroClasses.Single(item => item.Id == "progression"), 7, 0, []);
        await MustReject(() => f.Service.PrepareStagecoachHeroEditAsync(raid.Profile, generated, heroes, raid), "Hero generation is town-only.");
        File.WriteAllBytes(Path.Combine(f.Content.Profile.ProfileDirectory, "persist.game.json"), originals["persist.game.json"]);
        // A leftover raid file is not the scene: the canonical game fields are.
        File.WriteAllText(f.Content.Profile.RaidSavePath, "leftover raid file");
        _ = await f.Service.PrepareStagecoachHeroEditAsync(f.Content.Profile, generated, heroes, f.Content);
        File.WriteAllText(f.EventsPath, """
            {"events":[{"id":"Az","data":[{"type":"free_activity","string_data":"abbey"}]},
                       {"id":"BE","data":[{"type":"bonus_currency","string_data":"gold","number_data":500}]}]}
            """);
        var collision = TownEventCatalog.Load(f.Content);
        Assert(collision.Events.Count == 1 && collision.Events[0].Id == "Az" &&
            collision.Events[0].Effects[0].Type == "free_activity" && !collision.Events[0].HasProviderConflict,
            "Event lookup selects the first native hash even for different colliding names.");
        File.WriteAllText(f.EventsPath, """{"events":[{"id":"healthy_prefix"},""" );
        var malformed = TownEventCatalog.Load(f.Content);
        Assert(malformed.Events.Count == 0 && malformed.Issues.Count > 0, "A malformed event file must not leak a parsed prefix.");
        File.WriteAllText(f.EventsPath, text);
        Console.WriteLine("PASS: repeated replacement, pending effects, saved identities, revival HP, town-only operations and stale save/resource guards.");
    }

    private static async Task VerifyEventSaveCollectionsAsync(TownEventFixture f, TownEventCatalogResult catalog)
    {
        void Reject(string effect, string save, Action<JsonNode> damage, string location = "base_root")
        {
            var copies = f.Saves.ToDictionary(p => p.Key, p => p.Value.DeepClone().AsObject());
            damage(copies["persist." + save + ".json"]["base_root"]!);
            var selected = catalog.Events.Single(item => item.Id == "test_" + effect);
            var failure = CaptureSaveFailure(() => TownEventSaveEditor.ReplaceCurrent(copies, selected,
                new TownEventInitializer(f.Content, 7).Initialize));
            Assert(failure is InvalidDataException && failure.Message.Contains(location, StringComparison.Ordinal),
                $"A malformed {save} collection must block {effect} and identify its path: {failure.Message}");
        }

        Reject("free_activity", "town_event", root => root["bonus_hero_entries"]!["90"] = 5);
        Reject("free_activity", "town_event", root => root["free_upgrade_tags"] = new JsonArray());
        Reject("free_activity", "town_event", root => root["free_upgrade_tags"]!["0"] = false);
        foreach (var effect in new[] { "stage_coach_bonus_recruits", "quirked_recruit" })
        {
            foreach (var invalid in new[] { "null", "true", "\"12\"", "2147483648" })
                Reject(effect, "town_event", root => root["result_event_history"]![0] = JsonNode.Parse(invalid),
                    "base_root.result_event_history[0]");
        }
        Reject("free_activity", "town_event", root => root["result_event_history"]![1] = false,
            "base_root.result_event_history[1]");
        Reject("free_activity", "town_event", root => root["result_event_history"] = new JsonObject(),
            "base_root.result_event_history");
        Reject("plot_quest", "town", root => root["buildings"]!["nomad_wagon"]!["store"] = new JsonArray());
        Reject("plot_quest", "town", root => root["buildings"]!["nomad_wagon"]!["store"]!["other"] = null);
        Reject("trinket_retention_add_from_storage", "quest", root => root["quests"] = new JsonArray());
        Reject("plot_quest", "progression", root => root["completed_plot_quests_data"] = new JsonArray());
        Reject("trinket_retention_add_from_storage", "quest", root =>
            root["quests"]!["0"]!["completion_reward"]!["items_definition"]!["items"] = new JsonArray());
        Reject("trinket_retention_add_from_storage", "estate", root => root["trinkets"]!["items"]!["2"] = null);
        Reject("trinket_retention_add_from_storage", "quest", root => root["trinket_retention_ids"]!["items"]!["0"] = 7);
        Reject("bonus_recruit", "town", root =>
            root["buildings"]!["stage_coach"]!["store"]!["hero_recruit"]!["generated"] = new JsonArray());
        Reject("bonus_recruit", "town", root =>
            root["buildings"]!["stage_coach"]!["store"]!["shard_hero_recruit"]!["generated"]!["9"] = 42);
        foreach (var effect in new[] { "bonus_recruit", "dead_recruit" })
        {
            Reject(effect, "roster", root => root["heroes"]!["9"] = null);
            Reject(effect, "roster", root => root["heroes"]!["9"] = false);
        }
        foreach (var invalid in new[] { "null", "23", "{}", """{"count":"1"}""", """{"count":-1}""" })
            Reject("stage_coach_bonus_recruits", "town", root =>
                root["buildings"]!["stage_coach"]!["store"]!["hero_recruit"]!["deck_history_version_0"]!["1"] = JsonNode.Parse(invalid));
        // Check both the matching upgrade lookup and recruits that only append purchases.
        foreach (var effect in new[] { "bonus_recruit_stage_coach_level", "bonus_recruit", "specific_recruit" })
            Reject(effect, "upgrades", root => root["purchases"]!["1"] = false);
        Reject("dead_recruit", "roster", root =>
            root["heroes"]!["2"]!["hero_file_data"]!["raw_data"]!["base_root"]!["actor"]!["buff_group"] = new JsonArray());

        var legacy = new JsonObject { ["base_root"] = new JsonObject { ["trinket_retention_ids"] = new JsonArray(7, 9) } };
        var restored = await RoundtripDirectoryQueryAsync(f.Root, "retention-ids", legacy, DsonSaveCodec.CreateNative());
        Assert(JsonNode.DeepEquals(legacy, restored), "The historical integer vector is distinct from an items collection.");
        Console.WriteLine("PASS: Event save collections require object entries and preserve native retention ID vectors.");
    }

    private static async Task VerifyEventDefinitionListsAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Resolution!.GameDirectory;
        var events = TownEventCatalog.Load(f.Content).Events;
        var plot = events.Single(item => item.Id == "test_plot_quest");
        var recruits = events.Single(item => item.Id == "test_stage_coach_bonus_recruits");
        var before = ProfileFilesHash(f.Content.Profile.ProfileDirectory);

        async Task Reject(TownEventDefinition selected, string relative, string field, string json)
        {
            WriteMultiMash(game, relative, json);
            var error = await CaptureSaveFailureAsync(() => f.Service.PrepareTownEventEditAsync(f.Content.Profile, selected, f.Content));
            Assert(error is InvalidDataException && error.Message == EditorText.Format("TownEvent_InvalidDefinitionList", field),
                $"An object in {relative} must not supply {field} for an event preview: {error?.Message}");
        }

        var definitionPath = Path.Combine(game, "campaign/quest/event.quest.plot_quests.json");
        var templates = JsonSupport.ReadObject(definitionPath);
        var definition = templates["plot_quests"]![0]!.AsObject();
        definition["infestation_sequence_element_dependency"] = "origin";
        JsonSupport.WriteObject(definitionPath, templates);
        await Reject(plot, "campaign/progression/infestation.progression.json", "sequence_elements",
            """{"infestation":{"sequence_elements":{"0":{"id":"origin"}}}}""");
        definition.Remove("infestation_sequence_element_dependency");
        definition["potential_quest_modifiers"] = "bonus";
        JsonSupport.WriteObject(definitionPath, templates);
        var badModifiers = await CaptureSaveFailureAsync(() => f.Service.PrepareTownEventEditAsync(f.Content.Profile, plot, f.Content));
        Assert(badModifiers is InvalidDataException && badModifiers.Message ==
            EditorText.Format("QuestBoard_InvalidIdList", "potential_quest_modifiers"),
            "A town event cannot silently drop malformed quest modifiers.");
        definition["potential_quest_modifiers"] = new JsonArray("bonus");
        JsonSupport.WriteObject(definitionPath, templates);
        await Reject(plot, "campaign/quest/test.quest.modifiers.json", "modifiers",
            """{"modifiers":{"0":{"id":"bonus"}}}""");
        definition.Remove("potential_quest_modifiers");
        JsonSupport.WriteObject(definitionPath, templates);
        await Reject(plot, "campaign/town/buildings/nomad_wagon/nomad_wagon.building.json", "stores",
            """{"data":{"stores":{"0":{"id":"trinket_supply"}}}}""");
        const string coach = "campaign/town/buildings/stage_coach/stage_coach.building.json";
        await Reject(recruits, coach, "stores", """{"data":{"stores":{"0":{"id":"hero_recruit","data":{}}}}}""");
        await Reject(recruits, coach, "upgraded_recruits_upgrades",
            """{"data":{"stores":[{"id":"hero_recruit","data":{"upgraded_recruits_upgrades":{"0":{"level":1}}}}]}}""");
        Assert(before.OrderBy(pair => pair.Key).SequenceEqual(ProfileFilesHash(f.Content.Profile.ProfileDirectory).OrderBy(pair => pair.Key)),
            "Invalid event resources must leave the entire profile unchanged.");
    }

    private static async Task VerifyEventQuestDependenciesAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Resolution!.GameDirectory;
        var path = Path.Combine(game, "campaign", "quest", "event.quest.plot_quests.json");
        var template = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var definition = template["plot_quests"]![0]!.AsObject();
        var effect = new TownEventDefinition("dependency_event", [new("plot_quest", "event_plot", 1)], "base", path, false);
        WriteMultiMash(game, "trinkets/test.rarities.trinkets.json", """{"rarities":[{"id":"event_rarity"},{"id":"common"}]}""");
        WriteMultiMash(game, "campaign/progression/infestation.progression.json", """{"infestation":{"sequence_elements":[{"id":"before"},{"id":"after"}]}}""");
        Dictionary<string, JsonObject> Apply(Action<Dictionary<string, JsonObject>>? arrange = null)
        {
            File.WriteAllText(path, template.ToJsonString());
            var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            arrange?.Invoke(saves);
            TownEventSaveEditor.ReplaceCurrent(saves, effect, new TownEventInitializer(f.Content, 7).Initialize);
            return saves;
        }
        int Count(Dictionary<string, JsonObject> saves) => saves["persist.quest.json"]["base_root"]!["quests"]!.AsObject().Count;
        var typesPath = Path.Combine(game, "campaign", "quest", "event.quest.types.json");
        var originalTypes = File.ReadAllText(typesPath);
        var badGoal = JsonNode.Parse(originalTypes)!;
        badGoal["goals"]![0]!["data"]!["monster_class_ids"] = JsonNode.Parse("[null]");
        File.WriteAllText(typesPath, badGoal.ToJsonString());
        Assert(CaptureSaveFailure(() => Apply()) is InvalidDataException invalid &&
               invalid.Message == EditorText.Format("QuestBoard_InvalidMonsterIds", "kill_event"),
            "An attached event quest must reject the same broken goal as a manual preview.");
        badGoal["goals"]![0]!["type"] = "battle_room";
        badGoal["goals"]![0]!["data"] = JsonNode.Parse("""{"amount":0,"percentage":"bad"}""");
        File.WriteAllText(typesPath, badGoal.ToJsonString());
        Assert(CaptureSaveFailure(() => Apply()) is InvalidDataException invalidTarget &&
            invalidTarget.Message == EditorText.Format("QuestBoard_InvalidGoalPercentage", "kill_event"),
            "An event must not create a quest with a malformed battle objective.");
        badGoal["goals"]![0]!["type"] = "gather";
        badGoal["goals"]![0]!["data"] = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            item = new { type = "quest_item", id = new string('i', 62) + "物", amount = 1 }
        });
        File.WriteAllText(typesPath, badGoal.ToJsonString());
        Assert(Count(Apply()) == Count(f.Saves) + 1,
            "An attached quest stores the goal ID. The manual gather item check must not block its event.");
        badGoal["goals"]![0]!["data"]!["item"]!["id"] = 12;
        File.WriteAllText(typesPath, badGoal.ToJsonString());
        Assert(CaptureSaveFailure(() => Apply()) is InvalidDataException badItem &&
            badItem.Message == EditorText.Format("QuestBoard_InvalidGoalItem", "kill_event"),
            "An event still requires a structurally valid gather objective.");
        File.WriteAllText(typesPath, originalTypes);
        definition["dungeon_level"] = 2;
        File.WriteAllText(path, template.ToJsonString());
        foreach (var (table, expected) in new[] { ("[0,2,6,10,16,22,32,42]", 2), ("[0,10,5]", 0) })
        {
            WriteMultiMash(game, "campaign/progression/progression.json",
                """{"dungeon":{"level_threshold_table":""" + table + "}}");
            var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            var dungeons = saves["persist.progression.json"]["base_root"]!["dungeon"]!;
            // The two names have the same saved hash. Both consumers use the last entry.
            dungeons["x0ald"] = new JsonObject { ["xp"] = 0 };
            dungeons["weald"] = new JsonObject { ["xp"] = 6 };
            var preview = TownEventSaveEditor.ReplaceCurrent(saves, effect, new TownEventInitializer(f.Content, 7).Initialize);
            var warning = EditorText.Format("TownEvent_QuestEligibilityBypassed", "event_plot",
                EditorText.Format("TownEvent_QuestDungeonLevel", "weald", 2, expected));
            Assert(Count(saves) == 2 && (expected == 2 ? preview.Warnings.Count == 0 : preview.Warnings.Contains(warning)),
                "The plot eligibility warning must use the board's first-greater threshold rule and remain advisory.");
        }
        definition.Remove("dungeon_level");
        // Native quest generation reads Roster.highest_resolve_xp (+0x18)
        // at 0x14057661C, rather than recomputing it from current heroes.
        definition["highest_hero_resolve_level_dependency"] = 2;
        Assert(Count(Apply(saves => saves["persist.roster.json"]["base_root"]!["highest_resolve_xp"] = 20)) == 2,
            "The saved highest resolve XP satisfies a plot dependency even when current heroes have lower XP.");
        Assert(Count(Apply(saves => saves["persist.roster.json"]["base_root"]!["highest_resolve_xp"] = 10)) == 2,
            "Manual event quests may bypass the saved highest resolve XP dependency.");
        definition.Remove("highest_hero_resolve_level_dependency");
        definition["infestation_sequence_element_dependency"] = "before";
        void Infestation(Dictionary<string, JsonObject> saves, string id) => saves["persist.progression.json"]["base_root"]!["infestation"] =
            new JsonObject { ["sequence_element_id"] = unchecked((int)HashLoc2Key(id)) };
        Assert(Count(Apply(saves => Infestation(saves, "before"))) == 2 && Count(Apply(saves => Infestation(saves, "after"))) == 2,
            "Manual event quests may bypass natural infestation progression requirements.");
        definition.Remove("infestation_sequence_element_dependency");
        definition["estate_inventory_dependency"] = JsonNode.Parse("""{"consume_on_attempt":false,"items_definition":{"items":{"0":{"id":"keep","type":"estate","amount":8}}}}""");
        var missingInventory = Apply();
        Assert(Count(missingInventory) == 2 && JsonNode.DeepEquals(missingInventory["persist.estate.json"], f.Saves["persist.estate.json"]),
            "Missing estate inventory does not block manual generation or consume items.");
        definition["estate_inventory_dependency"]!["items_definition"]!["items"]!["0"]!["amount"] = 7;
        var inventoryResult = Apply();
        Assert(Count(inventoryResult) == 2 && JsonNode.DeepEquals(inventoryResult["persist.estate.json"], f.Saves["persist.estate.json"]),
            "An eligible inventory dependency is not consumed during generation.");
        definition.Remove("estate_inventory_dependency");
        var completion = definition["quest"]!["completion_reward"]!.AsObject();
        completion["other_dungeon_xp"] = new JsonObject { ["crypts"] = 0, ["mod_region"] = 2 };
        var withXp = Apply()["persist.quest.json"]["base_root"]!["quests"]!["1"]!["completion_reward"]!;
        Assert(JsonNode.DeepEquals(withXp["other_dungeon_xp"], completion["other_dungeon_xp"]),
            "Region experience preserves explicit zero and custom dungeon IDs.");
        completion.Remove("other_dungeon_xp");
        // Only quest_prize has this rarity. Each row rolls once, even when its amount is greater than one.
        definition["additional_trinket_completion_rewards"]!.AsArray().Add(new JsonObject { ["rarity"] = "event_rarity", ["amount"] = 5 });
        var repeated = Apply()["persist.quest.json"]["base_root"]!["quests"]!["1"]!["completion_reward"]!["items_definition"]!["items"]!.AsObject();
        Assert(repeated.Count == 2 && repeated["1"]!["id"]!.GetValue<string>() == "quest_prize" &&
               repeated["1"]!["amount"]!.GetValue<int>() == 2,
            "An event quest can draw the same limit-one trinket twice and stores both units in one slot.");
        // Use non-default capacities so hard-coded game defaults cannot satisfy the test.
        WriteMultiMash(game, "inventory/owner.inventory.system_configs.darkest", """
            inventory_system_config: .type "hero_equipped_trinkets" .max_slots 3
            inventory_system_config: .type "trinket_store" .max_slots 4
            """);
        foreach (var (owner, capacity) in new[] { ("hero", 3), ("shop", 4) })
        foreach (var key in new[] { (capacity - 1).ToString(), capacity.ToString(), "01" })
        {
            var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            var items = new JsonObject { [key] = new JsonObject { ["type"] = "trinket", ["id"] = "quest_prize", ["amount"] = 1 } };
            var heroes = saves["persist.roster.json"]["base_root"]!["heroes"]!;
            var shop = saves["persist.town.json"]["base_root"]!["buildings"]!["nomad_wagon"]!["store"]!;
            if (owner == "hero")
                heroes["1"]!["hero_file_data"]!["raw_data"]!["base_root"]!["trinkets"] = new JsonObject { ["items"] = items };
            else
                shop["trinket_supply"]!["inventory"]!["items"] = items;
            var before = items.DeepClone();
            var preview = TownEventSaveEditor.ReplaceCurrent(saves, effect, new TownEventInitializer(f.Content, 7).Initialize);
            var reward = saves["persist.quest.json"]["base_root"]!["quests"]!["1"]!["completion_reward"]!["items_definition"]!["items"]!;
            var awarded = reward.AsObject().Any(row => row.Value!["id"]!.GetValue<string>() == "quest_prize");
            var invalidSlot = key != (capacity - 1).ToString();
            Assert(awarded == invalidSlot && preview.Warnings.Contains(InventorySlots.InvalidSlot(items, key, capacity)) == invalidSlot &&
                   JsonNode.DeepEquals(before, items), $"{owner}/{key}: count only valid occupied slots without changing the owner.");
        }
        Console.WriteLine("PASS: active equipment and ordinary store slot limits for quest trinket ownership.");

        definition["trinket_retention_count"] = 2;
        definition["trinket_retention_minimum_rarity"] = "event_rarity";
        void Retained(Dictionary<string, JsonObject> saves, params string[] ids) => saves["persist.quest.json"]["base_root"]!["trinket_retention_ids"] =
            new JsonObject { ["items"] = new JsonObject(ids.Select((id, index) =>
                KeyValuePair.Create<string, JsonNode?>(index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    new JsonObject { ["id"] = id, ["type"] = "trinket", ["amount"] = 1 }))) };
        Assert(Count(Apply(saves => Retained(saves, "old_owned", "protected"))) == 2,
            "Manual recovery quests may bypass the native lost-trinket rarity threshold.");
        var retention = Apply(saves =>
        {
            Retained(saves, "old_owned", "quest_prize");
            // A retained death memento carries the original owner's name.
            saves["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!["1"]!["hero_name"] = "Reynauld";
        });
        var rewards = retention["persist.quest.json"]["base_root"]!["quests"]!["1"]!["completion_reward"]!["trinket_retention_ids"]!["items"]!;
        Assert(rewards["0"]!["id"]!.GetValue<string>() == "quest_prize" && rewards.AsObject().Count == 2,
            "Recovery rewards use retained identities in rarity order.");
        Assert(!retention["persist.quest.json"]["base_root"]!["quests"]!["1"]!["completion_reward"]!["items_definition"]!["items"]!
            .AsObject().Any(pair => pair.Value?["id"]?.GetValue<string>() == "quest_prize"),
            "A limited trinket in the retained inventory must not be duplicated as an ordinary additional quest reward.");
        Assert(retention["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!.AsObject().Count == 2,
            "Preparing recovery rewards does not consume retained items before quest settlement.");
        var originalRetained = retention["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!["1"]!;
        Assert(JsonNode.DeepEquals(rewards["0"], originalRetained) && !ReferenceEquals(rewards["0"], originalRetained),
            "A recovery reward is an independent copy of the retained instance, preserving its saved owner and item state.");
        var roundtrip = Path.Combine(root, "retention-roundtrip");
        Directory.CreateDirectory(roundtrip);
        var restored = await RoundtripDirectoryQueryAsync(roundtrip, "quest", retention["persist.quest.json"], DsonSaveCodec.CreateNative());
        Assert(JsonNode.DeepEquals(retention["persist.quest.json"], restored), "Recovery rewards and top-level retained items both use native inventory objects through DSON roundtrip.");

        // Only the last valid loot slot counts. The higher-rarity prize in an
        // invalid slot must neither displace it nor block ordinary limit-one draws.
        WriteMultiMash(game, "inventory/retention.inventory.system_configs.darkest",
            """inventory_system_config: .type "loot" .max_slots 2""");
        foreach (var key in new[] { "2", "01" })
        {
            var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            Retained(saves, "quest_prize", "old_owned");
            var pool = saves["persist.quest.json"]["base_root"]!["trinket_retention_ids"]!["items"]!.AsObject();
            pool[key] = pool["0"]!.DeepClone();
            pool.Remove("0");
            var before = pool.DeepClone();
            var preview = TownEventSaveEditor.ReplaceCurrent(saves, effect, new TownEventInitializer(f.Content, 7).Initialize);
            var reward = saves["persist.quest.json"]["base_root"]!["quests"]!["1"]!["completion_reward"]!;
            var recovered = reward["trinket_retention_ids"]!["items"]!.AsObject();
            Assert(preview.Warnings.Contains(InventorySlots.InvalidSlot(pool, key, 2)) &&
                preview.Warnings.Contains(EditorText.Format("TownEvent_QuestEligibilityBypassed", "event_plot",
                    EditorText.Format("TownEvent_QuestRetainedCount", 2, 1))) &&
                recovered.Count == 1 && JsonNode.DeepEquals(recovered["0"], pool["1"]) &&
                reward["items_definition"]!["items"]!["1"]!["id"]!.GetValue<string>() == "quest_prize" &&
                JsonNode.DeepEquals(before, pool),
                "Eligibility, recovery and ownership must all ignore the same invalid slot without cleaning the save.");
        }
        Console.WriteLine("PASS: manual plot quest dependency bypass, preserved resources and retained reward DSON shape.");
    }

    private static async Task VerifyOrdinaryEventRecruitRoutingAsync(string root)
    {
        // Synthetic routing boundary, not an installed Mod or a vanilla
        // configuration: ordinary native upgrades do not force shard_hungry.
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Resolution!.GameDirectory;
        var quirksPath = Path.Combine(game, "shared", "quirk", "event.quirk_library.json");
        var quirks = JsonNode.Parse(File.ReadAllText(quirksPath))!;
        quirks["quirks"]!.AsArray().Add(JsonNode.Parse("""{"id":"shard_hungry","is_positive":false,"random_chance":0,"buffs":[]}"""));
        File.WriteAllText(quirksPath, quirks.ToJsonString());
        var stagecoachPath = Path.Combine(game, "campaign", "town", "buildings", "stage_coach", "stage_coach.building.json");
        var stagecoach = JsonNode.Parse(File.ReadAllText(stagecoachPath))!;
        var upgrade = stagecoach["data"]!["stores"]![0]!["data"]!["upgraded_recruits_upgrades"]![0]!.AsObject();
        var selected = TownEventCatalog.Load(f.Content).Events.Single(item => item.Id == "test_stage_coach_bonus_recruits");
        JsonObject Generate(string? deckOption = null)
        {
            File.WriteAllText(stagecoachPath, stagecoach.ToJsonString());
            var work = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            if (deckOption is not null)
                work["persist.game.json"]["base_root"]!["profile_options"] = new JsonObject
                {
                    ["values"] = new JsonObject { ["deck_based_stage_coach"] = JsonNode.Parse(deckOption) }
                };
            TownEventSaveEditor.ReplaceCurrent(work, selected, new TownEventInitializer(f.Content, 7).Initialize);
            return work["persist.town.json"];
        }
        var defaults = Generate();
        foreach (var valid in new[] { "true", "[true,false]" })
            Assert(JsonNode.DeepEquals(defaults, Generate(valid)), "Explicit enabled deck options preserve the default draw.");
        foreach (var invalid in new[] { "null", "[null,false]", "1" })
        {
            var error = CaptureSaveFailure(() => Generate(invalid));
            Assert(error is InvalidDataException && error.Message.Contains("deck_based_stage_coach"),
                "An invalid deck setting must identify the field.");
        }
        foreach (var invalid in new[] { "null", "\"1\"", "-1" })
        {
            upgrade["chance"] = JsonNode.Parse(invalid);
            var error = CaptureSaveFailure(() => Generate());
            Assert(error is InvalidDataException && error.Message.Contains("chance"), "An invalid upgrade weight must identify chance.");
        }
        upgrade["chance"] = 1;
        foreach (var field in new[] { "starting_quirks", "number_of_extra_combat_skills", "number_of_extra_camping_skills",
            "number_of_extra_positive_quirks", "number_of_extra_negative_quirks" })
        {
            var valid = upgrade[field]!.DeepClone();
            upgrade.Remove(field);
            Assert(JsonNode.DeepEquals(defaults, Generate()), "Missing optional field must keep the default: " + field);
            string[] invalidValues = field == "starting_quirks"
                ? ["null", "{}", "432", "[null]", "[7]", "[\"\"]"] : ["null", "\"2\"", "1.5", "-1"];
            foreach (var invalid in invalidValues)
            {
                upgrade[field] = JsonNode.Parse(invalid);
                var failure = CaptureSaveFailure(() => Generate());
                Assert(failure is InvalidDataException && failure.Message.Contains(field, StringComparison.Ordinal),
                    $"Expected a field diagnostic for {field} = {invalid}, got {failure.Message}.");
            }
            upgrade[field] = valid;
        }
        Console.WriteLine("PASS: optional stagecoach counts, starting quirks, upgrade weights and deck option validation.");
        upgrade["starting_quirks"] = new JsonArray("shard_hungry");
        File.WriteAllText(stagecoachPath, stagecoach.ToJsonString());
        var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        saves["persist.town.json"]["base_root"]!["buildings"]!["stage_coach"]!["store"]!.AsObject().Remove("shard_hero_recruit");
        TownEventSaveEditor.ReplaceCurrent(saves, selected, new TownEventInitializer(f.Content, 7).Initialize);
        var store = saves["persist.town.json"]["base_root"]!["buildings"]!["stage_coach"]!["store"]!;
        var generated = store["hero_recruit"]!["generated"]!.AsObject();
        Assert(generated.Count == 3 && generated["100"]!["quirks"]!["shard_hungry"] is JsonObject &&
            generated["101"]!["quirks"]!["shard_hungry"] is JsonObject && store["shard_hero_recruit"] is null,
            "Ordinary event bonuses stay in the ordinary shop even when upgrades force shard_hungry and no shard shop exists.");
        var manual = StagecoachHeroSaveEditor.AddCandidate(f.Saves["persist.town.json"], f.Saves["persist.roster.json"],
            f.Saves["persist.upgrades.json"], generated["100"]!.AsObject(), []);
        Assert(manual.Preview.TargetPool == StagecoachRecruitPool.Shard,
            "Manual generation keeps its existing quirk-based routing.");
        Console.WriteLine("PASS: ordinary event recruit routing is independent of forced shard quirks; manual routing is preserved.");
    }

    private static async Task VerifyEventRecruitSingletonScopeAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Resolution!.GameDirectory;
        var quirksPath = Path.Combine(game, "shared", "quirk", "event.quirk_library.json");
        var quirks = JsonNode.Parse(File.ReadAllText(quirksPath))!;
        quirks["quirks"]![0]!["tags"] = new JsonArray("singleton");
        File.WriteAllText(quirksPath, quirks.ToJsonString());
        File.AppendAllText(Path.Combine(game, "heroes", "progression", "progression.info.darkest"),
            "\ngeneration: .number_of_positive_quirks_min 1 .number_of_positive_quirks_max 1\n");
        var selected = TownEventCatalog.Load(f.Content).Events.Single(item => item.Id == "test_bonus_recruit");

        // This isolates the native scope of GetQuirksToExclude (0x1405C6D90):
        // roster + coach candidates, not unclaimed event offers. The single
        // eligible quirk makes the assertions independent of a random seed.
        JsonObject Offers(Action<Dictionary<string, JsonObject>>? arrange = null)
        {
            var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            arrange?.Invoke(saves);
            TownEventSaveEditor.ReplaceCurrent(saves, selected, new TownEventInitializer(f.Content, 7).Initialize);
            return saves["persist.town_event.json"]["base_root"]!["bonus_hero_entries"]!.AsObject();
        }
        bool HasQuirk(JsonNode? candidate) => candidate?["quirks"]?["event_positive"] is JsonObject;
        var offers = Offers();
        Assert(offers.Count == 2 && offers.All(pair => HasQuirk(pair.Value)),
            "An earlier event offer does not exclude a singleton from the next native recruit draw.");
        offers = Offers(saves => saves["persist.town.json"]["base_root"]!["buildings"]!["stage_coach"]!["store"]!
            ["hero_recruit"]!["generated"]!["50"]!["quirks"]!["event_positive"] = new JsonObject());
        Assert(offers.Count == 2 && offers.All(pair => !HasQuirk(pair.Value)),
            "An existing coach candidate still excludes its singleton from event recruit draws.");
        offers = Offers(saves => saves["persist.roster.json"]["base_root"]!["heroes"]!["1"]!
            ["hero_file_data"]!["raw_data"]!["base_root"]!["quirks"]!["event_positive"] = new JsonObject());
        Assert(offers.Count == 2 && offers.All(pair => !HasQuirk(pair.Value)),
            "An existing roster hero still excludes its singleton from event recruit draws.");
        Console.WriteLine("PASS: native event recruit singleton exclusions use the roster and stagecoach, not event offers.");
    }
}
