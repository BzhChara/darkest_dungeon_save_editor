using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static partial class ContractSuite
{
    public static async Task RunMaintenanceOnlyAsync(string repositoryRoot)
    {
        var fixture = BuildContractFixture(repositoryRoot);
        await RunEncounterMaintenanceContractsAsync(fixture.RunRoot, fixture.Codec);
        Console.WriteLine($"Artifacts: {fixture.RunRoot}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    private static void VerifyMaintenanceDiscovery(string root, ActiveContentSnapshot content)
    {
        VerifyMaintenanceMonsterScope(Path.Combine(root, "monster-scope"));
        var directory = Path.Combine(root, "scan-source");
        var source = new ActiveContentSource("probe", "Probe", "base", directory, 0);
        var missing = content with { Sources = [source] };
        var expected = $"probe|base|0|{Path.GetFullPath(directory)}|{source.VirtualPathPrefix}\n" +
            $"Actor discovery content source is missing: {directory}\nEncounter content source is missing: {directory}";
        Assert(BattleEncounterCatalog.CaptureContentFingerprint([source]) ==
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expected))),
            "Internal discovery codes must not change the encounter fingerprint.");
        Assert(new BattleEncounterCatalog.MaintenanceTables(missing).ReadUsableSizes().Count == 0,
            "An absent monster source is evidence of removal.");
        var error = CaptureSaveFailure(() => BattleEncounterCatalog.ReadMaintenanceTable(missing, "cove", 2, 0));
        Assert(error is InvalidOperationException && error.Message.Contains(directory) && !error.Message.Contains("[DDSE:"),
            "An absent encounter source blocks table validation without exposing diagnostic codes.");

        CreateBattleMonsterDefinitions(directory, ["native"]);
        var definition = Directory.EnumerateFiles(directory, "*.info.darkest", SearchOption.AllDirectories).Single();
        using (File.Open(definition, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(CaptureSaveFailure(() => new BattleEncounterCatalog.MaintenanceTables(missing).ReadUsableSizes()) is IOException,
                "Unreadable monster definitions cannot prove removal.");
        var diagnostics = new List<string>();
        var absent = Path.Combine(directory, "removed.info.darkest");
        ContentFileDiscovery.ReportMissing(absent, "Definition", diagnostics);
        var issue = diagnostics.Single();
        Assert(CatalogIssueCode.Code(issue) == CatalogIssueCode.MissingContent &&
            !CatalogLogDiagnostics.Summarize([("test", diagnostics)]).Single().Message.Contains("[DDSE:"),
            "Missing-file classification is independent of the displayed text.");

        WriteMultiMash(directory, "dungeons/cove/cove.2.mash.darkest", "hall: .chance 1 .types native\n");
        WriteFixtureManifest(directory);
        var mod = source with { Kind = "local" };
        var active = content with { Sources = [mod] };
        var path = Path.Combine(directory, "modfiles.txt");
        using var check = CatalogBuild.BeginManifestCheck(out var manifests);
        var fingerprint = BattleEncounterCatalog.CaptureContentFingerprint(active.Sources, manifests);
        var tables = new BattleEncounterCatalog.MaintenanceTables(active);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert(BattleEncounterCatalog.CaptureContentFingerprint(active.Sources, manifests) == fingerprint &&
                tables.ReadUsableSizes().ContainsKey("native") &&
                tables.Read("cove", 2, 0).Single().MonsterIds.SequenceEqual(["native"]),
                "Both the encounter table and the monster checks must reuse the fingerprint's manifest.");
            Assert(CaptureSaveFailure(() => BattleEncounterCatalog.CaptureContentFingerprint(active.Sources)) is InvalidDataException,
                "A separate maintenance guard must reopen the manifest even inside a previous read scope.");
        }
        File.AppendAllText(path, "\n");
        Assert(BattleEncounterCatalog.CaptureContentFingerprint(active.Sources) != fingerprint,
            "A later guard must fingerprint the current raw manifest bytes even when the file list is unchanged.");
    }

    private static void VerifyMaintenanceMonsterScope(string root)
    {
        var game = Path.Combine(root, "game");
        WriteMultiMash(game, "monsters/alpha/alpha_A/alpha_A.info.darkest",
            "display: .size 1\ntag: .id boss\ndisplay: .size 2\n");
        WriteMultiMash(game, "monsters/bravo/bravo_A/bravo_A.info.darkest", "display: .size 4\n");
        var art = WriteMultiMash(game, "monsters/bravo/bravo_A/bravo_A.art.darkest",
            "tag: .id boss\ndisplay: .size 2\n");
        var mash = WriteMultiMash(game, "dungeons/cove/cove.2.mash.darkest", """
            hall: .chance 1 .types alpha_A bravo_A
            room: .chance 1 .types bravo_A
            boss: .chance 1 .types alpha_A
            """);
        var content = QueryContent(root, [new("base", "Base", "base", game, 0)]);
        var catalog = BattleEncounterCatalog.Load(content, EncounterQueryMap(content));
        Assert(catalog.DirectEncounters.Count == 3 && catalog.DirectEncounters.All(row => row.ContainsBossMonster),
            "Both info and art boss tags must survive subsequent size records.");
        var direct = catalog.DirectEncounters.Single(row => row.MashType == 0);
        BattleEncounterCatalog.ValidateDirectEncounter(direct);

        var installed = new BattleEncounterCatalog.MaintenanceTables(content);
        var sizes = installed.ReadUsableSizes();
        Assert(sizes["alpha_A"] == 2 && sizes["bravo_A"] == 2, "The last size in info then art order wins.");
        var staged = new BattleEncounterCatalog.MaintenanceTables(content);
        Assert(installed.Read("cove", 2, 0, authoredOnly: true).Single().MonsterIds.Count == 2,
            "Read the authored hall before selecting other types from the same file.");
        using (File.Open(art, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using (File.Open(mash, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                foreach (var type in new[] { 0, 1, 2 })
                {
                    var rows = installed.Read("cove", 2, type);
                    Assert(rows.Single() is { MashIndex: 0, CanPlaceDirectly: true } row && row.MashType == type &&
                           ReferenceEquals(rows, installed.Read("cove", 2, type)),
                        "One phase must reuse the mash and monster definitions, with separate indexes per type.");
                }
                Assert(CaptureSaveFailure(() => staged.Read("cove", 2, 0, authoredOnly: true)) is InvalidOperationException,
                    "A different phase must read its own mash files.");
            }
            Assert(staged.Read("cove", 2, 0, authoredOnly: true).Count == 1,
                "Authored ordinals do not require runtime monster definitions.");
            Assert(CaptureSaveFailure(() => staged.Read("cove", 2, 0)) is IOException,
                "A separate phase must check its own sources and reject an unreadable definition.");
        }
        File.WriteAllText(art, "display: .size 3\n");
        Assert(staged.Read("cove", 2, 0).Count == 0 && staged.Read("cove", 2, 1).Count == 1,
            "A failed scan must not publish partial sizes. A fresh scan skips only the now-oversized row.");
        Assert(CaptureSaveFailure(() => BattleEncounterCatalog.ValidateDirectEncounter(direct)) is InvalidOperationException,
            "A later placement check must independently reject the changed runtime index.");

        // The native 31-byte actor ID cuts the last UTF-8 character in the boss row.
        var mixed = WriteMultiMash(game, "dungeons/cove/cove.1.mash.darkest",
            "hall: .chance 1 .types alpha_A\nroom: .chance 1 .types bravo_A\nboss: .chance 1 .types " +
            new string('界', 11) + "\n");
        var phase = new BattleEncounterCatalog.MaintenanceTables(content);
        var halls = phase.Read("cove", 1, 0);
        using (File.Open(mixed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert(halls.Single().MashIndex == 0 && ReferenceEquals(halls, phase.Read("cove", 1, 0)) &&
                   phase.Read("cove", 1, 1).Single().MashIndex == 0,
                "A malformed boss must not force valid hall or room rows to reopen the file.");
            Assert(CaptureSaveFailure(() => phase.Read("cove", 1, 2, authoredOnly: true)) is InvalidDataException &&
                   CaptureSaveFailure(() => phase.Read("cove", 1, 2)) is InvalidOperationException,
                "Reusing the table must still block both authored and runtime reads of the malformed type.");
        }
        Console.WriteLine("PASS: Independent placement guards, phase-local monster and mash reads and per-type failures.");
    }

    private static async Task RunEncounterMaintenanceContractsAsync(string runRoot, DsonSaveCodec codec, bool nested = false)
    {
        foreach (var scenario in new[] { "town-only", "standalone-reuse", "standalone-interrupted", "raid-state-deferred", "shared-root", "shared-rollback", "shared-interrupted-package", "shared-interrupted-raid", "shared-interrupted", "town-other-raid", "shared-persistent", "town-persistent", "town-reset-route", "cleanup", "mixed", "binary", "new-raid", "ambiguous-new-raid", "missing-history", "partial-history",
            "unmapped-local", "rollback", "deferred", "direct-only", "unknown", "stats-only", "interrupted", "truncated-marker", "incomplete-marker", "external" })
        {
            var sharedPersistent = scenario.StartsWith("shared-", StringComparison.Ordinal);
            if (!nested && (sharedPersistent || scenario is "town-persistent" or "town-reset-route" or "town-other-raid")) continue;
            if (nested && !sharedPersistent && scenario is not ("cleanup" or "binary" or "rollback" or "interrupted" or "external" or "town-persistent" or "town-reset-route" or "town-other-raid")) continue;
            var root = Path.Combine(runRoot, nested ? "nested-encounter-maintenance" : "encounter-maintenance", scenario);
            var game = Path.Combine(root, "game");
            var mods = Path.Combine(game, "mods");
            Directory.CreateDirectory(mods);
            var standalone = scenario is "standalone-reuse" or "standalone-interrupted";
            var profile = standalone
                ? WriteBattleSafetyProfile(Path.Combine(root, "standalone", "extracted", "saves", "profile_7")) with { SteamUserId = "standalone" }
                : WriteBattleSafetyProfile(Path.Combine(root, "profile"));
            if (nested) profile = MoveRaidToSubdirectory(profile, "plot_crimson_court_1/");
            var seedMapPath = profile.MapSavePath;
            var seedMap = JsonNode.Parse(File.ReadAllText(seedMapPath))!;
            seedMap["base_root"]!["map"]!["final_room_id"] = 250;
            File.WriteAllText(seedMapPath, seedMap.ToJsonString());
            var raidPath = profile.RaidSavePath;
            var raid = JsonNode.Parse(File.ReadAllText(raidPath))!;
            raid["base_root"]!["start_elapsed_time"] = 100;
            raid["base_root"]!["raid_instance"]!["id"] = "generated_1";
            File.WriteAllText(raidPath, raid.ToJsonString());
            var nativeMash = WriteMultiMash(game, "dungeons/cove/cove.2.mash.darkest",
                "hall: .chance 1 .types native\nroom: .chance 1 .types native\nboss: .chance 1 .types native\n");
            WriteMultiMash(game, "dungeons/ruins/ruins.2.mash.darkest", "hall: .chance 1 .types lost\nhall: .chance 1 .types valid\n");
            CreateBaseGameResources(game);
            CreateBattleMonsterDefinitions(game, ["native", "valid", "added"]);
            var localProject = Path.Combine(mods, "monster-provider", "project.xml");
            if (scenario == "unmapped-local")
            {
                CreateBattleMonsterDefinitions(Path.GetDirectoryName(localProject)!, ["lost"]);
                File.WriteAllText(localProject, "<project><Title>Monster Provider</Title></project>");
                WriteFixtureManifest(Path.GetDirectoryName(localProject)!);
                var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
                var configuration = JsonNode.Parse(File.ReadAllText(gamePath))!;
                configuration["base_root"]!["applied_ugcs_1_0"] = new JsonObject
                {
                    ["0"] = new JsonObject { ["name"] = "Monster Provider", ["source"] = "mod_local_source" }
                };
                File.WriteAllText(gamePath, configuration.ToJsonString());
            }
            else CreateBattleMonsterDefinitions(game, ["lost"]);
            var locations = new SaveEditorLocations(root, Path.Combine(root, "workspaces"), Path.Combine(root, "backups"));
            EditorBattleHistory History() => new(locations, profile, CancellationToken.None);
            var snapshotReader = new BattleMapSnapshotReader(codec);
            var snapshot = await snapshotReader.LoadAsync(profile.ProfileDirectory);
            var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
            if (!nested && scenario == "cleanup") VerifyMaintenanceDiscovery(root, content);
            var running = false;
            var bridge = new ManagedBattleEncounterBridgeService(codec, locations, () => running);
            ManagedBattleEncounterBridgeResult? installed = null;
            if (scenario != "direct-only")
            {
                foreach (var monster in new[] { "lost", "valid" })
                {
                    var catalog = BattleEncounterCatalog.Load(content, snapshot);
                    var source = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MonsterIds.SequenceEqual([monster]));
                    if (scenario == "cleanup" && monster == "lost")
                        await VerifyUnfinishedSaveBlocksAsync(locations, profile, "complete-quest-objectives",
                            () => bridge.EnsureEncounterAsync(profile, snapshot, content, catalog, source, game, null, mods));
                    installed = await bridge.EnsureEncounterAsync(profile, snapshot, content, catalog, source, game, null, mods);
                    content = installed.ActiveContent;
                    if (scenario == "standalone-reuse") break;
                }
                if (scenario == "standalone-reuse")
                {
                    await VerifyOriginalBridgeAsync(installed!, game, mods, codec, locations);
                    continue;
                }
                Assert(installed!.MashIndex == 2, "The valid Bridge row starts at global hall index 2.");
            }
            var mapService = new BattleMapEditService(codec, locations);
            var direct = BattleEncounterCatalog.Load(content, snapshot).DirectEncounters.Single(row => row.MashType == 1 && row.MashIndex == 0);
            FileStream LockMonsterInfo() => File.Open(Directory.EnumerateFiles(Path.Combine(game, "monsters"),
                "valid.info.darkest", SearchOption.AllDirectories).Single(), FileMode.Open, FileAccess.Read, FileShare.None);
            if (scenario == "direct-only")
            {
                using (LockMonsterInfo())
                {
                    Assert(CaptureSaveFailure(() => BattleEncounterCatalog.CaptureContentFingerprint(content.Sources)) is IOException,
                        "The locked file must be a required part of the encounter fingerprint.");
                    foreach (var inspect in new[] { true, false })
                        Assert(await bridge.ReconcileAsync(content, game, mods, inspectOnly: inspect) == EditorBattleMaintenanceResult.Unchanged,
                            "With no Bridge or recorded placement, inspection and maintenance must skip encounter discovery.");
                }
                // File.OpenHandle in .NET 8 rejects FILE_FLAG_BACKUP_SEMANTICS for directories.
                const uint listDirectory = 1, backupSemantics = 0x02000000;
                using (var locked = CreateFileW(Path.Combine(game, "monsters"), listDirectory, FileShare.None,
                           IntPtr.Zero, FileMode.Open, backupSemantics, IntPtr.Zero))
                {
                    if (locked.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    Assert(CaptureSaveFailure(() => BattleEncounterCatalog.Load(content, snapshot)) is IOException &&
                        CaptureSaveFailure(() => BattleEncounterCatalog.ValidateDirectEncounter(direct)) is IOException,
                        "A failed monster scan must block both encounter numbering and validation of a prior selection.");
                }
                BattleEncounterCatalog.ValidateDirectEncounter(direct);
                var originalRaid = File.ReadAllBytes(raidPath);
                var seedMapHash = ComputeSha256(seedMapPath);
                raid["base_root"]!.AsObject().Remove("start_elapsed_time");
                File.WriteAllText(raidPath, raid.ToJsonString());
                try
                {
                    var unidentified = await snapshotReader.LoadAsync(profile.ProfileDirectory);
                    var catalog = BattleEncounterCatalog.Load(content, unidentified);
                    var source = catalog.BridgeEncounters.First(row => row.OriginDungeonId == "ruins");
                    foreach (var attempt in new Func<Task>[]
                    {
                        () => mapService.PreparePlaceBattleAsync(profile, unidentified, "rooB", "tile0", direct),
                        () => mapService.PrepareDeleteContentAsync(profile, unidentified, "coAB", "tile1"),
                        () => bridge.EnsureEncounterAsync(profile, unidentified, content, catalog, source, game, null, mods,
                            placementTarget: new BattleMapPlacementTarget("coAB", "tile1"))
                    })
                    {
                        var failure = await CaptureSaveFailureAsync(attempt);
                        Assert(failure is InvalidOperationException &&
                            failure.Message == EditorText.Get("EditorBattleHistory_MissingRaidIdentity"),
                            "A placement without a raid identity must stop before changing the map or installing a Bridge.");
                    }
                    _ = await mapService.PrepareMovePartyAsync(profile, unidentified, "rooB", "tile0");
                    Assert(!History().HasRecords && ComputeSha256(seedMapPath) == seedMapHash &&
                        !Directory.EnumerateFileSystemEntries(mods).Any(),
                        "An unidentified raid allows party movement without creating placement records or a package.");
                }
                finally { File.WriteAllBytes(raidPath, originalRaid); }
            }
            var localPlacement = await mapService.PreparePlaceBattleAsync(profile, snapshot, "rooB", "tile0", direct);
            if (scenario == "direct-only")
            {
                var failure = await CaptureSaveFailureAsync(() => mapService.CommitAsync(localPlacement with { RaidIdentity = "" }));
                Assert(failure is InvalidOperationException && failure.Message == EditorText.Get("EditorBattleHistory_MissingRaidIdentity")
                    && !History().HasRecords, "A prepared edit with a missing identity must not publish a placement.");
            }
            if (scenario == "cleanup")
                await VerifyUnfinishedSaveBlocksAsync(locations, profile, "complete-quest-objectives",
                    () => mapService.PreparePlaceBattleAsync(profile, snapshot, "rooB", "tile0", direct),
                    () => mapService.CommitAsync(localPlacement), () => bridge.ReconcileAsync(content, game, mods),
                    () => bridge.ReconcileAsync(content, game, mods, inspectOnly: true));
            var localCommit = await mapService.CommitAsync(localPlacement);
            VerifySaveJournal(localCommit.BackupDirectory, "PlaceBattle");
            Assert(History().HasRecords,
                "A successful map placement publishes a complete ownership marker.");
            if (scenario == "direct-only")
            {
                using var locked = LockMonsterInfo();
                Assert(await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods, inspectOnly: true)) is IOException,
                    "The first direct placement must re-enable the encounter fingerprint even without an installed Bridge.");
            }
            snapshot = await snapshotReader.LoadAsync(profile.ProfileDirectory);
            SaveCommitResult? bridgeCommit = null;
            if (installed is not null)
            {
                var placement = await mapService.PreparePlaceBattleAsync(profile, snapshot, "coAB", "tile1", installed.DirectEncounter);
                bridgeCommit = await mapService.CommitAsync(placement);
                snapshot = await snapshotReader.LoadAsync(profile.ProfileDirectory);
            }
            var mapPath = snapshot.MapSavePath;
            // An independently edited attachment must survive removal of the battle.
            var placedMap = JsonNode.Parse(File.ReadAllText(mapPath))!;
            var localTile = placedMap["base_root"]!["map"]!["static_dynamic"]!["areas"]!["rooB"]!["tiles"]!["tile0"]!;
            localTile["content"] = 6;
            localTile["curio_prop"] = 789;
            placedMap["base_root"]!["map"]!["static_dynamic"]!["static_save"]!["base_root"]!["areas"]!["rooB"]!["tiles"]!["tile0"]!["cur"] = 789;
            File.WriteAllText(mapPath, placedMap.ToJsonString());
            if (scenario == "binary")
            {
                var encodedMap = Path.Combine(root, "binary-map.json");
                await codec.EncodeAsync(mapPath, encodedMap, originalBinaryPath: null);
                SetRevision(encodedMap, [0x00, 0x00, 0x4A, 0x72]);
                File.Copy(encodedMap, mapPath, overwrite: true);
            }
            var originalMap = placedMap.DeepClone();
            var beforeMap = ComputeSha256(mapPath);
            var nativeTile = originalMap["base_root"]!["map"]!["static_dynamic"]!["areas"]!["rooC"]!.DeepClone();
            var stable = await bridge.ReconcileAsync(content, game, mods);
            Assert(!stable.Changed && !stable.Deferred, "Placing valid direct/Bridge encounters must not invalidate their own history.");
            if (scenario == "direct-only")
            {
                foreach (var wrong in new[] { Path.Combine(game, "dungeons"), mods })
                {
                    var wrongMods = Path.Combine(wrong, "mods");
                    var misplaced = await ActiveContentResolver.ResolveAsync(profile, wrong, null, wrongMods, codec, locations.WorkspaceDirectory);
                    var expected = EditorText.Format("ActiveContentResolver_InvalidGameRoot", wrong, "dungeons/crypts/crypts.dungeon.json");
                    Assert(ModLoadFailure(misplaced) == expected &&
                        (await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(misplaced, wrong, wrongMods))).Message == expected &&
                        ComputeSha256(mapPath) == beforeMap, "A game subdirectory must never turn a recorded battle into an empty encounter table.");
                }
            }
            if (scenario == "cleanup")
            {
                var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
                var prior = File.ReadAllBytes(gamePath);
                var doc = JsonSupport.ReadObject(gamePath);
                Directory.CreateDirectory(Path.Combine(game, "dlc/580100_crimson_court/shared"));
                doc["base_root"]!["dlc"] = JsonNode.Parse("""{"0":{"name":"crimson_court"}}""");
                JsonSupport.WriteObject(gamePath, doc);
                var missingDlc = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
                var files = Directory.EnumerateFiles(installed!.PackageDirectory, "*", SearchOption.AllDirectories)
                    .ToDictionary(path => path, ComputeSha256);
                foreach (var inspect in new[] { true, false })
                {
                    var error = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(missingDlc, game, mods, inspectOnly: inspect));
                    Assert(error.Message.Contains(EditorText.Format("ActiveContentResolver_MissingDlc", "crimson_court")) &&
                        ComputeSha256(mapPath) == beforeMap && files.All(file => ComputeSha256(file.Key) == file.Value),
                        "An enabled missing DLC must block inspection and maintenance without changing the map or package.");
                }
                File.WriteAllBytes(gamePath, prior);
            }
            if (scenario == "cleanup") VerifyBattleHistoryScope(locations, profile, snapshot, localCommit);
            if (scenario == "unmapped-local")
            {
                var packageHashes = Directory.EnumerateFiles(installed!.PackageDirectory, "*", SearchOption.AllDirectories)
                    .ToDictionary(path => path, ComputeSha256);
                File.WriteAllText(localProject, "<project><Title></Title></project>");
                var unresolvedContent = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
                Assert(unresolvedContent.Issues.Any(issue => CatalogIssueCode.Code(issue) == CatalogIssueCode.MissingLocal),
                    "The real resolver must report the unmapped enabled local Mod despite its files remaining installed.");
                var error = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(unresolvedContent, game, mods));
                Assert(error is InvalidOperationException && error.Message.Contains(EditorText.Get("ActiveContentResolver_UnresolvedSources"), StringComparison.Ordinal) &&
                    ComputeSha256(mapPath) == beforeMap && packageHashes.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    "An unresolved project title must not turn installed monsters into missing formations or clear any placement.");
                File.WriteAllText(localProject, "<project><Title>Monster Provider</Title></project>");
                content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
                Assert(!(await bridge.ReconcileAsync(content, game, mods)).Changed, "Restoring source resolution must preserve all valid battles.");
                continue;
            }
            if (scenario == "stats-only")
            {
                var info = Directory.EnumerateFiles(Path.Combine(game, "monsters"), "valid.info.darkest", SearchOption.AllDirectories).Single();
                File.AppendAllText(info, "\n// stats-only update\nstats: .hp 999\n");
                var result = await bridge.ReconcileAsync(content, game, mods);
                Assert(!result.Changed && ComputeSha256(mapPath) == beforeMap, "Content bytes changing without index/availability changes must preserve placements.");
                continue;
            }
            if (scenario is "new-raid" or "ambiguous-new-raid")
            {
                raid["base_root"]!["start_elapsed_time"] = 200;
                File.WriteAllText(raidPath, raid.ToJsonString());
                if (scenario == "new-raid")
                {
                    // A fresh native encounter must not inherit the prior raid's placement record.
                    placedMap["base_root"]!["map"]!["static_dynamic"]!["areas"]!["coAB"]!["tiles"]!["tile1"]!["mash_index"] = 0;
                    File.WriteAllText(mapPath, placedMap.ToJsonString());
                    beforeMap = ComputeSha256(mapPath);
                }
            }
            (SaveProfile Profile, byte[] Game)? otherRaid = null;
            if (scenario == "town-other-raid" || sharedPersistent)
                otherRaid = await CreateSecondaryRetainedRaidAsync(profile, game, mods, codec, locations, sharedPersistent, scenario != "shared-root");
            File.WriteAllText(nativeMash,
                "hall: .chance 1 .types added\nhall: .chance 1 .types added\nhall: .chance 1 .types native\n" +
                "room: .chance 1 .types added\nroom: .chance 1 .types native\nboss: .chance 1 .types native\n");
            if (scenario == "mixed")
                File.WriteAllText(nativeMash, File.ReadAllText(nativeMash).Replace("room: .chance 1 .types native\n", ""));
            if (installed is not null)
                File.Delete(Directory.EnumerateFiles(Path.Combine(game, "monsters"), "lost.info.darkest", SearchOption.AllDirectories).Single());
            var bridgeBefore = installed is null ? null : Directory.EnumerateFiles(installed.PackageDirectory, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, ComputeSha256);
            if (scenario == "cleanup")
            {
                var manifestPath = BattleRecordPath(locations, profile, localCommit.BackupDirectory);
                var originalRecord = File.ReadAllText(manifestPath);
                var damaged = JsonNode.Parse(originalRecord)!.AsObject();
                damaged.Remove("RaidIdentity");
                File.WriteAllText(manifestPath, damaged.ToJsonString());
                var rejected = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods));
                Assert(rejected is InvalidOperationException && rejected.Message == EditorText.Get("EditorBattleHistory_004") &&
                    ComputeSha256(mapPath) == beforeMap && bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    "A missing placement identity must stop maintenance even with an intact map and raid backup.");
                File.WriteAllText(manifestPath, originalRecord);
                if (nested)
                {
                    damaged["RaidSaveRelativeDirectory"] = "";
                    damaged["TargetPath"] = Path.Combine(profile.ProfileDirectory, "persist.map.json");
                    JsonSupport.WriteObject(Path.Combine(Path.GetDirectoryName(manifestPath)!, "retired-root.json"), damaged);
                    var check = await bridge.ReconcileAsync(content, game, mods, inspectOnly: true);
                    Assert(check.RequiresWrite && ComputeSha256(mapPath) == beforeMap,
                        "An unidentifiable record for an inactive root expedition must not block the active nested map.");
                }
            }
            if (sharedPersistent || scenario is "town-only" or "town-persistent" or "town-reset-route" or "town-other-raid")
            {
                snapshot = await snapshotReader.LoadAsync(profile.ProfileDirectory);
                var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
                var town = new ForceTownSaveService(codec, locations);
                _ = await town.CommitAsync(await town.PrepareAsync(profile, snapshot));
                if (scenario == "town-reset-route")
                {
                    var townGame = JsonNode.Parse(File.ReadAllText(gamePath))!.AsObject();
                    townGame["base_root"]!["raid_save"] = string.Empty;
                    File.WriteAllText(gamePath, townGame.ToJsonString());
                }
                var townContent = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
                if (scenario == "town-only")
                {
                    using var held = File.Open(BattleRecordPath(locations, profile, localCommit.BackupDirectory),
                        FileMode.Open, FileAccess.Read, FileShare.None);
                    // Hold the journal across rollback to leave a real package-only transaction pending.
                    FileStream? heldJournal = null;
                    bridge.AfterMaintenanceReplace = _ =>
                    {
                        var transaction = ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).Single();
                        heldJournal = File.OpenRead(transaction.Path);
                        throw new IOException("injected package write failure");
                    };
                    Exception failure;
                    try { failure = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(townContent, game, mods)); }
                    finally
                    {
                        bridge.AfterMaintenanceReplace = null;
                        heldJournal?.Dispose();
                    }
                    var pending = ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).Single();
                    Assert(failure is InvalidOperationException && failure.Message == EditorText.Format(
                            "SaveTransaction_RestoredPending", EditorBattleHistory.CleanupOperation, pending.Backup, pending.Path) &&
                        bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value) &&
                        (await bridge.ReconcileAsync(townContent, game, mods, inspectOnly: true)).RequiresWrite && File.Exists(pending.Path),
                        "A restored package with a locked journal must identify both paths and remain recoverable without a map.");
                    var packageOnly = await bridge.ReconcileAsync(townContent, game, mods);
                    Assert(packageOnly.RecoveryPerformed && packageOnly.Changed && packageOnly.RemovedCombinations == 1 &&
                        !File.Exists(BattleRecordPath(locations, profile, packageOnly.BackupDirectory!)) &&
                        !ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).Any() &&
                        packageOnly.ClearedBattles == 0 && packageOnly.ReindexedBattles == 0 && ComputeSha256(mapPath) == beforeMap,
                        "In town with no retained maps, maintain the Bridge without reading placement history or touching raid residue.");
                    continue;
                }
                Assert(History().ForMap(snapshot).Count == 2,
                    "Persistent raid placements must remain owned after force-town.");
                var inspection = await bridge.ReconcileAsync(townContent, game, mods, inspectOnly: true);
                Assert(inspection.RequiresWrite && !inspection.Deferred && !inspection.Changed &&
                    ComputeSha256(mapPath) == beforeMap && bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    "Town inspection must detect retained map changes without writing, even after raid_save was reset.");
                foreach (var identity in new string?[] { null, "another-raid-instance", snapshot.RaidIdentity })
                {
                    var journal = Path.Combine(locations.BackupDirectory, profile.SteamUserId, profile.ProfileId, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(journal);
                    File.WriteAllText(Path.Combine(journal, "backup-manifest.json"), System.Text.Json.JsonSerializer.Serialize(new
                    {
                        version = 2, operation = EditorBattleHistory.CleanupOperation, profile.ProfileId, profile.SteamUserId,
                        profile.ProfileDirectory, profile.RaidSaveRelativeDirectory, Invalidated = true, RaidIdentity = identity
                    }));
                    SaveCommitMarker.WriteAtomic(Path.Combine(journal, "commit-result.json"), new SaveCommitResult(profile.ProfileDirectory,
                        gamePath, journal, ComputeSha256(gamePath), ComputeSha256(gamePath), DateTime.UtcNow));
                }
                Assert(History().ForMap(snapshot).Count == 2,
                    "An archived cleanup must not retire any current placement, even for a matching raid.");
                if (otherRaid is { } other) File.WriteAllBytes(gamePath, other.Game);
                var context = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
                var otherPath = otherRaid?.Profile.MapSavePath;
                var otherHash = otherPath is null ? null : ComputeSha256(otherPath);
                var gameHash = ComputeSha256(gamePath);
                var raidHash = ComputeSha256(raidPath);
                if (scenario == "shared-rollback")
                {
                    var published = ProfileCatalogSnapshotReader.CaptureHashes(context.Profile);
                    foreach (var path in new[] { mapPath, raidPath })
                    {
                        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                        var failure = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(context, game, mods));
                        Assert(failure is IOException && ComputeSha256(otherPath!) == otherHash &&
                            bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                            "An unreadable retained map or raid must prevent maintenance of the active map and package.");
                    }
                    Assert(ProfileCatalogSnapshotReader.HashesEqual(published, ProfileCatalogSnapshotReader.CaptureHashes(context.Profile)) &&
                        ComputeSha256(mapPath) == beforeMap, "Failed maintenance must leave the retained expedition unchanged.");
                    var savedRaid = File.ReadAllBytes(raidPath);
                    var busyRaid = JsonSupport.ReadObject(raidPath);
                    busyRaid["base_root"]!["inbattle"] = true;
                    File.WriteAllText(raidPath, busyRaid.ToJsonString());
                    Assert(!ProfileCatalogSnapshotReader.HashesEqual(published, ProfileCatalogSnapshotReader.CaptureHashes(context.Profile)),
                        "A change confined to the retained raid must invalidate the shared synchronization snapshot.");
                    foreach (var inspect in new[] { true, false })
                    {
                        var blocked = await bridge.ReconcileAsync(context, game, mods, inspectOnly: inspect);
                        Assert(blocked.Deferred && !blocked.RequiresWrite && !blocked.Changed &&
                            ComputeSha256(mapPath) == beforeMap && ComputeSha256(otherPath!) == otherHash &&
                            bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                            "A retained combat state prevents partial writes to the active map or the package.");
                    }
                    File.WriteAllBytes(raidPath, savedRaid);
                    var writes = 0;
                    bridge.AfterMaintenanceReplace = _ => { if (++writes == 3) throw new IOException("after both maps"); };
                    var failed = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(context, game, mods));
                    Assert(failed is not null && writes == 3 && ComputeSha256(mapPath) == beforeMap &&
                        ComputeSha256(otherPath!) == otherHash && bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                        "Both maps and the Bridge must roll back together on a package write failure.");
                    bridge.AfterMaintenanceReplace = null;
                }
                var result = await bridge.ReconcileAsync(context, game, mods);
                Assert(result.Changed && !result.Deferred && result.ClearedBattles == 0 &&
                    result.ReindexedBattles == (sharedPersistent ? 3 : 2) && result.RemovedCombinations == 1 &&
                    result.ReindexedCombinations == 1 && ComputeSha256(gamePath) == gameHash && ComputeSha256(raidPath) == raidHash &&
                    File.Exists(Path.Combine(result.BackupDirectory!, Path.GetRelativePath(profile.ProfileDirectory, mapPath))),
                    "Town or another active expedition must update retained maps and the Bridge together without changing the route.");
                var retained = await snapshotReader.LoadPersistentAsync(profile.ProfileDirectory,
                    profile.RaidSaveRelativeDirectory, CancellationToken.None);
                var history = History();
                var rows = history.ForMap(retained);
                Assert(rows.Count == 2 && rows.Any(row => row.MashType == 1 && row.MashIndex == 1) &&
                    rows.Any(row => row.MashType == 0 && row.MashIndex == 3),
                    "The retained raid must still own both the direct and Bridge battles at their corrected indexes.");
                if (sharedPersistent)
                {
                    var active = await snapshotReader.LoadAsync(profile.ProfileDirectory);
                    using var heldManifest = File.Open(Path.Combine(result.BackupDirectory!, "backup-manifest.json"),
                        FileMode.Open, FileAccess.Read, FileShare.None);
                    using var heldMarker = File.Open(Path.Combine(result.BackupDirectory!, "commit-result.json"),
                        FileMode.Open, FileAccess.Read, FileShare.None);
                    Assert(history.ForMap(active).Single() is { MashType: 0, MashIndex: 3 } &&
                        history.ForMap(retained).Count == 2 &&
                        File.Exists(Path.Combine(result.BackupDirectory!, Path.GetRelativePath(profile.ProfileDirectory, otherPath!))),
                        "Both maps must resolve their own placements without rereading the shared maintenance backup.");
                }
                else if (otherPath is not null)
                    Assert(ComputeSha256(otherPath) == otherHash, "An unrelated active expedition must remain unchanged.");
                bridge = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
                Assert(!(await bridge.ReconcileAsync(context, game, mods)).Changed, "Reopening either route must be idempotent.");
                if (scenario == "shared-root")
                {
                    File.Delete(Directory.EnumerateFiles(Path.Combine(game, "monsters"), "valid.info.darkest", SearchOption.AllDirectories).Single());
                    await VerifyIncompleteBattleHistoryAsync(BattleRecordPath(locations, profile, result.BackupDirectory!), mapPath, otherPath!, installed!.PackageDirectory,
                        () => bridge.ReconcileAsync(context, game, mods));
                    var removed = await bridge.ReconcileAsync(context, game, mods);
                    var current = await snapshotReader.LoadAsync(profile.ProfileDirectory);
                    var saved = await snapshotReader.LoadPersistentAsync(profile.ProfileDirectory,
                        profile.RaidSaveRelativeDirectory, CancellationToken.None);
                    history = History();
                    Assert(removed.Changed && !removed.Deferred && removed.RemovedCombinations == 1 &&
                        removed.ClearedBattles == 2 && removed.ReindexedBattles == 0 &&
                        history.ForMap(saved).Single() is { MashType: 1, MashIndex: 1 } &&
                        !history.ForMap(current).Any() &&
                        new[] { current, saved }.All(map => map.Areas.Single(area => area.AreaId == "coAB").Tiles
                            .Single(tile => tile.TileId == "tile1").MashIndex == -1),
                        "An unavailable shared formation is cleared in both maps and leaves the valid room battle owned.");
                }
                if (scenario.StartsWith("shared-interrupted", StringComparison.Ordinal))
                {
                    var pendingBackup = result.BackupDirectory!;
                    var pendingRecord = InterruptMaintenance(locations, profile, pendingBackup);
                    if (scenario is "shared-interrupted-package" or "shared-interrupted-raid")
                    {
                        var changedPath = scenario == "shared-interrupted-package" ? installed!.MashFilePath : raidPath;
                        File.AppendAllText(changedPath, "\n ");
                        var changedHash = ComputeSha256(changedPath);
                        var hashes = (ComputeSha256(mapPath), ComputeSha256(otherPath!));
                        var error = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(context, game, mods));
                        Assert(error is IOException && (ComputeSha256(mapPath), ComputeSha256(otherPath!)) == hashes &&
                            ComputeSha256(changedPath) == changedHash && File.Exists(pendingRecord),
                            "Recovery must reject a changed package or retained raid before restoring any map.");
                        continue;
                    }
                    Assert((await bridge.ReconcileAsync(context, game, mods, inspectOnly: true)).RequiresWrite,
                        "A multi-map recovery can be inspected without changing the transaction.");
                    var resumed = await bridge.ReconcileAsync(context, game, mods);
                    Assert(resumed.Changed && resumed.RecoveryPerformed && !resumed.Deferred && resumed.ReindexedBattles == 3 &&
                        !File.Exists(pendingRecord) && !File.Exists(Path.Combine(pendingBackup, "commit-result.json")) &&
                        !(await bridge.ReconcileAsync(context, game, mods)).Changed,
                        "Recovery restores and retries the entire multi-map transaction once.");
                }
                continue;
            }
            if (scenario is "missing-history" or "partial-history" or "ambiguous-new-raid")
            {
                var bridgeMarker = BattleRecordPath(locations, profile, bridgeCommit!.BackupDirectory);
                var markerBytes = File.ReadAllBytes(bridgeMarker);
                if (scenario == "partial-history") File.Delete(bridgeMarker);
                bridge = new ManagedBattleEncounterBridgeService(codec, scenario == "missing-history"
                    ? locations with { ApplicationDataDirectory = Path.Combine(root, "empty-history") } : locations, () => false);
                var error = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods));
                Assert(error is InvalidOperationException && error.Message.Contains("缺少当前副本的成功放置记录", StringComparison.Ordinal) &&
                    ComputeSha256(mapPath) == beforeMap && bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    "Missing ownership evidence must defer index compaction and preserve all map cells instead of guessing from numeric IDs.");
                if (scenario == "ambiguous-new-raid") continue;
                if (scenario == "partial-history") File.WriteAllBytes(bridgeMarker, markerBytes);
                bridge = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
            }
            if (scenario == "unknown")
            {
                File.AppendAllText(nativeMash, $"hall: .chance 1 .types {new string('界', 11)}\n");
                var error = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods));
                Assert(error is not null && ComputeSha256(mapPath) == beforeMap && bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    "Unparseable index tables must defer without turning uncertainty into deletions.");
                continue;
            }
            if (scenario == "raid-state-deferred")
            {
                var stationaryRaid = File.ReadAllBytes(raidPath);
                var backupCount = Directory.EnumerateFiles(locations.BackupDirectory, "backup-manifest.json", SearchOption.AllDirectories).Count();
                foreach (var state in new[] { "battle", "battle-payload", "wave", "teleport", "camp", "loot", "doorway" })
                {
                    var blockedRaid = JsonNode.Parse(stationaryRaid)!;
                    var blockedRoot = blockedRaid["base_root"]!;
                    if (state == "battle") blockedRoot["inbattle"] = true;
                    if (state == "battle-payload") blockedRoot["battle"] = new JsonObject { ["active"] = true };
                    if (state == "wave") blockedRoot["wave_logic"] = new JsonObject { ["active"] = true };
                    if (state == "teleport") blockedRoot["teleported"] = true;
                    if (state == "camp") blockedRoot["camp"]!["phase"] = 1;
                    if (state == "loot") blockedRoot["loot"]!["queue"]!["pending"] = 1;
                    if (state == "doorway") blockedRoot["in_doorway"]!["area_to"] = 100;
                    File.WriteAllText(raidPath, blockedRaid.ToJsonString());
                    var blockedHash = ComputeSha256(raidPath);
                    foreach (var inspectOnly in new[] { true, false, true })
                    {
                        var blocked = await bridge.ReconcileAsync(content, game, mods, inspectOnly: inspectOnly);
                        Assert(blocked.Deferred && !blocked.RequiresWrite && !blocked.RetryWhenGameExits && !blocked.Changed &&
                            !string.IsNullOrWhiteSpace(blocked.DeferredReason) && ComputeSha256(mapPath) == beforeMap &&
                            ComputeSha256(raidPath) == blockedHash && bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value) &&
                            Directory.EnumerateFiles(locations.BackupDirectory, "backup-manifest.json", SearchOption.AllDirectories).Count() == backupCount,
                            $"Maintenance must defer {state} until the saved raid changes, without requesting writes or creating backups (inspection={inspectOnly}).");
                    }
                }
                File.WriteAllBytes(raidPath, stationaryRaid);
                var ready = await bridge.ReconcileAsync(content, game, mods, inspectOnly: true);
                Assert(ready.RequiresWrite && !ready.Deferred, "Maintenance must resume after the saved raid becomes stationary.");
                Console.WriteLine("PASS: maintenance raid-state deferral is read-only and resumes after battle/camp/loot/transition state changes.");
            }
            if (scenario == "deferred")
            {
                running = true;
                var deferred = await bridge.ReconcileAsync(content, game, mods);
                Assert(deferred.Deferred && deferred.RetryWhenGameExits && !deferred.Changed && ComputeSha256(mapPath) == beforeMap &&
                    bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value), "A running game must defer every save and package write.");
                running = false;
                var inspection = await bridge.ReconcileAsync(content, game, mods, inspectOnly: true);
                Assert(inspection.RequiresWrite && !inspection.Changed && ComputeSha256(mapPath) == beforeMap &&
                    bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    "Read-only maintenance inspection must detect pending work without changing the map or installed Bridge.");
                using (var lockedMap = new FileStream(mapPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var replacementBlocked = false;
                    try { await bridge.ReconcileAsync(content, game, mods, inspectOnly: true); }
                    catch (IOException error) { replacementBlocked = error.Message.Contains("不允许替换", StringComparison.Ordinal); }
                    Assert(replacementBlocked && ComputeSha256(mapPath) == beforeMap &&
                        bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                        "Maintenance inspection must detect a readable map's replacement lock without making any changes.");
                }
            }
            if (scenario == "rollback")
            {
                var calls = 0;
                bridge.AfterMaintenanceReplace = _ => { if (++calls == 2) throw new IOException("injected maintenance failure"); };
                var error = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods));
                Assert(error is not null && calls == 2 && ComputeSha256(mapPath) == beforeMap &&
                    bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value), "Failure after map and package replacement must roll both back.");
                var priorHistory = History().Stamp;
                var originalMash = File.ReadAllBytes(nativeMash);
                bridge.AfterMaintenanceReplace = path =>
                {
                    if (path == mapPath) File.AppendAllText(nativeMash, "\n");
                };
                try
                {
                    var changed = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods));
                    Assert(changed.InnerException is IOException cause &&
                        cause.Message == EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_024") &&
                        History().Stamp == priorHistory && ComputeSha256(mapPath) == beforeMap &&
                        bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value),
                        "The independent source check must roll back both the map and Bridge if a non-Bridge table changes.");
                }
                finally
                {
                    bridge.AfterMaintenanceReplace = null;
                    File.WriteAllBytes(nativeMash, originalMash);
                }
                string? blocked = null;
                bridge.AfterMaintenanceReplace = _ =>
                {
                    if (blocked is not null) return;
                    var transaction = ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).Single();
                    blocked = BattleRecordPath(locations, profile, transaction.Backup);
                    Directory.CreateDirectory(blocked);
                };
                var blockedPublication = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods));
                bridge.AfterMaintenanceReplace = null;
                Assert(blocked is not null && blockedPublication is InvalidOperationException, "The final publication must fail.");
                Directory.Delete(blocked!);
                Assert(History().Stamp == priorHistory && ComputeSha256(mapPath) == beforeMap &&
                    bridgeBefore!.All(pair => ComputeSha256(pair.Key) == pair.Value) &&
                    !ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).Any(),
                    "Publication failure must restore maps and package without retiring history or keeping a completed rollback pending.");
            }
            if (scenario == "direct-only")
            {
                Assert(!Directory.EnumerateFileSystemEntries(mods).Any(), "The direct-only fixture has an empty mods folder.");
                foreach (var inspectOnly in new[] { true, false })
                {
                    var missingRoot = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, null, inspectOnly: inspectOnly));
                    Assert(missingRoot is InvalidOperationException && missingRoot.Message ==
                        EditorText.Get("LocalModDirectory_Required") && ComputeSha256(mapPath) == beforeMap,
                        "An omitted required root must reject direct maintenance instead of silently accepting stale indexes.");
                }
                var inspection = await bridge.ReconcileAsync(content, game, mods, inspectOnly: true);
                Assert(inspection.RequiresWrite && !inspection.Changed && ComputeSha256(mapPath) == beforeMap,
                    "An explicitly selected empty mods folder must still inspect invalid direct encounter bindings.");
            }
            var cleaned = await bridge.ReconcileAsync(content, game, mods);
            Assert(cleaned.Changed && !cleaned.Deferred && cleaned.ClearedBattles == (scenario == "mixed" ? 1 : 0) &&
                cleaned.ReindexedBattles == (scenario == "new-raid" ? 0 : installed is null || scenario == "mixed" ? 1 : 2),
                "Each placement must be rebound independently. Only an unavailable formation is cleared.");
            var decodedAfter = Path.Combine(root, "after-map.json");
            await codec.DecodeAsync(mapPath, decodedAfter);
            var after = JsonNode.Parse(File.ReadAllText(decodedAfter))!;
            if (scenario == "binary") Assert(DsonSaveCodec.IsDson(mapPath) &&
                File.ReadAllBytes(mapPath).AsSpan(4, 4).SequenceEqual(new byte[] { 0x00, 0x00, 0x4A, 0x72 }),
                "Cleanup must roundtrip actual DSON and preserve its revision bytes.");
            var afterAreas = after["base_root"]!["map"]!["static_dynamic"]!["areas"]!;
            Assert(JsonNode.DeepEquals(afterAreas["rooC"], nativeTile), "The native battle stays byte-for-field unchanged even when its numeric meaning changes.");
            if (scenario == "new-raid") Assert(ComputeSha256(mapPath) == beforeMap, "An identical fixed map in a later raid must not inherit editor ownership.");
            else
            {
                if (scenario == "mixed")
                {
                    localTile["content"] = 7;
                    localTile["mash_index"] = -1;
                    localTile["mash_type"] = 7;
                }
                else localTile["mash_index"] = 1;
                if (installed is not null)
                    placedMap["base_root"]!["map"]!["static_dynamic"]!["areas"]!["coAB"]!["tiles"]!["tile1"]!["mash_index"] = 3;
                Assert(JsonNode.DeepEquals(after, placedMap), "Reindexing changes only indexes. Removing a battle preserves its curio and exploration.");
            }
            if (installed is not null)
            {
                var catalog = BattleEncounterCatalog.Load(content, await snapshotReader.LoadAsync(profile.ProfileDirectory));
                var owned = catalog.Encounters.Where(row => row.SourcePath == installed.MashFilePath).ToArray();
                Assert(cleaned.RemovedCombinations == 1 && cleaned.ReindexedCombinations == 1 && owned.Length == 1 &&
                    owned[0].MashIndex == 3 && owned[0].MonsterIds.SequenceEqual(["valid"]) && owned[0].CanPlaceDirectly,
                    "The invalid Bridge row is deleted, while the retained row uses the current native count and compacted Bridge offset.");
                var source = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MonsterIds.SequenceEqual(["valid"]));
                var reused = await bridge.EnsureEncounterAsync(profile, await snapshotReader.LoadAsync(profile.ProfileDirectory), content,
                    catalog, source, game, null, mods);
                Assert(!reused.EncounterWasAdded && reused.MashIndex == 3, "Future placement must reuse the recalculated index without duplicating a formation.");
            }
            Assert(File.Exists(Path.Combine(cleaned.BackupDirectory!, Path.GetRelativePath(profile.ProfileDirectory, profile.MapSavePath))) &&
                File.Exists(Path.Combine(cleaned.BackupDirectory!, "commit-result.json")), "Successful cleanup must retain a complete profile backup and completion record.");
            VerifySaveJournal(cleaned.BackupDirectory!, EditorBattleHistory.CleanupOperation);
            Assert(!(await bridge.ReconcileAsync(content, game, mods)).Changed, "A committed maintenance update must not repeat on the next check.");
            if (scenario is "mixed" or "cleanup")
            {
                // A later Mod order change must use the new successful per-map record.
                File.WriteAllText(nativeMash, "hall: .chance 1 .types added\nroom: .chance 1 .types native\nboss: .chance 1 .types native\n");
                bridge = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
                var second = await bridge.ReconcileAsync(content, game, mods);
                var rebound = await snapshotReader.LoadAsync(profile.ProfileDirectory);
                var stillOwned = History().ForMap(rebound);
                Assert(second.Changed && second.ReindexedBattles == (scenario == "mixed" ? 1 : 2) && second.ClearedBattles == 0 &&
                    stillOwned.Count == second.ReindexedBattles && stillOwned.Any(cell => cell.MashType == 0 && cell.MashIndex == 1) &&
                    !(await bridge.ReconcileAsync(content, game, mods)).Changed,
                    "A second reorder survives a restart, without resurrecting a cleared placement.");
            }
            if (standalone || scenario is "interrupted" or "truncated-marker" or "incomplete-marker" or "external" or "direct-only")
            {
                bridge = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
                if (scenario is "truncated-marker" or "incomplete-marker")
                {
                    var marker = Path.Combine(cleaned.BackupDirectory!, "commit-result.json");
                    File.WriteAllText(marker, scenario == "truncated-marker" ? "{" : "{}");
                    var retry = await bridge.ReconcileAsync(content, game, mods);
                    Assert(!retry.Changed && !retry.RecoveryPerformed && !ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).Any(),
                        "A damaged archived receipt cannot turn a completed write back into a pending one.");
                    continue;
                }
                var interrupted = InterruptMaintenance(locations, profile, cleaned.BackupDirectory!);
                if (standalone)
                {
                    var manifestPath = Path.Combine(cleaned.BackupDirectory!, "backup-manifest.json");
                    var record = JsonSupport.ReadObject(manifestPath);
                    foreach (var file in record["Files"]!.AsArray().Concat(record["ReadOnlyFiles"]!.AsArray()))
                        file!["TargetPath"] = @"\\?\" + file["TargetPath"]!.GetValue<string>();
                    record["ProfileDirectory"] = @"\\?\" + profile.ProfileDirectory;
                    File.WriteAllText(manifestPath, record.ToJsonString());
                    profile = SteamDiscovery.OpenProfile(profile.ProfileDirectory.Replace("standalone", "STANDALONE"));
                    content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
                    Assert((await bridge.ReconcileAsync(content, game, mods, inspectOnly: true)).RequiresWrite,
                        "Recovery must validate the historical map, package and read-only dependencies using the recorded owner.");
                }
                if (scenario == "interrupted")
                {
                    var blocked = await CaptureSaveFailureAsync(() => mapService.CommitAsync(localPlacement));
                    Assert(blocked is InvalidOperationException &&
                        blocked.Message == EditorText.Format("SaveTransaction_PendingMaintenance", cleaned.BackupDirectory!, interrupted),
                        "An unrecovered maintenance journal blocks ordinary map writes before stale preview checks.");
                    var workshop = Directory.CreateDirectory(Path.Combine(root, "workshop")).FullName;
                    var configuration = JsonSupport.ReadObject(content.DecodedGamePath);
                    configuration["base_root"]!["applied_ugcs_1_0"]!["99"] = new JsonObject
                        { ["name"] = "999888777666", ["source"] = "Steam" };
                    var decoded = WriteMultiMash(root, "missing-workshop.json", configuration.ToJsonString());
                    var missing = ActiveContentResolver.ResolveDecoded(profile, game, workshop, mods, root, decoded, ComputeSha256(decoded));
                    var mapHash = ComputeSha256(mapPath);
                    var packageHash = ComputeSha256(installed!.MashFilePath);
                    var pendingPath = Path.Combine(cleaned.BackupDirectory!, "backup-manifest.json");
                    var supported = File.ReadAllText(pendingPath);
                    string RecoveryError(string key) => EditorText.Format("Maintenance_RecoveryFailed",
                        EditorText.Get(key), cleaned.BackupDirectory!, interrupted);
                    foreach (var version in new int?[] { null, 1, 2, 4 })
                    {
                        var invalid = JsonNode.Parse(supported)!.AsObject();
                        if (version is null) invalid.Remove("version");
                        else invalid["version"] = version.Value;
                        File.WriteAllText(pendingPath, invalid.ToJsonString());
                        foreach (var inspectOnly in new[] { true, false })
                        {
                            var rejected = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods, inspectOnly: inspectOnly));
                            Assert(rejected is InvalidDataException &&
                                rejected.Message == RecoveryError("Maintenance_UnsupportedVersion") &&
                                File.Exists(interrupted) &&
                                ComputeSha256(mapPath) == mapHash && ComputeSha256(installed.MashFilePath) == packageHash,
                                "Unknown maintenance journals must never restore files as a supported version.");
                        }
                    }
                    var changedMap = File.ReadAllBytes(mapPath);
                    var savedMap = Path.Combine(cleaned.BackupDirectory!, Path.GetRelativePath(profile.ProfileDirectory, mapPath));
                    foreach (var defect in new[] { "empty", "read-only", "null-entry", "missing-dependencies", "invalid-dependencies", "missing-hash" })
                    {
                        var damaged = JsonNode.Parse(supported)!.AsObject();
                        var files = damaged["Files"]!.AsArray();
                        if (defect is "empty" or "read-only")
                        {
                            files.Clear();
                            damaged["Maps"]!.AsArray().Clear();
                            if (defect == "empty") damaged["ReadOnlyFiles"]!.AsArray().Clear();
                        }
                        else if (defect == "null-entry") files.Add((JsonNode?)null);
                        else if (defect == "missing-dependencies") damaged.Remove("ReadOnlyFiles");
                        else if (defect == "invalid-dependencies") damaged["ReadOnlyFiles"] = new JsonObject();
                        else
                        {
                            // This target was never replaced. Other targets still need recovery.
                            File.Copy(savedMap, mapPath, overwrite: true);
                            files.OfType<JsonObject>().Single(f => JsonSupport.ReadString(f, "TargetPath") == mapPath).Remove("FinalSha256");
                        }
                        var currentMap = ComputeSha256(mapPath);
                        File.WriteAllText(pendingPath, damaged.ToJsonString());
                        foreach (var inspectOnly in new[] { true, false })
                        {
                            var failure = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods, inspectOnly: inspectOnly));
                            Assert(failure is InvalidDataException &&
                                failure.Message == RecoveryError("ManagedBattleEncounterBridgeService_MaintenanceRecovery_006") &&
                                File.Exists(interrupted) &&
                                ComputeSha256(mapPath) == currentMap && ComputeSha256(installed.MashFilePath) == packageHash,
                                $"An invalid recovery entry ({defect}) must block the entire plan and leave it pending.");
                        }
                        if (defect == "missing-hash") File.WriteAllBytes(mapPath, changedMap);
                    }
                    File.WriteAllText(pendingPath, supported);
                    var stale = content with { SourceGameSha256 = new string('0', 64) };
                    foreach (var inspect in new[] { true, false })
                    {
                        var failure = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(stale, game, mods, inspectOnly: inspect));
                        Assert(failure is IOException && failure.Message == RecoveryError("ManagedBattleEncounterBridgeService_Maintenance_006") &&
                            File.Exists(interrupted) &&
                            ComputeSha256(mapPath) == mapHash && ComputeSha256(installed.MashFilePath) == packageHash,
                            "Recovery must reject stale configuration before changing the map or package.");
                    }
                    foreach (var input in new[] { missing, missing with { Issues = [] } })
                    foreach (var inspect in new[] { true, false })
                    {
                        var failure = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(input, game, mods, inspectOnly: inspect));
                        Assert(failure is InvalidOperationException &&
                            failure.Message.Contains(EditorText.Format("ActiveContentResolver_MissingWorkshopMod", "999888777666")) &&
                            File.Exists(interrupted) &&
                            ComputeSha256(mapPath) == mapHash && ComputeSha256(installed.MashFilePath) == packageHash,
                            "A missing Workshop item must block maintenance before it recovers a map or package.");
                    }
                }
                if (scenario == "external")
                {
                    File.AppendAllText(mapPath, "\n ");
                    var externalHash = ComputeSha256(mapPath);
                    var externalError = await CaptureSaveFailureAsync(() => bridge.ReconcileAsync(content, game, mods));
                    Assert(externalError is IOException && ComputeSha256(mapPath) == externalHash &&
                        File.Exists(interrupted),
                        "Interrupted cleanup must never restore a backup over an external map version.");
                }
                else
                {
                    var resumed = await bridge.ReconcileAsync(content, game, mods);
                    SaveEditService.RequireNoUnfinishedTransaction(locations, profile);
                    Assert(resumed.Changed && !File.Exists(interrupted) &&
                        !File.Exists(Path.Combine(cleaned.BackupDirectory!, "commit-result.json")),
                        "An interrupted group with matching before/after hashes must recover on the next service instance and then retry cleanup.");
                    bridge = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
                    Assert(!(await bridge.ReconcileAsync(content, game, mods)).Changed,
                        "A recovered malformed marker must not poison later history reads or cause repeated cleanup.");
                    if (scenario == "standalone-interrupted")
                        Assert(resumed.RecoveryPerformed && resumed.RemovedCombinations == 1 &&
                            resumed.ReindexedCombinations == 1 && File.Exists(installed!.ManifestPath) &&
                            Directory.GetDirectories(mods).Length == 1,
                            "Recovery must resume normal maintenance on the original package without a second install.");
                }
            }
        }
        Console.WriteLine(nested
            ? "PASS: retained-raid maintenance: direct/Bridge cleanup, town and active/retained reindexing, shared tables, DSON, rollback, history, interrupted recovery and external preservation."
            : "PASS: encounter maintenance: direct + Bridge cleanup, native/attachment preservation, history identity and loss, raid isolation, missing/shifted rows, reuse, unresolved local Mods, deferral, rollback, independent receipt and recovery, external preservation, uncertainty and stats-only changes.");
    }

    private static string InterruptMaintenance(SaveEditorLocations locations, SaveProfile profile, string backup)
    {
        // Simulate process exit immediately before the final rename.
        var pending = ProfileBackupPaths.RecordPath(ProfileBackupPaths.Pending(locations, profile, true), backup);
        File.Move(BattleRecordPath(locations, profile, backup), pending);
        return pending;
    }

    private static void VerifyBattleHistoryScope(SaveEditorLocations locations, SaveProfile profile,
        BattleMapSnapshot snapshot, SaveCommitResult placement)
    {
        var isolated = locations with { ApplicationDataDirectory = Path.Combine(locations.ApplicationDataDirectory, "history-scope") };
        EditorBattleHistory Read() => new(isolated, profile, CancellationToken.None);
        var manifest = JsonSupport.ReadObject(BattleRecordPath(locations, profile, placement.BackupDirectory));
        var path = BattleRecordPath(isolated, profile, placement.BackupDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var empty = Read();
        foreach (var operation in new[] { "add-stagecoach-hero", "MoveParty" })
        {
            manifest["operation"] = operation;
            JsonSupport.WriteObject(path, manifest);
            var ignored = Read();
            Assert(!ignored.HasRecords && ignored.Stamp == empty.Stamp,
                "Successful edits unrelated to battle placements must not invalidate maintenance.");
        }
        foreach (var operation in new[] { "DeleteContent", "PlaceContent", "PlaceBattle" })
        {
            manifest["operation"] = operation;
            JsonSupport.WriteObject(path, manifest);
            var history = Read();
            Assert(history.HasRecords && history.Stamp != empty.Stamp &&
                history.ForMap(snapshot).Count == (operation == "PlaceBattle" ? 1 : 0),
                "Only a confirmed battle placement can claim a tile.");
        }
        foreach (var (field, json) in new (string, string?)[]
        {
            ("AreaId", "\" \""), ("TileId", null), ("MashType", null), ("MashType", "3"),
            ("MashIndex", null), ("MashIndex", "-1"), ("MonsterIds", "[]"), ("MonsterIds", "[null]"),
            ("MonsterIds", "[\" \"]"), ("MonsterIds", "[123]"), ("MonsterIds", "[\"a\",\"b\",\"c\",\"d\",\"e\"]")
        })
        {
            var damaged = manifest.DeepClone().AsObject();
            var data = field is "AreaId" or "TileId" ? damaged : damaged["encounter"]!.AsObject();
            if (json is null) data.Remove(field);
            else data[field] = JsonNode.Parse(json);
            JsonSupport.WriteObject(path, damaged);
            Assert(CaptureSaveFailure(() => Read().ForMap(snapshot)) is InvalidDataException,
                $"Invalid placement field {field} ({json}) must not claim a battle.");
        }
        foreach (var file in new[] { "persist.game.json", "persist.estate.json", "other.json" })
        {
            var damaged = manifest.DeepClone().AsObject();
            damaged["TargetPath"] = Path.Combine(profile.ProfileDirectory, file);
            JsonSupport.WriteObject(path, damaged);
            Assert(CaptureSaveFailure(() => Read()) is InvalidDataException, "Only the edited map can be a placement target.");
        }
        manifest["ProfileDirectory"] = Path.Combine(profile.ProfileDirectory, "other");
        JsonSupport.WriteObject(path, manifest);
        Assert(Read().Stamp == empty.Stamp, "A different save directory cannot supply this profile's battle history.");
    }

    private static async Task VerifyIncompleteBattleHistoryAsync(string path, string retainedMap, string activeMap,
        string package, Func<Task> reconcile)
    {
        var original = File.ReadAllBytes(path);
        var hashes = Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories)
            .Append(retainedMap).Append(activeMap).ToDictionary(file => file, ComputeSha256);
        try
        {
            foreach (var field in new[] { "RaidSaveRelativeDirectory", "MashType", "MashIndex", "MonsterIds", "empty-monsters", "wrong-map" })
            {
                var manifest = JsonNode.Parse(original)!;
                var route = manifest["Maps"]!.AsArray().Single(node => node!["RaidSaveRelativeDirectory"]!.GetValue<string>() == "")!.AsObject();
                var cell = route["Placements"]!.AsArray().Single()!.AsObject();
                if (field == "RaidSaveRelativeDirectory") route.Remove(field);
                else if (field == "MonsterIds") cell[field]![0] = null;
                else if (field == "empty-monsters") cell["MonsterIds"] = new JsonArray();
                else if (field == "wrong-map")
                    manifest["TargetPath"] = manifest["TargetPath"]!.GetValue<string>() == retainedMap ? activeMap : retainedMap;
                else cell.Remove(field);
                File.WriteAllText(path, manifest.ToJsonString());
                var failure = await CaptureSaveFailureAsync(reconcile);
                Assert(failure is InvalidDataException && hashes.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    $"Incomplete {field} must not grant battle ownership or allow partial map and package changes.");
            }
        }
        finally { File.WriteAllBytes(path, original); }
    }

    private static async Task VerifyOriginalBridgeAsync(ManagedBattleEncounterBridgeResult previous, string game,
        string mods, DsonSaveCodec codec, SaveEditorLocations locations)
    {
        var original = previous.ActiveContent.Profile;
        string CopyProfile(string ancestor)
        {
            var copy = WriteBattleSafetyProfile(Path.Combine(locations.ApplicationDataDirectory, ancestor, "copied", "saves", original.ProfileId));
            File.Copy(Path.Combine(original.ProfileDirectory, "persist.game.json"),
                Path.Combine(copy.ProfileDirectory, "persist.game.json"), overwrite: true);
            return copy.ProfileDirectory;
        }
        var moved = CopyProfile("different-parent");
        var copied = CopyProfile("standalone");
        var service = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
        Assert(previous.ProjectTitle == "DDSE_Managed_Encounter_Bridge(profile_7 - standalone)",
            "The existing standalone Bridge title must stay unchanged.");
        foreach (var directory in new[] { moved, original.ProfileDirectory.Replace("standalone", "STANDALONE") + "\\", copied })
        {
            var oldFiles = Directory.EnumerateFiles(previous.PackageDirectory, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, ComputeSha256);
            var profile = SteamDiscovery.OpenProfile(directory);
            var target = Path.Combine(mods, ManagedBattleEncounterBridgeService.GetPackageDirectoryName(profile));
            var gamePath = Path.Combine(directory, "persist.game.json");
            var gameHash = ComputeSha256(gamePath);
            var mapHash = ComputeSha256(profile.MapSavePath);
            var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profile.ProfileDirectory);
            var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
            var catalog = BattleEncounterCatalog.Load(content, snapshot);
            var source = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MonsterIds.SequenceEqual(["valid"]));
            if (directory == moved)
            {
                var oldSource = content.Sources.Single(item => item.DisplayName == previous.ProjectTitle);
                var damaged = Path.Combine(locations.ApplicationDataDirectory, "missing-modfiles");
                Directory.CreateDirectory(damaged);
                var incomplete = content with { Sources = [oldSource with { Directory = damaged }] };
                var preparation = new ModManifestPreparationService(locations, () => false,
                    (_, _, _, _) => throw new InvalidOperationException("Unexpected manifest generator call."));
                var failure = await CaptureSaveFailureAsync(() => preparation.EnsureAsync(incomplete, game));
                var direct = catalog.DirectEncounters.Any(row => row.SourcePath == previous.MashFilePath);
                Assert(!direct && failure is InvalidDataException && failure.Message.Contains("modfiles.txt") &&
                    !File.Exists(Path.Combine(damaged, "modfiles.txt")),
                    $"Copied profiles cannot reuse or repair another package. Direct reuse={direct}, preparation={failure.Message}");
                var rejected = await CaptureSaveFailureAsync(() =>
                    service.EnsureEncounterAsync(profile, snapshot, content, catalog, source, game, null, mods));
                Assert(rejected is InvalidOperationException && !Directory.Exists(target) &&
                    ComputeSha256(gamePath) == gameHash && oldFiles.All(pair => ComputeSha256(pair.Key) == pair.Value),
                    "Moving a save to an unrelated parent must not bypass the foreign package guard.");
                continue;
            }
            Assert(target.Equals(previous.PackageDirectory, StringComparison.OrdinalIgnoreCase) &&
                !(await service.ReconcileAsync(content, game, mods, inspectOnly: true)).RequiresWrite &&
                !(await service.ReconcileAsync(content, game, mods)).Changed &&
                catalog.DirectEncounters.Any(row => row.MashIndex == previous.MashIndex && row.HasKnownClassification &&
                    row.MonsterIds.SequenceEqual(["lost"])), "Opening the original Bridge retains its rows and indexes.");
            var result = await service.EnsureEncounterAsync(profile, snapshot, content, catalog, source, game, null, mods);
            Assert(result.EncounterWasAdded == (directory != copied) && !result.ProfileConfigurationChanged &&
                result.ProjectTitle == previous.ProjectTitle && result.MashIndex == 2 &&
                result.MashFilePath.Equals(previous.MashFilePath, StringComparison.OrdinalIgnoreCase) &&
                result.ActiveContent.Sources.Count(item => item.Kind == "local") == 1 &&
                Directory.GetDirectories(mods).Length == 1 && File.ReadAllLines(previous.MashFilePath).Length == 2 &&
                ComputeSha256(gamePath) == gameHash && ComputeSha256(profile.MapSavePath) == mapHash,
                "The original can append in place and a copy with the same ID must reuse the same row without a second package.");
        }
        foreach (var account in new[] { "standalone", "测试standalone" })
        {
            async Task<ManagedBattleEncounterBridgeResult> Activate(string owner, string folder, string? inactiveMash = null)
            {
                var save = WriteBattleSafetyProfile(Path.Combine(locations.ApplicationDataDirectory, owner, folder, "saves", "profile_7"));
                var profile = SteamDiscovery.OpenProfile(save.ProfileDirectory + "\\");
                var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profile.ProfileDirectory);
                var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
                Assert(!content.Sources.Any(item => item.Kind == "local") &&
                    !(await service.ReconcileAsync(content, game, mods)).Changed,
                    "A matching inactive Bridge must remain discoverable and unchanged before activation.");
                if (inactiveMash is not null)
                {
                    var original = File.ReadAllBytes(inactiveMash);
                    try
                    {
                        File.AppendAllText(inactiveMash, "\n");
                        var failure = await CaptureSaveFailureAsync(() => service.ReconcileAsync(content, game, mods));
                        Assert(failure is InvalidDataException,
                            "An unchanged active content fingerprint cannot certify a disabled Bridge's generated table.");
                    }
                    finally { File.WriteAllBytes(inactiveMash, original); }
                }
                var catalog = BattleEncounterCatalog.Load(content, snapshot);
                var source = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MonsterIds.SequenceEqual(["lost"]));
                return await service.EnsureEncounterAsync(profile, snapshot, content, catalog, source, game, null, mods);
            }
            var existing = account == "standalone" ? previous : await Activate(account, "initial");
            var packages = Directory.GetDirectories(mods);
            var reactivated = await Activate(account.ToUpperInvariant(), "inactive", existing.MashFilePath);
            Assert(reactivated.ProfileConfigurationChanged && !reactivated.EncounterWasAdded &&
                reactivated.ProjectTitle == existing.ProjectTitle && reactivated.PackageDirectory == existing.PackageDirectory &&
                reactivated.MashIndex == existing.MashIndex && packages.ToHashSet().SetEquals(Directory.GetDirectories(mods)),
                "Changing directory case must reactivate the original physical package, including encoded folder names.");
        }
        Console.WriteLine("PASS: original standalone Bridge title, in-place append, shared reuse, inactive reactivation and foreign package guard.");
    }

    private static async Task<(SaveProfile Profile, byte[] Game)> CreateSecondaryRetainedRaidAsync(SaveProfile primary,
        string game, string mods, DsonSaveCodec codec, SaveEditorLocations locations, bool shared, bool nested)
    {
        var gamePath = Path.Combine(primary.ProfileDirectory, "persist.game.json");
        var primaryGame = File.ReadAllBytes(gamePath);
        var estate = File.ReadAllBytes(primary.EstateSavePath);
        try
        {
            var other = WriteBattleSafetyProfile(primary.ProfileDirectory);
            if (shared && nested) other = MoveRaidToSubdirectory(other, "second_persistent/");
            var dungeon = shared ? "cove" : "weald";
            if (!shared) WriteMultiMash(game, "dungeons/weald/weald.2.mash.darkest",
                "hall: .chance 1 .types native\nroom: .chance 1 .types native\nboss: .chance 1 .types native\n");
            var otherGame = JsonNode.Parse(primaryGame)!.AsObject();
            otherGame["base_root"]!["raid_save"] = shared && nested ? "second_persistent/" : string.Empty;
            otherGame["base_root"]!["raiddungeon"] = dungeon;
            File.WriteAllText(gamePath, otherGame.ToJsonString());
            var otherRaid = JsonNode.Parse(File.ReadAllText(other.RaidSavePath))!.AsObject();
            otherRaid["base_root"]!["raid_instance"]!["dungeon"] = dungeon;
            otherRaid["base_root"]!["start_elapsed_time"] = 333;
            File.WriteAllText(other.RaidSavePath, otherRaid.ToJsonString());
            if (shared)
            {
                var content = await ActiveContentResolver.ResolveAsync(other, game, null, mods, codec, locations.WorkspaceDirectory);
                var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(other.ProfileDirectory);
                var entry = BattleEncounterCatalog.Load(content, snapshot).DirectEncounters.Single(row =>
                    row.MashType == 0 && row.MonsterIds.SequenceEqual(["valid"]));
                var service = new BattleMapEditService(codec, locations);
                _ = await service.CommitAsync(await service.PreparePlaceBattleAsync(other, snapshot, "coAB", "tile1", entry));
            }
            return (other, File.ReadAllBytes(gamePath));
        }
        finally
        {
            File.WriteAllBytes(gamePath, primaryGame);
            File.WriteAllBytes(primary.EstateSavePath, estate);
        }
    }
}
