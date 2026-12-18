using System.Text.Json.Nodes;

internal static partial class ContractSuite
{
    public static async Task RunModDirectoriesOnlyAsync(string repositoryRoot)
    {
        var root = Path.Combine(repositoryRoot, "artifacts", "mod-directories-" + Guid.NewGuid().ToString("N"));
        RunDlcModeContracts(Path.Combine(root, "dlc-modes"));
        await RunModModeContractsAsync(Path.Combine(root, "mod-modes"));
        var game = Path.Combine(root, "game");
        CreateBaseGameResources(game);
        var mods = Path.Combine(game, "mods");
        var workshop = Path.Combine(root, "workshop");
        var profileDirectory = Path.Combine(root, "profile_0");
        Directory.CreateDirectory(profileDirectory);
        WriteMultiMash(mods, "one/project.xml", "<project><Title>Local One</Title></project>");
        WriteMultiMash(mods, "one/nested/project.xml", "<project><Title>Local One</Title></project>");
        WriteMultiMash(workshop, "123/modfiles.txt", "");
        // A same-title project outside the selected root must not become a
        // second provider, including projects left under the DLC directory.
        WriteMultiMash(game, "dlc/loose-project/project.xml", "<project><Title>Local One</Title></project>");
        WriteMultiMash(root, "external/project.xml", "<project><Title>Local One</Title></project>");
        Directory.CreateDirectory(Path.Combine(game, "dlc", "998_test_dlc"));
        var profile = new SaveProfile("profile_0", profileDirectory, "", "contract", DateTime.UtcNow);
        var document = JsonNode.Parse("""{"base_root":{"inraid":false,"raiddungeon":"none","game_mode":"base","applied_ugcs_1_0":{}}}""")!.AsObject();
        var applied = document["base_root"]!["applied_ugcs_1_0"]!.AsObject();
        ActiveContentSnapshot Resolve(string? workshopRoot, string? localRoot)
        {
            var decoded = Path.Combine(root, "game.decoded.json");
            File.WriteAllText(decoded, document.ToJsonString());
            return ActiveContentResolver.ResolveDecoded(profile, game, workshopRoot, localRoot, root, decoded, ComputeSha256(decoded));
        }

        var vanilla = Resolve(null, null);
        ActiveContentResolver.RequireResolvedSources(vanilla);
        Assert(vanilla.Sources.Count == 1 && vanilla.Resolution!.LocalModDirectory is null,
            "Read-only source resolution must not discover an implicit local root when none is supplied.");
        var savedRoot = document["base_root"]!.AsObject();
        foreach (var malformed in new[] { "null", "[]", "false", "42", "\"dlc\"" })
        {
            savedRoot["dlc"] = JsonNode.Parse(malformed);
            Assert(CaptureSaveFailure(() => Resolve(null, null)).Message == EditorText.Get("ActiveContentResolver_InvalidDlcList") &&
                CaptureSaveFailure(() => ProfileContentConfiguration.GetKey(document)).Message == EditorText.Get("ActiveContentResolver_InvalidDlcList") &&
                CaptureSaveFailure(() => ActiveContentResolver.ValidateSourceBindings(
                    vanilla.Resolution! with { ConfigurationJson = savedRoot.ToJsonString() }, vanilla.Sources)).Message ==
                    EditorText.Get("ActiveContentResolver_InvalidDlcList"),
                "A present non-object DLC list must fail loading, fingerprinting and revalidation.");
        }
        savedRoot["dlc"] = JsonNode.Parse("""{"0":{"name":"arena_mp"},"1":{"name":"test_dlc"},"2":{"name":"TEST_DLC"}}""");
        var duplicateDlc = Resolve(null, null);
        ActiveContentResolver.RequireResolvedSources(duplicateDlc);
        Assert(duplicateDlc.Sources.Count == 2, "Arena is excluded and a repeated DLC is loaded once.");
        foreach (var (package, feature) in new[] { ("580100_crimson_court", "crimson_court"), ("4964110_fires_edge", "fires_edge") })
        {
            var packageRoot = Path.Combine(game, "dlc", package);
            Directory.CreateDirectory(Path.Combine(packageRoot, "shared"));
            savedRoot["dlc"] = new JsonObject { ["0"] = new JsonObject { ["name"] = feature } };
            Assert(ModLoadFailure(Resolve(null, null)).Contains(EditorText.Format("ActiveContentResolver_MissingDlc", feature)),
                "The shared package cannot replace its namesake feature when the entire features directory is missing.");
            Directory.CreateDirectory(Path.Combine(packageRoot, "features", feature));
            var repaired = Resolve(null, null);
            ActiveContentResolver.RequireResolvedSources(repaired);
            Assert(repaired.Sources.Select(s => s.Kind).SequenceEqual(["base", "dlc-package", "dlc-feature"]),
                "Restoring the selected feature must mount both the package and its feature.");
        }
        Directory.CreateDirectory(Path.Combine(game, "dlc/999_pack/features/installed"));
        savedRoot["dlc"] = JsonNode.Parse("""
            {"0":{"name":"installed"},"1":{"name":"pack"},"2":{"name":"absent"},"3":{"name":12},"4":{"name":"other_arena"}}
            """);
        applied["0"] = ModLoadEntry("123456", "Steam");
        var incomplete = Resolve(workshop, mods);
        var message = ModLoadFailure(incomplete);
        Assert(message.Contains(EditorText.Format("ActiveContentResolver_MissingDlc", "pack")) &&
            message.Contains(EditorText.Format("ActiveContentResolver_MissingDlc", "absent")) &&
            message.Contains(EditorText.Format("ActiveContentResolver_MissingDlc", "other_arena")) &&
            message.Contains(EditorText.Format("ActiveContentResolver_InvalidDlcRecord", "3")) &&
            message.Contains("123456") && !message.Contains(EditorText.Format("ActiveContentResolver_MissingDlc", "installed")),
            "A sibling feature must not satisfy another enabled feature. List all unresolved Mods and DLC together.");
        applied.Clear();
        savedRoot.Remove("dlc");
        savedRoot.Remove("applied_ugcs_1_0");
        var legacy = Resolve(null, null);
        ActiveContentResolver.ValidateSourceBindings(legacy.Resolution, legacy.Sources);
        Assert(legacy.AppliedModCount == 0 && legacy.Sources.Count == 1,
            "A missing Mod list resolves to no enabled Mods on load and recheck.");
        foreach (var malformed in new[] { "null", "[]", "\"bad\"", "7", "false" })
        {
            savedRoot["applied_ugcs_1_0"] = JsonNode.Parse(malformed);
            void RejectList(Action action)
            {
                try { action(); }
                catch (InvalidDataException error) when (error.Message == EditorText.Get("ActiveContentResolver_InvalidModList")) { return; }
                throw new InvalidOperationException("Malformed Mod list treated as no Mods: " + malformed);
            }
            RejectList(() => Resolve(null, null));
            RejectList(() => ProfileContentConfiguration.GetKey(document));
            RejectList(() => ActiveContentResolver.ValidateSourceBindings(
                vanilla.Resolution! with { ConfigurationJson = savedRoot.ToJsonString() }, vanilla.Sources));
        }
        savedRoot["applied_ugcs_1_0"] = applied;
        _ = Resolve(null, null);
        var emptyGame = Path.Combine(root, "empty-game");
        var unusedMods = Path.Combine(emptyGame, "mods");
        var emptyDecodedGame = WriteMultiMash(root, "empty-game.decoded.json", document.ToJsonString());
        ActiveContentSnapshot ResolveUnusedMods() => ActiveContentResolver.ResolveDecoded(profile, emptyGame, null,
            unusedMods, root, emptyDecodedGame, ComputeSha256(emptyDecodedGame));
        WriteMultiMash(emptyGame, "dungeons/crypts/other.crypts.1.mash.darkest", "hall: .chance 1 .types other_A\n");
        WriteMultiMash(emptyGame, "monsters/other/other_A/other_A.info.darkest", "display: .size 1\n");
        Assert(ModLoadFailure(ResolveUnusedMods()).Contains("crypts.dungeon.json"),
            "A DLC or Mod with both content directories is not the base game.");
        WriteMultiMash(emptyGame, "dungeons/crypts/crypts.dungeon.json", "{}");
        Assert(ModLoadFailure(ResolveUnusedMods()).Contains("skeleton_common_A.info.darkest"),
            "The game folder must also have the base monster definitions.");
        CreateBaseGameResources(emptyGame);
        var emptyInstallation = ResolveUnusedMods();
        ActiveContentResolver.RequireResolvedSources(emptyInstallation);
        File.WriteAllText(emptyDecodedGame, """{"base_root":{"dlc":{"0":{"name":"missing_pack"}}}}""");
        Assert(ModLoadFailure(ResolveUnusedMods()).Contains(EditorText.Format("ActiveContentResolver_MissingDlc", "missing_pack")),
            "A missing dlc root must not silently drop all enabled DLC.");
        File.WriteAllText(emptyDecodedGame, document.ToJsonString());
        Assert(!Directory.Exists(unusedMods) && !File.Exists(unusedMods),
            "An unused game-local root need not exist yet; source resolution must not create it.");
        File.WriteAllText(unusedMods, "not a directory");
        var recheck = CaptureSaveFailure(() => ActiveContentResolver.ValidateSourceBindings(
            emptyInstallation.Resolution, emptyInstallation.Sources));
        Assert(recheck is InvalidOperationException && recheck.Message == EditorText.Format("LocalModDirectory_NotDirectory", unusedMods),
            "Independent source checks must validate the local root again even if no local Mod is enabled.");
        Exception? filePathFailure = null;
        try { ResolveUnusedMods(); }
        catch (InvalidOperationException error) { filePathFailure = error; }
        Assert(filePathFailure?.Message == EditorText.Format("LocalModDirectory_NotDirectory", unusedMods) &&
            File.ReadAllText(unusedMods) == "not a directory",
            "A regular file occupying the expected local root must be rejected without altering it.");
        document["base_root"]!["dlc"] = new JsonObject { ["0"] = new JsonObject { ["name"] = "test_dlc" } };
        var dlc = Resolve(null, null);
        ActiveContentResolver.RequireResolvedSources(dlc);
        Assert(dlc.Sources.Any(source => source.Id == "dlc:test_dlc") && dlc.Sources.All(source => source.Kind != "local"),
            "Official DLC resolution must remain independent of local Mod paths.");
        document["base_root"]!.AsObject().Remove("dlc");

        applied["0"] = ModLoadEntry("Local One");
        var unconfiguredLocal = Resolve(null, null);
        var missingLocal = ModLoadFailure(unconfiguredLocal);
        Assert(missingLocal.Contains(EditorText.Format("CatalogLogDiagnostics_UnavailableLocalDirectory", "Local One")),
            "An enabled local Mod requires the selected directory even when game/mods contains it.");
        var local = Resolve(null, mods + Path.DirectorySeparatorChar);
        ActiveContentResolver.RequireResolvedSources(local);
        Assert(local.Sources.Count == 2 && local.Sources.Single(source => source.Kind == "local").Directory == Path.Combine(mods, "one"),
            "Nested projects and same-title copies outside the selected local root must not create ambiguity.");
        ActiveContentResolver.ValidateSourceBindings(local.Resolution, local.Sources);

        applied["1"] = ModLoadEntry("123", "Steam");
        var missingWorkshop = ModLoadFailure(Resolve(null, mods));
        Assert(missingWorkshop.Contains(EditorText.Format("CatalogLogDiagnostics_UnavailableWorkshopDirectory", "123")),
            "A Workshop directory is required only when an enabled Workshop entry needs it.");
        var both = Resolve(workshop, mods);
        ActiveContentResolver.RequireResolvedSources(both);
        Assert(both.Sources.Count == 3, "Configured local and Workshop sources resolve together.");
        applied.Remove("0");
        ActiveContentResolver.RequireResolvedSources(Resolve(workshop, null));
        applied.Clear();

        foreach (var wrongRoot in new[] { Path.Combine(root, "external"), Path.Combine(mods, "one"), Path.Combine(root, "other-game", "mods") })
        {
            Exception? failure = null;
            try { Resolve(null, wrongRoot); }
            catch (InvalidOperationException error) { failure = error; }
            Assert(failure?.Message == EditorText.Format("LocalModDirectory_WrongRoot", mods),
                "External, individual-Mod and other-installation roots must be rejected before scanning.");
        }

        WriteMultiMash(mods, "duplicate/project.xml", "<project><Title>Local One</Title></project>");
        applied["0"] = ModLoadEntry("Local One");
        Assert(ModLoadFailure(Resolve(null, mods)).Contains("Local One"), "Duplicate titles inside the selected root remain unresolved.");
        applied.Clear();

        var codec = DsonSaveCodec.CreateNative();
        var decodedGame = Path.Combine(root, "game.decoded.json");
        File.WriteAllText(decodedGame, document.ToJsonString());
        var binaryGame = Path.Combine(profileDirectory, "persist.game.json");
        await codec.EncodeAsync(decodedGame, binaryGame, null);
        var sourceHash = ComputeSha256(binaryGame);
        var resolved = await ActiveContentResolver.ResolveAsync(profile, game, null, null, codec, Path.Combine(root, "work"));
        ActiveContentResolver.RequireResolvedSources(resolved);
        var maintenance = new ManagedBattleEncounterBridgeService(codec,
            new SaveEditorLocations(root, Path.Combine(root, "work"), Path.Combine(root, "backups")), () => false);
        var missingMaintenanceRoot = await CaptureSaveFailureAsync(() => maintenance.ReconcileAsync(resolved, game, null));
        Assert(missingMaintenanceRoot is InvalidOperationException && missingMaintenanceRoot.Message ==
            EditorText.Get("LocalModDirectory_Required") && ComputeSha256(binaryGame) == sourceHash,
            "Missing required configuration must reject maintenance, never return a successful no-op or change the save.");
        var paddedRoot = $" {mods}{Path.DirectorySeparatorChar} ";
        Assert(!(await maintenance.ReconcileAsync(resolved, game, paddedRoot, inspectOnly: true)).RequiresWrite &&
            !(await maintenance.ReconcileAsync(resolved, game, paddedRoot)).Changed && ComputeSha256(binaryGame) == sourceHash,
            "Inspection and maintenance must accept the same normalized game-local root without unnecessary writes.");
        var wrongMaintenanceRoot = await CaptureSaveFailureAsync(() =>
            maintenance.ReconcileAsync(resolved, game, Path.Combine(root, "external")));
        Assert(wrongMaintenanceRoot is InvalidOperationException &&
            wrongMaintenanceRoot.Message == EditorText.Format("LocalModDirectory_WrongRoot", mods),
            "An earlier successful check must not bypass root validation on the next maintenance call.");

        // Existing real-workflow guards check names and UI preflight. The Bridge
        // suite covers actual installation, activation, rollback and maintenance.
        await RunMissingModLoadOnlyAsync(repositoryRoot);
        await RunSourceBindingInventoryContractsAsync(Path.Combine(root, "inventory-bindings"), codec);
        await RunSourceBindingBattleContractsAsync(Path.Combine(root, "battle-bindings"), codec);
        Console.WriteLine("PASS: Explicit Mod roots, required maintenance configuration, independent DLC and missing-source load preflight.");
        Console.WriteLine("Artifacts: " + root);
    }
}
