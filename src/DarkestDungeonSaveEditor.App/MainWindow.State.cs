using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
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
        StopProfileSync();
        _battleMapLogTracker.Reset();
        InvalidatePreparedEdit();
        _catalogProfileDirectory = null;
        _catalogGameSaveSha256 = null;
        _catalogEstateSaveSha256 = null;
        _catalogQuantitySaveSha256 = null;
        _quantitySaveContext = QuantityItemSaveContext.Town;
        if (ItemTab is not null)
        {
            LocalizedUi.Set(ItemTab, HeaderedContentControl.HeaderProperty, () => EditorText.Get("MainWindow_State_001"));
        }
        _allItems = [];
        _allTrinkets = [];
        _allHeroes = [];
        _allEvents = [];
        _visibleEvents.Clear();
        if (EventGrid is not null) EventGrid.SelectedItem = null;
        _selectedInitialQuirkIds = [];
        _heroCatalog = null;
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
        _preparedHeroCandidatePreview = null;
        _editService = null;
        if (ApplyButton is not null)
        {
            ApplyButton.IsEnabled = false;
        }
        if (PreviewSummaryTextBlock is not null)
        {
            PreviewSummaryTextBlock.Text = string.Empty;
        }
        if (PreviewWarningTextBlock is not null)
        {
            PreviewWarningTextBlock.Text = string.Empty;
            PreviewWarningTextBlock.Visibility = Visibility.Collapsed;
        }
        UpdateHeroGenerationAvailability();
        UpdateInventoryIdentityWarning();
        UpdateEventAvailability();
    }

    private string SelectedInventoryIdentityIssue => CatalogTabs?.SelectedIndex switch
    {
        0 when ItemGrid?.SelectedItem is ItemRow row => row.Definition.SaveIdentityIssue,
        1 when TrinketGrid?.SelectedItem is TrinketRow row => row.Definition.SaveIdentityIssue,
        _ => string.Empty
    };

    private void UpdateInventoryIdentityWarning()
    {
        if (PreviewWarningTextBlock is not null && SelectedInventoryIdentityIssue is { Length: > 0 } issue)
        {
            PreviewWarningTextBlock.Text = issue;
            PreviewWarningTextBlock.Visibility = Visibility.Visible;
        }
    }

    private HeroGenerationAvailability? SelectedHeroGenerationAvailability =>
        HeroGrid?.SelectedItem is HeroRow hero && HeroLevelComboBox?.SelectedItem is HeroLevelChoice level
            ? hero.Definition.GenerationAvailability.SingleOrDefault(item => item.ResolveLevel == level.ResolveLevel)
            : null;

    private void UpdateHeroGenerationAvailability()
    {
        if (CatalogTabs?.SelectedIndex != HeroTabIndex || PreviewButton is null || PreviewWarningTextBlock is null)
        {
            return;
        }

        var availability = SelectedHeroGenerationAvailability;
        PreviewButton.IsEnabled = CatalogTabs.IsEnabled && CanPreviewCurrentTab();
        if (_quantitySaveContext != QuantityItemSaveContext.Town)
        {
            PreviewWarningTextBlock.Text = EditorText.Get("TownOnlyOperation");
            PreviewWarningTextBlock.Visibility = Visibility.Visible;
        }
        else if (availability is { CanGenerate: false })
        {
            PreviewWarningTextBlock.Text = availability.UnavailableReason;
            PreviewWarningTextBlock.Visibility = Visibility.Visible;
        }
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
        var isBattleTab = CatalogTabs.SelectedIndex == BattleTabIndex;
        PathInputsBorder.IsEnabled = !busy && !_gameRunning;
        CatalogTabs.IsEnabled = !busy;
        SearchTextBox.IsEnabled = !busy && !isBattleTab;
        BattleMapPanel.IsEnabled = !busy && _syncReady && !_gameRunning;
        QuestBoardPanel.IsEnabled = BattleMapPanel.IsEnabled && _catalogProfileDirectory is not null;
        UpdateQuestBoardMode();
        ShowUnusedItemsCheckBox.IsEnabled = !busy &&
            CatalogTabs.SelectedIndex == 0 && _allItems.Count > 0;
        CopiesTextBox.IsEnabled = !busy && !_gameRunning && CatalogTabs.SelectedIndex is 0 or 1;
        HeroLevelComboBox.IsEnabled = !busy && !_gameRunning &&
            CatalogTabs.SelectedIndex == HeroTabIndex &&
            _heroCatalog is not null &&
            HeroGrid.SelectedItem is HeroRow;
        InitialQuirksButton.IsEnabled = !busy && _syncReady && !_gameRunning &&
            CatalogTabs.SelectedIndex == HeroTabIndex &&
            _heroCatalog is not null &&
            HeroGrid.SelectedItem is HeroRow;
        PreviewButton.IsEnabled = !busy && CanPreviewCurrentTab();
        UpdateInventoryIdentityWarning();
        UpdateEventAvailability();
        ApplyButton.IsEnabled = !busy && _syncReady && !_gameRunning &&
            (_preparedQuantityItemEdit is not null ||
             _preparedTrinketEdit is not null ||
             _preparedHeroEdit is not null || _preparedTownEventEdit is not null);
    }

    private async Task<SaveProfile> GetPreviewProfileAsync(
        string profileDirectory,
        bool requireCurrentQuantitySnapshot,
        bool requireCurrentEstateSnapshot,
        CancellationToken token)
    {
        var gameHash = _catalogGameSaveSha256;
        if (_catalogProfileDirectory is null || gameHash is null ||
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

        var loadedProfile = _activeContentSnapshot?.Profile;
        var expectedInRaid = _quantitySaveContext == QuantityItemSaveContext.Raid;
        var quantityHash = _catalogQuantitySaveSha256;
        var estateHash = _catalogEstateSaveSha256;
        var (selectedProfile, errorKey) = await Task.Run(() =>
        {
            var selected = SteamDiscovery.OpenProfile(profileDirectory);
            return (selected, CheckSaveHashes(loadedProfile ?? selected));
        }, token);
        token.ThrowIfCancellationRequested();
        if (errorKey is not null)
        {
            RequestProfileSync();
            throw new InvalidOperationException(EditorText.Get(errorKey));
        }
        return selectedProfile;

        string? CheckSaveHashes(SaveProfile profile)
        {
            if (!ProfileCatalogSnapshotReader.HashesEqual(fileHashes, ProfileCatalogSnapshotReader.CaptureHashes(profile)))
                return "MainWindow_State_005";
            if (!MatchesHash(Path.Combine(profile.ProfileDirectory, "persist.game.json"), gameHash))
                return "MainWindow_State_006";
            // Town saves may retain an old expedition. Check the file supplying the displayed quantities.
            if (requireCurrentQuantitySnapshot && !MatchesHash(expectedInRaid ? profile.RaidSavePath : profile.EstateSavePath, quantityHash))
                return "MainWindow_State_007";
            if (requireCurrentEstateSnapshot && !MatchesHash(profile.EstateSavePath, estateHash))
                return "MainWindow_State_008";
            return null;
        }

        static bool MatchesHash(string path, string? expected) => expected is not null && File.Exists(path) &&
            ComputeSha256(path).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private bool CanPreviewCurrentTab()
    {
        if (_catalogProfileDirectory is null || !_syncReady || IsBusy || _gameRunning)
        {
            return false;
        }

        return CatalogTabs.SelectedIndex switch
        {
            0 => ItemGrid.SelectedItem is ItemRow && SelectedInventoryIdentityIssue.Length == 0,
            1 => TrinketGrid.SelectedItem is TrinketRow && SelectedInventoryIdentityIssue.Length == 0,
            EventTabIndex => _quantitySaveContext == QuantityItemSaveContext.Town &&
                EventGrid.SelectedItem is TownEventRow row && TownEventAvailability.UnavailableReason(row.Definition).Length == 0,
            HeroTabIndex => _quantitySaveContext == QuantityItemSaveContext.Town && _heroCatalog is not null &&
                 SelectedHeroGenerationAvailability is { CanGenerate: true },
            _ => false
        };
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
        var isBattleTab = CatalogTabs.SelectedIndex == BattleTabIndex;
        // Keep the filter and amount fields aligned across items, trinkets and events.
        CatalogValueLabelColumn.Width = isHeroTab ? GridLength.Auto : new GridLength(110);
        CatalogValueColumn.Width = isHeroTab ? new GridLength(2, GridUnitType.Star) : new GridLength(116);
        CatalogValueColumn.MinWidth = isHeroTab ? 190 : 116;
        CatalogToolsPanel.Visibility = isBattleTab ? Visibility.Collapsed : Visibility.Visible;
        CatalogActionPanel.Visibility = isBattleTab ? Visibility.Collapsed : Visibility.Visible;
        // Long event effects and quest warnings must leave the selection list usable.
        PreviewSummaryScroll.MaxHeight = isEventTab ? 58 : double.PositiveInfinity;
        PreviewWarningScroll.MaxHeight = isEventTab ? 76 : double.PositiveInfinity;
        PreviewButton.Content = isEventTab ? EditorText.Get("TownEvent_Preview") : isHeroTab
            ? EditorText.Get("MainWindow_State_009")
            : isItemTab
                ? EditorText.Get("MainWindow_State_010")
                : EditorText.Get("MainWindow_State_011");
        CopiesLabel.Text = isItemTab ? EditorText.Get("MainWindow_State_012") : EditorText.Get("MainWindow_State_013");
        CopiesLabel.Visibility = isHeroTab || isBattleTab || isEventTab ? Visibility.Collapsed : Visibility.Visible;
        CopiesTextBox.Visibility = isHeroTab || isBattleTab || isEventTab ? Visibility.Collapsed : Visibility.Visible;
        HeroLevelLabel.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        HeroLevelComboBox.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        HeroLevelComboBox.IsEnabled = isHeroTab &&
            _heroCatalog is not null &&
            HeroGrid.SelectedItem is HeroRow;
        InitialQuirksButton.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        ShowUnusedItemsCheckBox.Visibility = isItemTab ? Visibility.Visible :
            isHeroTab || isBattleTab ? Visibility.Collapsed : Visibility.Hidden;
        ShowUnusedItemsCheckBox.IsEnabled = isItemTab && _allItems.Count > 0 && CatalogTabs.IsEnabled;
        ShowUnusedItemsCheckBox.Content =
            EditorText.Format("MainWindow_State_014", _allItems.Count(item => item.IsHiddenByDefault));
        InitialQuirkSelectionSummaryTextBlock.Visibility = isHeroTab ? Visibility.Visible : Visibility.Collapsed;
        InitialQuirksButton.IsEnabled = isHeroTab &&
            _heroCatalog is not null &&
            HeroGrid.SelectedItem is HeroRow;
        UpdateInitialQuirkSelectionSummary();
        UpdateEnabledState();
        UpdateHeroGenerationAvailability();
    }

}
