using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    public static async Task RunContentSyncOnlyAsync(string repositoryRoot)
    {
        var fixture = BuildContractFixture(repositoryRoot);
        await RunCodecCancellationContractsAsync(fixture.RunRoot);
        await SeedSyncFixtureAsync(fixture);
        await RunSourceBindingInventoryContractsAsync(Path.Combine(fixture.RunRoot, "source-bindings"), fixture.Codec);
        await RunSourceBindingBattleContractsAsync(Path.Combine(fixture.RunRoot, "battle-bindings"), fixture.Codec);
        await RunSourceBindingHeroContractsAsync(fixture);
        await RunProfileSyncContractsAsync(fixture);
        await RunProfileSyncInteractionContractsAsync(fixture);
        Console.WriteLine($"Artifacts: {fixture.RunRoot}");
    }

    private static async Task SeedSyncFixtureAsync(ContractFixture f, bool includeMissingWorkshop = false)
    {
        foreach (var (input, output) in new[] { (f.DecodedSeedPath, f.EstatePath), (f.DecodedGameSeedPath, f.GameSavePath),
            (f.DecodedTownSeedPath, f.TownSavePath), (f.DecodedRosterSeedPath, f.RosterSavePath), (f.DecodedUpgradesSeedPath, f.UpgradesSavePath) })
            await f.Codec.EncodeAsync(input, output, null);
        // The discovery fixture deliberately references an absent Workshop item.
        // Interactive loading now requires all enabled sources to resolve.
        if (!includeMissingWorkshop)
        {
            var game = JsonNode.Parse(File.ReadAllText(f.DecodedGameSeedPath))!.AsObject();
            game["base_root"]!["applied_ugcs_1_0"]!.AsObject().Remove("11");
            await WriteModLoadGameAsync(f, game);
        }
    }

    private static Task RunProfileSyncInteractionContractsAsync(ContractFixture f) =>
        RunWpfContractsAsync(() => VerifyProfileSyncInteractionAsync(f));

    // Exercise the shipped WPF handlers on a Dispatcher. No visible window or real profile is opened.
    private static async Task VerifyProfileSyncInteractionAsync(ContractFixture f)
    {
        await VerifyOperationSyncPolicyAsync(f);
        await VerifyRaidStateMaintenanceSyncAsync(f);
        await VerifyInitialProfileLoadAsync(Path.GetFullPath(Path.Combine(f.RunRoot, "..", "..", "..")));
        var window = new MainWindow();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window);
        void Set(string name, object? value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        object? Call(string name, params object?[] args)
        {
            var method = typeof(MainWindow).GetMethod(name, flags)!;
            return method.Invoke(window, method.GetParameters().Select((parameter, index) =>
                index < args.Length ? args[index] : parameter.DefaultValue).ToArray());
        }
        bool Flag(string name) => (bool)Get(name)!;
        object? MapMaintenance() => typeof(BattleMapView).GetField("_managedEncounterBridgeService", flags)!
            .GetValue(Get("BattleMapPanel"));
        async Task Settled()
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (Flag("_syncInProgress") || Flag("_syncRequested"))
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("WPF sync did not settle: " + Get("_lastSyncError"));
                await Task.Delay(15);
            }
        }
        SemaphoreSlim ReaderGate() => (SemaphoreSlim)typeof(ProfileCatalogSnapshotReader).GetField("_gate", flags)!
            .GetValue(Get("_catalogSnapshotReader"))!;
        var profile = new SaveProfile("sync_ui", f.ProfileRoot, f.EstatePath, "contract", DateTime.UtcNow);
        var content = await ActiveContentResolver.ResolveAsync(profile, f.GameRoot, f.WorkshopRoot,
            f.LocalModDirectory, f.Codec, f.RunRoot);
        var locations = new SaveEditorLocations(f.RunRoot, Path.Combine(f.RunRoot, "ui-work"), Path.Combine(f.RunRoot, "ui-backups"));
        var gate = (SemaphoreSlim?)null;
        try
        {
            await (Task)Call("StartProfileSyncAsync", content, f.Codec, f.GameRoot, f.WorkshopRoot, f.LocalModDirectory, locations)!;
            await Settled();
            var maintenance = Get("_battleMaintenance");
            Assert(maintenance is not null && ReferenceEquals(maintenance, MapMaintenance()),
                "Synchronization and map commands must share the loaded profile's maintenance service.");
            ((DispatcherTimer)Get("_gameProcessPoll")!).Stop();
            Task<SaveProfile> CheckPreview() =>
                (Task<SaveProfile>)Call("GetPreviewProfileAsync", f.ProfileRoot, CancellationToken.None)!;
            Call("SetBusy", true);
            try
            {
                await CheckPreview();
                foreach (var path in new[] { f.GameSavePath, f.EstatePath })
                {
                    var original = File.ReadAllBytes(path);
                    try
                    {
                        File.WriteAllBytes(path, [.. original, 0]);
                        await CheckPreview();
                        throw new InvalidOperationException("A changed save was accepted for preview.");
                    }
                    catch (InvalidOperationException error) when (error.Message == EditorText.Get("MainWindow_State_005"))
                    {
                        Assert(Flag("_syncRequested") && !Flag("_syncReady"), "Stale preview input must queue a sync.");
                    }
                    finally { File.WriteAllBytes(path, original); }
                    Call("SetBusy", false);
                    await Settled();
                    Call("SetBusy", true);
                    await CheckPreview();
                }
            }
            finally { Call("SetBusy", false); }
            var service = new SaveEditService(f.Codec, new(f.RunRoot, Path.Combine(f.RunRoot, "ui-work"), Path.Combine(f.RunRoot, "ui-backups")));
            var prepared = await service.PrepareQuantityItemEditAsync(content.Profile,
                ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Single(item => item.DisplayId == "gold"), 17, content);
            Set("_preparedQuantityItemEdit", prepared);
            ((TextBox)Get("CopiesTextBox")!).Text = "17";
            Set("_preparedQuantityItemEdit", prepared); // Input changes deliberately invalidate a preview.
            Call("UpdateEnabledState");
            var status = ((TextBlock)Get("ProfileSyncStatusTextBlock")!).Text;
            var revision = Get("_editRevision");
            var logs = ((TextBox)Get("StatusTextBox")!).Text;
            for (var i = 0; i < 3; i++)
            {
                gate = ReaderGate();
                await gate.WaitAsync();
                Call("RequestProfileSync", false);
                Call("RequestProfileSync", false); // Coalesced explicit requests must preserve the same snapshot.
                Assert(Flag("_syncInProgress") && Flag("_syncReady") && ((Control)Get("BattleMapPanel")!).IsEnabled &&
                    ((Button)Get("ApplyButton")!).IsEnabled && ReferenceEquals(Get("_preparedQuantityItemEdit"), prepared),
                    "An unchanged explicit reader check must not invalidate a prepared edit.");
                if (i == 1) { Call("SetBusy", true); Call("SetBusy", false); } // An operation finished while the check was waiting.
                gate.Release(); gate = null;
                await Settled();
                Assert(Equals(Get("_editRevision"), revision) && ReferenceEquals(Get("_preparedQuantityItemEdit"), prepared) &&
                    ((TextBlock)Get("ProfileSyncStatusTextBlock")!).Text == status && ((TextBox)Get("StatusTextBox")!).Text == logs,
                    "Unchanged explicit checks must preserve preview, status and log, including a completed concurrent operation.");
            }
            Console.WriteLine("PASS: WPF coalesced explicit reads preserve previews and emit no repeated sync status.");

            // Keep an unrelated file unreadable only after the writer has verified
            // the save. A global third read would fail here.
            var originalEstate = File.ReadAllBytes(f.EstatePath);
            FileStream? unrelated = null;
            string? goldBackup = null;
            try
            {
                await (Task)Call("RunProfileEditAsync", (Func<Task>)(async () =>
                {
                    goldBackup = await (Task<string?>)Call("CommitPreparedEditAsync", service, "local gold refresh")!;
                    Assert(goldBackup is not null, "The isolated gold edit must succeed.");
                    unrelated = File.Open(f.RosterSavePath, FileMode.Open, FileAccess.Read, FileShare.None);
                }))!;
                var appliedGold = ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Single(item => item.DisplayId == "gold");
                Assert(Flag("_syncReady") && Get("_preparedQuantityItemEdit") is null &&
                    appliedGold.CurrentAmount == 17 && appliedGold.IsPresentInSave &&
                    appliedGold.SavedEntryCount == prepared.Preview.ResultingMatchingEntries,
                    "A committed item must refresh without a third profile-wide read.");
            }
            finally { unrelated?.Dispose(); }
            using (File.Open(Path.Combine(goldBackup!, "backup-manifest.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Set("_maintenanceRetryPending", true);
                Call("RequestProfileSync", false);
                await Settled();
                Assert(!Flag("_maintenanceRetryPending") && Flag("_syncReady"),
                    "A town without retained maps must not read an inventory backup to retry battle maintenance.");
            }
            var localItems = Get("_allItems");
            Assert(await (Task<bool>)Call("CheckProfileBeforeOperationAsync", true)! && ReferenceEquals(localItems, Get("_allItems")),
                "The next guarded edit must accept the saved hashes and reuse the updated quantity cache.");
            var second = await service.PrepareQuantityItemEditAsync(content.Profile,
                ((IReadOnlyList<QuantityItemDefinition>)localItems!).Single(item => item.DisplayId == "gold"),
                18, (ActiveContentSnapshot)Get("_activeContentSnapshot")!);
            await (Task)Call("RunProfileEditAsync", (Func<Task>)(async () =>
            {
                Set("_preparedQuantityItemEdit", second);
                var backup = await (Task<string?>)Call("CommitPreparedEditAsync", service, "externally replaced gold")!;
                Assert(backup is not null, "The second isolated gold edit must succeed.");
                File.WriteAllBytes(f.EstatePath, originalEstate); // Another writer won before the local refresh.
            }))!;
            Assert(Flag("_syncReady") && ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!)
                .Single(item => item.DisplayId == "gold").CurrentAmount == prepared.Preview.ExistingAmount &&
                ProfileCatalogSnapshotReader.HashesEqual((IReadOnlyDictionary<string, string?>)Get("_catalogFileHashes")!,
                    ProfileCatalogSnapshotReader.CaptureHashes(content.Profile)),
                "A changed target must force fresh disk synchronization instead of publishing the committed amount.");
            Set("_preparedQuantityItemEdit", prepared); Call("UpdateEnabledState");
            Console.WriteLine("PASS: WPF local refresh avoids unrelated reads, preserves the next check and recovers a changed target.");

            var battleView = (BattleMapView)Get("BattleMapPanel")!;
            Task DeclineCompletion()
            {
                battleView.ProfileEditCancelledBeforeWrite!();
                return Task.CompletedTask;
            }
            var previousCheck = Get("_catalogSyncTask");
            await battleView.RunMapEditAsync(DeclineCompletion);
            Assert(Flag("_syncReady") && ReferenceEquals(previousCheck, Get("_catalogSyncTask")),
                "Clean cancellation must not start a new profile check.");
            await battleView.RunMapEditAsync(() =>
            {
                Call("RequestProfileSync");
                return DeclineCompletion();
            });
            Assert(Flag("_syncReady") && !Flag("_syncRequested") && !ReferenceEquals(previousCheck, Get("_catalogSyncTask")),
                "An independent sync queued during confirmation must still run after cancellation.");

            foreach (var mapOperation in new[] { false, true })
            {
                // Block the reader after the write has ended, including an already
                // running reader check. Controls must not briefly become live.
                gate = ReaderGate();
                await gate.WaitAsync();
                Call("RequestProfileSync", false);
                Func<Task> write = () => Task.CompletedTask;
                var completion = mapOperation
                    ? ((BattleMapView)Get("BattleMapPanel")!).RunMapEditAsync(write)
                    : (Task)Call("RunProfileEditAsync", write)!;
                Assert(!completion.IsCompleted && Flag("_completingProfileEdit") && !Flag("_syncReady") &&
                    !((Control)Get("BattleMapPanel")!).IsEnabled && !((TabControl)Get("CatalogTabs")!).IsEnabled &&
                    !((Button)Get("ApplyButton")!).IsEnabled && !((Button)Get("PreviewButton")!).IsEnabled,
                    "Inventory and map completion must await full sync under an uninterrupted UI lock.");
                gate.Release(); gate = null;
                await completion;
                await Settled();
                Assert(!Flag("_completingProfileEdit") && Flag("_syncReady") && ((TabControl)Get("CatalogTabs")!).IsEnabled &&
                    Get("_preparedQuantityItemEdit") is null,
                    "Successful completion must publish sync before restoring controls and consume the old preview.");
            }
            using (var lockedSave = new FileStream(f.EstatePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await (Task)Call("RunProfileEditAsync", (Func<Task>)(() => Task.CompletedTask))!;
                Assert(!Flag("_completingProfileEdit") && !Flag("_syncReady") &&
                    !((Control)Get("BattleMapPanel")!).IsEnabled && !((Button)Get("PreviewButton")!).IsEnabled &&
                    !((Button)Get("ApplyButton")!).IsEnabled && ((FrameworkElement)Get("PathInputsBorder")!).IsEnabled,
                    "A failed post-write sync must keep editing disabled while allowing reload/recovery.");
            }
            Call("RequestProfileSync", false); await Settled();
            Set("_preparedQuantityItemEdit", prepared); Call("UpdateEnabledState");
            Console.WriteLine("PASS: WPF inventory/map completion awaits sync, consumes previews and recovers after sync failure.");

            Set("_maintenanceRetryPending", false);
            var estateBytes = File.ReadAllBytes(f.EstatePath);
            var estateCopy = Path.Combine(f.RunRoot, "sync-ui-estate.decoded.json");
            await f.Codec.DecodeAsync(f.EstatePath, estateCopy);
            var gold = ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Single(item => item.DisplayId == "gold");
            var estate = QuantityItemSaveEditor.SetAmount(JsonNode.Parse(File.ReadAllText(estateCopy))!.AsObject(), gold, 4321).UpdatedRoot;
            var battleProbe = WriteMultiMash(f.GameRoot, "dungeons/cove/quantity-only-ui.1.mash.darkest",
                "hall: .chance 1 .types sync_quantity_monster\n");
            using (var lockedBattle = File.Open(battleProbe, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                File.WriteAllText(f.EstatePath, estate.ToJsonString());
                Call("RequestProfileSync", false);
                while (Flag("_syncInProgress")) await Task.Delay(15);
                Assert(Flag("_syncReady") && !Flag("_syncRequested") && !Flag("_maintenanceRetryPending") &&
                    ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Single(item => item.DisplayId == "gold").CurrentAmount == 4321,
                    "A quantity-only save change must publish amounts without inspecting unreadable, unrelated battle resources.");
            }
            File.Delete(battleProbe);
            var townBytes = File.ReadAllBytes(f.TownSavePath);
            try
            {
                var wallet = estate["base_root"]!["wallet"]!.AsObject();
                var key = (wallet.Count + 100).ToString();
                wallet[key] = new JsonObject { ["type"] = "gold", ["id"] = "", ["amount"] = false };
                File.WriteAllText(f.EstatePath, estate.ToJsonString());
                var diagnostics = new CatalogDiagnosticBatch();
                Set("_loadingDiagnostics", diagnostics);
                Call("RequestProfileSync", false); await Settled();
                Assert(Flag("_syncReady") && diagnostics.Summarize() is [{ Level: DiagnosticLogLevel.Warning } entry] &&
                       entry.Message.Contains($"$.base_root.wallet.{key}.amount", StringComparison.Ordinal),
                    "A same-scene item reread must report only the new save error, without replaying definition warnings.");
                var sameItems = Get("_allItems");
                diagnostics = new CatalogDiagnosticBatch();
                Set("_loadingDiagnostics", diagnostics);
                File.WriteAllText(f.TownSavePath, File.ReadAllText(f.DecodedTownSeedPath));
                Call("RequestProfileSync", false); await Settled();
                Assert(Flag("_syncReady") && ReferenceEquals(sameItems, Get("_allItems")) && diagnostics.Summarize().Count == 0,
                    "A town-only change must not replay a previous wallet diagnostic.");

                async Task RefreshEstateCommit(bool trinketOnly)
                {
                    var priorHash = ComputeSha256(f.EstatePath);
                    File.WriteAllText(f.EstatePath, estate.ToJsonString() + (trinketOnly ? " " : ""));
                    var commit = new ProfileCatalogCommit(f.ProfileRoot,
                        [new SaveFileCommitResult("persist.estate.json", f.EstatePath, priorHash, ComputeSha256(f.EstatePath))])
                        { TrinketOnly = trinketOnly };
                    Assert(await (Task<bool>)Call("TryRefreshCommitAsync", commit)!, "Expected a local estate refresh.");
                }
                await RefreshEstateCommit(trinketOnly: true);
                Assert(diagnostics.Summarize().Count == 0, "A hash-only trinket update must not replay cached warnings.");
                await RefreshEstateCommit(trinketOnly: false);
                Assert(diagnostics.Summarize() is [{ Level: DiagnosticLogLevel.Warning } local] &&
                       local.Message.Contains($"$.base_root.wallet.{key}.amount", StringComparison.Ordinal),
                    "A local commit that rereads saved amounts must report that read's wallet error.");
            }
            finally
            {
                Set("_loadingDiagnostics", null);
                File.WriteAllBytes(f.TownSavePath, townBytes);
            }
            File.WriteAllBytes(f.EstatePath, estateBytes);
            Call("RequestProfileSync", false); await Settled();
            Assert(!Flag("_maintenanceRetryPending"), "Restoring quantity-only save bytes must also reuse battle state.");
            Set("_preparedQuantityItemEdit", prepared);
            Call("UpdateEnabledState");
            Console.WriteLine("PASS: WPF quantity-only saves refresh amounts without repeated battle maintenance.");

            var pendingMap = Path.Combine(locations.BackupDirectory, profile.SteamUserId, profile.ProfileId, "pending-map-recovery");
            Directory.CreateDirectory(pendingMap);
            const string retained = "pending_retained";
            var retainedMap = Path.Combine(profile.ProfileDirectory, retained, "persist.map.json");
            var retainedRaid = WriteMultiMash(profile.ProfileDirectory, retained + "/persist.raid.json", "{}");
            var raidHash = ComputeSha256(retainedRaid).ToLowerInvariant();
            var originalMap = ProfileSaveFiles.BackupPath(profile.ProfileDirectory, pendingMap, retainedMap);
            File.WriteAllText(originalMap, "{\"base_root\":{\"contract\":\"before\"}}");
            File.WriteAllText(retainedMap, "{\"base_root\":{\"contract\":\"after\"}}");
            Call("RequestProfileSync", false); await Settled();
            var originalMapHash = ComputeSha256(originalMap).ToLowerInvariant();
            var changedMapHash = ComputeSha256(retainedMap).ToLowerInvariant();
            var pendingManifest = Path.Combine(pendingMap, "backup-manifest.json");
            File.WriteAllText(pendingManifest, System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 3, SessionId = "sample", operation = EditorBattleHistory.CleanupOperation, profile.ProfileId, profile.SteamUserId, profile.ProfileDirectory,
                GameSha256 = ComputeSha256(f.GameSavePath).ToLowerInvariant(), RaidSha256 = (string?)null,
                Files = new[] { new { TargetPath = retainedMap, OriginalSha256 = originalMapHash, FinalSha256 = changedMapHash } },
                Maps = new[] { new { RaidSaveRelativeDirectory = retained, RaidIdentity = "retained",
                    RaidSha256 = raidHash, Placements = Array.Empty<object>() } },
                ReadOnlyFiles = new[] { new { TargetPath = retainedRaid, Sha256 = raidHash } }
            }));
            var mapRecord = BeginTestMaintenance(locations, profile, pendingMap);
            Set("_maintenanceRetryPending", true);
            Set("_preparedQuantityItemEdit", prepared);
            Call("UpdateEnabledState");
            revision = Get("_editRevision");
            // Retry the same nonempty transaction when the manifest cannot be read
            // and when the map can be read but cannot be replaced.
            foreach (var (path, sharing) in new[] { (pendingManifest, FileShare.None), (retainedMap, FileShare.Read) })
            {
                using var held = new FileStream(path, FileMode.Open, FileAccess.Read, sharing);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    Call("RequestProfileSync", false); await Settled();
                    var message = (string)Get("_lastMaintenanceMessage")!;
                    Assert(Flag("_maintenanceRetryPending") && Flag("_syncReady") && ((Button)Get("ApplyButton")!).IsEnabled &&
                        message.Contains(pendingMap, StringComparison.Ordinal) && message.Contains(mapRecord, StringComparison.Ordinal) &&
                        Equals(Get("_editRevision"), revision) && ReferenceEquals(Get("_preparedQuantityItemEdit"), prepared) &&
                        ComputeSha256(retainedMap).ToLowerInvariant() == changedMapHash &&
                        File.Exists(mapRecord),
                        $"A lock on {path} must retain the pending recovery and the unchanged preview across retries.");
                }
            }
            // A reader that explicitly allows replacement need not be closed for recovery.
            using (var sharedMap = new FileStream(retainedMap, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Call("RequestProfileSync", false); await Settled();
                Assert(!Flag("_maintenanceRetryPending") && Flag("_syncReady") &&
                    ComputeSha256(retainedMap).ToLowerInvariant() == originalMapHash &&
                    !File.Exists(mapRecord),
                    "A nonempty recovery plan must resume when replacement is allowed, including while a permissive reader is open.");
            }
            File.Delete(retainedMap);
            File.Delete(retainedRaid);
            Call("RequestProfileSync", false); await Settled();
            Console.WriteLine("PASS: WPF locked manifests and map targets preserve previews until a nonempty recovery can finish.");

            gate = ReaderGate(); await gate.WaitAsync();
            Call("RequestProfileSync", true);
            Assert(!Flag("_syncReady") && Get("_preparedQuantityItemEdit") is null && !((Control)Get("BattleMapPanel")!).IsEnabled,
                "A real save notification must immediately disable stale writes.");
            gate.Release(); gate = null; await Settled();

            var disabledDuringChange = false;
            var panel = (Control)Get("BattleMapPanel")!;
            panel.IsEnabledChanged += (_, _) => { if (!panel.IsEnabled) disabledDuringChange = true; };
            var hot = WriteMultiMash(f.GameRoot, "inventory/sync-ui.inventory.items.darkest",
                "inventory_item: .type estate .id sync_ui_probe .base_stack_limit 7\n");
            Set("_preparedQuantityItemEdit", prepared);
            Call("CheckGameProcess"); await Settled();
            Assert(!disabledDuringChange && ReferenceEquals(Get("_preparedQuantityItemEdit"), prepared) &&
                !((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Any(item => item.ItemId == "sync_ui_probe"),
                "Idle process/focus checks must preserve previews without scanning changed resource files.");
            Call("RequestProfileSync", false, true); await Settled();
            Assert(disabledDuringChange && Flag("_syncReady") && ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Any(item => item.ItemId == "sync_ui_probe") &&
                ((TextBox)Get("CopiesTextBox")!).Text == "17", "Actual resource updates publish exclusively and preserve user input.");
            File.Delete(hot);
            gate = ReaderGate(); await gate.WaitAsync();
            Call("RequestProfileSync", false);
            Call("RequestProfileSync", false, true);
            gate.Release(); gate = null; await Settled();
            Assert(!((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Any(item => item.ItemId == "sync_ui_probe") &&
                !Flag("_contentRefreshRequested"),
                "An explicit resource refresh queued during a save check must survive coalescing.");
            Console.WriteLine("PASS: WPF resources refresh only on explicit checks; queued refreshes preserve user input.");

            hot = WriteMultiMash(f.GameRoot, "inventory/sync-ui.inventory.items.darkest",
                "inventory_item: .type estate .id sync_ui_retry .base_stack_limit 8\n");
            using (var lockedResource = File.Open(hot, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Call("RequestProfileSync", false, true);
                while (Flag("_syncInProgress")) await Task.Delay(15);
                Assert(!Flag("_syncReady") && Flag("_contentRefreshRequested") && !Flag("_syncRequested"),
                    "A failed resource check must retain refresh intent without scheduling a background retry.");
            }
            Call("RequestProfileSync", false); await Settled();
            Assert(Flag("_syncReady") && ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Any(item => item.ItemId == "sync_ui_retry"),
                "The next explicit request must finish a previously failed resource refresh.");
            File.Delete(hot);
            Call("RequestProfileSync", false, true); await Settled();
            Console.WriteLine("PASS: WPF resource failures retain full-refresh intent and recover on explicit retry.");

            var bytes = File.ReadAllBytes(f.GameSavePath);
            File.WriteAllText(f.GameSavePath, "{broken");
            Call("RequestProfileSync", false);
            while (Flag("_syncInProgress")) await Task.Delay(15);
            Assert(!Flag("_syncReady") && !panel.IsEnabled && Get("_lastSyncError") is not null,
                "Partial saves must pause writes until explicit recovery instead of publishing a partial catalog.");
            File.WriteAllBytes(f.GameSavePath, bytes);
            Call("RequestProfileSync", false); await Settled();
            Assert(Flag("_syncReady") && Get("_lastSyncError") is null, "Stable save recovery must restore interaction.");

            gate = ReaderGate(); await gate.WaitAsync();
            Call("RequestProfileSync", false);
            var latest = (ActiveContentSnapshot)Get("_activeContentSnapshot")!;
            Call("StopProfileSync");
            var restart = (Task)Call("StartProfileSyncAsync", latest, f.Codec, f.GameRoot, f.WorkshopRoot, f.LocalModDirectory, locations)!;
            gate.Release(); gate = null; await restart; await Settled();
            Assert(Get("_battleMaintenance") is { } restarted && !ReferenceEquals(maintenance, restarted) &&
                ReferenceEquals(restarted, MapMaintenance()), "Reloading must replace the service for both maintenance callers.");
            Assert(Flag("_syncReady") && !Flag("_syncApplying"), "Cancelled older generations must not lock a newly loaded profile.");
            Console.WriteLine("PASS: WPF partial-save recovery and cancellation discard old checks without leaving controls locked.");
            await VerifyMissingResourceSyncAsync(f);
        }
        finally
        {
            gate?.Release();
            Call("StopProfileSync");
            window.Close();
        }
    }
    private static async Task VerifyRaidStateMaintenanceSyncAsync(ContractFixture f, bool closeDuringCleanup = false)
    {
        var root = Path.Combine(f.RunRoot, "sync-deferred-raid");
        var game = Path.Combine(root, "game");
        var mods = Path.Combine(game, "mods");
        Directory.CreateDirectory(mods);
        var profile = WriteBattleSafetyProfile(Path.Combine(root, "profile"));
        if (!closeDuringCleanup) profile = MoveRaidToSubdirectory(profile, "plot_crimson_court_1/");
        foreach (var name in new[] { "persist.estate.json", "persist.roster.json", "persist.town.json", "persist.upgrades.json" })
            File.WriteAllText(Path.Combine(profile.ProfileDirectory, name), "{\"base_root\":{}}");
        var map = JsonNode.Parse(File.ReadAllText(profile.MapSavePath))!;
        map["base_root"]!["map"]!["final_room_id"] = 250;
        File.WriteAllText(profile.MapSavePath, map.ToJsonString());
        var raid = JsonNode.Parse(File.ReadAllText(profile.RaidSavePath))!;
        raid["base_root"]!["start_elapsed_time"] = 100;
        raid["base_root"]!["raid_instance"]!["id"] = "sync-deferred-raid";
        raid["base_root"]!["party"]!["inventory"] = JsonNode.Parse("{\"items\":{\"0\":{\"id\":\"\",\"type\":\"gold\",\"amount\":100}}}");
        File.WriteAllText(profile.RaidSavePath, raid.ToJsonString());
        WriteMultiMash(game, "inventory/base.inventory.items.darkest", "inventory_item: .type gold .id \"\" .base_stack_limit 1750\n");
        CreateBaseGameResources(game);
        CreateBattleMonsterDefinitions(game, ["native", "added"]);
        var table = WriteMultiMash(game, "dungeons/cove/cove.2.mash.darkest", "room: .chance 1 .types native\n");
        var locations = new SaveEditorLocations(root, Path.Combine(root, "workspaces"), Path.Combine(root, "backups"));
        var content = await ActiveContentResolver.ResolveAsync(profile, game, null, mods, f.Codec, locations.WorkspaceDirectory);
        var snapshot = await new BattleMapSnapshotReader(f.Codec).LoadAsync(profile.ProfileDirectory);
        var encounter = BattleEncounterCatalog.Load(content, snapshot).DirectEncounters.Single(item => item.MashType == 1);
        var edits = new BattleMapEditService(f.Codec, locations);
        await edits.CommitAsync(await edits.PreparePlaceBattleAsync(profile, snapshot, "rooB", "tile0", encounter));
        File.WriteAllText(table, "room: .chance 1 .types added\nroom: .chance 1 .types native\n");
        raid["base_root"]!["inbattle"] = true;
        File.WriteAllText(profile.RaidSavePath, raid.ToJsonString());
        var originalMapHash = ComputeSha256(profile.MapSavePath);
        var originalRaidHash = ComputeSha256(profile.RaidSavePath);
        var window = new MainWindow();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window);
        object? Call(string name, params object?[] args)
        {
            var method = typeof(MainWindow).GetMethod(name, flags)!;
            return method.Invoke(window, method.GetParameters().Select((parameter, index) =>
                index < args.Length ? args[index] : parameter.DefaultValue).ToArray());
        }
        try
        {
            await (Task)Call("StartProfileSyncAsync", content, f.Codec, game, null, mods, locations)!;
            ((DispatcherTimer)Get("_gameProcessPoll")!).Stop();
            Assert((bool)Get("_syncReady")! && !(bool)Get("_maintenanceRetryPending")!,
                "Saved combat must defer cleanup without registering an error or game-exit retry.");
            var revision = Get("_editRevision");
            var status = ((TextBlock)Get("ProfileSyncStatusTextBlock")!).Text;
            var logs = ((TextBox)Get("StatusTextBox")!).Text;
            var disabled = false;
            var tabs = (TabControl)Get("CatalogTabs")!;
            tabs.IsEnabledChanged += (_, _) => { if (!tabs.IsEnabled) disabled = true; };
            for (var attempt = 0; attempt < 3; attempt++)
            {
                Call("RequestProfileSync", false, attempt == 2);
                await (Task)Call("DrainProfileSyncAsync")!;
                Assert(!disabled && (bool)Get("_syncReady")! && !(bool)Get("_syncRequested")! &&
                    Equals(revision, Get("_editRevision")) && ((TextBlock)Get("ProfileSyncStatusTextBlock")!).Text == status &&
                    ((TextBox)Get("StatusTextBox")!).Text == logs && ComputeSha256(profile.MapSavePath) == originalMapHash &&
                    ComputeSha256(profile.RaidSavePath) == originalRaidHash,
                    "Repeated explicit checks during saved combat must preserve controls, preview revision, status, logs and saves.");
            }
            Task<SaveProfile> CheckPreview() =>
                (Task<SaveProfile>)Call("GetPreviewProfileAsync", profile.ProfileDirectory, CancellationToken.None)!;
            if (!closeDuringCleanup) await CheckPreview();
            raid["base_root"]!["inbattle"] = false;
            File.WriteAllText(profile.RaidSavePath, raid.ToJsonString());
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (closeDuringCleanup)
            {
                window.Closed += (_, _) => closed.TrySetResult();
                var maintenance = (ManagedBattleEncounterBridgeService)Get("_battleMaintenance")!;
                maintenance.AfterMaintenanceReplace = _ => window.Dispatcher.Invoke(() =>
                {
                    window.Close();
                    Assert(!closed.Task.IsCompleted, "Close must wait while Bridge maintenance is replacing files.");
                });
                Call("RequestProfileSync", false);
            }
            else
            {
                var error = await CaptureSaveFailureAsync(CheckPreview);
                Assert(error is InvalidOperationException && error.Message == EditorText.Get("MainWindow_State_005"),
                    "A changed nested raid must invalidate the main window preview and request synchronization.");
            }
            await (Task)Call("DrainProfileSyncAsync")!;
            if (closeDuringCleanup)
            {
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Console.WriteLine("PASS: close waits for the shared sync's Bridge maintenance writer.");
            }
            else Assert((bool)Get("_syncReady")! && !(bool)Get("_maintenanceRetryPending")!,
                "Finishing deferred maintenance must publish a ready snapshot.");
            Assert(ComputeSha256(profile.MapSavePath) != originalMapHash &&
                (await new BattleMapSnapshotReader(f.Codec).LoadAsync(profile.ProfileDirectory)).Areas
                    .Single(area => area.AreaId == "rooB").Tiles.Single().MashIndex == 1,
                "A new stationary raid save must automatically resume maintenance and rebind the original formation.");
            Console.WriteLine("PASS: WPF saved-combat cleanup deferral does not loop or disable controls; a changed raid resumes maintenance.");
        }
        finally
        {
            Call("StopProfileSync");
            window.Close();
        }
    }
}
