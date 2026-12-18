using System.Reflection;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    // Runs inside the existing WPF host; no visible window or live save is used.
    private static async Task VerifyMissingResourceSyncAsync(ContractFixture fixture)
    {
        var root = Path.Combine(fixture.RunRoot, "missing-resource-ui");
        var baseline = Path.Combine(root, "base");
        var mod = Path.Combine(root, "mod");
        WriteMultiMash(baseline, "dungeons/weald/weald.props.darkest", "traps: .chance 1 .types probe_trap\n");
        WriteMultiMash(baseline, "monsters/probe/probe_A/probe_A.info.darkest", "display: .size 1\n");
        WriteMultiMash(baseline, "dungeons/weald/probe.weald.1.mash.darkest", "hall: .chance 1 .types probe_A\n");
        const string propText = """{"props":[{"name":"probe_trap","default_data":{"instance_type":"trap"}}]}""";
        var propFile = WriteMultiMash(mod, "props/probe/trap_definitions.json", propText);
        WriteFixtureManifest(mod);
        var content = QueryContent(root, [new("base", "Base", "base", baseline, 0), new("mod", "Mod", "local", mod, 0)]);
        var profile = content.Profile;
        var map = new BattleMapSnapshot(profile.ProfileDirectory, profile.MapSavePath, profile.RaidSavePath,
            "map-hash", "raid-hash", "weald", 1, 1, null, null, null, null, null, null, null, null, null, false, [], [], [], DateTime.UtcNow);
        var quantities = QuantityItemCatalog.LoadRaid(content,
            JsonNode.Parse("""{"base_root":{"party":{"inventory":{"items":{}}}}}""")!.AsObject());
        var snapshot = new ProfileCatalogSnapshot(content, "fixture", quantities,
            new Dictionary<string, string?> { ["persist.map.json"] = map.MapSha256, ["persist.raid.json"] = map.RaidSha256 }, DateTime.UtcNow);
        var view = new BattleMapView();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Get(string name) => typeof(BattleMapView).GetField(name, flags)!.GetValue(view);
        void Set(string name, object? value) => typeof(BattleMapView).GetField(name, flags)!.SetValue(view, value);
        Set("_profileDirectory", profile.ProfileDirectory);
        Set("_snapshotReader", new BattleMapSnapshotReader(fixture.Codec));
        Set("_currentSnapshot", map);
        Set("_isRaidAvailable", true);
        await view.SynchronizeProfileAsync(snapshot, contentChanged: true, CancellationToken.None);
        var original = (BattleRoomAttachmentCatalogResult)Get("_roomAttachmentCatalog")!;
        Assert(original.GetCandidates(BattleRoomAttachmentKind.Trap, "weald").Single().Id == "probe_trap",
            "The sync control must initially publish the readable Mod prop.");
        var encounters = (BattleEncounterCatalogResult)Get("_encounterCatalog")!;
        var direct = encounters.DirectEncounters.Single();
        var bridge = new ManagedBattleEncounterBridgeResult(root, "probe", "", direct.SourcePath,
            direct.MashType, direct.MashIndex!.Value, direct.MonsterIds, false, false, null, content, encounters, direct);
        var requests = 0;
        void RequestSync(ActiveContentSnapshot current)
        {
            Assert(ReferenceEquals(current, content), "The host needs the verified bridge content.");
            requests++;
        }
        view.ActiveContentChanged += RequestSync;
        foreach (var change in new[] { bridge with { PackageChanged = true }, bridge with { ProfileConfigurationChanged = true } })
        {
            var before = Get("_roomAttachmentCatalog");
            await view.ApplyBridgeResultAsync(change);
            Assert(ReferenceEquals(before, Get("_roomAttachmentCatalog")),
                "A scheduled content sync owns the attachment rebuild after a bridge change.");
            await view.SynchronizeProfileAsync(snapshot, contentChanged: true, CancellationToken.None);
            Assert(Get("_roomAttachmentCatalog") is BattleRoomAttachmentCatalogResult updated &&
                !ReferenceEquals(before, updated) && updated.Guard.Fingerprint == original.Guard.Fingerprint,
                "The shared sync must publish the checked attachment catalog.");
        }
        Set("_roomAttachmentCatalog", null);
        await view.ApplyBridgeResultAsync(bridge);
        Assert(requests == 2 && Get("_roomAttachmentCatalog") is not null,
            "Reusing a bridge without a queued sync must still refresh the local choices.");
        view.ActiveContentChanged -= RequestSync;
        Set("_roomAttachmentCatalog", null);
        await view.ApplyBridgeResultAsync(bridge with { PackageChanged = true });
        Assert(Get("_roomAttachmentCatalog") is not null, "A view without a sync owner must refresh locally.");
        Console.WriteLine("PASS: Bridge package and profile changes defer attachments to one host refresh.");
        File.Delete(propFile);
        await view.SynchronizeProfileAsync(snapshot, contentChanged: true, CancellationToken.None);
        Assert(Get("_roomAttachmentCatalog") is null && ReferenceEquals(view.CurrentSnapshot, map) &&
            ((BattleEncounterCatalogResult)Get("_encounterCatalog")!).DirectEncounters.Count == 1 &&
            ReferenceEquals(Get("_activeContentSnapshot"), content),
            "An unreadable prop must clear stale placement choices without throwing into the shared profile retry loop or removing valid battles/maps.");
        File.WriteAllText(propFile, propText);
        const string brokenTable = "map_sync.string_table.xml";
        WriteMultiMash(baseline, "localization/" + brokenTable, "<root>");
        var diagnostics = new CatalogDiagnosticBatch();
        var rebuilt = await view.PrepareProfileAsync(snapshot, quantities.SaveContext, true, default, new CatalogBuild(), diagnostics);
        Assert(rebuilt is { RebuiltDefinitions: true } && diagnostics.Drain().Any(entry => entry.Message.Contains(brokenTable)),
            "A map reload must contribute its resource warnings to the current synchronization batch.");
        rebuilt!.Publish();
        var quiet = new CatalogDiagnosticBatch();
        var reused = await view.PrepareProfileAsync(snapshot, quantities.SaveContext, false, default, new CatalogBuild(), quiet);
        Assert(reused is { RebuiltDefinitions: false } && quiet.Drain().Count == 0,
            "Reused battle definitions must not replay stale diagnostics during a save-only synchronization.");
        reused!.Publish();
        var restored = (BattleRoomAttachmentCatalogResult)Get("_roomAttachmentCatalog")!;
        Assert(restored.GetCandidates(BattleRoomAttachmentKind.Trap, "weald").Single().Id == "probe_trap",
            "A restored provider must rebuild the unavailable prop catalog.");
        Console.WriteLine("PASS: WPF missing prop providers clear stale choices without blocking shared synchronization; valid map/battles and restoration remain available.");
    }
}
