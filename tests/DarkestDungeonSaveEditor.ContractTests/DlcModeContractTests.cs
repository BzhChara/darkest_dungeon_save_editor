internal static partial class ContractSuite
{
    private static void RunDlcModeContracts(string root)
    {
        var game = Path.Combine(root, "game");
        var workshop = Path.Combine(root, "workshop");
        var profile = new SaveProfile("profile_0", Path.Combine(root, "profile_0"), "", "contract", DateTime.UtcNow);
        const string package = "dlc/100_pack";
        const string feature = package + "/features/hero";
        const string standalone = "dlc/200_plain";
        const string events = "campaign/town_events/recruit.town_events.events.json";
        const string recruit = """
            {"events":[{"id":"the_fires_edge","data":[{"type":"bonus_recruit","string_data":"duelist","number_data":1}]}]}
            """;
        const string empty = """{"events":[]}""";
        var config = JsonNode.Parse("""
            {"base_root":{"dlc":{"0":{"name":"hero"},"1":{"name":"plain"}},"applied_ugcs_1_0":{}}}
            """)!.AsObject();
        ActiveContentSnapshot Resolve(string mode)
        {
            config["base_root"]!["game_mode"] = mode;
            var path = WriteMultiMash(profile.ProfileDirectory, "persist.game.json", config.ToJsonString());
            return ActiveContentResolver.ResolveDecoded(profile, game, workshop, null, root, path, ComputeSha256(path));
        }

        WriteMultiMash(game, $"{feature}/{events}", recruit);
        var bloodmoonFile = WriteMultiMash(game, $"{feature}/modes/bloodmoon/{events}", empty);
        WriteMultiMash(game, $"{feature}/modes/new_game_plus/{events}", empty);
        WriteMultiMash(game, $"{package}/features/disabled/modes/inactive/{events}", recruit);
        WriteMultiMash(game, $"dlc/300_disabled/modes/inactive/{events}", recruit);
        WriteMultiMash(game, "modes/radiant/shared/rules.json", """{"quirks_max_positive":1}""");
        WriteMultiMash(game, $"{package}/modes/radiant/shared/rules.json", """{"quirks_max_positive":2}""");
        WriteMultiMash(game, $"{feature}/modes/radiant/shared/hero.rules.json", """{"quirks_max_negative":3}""");
        WriteMultiMash(game, $"{standalone}/modes/radiant/shared/plain.rules.json", """{"quirks_max_diseases":4}""");

        var baseline = Resolve("base");
        Assert(baseline.Sources.Count == 4 && TownEventCatalog.Load(baseline).Events.Single().Id == "the_fires_edge" &&
            HeroClassCatalog.Load(baseline).RecruitEvents.Single().HeroClass == "duelist",
            "Base should retain the common DLC event and its recruit.");
        foreach (var mode in new[] { "bloodmoon", "new_game_plus" })
        {
            var active = Resolve(mode);
            Assert(active.Issues.Count == 0 && active.Sources.Count == 5 &&
                TownEventCatalog.Load(active).Events.Count == 0 && HeroClassCatalog.Load(active).RecruitEvents.Count == 0,
                $"A DLC-only {mode} directory must replace the common file in both catalogs without a missing-mode warning.");
        }
        var radiant = Resolve("radiant");
        var padded = Resolve("  radiant\t");
        Assert(padded.GameMode == radiant.GameMode && padded.Sources.SequenceEqual(radiant.Sources) &&
            padded.Resolution!.ConfigurationJson == radiant.Resolution!.ConfigurationJson,
            "Source discovery and the configuration key must agree on mode whitespace.");
        Assert(radiant.Sources.Count == 8 && radiant.Issues.Count == 0 &&
            radiant.Sources.Select(source => source.LoadOrder).Distinct().Count() == radiant.Sources.Count &&
            HeroClassCatalog.Load(radiant).InitialQuirkLimits == new HeroInitialQuirkLimits(2, 3, 4) &&
            TownEventCatalog.Load(radiant).Events.Count == 1,
            "Only the selected mode may participate, with distinct package, feature and standalone DLC priorities.");
        Assert(Resolve("inactive").Issues.Single() == EditorText.Format("ActiveContentResolver_MissingModeDirectory", "inactive") &&
            Resolve("../hero").Issues.Single().StartsWith(CatalogIssueCode.InvalidModeOrDlc),
            "Disabled features and DLC must not satisfy a missing mode or change invalid-mode handling.");

        var bloodmoon = Resolve("bloodmoon");
        ActiveContentResolver.ValidateSourceBindings(bloodmoon.Resolution, bloodmoon.Sources);
        var fingerprint = ProfileCatalogContentFingerprint.Capture(bloodmoon.Sources);
        File.WriteAllText(bloodmoonFile, recruit);
        Assert(ProfileCatalogContentFingerprint.Capture(bloodmoon.Sources) != fingerprint,
            "Editing a selected DLC mode definition must trigger catalog refresh.");
        File.WriteAllText(bloodmoonFile, empty);
        Directory.CreateDirectory(Path.Combine(game, standalone, "modes/bloodmoon"));
        var stale = false;
        try { ActiveContentResolver.ValidateSourceBindings(bloodmoon.Resolution, bloodmoon.Sources); }
        catch (InvalidOperationException) { stale = true; }
        Assert(stale, "Installing another enabled DLC mode directory must invalidate a prior source binding.");

        const string target = feature + "/modes/bloodmoon/" + events;
        WriteMultiMash(workshop, "123/" + target, recruit);
        WriteMultiMash(workshop, "123/modfiles.txt", target + " 100\n");
        config["base_root"]!["applied_ugcs_1_0"]!["0"] = ModLoadEntry("123", "Steam");
        Assert(TownEventCatalog.Load(Resolve("bloodmoon")).Events.Single().Source == "workshop:123" &&
            TownEventCatalog.Load(Resolve("new_game_plus")).Events.Count == 0,
            "A listed Workshop override targeting a DLC mode must stay in that mode.");
        WriteMultiMash(workshop, "123/" + events, recruit);
        WriteMultiMash(workshop, "123/modfiles.txt", events + " 100\n");
        Assert(TownEventCatalog.Load(Resolve("bloodmoon")).Events.Single().Source == "workshop:123",
            "A root Mod override must retain priority over the DLC mode.");
        Console.WriteLine("PASS: DLC mode selection, event and recruit overlays, Mod priority, refresh and source revalidation.");
    }

    private static async Task RunModModeContractsAsync(string root)
    {
        var game = Path.Combine(root, "game");
        var local = Path.Combine(game, "mods", "one");
        var workshop = Path.Combine(root, "workshop");
        var profile = new SaveProfile("profile_0", Path.Combine(root, "profile_0"), "", "contract", DateTime.UtcNow);
        ActiveContentSnapshot Resolve(string mode)
        {
            var path = WriteMultiMash(profile.ProfileDirectory, "persist.game.json", $$"""
                {"base_root":{"game_mode":"{{mode}}","applied_ugcs_1_0":{
                  "0":{"name":"Local","source":"mod_local_source"},"1":{"name":"123","source":"Steam"}
                } } }
                """);
            return ActiveContentResolver.ResolveDecoded(profile, game, workshop, Path.Combine(game, "mods"),
                root, path, ComputeSha256(path));
        }

        const string rules = "shared/rules.json";
        const string target = "modes/radiant/" + rules;
        const string extra = "modes/radiant/shared/extra.rules.json";
        const string other = "modes/new_game_plus/" + rules;
        const string mash = "modes/radiant/dungeons/cove/a.cove.2.mash.darkest";
        WriteMultiMash(game, rules, """{"quirks_max_positive":1}""");
        WriteMultiMash(game, target, """{"quirks_max_positive":2}""");
        WriteMultiMash(game, other, """{"quirks_max_positive":3}""");
        WriteMultiMash(local, "project.xml", "<project><Title>Local</Title></project>");
        var replacement = WriteMultiMash(local, target, """{"quirks_max_positive":4}""");
        var unmatched = WriteMultiMash(local, extra, """{"quirks_max_negative":8}""");
        WriteMultiMash(local, other, """{"quirks_max_positive":6}""");
        WriteMultiMash(game, mash, QueryMashes("alpha_A"));
        var modMash = WriteMultiMash(local, mash, QueryMashes("bravo_A"));
        WriteMultiMash(local, "modfiles.txt", $"{target} 40\n{extra} 40\n{other} 40\n{mash} 100\n");
        WriteMultiMash(workshop, "123/" + target, """{"quirks_max_positive":7}""");
        WriteMultiMash(workshop, "123/modfiles.txt", $"{target} 40\n");

        var radiant = Resolve("radiant");
        var limits = HeroClassCatalog.Load(radiant).InitialQuirkLimits;
        Assert(limits.Positive == 4 && limits.Negative == HeroInitialQuirkLimits.Default.Negative &&
            HeroClassCatalog.Load(Resolve("new_game_plus")).InitialQuirkLimits.Positive == 6 &&
            HeroClassCatalog.Load(Resolve("base")).InitialQuirkLimits.Positive == 1,
            "Only enumerated files of the active mode may reopen through exact Mod manifest keys, in saved priority order.");
        Assert(NativeContentFileResolver.ResolveOpenRequests(radiant.Sources, [rules], "Rules", [])[rules].Source.Kind == "mode",
            "A direct root request must not be redirected to a Mod's prefixed mode key.");
        var battleHash = BattleEncounterCatalog.CaptureContentFingerprint(radiant.Sources);
        File.WriteAllText(modMash, QueryMashes("charlie_A"));
        Assert(BattleEncounterCatalog.CaptureContentFingerprint(radiant.Sources) != battleHash,
            "Battle maintenance must observe changes to an active Mod mode replacement.");
        var hash = ProfileCatalogContentFingerprint.Capture(radiant.Sources);
        File.WriteAllText(unmatched, """{"quirks_max_negative":7}""");
        Assert(ProfileCatalogContentFingerprint.Capture(radiant.Sources) == hash,
            "An extra Mod file outside the game's mode query must not trigger a refresh.");
        File.WriteAllText(replacement, """{"quirks_max_positive":9}""");
        Assert(ProfileCatalogContentFingerprint.Capture(radiant.Sources) != hash &&
            HeroClassCatalog.Load(radiant).InitialQuirkLimits.Positive == 9,
            "A changed mode override at an unchanged path must invalidate the prior fingerprint.");

        WriteMultiMash(local, "modfiles.txt", "modes/radiant/shared/Rules.json 40\n");
        Assert(HeroClassCatalog.Load(radiant).InitialQuirkLimits.Positive == 7,
            "A case-mismatched key must not take priority over an exact Workshop override.");
        WriteMultiMash(local, rules, """{"quirks_max_positive":10}""");
        WriteMultiMash(local, "modfiles.txt", $"{target} 40\n{rules} 40\n");
        Assert(HeroClassCatalog.Load(radiant).InitialQuirkLimits.Positive == 10,
            "A generic Mod replacement wins the enumeration slot before the mode path is opened.");
        await VerifyModModePreviewAsync(Path.Combine(root, "preview"));
        Console.WriteLine("PASS: selected mode reopens, exact manifest keys, Mod ordering, generic replacement, refresh and stale preview.");
    }

    private static async Task VerifyModModePreviewAsync(string root)
    {
        var fixture = await BuildTownEventFixtureAsync(root);
        var profile = fixture.Content.Profile;
        var game = fixture.Content.Sources.Single(source => source.Kind == "base").Directory;
        var mods = Path.Combine(game, "mods");
        const string target = "modes/radiant/campaign/town_events/mode.town_events.events.json";
        const string empty = """{"events":[]}""";
        WriteMultiMash(game, target, empty);
        WriteMultiMash(mods, "one/project.xml", "<project><Title>Local</Title></project>");
        WriteMultiMash(mods, "one/modfiles.txt", target + " 100\n");
        var replacement = WriteMultiMash(mods, "one/" + target, """
            {"events":[{"id":"mode_event","data":[{"type":"bonus_currency","string_data":"gold","number_data":25}]}]}
            """);
        var config = fixture.Saves["persist.game.json"];
        config["base_root"]!["game_mode"] = "radiant";
        config["base_root"]!["applied_ugcs_1_0"]!["0"] = ModLoadEntry("Local");
        var codec = DsonSaveCodec.CreateNative();
        await codec.EncodeAsync(WriteMultiMash(root, "mode.json", config.ToJsonString()),
            Path.Combine(profile.ProfileDirectory, "persist.game.json"), null);
        var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, Path.Combine(root, "resolve-mode"));
        var selected = TownEventCatalog.Load(content).Events.Single(item => item.Id == "mode_event");
        var originals = fixture.Saves.Keys.ToDictionary(name => name, name => ComputeSha256(Path.Combine(profile.ProfileDirectory, name)));
        var prepared = await fixture.Service.PrepareTownEventEditAsync(profile, selected, content);
        File.WriteAllText(replacement, empty);
        var error = await CaptureSaveFailureAsync(() => fixture.Service.CommitAsync(prepared));
        Assert(error is InvalidOperationException && error.Message == EditorText.Get("TownEvent_ResourcesChanged") &&
            originals.All(pair => ComputeSha256(Path.Combine(profile.ProfileDirectory, pair.Key)) == pair.Value),
            "A changed Mod mode file must invalidate a prepared event before any save is replaced.");
    }
}
