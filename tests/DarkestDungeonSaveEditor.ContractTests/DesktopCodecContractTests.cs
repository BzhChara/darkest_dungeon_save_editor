using System.Diagnostics;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    public static async Task RunDesktopCodecOnlyAsync(string repositoryRoot)
    {
        var fixture = BuildContractFixture(repositoryRoot);
        await SeedSyncFixtureAsync(fixture);
        VerifyEditorLocalizationResources(repositoryRoot, fixture.RunRoot);
        await RunWpfContractsAsync(async () =>
        {
            await VerifyEditorLocalizationUiAsync(repositoryRoot, fixture.RunRoot);
            await VerifyDesktopNativeWorkflowAsync(fixture);
            await VerifyInitialProfileLoadAsync(repositoryRoot);
        });
        Console.WriteLine($"Artifacts: {fixture.RunRoot}");
    }

    private static async Task VerifySingleInstanceAsync()
    {
        var name = $@"Local\DarkestDungeonSaveEditor.Tests.{Guid.NewGuid():N}";
        async Task<int> LaunchAsync()
        {
            var start = new ProcessStartInfo(ContractTestHost)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--instance-probe", name }
            };
            using var process = Process.Start(start) ?? throw new IOException("Cannot start instance probe.");
            await process.WaitForExitAsync();
            return process.ExitCode;
        }

        using (var first = App.TryRegisterInstance(name))
        {
            Assert(first is not null, "The first editor should start.");
            Assert(await LaunchAsync() == 2, "A second process must be rejected.");
            Assert(App.TryRegisterInstance(name) is null, "Rejecting a duplicate must keep the original registered.");
        }
        Assert(await LaunchAsync() == 0, "A new process should start once the first editor exits.");
        Console.WriteLine("PASS: single desktop instance across processes and restart after exit.");
    }

    private static async Task VerifyDesktopNativeWorkflowAsync(ContractFixture f)
    {
        await VerifySingleInstanceAsync();
        var locations = new SaveEditorLocations(f.RunRoot, Path.Combine(f.RunRoot, "desktop-work"), Path.Combine(f.RunRoot, "desktop-backups"));
        var window = new MainWindow(Path.Combine(f.RunRoot, "language.json"), locations);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window);
        var codec = (DsonSaveCodec)Get("_codec")!;
        object? Call(string name, params object?[] args)
        {
            var method = typeof(MainWindow).GetMethod(name, flags)!;
            return method.Invoke(window, method.GetParameters().Select((parameter, index) =>
                index < args.Length ? args[index] : parameter.DefaultValue).ToArray());
        }
        string Log() => ((TextBox)Get("StatusTextBox")!).Text;
        void SelectRow(int tab, string gridName, string id)
        {
            ((TabControl)Get("CatalogTabs")!).SelectedIndex = tab;
            var grid = (DataGrid)Get(gridName)!;
            grid.SelectedItem = grid.Items.Cast<object>().Single(row =>
                (string)row.GetType().GetProperty("Id")!.GetValue(row)! == id);
        }

        async Task PreviewAsync(Action? duringPreparation = null)
        {
            var field = typeof(MainWindow).GetField("_activeContentSnapshot", flags)!;
            var content = (ActiveContentSnapshot)field.GetValue(window)!;
            var dispatcherResponded = false;
            var observed = new PreviewSources(content.Sources, () =>
            {
                if (window.Dispatcher.CheckAccess()) return;
                window.Dispatcher.Invoke(() =>
                {
                    dispatcherResponded = (int)Get("_busyDepth")! > 0 && !((Button)Get("ApplyButton")!).IsEnabled;
                    duringPreparation?.Invoke();
                });
            });
            var instrumented = content with { Sources = observed, Resolution = content.Resolution };
            field.SetValue(window, instrumented);
            try
            {
                var button = (Button)Get("PreviewButton")!;
                Assert(button.IsEnabled, "The selected row must allow preview: " + Log());
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var deadline = DateTime.UtcNow.AddSeconds(60);
                do
                {
                    await Task.Delay(15);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                } while (((bool)Get("_checkingProfileOperation")! || (int)Get("_busyDepth")! > 0) && DateTime.UtcNow < deadline);
                Assert(!(bool)Get("_checkingProfileOperation")! && (int)Get("_busyDepth")! == 0 && dispatcherResponded,
                    "The dispatcher must respond while the preview reads active sources with Apply disabled: " + Log());
            }
            finally
            {
                if (ReferenceEquals(field.GetValue(window), instrumented)) field.SetValue(window, content);
            }
        }
        try
        {
            ((TextBox)Get("GameDirectoryTextBox")!).Text = f.GameRoot;
            ((TextBox)Get("WorkshopDirectoryTextBox")!).Text = f.WorkshopRoot;
            ((TextBox)Get("LocalModDirectoryTextBox")!).Text = f.LocalModDirectory;
            ((TextBox)Get("ProfileDirectoryTextBox")!).Text = f.ProfileRoot;
            await ((Task)Call("LoadCatalogAsync", new object?[] { null })!).WaitAsync(TimeSpan.FromSeconds(90));
            Assert((bool)Get("_syncReady")! &&
                window.Title.Contains(EditorText.Get("Codec_NativeTestTitle")) == App.IsNativeTestBuild,
                "Default desktop load must complete initial synchronization and use the correct build title: " + Log());
            Assert(ReferenceEquals(typeof(BattleMapView).GetField("_codec", flags)!.GetValue(Get("BattleMapPanel")), codec),
                "The map must receive the window's codec.");
            ((DispatcherTimer)Get("_gameProcessPoll")!).Stop();

            SelectRow(1, "TrinketGrid", "focus_ring");
            var storage = typeof(MainWindow).GetField("_trinketStorage", flags)!;
            var capacity = storage.GetValue(window);
            storage.SetValue(window, null);
            await (Task)Call("PreparePreviewAsync", CancellationToken.None)!;
            var advisory = EditorText.Get("MainWindow_EditWorkflow_014");
            Assert(Get("_preparedTrinketEdit") is null && !((Button)Get("ApplyButton")!).IsEnabled &&
                Get("PreviewWarningTextBlock") is TextBlock { Visibility: Visibility.Visible } message && message.Text == advisory &&
                File.ReadAllText(CrashDiagnostics.LogFilePath).Split("---" + Environment.NewLine).Any(entry =>
                    entry.Contains("Level: Warning" + Environment.NewLine) && entry.Contains(EditorText.Format("MainWindow_EditWorkflow_015", advisory))),
                "A missing capacity must block trinket preview and preserve the warning level in the session log.");
            storage.SetValue(window, capacity);
            ((TextBox)Get("CopiesTextBox")!).Text = "2";
            await PreviewAsync();
            Assert(Get("_preparedTrinketEdit") is PreparedTrinketEdit { Preview: { TrinketId: "focus_ring", RequestedCopies: 2 } }
                && ((Button)Get("ApplyButton")!).IsEnabled, "The trinket preview must retain the requested copies: " + Log());

            SelectRow(3, "HeroGrid", "local_hero");
            ((ComboBox)Get("HeroLevelComboBox")!).SelectedIndex = 1;
            typeof(MainWindow).GetField("_selectedInitialQuirkIds", flags)!.SetValue(window, new[] { "tough" });
            await PreviewAsync();
            Assert(Get("_preparedHeroEdit") is PreparedStagecoachHeroEdit { Changes: [{ Candidate: { HeroClass: "local_hero", ResolveLevel: 1 } hero }] }
                && hero.PositiveQuirks.SequenceEqual(["tough"])
                && ((Button)Get("ApplyButton")!).IsEnabled, "The hero preview must retain the selected class, level and quirks: " + Log());

            var heroEdit = (PreparedStagecoachHeroEdit)Get("_preparedHeroEdit")!;
            var destination = EditorText.Get(heroEdit.Preview.TargetPool == StagecoachRecruitPool.Shard
                ? "MainWindow_EditWorkflow_025" : "MainWindow_EditWorkflow_026");
            Assert(((TextBlock)Get("PreviewSummaryTextBlock")!).Text.Contains(destination),
                "The hero preview must name the destination pool selected by the edit.");

            SelectRow(0, "ItemGrid", "gold");
            ((TextBox)Get("CopiesTextBox")!).Text = "4320";
            await PreviewAsync(() => ((TextBox)Get("CopiesTextBox")!).Text = "4321");
            Assert(Get("_preparedQuantityItemEdit") is null && !((Button)Get("ApplyButton")!).IsEnabled,
                "Changing the input while a preview is being prepared must discard that result.");
            await PreviewAsync();
            var prepared = Get("_preparedQuantityItemEdit") as PreparedQuantityItemEdit;
            var service = Get("_editService") as SaveEditService;
            Assert(prepared is not null && service is not null && ((Button)Get("ApplyButton")!).IsEnabled,
                "The real desktop preview must prepare native binary output: " + Log());
            Assert(ReferenceEquals(typeof(SaveEditService).GetField("_codec", flags)!.GetValue(service), codec),
                "Preview and commit must use the same instance as catalog, sync and map readers.");
            Assert(prepared!.WorkspaceDirectory.StartsWith(locations.WorkspaceDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "Desktop contract edits must remain in their isolated workspace.");

            // Exercise the desktop apply path with the prepared binary and isolate the dialog from this test.
            var uiRespondedDuringCommit = false;
            service!.BeforeTargetReplace = _ =>
            {
                if (!window.Dispatcher.CheckAccess())
                    window.Dispatcher.Invoke(() => { uiRespondedDuringCommit = true; });
            };
            var backup = await ((Task<string?>)Call("CommitPreparedEditAsync", service, "native quantity test")!).WaitAsync(TimeSpan.FromSeconds(60));
            Assert(uiRespondedDuringCommit && backup is not null && File.Exists(Path.Combine(backup, "persist.estate.json")),
                "The dispatcher must remain responsive during native commit and the complete backup must be retained.");
            var logPath = CrashDiagnostics.LogFilePath;
            var sessionLog = File.ReadAllText(logPath);
            var started = sessionLog.IndexOf(EditorText.Format("MainWindow_EditWorkflow_060", "native quantity test"), StringComparison.Ordinal);
            var succeeded = sessionLog.IndexOf(EditorText.Format("MainWindow_EditWorkflow_061", "native quantity test", backup), StringComparison.Ordinal);
            Assert(Path.GetDirectoryName(logPath) == SaveEditorLocations.ResolveLogDirectory(AppContext.BaseDirectory) &&
                started >= 0 && succeeded > started, "The session log must record the commit and backup path before UI refresh.");
            var readback = Path.Combine(f.RunRoot, "desktop-committed.json");
            await codec.DecodeAsync(f.EstatePath, readback);
            Assert(QuantityItemSaveEditor.CountAmount(JsonNode.Parse(File.ReadAllText(readback))!.AsObject(), prepared.Item) == 4321,
                "The desktop prepared native save must commit the requested amount.");
            Assert(new FileInfo(f.EstatePath).Length > 0 && DsonSaveCodec.IsDson(f.EstatePath), "The committed file must remain binary DSON.");
            Call("RequestProfileSync", false);
            await ((Task)Get("_catalogSyncTask")!).WaitAsync(TimeSpan.FromSeconds(60));
            Assert(((IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!).Single(item => item.DisplayId == "gold").CurrentAmount == 4321,
                "Desktop synchronization must reload the committed native value.");
            Console.WriteLine("PASS: native WPF item, trinket and hero background previews, stale preview rejection, guarded commit/backup and saved-value refresh.");

            async Task<string> CommitBatchAsync(DataGrid grid)
            {
                Assert((bool)await (Task<bool>)Call("CheckProfileBeforeOperationAsync", true)!, "The batch preview must still be current.");
                string? directory = null;
                await (Task)Call("RunProfileEditAsync", (Func<Task>)(async () =>
                {
                    directory = await (Task<string?>)Call("CommitPreparedEditAsync", Get("_editService"), "batch")!;
                }))!;
                Assert(directory is not null && (bool)Get("_syncReady")! && grid.SelectedItems.Count == 0 &&
                    ((TextBlock)Get("SelectionSummary")!).Visibility == Visibility.Collapsed &&
                    !((Button)Get("ApplyButton")!).IsEnabled, "A successful batch must clear all visible and hidden targets: " + Log());
                return directory!;
            }

            object Row(DataGrid grid, string id) => grid.Items.Cast<object>().Single(row =>
                (string)row.GetType().GetProperty("Id")!.GetValue(row)! == id);
            var search = (TextBox)Get("SearchTextBox")!;
            var amount = (TextBox)Get("CopiesTextBox")!;
            var items = (DataGrid)Get("ItemGrid")!;
            items.UnselectAll();
            SelectRow(0, "ItemGrid", "gold");
            search.Text = "the_blood";
            items.SelectedItems.Add(Row(items, "the_blood"));
            Assert(items.SelectedItems.Count == 1 && amount.Text.Length == 0 &&
                ((TextBlock)Get("SelectionSummary")!).Text == EditorText.Format("MultiSelection_Hidden", 2, 1),
                "Adding a filtered item should keep gold but discard its auto-filled single-item amount.");
            amount.Text = "3";
            search.Clear();
            Assert(items.SelectedItems.Count == 2 && items.RowDetailsVisibilityMode == DataGridRowDetailsVisibilityMode.Collapsed &&
                amount.Text == "3", "Restoring the filter must retain the full selection and the typed target.");
            await PreviewAsync();
            var batch = (PreparedQuantityItemEdit?)Get("_preparedQuantityItemEdit");
            Assert(batch?.Changes.Count == 2 && batch.Changes.All(c => c.Preview.TargetAmount == 3) &&
                batch.Changes.Single(c => c.Item.DisplayId == "the_blood").Preview.ExistingAmount == 3,
                "A batch can mix wallet and estate items and include an unchanged item: " + Log());
            items.SelectedItems.Remove(Row(items, "the_blood"));
            Assert(Get("_preparedQuantityItemEdit") is null && !((Button)Get("ApplyButton")!).IsEnabled,
                "Removing one selected row must invalidate the entire preview.");
            items.SelectedItems.Add(Row(items, "the_blood"));
            amount.Text = "7";
            await PreviewAsync();
            batch = (PreparedQuantityItemEdit)Get("_preparedQuantityItemEdit")!;
            var changedFile = batch.Changes[1].Item.SourcePath;
            var originalBytes = File.ReadAllBytes(changedFile);
            var originalEstate = ComputeSha256(f.EstatePath);
            try
            {
                File.AppendAllText(changedFile, Environment.NewLine);
                await CaptureSaveFailureAsync(() => ((SaveEditService)Get("_editService")!).CommitAsync(batch));
                Assert(ComputeSha256(f.EstatePath) == originalEstate,
                    "A changed second definition must block every target before replacing the save.");
            }
            finally { File.WriteAllBytes(changedFile, originalBytes); }
            await PreviewAsync();
            search.Text = "the_blood";
            VerifySaveJournal(await CommitBatchAsync(items), "set-quantity-item");
            search.Clear();
            await codec.DecodeAsync(f.EstatePath, readback);
            var estate = JsonNode.Parse(File.ReadAllText(readback))!.AsObject();
            var refreshed = (IReadOnlyList<QuantityItemDefinition>)Get("_allItems")!;
            Assert(batch.Changes.All(c => QuantityItemSaveEditor.CountAmount(estate, c.Item) == 7 &&
                refreshed.Single(d => d.CatalogKey == c.Item.CatalogKey).CurrentAmount == 7) && items.SelectedItems.Count == 0,
                "The committed values and local refresh must include filtered targets.");
            Console.WriteLine("PASS: WPF cross-filter wallet/estate batches, stale non-first inputs, invalidation and local refresh.");

            ((TabControl)Get("CatalogTabs")!).SelectedIndex = 2;
            var events = (DataGrid)Get("EventGrid")!;
            events.SelectedIndex = 0;
            SelectRow(1, "TrinketGrid", "focus_ring");
            var trinkets = (DataGrid)Get("TrinketGrid")!;
            trinkets.SelectedItems.Add(Row(trinkets, "fire_probe"));
            amount.Text = "2";
            originalEstate = ComputeSha256(f.EstatePath);
            await PreviewAsync();
            Assert(Get("_preparedTrinketEdit") is null && !((Button)Get("ApplyButton")!).IsEnabled &&
                ComputeSha256(f.EstatePath) == originalEstate, "Capacity must be checked for all four copies together.");
            amount.Text = "1";
            await PreviewAsync();
            var pair = (PreparedTrinketEdit?)Get("_preparedTrinketEdit");
            Assert(pair is { Changes.Count: 2 } &&
                pair.Changes.All(c => c.Preview.RequestedCopies == 1) && pair.Changes[^1].Preview.ResultingInventoryEntries == 3,
                "A batch that exactly fills storage must be allowed: " + Log());
            Assert(events.SelectedItem is not null, "The inactive event tab must still have a selection before filtering.");
            search.Text = "focus_ring";
            Assert(events.SelectedItem is null && trinkets.SelectedItems.Count == 1 &&
                ReferenceEquals(pair, Get("_preparedTrinketEdit")) && ((Button)Get("ApplyButton")!).IsEnabled,
                "Filtering out a previously selected event must keep the active trinket batch ready to apply.");
            VerifySaveJournal(await CommitBatchAsync(trinkets), "add-trinket");
            search.Clear();
            await codec.DecodeAsync(f.EstatePath, readback);
            estate = JsonNode.Parse(File.ReadAllText(readback))!.AsObject();
            Assert(new[] { "focus_ring", "fire_probe", "bleed_charm" }.All(id => TrinketSaveEditor.CountCopies(estate, id) == 1),
                "Trinket writes add the same number per type, preserving existing copies.");
            Console.WriteLine("PASS: WPF trinket batch capacity rejection, exact fill, cross-tab filtering and single commit.");

            SelectRow(3, "HeroGrid", "local_hero");
            var heroes = (DataGrid)Get("HeroGrid")!;
            ((ComboBox)Get("HeroLevelComboBox")!).SelectedIndex = 1;
            typeof(MainWindow).GetField("_selectedInitialQuirkIds", flags)!.SetValue(window, Array.Empty<string>());
            heroes.SelectedItems.Add(Row(heroes, "compatible_upgrade_hero"));
            await PreviewAsync();
            Assert(Get("_preparedHeroEdit") is PreparedStagecoachHeroEdit { Changes.Count: 2 } clean &&
                clean.Changes.All(c => c.Candidate is { PositiveQuirks.Count: 0, NegativeQuirks.Count: 0, Diseases.Count: 0 }),
                "Both classes must default to no quirks: " + Log());
            heroes.SelectedItems.Remove(Row(heroes, "compatible_upgrade_hero"));
            typeof(MainWindow).GetField("_selectedInitialQuirkIds", flags)!.SetValue(window, new[] { "context_special" });
            heroes.SelectedItems.Add(Row(heroes, "compatible_upgrade_hero"));
            await PreviewAsync();
            var recruits = (PreparedStagecoachHeroEdit)Get("_preparedHeroEdit")!;
            Assert(recruits.Changes.Count == 2 && recruits.Changes.All(c => c.Candidate.ResolveLevel == 1 &&
                c.Candidate.PositiveQuirks.SequenceEqual(["context_special"]) && c.Preview.QuirkLimits.Any(limit =>
                    limit.QuirkId == "context_special" && limit.ResultingHeroes == limit.ExistingHeroes + 2)) &&
                recruits.Changes.Select(c => c.Preview.CandidateGuid).Distinct().Count() == 2,
                "Adding another class must preserve shared choices and check the combined singleton count.");
            var writer = (SaveEditService)Get("_editService")!;
            var interrupted = false;
            writer.AfterTargetReplace = path =>
            {
                if (path != f.RosterSavePath) return;
                interrupted = true;
                throw new IOException("Injected batch interruption.");
            };
            await CaptureSaveFailureAsync(() => writer.CommitAsync(recruits));
            var files = new[] { recruits.UpgradesFile, recruits.RosterFile, recruits.TownFile };
            Assert(interrupted && files.All(file => ComputeSha256(file.TargetPath) == ComputeSha256(file.SourceCopyPath)),
                "A failed batch must restore the original town, upgrades and roster together.");
            writer.AfterTargetReplace = null;
            VerifySaveJournal(await CommitBatchAsync(heroes), "add-stagecoach-hero",
                "persist.upgrades.json", "persist.roster.json", "persist.town.json");
            Assert(files.All(file => ComputeSha256(file.TargetPath) == ComputeSha256(file.EncodedPath)),
                "The committed heroes and upgrades must exactly match the preview without re-rolling.");
            await codec.DecodeAsync(f.TownSavePath, readback);
            var generated = JsonNode.Parse(File.ReadAllText(readback))!["base_root"]!["buildings"]!["stage_coach"]!["store"]!["hero_recruit"]!["generated"]!;
            await codec.DecodeAsync(f.UpgradesSavePath, readback);
            var purchases = JsonNode.Parse(File.ReadAllText(readback))!["base_root"]!["purchases"]!.AsObject();
            await codec.DecodeAsync(f.RosterSavePath, readback);
            Assert(JsonNode.Parse(File.ReadAllText(readback))!["base_root"]!["nextGuid"]!.GetValue<int>() == 366 &&
                recruits.Changes.All(c => generated[c.Preview.CandidateGuid.ToString()] is not null &&
                    purchases.Count(p => p.Value!["instance_number"]?.GetValue<int>() == c.Preview.CandidateGuid) == c.Preview.UpgradePurchaseCount),
                "Each new candidate needs its own town entry, GUID and upgrade purchases.");
            Console.WriteLine("PASS: WPF shared hero settings, unique GUIDs, batch rollback and exact preview persistence.");
        }
        finally
        {
            Call("StopProfileSync", true);
            if (Get("_catalogSyncTask") is Task sync) await sync.WaitAsync(TimeSpan.FromSeconds(60));
            window.Close();
        }
    }

    private sealed class PreviewSources(IReadOnlyList<ActiveContentSource> sources, Action onFirstRead) : IReadOnlyList<ActiveContentSource>
    {
        private int _read;
        public int Count => sources.Count;
        public ActiveContentSource this[int index] => sources[index];
        public IEnumerator<ActiveContentSource> GetEnumerator()
        {
            if (Interlocked.Exchange(ref _read, 1) == 0) onFirstRead();
            return sources.GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
