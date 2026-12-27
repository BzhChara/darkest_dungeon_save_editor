using System.Collections;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    public static async Task RunSelectionAndMenuOnlyAsync(string repositoryRoot)
    {
        var root = Path.Combine(repositoryRoot, "artifacts", "selection-menu-contracts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await RunWpfContractsAsync(() => VerifySelectionAndMenuAsync(root));
        await RunBridgeTitleContractsAsync(root, DsonSaveCodec.CreateNative());
        Console.WriteLine($"Artifacts: {root}");
    }

    private static async Task VerifySelectionAndMenuAsync(string root)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var locations = new SaveEditorLocations(root, Path.Combine(root, "selection-work"), Path.Combine(root, "selection-backups"));
        var languagePath = Path.Combine(root, "selection-language.json");
        EditorLanguageSettings.Save(languagePath, EditorText.Culture.Name);
        var window = new MainWindow(languagePath, saveLocations: locations,
            gameRunningProbe: () => false);
        try
        {
            ((DispatcherTimer)typeof(MainWindow).GetField("_gameProcessPoll", flags)!.GetValue(window)!).Stop();
            void Set(string name, object value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
            var items = new[] { "first", "second" }.Select(id => new QuantityItemDefinition(
                "supply", id, QuantityItemStorageKind.RaidInventory, 2, true, 0, "base", "fixture", false, ["base"])).ToArray();
            var trinkets = new[] { "first", "second" }.Select(id => new TrinketDefinition(
                id, "common", null, 1, "base", "fixture", false, [], false, ["base"])).ToArray();
            var heroes = new[] { "first", "second" }.Select(id => new HeroClassDefinition(
                id, "base", "fixture", true, 4, null, 20, [new HeroLevelProfile(0, 0, 0, 0, 20)],
                [], "", 1, [], [], [], [], [], [], [], [], false, ["base"])).ToArray();
            items[0] = items[0] with { Source = "mod:42", SourceLabel = "Garden pack", CurrentAmount = 8 };
            items[1] = items[1] with { BaseStackLimit = null };
            trinkets[0] = trinkets[0] with { Source = "mod:42", SourceLabel = "Garden pack", Limit = 0 };
            heroes[0] = heroes[0] with
            {
                Source = "mod:42", SourceLabel = "Garden pack",
                Generation = new(true, 0, 0, 0, 0, 0, 0, 0, 0, 0, ""),
                GenerationAvailability = [new(0, ""), new(1, "Fixture level unavailable")]
            };
            heroes[1] = heroes[1] with
            {
                Generation = heroes[0].Generation! with { IsEnabled = false },
                GenerationAvailability = [new(0, "")]
            };
            Set("_allItems", items);
            Set("_allTrinkets", trinkets);
            Set("_trinketStorage", new TrinketStorageDefinition(100, "base", "fixture", new("base", "base", "base", root, 0), ""));
            Set("_allHeroes", heroes);
            Set("_allEvents", new[] { "first", "second" }.Select(id => new TownEventDefinition(
                id, [new("free_activity", "abbey", 1)], "base", "fixture", false)).ToArray());
            typeof(MainWindow).GetMethod("ApplyFilter", flags)!.Invoke(window, [false]);
            var grids = new[] { "ItemGrid", "TrinketGrid", "EventGrid", "HeroGrid" }
                .Select(name => (DataGrid)window.FindName(name)).ToArray();
            VerifyCatalogFilters(window, grids, items);
            foreach (var grid in grids) grid.SelectedIndex = 0;
            for (var cycle = 0; cycle < 3; cycle++)
            {
                // Sync restores selection before WPF binds/recycles the new row visuals.
                typeof(MainWindow).GetMethod("RefreshCatalogRowsPreservingInput", flags)!.Invoke(window, [false, true]);
                foreach (var grid in grids)
                {
                    var restored = grid.SelectedItem;
                    Assert(restored is not null && grid.SelectedItems.Count == 1, "Synchronization must restore one selected row.");
                    var text = new TextBlock();
                    var beforeBinding = restored!.GetHashCode();
                    text.SetBinding(TextBlock.TextProperty, new Binding("Id") { Source = restored });
                    FlushLanguageBindings();
                    restored.GetType().GetMethod("RefreshLanguage")!.Invoke(restored, null);
                    var next = grid.Items.Cast<object>().Single(row => !ReferenceEquals(row, restored));
                    grid.SelectedItem = next;
                    Assert(grid.SelectedItems.Count == 1 && ReferenceEquals(grid.SelectedItem, next) &&
                           ReferenceEquals(grid.SelectedItems[0], next) && beforeBinding == restored.GetHashCode() &&
                           text.Text == (string)restored.GetType().GetProperty("Id")!.GetValue(restored)!,
                        "Binding after sync and refreshing language must not retain a second selection or the previous edit target.");
                    BindingOperations.ClearBinding(text, TextBlock.TextProperty);
                    grid.SelectedItem = restored;
                    Assert(grid.SelectedItems.Count == 1 && ReferenceEquals(grid.SelectedItem, restored),
                        "Unbinding and selecting the original row again must still have one edit target.");
                }
            }
            Set("_catalogProfileDirectory", root);
            Set("_syncReady", true);
            var tabs = (TabControl)window.FindName("CatalogTabs");
            var tools = (FrameworkElement)window.FindName("CatalogToolsPanel");
            var actions = (FrameworkElement)window.FindName("CatalogActionPanel");
            var search = (TextBox)window.FindName("SearchTextBox");
            var copies = (TextBox)window.FindName("CopiesTextBox");
            ((TabItem)window.FindName("RosterTab")).IsSelected = true;
            Assert(tools.Visibility == Visibility.Collapsed && actions.Visibility == Visibility.Collapsed &&
                !search.IsEnabled && !copies.IsEnabled && !((Button)window.FindName("PreviewButton")).IsEnabled,
                "The recruited roster is read-only, separate from generation and map actions.");
            ((TabItem)window.FindName("BattleTab")).IsSelected = true;
            Assert(tools.Visibility == Visibility.Collapsed && actions.Visibility == Visibility.Collapsed &&
                !search.IsEnabled && !copies.IsEnabled, "Battle mode hides and disables the catalog actions.");
            tabs.SelectedIndex = 0;
            grids[0].SelectedIndex = 0;
            Assert(tools.Visibility == Visibility.Visible && actions.Visibility == Visibility.Visible &&
                search.IsEnabled && copies.IsEnabled && copies.Text == "8",
                "Returning from the map restores the item controls with the selected absolute quantity.");
            tabs.SelectedIndex = 1;
            Assert(copies.Text == "1", "Switching to trinkets resets the number of copies.");
            tabs.SelectedIndex = 2;
            var preview = (Button)window.FindName("PreviewButton");
            foreach (var scene in new[] { QuantityItemSaveContext.Town, QuantityItemSaveContext.Raid, QuantityItemSaveContext.Town })
            {
                Set("_quantitySaveContext", scene);
                typeof(MainWindow).GetMethod("UpdateEnabledState", flags)!.Invoke(window, null);
                Assert(preview.IsEnabled == (scene == QuantityItemSaveContext.Town), "Event preview follows the current town/raid scene.");
            }
            search.Text = "second";
            Assert(grids[2].SelectedItem is null && !preview.IsEnabled,
                "Filtering the active event list must still disable preview when its selection clears.");
            search.Clear();
            grids[2].SelectedIndex = 0;
            Set("_gameRunning", true);
            typeof(MainWindow).GetMethod("UpdateEnabledState", flags)!.Invoke(window, null);
            Assert(!preview.IsEnabled, "Running the game disables event preview.");
            Set("_gameRunning", false);
            Set("_syncReady", false);
            typeof(MainWindow).GetMethod("UpdateEnabledState", flags)!.Invoke(window, null);
            Assert(!preview.IsEnabled, "An unfinished or failed synchronization keeps event preview disabled.");
            Set("_heroCatalog", new HeroClassCatalogResult("base", [0], heroes, [], [], [], []));
            Set("_syncReady", true);
            tabs.SelectedIndex = 3;
            typeof(MainWindow).GetMethod("UpdateInitialQuirkSelectionSummary", flags)!.Invoke(window, null);
            Assert(((Button)window.FindName("InitialQuirksButton")).IsEnabled,
                "Refreshing hero quirks after inserting Events must use the new Heroes tab index.");
            var levelCatalog = new HeroClassCatalogResult("base", [0, 2], heroes, [], [], [], []);
            typeof(MainWindow).GetMethod("PopulateHeroLevels", flags)!.Invoke(window, [levelCatalog]);
            grids[3].SelectedIndex = 0;
            var levels = (ComboBox)window.FindName("HeroLevelComboBox");
            levels.SelectedIndex = 1;
            var warning = (TextBlock)window.FindName("PreviewWarningTextBlock");
            static string Restriction(DataGrid grid) =>
                (string)grid.SelectedItem.GetType().GetProperty("Restriction")!.GetValue(grid.SelectedItem)!;
            Assert(!preview.IsEnabled && warning.Visibility == Visibility.Collapsed && Restriction(grids[3]) == "Fixture level unavailable",
                "A blocked level must disable hero generation and explain the reason.");
            levels.SelectedIndex = 0;
            Assert(preview.IsEnabled && Restriction(grids[3]).Length == 0, "An available level clears the inline warning and re-enables generation.");
            var choiceType = typeof(MainWindow).GetNestedType("HeroLevelChoice", BindingFlags.NonPublic)!;
            var first = Activator.CreateInstance(choiceType, [0, 0])!;
            var second = Activator.CreateInstance(choiceType, [1, 2])!;
            var choices = new ComboBox { ItemsSource = new[] { first, second }, SelectedItem = first };
            var choiceLabel = new TextBlock();
            choiceLabel.SetBinding(TextBlock.TextProperty, new Binding("DisplayName") { Source = first });
            FlushLanguageBindings();
            first.GetType().GetMethod("RefreshLanguage")!.Invoke(first, null);
            choices.SelectedItem = second;
            Assert(ReferenceEquals(choices.SelectedItem, second), "Hero level selection must survive late bindings and language refresh.");
            BindingOperations.ClearBinding(choiceLabel, TextBlock.TextProperty);
            Assert(grids[2].SelectionMode == DataGridSelectionMode.Single, "Events must remain single-select.");
            foreach (var tab in new[] { 0, 1, 3 })
            {
                tabs.SelectedIndex = tab;
                var grid = grids[tab];
                Assert(grid.SelectionMode == DataGridSelectionMode.Extended, "Catalog multi-selection uses WPF Extended.");
                grid.SelectAll();
                search.Text = "second";
                Assert(grid.SelectedItems.Count == 1 && ((TextBlock)window.FindName("SelectionSummary")).Text ==
                    EditorText.Format("MultiSelection_Hidden", 2, 1), "Filtering must report the selected hidden row.");
                typeof(MainWindow).GetMethod("RefreshCatalogRowsPreservingInput", flags)!.Invoke(window, [false, true]);
                search.Clear();
                Assert(grid.SelectedItems.Count == 2, "Rebinding catalogs must restore all selected keys.");
                search.Text = "second";
                typeof(MainWindow).GetMethod("ClearSelection", flags)!.Invoke(window, [grid]);
                search.Clear();
                Assert(grid.SelectedItems.Count == 0 && !preview.IsEnabled, "Clearing removes filtered and visible targets.");
            }
            tabs.SelectedIndex = 0;
            var itemGrid = (CatalogDataGrid)grids[0];
            var range = typeof(MainWindow).GetMethod("SelectCatalogRange", BindingFlags.Static | BindingFlags.NonPublic)!;
            Set("_allItems", Enumerable.Range(1, 9).Select(n => items[0] with { ItemId = $"unit{n}" }).ToArray());
            typeof(MainWindow).GetMethod("ApplyFilter", flags)!.Invoke(window, [true]);
            itemGrid.SelectedIndex = 1;
            search.Text = "unit";
            range.Invoke(null, [itemGrid, 3, false]);
            Assert(itemGrid.SelectedItems.Cast<object>().ToHashSet().SetEquals(itemGrid.Items.Cast<object>().Skip(1).Take(3)) &&
                copies.Text.Length == 0, "Shift after a filter reset must use the clicked key and clear the automatic quantity.");
            itemGrid.SelectedItems.Add(itemGrid.Items[6]);
            range.Invoke(null, [itemGrid, 8, true]);
            Assert(itemGrid.SelectedItems.Count == 6 && new[] { 1, 2, 3, 6, 7, 8 }.All(n => itemGrid.SelectedItems.Contains(itemGrid.Items[n])),
                "Ctrl+Shift must add a second range without selecting the gap.");
            itemGrid.Items.SortDescriptions.Add(new("Id", System.ComponentModel.ListSortDirection.Descending));
            range.Invoke(null, [itemGrid, 0, false]);
            Assert(itemGrid.SelectedItems.Count == 3 && itemGrid.SelectedItems.Contains(itemGrid.Items[2]),
                "Ranges must follow the visible sort order, including a reverse selection.");
            itemGrid.SelectedItems.Remove(itemGrid.Items[2]);
            itemGrid.SelectedItems.Remove(itemGrid.Items[1]);
            Assert(copies.Text == "8", "Returning to one item restores its amount when the input was automatically cleared.");
            itemGrid.SelectedItems.Add(itemGrid.Items[1]);
            copies.Text = "21";
            itemGrid.SelectedItems.Remove(itemGrid.Items[1]);
            Assert(copies.Text == "21", "Reducing the selection must retain a manually typed amount.");
            itemGrid.UnselectAll();
            itemGrid.Items.SortDescriptions.Clear();
            search.Clear();

            // Overlong IDs can yield separate read-only definition and save rows with identical text.
            var overlong = items[0] with { ItemId = new string('r', 64), StorageKind = QuantityItemStorageKind.EstateItems,
                InventoryType = "estate", CurrentAmount = 0 };
            Set("_allItems", new[] { overlong, overlong with { SourcePath = "", Source = "save", CurrentAmount = 3 } });
            typeof(MainWindow).GetMethod("ApplyFilter", flags)!.Invoke(window, [true]);
            itemGrid.SelectedIndex = 1;
            tabs.SelectedIndex = 1;
            tabs.SelectedIndex = 0;
            search.Text = "rrrr";
            Assert(copies.Text == "3" && itemGrid.SelectedItems.Count == 1 && itemGrid.SelectedIndex == 1 && !preview.IsEnabled,
                "A save-only row must stay distinct from its read-only namesake after switching tabs and searching.");
            search.Clear();
            itemGrid.UnselectAll();
            var longTrinket = trinkets[0] with { Id = new string('t', 64) };
            Set("_allItems", new[] { items[0], overlong });
            Set("_allTrinkets", new[] { trinkets[0], longTrinket });
            typeof(MainWindow).GetMethod("ApplyFilter", flags)!.Invoke(window, [false]);
            foreach (var (tab, id, reason) in new[] { (0, overlong.DisplayId, overlong.SaveIdentityIssue),
                         (1, longTrinket.Id, longTrinket.SaveIdentityIssue) })
            {
                tabs.SelectedIndex = tab;
                var grid = grids[tab];
                grid.SelectedIndex = 1;
                Assert(!preview.IsEnabled && warning.Visibility == Visibility.Collapsed && Restriction(grid) == reason,
                    "Single selection shows the original reason only in the row details.");
                search.Text = "first";
                Assert(!preview.IsEnabled && grid.SelectedItems.Count == 0 && warning.Visibility == Visibility.Visible &&
                    warning.Text == $"{id} · {reason}", "A single hidden invalid target still needs a visible warning.");
                search.Clear();
                Assert(!preview.IsEnabled && warning.Visibility == Visibility.Collapsed && Restriction(grid) == reason,
                    "Restoring the row moves the warning back to its details.");
                grid.SelectAll();
                search.Text = "first";
                Assert(!preview.IsEnabled && grid.SelectedItems.Count == 1 && warning.Visibility == Visibility.Visible &&
                    warning.Text == $"{id} · {reason}", "A hidden invalid target must be identified in a multi-selection.");
                search.Clear();
                grid.SelectedItems.Remove(grid.Items[1]);
                Assert(preview.IsEnabled && warning.Visibility == Visibility.Collapsed,
                    "Removing the invalid target must clear the warning and re-enable preview.");
            }
            Console.WriteLine("PASS: WPF item and trinket warnings identify hidden invalid targets and clear on removal.");
            VerifyCatalogRestrictionDetails(window, root, grids, items[0], trinkets[0], heroes[0]);
            Console.WriteLine("PASS: WPF filtered ranges, Ctrl+Shift append, reverse sort, single-item amount, distinct read-only rows and single-event controls.");
        }
        finally { window.Close(); }

        var map = new BattleMapView();
        var host = new Window { Content = map, Left = -20000, Top = -20000, Width = 900, Height = 650,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        var browseAllowed = true;
        var browseChecks = 0;
        var fullChecks = 0;
        map.ProfileBrowseChecking += () => { browseChecks++; return browseAllowed; };
        map.ProfileEditChecking += () => { fullChecks++; return Task.FromResult(false); };
        try
        {
            host.Show();
            typeof(BattleMapView).GetMethod("RenderSnapshot", flags)!.Invoke(map,
                [ViewportSnapshot("fixture", 32, "menu"), false]);
            var cells = (IList)typeof(BattleMapView).GetField("_cells", flags)!.GetValue(map)!;
            var visual = (UIElement)cells[0]!.GetType().GetProperty("Visual")!.GetValue(cells[0])!;
            void RightClick() => visual.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                { RoutedEvent = UIElement.MouseRightButtonUpEvent });
            ContextMenu? OpenMenu() => (ContextMenu?)typeof(BattleMapView).GetField("_activeContextMenu", flags)!.GetValue(map);
            for (var i = 0; i < 4; i++)
            {
                RightClick();
                Assert(OpenMenu() is { IsOpen: true } && fullChecks == 0,
                    "Repeated real right-click events must open the cached menu without full profile checks.");
                map.DismissProfileMenu();
            }
            var actionCount = 0;
            var menuFactory = typeof(BattleMapView).GetMethod("CreateAsyncActionMenuItem", flags)!;
            var icon = Enum.ToObject(menuFactory.GetParameters()[1].ParameterType, 0);
            var item = (MenuItem)menuFactory.Invoke(map, ["Fixture", icon,
                (Func<Task>)(() => { actionCount++; return Task.CompletedTask; })])!;
            for (var i = 0; i < 4; i++) item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(actionCount == 4 && fullChecks == 0 && browseChecks == 8,
                "Choosing menu actions must use the lightweight guard without moving the full scan to each option click.");
            browseAllowed = false;
            RightClick();
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(OpenMenu() is null && actionCount == 4 && fullChecks == 0,
                "A stopped browse guard must block both menu opening and an already-open menu's action.");
            // Invoke the actual write entry with no writable objects. Rejection must
            // return before dereferencing them, so it cannot touch any real save.
            var apply = typeof(BattleMapView).GetMethod("ApplySaveEditAsync", flags)!;
            var args = apply.GetParameters().Select(parameter => parameter.HasDefaultValue ? parameter.DefaultValue : null).ToArray();
            args[4] = BattleMapEditKind.DeleteContent;
            await (Task)apply.Invoke(map, args)!;
            Assert(fullChecks == 1, "Final map application must still perform and honor the full pre-write check.");
            Console.WriteLine("PASS: repeated right-click/action browsing avoids full checks, immediate browse rejection blocks actions, and final map writes retain the full guard.");
        }
        finally
        {
            map.DismissProfileMenu();
            host.Close();
            // Let WPF finish closing the context menus before the standalone test shuts down its dispatcher.
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    }

    private static void VerifyCatalogRestrictionDetails(MainWindow window, string root, DataGrid[] grids,
        QuantityItemDefinition item, TrinketDefinition trinket, HeroClassDefinition hero)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string name, object value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        var tabs = (TabControl)window.FindName("CatalogTabs");
        var preview = (Button)window.FindName("PreviewButton");
        var footer = (TextBlock)window.FindName("PreviewWarningTextBlock");
        var languageOptions = ((Button)window.FindName("LanguageButton")).ContextMenu.Items.OfType<MenuItem>();
        var original = EditorText.Culture.Name;
        void SelectLanguage(string language)
        {
            var option = languageOptions.Single(menu => menu.Tag as string == language);
            option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, option));
            FlushLanguageBindings();
            window.UpdateLayout();
        }

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -20000;
        window.ShowActivated = window.ShowInTaskbar = false;
        window.Width = 1120;
        window.Height = 720;
        window.Show();
        foreach (var grid in grids) grid.UnselectAll();
        var noStorage = new QuantityItemCatalogResult([], [], "fixture");
        var estateItem = item with { StorageKind = QuantityItemStorageKind.EstateItems };
        var wallet = item with { StorageKind = QuantityItemStorageKind.Wallet };
        Assert(estateItem.GetPreviewRestriction(noStorage) == EditorText.Get("CatalogRestriction_EstateStorage") &&
            item.GetPreviewRestriction(noStorage with { SaveContext = QuantityItemSaveContext.Raid }) == EditorText.Get("CatalogRestriction_RaidStorage") &&
            trinket.GetPreviewRestriction(null) == EditorText.Get("CatalogRestriction_TrinketStorage") &&
            wallet.GetPreviewRestriction(noStorage).Length == 0 && estateItem.GetPreviewRestriction(noStorage with { EstateCapacity = 10 }).Length == 0,
            "Unknown storage only restricts entries that need it. An incomplete reference analysis alone must not block editing.");
        Set("_allItems", new[] { item, item with { ItemId = "uncertain", HasProviderConflict = true } });
        Set("_allTrinkets", new[] { trinket,
            trinket with { Id = "needs_buff", HasProviderConflict = true, UnverifiedDependencyKey = "CatalogRestriction_TrinketBuff" },
            trinket with { Id = "unknown", HasProviderConflict = true } });
        Set("_allEvents", new TownEventDefinition[] {
            new("reward", [new("bonus_currency", "missing", 2)], "base", "", false)
                { Currencies = new Dictionary<uint, QuantityItemDefinition>() },
            new("cost", [new("event_cost", "gold", 2)], "base", "", false)
            {
                LocalizedDescription = new(string.Concat(Enumerable.Repeat("用于测试换行的事件说明。", 15)),
                    string.Concat(Enumerable.Repeat("A long event description for testing line wrapping. ", 9)))
            } });
        var blocked = hero with { Id = "camp", GenerationAvailability = [new(0, "Details") { IncompleteCampingSkills = true }] };
        var conflict = hero with { Id = "conflict", HasProviderConflict = true };
        var catalog = new HeroClassCatalogResult("base", [0], [hero, blocked, conflict], [], [], [], []);
        conflict = conflict with { GenerationAvailability = StagecoachHeroCandidateFactory.GetGenerationAvailability(catalog, conflict) };
        Set("_allHeroes", new[] { hero, blocked, conflict });
        Set("_heroCatalog", catalog);
        typeof(MainWindow).GetMethod("RefreshCatalogRowsPreservingInput", flags)!.Invoke(window, [false, true]);
        var cases = new[] { "CatalogRestriction_Item", "CatalogRestriction_TrinketBuff",
            "TownEvent_UnverifiedCurrencies", "CatalogRestriction_CampingSkills" };
        try
        {
            for (var tab = 0; tab < grids.Length; tab++)
            {
                var grid = grids[tab];
                TextBlock? Detail() => grid.ItemContainerGenerator.ContainerFromItem(grid.SelectedItem) is DataGridRow row
                    ? FindDetail(row, "CatalogRestrictionText") : null;
                tabs.SelectedIndex = tab;
                SelectLanguage("en");
                grid.SelectedIndex = 1;
                foreach (var language in new[] { "en", "zh-CN" })
                {
                    SelectLanguage(language);
                    RenderContractWindow(window, new Size(1120, 720), Path.Combine(root, $"restriction-{tab}-{language}.png"));
                    var detail = Detail();
                    Assert(!preview.IsEnabled && footer.Visibility == Visibility.Collapsed &&
                        detail is { IsVisible: true, ActualHeight: > 0 } && detail.Text == "⚠ " + EditorText.Get(cases[tab]),
                        $"{tab}/{language}: the disabled reason must be visible only under the selected row. Found '{detail?.Text}' / '{footer.Text}'.");
                    var viewport = FindViewport(detail!);
                    var bounds = detail!.TransformToAncestor(viewport).TransformBounds(new Rect(detail.RenderSize));
                    Assert(bounds.Top >= -1 && bounds.Bottom <= viewport.ActualHeight + 1 &&
                        bounds.Left >= -1 && bounds.Right <= viewport.ActualWidth + 1,
                        $"{tab}/{language}: restriction at {bounds} clipped by {viewport.RenderSize}.");
                }
                grid.SelectedIndex = 0;
                FlushLanguageBindings();
                window.UpdateLayout();
                Assert(preview.IsEnabled && Detail()?.Visibility == Visibility.Collapsed &&
                    (tab == 2 ? footer.Text == EditorText.Format("TownEvent_SkippedCurrency", "missing") : footer.Visibility == Visibility.Collapsed),
                    $"{tab}: an allowed row clears the restriction without suppressing a skipped reward.");
                if (tab == 1)
                {
                    grid.SelectAll();
                    var filter = (TextBox)window.FindName("SearchTextBox");
                    filter.Text = "first";
                    Assert(!preview.IsEnabled && grid.RowDetailsVisibilityMode == DataGridRowDetailsVisibilityMode.Collapsed &&
                        footer.Text.Contains("needs_buff · " + EditorText.Get("CatalogRestriction_TrinketBuff")) &&
                        footer.Text.Contains("unknown · " + EditorText.Get("CatalogRestriction_Trinket")),
                        "Both filtered-out restrictions must remain visible with their own reasons.");
                    filter.Clear();
                    grid.UnselectAll();
                }
            }
            grids[3].SelectedIndex = 2;
            foreach (var language in new[] { "zh-CN", "en" })
            {
                SelectLanguage(language);
                var row = (DataGridRow)grids[3].ItemContainerGenerator.ContainerFromItem(grids[3].SelectedItem);
                Assert(!preview.IsEnabled && FindDetail(row, "CatalogRestrictionText")?.Text ==
                    "⚠ " + EditorText.Format("StagecoachHeroCandidateFactory_003", conflict.Id),
                    "A preflight failure must follow a language switch without reloading the catalog.");
            }
            var noProfile = hero with
            {
                LevelProfiles = [],
                ProgressionUnsupportedReason = EditorText.Get("HeroClassCatalog_Progression_004")
            };
            var badTree = hero with
            {
                UpgradeTrees = [new("first.armour", HeroUpgradeTreeKind.Armour, []) {
                    UnsupportedReason = EditorText.Get("HeroClassCatalog_Progression_002") }]
            };
            var namedCatalog = catalog with { HeroNames = ["Fixture"] };
            var casesToTranslate = new[] { noProfile, badTree }.Select(h => h with
            {
                GenerationAvailability = StagecoachHeroCandidateFactory.GetGenerationAvailability(namedCatalog, h)
            }).ToArray();
            foreach (var language in new[] { "en", "zh-CN" })
            {
                SelectLanguage(language);
                var reasons = casesToTranslate.Select(h => StagecoachHeroCandidateFactory.GetPreviewRestriction(namedCatalog, h, 0));
                Assert(reasons.SequenceEqual([EditorText.Format("CatalogRestriction_LevelProfile", 0),
                    EditorText.Format("CatalogRestriction_UpgradeTree", "first.armour")]),
                    "Nested upgrade and level diagnostics must not retain the catalog's original language.");
            }

            Set("_quantitySaveContext", QuantityItemSaveContext.Raid);
            grids[3].SelectedIndex = 1;
            grids[3].SelectedItems.Add(grids[3].Items[0]);
            var restrictedId = "camp · " + EditorText.Get("CatalogRestriction_CampingSkills");
            var town = EditorText.Get("TownOnlyOperation");
            Assert(!preview.IsEnabled && footer.Text.Contains(town) && footer.Text.Contains(restrictedId),
                "A raid notice must not hide a restricted class in a multi-selection.");
            grids[3].SelectedItems.Remove(grids[3].Items[0]);
            ((TextBox)window.FindName("SearchTextBox")).Text = "first";
            Assert(!preview.IsEnabled && grids[3].SelectedItems.Count == 0 && footer.Text.Contains(town) && footer.Text.Contains(restrictedId),
                "Filtering out a single restricted class must keep both the class and raid notice visible.");
        }
        finally { SelectLanguage(original); }
        Console.WriteLine("PASS: English and Chinese row restrictions, optional reward warnings and filtered multi-selection.");
    }

    private static void VerifyCatalogFilters(MainWindow window, DataGrid[] grids, QuantityItemDefinition[] items)
    {
        var search = (TextBox)window.FindName("SearchTextBox");
        var hidden = (CheckBox)window.FindName("ShowUnusedItemsCheckBox");
        // Read the public properties used by the grid bindings, independent of the row implementation.
        static string Field(object row, string name) =>
            (string)System.ComponentModel.TypeDescriptor.GetProperties(row)[name]!.GetValue(row)!;
        foreach (var keyword in new[] { "MOD:42", " garden PACK " })
        {
            search.Text = keyword;
            foreach (var grid in new[] { grids[0], grids[1], grids[3] })
                Assert(grid.Items.Count == 1 && Field(grid.Items[0], "Id") == "first" &&
                    Field(grid.Items[0], "Source") == "Garden pack",
                    "The source ID and displayed source must find the same item, trinket and hero.");
        }
        search.Clear();
        Assert(Field(grids[1].Items[0], "LimitDisplay") == EditorText.Get("MainWindow_Presentation_009") &&
            Field(grids[1].Items[1], "LimitDisplay") == EditorText.Get("BattleEncounterSelectionDialog_017"),
            "A zero trinket limit means unlimited and differs from a missing limit.");
        Assert(Field(grids[3].Items[0], "GenerationMode") == EditorText.Get("MainWindow_RowModels_010") &&
            Field(grids[3].Items[1], "GenerationMode") == EditorText.Get("MainWindow_RowModels_011"),
            "Manual and natural hero generation must have different labels.");
        var gridItems = grids[0].Items;
        Assert(Field(gridItems[0], "Location") == EditorText.Get("MainWindow_Presentation_012") &&
            Field(gridItems[0], "InventoryType") == "supply" &&
            Field(gridItems[0], "StackSummary") == EditorText.Get("MainWindow_RowModels_002") + "2" &&
            Field(gridItems[1], "StackSummary") == EditorText.Get("BattleEncounterSelectionDialog_017") &&
            Field(gridItems[0], "ProvisionSummary") == "", "Raid rows distinguish known stacks from unknown limits.");

        var estate = new bool?[] { true, false, null }.Select((provision, index) => items[0] with
        {
            InventoryType = "estate", ItemId = "estate_" + index, StorageKind = QuantityItemStorageKind.EstateItems,
            EstateCanBeProvision = provision, CurrentAmount = 0, ReferenceStatus = QuantityItemReferenceStatus.SuspectedUnused
        });
        var field = typeof(MainWindow).GetField("_allItems", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(window, items.Concat(estate).ToArray());
        hidden.IsChecked = true;
        Assert(gridItems.Count == 3 && gridItems.Cast<object>().All(row =>
                Field(row, "StackSummary") == EditorText.Get("MainWindow_RowModels_001") &&
                Field(row, "Location") == EditorText.Get("MainWindow_Presentation_011")) &&
            gridItems.Cast<object>().Select(row => Field(row, "ProvisionSummary")).SequenceEqual(new[]
            {
                EditorText.Get("MainWindow_RowModels_003"), EditorText.Get("MainWindow_RowModels_004"),
                EditorText.Get("MainWindow_RowModels_005")
            }), "The hidden-only filter must show the three distinct estate provision states and no raid rows.");
        hidden.IsChecked = false;
        Assert(gridItems.Count == 2 && gridItems.Cast<object>().All(row => Field(row, "InventoryType") == "supply"),
            "Clearing the hidden-only filter must return to the visible rows.");
        field.SetValue(window, items);
    }
}
