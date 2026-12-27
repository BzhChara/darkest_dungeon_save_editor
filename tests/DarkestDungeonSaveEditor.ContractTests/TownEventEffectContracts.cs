internal static partial class ContractSuite
{
    private static async Task VerifyEventEffectFieldsAndCurrenciesAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Resolution!.GameDirectory;
        var table = WriteMultiMash(game, "campaign/estate/test.estate.json", """{"currencies":[{"id":"token"}]}""");
        WriteMultiMash(game, "inventory/stone.inventory.items.darkest",
            """inventory_item: .type "estate" .id "warm_stone" .base_stack_limit 12""");
        WriteMultiMash(game, "effects/probe.effects.darkest", """effect: .name "probe" .gain_loot "probe_loot" """);
        File.WriteAllText(f.EventsPath, """
            {"events":[
              {"id":"absent"},{"id":"empty","data":[]},{"id":"object","data":{}},{"id":"null","data":null},
              {"id":"bad_type","data":[{"type":1}]},
              {"id":"bad_number","data":[{"type":"free_activity"},{"type":"bonus_currency","number_data":"25"}]},
              {"id":"bad_text","data":[{"type":"bonus_currency","string_data":7}]},
              {"id":"bad_encoding","data":[{"type":"bonus_recruit","string_data":"\ud800"}]},
              {"id":"bad_encoding","data":[{"type":"bonus_recruit","string_data":"progression"}]},
              {"id":"bad_action","data":[{"type":"\ud800"}]},
              {"id":"good_recruit","data":[{"type":"bonus_recruit","string_data":"progression","number_data":1}]},
              {"id":"bad_cost","data":[{"type":"event_cost","string_data":"warm_stone","number_data":7}]},
              {"id":"mixed","data":[{"type":"bonus_currency","string_data":"warm_stone","number_data":2},
                                    {"type":"bonus_currency","string_data":"gold","number_data":25},
                                    {"type":"bonus_currency","string_data":"token","number_data":4},
                                    {"type":"event_cost","string_data":"token","number_data":3}]}
            ]}
            """);
        var events = TownEventCatalog.Load(f.Content).Events.ToDictionary(item => item.Id);
        foreach (var id in new[] { "absent", "empty" })
            Assert(TownEventAvailability.UnavailableReason(events[id]).Length == 0, "Empty events remain selectable.");
        foreach (var (id, field) in new[] { ("object", "data"), ("null", "data"), ("bad_type", "data[0].type"),
                     ("bad_encoding", "data[0].string_data"), ("bad_action", "data[0].type"),
                     ("bad_number", "data[1].number_data"), ("bad_text", "data[0].string_data") })
            Assert(events[id].Effects.Count == 0 && TownEventAvailability.UnavailableReason(events[id]) ==
                   EditorText.Format("TownEvent_InvalidEffectField", id, field, f.EventsPath),
                "Invalid event data must be localized to the affected event and field without applying a prefix.");
        Assert(HeroClassCatalog.Load(f.Content).RecruitEvents is [{ Id: "good_recruit", Count: 1 }],
            "Invalid text cannot cancel hero loading or promote a later recruit with the same event ID.");
        var town = QuantityItemCatalog.Load(f.Content, f.Saves["persist.estate.json"]);
        var raid = QuantityItemCatalog.LoadRaid(f.Content, JsonNode.Parse("""{"base_root":{"party":{"inventory":{"items":{}}}}}""")!.AsObject());
        Assert(town.Issues.Any(issue => issue.Contains(f.EventsPath)) && raid.Issues.Any(issue => issue.Contains(f.EventsPath)),
            "Both item reference scans must report undecodable event evidence without aborting catalog loading.");
        var recruit = await f.Service.PrepareTownEventEditAsync(f.Content.Profile, events["good_recruit"], f.Content);
        Assert(recruit.Preview.NewEventId == "good_recruit", "A healthy recruit in the same file must still preview.");
        var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
        var invalid = CaptureSaveFailure(() => TownEventSaveEditor.ReplaceCurrent(saves, events["bad_number"],
            new TownEventInitializer(f.Content, 7).Initialize));
        Assert(invalid.Message == TownEventAvailability.UnavailableReason(events["bad_number"]) &&
               saves.All(pair => JsonNode.DeepEquals(pair.Value, f.Saves[pair.Key])), "Invalid effects must leave the current event intact.");
        var cost = await CaptureSaveFailureAsync(() => f.Service.PrepareTownEventEditAsync(f.Content.Profile, events["bad_cost"], f.Content));
        Assert(cost.Message == EditorText.Format("TownEvent_MissingCurrency", "warm_stone") &&
               cost.Message == TownEventAvailability.UnavailableReason(events["bad_cost"]), "An unknown cost cannot be waived.");

        var selected = events["mixed"];
        var previousLanguage = EditorText.Culture.Name;
        try
        {
            foreach (var language in new[] { "zh-CN", "en" })
            {
                EditorText.Initialize(language, EditorText.SystemCulture);
                var unresolved = selected with { HasProviderConflict = true };
                var restriction = TownEventAvailability.UnavailableReason(unresolved);
                var blocked = await CaptureSaveFailureAsync(() => f.Service.PrepareTownEventEditAsync(f.Content.Profile, unresolved, f.Content));
                var stale = await CaptureSaveFailureAsync(() => f.Service.PrepareTownEventEditAsync(f.Content.Profile,
                    selected with { Effects = [] }, f.Content));
                var reload = language == "zh-CN" ? "重新载入" : "Reload";
                Assert(restriction == EditorText.Get("TownEvent_Unresolved") && blocked.Message == restriction &&
                       !restriction.Contains(reload, StringComparison.OrdinalIgnoreCase) &&
                       TownEventAvailability.UnavailableReason(selected with { Id = "" }) == EditorText.Get("TownEvent_InvalidId") &&
                       stale.Message == EditorText.Get("TownEvent_DefinitionChanged") && stale.Message.Contains(reload),
                    "Only a changed selection should prompt a reload. Unverified and invalid events need their own reasons in " + language);
            }
        }
        finally { EditorText.Initialize(previousLanguage, EditorText.SystemCulture); }
        var warning = EditorText.Format("TownEvent_SkippedCurrency", "warm_stone");
        Assert(TownEventAvailability.UnavailableReason(selected).Length == 0 && TownEventAvailability.RewardWarning(selected) == warning,
            "An inventory-only item cannot be granted as an estate currency. Warn on selection.");
        saves.Remove("persist.quest.json");
        var preview = TownEventSaveEditor.ReplaceCurrent(saves, selected, new TownEventInitializer(f.Content, 7).Initialize);
        var estate = saves["persist.estate.json"]["base_root"]!;
        var state = saves["persist.town_event.json"]["base_root"]!;
        Assert(preview.Warnings.SequenceEqual([warning]) && preview.Changes.Count(change => change == warning) == 1 &&
               state["current_result_event_id"]!.GetValue<int>() == selected.NativeId &&
               JsonNode.DeepEquals(estate["estate_items"], f.Saves["persist.estate.json"]["base_root"]!["estate_items"]) &&
               estate["wallet"]!["0"]!["amount"]!.GetValue<int>() == 125 &&
               estate["wallet"]!["1"]!["type"]!.GetValue<string>() == "token" &&
               estate["wallet"]!["1"]!["amount"]!.GetValue<int>() == 4 &&
               state["event_cost"]!["0"]!["type"]!.GetValue<string>() == "token" &&
               state["event_cost"]!["0"]!["amount"]!.GetValue<int>() == 3,
            "Skip only the unregistered grant. Registered rewards and pending costs need neither item definitions nor a quest board.");
        var prepared = await f.Service.PrepareTownEventEditAsync(f.Content.Profile, selected, f.Content);
        Assert(prepared.Preview.Warnings.SequenceEqual([warning]), "The skipped reward warning must survive a DSON preview.");
        File.WriteAllText(table, """{"currencies":{}}""");
        var broken = TownEventCatalog.Load(f.Content).Events.ToDictionary(item => item.Id);
        Assert(TownEventAvailability.UnavailableReason(broken["mixed"]) == EditorText.Get("TownEvent_UnverifiedCurrencies") &&
               TownEventAvailability.UnavailableReason(broken["empty"]).Length == 0,
            "An unreadable table cannot prove that a currency is absent and must not block unrelated events.");
        Console.WriteLine("PASS: isolated event field failures, estate-only currency lookup, skipped rewards and pending costs.");
    }

    private static async Task VerifyEventRecruitRangesAndEligibilityAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Resolution!.GameDirectory;
        var info = Path.Combine(game, "heroes", "progression", "progression.info.darkest");
        var library = Path.Combine(game, "shared", "quirk", "event.quirk_library.json");
        var quirks = JsonNode.Parse(File.ReadAllText(library))!;
        foreach (var id in new[] { "extra_a", "extra_b", "extra_negative" })
            quirks["quirks"]!.AsArray().Add(new JsonObject { ["id"] = id, ["is_positive"] = id != "extra_negative",
                ["random_chance"] = 1, ["buffs"] = new JsonArray() });
        File.WriteAllText(library, quirks.ToJsonString());
        var events = TownEventCatalog.Load(f.Content).Events.ToDictionary(item => item.Id);
        Dictionary<string, JsonObject> Generate(string type, bool unlocked = false, ActiveContentSnapshot? content = null)
        {
            var saves = f.Saves.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone().AsObject());
            if (unlocked) saves["persist.town_event.json"]["base_root"]!["result_event_history"]![0] =
                unchecked((int)TownEventInitializer.Hash("required_event"));
            TownEventSaveEditor.ReplaceCurrent(saves, events["test_" + type], new TownEventInitializer(content ?? f.Content, 7).Initialize);
            return saves;
        }
        File.AppendAllText(info, "\ngeneration: .number_of_positive_quirks_min 3 .number_of_positive_quirks_max 2 " +
            ".number_of_negative_quirks_min 1 .number_of_negative_quirks_max 0\n");
        var offers = Generate("bonus_recruit")["persist.town_event.json"]["base_root"]!["bonus_hero_entries"]!.AsObject();
        Assert(offers.Count == 2 && offers.All(pair => pair.Value!["quirks"]!.AsObject() is { Count: 4 } generated &&
               generated.ContainsKey("extra_negative")), "A native zero-width draw produces the lower bound for both signs.");
        var mod = Path.Combine(game, "mods", "override");
        var lower = WriteMultiMash(mod, "heroes/progression/progression.override.darkest", "generation: .number_of_positive_quirks_min 4\n");
        WriteFixtureManifest(mod);
        var overlay = f.Content with { Sources = [.. f.Content.Sources, new("local:override", "Override", "local", mod, 90)] };
        var invalid = CaptureSaveFailure(() => Generate("bonus_recruit", content: overlay));
        Assert(invalid.Message == EditorText.Format("TownEvent_InvalidRecruitQuirks", "progression",
            "number_of_positive_quirks", "4", lower, "2", info), "Each bound must identify the file that set it.");
        var upper = WriteMultiMash(mod, "heroes/progression/progression.art.darkest", "generation: .number_of_positive_quirks_max 1\n");
        WriteFixtureManifest(mod);
        Assert(CaptureSaveFailure(() => Generate("bonus_recruit", content: overlay)).Message ==
               EditorText.Format("TownEvent_InvalidRecruitQuirks", "progression", "number_of_positive_quirks", "4", lower, "1", upper),
            "Art and override definitions can each contribute one bound.");
        File.AppendAllText(info, "\ngeneration: .town_event_dependency required_event .number_of_positive_quirks_min 0 " +
            ".number_of_positive_quirks_max 0 .number_of_negative_quirks_min 0 .number_of_negative_quirks_max 0\n");
        foreach (var type in new[] { "quirked_recruit", "stage_coach_bonus_recruits" })
        {
            Assert(CaptureSaveFailure(() => Generate(type)).Message == EditorText.Get("TownEvent_NoRecruitClasses"),
                "Both random class paths must honor the same event dependency.");
            var town = Generate(type, unlocked: true)["persist.town.json"]["base_root"]!;
            var deck = town["buildings"]!["stage_coach"]!["store"]!["hero_recruit"]!["deck_history_version_0"]!.AsObject();
            Assert(deck.Count == (type == "quirked_recruit" ? 0 : 1), "Only ordinary coach recruits use the deck.");
        }
        var lines = File.ReadAllLines(info);
        File.WriteAllLines(info, lines.Where(line => !line.TrimStart().StartsWith("generation:", StringComparison.Ordinal)));
        Assert(CaptureSaveFailure(() => Generate("bonus_recruit")).Message ==
               EditorText.Format("TownEvent_MissingGeneration", "progression", info), "Missing generation must identify the class.");
        Console.WriteLine("PASS: native zero-width recruit quirk ranges, bound providers and shared eligibility with distinct deck behavior.");
    }
}
