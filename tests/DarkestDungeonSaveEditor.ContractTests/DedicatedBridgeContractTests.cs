using System.Xml.Linq;

internal static partial class ContractSuite
{
    public static async Task RunManagedBridgeOnlyAsync(string repositoryRoot)
    {
        var root = Path.Combine(repositoryRoot, "artifacts", "managed-bridge-contracts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var codec = DsonSaveCodec.CreateNative();
        await RunBridgeTitleContractsAsync(root, codec);
        await RunForeignBridgeContractsAsync(root, codec);
        await RunDedicatedBridgeContractsAsync(root, codec, repositoryRoot);
        await RunBridgeClassificationContractsAsync(root, codec);
        await RunEncounterMaintenanceContractsAsync(root, codec);
        VerifyEditorLocalizationResources(repositoryRoot, root);
        Console.WriteLine($"Artifacts: {root}");
    }

    private static async Task RunBridgeTitleContractsAsync(string runRoot, DsonSaveCodec codec)
    {
        var root = Path.Combine(runRoot, "bridge-title");
        var game = Path.Combine(root, "game");
        var mods = Path.Combine(game, "mods");
        Directory.CreateDirectory(mods);
        WriteMultiMash(game, "dungeons/cove/cove.2.mash.darkest", "hall: .chance 1 .types native\n");
        WriteMultiMash(game, "dungeons/ruins/ruins.2.mash.darkest", "hall: .chance 1 .types valid\n");
        CreateBaseGameResources(game);
        CreateBattleMonsterDefinitions(game, ["native", "valid"]);
        var profile = WriteBattleSafetyProfile(Path.Combine(root, "profile"));
        foreach (var valid in new[]
                 {
                     profile with { ProfileId = new string('p', 64), SteamUserId = "user " + new string('a', 24) },
                     profile with { ProfileId = "profile 7", SteamUserId = new string('1', 32) }
                 })
            Assert(ManagedBattleEncounterBridgeService.GetProjectTitle(valid) ==
                $"DDSE_Managed_Encounter_Bridge({valid.ProfileId} - {valid.SteamUserId})",
                "Valid identifiers, including internal spaces and a 127-byte title, must be preserved verbatim.");
        foreach (var invalid in new[]
                 {
                     profile with { ProfileId = "" }, profile with { SteamUserId = " " },
                     profile with { ProfileId = " profile" }, profile with { SteamUserId = "user\u3000" },
                     profile with { ProfileId = "bad/name" }, profile with { SteamUserId = "bad:name" },
                     profile with { ProfileId = new string('p', 65) }, profile with { SteamUserId = new string('1', 33) }
                 })
            Assert(CaptureSaveFailure(() => ManagedBattleEncounterBridgeService.GetProjectTitle(invalid)) is InvalidOperationException error &&
                error.Message == EditorText.Get("ManagedBattleEncounterBridgeService_011"),
                "An invalid Bridge identifier must be rejected without generating a substitute name.");
        var tooLong = profile with { ProfileId = new string('界', 31), SteamUserId = "1" };
        Assert(CaptureSaveFailure(() => ManagedBattleEncounterBridgeService.GetProjectTitle(tooLong)) is InvalidOperationException lengthError &&
            lengthError.Message == EditorText.Get("ManagedBattleEncounterBridgeService_012"),
            "The complete Bridge title must still fit in fewer than 128 UTF-8 bytes.");
        // An inactive directory left by the retired naming scheme is not an
        // active provider and must not control creation of the current package.
        var oldHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{profile.SteamUserId}/{profile.ProfileId}"))).ToLowerInvariant()[..12];
        var inactivePackage = Path.Combine(mods, $"DDSE_Managed_Encounter_Bridge_{oldHash}");
        Directory.CreateDirectory(inactivePackage);
        var inactiveProject = Path.Combine(inactivePackage, "project.xml");
        File.WriteAllText(inactiveProject,
            $"<project><Title>DDSE Managed Encounter Bridge - {profile.ProfileId}-{oldHash}</Title></project>");
        var inactiveProjectHash = ComputeSha256(inactiveProject);
        var brokenInactive = WriteMultiMash(mods, "unused-broken/project.xml", "<project><Title>");
        var locations = new SaveEditorLocations(root, Path.Combine(root, "workspaces"), Path.Combine(root, "backups"));
        var service = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
        var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profile.ProfileDirectory);
        var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
        Assert(content.Issues.Any(issue => issue.Contains(brokenInactive, StringComparison.OrdinalIgnoreCase)),
            "An unreadable inactive local project must be diagnosed without blocking Bridge installation.");
        var catalog = BattleEncounterCatalog.Load(content, snapshot);
        var encounter = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MashType == 0);
        var beforeBridge = ComputeSha256(Path.Combine(profile.ProfileDirectory, "persist.game.json"));
        foreach (var invalidRoot in new string?[] { null, inactivePackage, Path.Combine(root, "external-mods") })
        {
            Exception? failure = null;
            try { await service.EnsureEncounterAsync(profile, snapshot, content, catalog, encounter, game, null, invalidRoot); }
            catch (InvalidOperationException error) { failure = error; }
            Assert(failure?.Message == (invalidRoot is null ? EditorText.Get("LocalModDirectory_Required") : EditorText.Format("LocalModDirectory_WrongRoot", mods)) &&
                ComputeSha256(Path.Combine(profile.ProfileDirectory, "persist.game.json")) == beforeBridge,
                "Bridge creation must require the game's configured mods root, with no fallback and no save writes on failure.");
        }
        var installed = await service.EnsureEncounterAsync(profile, snapshot, content, catalog, encounter, game, null, mods);
        var projectPath = Path.Combine(installed.PackageDirectory, "project.xml");
        var project = XDocument.Load(projectPath);
        var manifest = JsonNode.Parse(File.ReadAllText(installed.ManifestPath))!;
        var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        var decoded = Path.Combine(root, "decoded-game.json");
        await codec.DecodeAsync(gamePath, decoded);
        var config = JsonNode.Parse(File.ReadAllText(decoded))!;
        Assert(installed.ProjectTitle == "DDSE_Managed_Encounter_Bridge(profile - contract-user)" &&
               project.Root!.Element("Title")!.Value == installed.ProjectTitle &&
               manifest["ProjectTitle"]!.GetValue<string>() == installed.ProjectTitle &&
               config["base_root"]!["applied_ugcs_1_0"]!["0"]!["name"]!.GetValue<string>() == installed.ProjectTitle &&
               ManagedBattleEncounterBridgeService.IsManagedBridgeSource(
                   new ActiveContentSource("fixture", installed.ProjectTitle, "local", Path.Combine(root, "missing-package"), 1)),
            "New Bridge display XML, ownership manifest, saved Mod identity and source recognition must all use ASCII parentheses.");
        Assert(ComputeSha256(inactiveProject) == inactiveProjectHash &&
               installed.ActiveContent.Sources.All(source => source.Directory != inactivePackage),
            "An inactive retired-name directory must remain untouched and must not prevent current Bridge creation.");
        foreach (var unsupportedTitle in new[]
                 {
                     "DDSE_Managed_Encounter_Bridge（profile - contract-user）",
                     $"DDSE Managed Encounter Bridge - {profile.ProfileId}-{oldHash}"
                 })
        {
            Assert(!ManagedBattleEncounterBridgeService.IsManagedBridgeSource(
                    new ActiveContentSource("fixture", unsupportedTitle, "local", Path.Combine(root, "missing-package"), 1)),
                "Retired display names alone must not be treated as current managed Bridge aliases.");
        }
        var reused = await service.EnsureEncounterAsync(profile, snapshot, installed.ActiveContent,
            installed.Catalog, installed.Catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MashType == 0),
            game, null, mods);
        Assert(!reused.EncounterWasAdded && !reused.ProfileConfigurationChanged &&
               reused.MashIndex == installed.MashIndex && reused.PackageDirectory == installed.PackageDirectory,
            "A current Bridge must be reused without duplicating its row or saved Mod entry.");
        var inactiveHash = ComputeSha256(brokenInactive);
        var verified = await service.ReconcileAsync(installed.ActiveContent, game, mods);
        Assert(!verified.Changed && !verified.Deferred && ComputeSha256(brokenInactive) == inactiveHash,
            "An unrelated malformed local project must not block maintenance or be edited.");
        File.WriteAllText(brokenInactive, "<project><Title>Unused</Title></project>");

        // These markers belonged to test fixtures. A local Mod using them still changes the active sources.
        const string probeTitle = "DDSE Encounter Bridge - Fixture";
        var probe = Path.Combine(mods, "probe");
        WriteMultiMash(probe, "project.xml", $"<project><Title>{probeTitle}</Title></project>");
        WriteMultiMash(probe, "ddse-encounter-bridge.json", "{}");
        WriteMultiMash(probe, "ddse-encounter-bridge-probe.json", "{}");
        WriteFixtureManifest(probe);
        var withProbe = config.DeepClone();
        withProbe["base_root"]!["applied_ugcs_1_0"]!["1"] =
            new JsonObject { ["name"] = probeTitle, ["source"] = "mod_local_source" };
        File.WriteAllText(gamePath, withProbe.ToJsonString());
        var active = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
        var refreshed = await service.ReconcileAsync(active, game, mods);
        var updated = JsonSupport.ReadObject(installed.ManifestPath);
        Assert(refreshed.Changed && active.Sources.Any(source => source.DisplayName == probeTitle) &&
               updated["Tables"]![0]!["ContentFingerprint"]!.GetValue<string>() !=
               manifest["Tables"]![0]!["ContentFingerprint"]!.GetValue<string>(),
            "Test package titles and files must not exclude an ordinary Mod from managed Bridge fingerprints.");

        // Switching Mods can trigger metadata writes even when this profile's Bridge is disabled.
        WriteFixtureManifest(Path.GetDirectoryName(brokenInactive)!);
        var disabled = config.DeepClone();
        disabled["base_root"]!["applied_ugcs_1_0"]!["0"]!["name"] = "Unused";
        File.WriteAllText(gamePath, disabled.ToJsonString());
        File.WriteAllText(projectPath, "<project><Title>");
        var brokenHash = ComputeSha256(projectPath);
        var manifestHash = ComputeSha256(installed.ManifestPath);
        var switched = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
        var blocked = await CaptureSaveFailureAsync(() => service.ReconcileAsync(switched, game, mods));
        Assert(blocked is InvalidDataException && ComputeSha256(projectPath) == brokenHash &&
               ComputeSha256(installed.ManifestPath) == manifestHash,
            "An unreadable project in this profile's disabled Bridge cannot be replaced during maintenance.");

        // Model an existing package with an ASCII folder but the old display/save title.
        const string oldTitle = "DDSE_Managed_Encounter_Bridge（profile - contract-user）";
        project.Root!.Element("Title")!.Value = oldTitle;
        project.Save(projectPath);
        manifest["ProjectTitle"] = oldTitle;
        File.WriteAllText(installed.ManifestPath, manifest.ToJsonString());
        config["base_root"]!["applied_ugcs_1_0"]!["0"]!["name"] = oldTitle;
        File.WriteAllText(gamePath, config.ToJsonString());
        WriteFixtureManifest(installed.PackageDirectory);
        content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
        catalog = BattleEncounterCatalog.Load(content, snapshot);
        encounter = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MashType == 0);
        var before = Directory.EnumerateFiles(installed.PackageDirectory, "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(profile.ProfileDirectory, "*", SearchOption.AllDirectories))
            .ToDictionary(path => path, ComputeSha256);
        var ensureError = await CaptureSaveFailureAsync(() => service.EnsureEncounterAsync(
            profile, snapshot, content, catalog, encounter, game, null, mods));
        var maintenanceError = await CaptureSaveFailureAsync(() => service.ReconcileAsync(content, game, mods));
        var expectedMessage = EditorText.Get("ManagedBattleEncounterBridgeService_032");
        var afterPaths = Directory.EnumerateFiles(installed.PackageDirectory, "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(profile.ProfileDirectory, "*", SearchOption.AllDirectories)).ToHashSet();
        Assert(ensureError is InvalidDataException && ensureError.Message == expectedMessage &&
               maintenanceError is InvalidDataException && maintenanceError.Message == expectedMessage &&
               before.Keys.ToHashSet().SetEquals(afterPaths) && before.All(pair => ComputeSha256(pair.Key) == pair.Value),
            "A mismatched manifest title must use the ordinary identity guard in creation and maintenance without changing any package/save bytes.");
        Console.WriteLine("PASS: current Bridge identity/reuse, inactive directory isolation, retired alias removal and generic identity guards.");
    }

    private static async Task RunForeignBridgeContractsAsync(string runRoot, DsonSaveCodec codec)
    {
        var root = Path.Combine(runRoot, "foreign-bridge");
        var game = Path.Combine(root, "game");
        var mods = Path.Combine(game, "mods");
        Directory.CreateDirectory(mods);
        const string relativePath = "dungeons/cove/cove.2.mash.darkest";
        WriteMultiMash(game, relativePath, "hall: .chance 1 .types native\nroom: .chance 1 .types native\n");
        WriteMultiMash(game, "dungeons/ruins/ruins.2.mash.darkest", "hall: .chance 1 .types valid\n");
        CreateBaseGameResources(game);
        CreateBattleMonsterDefinitions(game, ["native", "valid"]);
        var locations = new SaveEditorLocations(root, Path.Combine(root, "workspaces"), Path.Combine(root, "backups"));
        var service = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
        var owner = WriteBattleSafetyProfile(Path.Combine(root, "profile_other")) with { SteamUserId = "other-user" };
        var ownerSnapshot = await new BattleMapSnapshotReader(codec).LoadAsync(owner.ProfileDirectory);
        var ownerContent = await ActiveContentResolver.ResolveAsync(owner, game, null, mods, codec, locations.WorkspaceDirectory);
        var ownerCatalog = BattleEncounterCatalog.Load(ownerContent, ownerSnapshot);
        var foreign = await service.EnsureEncounterAsync(owner, ownerSnapshot, ownerContent, ownerCatalog,
            ownerCatalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MashType == 0), game, null, mods);
        var foreignHashes = Directory.EnumerateFiles(foreign.PackageDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, ComputeSha256);
        var profile = WriteBattleSafetyProfile(Path.Combine(root, "profile_inherited"));
        var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        var configuration = JsonNode.Parse(File.ReadAllText(gamePath))!;
        configuration["base_root"]!["applied_ugcs_1_0"] = new JsonObject
        {
            ["0"] = new JsonObject { ["name"] = foreign.ProjectTitle, ["source"] = "mod_local_source" }
        };
        File.WriteAllText(gamePath, configuration.ToJsonString());
        var mapPath = Path.Combine(profile.ProfileDirectory, "persist.map.json");
        var gameHash = ComputeSha256(gamePath);
        var mapHash = ComputeSha256(mapPath);
        var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profile.ProfileDirectory);
        var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
        var catalog = BattleEncounterCatalog.Load(content, snapshot);
        var source = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MashType == 0);
        var error = await CaptureSaveFailureAsync(() => service.EnsureEncounterAsync(profile, snapshot, content, catalog,
            source, game, null, mods));
        Assert(error is InvalidOperationException && error.Message.Contains("启用的托管 Bridge", StringComparison.Ordinal) &&
               ComputeSha256(gamePath) == gameHash && ComputeSha256(mapPath) == mapHash &&
               foreignHashes.All(pair => ComputeSha256(pair.Key) == pair.Value) &&
               !Directory.Exists(Path.Combine(mods, ManagedBattleEncounterBridgeService.GetPackageDirectoryName(profile))),
            "An enabled current Bridge belonging to another profile must block creation before any package/save writes.");
        Console.WriteLine("PASS: current foreign-profile Bridge rejection before package/save writes.");
    }

    private static async Task RunDedicatedBridgeContractsAsync(string runRoot, DsonSaveCodec codec, string repositoryRoot)
    {
        var root = Path.Combine(runRoot, "dedicated-bridge");
        var game = Path.Combine(root, "game");
        var mods = Path.Combine(game, "mods");
        Directory.CreateDirectory(mods);
        var profile = WriteBattleSafetyProfile(Path.Combine(root, "profile"));
        var nativePath = WriteMultiMash(game, "dungeons/cove/cove.2.mash.darkest",
            "hall: .chance 1 .types native\nroom: .chance 1 .types native\nboss: .chance 1 .types native\n");
        var foreignPath = WriteMultiMash(game, "dungeons/ruins/ruins.2.mash.darkest",
            "hall: .chance 1 .types historical Az_A\nhall: .chance 1 .types valid\n" +
            "room: .chance 1 .types valid\nboss: .chance 1 .types valid\n");
        CreateBaseGameResources(game);
        CreateBattleMonsterDefinitions(game, ["native", "historical", "Az_A", "valid", "mod_added"]);
        var nativeHash = ComputeSha256(nativePath);
        var foreignHash = ComputeSha256(foreignPath);
        var locations = new SaveEditorLocations(root, Path.Combine(root, "workspaces"), Path.Combine(root, "backups"));
        var snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profile.ProfileDirectory);
        var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, codec, locations.WorkspaceDirectory);
        var catalog = BattleEncounterCatalog.Load(content, snapshot);
        var service = new ManagedBattleEncounterBridgeService(codec, locations, () => false);
        var historical = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" && row.MonsterIds[0] == "historical");
        async Task CheckInterruptedPublication(ActiveContentSnapshot active, BattleEncounterCatalogResult choices,
            BattleEncounterDefinition selection, int stopAtFile)
        {
            var package = Path.Combine(mods, ManagedBattleEncounterBridgeService.GetPackageDirectoryName(profile));
            var existed = Directory.Exists(package);
            Dictionary<string, string> PackageFiles() => Directory.Exists(package)
                ? Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories).ToDictionary(file => file, ComputeSha256) : [];
            var packageBefore = PackageFiles();
            var profileBefore = ProfileFilesHash(profile.ProfileDirectory);
            var publishing = 0;
            FileStream? gameReadLock = null;
            var interrupted = new ManagedBattleEncounterBridgeService(codec, locations, () =>
            {
                if (publishing < stopAtFile && Directory.Exists(package) &&
                    Directory.EnumerateFiles(package, "*.ddse-*.tmp", SearchOption.AllDirectories)
                        .Any(path => !path.EndsWith(".displaced.tmp", StringComparison.OrdinalIgnoreCase)))
                    publishing++;
                if (publishing != stopAtFile) return false;
                if (existed) gameReadLock ??= File.OpenRead(Path.Combine(package, "project.xml"));
                return true;
            });
            Exception? error;
            try { error = await CaptureSaveFailureAsync(() => interrupted.EnsureEncounterAsync(profile, snapshot, active, choices, selection, game, null, mods)); }
            finally { gameReadLock?.Dispose(); }
            Assert(error is InvalidOperationException && error.Message == EditorText.Get("ManagedBattleEncounterBridgeService_044") &&
                   publishing == stopAtFile && Directory.Exists(package) == existed &&
                   PackageFiles().OrderBy(p => p.Key).SequenceEqual(packageBefore.OrderBy(p => p.Key)) &&
                   ProfileFilesHash(profile.ProfileDirectory).OrderBy(p => p.Key).SequenceEqual(profileBefore.OrderBy(p => p.Key)),
                "Starting the game between Bridge files must stop publication and restore the complete original installation and saves.");
        }
        await CheckInterruptedPublication(content, catalog, historical, stopAtFile: 2);
        var manifestIsProtected = false;
        service.BeforeGameReplace = _ =>
        {
            var manifestPath = Path.Combine(mods, ManagedBattleEncounterBridgeService.GetPackageDirectoryName(profile),
                ManagedBattleEncounterBridgeService.ManifestFileName);
            try { using var writer = File.Open(manifestPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
            catch (IOException error) when ((error.HResult & 0xffff) == 32) { manifestIsProtected = true; }
        };
        var installed = await service.EnsureEncounterAsync(profile, snapshot, content, catalog, historical, game, null, mods);
        service.BeforeGameReplace = null;
        Assert(manifestIsProtected, "A newly published manifest must deny external writes until save activation is complete.");
        var nextEncounter = installed.Catalog.BridgeEncounters.Single(row =>
            row.OriginDungeonId == "ruins" && row.MashType == 0 && row.MonsterIds.SequenceEqual(["valid"]));
        await CheckInterruptedPublication(installed.ActiveContent, installed.Catalog, nextEncounter, stopAtFile: 1);
        await CheckInterruptedPublication(installed.ActiveContent, installed.Catalog, nextEncounter, stopAtFile: 2);
        var dedicatedPath = installed.MashFilePath;
        Assert(installed.MashIndex == 1 && File.ReadAllLines(dedicatedPath).Length == 1 &&
               installed.ProjectTitle == "DDSE_Managed_Encounter_Bridge(profile - contract-user)" &&
               Path.GetFileName(installed.PackageDirectory) == "DDSE_Managed_Encounter_Bridge(profile - contract-user)" &&
               NativeDirectoryDiscovery.IsDiscovered(mods, Path.Combine(installed.PackageDirectory, "project.xml")) &&
               installed.ActiveContent.Sources.Any(source => source.DisplayName == installed.ProjectTitle &&
                   source.Directory == installed.PackageDirectory),
            "The first dedicated entry must contain only its selected formation at the global tail.");

        Assert(!NativeDirectoryDiscovery.IsDiscovered(mods,
                Path.Combine(mods, "DDSE_Managed_Encounter_Bridge（profile - contract-user）", "project.xml")),
            "The old fullwidth directory must reproduce the native scanner failure.");
        foreach (var id in new[] { "测试存档", "profile_template" })
        {
            var name = ManagedBattleEncounterBridgeService.GetPackageDirectoryName(profile with { ProfileId = id });
            Assert(name.All(char.IsAscii) && NativeDirectoryDiscovery.IsDiscovered(mods, Path.Combine(mods, name, "project.xml")),
                "Non-ASCII or native-hidden profile IDs must still produce a discoverable physical package name.");
        }
        content = installed.ActiveContent;
        // BE_A still registers the native key referenced by the old Az_A slot.
        File.Delete(Path.Combine(game, "monsters", "Az", "Az_A", "Az_A.info.darkest"));
        CreateBattleMonsterDefinitions(game, ["BE_A"]);
        var originalManifest = ComputeSha256(installed.ManifestPath);
        var originalMash = ComputeSha256(dedicatedPath);
        var ambiguous = BattleEncounterCatalog.Load(content, snapshot);
        Assert(!ambiguous.BridgeEncounters.Any(row => row.SourcePath == foreignPath && row.MonsterIds.Contains("historical")),
            "An unresolved spelling with a registered native key must not produce a reduced formation.");
        foreach (var inspect in new[] { true, false })
        {
            var failure = await CaptureSaveFailureAsync(() => service.ReconcileAsync(content, game, mods, inspectOnly: inspect));
            Assert(failure is InvalidOperationException &&
                   failure.Message.StartsWith(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_012"), StringComparison.Ordinal) &&
                   ComputeSha256(installed.ManifestPath) == originalManifest && ComputeSha256(dedicatedPath) == originalMash,
                "An ambiguous native monster key must defer maintenance without removing the installed formation.");
        }
        // With neither class registered, the slot is now provably empty.
        File.Delete(Path.Combine(game, "monsters", "BE", "BE_A", "BE_A.info.darkest"));
        catalog = BattleEncounterCatalog.Load(content, snapshot);
        var stored = catalog.Encounters.Single(row => row.SourcePath == dedicatedPath);
        Assert(stored.MashIndex == 1 && !stored.CanPlaceDirectly && stored.MonsterIds.SequenceEqual(["historical", "Az_A"]) &&
               catalog.BridgeEncounters.Any(row => row.SourcePath == foreignPath && row.MonsterIds.SequenceEqual(["historical"])),
            "Offer the surviving actor from the original source, but never repurpose an installed Bridge entry with a missing member.");

        foreach (var mashType in new[] { 0, 1, 2 })
        {
            var source = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" &&
                row.MashType == mashType && row.MonsterIds.SequenceEqual(["valid"]));
            installed = await service.EnsureEncounterAsync(profile, snapshot, content, catalog, source, game, null, mods);
            Assert(installed.MashFilePath == dedicatedPath && installed.MashIndex == (mashType == 0 ? 2 : 1) &&
                   installed.DirectEncounter.Weight == 0,
                "A missing historical unit must not block a valid new hall, room or boss in the same dedicated file.");
            content = installed.ActiveContent;
            catalog = installed.Catalog;
        }
        var manifest = JsonNode.Parse(File.ReadAllText(installed.ManifestPath))!;
        var previewPath = Path.Combine(installed.PackageDirectory, "preview_icon.png");
        var project = XDocument.Load(Path.Combine(installed.PackageDirectory, "project.xml"));
        Assert(File.Exists(previewPath) && ComputeSha256(previewPath) == ComputeSha256(Path.Combine(repositoryRoot,
                   "src", "DarkestDungeonSaveEditor.App", "Assets", "save-editor-icon.png")) &&
               project.Root!.Element("Title")!.Value == installed.ProjectTitle &&
               project.Root!.Element("PreviewIconFile")!.Value.Replace('/', Path.DirectorySeparatorChar) == previewPath &&
               File.ReadAllLines(Path.Combine(installed.PackageDirectory, "modfiles.txt"))
                   .Contains($"preview_icon.png {new FileInfo(previewPath).Length}"),
            "Generated and refreshed packages must embed the exact application icon, reference its installed path and list its actual size.");
        Assert(manifest["Version"]!.GetValue<int>() == 4 && manifest["Tables"]!.AsArray().Count == 1 &&
               Directory.EnumerateFiles(installed.PackageDirectory, "*.mash.darkest", SearchOption.AllDirectories).Count() == 1 &&
               File.ReadAllLines(dedicatedPath).Length == 4 &&
               catalog.Encounters.Where(row => row.SourcePath == dedicatedPath).All(row => row.Weight == 0) &&
               ComputeSha256(nativePath) == nativeHash && ComputeSha256(foreignPath) == foreignHash,
            "One region/difficulty file must contain only zero-weight Bridge rows, leaving every original source untouched.");
        var valid = catalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" &&
            row.MashType == 0 && row.MonsterIds.SequenceEqual(["valid"]));
        var manifestHash = ComputeSha256(installed.ManifestPath);
        var mashHash = ComputeSha256(dedicatedPath);
        var reused = await service.EnsureEncounterAsync(profile, snapshot, content, catalog, valid, game, null, mods);
        Assert(!reused.EncounterWasAdded && reused.MashIndex == 2 &&
               ComputeSha256(installed.ManifestPath) == manifestHash && ComputeSha256(dedicatedPath) == mashHash,
            "Reusing a valid formation must not duplicate rows or rewrite metadata when another historical entry is unavailable.");
        var mapService = new BattleMapEditService(codec, locations);
        var placement = await mapService.PreparePlaceBattleAsync(profile, snapshot, "coAB", "tile1", reused.DirectEncounter);
        await mapService.CommitAsync(placement);
        snapshot = await new BattleMapSnapshotReader(codec).LoadAsync(profile.ProfileDirectory);
        content = reused.ActiveContent;
        catalog = reused.Catalog;
        var mapPath = Path.Combine(profile.ProfileDirectory, "persist.map.json");
        var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        var mapHash = ComputeSha256(mapPath);
        var gameHash = ComputeSha256(gamePath);

        // Even a shadowed lower-priority provider can reserve the dedicated path's slot.
        var collision = WriteMultiMash(game, BattleEncounterCatalog.DedicatedMashPath("cove", 2),
            "hall: .chance 1 .types native\n");
        var collidedCatalog = BattleEncounterCatalog.Load(content, snapshot);
        var collisionError = await CaptureSaveFailureAsync(() => service.EnsureEncounterAsync(profile, snapshot,
            content, collidedCatalog, collidedCatalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" &&
                row.MashType == 0 && row.MonsterIds.SequenceEqual(["valid"])), game, null, mods));
        Assert(collisionError is InvalidOperationException && collisionError.Message.Contains("路径已被其他来源", StringComparison.Ordinal),
            "A shadowed same-path provider must be rejected instead of silently moving the Bridge into an earlier native slot.");
        File.Delete(collision);

        var addedMod = Path.Combine(root, "added-mod");
        WriteMultiMash(addedMod, "dungeons/cove/added.cove.2.mash.darkest", "hall: .chance 1 .types mod_added\n");
        WriteFixtureManifest(addedMod);
        var managedOrder = content.Sources.Single(source => source.Directory == installed.PackageDirectory).LoadOrder;
        var shiftedContent = content with { Sources = [.. content.Sources,
            new ActiveContentSource("local:Added", "Added", "local", addedMod, managedOrder + 1)] };
        var shiftedCatalog = BattleEncounterCatalog.Load(shiftedContent, snapshot);
        var shiftedRow = shiftedCatalog.Encounters.Single(row => row.SourcePath == dedicatedPath && row.MashType == 0 &&
            row.MonsterIds.SequenceEqual(["valid"]));
        var shiftedError = await CaptureSaveFailureAsync(() => service.EnsureEncounterAsync(profile, snapshot,
            shiftedContent, shiftedCatalog, shiftedCatalog.BridgeEncounters.Single(row => row.OriginDungeonId == "ruins" &&
                row.MashType == 0 && row.MonsterIds.SequenceEqual(["valid"])), game, null, mods));
        Assert(shiftedRow.MashIndex == 3 && shiftedError is InvalidOperationException &&
               shiftedError.Message.Contains("已有索引", StringComparison.Ordinal) &&
               snapshot.Areas.Single(area => area.AreaId == "coAB").Tiles.Single(tile => tile.TileId == "tile1").MashIndex == 2,
            "A newly prepended Mod changes the runtime index while the saved tile stays numeric; a stale manifest must block reuse without rewriting that tile.");

        var laterContent = shiftedContent with { Sources = [.. content.Sources,
            new ActiveContentSource("local:Added", "Added", "local", addedMod, managedOrder - 1)] };
        var laterCatalog = BattleEncounterCatalog.Load(laterContent, snapshot);
        var tailError = await CaptureSaveFailureAsync(() =>
        {
            BattleEncounterCatalog.ResolveAppendTarget(laterCatalog, 0, installed.PackageDirectory);
            return Task.CompletedTask;
        });
        Assert(tailError is InvalidOperationException && tailError.Message.Contains("末尾", StringComparison.Ordinal) &&
               ComputeSha256(mapPath) == mapHash && ComputeSha256(gamePath) == gameHash &&
               ComputeSha256(installed.ManifestPath) == manifestHash && ComputeSha256(dedicatedPath) == mashHash,
            "A later provider must prevent an in-place append that would shift its rows; all failed checks must leave save and package bytes unchanged.");

        var otherProfile = WriteBattleSafetyProfile(Path.Combine(root, "other-account", "profile")) with
            { SteamUserId = "another-user" };
        var otherSnapshot = await new BattleMapSnapshotReader(codec).LoadAsync(otherProfile.ProfileDirectory);
        var otherContent = await ActiveContentResolver.ResolveAsync(otherProfile, game, null, mods, codec, locations.WorkspaceDirectory);
        var otherCatalog = BattleEncounterCatalog.Load(otherContent, otherSnapshot);
        var otherSource = otherCatalog.BridgeEncounters.First(row => row.OriginDungeonId == "ruins" &&
            row.MashType == 0 && row.MonsterIds.SequenceEqual(["valid"]));
        var other = await service.EnsureEncounterAsync(otherProfile, otherSnapshot, otherContent, otherCatalog, otherSource, game, null, mods);
        Assert(other.ProjectTitle == "DDSE_Managed_Encounter_Bridge(profile - another-user)" &&
               other.PackageDirectory != installed.PackageDirectory &&
               other.ActiveContent.Sources.All(source => source.Directory != installed.PackageDirectory) &&
               ComputeSha256(installed.ManifestPath) == manifestHash && ComputeSha256(dedicatedPath) == mashHash,
            "Readable names must keep the same profile number in different Steam accounts independently enabled without modifying the other package.");

        manifest["Version"] = 3;
        File.WriteAllText(installed.ManifestPath, manifest.ToJsonString());
        var legacyHash = ComputeSha256(installed.ManifestPath);
        var versionError = await CaptureSaveFailureAsync(() => service.EnsureEncounterAsync(profile, snapshot,
            content, catalog, valid, game, null, mods));
        Assert(versionError is InvalidDataException && versionError.Message == EditorText.Get("ManagedBattleEncounterBridgeService_032") &&
               ComputeSha256(installed.ManifestPath) == legacyHash && ComputeSha256(dedicatedPath) == mashHash &&
               ComputeSha256(gamePath) == gameHash && ComputeSha256(mapPath) == mapHash,
            "An old copied-file manifest requires explicit cleanup and must not be silently mixed with version-4 dedicated files.");
        Console.WriteLine("PASS: dedicated Bridge files, unavailable historical slots, zero weights, collisions, tail guards, Mod index drift and explicit version boundaries.");
    }
}
