using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DarkestDungeonSaveEditor.App;

public partial class MainWindow : Window
{
    private void RefreshCatalogRowsPreservingInput(bool sceneChanged, bool contentChanged)
    {
        if (sceneChanged) _itemKeys.Clear();
        else _itemKeys.IntersectWith(_allItems.Select(ItemSelectionKey));
        var eventId = (EventGrid.SelectedItem as TownEventRow)?.Id;
        if (contentChanged)
        {
            _trinketIds.IntersectWith(_allTrinkets.Select(row => row.Id));
            _heroIds.IntersectWith(_allHeroes.Select(row => row.Id));
        }
        var level = (HeroLevelComboBox.SelectedItem as HeroLevelChoice)?.ResolveLevel;
        var quirks = _selectedInitialQuirkIds;
        var grids = contentChanged ? new[] { ItemGrid, TrinketGrid, EventGrid, HeroGrid } : new[] { ItemGrid };
        var scrolls = grids.Select(grid => FindSyncScrollViewer(grid))
            .Where(scroll => scroll is not null)
            .Select(scroll => (Scroll: scroll!, Vertical: scroll!.VerticalOffset, Horizontal: scroll.HorizontalOffset))
            .ToArray();
        _restoringCatalogSelection = true;
        try
        {
            ApplyFilter(itemsOnly: !contentChanged);
            if (contentChanged)
            {
                EventGrid.SelectedItem = _visibleEvents.FirstOrDefault(row => row.Id == eventId);
                if (_heroCatalog is not null)
                {
                    PopulateHeroLevels(_heroCatalog);
                    HeroLevelComboBox.SelectedItem = _heroLevelChoices.FirstOrDefault(choice => choice.ResolveLevel == level)
                        ?? _heroLevelChoices.FirstOrDefault();
                    _selectedInitialQuirkIds = _heroIds.Count == 0 ? [] : quirks
                        .Where(id => _heroCatalog.InitialQuirks.Any(quirk => quirk.Id.Equals(id, StringComparison.Ordinal)))
                        .ToArray();
                }
            }
            // Even overlapping town/raid items are distinct operations. Do not carry a town target into a backpack.
            if (sceneChanged && CatalogTabs.SelectedIndex == 0) CopiesTextBox.Text = "0";
        }
        finally
        {
            _restoringCatalogSelection = false;
        }
        UpdateCatalogMode();
        var generation = _catalogGeneration;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (generation != _catalogGeneration) return;
            foreach (var (scroll, vertical, horizontal) in scrolls)
            {
                scroll.ScrollToVerticalOffset(vertical);
                scroll.ScrollToHorizontalOffset(horizontal);
            }
        }));
    }

    private static ScrollViewer? FindSyncScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer viewer) return viewer;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            if (FindSyncScrollViewer(VisualTreeHelper.GetChild(parent, index)) is { } child) return child;
        }
        return null;
    }
}
