using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;
using DarkestDungeonSaveEditor.Core;

internal static partial class ContractSuite
{
    // Run on the existing WPF host, using separate files so manifest preparation
    // and deliberately interrupted reads cannot alter the other sync fixtures.
    private static async Task VerifyInitialProfileLoadAsync(string repositoryRoot)
    {
        var f = BuildContractFixture(repositoryRoot);
        await SeedSyncFixtureAsync(f);
        var boardSeed = WriteMultiMash(f.RunRoot, "sync-board.json", """{"base_root":{"quests":{}}}""");
        await f.Codec.EncodeAsync(boardSeed, Path.Combine(f.ProfileRoot, "persist.quest.json"), null);
        WriteMultiMash(f.GameRoot, BoardArtRoot + "sync.quest_select.layout.darkest",
            "quest_select_dungeon_layout_board_bad: .quest_map_pos 100 100\n" +
            "quest_select_dungeon_layout_board_good: .quest_map_pos 100 300\n");
        WriteMultiMash(f.GameRoot, "dungeons/board_bad/board_bad.dungeon.json", "{}");
        WriteMultiMash(f.GameRoot, "dungeons/board_good/board_good.dungeon.json", """{"requires_quest_to_display":false}""");
        const string sharedText = "sync_shared.string_table.xml";
        WriteMultiMash(f.GameRoot, "localization/" + sharedText, "<root>");
        var content = await ActiveContentResolver.ResolveAsync(SteamDiscovery.OpenProfile(f.ProfileRoot),
            f.GameRoot, f.WorkshopRoot, f.LocalModDirectory, f.Codec, f.RunRoot);
        var gold = (await LoadQuantityCatalogAsync(content, f.Codec)).Items.Single(item => item.DisplayId == "gold");
        var locations = new SaveEditorLocations(f.RunRoot, Path.Combine(f.RunRoot, "load-work"),
            Path.Combine(f.RunRoot, "load-backups"));
        await VerifyReloadWaitsForPreviousSyncCleanupAsync(locations);
        foreach (var scenario in new[] { "success", "failure", "game-exit", "close" })
        {
            var running = false;
            var window = new MainWindow(Path.Combine(f.RunRoot, "load-language.json"),
                saveLocations: locations, gameRunningProbe: () => running);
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
            var paths = (FrameworkElement)Get("PathInputsBorder")!;
            var tabs = (TabControl)Get("CatalogTabs")!;
            var syncStatus = (TextBlock)Get("ProfileSyncStatusTextBlock")!;
            var log = (TextBox)Get("StatusTextBox")!;
            var logPath = CrashDiagnostics.LogFilePath;
            var start = File.Exists(logPath) ? File.ReadAllText(logPath).Length : 0;
            string NewEntries() => File.ReadAllText(logPath)[start..];
            ((TextBox)Get("GameDirectoryTextBox")!).Text = f.GameRoot;
            ((TextBox)Get("WorkshopDirectoryTextBox")!).Text = f.WorkshopRoot;
            ((TextBox)Get("LocalModDirectoryTextBox")!).Text = f.LocalModDirectory;
            ((TextBox)Get("ProfileDirectoryTextBox")!).Text = f.ProfileRoot;

            SemaphoreSlim? heldGate = null;
            var intercepted = false;
            var prematureEnable = false;
            var closed = false;
            window.Closed += (_, _) => closed = true;
            paths.IsEnabledChanged += (_, _) => prematureEnable |= paths.IsEnabled && Flag("_catalogLoading");
            tabs.IsEnabledChanged += (_, _) => prematureEnable |= tabs.IsEnabled && Flag("_catalogLoading");
            var descriptor = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
            EventHandler holdInitialRead = (_, _) =>
            {
                if (intercepted || syncStatus.Text != "正在完成首次同步…") return;
                intercepted = true;
                heldGate = (SemaphoreSlim)typeof(ProfileCatalogSnapshotReader).GetField("_gate", flags)!
                    .GetValue(Get("_catalogSnapshotReader"))!;
                Assert(heldGate.Wait(0), "The first read must not start before its loading status is published.");
            };
            descriptor.AddValueChanged(syncStatus, holdInitialRead);
            Task? load = null;
            try
            {
                load = (Task)Call("LoadCatalogAsync", locations)!;
                // The click handler owns the same task; retain that relationship
                // so the real OnClosing path must await initial-sync cleanup.
                Set("_catalogLoadTask", load);
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (!intercepted && !load.IsCompleted && DateTime.UtcNow < deadline) await Task.Delay(15);
                Assert(intercepted && !load.IsCompleted && Flag("_syncInProgress") &&
                    Flag("_catalogLoading") && !paths.IsEnabled && !tabs.IsEnabled &&
                    !((Control)Get("BattleMapPanel")!).IsEnabled && !log.Text.Contains(EditorText.Get("MainWindow_CatalogLoading_031")),
                    "Loading must remain pending and controls disabled throughout the initial snapshot read. " + log.Text);
                Assert(!((CancellationTokenSource)Get("_catalogLoadCancellation")!).IsCancellationRequested,
                    "Starting the first sync must not cancel its own catalog load.");

                if (scenario == "success")
                {
                    var batch = (CatalogDiagnosticBatch)Get("_loadingDiagnostics")!;
                    // The sync gate is still held. All file diagnostics must already be on disk.
                    var inventory = ContentFileInventory.Scan(content);
                    var entries = NewEntries().Split("---" + Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                    var details = ContentFileInventory.FormatLogDetails(inventory).Skip(1).ToArray(); // skip timestamp
                    Assert(entries.Any(entry => entry.Contains(f.ProfileRoot) &&
                               entry.Contains("persist.game.json SHA-256=" + content.SourceGameSha256, StringComparison.OrdinalIgnoreCase)),
                        "The session must identify the selected profile and game save before the first read.");
                    Assert(log.Text.Contains(ContentFileInventory.FormatSummary(inventory)) &&
                        details.Any(detail => detail.Level == DiagnosticLogLevel.Warning),
                        "The fixture must exercise an inventory warning and display the summary.");
                    foreach (var detail in details)
                        Assert(!log.Text.Contains(detail.Message) && entries.Any(entry =>
                                entry.Contains("Level: " + detail.Level + Environment.NewLine) &&
                                entry.Contains("Details: " + detail.Message + Environment.NewLine) &&
                                entry.Split(Environment.NewLine).Any(line => line.StartsWith("ManagedThreadId: ", StringComparison.Ordinal) &&
                                    int.TryParse(line["ManagedThreadId: ".Length..], out var id) && id != Environment.CurrentManagedThreadId)),
                            "Expected a background log entry with the original severity before first sync: " + detail.Message);
                    // A save written between scanning and first sync must be in
                    // the snapshot users receive when loading reports success.
                    var decoded = Path.Combine(f.RunRoot, "load-estate.decoded.json");
                    await f.Codec.DecodeAsync(f.EstatePath, decoded);
                    Assert(((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Count == 0 &&
                        ((ProfileCatalogSnapshotReader)Get("_catalogSnapshotReader")!).CurrentSnapshot is null,
                        "Initial loading must not publish preliminary rows before the shared read.");
                    var updated = QuantityItemSaveEditor.SetAmount(JsonNode.Parse(File.ReadAllText(decoded))!.AsObject(),
                        gold, 4567).UpdatedRoot;
                    File.WriteAllText(f.EstatePath, updated.ToJsonString());
                    heldGate!.Release(); heldGate = null;
                    await load.WaitAsync(TimeSpan.FromSeconds(60));
                    Assert(!Flag("_catalogLoading") && !Flag("_syncInProgress") && Flag("_syncReady") &&
                        paths.IsEnabled && tabs.IsEnabled && !prematureEnable &&
                        ((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Single(item => item.DisplayId == "gold").CurrentAmount == 4567 &&
                        log.Text.Contains(EditorText.Get("MainWindow_CatalogLoading_031")),
                        "Successful loading must include the fresh initial snapshot before enabling the screen.");
                    var persisted = NewEntries();
                    var summary = batch.Summarize();
                    var boardModule = EditorText.Get("QuestBoard_WindowTitle");
                    var unique = summary.Single(entry => entry.Message.Contains("board_bad.dungeon.json"));
                    var shared = summary.Single(entry => entry.Message.Contains(sharedText));
                    Assert(unique.Message.Contains(boardModule) && persisted.Contains(unique.Message) &&
                           shared.Message.Contains(boardModule) && shared.Message.Contains(EditorText.Get("MainWindow_CatalogLoading_010")) &&
                           persisted.Split(shared.Message, StringSplitOptions.None).Length == 2 &&
                           log.Text.Contains(EditorText.Format("MainWindow_CatalogLoading_019",
                               summary.Count(entry => entry.Level == DiagnosticLogLevel.Warning))),
                        "The initial summary must include board-only warnings and emit shared localization failures just once.");
                    Console.WriteLine("PASS: Initial WPF summary includes the board and groups a shared translation warning once.");
                    var all = (IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!;
                    var hidden = all.Count(item => item.IsHiddenByDefault);
                    var counts = EditorText.Format("MainWindow_CatalogLoading_020", EditorText.Get("MainWindow_Presentation_022"), all.Count - hidden) +
                        EditorText.Format("MainWindow_CatalogLoading_021", hidden);
                    var heroes = (HeroClassCatalogResult)Get("_heroCatalog")!;
                    Assert(persisted.Contains(f.EstatePath) && persisted.Contains("SHA-256=" + ComputeSha256(f.EstatePath), StringComparison.OrdinalIgnoreCase) &&
                        persisted.Contains(counts) && log.Text.Contains(counts) &&
                        persisted.Contains(EditorText.Format("MainWindow_CatalogLoading_024", heroes.HeroClasses.Count, heroes.InitialQuirks.Count)) &&
                        persisted.Contains(EditorText.Format("MainWindow_CatalogLoading_025", heroes.HeroNames.Count)) &&
                        persisted.Contains(EditorText.Format("MainWindow_CatalogLoading_027", heroes.HeroClasses.Count(hero => hero.RecruitEvents.Count > 0))) &&
                        persisted.Contains(EditorText.Format("MainWindow_CatalogLoading_028", heroes.HeroClasses.Count(hero => hero.RuntimeQuirkSignals.Count > 0))),
                        "The session must log the published save hash and the counts of the catalogs actually loaded.");
                    Console.WriteLine("PASS: WPF catalog loading includes initial synchronization and intervening save changes without enabling controls early.");
                }
                else if (scenario == "game-exit")
                {
                    var reader = (ProfileCatalogSnapshotReader)Get("_catalogSnapshotReader")!;
                    running = true;
                    Call("CheckGameProcess");
                    heldGate!.Release(); heldGate = null;
                    await load.WaitAsync(TimeSpan.FromSeconds(60));
                    Assert(!Flag("_syncReady") && reader.CurrentSnapshot is null && Get("_activeContentSnapshot") is null,
                        "A launch during first load must not publish an incomplete profile.");
                    running = false;
                    Call("CheckGameProcess");
                    await ((Task)Get("_catalogSyncTask")!).WaitAsync(TimeSpan.FromSeconds(60));
                    Assert(Flag("_syncReady") && !Flag("_waitForStableProfile") && reader.CurrentSnapshot is not null &&
                        ReferenceEquals(reader.CurrentSnapshot.Content, Get("_activeContentSnapshot")),
                        "Exit after an interrupted first load must wait for a stable profile before publishing.");
                    Console.WriteLine("PASS: WPF game exit waits for a stable profile even before the first publication.");
                }
                else if (scenario == "failure")
                {
                    using (var lockedSave = File.Open(f.EstatePath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        heldGate!.Release(); heldGate = null;
                        await load.WaitAsync(TimeSpan.FromSeconds(60));
                        var errors = NewEntries().Split("---" + Environment.NewLine)
                            .Where(entry => entry.Contains("Level: Error" + Environment.NewLine)).ToArray();
                        Assert(errors.Any(entry => entry.Contains("Exception:") && entry.Contains(f.EstatePath)) &&
                            errors.Any(entry => entry.Contains("Details: ") && entry.Contains(f.EstatePath)),
                            "A failed load must retain both the exception and its user-facing error in this session.");
                        Assert(!Flag("_syncRequested"), "Failed loading must not schedule background retries.");
                        Assert(!Flag("_catalogLoading") && !Flag("_syncReady") && paths.IsEnabled &&
                            !((Control)Get("BattleMapPanel")!).IsEnabled && !((Button)Get("ApplyButton")!).IsEnabled &&
                            !log.Text.Contains(EditorText.Get("MainWindow_CatalogLoading_031")) && log.Text.Contains(EditorText.Get("MainWindow_ProfileSync_001")),
                            "Initial-sync failure must restore retry controls without announcing success or enabling writes. " + log.Text);
                    }
                    Call("RequestProfileSync", false);
                    await ((Task)Get("_catalogSyncTask")!).WaitAsync(TimeSpan.FromSeconds(60));
                    Assert(Flag("_syncReady") && Get("_lastSyncError") is null && paths.IsEnabled,
                        "Stable save recovery must remain available after the load reported an initial-sync failure.");
                    Console.WriteLine("PASS: WPF initial-sync failure exposes retry, keeps writes guarded and recovers after the save is unlocked.");
                }
                else
                {
                    window.Close();
                    await load.WaitAsync(TimeSpan.FromSeconds(60));
                    deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!closed && DateTime.UtcNow < deadline) await Task.Delay(15);
                    Assert(closed && !Flag("_catalogLoading") && !Flag("_syncInProgress") && !Flag("_syncReady") &&
                        !log.Text.Contains(EditorText.Get("MainWindow_CatalogLoading_031")),
                        "Closing during initial synchronization must cancel and await the worker without false success or locked lifecycle state.");
                    heldGate!.Release(); heldGate = null;
                    Console.WriteLine("PASS: WPF closing during initial synchronization awaits cancellation and leaves no running sync worker.");
                }
            }
            finally
            {
                descriptor.RemoveValueChanged(syncStatus, holdInitialRead);
                Call("StopProfileSync");
                heldGate?.Release();
                if (load is not null) await load.WaitAsync(TimeSpan.FromSeconds(60));
                if (Get("_catalogSyncTask") is Task sync) await sync.WaitAsync(TimeSpan.FromSeconds(60));
                Set("_catalogLoadTask", null);
                if (!closed) window.Close();
            }
        }
    }

    private static async Task VerifyReloadWaitsForPreviousSyncCleanupAsync(SaveEditorLocations locations)
    {
        var window = new MainWindow();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string name, object? value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        object? Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window);
        ((TextBox)Get("GameDirectoryTextBox")!).Text = Path.Combine(locations.ApplicationDataDirectory, "not-a-game-directory");
        // Model a reader whose cancellation cleanup outlives Cancel(), as with
        // waiting for a codec process and its redirected output pipes to exit.
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PreviousSyncAsync()
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            await releaseCleanup.Task;
            Set("_syncInProgress", false);
        }
        Set("_catalogSyncCancellation", cancellation);
        Set("_syncInProgress", true);
        var previousSync = PreviousSyncAsync();
        Set("_catalogSyncTask", previousSync);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        Task? load = null;
        try
        {
            load = (Task)typeof(MainWindow).GetMethod("LoadCatalogAsync", flags)!.Invoke(window, new object?[] { locations })!;
            Set("_catalogLoadTask", load);
            Assert(token.IsCancellationRequested && !previousSync.IsCompleted && !load.IsCompleted &&
                !((FrameworkElement)Get("PathInputsBorder")!).IsEnabled,
                "Reload must await old cancellation cleanup before validating paths or starting a new scan.");
            window.Close();
            await Task.Delay(30);
            Assert(!closed && !load.IsCompleted && !previousSync.IsCompleted,
                "Close during reload must keep the Dispatcher alive until the previous reader finishes cleanup.");
            releaseCleanup.SetResult();
            await load.WaitAsync(TimeSpan.FromSeconds(60));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!closed && DateTime.UtcNow < deadline) await Task.Delay(15);
            Assert(closed && previousSync.IsCompletedSuccessfully && !(bool)Get("_syncInProgress")! &&
                !(bool)Get("_catalogLoading")! && !((TextBox)Get("StatusTextBox")!).Text.Contains(EditorText.Get("MainWindow_CatalogLoading_031")),
                "Cancelled reload must finish old cleanup before closing, without reporting load success.");
            Console.WriteLine("PASS: WPF reload and close await the previous background reader's cancellation cleanup, including before path validation.");
        }
        finally
        {
            if (!token.IsCancellationRequested) cancellation.Cancel();
            releaseCleanup.TrySetResult();
            await previousSync;
            if (load is not null) await load;
            Set("_catalogLoadTask", null);
            if (!closed) window.Close();
            cancellation.Dispose();
        }
    }
}
