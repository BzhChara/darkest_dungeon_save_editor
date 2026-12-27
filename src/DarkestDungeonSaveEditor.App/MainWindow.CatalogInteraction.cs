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
    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter();
        UpdateSelectionSummary();
        UpdateCatalogAvailability();
    }

    private void ShowUnusedItemsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        InvalidatePreparedEdit();
        ApplyFilter(itemsOnly: true);
        UpdateSelectionSummary();
        UpdateCatalogAvailability();
    }

    private void ApplyFilter(bool itemsOnly = false)
    {
        var keyword = SearchTextBox.Text.Trim();
        var showHiddenItemsOnly = ShowUnusedItemsCheckBox.IsChecked == true;
        var filteredItems = _allItems.Where(definition =>
            definition.IsHiddenByDefault == showHiddenItemsOnly &&
            (string.IsNullOrWhiteSpace(keyword) ||
             definition.DisplayId.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
             definition.InventoryType.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
             definition.LocalizedName.Chinese.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
             definition.LocalizedName.English.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
             definition.Source.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
             definition.SourceLabel.Contains(keyword, StringComparison.OrdinalIgnoreCase)));

        RebindRows(ItemGrid, _visibleItems, filteredItems.Select(d => new ItemRow(d)));

        if (itemsOnly) return;

        var filteredTrinkets = _allTrinkets.Where(definition =>
            string.IsNullOrWhiteSpace(keyword) ||
            definition.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.LocalizedName.Chinese.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.LocalizedName.English.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.Rarity.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.Source.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.SourceLabel.Contains(keyword, StringComparison.OrdinalIgnoreCase));

        RebindRows(TrinketGrid, _visibleTrinkets, filteredTrinkets.Select(d => new TrinketRow(d)));

        FilterEvents(keyword);
        var filteredHeroes = _allHeroes.Where(definition =>
            string.IsNullOrWhiteSpace(keyword) ||
            definition.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.LocalizedName.Chinese.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.LocalizedName.English.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.Source.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.SourceLabel.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            definition.RecruitEvents.Any(item => item.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
            definition.RuntimeQuirkSignals.Any(item => item.QuirkId.Contains(keyword, StringComparison.OrdinalIgnoreCase)));

        RebindRows(HeroGrid, _visibleHeroes, filteredHeroes.Select(d => new HeroRow(d)));
    }

    private void CopiesTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _itemAmountAutofilled = false;
        InvalidatePreparedEdit();
    }

    private void SelectAllTextOnFirstClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.IsKeyboardFocusWithin)
        {
            return;
        }

        e.Handled = true;
        _ = textBox.Focus();
        textBox.SelectAll();
    }

    private void SelectAllTextOnKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            textBox.SelectAll();
        }
    }

    private void HeroLevelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        InvalidatePreparedEdit();
        RevealSelectedRestriction(HeroGrid);
    }

    private readonly ProfileSelectionDialog _initialQuirkPicker = new();

    private void SelectInitialQuirks_Click(object sender, RoutedEventArgs e)
    {
        if (_catalogCloseRequested || ObserveGameProcess() || !InitialQuirksButton.IsEnabled) return;
        if (_heroIds.Count == 0 || _heroCatalog is null)
        {
            AppendStatus(EditorText.Get("MainWindow_CatalogInteraction_001"), level: DiagnosticLogLevel.Warning);
            return;
        }

        var catalog = _heroCatalog;
        try
        {
            var dialog = new InitialQuirkSelectionDialog(
                _heroCatalog,
                ChosenHeroes.ToArray(),
                GetSelectedHeroLevel(),
                _selectedInitialQuirkIds)
            {
                Owner = this
            };
            if (!_initialQuirkPicker.Show(dialog) || ObserveGameProcess() || _catalogCloseRequested)
            {
                return;
            }

            if (!ReferenceEquals(catalog, _heroCatalog))
            {
                AppendStatus(EditorText.Get("MainWindow_CatalogInteraction_002"), level: DiagnosticLogLevel.Warning);
                return;
            }

            var selectedIds = dialog.SelectedQuirkIds.ToArray();
            if (_selectedInitialQuirkIds.SequenceEqual(selectedIds, StringComparer.Ordinal))
            {
                return;
            }

            _selectedInitialQuirkIds = selectedIds;
            InvalidatePreparedEdit();
            UpdateInitialQuirkSelectionSummary();
            AppendStatus(EditorText.Format("MainWindow_CatalogInteraction_003", FormatSelectedQuirks(_selectedInitialQuirkIds)));
        }
        catch (Exception ex)
        {
            CrashDiagnostics.RecordException("Initial quirks: selection dialog", ex);
            AppendStatusSafely(EditorText.Format("MainWindow_CatalogInteraction_004", EditorText.StatusError(ex)), "Initial quirks: failure status", DiagnosticLogLevel.Error);
        }
    }

    private void CatalogTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, CatalogTabs))
        {
            return;
        }

        InvalidatePreparedEdit();
        UpdateCatalogMode();
        ResetQuantityInputForCurrentTab();
    }

    private void ResetQuantityInputForCurrentTab()
    {
        if (CopiesTextBox is null)
        {
            return;
        }

        CopiesTextBox.Text = CatalogTabs.SelectedIndex switch
        {
            0 when _itemKeys.Count == 1 => ChosenItems.Single().CurrentAmount.ToString(CultureInfo.InvariantCulture),
            0 when _itemKeys.Count > 1 => string.Empty,
            0 => "0",
            1 => "1",
            _ => CopiesTextBox.Text
        };
        _itemAmountAutofilled = CatalogTabs.SelectedIndex == 0 && _itemKeys.Count == 1;
    }

}
