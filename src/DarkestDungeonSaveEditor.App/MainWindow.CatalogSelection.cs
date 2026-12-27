using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class MainWindow
{
    // Rows get replaced by filtering and synchronization. Always resolve the keys
    // against the current catalog, including selected rows outside the filter.
    private bool _itemAmountAutofilled;
    private readonly HashSet<string> _itemKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trinketIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _heroIds = new(StringComparer.Ordinal);
    // A read-only save entry can have the same text as an overlong definition ID.
    private static string ItemSelectionKey(QuantityItemDefinition item) =>
        item.IsSaveOnly ? "save:" + item.CatalogKey : item.CatalogKey;

    private IEnumerable<QuantityItemDefinition> ChosenItems => _allItems.Where(item => _itemKeys.Contains(ItemSelectionKey(item)));
    private IEnumerable<TrinketDefinition> ChosenTrinkets => _allTrinkets.Where(item => _trinketIds.Contains(item.Id));
    private IEnumerable<HeroClassDefinition> ChosenHeroes => _allHeroes.Where(hero => _heroIds.Contains(hero.Id));

    private CatalogDataGrid? CurrentCatalogGrid => CatalogTabs?.SelectedIndex switch
    {
        0 => ItemGrid,
        1 => TrinketGrid,
        HeroTabIndex => HeroGrid,
        _ => null
    };

    private HashSet<string> SelectedKeys(DataGrid grid) =>
        grid == ItemGrid ? _itemKeys : grid == TrinketGrid ? _trinketIds : _heroIds;

    private static string KeyOf(object row) => row switch
    {
        ItemRow item => ItemSelectionKey(item.Definition),
        TrinketRow trinket => trinket.Id,
        HeroRow hero => hero.Id,
        _ => throw new ArgumentException(nameof(row))
    };

    private void RebindRows<T>(CatalogDataGrid grid, ObservableCollection<T> rows, IEnumerable<T> filtered) where T : LocalizedRow
    {
        var restoring = _restoringCatalogSelection;
        _restoringCatalogSelection = true;
        try
        {
            var selected = SelectedKeys(grid);
            rows.Clear();
            foreach (var row in filtered) rows.Add(row);
            if (selected.Count == 0) grid.RangeAnchor = null;
            else grid.SelectRows(rows.Where(row => selected.Contains(KeyOf(row))));
            UpdateRowDetails(grid, selected.Count);
        }
        finally { _restoringCatalogSelection = restoring; }
    }

    private static void UpdateRowDetails(DataGrid grid, int count) =>
        grid.RowDetailsVisibilityMode = count > 1
            ? DataGridRowDetailsVisibilityMode.Collapsed : DataGridRowDetailsVisibilityMode.VisibleWhenSelected;

    private void UpdateSelectionSummary()
    {
        if (SelectionSummary is null) return;
        var grid = CurrentCatalogGrid;
        var total = grid is null ? 0 : SelectedKeys(grid).Count;
        var hidden = total - (grid?.SelectedItems.Count ?? 0);
        SelectionSummary.Visibility = total > 1 || hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionSummary.Text = hidden > 0 ? EditorText.Format("MultiSelection_Hidden", total, hidden)
            : EditorText.Format("MultiSelection_Count", total);
        var limited = total > 1 || CatalogTabs.SelectedIndex == EventTabIndex;
        PreviewSummaryScroll.MaxHeight = limited ? 58 : double.PositiveInfinity;
        PreviewWarningScroll.MaxHeight = limited ? 76 : double.PositiveInfinity;
    }

    private void CatalogGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoringCatalogSelection || sender is not CatalogDataGrid grid || e.OriginalSource != grid) return;
        var keys = SelectedKeys(grid);
        var previous = keys.Count;
        foreach (var row in e.RemovedItems) keys.Remove(KeyOf(row));
        var retained = keys.Count > 0;
        foreach (var row in e.AddedItems) keys.Add(KeyOf(row));
        if (keys.Count == 0) grid.RangeAnchor = null;
        else if (e.AddedItems.Count == 1 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            grid.RangeAnchor = KeyOf(e.AddedItems[0]!);
        UpdateRowDetails(grid, keys.Count);
        if (grid == HeroGrid && !retained) _selectedInitialQuirkIds = [];
        if (grid == CurrentCatalogGrid)
        {
            if (grid == ItemGrid && keys.Count == 1 && (!retained || CopiesTextBox.Text.Length == 0))
                FillSingleItemAmount();
            else if (grid == ItemGrid && keys.Count > 1 && (!retained || previous == 1 && _itemAmountAutofilled))
                CopiesTextBox.Clear();
            else if (grid == TrinketGrid && !retained) CopiesTextBox.Text = "1";
        }
        InvalidatePreparedEdit();
        UpdateCatalogMode();
        RevealSelectedRestriction(grid);
    }

    private void RevealSelectedRestriction(DataGrid grid)
    {
        if (_restoringCatalogSelection || !grid.IsVisible ||
            grid.RowDetailsVisibilityMode == DataGridRowDetailsVisibilityMode.Collapsed ||
            grid.SelectedItem is not CatalogRow { Restriction.Length: > 0 } item) return;

        // The detail line expands below the cell after selection. Scroll only on user input,
        // never when a row is recycled or the catalog restores its previous scroll position.
        _ = grid.Dispatcher.InvokeAsync(() =>
        {
            if (grid.IsVisible && grid.SelectedItem == item && item.Restriction.Length > 0 &&
                grid.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow { DetailsVisibility: Visibility.Visible } row)
            {
                // Long event descriptions can exceed the viewport. Target the bottom edge
                // where the restriction ends instead of asking WPF to reveal the entire row.
                row.BringIntoView(new Rect(0, Math.Max(0, row.ActualHeight - 1), 1, 1));
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void FillSingleItemAmount()
    {
        CopiesTextBox.Text = ChosenItems.Single().CurrentAmount.ToString(CultureInfo.InvariantCulture);
        _itemAmountAutofilled = true;
    }

    private void CatalogGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var grid = (CatalogDataGrid)sender;
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(grid, source) is not DataGridRow row) return;

        var append = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!append) DropFilteredSelection(grid);
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            grid.RangeAnchor = KeyOf(row.Item);
            return; // Native single selection and Ctrl toggle.
        }

        var target = row.GetIndex();
        if (target < 0) return;
        grid.Focus();
        grid.CurrentItem = row.Item;
        SelectCatalogRange(grid, target, append);
        e.Handled = true;
    }

    private static void SelectCatalogRange(CatalogDataGrid grid, int target, bool append)
    {
        // Items is in display order, including any user-selected sort.
        var rows = grid.Items.Cast<object>().ToArray();
        var start = Array.FindIndex(rows, row => KeyOf(row) == grid.RangeAnchor);
        if (start < 0)
        {
            start = target;
            grid.RangeAnchor = KeyOf(rows[target]);
        }
        grid.SelectRows(rows[Math.Min(start, target)..(Math.Max(start, target) + 1)], append);
    }

    private void CatalogGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var grid = (CatalogDataGrid)sender;
        if (e.Key == Key.Escape)
        {
            ClearSelection(grid);
            e.Handled = true;
        }
        else if ((e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) ||
                 (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) &&
                  e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown))
            DropFilteredSelection(grid);
    }

    private void DropFilteredSelection(CatalogDataGrid grid)
    {
        var keys = SelectedKeys(grid);
        if (keys.Count <= grid.SelectedItems.Count) return;
        keys.IntersectWith(grid.SelectedItems.Cast<object>().Select(KeyOf));
        if (keys.Count == 0) grid.RangeAnchor = null;
        if (grid == HeroGrid && keys.Count == 0) _selectedInitialQuirkIds = [];
        if (grid == ItemGrid && keys.Count == 1 && CopiesTextBox.Text.Length == 0) FillSingleItemAmount();
        UpdateRowDetails(grid, keys.Count);
        InvalidatePreparedEdit();
        UpdateCatalogMode();
    }

    private void ClearSelection(CatalogDataGrid grid)
    {
        grid.RangeAnchor = null;
        grid.UnselectAll();
        DropFilteredSelection(grid);
    }
}
