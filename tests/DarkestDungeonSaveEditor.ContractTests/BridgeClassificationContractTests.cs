internal static partial class ContractSuite
{
    private static async Task RunBridgeClassificationContractsAsync(string runRoot, DsonSaveCodec codec)
    {
        var root = Path.Combine(runRoot, "bridge-classification");
        var game = Path.Combine(root, "game");
        var localMods = Path.Combine(game, "mods");
        var profileRoot = Path.Combine(root, "profile_classification");
        Directory.CreateDirectory(localMods);
        Directory.CreateDirectory(profileRoot);
        foreach (var dungeon in new[] { "cove", "ruins" })
        {
            Directory.CreateDirectory(Path.Combine(game, "dungeons", dungeon));
        }
        File.WriteAllText(Path.Combine(game, "dungeons", "cove", "cove.2.mash.darkest"),
            "hall: .chance 1 .types native_probe\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(game, "dungeons", "ruins", "ruins.2.mash.darkest"),
            "hall: .chance 1 .types ordinary_probe\n" +
            "hall: .chance 0 .types authored_zero_probe\n" +
            "hall: .chance 1 .random_dungeon_roaming_id roaming_test .types roaming_probe\n",
            new UTF8Encoding(false));
        CreateBaseGameResources(game);
        CreateBattleMonsterDefinitions(game,
            ["native_probe", "ordinary_probe", "authored_zero_probe", "roaming_probe"], ["roaming_probe"]);
        var gamePath = Path.Combine(profileRoot, "persist.game.json");
        File.WriteAllText(gamePath,
            """{"base_root":{"inraid":true,"raiddungeon":"cove","game_mode":"base","applied_ugcs_1_0":{}}}""",
            new UTF8Encoding(false));
        var mapPath = Path.Combine(profileRoot, "persist.map.json");
        WriteBattleSafetyProfile(profileRoot);
        var mapHash = ComputeSha256(mapPath);
        var profile = new SaveProfile("profile_classification", profileRoot,
            Path.Combine(profileRoot, "persist.estate.json"), "contract-user", DateTime.UtcNow);
        var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profileRoot);
        var locations = new SaveEditorLocations(root, Path.Combine(root, "workspaces"), Path.Combine(root, "backups"));
        var content = await ActiveContentResolver.ResolveAsync(profile, game, null, localMods, codec, locations.WorkspaceDirectory);
        var catalog = BattleEncounterCatalog.Load(content, snapshot);
        var service = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
        await VerifyBridgePreflightContractsAsync(profile, snapshot, content, catalog, service, game, localMods, codec);
        await VerifyBridgeReplacementContractsAsync(runRoot, game, codec);
        ManagedBattleEncounterBridgeResult? last = null;
        foreach (var (monsterId, expected) in new[]
        {
            ("ordinary_probe", BattleEncounterClassification.Ordinary),
            ("authored_zero_probe", BattleEncounterClassification.ConditionalOrAdditional),
            ("roaming_probe", BattleEncounterClassification.RoamingBoss)
        })
        {
            var source = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MonsterIds.SequenceEqual([monsterId]));
            last = await service.EnsureEncounterAsync(profile, snapshot, content, catalog, source, game, null, localMods);
            Assert(last.DirectEncounter.Classification == expected && last.DirectEncounter.HasKnownClassification &&
                   last.DirectEncounter.Weight == 0,
                "A managed zero-weight carrier must preserve ordinary, authored zero-weight special, and roaming-boss classifications.");
            content = last.ActiveContent;
            catalog = last.Catalog;
        }
        Assert(catalog.DirectEncounters.Single(row => row.MashIndex == 0).MonsterIds.SequenceEqual(["native_probe"]) &&
               catalog.BridgeEncounters.Where(row => row.MonsterIds.SequenceEqual(["ordinary_probe"]))
                   .All(row => row.Classification == BattleEncounterClassification.Ordinary),
            "Appending classifications must keep native indexes stable and must not reclassify ordinary picker groups as special.");

        var manifestPath = last!.ManifestPath;
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var entries = manifest["Tables"]![0]!["Entries"]!.AsArray();
        Assert(entries.Select(entry => entry!["Classification"]!.GetValue<string>())
                .SequenceEqual(["Ordinary", "ConditionalOrAdditional", "RoamingBoss"]),
            "New managed entries must store the original selected classification, independently of carrier weight.");
        var mashHash = ComputeSha256(last.MashFilePath);
        var incomplete = manifest.DeepClone().AsObject();
        foreach (var entry in incomplete["Tables"]![0]!["Entries"]!.AsArray())
            entry!.AsObject().Remove("Classification");
        File.WriteAllText(manifestPath, incomplete.ToJsonString(), new UTF8Encoding(false));
        var incompleteHash = ComputeSha256(manifestPath);
        var unresolved = BattleEncounterCatalog.Load(content, snapshot);
        Assert(unresolved.Encounters.Count(row => row.MashIndex > 0 && !row.HasKnownClassification) == 3 &&
            unresolved.BridgeEncounters.All(row => row.SourcePath != last.MashFilePath) &&
            unresolved.Encounters.Where(row => row.MashIndex > 0).All(row =>
                unresolved.Issues.Contains(EditorText.Format("ManagedBattleEncounterBridgeService_Classification_005", row.DisplayName))) &&
            ComputeSha256(manifestPath) == incompleteHash && ComputeSha256(mapPath) == mapHash &&
            ComputeSha256(last.MashFilePath) == mashHash,
            "Missing categories stay unknown even when the original rows or roaming metadata are available.");

        var badHashManifest = manifest.DeepClone().AsObject();
        badHashManifest["Tables"]![0]!["GeneratedMashSha256"] = new string('0', 64);
        var badIndexManifest = manifest.DeepClone().AsObject();
        badIndexManifest["Tables"]![0]!["Entries"]![0]!["MashIndex"] = 99;
        var missingLocalIndexManifest = manifest.DeepClone().AsObject();
        missingLocalIndexManifest["Tables"]![0]!["Entries"]![0]!.AsObject().Remove("FileRowIndex");
        var invalidRegionManifest = manifest.DeepClone().AsObject();
        invalidRegionManifest["Tables"]![0]!["DungeonId"] = "../cove";
        foreach (var invalidManifest in new[] { "{", badHashManifest.ToJsonString(), badIndexManifest.ToJsonString(),
                     missingLocalIndexManifest.ToJsonString(), invalidRegionManifest.ToJsonString() })
        {
            File.WriteAllText(manifestPath, invalidManifest, new UTF8Encoding(false));
            var invalidManifestHash = ComputeSha256(manifestPath);
            var invalidCatalog = BattleEncounterCatalog.Load(content, snapshot);
            Assert(invalidCatalog.DirectEncounters.Single(row => row.MashIndex == 0).HasKnownClassification &&
                   invalidCatalog.Encounters.Where(row => row.MashIndex > 0).All(row => !row.HasKnownClassification) &&
                   invalidCatalog.BridgeEncounters.Where(row => row.SourcePath == last.MashFilePath).All(row => row.Weight > 0) &&
                   invalidCatalog.Issues.Any(issue => issue.Contains("分类读取失败", StringComparison.Ordinal)) &&
                   ComputeSha256(manifestPath) == invalidManifestHash && ComputeSha256(mapPath) == mapHash &&
                   ComputeSha256(last.MashFilePath) == mashHash,
                "Malformed JSON, mismatched hashes, and invalid carrier indexes must produce diagnostics instead of aborting unrelated encounter discovery or rewriting files.");
        }
    }
}
