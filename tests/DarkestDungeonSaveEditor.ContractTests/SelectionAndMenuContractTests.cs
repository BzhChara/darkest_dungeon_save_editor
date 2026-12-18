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
            tabs.SelectedIndex = 4;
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
            Assert(!preview.IsEnabled && warning.Visibility == Visibility.Visible && warning.Text == "Fixture level unavailable",
                "A blocked level must disable hero generation and explain the reason.");
            levels.SelectedIndex = 0;
            Assert(preview.IsEnabled, "An available level re-enables hero generation.");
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
            Console.WriteLine("PASS: actual editor item/trinket/event/hero grids keep one correct edit target through repeated sync restoration, late binding and language refresh.");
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
        finally { map.DismissProfileMenu(); host.Close(); }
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
