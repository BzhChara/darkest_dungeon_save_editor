using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.Core;
using Microsoft.Win32;

namespace DarkestDungeonSaveEditor.App;

public partial class MainWindow : Window
{
    private void InputPath_TextChanged(object sender, TextChangedEventArgs e) => InvalidateCatalog();

    private void InvalidateCatalog()
    {
        _initialQuirkPicker.Dismiss();
        _rosterDialog.Dismiss();
        StopProfileSync();
        _battleMapLogTracker.Reset();
        InvalidatePreparedEdit();
        _catalogProfileDirectory = null;
        _quantitySaveContext = QuantityItemSaveContext.Town;
        if (ItemTab is not null)
        {
            LocalizedUi.Set(ItemTab, HeaderedContentControl.HeaderProperty, () => EditorText.Get("MainWindow_State_001"));
        }
        _itemKeys.Clear();
        _trinketIds.Clear();
        _heroIds.Clear();
        _allItems = [];
        _allTrinkets = [];
        _allHeroes = [];
        _allEvents = [];
        _visibleEvents.Clear();
        if (EventGrid is not null) EventGrid.SelectedItem = null;
        _selectedInitialQuirkIds = [];
        _heroCatalog = null;
        RosterPanel?.SetRoster(null);
        _trinketStorage = null;
        _raidInventoryStorage = null;
        _activeContentSnapshot = null;
        _heroLevelChoices.Clear();
        _visibleItems.Clear();
        _visibleTrinkets.Clear();
        _visibleHeroes.Clear();
        if (ItemGrid is not null)
        {
            ItemGrid.SelectedItem = null;
        }
        if (TrinketGrid is not null)
        {
            TrinketGrid.SelectedItem = null;
        }
        if (HeroGrid is not null)
        {
            HeroGrid.SelectedItem = null;
        }
        if (ShowUnusedItemsCheckBox is not null)
        {
            ShowUnusedItemsCheckBox.IsChecked = false;
            ShowUnusedItemsCheckBox.Content = EditorText.Get("MainWindow_State_002");
        }
        if (BattleMapPanel is not null)
        {
            BattleMapPanel.ClearProfile();
        }
        if (PreviewButton is not null)
        {
            PreviewButton.IsEnabled = false;
        }
        UpdateInitialQuirkSelectionSummary();
        UpdateSelectionSummary();
        UpdateEnabledState();
    }

    private void InvalidatePreparedEdit()
    {
        unchecked
        {
            _editRevision++;
        }
        _preparedQuantityItemEdit = null;
        _preparedTrinketEdit = null;
        _preparedHeroEdit = null;
        _preparedTownEventEdit = null;
        _editService = null;
        if (ApplyButton is not null)
        {
            ApplyButton.IsEnabled = false;
        }
        if (PreviewSummaryTextBlock is not null)
        {
            PreviewSummaryTextBlock.Text = string.Empty;
        }
        UpdateCatalogAvailability();
    }

    private void UpdateCatalogAvailability()
    {
        if (CatalogTabs is null || PreviewButton is null || PreviewWarningTextBlock is null) return;

        var tab = CatalogTabs.SelectedIndex;
        var grid = CurrentCatalogGrid;
        var selectedEvent = tab == EventTabIndex ? EventGrid?.SelectedItem as TownEventRow : null;
        var count = grid is not null ? SelectedKeys(grid).Count : selectedEvent is null ? 0 : 1;
        var row = count == 1 ? grid?.SelectedItem as CatalogRow ?? selectedEvent : null;
        var townOnly = tab is EventTabIndex or HeroTabIndex && _quantitySaveContext != QuantityItemSaveContext.Town;
        var restriction = count > 0 ? SelectionRestriction(selectedEvent, row is null) : string.Empty;

        PreviewButton.IsEnabled = !IsBusy && _syncReady && !_gameRunning && _catalogProfileDirectory is not null &&
            count > 0 && !townOnly && (tab != HeroTabIndex || _heroCatalog is not null) && restriction.Length == 0;
        row?.SetRestriction(restriction);

        // A prepared preview owns its warnings until the selection or input changes.
        if (_preparedQuantityItemEdit is not null || _preparedTrinketEdit is not null || _preparedHeroEdit is not null)
            return;

        var warning = row is null ? restriction : string.Empty;
        if (townOnly)
        {
            var townNotice = EditorText.Get("TownOnlyOperation");
            warning = warning.Length == 0 ? townNotice : townNotice + Environment.NewLine + warning;
        }
        else if (tab == EventTabIndex && restriction.Length == 0)
            warning = EventPreviewWarning(selectedEvent);
        if (PreviewWarningTextBlock.Text != warning) PreviewWarningScroll.ScrollToTop();
        PreviewWarningTextBlock.Text = warning;
        PreviewWarningTextBlock.Visibility = warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private string SelectionRestriction(TownEventRow? selectedEvent, bool includeIds)
    {
        if (selectedEvent is not null) return TownEventAvailability.UnavailableReason(selectedEvent.Definition);

        // Multi-selection collapses details. The full selection also includes rows hidden by the filter.
        IEnumerable<(string Id, string Reason)> entries = CatalogTabs.SelectedIndex switch
        {
            0 => ChosenItems.Select(item => (item.DisplayId, item.GetPreviewRestriction(_catalogSnapshotReader?.CurrentSnapshot?.QuantityItems))),
            1 => ChosenTrinkets.Select(trinket => (trinket.Id, trinket.GetPreviewRestriction(_trinketStorage))),
            HeroTabIndex when _heroCatalog is { } catalog && HeroLevelComboBox?.SelectedItem is HeroLevelChoice level =>
                ChosenHeroes.Select(hero => (hero.Id, StagecoachHeroCandidateFactory.GetPreviewRestriction(catalog, hero, level.ResolveLevel))),
            HeroTabIndex => ChosenHeroes.Select(hero => (hero.Id, EditorText.Get("MainWindow_Presentation_001"))),
            _ => []
        };
        if (!includeIds) return entries.FirstOrDefault().Reason ?? string.Empty;
        return string.Join(Environment.NewLine, entries.Where(entry => entry.Reason.Length > 0)
            .GroupBy(entry => entry.Reason, entry => entry.Id)
            .Select(group => $"{string.Join(EditorText.Get("Text_ListSeparator"), group)} · {group.Key}"));
    }

    private void SetBusy(bool busy)
    {
        if (busy) unchecked { _catalogOperationGeneration++; }
        _busyDepth = busy ? _busyDepth + 1 : Math.Max(0, _busyDepth - 1);
        UpdateEnabledState();
        if (!IsProfileOperationBusy && _syncRequested) _ = DrainProfileSyncAsync();
    }

    private void UpdateEnabledState()
    {
        if (CatalogTabs is null || BattleMapPanel is null) return;
        var busy = IsBusy;
        var isPanel = BattleTab?.IsSelected == true || RosterTab?.IsSelected == true;
        PathInputsBorder.IsEnabled = !busy && !_gameRunning;
        CatalogTabs.IsEnabled = !busy;
        SearchTextBox.IsEnabled = !busy && !isPanel;
        BattleMapPanel.IsEnabled = !busy && _syncReady && !_gameRunning;
        QuestBoardPanel.IsEnabled = BattleMapPanel.IsEnabled && _catalogProfileDirectory is not null;
        UpdateQuestBoardMode();
        ShowUnusedItemsCheckBox.IsEnabled = !busy &&
            CatalogTabs.SelectedIndex == 0 && _allItems.Count > 0;
        CopiesTextBox.IsEnabled = !busy && !_gameRunning && CatalogTabs.SelectedIndex is 0 or 1;
        HeroLevelComboBox.IsEnabled = !busy && !_gameRunning &&
            CatalogTabs.SelectedIndex == HeroTabIndex &&
            _heroCatalog is not null &&
            _heroIds.Count > 0;
        InitialQuirksButton.IsEnabled = !busy && _syncReady && !_gameRunning &&
            CatalogTabs.SelectedIndex == HeroTabIndex &&
            _heroCatalog is not null &&
            _heroIds.Count > 0;
        UpdateCatalogAvailability();
        ApplyButton.IsEnabled = !busy && _syncReady && !_gameRunning &&
            (_preparedQuantityItemEdit is not null ||
             _preparedTrinketEdit is not null ||
             _preparedHeroEdit is not null || _preparedTownEventEdit is not null);
    }

    private async Task<SaveProfile> GetPreviewProfileAsync(string profileDirectory, CancellationToken token)
    {
        var loadedProfile = _activeContentSnapshot?.Profile;
        if (_catalogProfileDirectory is null || loadedProfile is null ||
            (_allItems.Count == 0 && _allTrinkets.Count == 0 && _heroCatalog is null))
        {
            throw new InvalidOperationException(EditorText.Get("MainWindow_State_003"));
        }

        if (!SteamDiscovery.NormalizeProfileDirectory(profileDirectory)
                .Equals(_catalogProfileDirectory, StringComparison.OrdinalIgnoreCase))
        {
            InvalidateCatalog();
            throw new InvalidOperationException(EditorText.Get("MainWindow_State_004"));
        }

        var fileHashes = _catalogFileHashes;
        if (!_syncReady || fileHashes is null)
        {
            RequestProfileSync();
            throw new InvalidOperationException(EditorText.Get("MainWindow_State_005"));
        }

        var selectedProfile = await Task.Run(() =>
        {
            var selected = SteamDiscovery.OpenProfile(profileDirectory);
            // Use the published raid_save route, including when the expedition is in a subdirectory.
            var current = ProfileCatalogSnapshotReader.CaptureHashes(loadedProfile);
            return ProfileCatalogSnapshotReader.HashesEqual(fileHashes, current) ? selected : null;
        }, token);
        token.ThrowIfCancellationRequested();
        if (selectedProfile is null)
        {
            RequestProfileSync();
            throw new InvalidOperationException(EditorText.Get("MainWindow_State_005"));
        }
        return selectedProfile;
    }

    private void UpdateCatalogMode()
    {
        if (PreviewButton is null || CopiesTextBox is null || CopiesLabel is null ||
            CatalogToolsPanel is null || CatalogActionPanel is null)
        {
            return;
        }

        var isItemTab = CatalogTabs.SelectedIndex == 0;
        var isEventTab = CatalogTabs.SelectedIndex == EventTabIndex;
        var isHeroTab = CatalogTabs.SelectedIndex == HeroTabIndex;
        var isPanel = BattleTab?.IsSelected == true || RosterTab?.IsSelected == true;
        // Keep the filter and amount fields aligned across items, trinkets and events.
        CatalogValueLabelColumn.Width = isHeroTab ? GridLength.Auto : new GridLength(110);
        CatalogValueColumn.Width = isHeroTab ? new GridLength(2, GridUnitType.Star) : new GridLength(116);
        CatalogValueColumn.MinWidth = isHeroTab ? 190 : 116;
        CatalogToolsPanel.Visibility = isPanel ? Visibility.Collapsed : Visibility.Visible;
        CatalogActionPanel.Visibility = isPanel ? Visibility.Collapsed : Visibility.Visible;
        UpdateSelectionSummary();
        PreviewButton.ToolTip = CurrentCatalogGrid is null ? null : EditorText.Get("MultiSelection_Hint");
        PreviewButton.Content = isEventTab ? EditorText.Get("TownEvent_Preview") : isHeroTab
            ? EditorText.Get("MainWindow_State_009")
            : isItemTab
                ? EditorText.Get("MainWindow_State_010")
                : EditorText.Get("MainWindow_State_011");
        CopiesLabel.Text = isItemTab ? EditorText.Get("MainWindow_State_012") : EditorText.Get("MainWindow_State_013");
        CopiesLabel.Visibility = isHeroTab || isPanel || isEventTab ? Visibility.Collapsed : Visibility.Visible;
        CopiesTextBox.Visibility = isHeroTab || isPanel || isEventTab ? Visibility.Collapsed : Visibility.Visible;
        HeroLevelLabel.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        HeroLevelComboBox.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        HeroLevelComboBox.IsEnabled = isHeroTab &&
            _heroCatalog is not null &&
            _heroIds.Count > 0;
        InitialQuirksButton.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        ShowUnusedItemsCheckBox.Visibility = isItemTab ? Visibility.Visible :
            isHeroTab || isPanel ? Visibility.Collapsed : Visibility.Hidden;
        ShowUnusedItemsCheckBox.IsEnabled = isItemTab && _allItems.Count > 0 && CatalogTabs.IsEnabled;
        ShowUnusedItemsCheckBox.Content =
            EditorText.Format("MainWindow_State_014", _allItems.Count(item => item.IsHiddenByDefault));
        InitialQuirkSelectionSummaryTextBlock.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        InitialQuirksButton.IsEnabled = isHeroTab &&
            _heroCatalog is not null &&
            _heroIds.Count > 0;
        UpdateInitialQuirkSelectionSummary();
        UpdateEnabledState();
    }

}
