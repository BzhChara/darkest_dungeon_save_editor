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
    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (BattleTab.IsSelected || RosterTab.IsSelected)
        {
            return;
        }

        var grid = CurrentCatalogGrid;
        var selected = grid is null ? null : SelectedKeys(grid).ToArray();
        var level = (HeroLevelComboBox.SelectedItem as HeroLevelChoice)?.ResolveLevel;
        var quirks = _selectedInitialQuirkIds;
        if (!await CheckProfileBeforeOperationAsync()) return;
        if (grid is not null && (!SelectedKeys(grid).SetEquals(selected!) || (grid == HeroGrid &&
            (level != (HeroLevelComboBox.SelectedItem as HeroLevelChoice)?.ResolveLevel ||
             !quirks.SequenceEqual(_selectedInitialQuirkIds)))))
        {
            AppendStatus(EditorText.Get("MultiSelection_Changed"), level: DiagnosticLogLevel.Warning);
            return;
        }
        await RunProfileOperationAsync(PreparePreviewAsync, isPreview: true);
    }

    private async Task PreparePreviewAsync(CancellationToken token)
    {
        InvalidatePreparedEdit();
        var previewRevision = _editRevision;
        var tab = CatalogTabs.SelectedIndex;
        bool IsCurrent()
        {
            token.ThrowIfCancellationRequested();
            return !ObserveGameProcess() && previewRevision == _editRevision && CatalogTabs.SelectedIndex == tab;
        }

        try
        {
            var profile = await GetPreviewProfileAsync(ProfileDirectoryTextBox.Text.Trim(), token);
            if (!IsCurrent()) return;
            var content = _activeContentSnapshot;
            var editService = new SaveEditService(_codec, _saveLocations, _gameRunningProbe);
            AppendStatus(EditorText.Format("MainWindow_EditWorkflow_001", profile.ProfileId));

            if (tab == 0)
            {
                var items = ChosenItems.ToArray();
                if (items.Length == 0)
                {
                    throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_002"));
                }

                if (!int.TryParse(
                        CopiesTextBox.Text,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var targetAmount) ||
                    targetAmount < 0)
                {
                    throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_003"));
                }

                if (items.Any(item => item.StorageKind == QuantityItemStorageKind.Wallet) &&
                    targetAmount > QuantityItemSaveEditor.MaximumWalletAmount)
                {
                    throw new InvalidOperationException(EditorText.Format("QuantityItemSaveEditor_WalletAmountLimit",
                        QuantityItemSaveEditor.MaximumWalletAmount));
                }

                if (content is null)
                {
                    throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_004"));
                }

                var preparedItemEdit = await Task.Run(() =>
                    editService.PrepareQuantityItemsAsync(profile, items, targetAmount, content, token), token);
                if (!IsCurrent())
                {
                    AppendStatus(EditorText.Get("MainWindow_EditWorkflow_005"), level: DiagnosticLogLevel.Warning);
                    return;
                }

                _editService = editService;
                _preparedQuantityItemEdit = preparedItemEdit;
                ShowCatalogPreview(DescribeItems(preparedItemEdit));
                AppendStatus(string.Join(Environment.NewLine, preparedItemEdit.Changes.Select(c =>
                    EditorText.Format("MainWindow_EditWorkflow_010", c.Preview.ItemId, c.Preview.ExistingAmount, c.Preview.TargetAmount))) +
                    EditorText.Format("MainWindow_EditWorkflow_011",
                        string.Join(", ", items.Select(item => item.StorageKind).Distinct().Select(FormatItemStorage)),
                        preparedItemEdit.WorkspaceDirectory));
                return;
            }

            if (tab == 1)
            {
                var trinkets = ChosenTrinkets.ToArray();
                if (trinkets.Length == 0)
                {
                    throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_012"));
                }

                if (!int.TryParse(CopiesTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var copies) ||
                    copies is < 1 or > 999)
                {
                    throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_013"));
                }

                if (_trinketStorage is null)
                {
                    PreviewWarningTextBlock.Text =
                        EditorText.Get("MainWindow_EditWorkflow_014");
                    PreviewWarningTextBlock.Visibility = Visibility.Visible;
                    AppendStatus(EditorText.Format("MainWindow_EditWorkflow_015", PreviewWarningTextBlock.Text), level: DiagnosticLogLevel.Warning);
                    throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_016"));
                }

                if (content is null)
                {
                    throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_004"));
                }

                var storage = _trinketStorage;
                var preparedEdit = await Task.Run(() =>
                    editService.PrepareTrinketsAsync(profile, trinkets, copies, storage, content, token), token);
                if (!IsCurrent())
                {
                    AppendStatus(EditorText.Get("MainWindow_EditWorkflow_005"), level: DiagnosticLogLevel.Warning);
                    return;
                }

                _editService = editService;
                _preparedTrinketEdit = preparedEdit;
                ShowCatalogPreview(DescribeTrinkets(preparedEdit));
                AppendStatus(EditorText.Format("MainWindow_EditWorkflow_023", preparedEdit.WorkspaceDirectory));
                return;
            }

            if (tab == EventTabIndex)
            {
                if (EventGrid.SelectedItem is not TownEventRow selectedEvent || content is null)
                    throw new InvalidOperationException(EditorText.Get("TownEvent_Select"));
                var definition = selectedEvent.Definition;
                var eventEdit = await Task.Run(() =>
                    editService.PrepareTownEventEditAsync(profile, definition, content, token), token);
                if (!IsCurrent()) return;
                _editService = editService;
                _preparedTownEventEdit = eventEdit;
                UpdateTownEventPreview();
                AppendStatus(FormatTownEventPreview(eventEdit.Preview));
                return;
            }

            var heroCatalog = _heroCatalog;
            var heroes = ChosenHeroes.ToArray();
            if (heroes.Length == 0 || heroCatalog is null)
            {
                throw new InvalidOperationException(EditorText.Get("MainWindow_CatalogInteraction_001"));
            }
            if (content is null)
            {
                throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_004"));
            }

            var level = GetSelectedHeroLevel();
            var quirks = _selectedInitialQuirkIds.ToArray();
            var preparedHeroEdit = await Task.Run(() =>
                editService.PrepareStagecoachHeroesAsync(profile, heroes, level, quirks, heroCatalog, content, token), token);
            if (!IsCurrent())
            {
                AppendStatus(EditorText.Get("MainWindow_EditWorkflow_005"), level: DiagnosticLogLevel.Warning);
                return;
            }

            _editService = editService;
            _preparedHeroEdit = preparedHeroEdit;
            ShowCatalogPreview(DescribeHeroes(preparedHeroEdit));
            var details = new List<string>();
            var warnings = new List<string>();
            foreach (var change in preparedHeroEdit.Changes)
            {
                var heroPreview = change.Candidate;
                var targetStagecoach = PoolName(change.Preview);
                details.Add(
                    EditorText.Format("MainWindow_EditWorkflow_032", targetStagecoach, heroPreview.Name, heroPreview.HeroClass, heroPreview.ResolveLevel) +
                    EditorText.Format("MainWindow_EditWorkflow_033", heroPreview.ResolveXp, heroPreview.WeaponRank, heroPreview.ArmourRank) +
                    EditorText.Format("MainWindow_EditWorkflow_034", string.Join(", ", heroPreview.PositiveQuirks)) +
                    EditorText.Format("MainWindow_EditWorkflow_035", string.Join(", ", heroPreview.NegativeQuirks)) +
                    EditorText.Format("MainWindow_EditWorkflow_036", string.Join(", ", heroPreview.Diseases)) +
                    EditorText.Format("MainWindow_EditWorkflow_037", string.Join(", ", heroPreview.CombatSkills)) +
                    EditorText.Format("MainWindow_EditWorkflow_038", string.Join(", ", heroPreview.CampingSkills)) +
                    EditorText.Format("MainWindow_EditWorkflow_039", change.Preview.UpgradePurchaseCount));
                foreach (var warning in heroPreview.Warnings)
                    warnings.Add(EditorText.Format("MainWindow_EditWorkflow_040", $"{heroPreview.HeroClass} · {warning}"));
            }
            details.Add(EditorText.Format("MainWindow_EditWorkflow_041", preparedHeroEdit.WorkspaceDirectory));
            AppendStatus(string.Join(Environment.NewLine, details));
            if (warnings.Count > 0) AppendStatus(string.Join(Environment.NewLine, warnings), level: DiagnosticLogLevel.Warning);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            CrashDiagnostics.RecordException("Save edit: preview", ex,
                EditorText.Format("MainWindow_EditWorkflow_042", ProfileDirectoryTextBox.Text.Trim(), CatalogTabs.SelectedIndex));
            AppendStatusSafely(EditorText.Format("MainWindow_EditWorkflow_043", EditorText.StatusError(ex)), "Save edit: preview failure status", DiagnosticLogLevel.Error);
        }
    }

    private void ShowCatalogPreview((string Summary, string Warning) text)
    {
        PreviewSummaryTextBlock.Text = text.Summary;
        PreviewWarningTextBlock.Text = text.Warning;
        PreviewWarningTextBlock.Visibility = text.Warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PreviewSummaryScroll.ScrollToTop();
        PreviewWarningScroll.ScrollToTop();
        if (text.Warning.Length > 0)
        {
            var key = CatalogTabs.SelectedIndex switch
            {
                0 => "MainWindow_EditWorkflow_009",
                1 => "MainWindow_EditWorkflow_022",
                _ => "MainWindow_EditWorkflow_024"
            };
            AppendStatus(EditorText.Format(key, text.Warning), level: DiagnosticLogLevel.Warning);
        }
    }

    private static (string, string) DescribeItems(PreparedQuantityItemEdit edit)
    {
        var lines = new List<string>();
        var warnings = new List<string>();
        var first = edit.Changes[0].Preview;
        var last = edit.Changes[^1].Preview;
        if (edit.Changes.Count > 1)
            lines.Add(EditorText.Format("MultiSelection_Items", edit.Changes.Count, first.TargetAmount));
        foreach (var (item, preview) in edit.Changes)
        {
            var name = EditorText.ContentName(item.LocalizedName, item.DisplayId);
            lines.Add($"{name} / {preview.ItemId} · {FormatItemStorage(item)} · " +
                EditorText.Format("MainWindow_EditWorkflow_006", preview.ExistingAmount, preview.TargetAmount) +
                (preview.CreatedEntry && preview.StorageKind != QuantityItemStorageKind.RaidInventory
                    ? EditorText.Get("MainWindow_EditWorkflow_008") : string.Empty));
            var warning = FormatQuantityItemBoundaryWarning(item);
            if (warning.Length > 0) warnings.Add($"{name} · {warning}");
        }
        if (first.StorageKind == QuantityItemStorageKind.RaidInventory)
            lines[0] += EditorText.Format("MainWindow_EditWorkflow_007", first.ExistingInventoryEntries,
                last.ResultingInventoryEntries) + FormatStorageCapacity(last.InventoryCapacity);
        return (string.Join(Environment.NewLine, lines), string.Join(Environment.NewLine, warnings));
    }

    private (string, string) DescribeTrinkets(PreparedTrinketEdit edit)
    {
        var first = edit.Changes[0].Preview;
        var last = edit.Changes[^1].Preview;
        var lines = new List<string>();
        var warnings = new List<string>();
        var slots = EditorText.Format("MainWindow_EditWorkflow_019", first.ExistingInventoryEntries,
            last.ResultingInventoryEntries) + FormatStorageCapacity(_trinketStorage);
        var batch = edit.Changes.Count > 1;
        if (batch)
            lines.Add(EditorText.Format("MultiSelection_Trinkets", edit.Changes.Count, first.RequestedCopies,
                last.ResultingInventoryEntries - first.ExistingInventoryEntries) + " · " + slots);
        foreach (var (trinket, preview) in edit.Changes)
        {
            var name = EditorText.ContentName(trinket.LocalizedName, trinket.Id);
            lines.Add($"{name} / " + EditorText.Format("MainWindow_EditWorkflow_017", trinket.Id,
                preview.ExistingCopies, preview.ResultingCopies) +
                EditorText.Format("MainWindow_EditWorkflow_018", FormatDefinitionLimit(preview.DefinitionLimit)) +
                (batch ? "" : $" · +{preview.RequestedCopies} · {slots}"));
            if (preview.ExceedsDefinitionLimit)
                warnings.Add($"{name} / {trinket.Id} · " + EditorText.Format("MainWindow_EditWorkflow_020",
                    preview.DefinitionLimit) + EditorText.Get("MainWindow_EditWorkflow_021"));
        }
        return (string.Join(Environment.NewLine, lines), string.Join(Environment.NewLine, warnings));
    }

    private static string PoolName(StagecoachHeroMutationPreview preview) =>
        EditorText.Get(preview.TargetPool == StagecoachRecruitPool.Shard
            ? "MainWindow_EditWorkflow_025" : "MainWindow_EditWorkflow_026");

    private static (string, string) DescribeHeroes(PreparedStagecoachHeroEdit edit)
    {
        var first = edit.Changes[0];
        var lines = new List<string>();
        var batch = edit.Changes.Count > 1;
        if (batch)
            lines.Add(EditorText.Format("MultiSelection_Heroes", edit.Changes.Count, first.Candidate.ResolveLevel,
                FormatSelectedQuirks(first.Candidate)));
        foreach (var (hero, preview) in edit.Changes)
        {
            lines.Add(EditorText.Format("MainWindow_EditWorkflow_027", hero.Name, hero.HeroClass, hero.ResolveLevel, hero.ResolveXp) +
                EditorText.Format("MainWindow_EditWorkflow_028", hero.WeaponRank, hero.ArmourRank, hero.CurrentHp.ToString("0.##", CultureInfo.InvariantCulture)) +
                (batch ? "" : EditorText.Format("MainWindow_EditWorkflow_029", FormatSelectedQuirks(hero))) +
                EditorText.Format("MainWindow_EditWorkflow_030", hero.CombatSkills.Count, hero.CampingSkills.Count) +
                EditorText.Format("MainWindow_EditWorkflow_031", preview.UpgradePurchaseCount) +
                $"{PoolName(preview)} {preview.ExistingCandidates} → {preview.ResultingCandidates} · GUID {preview.CandidateGuid}");
        }
        return (string.Join(Environment.NewLine, lines), FormatHeroPreviewWarnings(first.Preview));
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ObserveGameProcess()) return;
        if (_editService is null ||
            (_preparedQuantityItemEdit is null && _preparedTrinketEdit is null && _preparedHeroEdit is null && _preparedTownEventEdit is null))
        {
            return;
        }

        string profileDirectory, changeSummary, definitionLimitWarningText, operationDetails;
        if (_preparedQuantityItemEdit is { } item)
        {
            profileDirectory = item.Profile.ProfileDirectory;
            (changeSummary, definitionLimitWarningText) = DescribeItems(item);
            operationDetails = SaveEditLogFormatter.Describe(item);
        }
        else if (_preparedTownEventEdit is { } townEvent)
        {
            profileDirectory = townEvent.Profile.ProfileDirectory;
            changeSummary = operationDetails = FormatTownEventPreview(townEvent.Preview);
            definitionLimitWarningText = string.Empty;
        }
        else if (_preparedHeroEdit is { } heroes)
        {
            profileDirectory = heroes.Profile.ProfileDirectory;
            (changeSummary, definitionLimitWarningText) = DescribeHeroes(heroes);
            operationDetails = SaveEditLogFormatter.Describe(heroes);
        }
        else
        {
            var trinkets = _preparedTrinketEdit!;
            profileDirectory = trinkets.Profile.ProfileDirectory;
            (changeSummary, definitionLimitWarningText) = DescribeTrinkets(trinkets);
            operationDetails = SaveEditLogFormatter.Describe(trinkets);
        }
        var definitionLimitWarning = string.IsNullOrWhiteSpace(definitionLimitWarningText)
            ? string.Empty
            : EditorText.Format("MainWindow_EditWorkflow_054", definitionLimitWarningText);
        var confirmationRevision = _editRevision;
        var confirmation = ThemedDialog.Confirm(
            this,
            EditorText.Format("MainWindow_EditWorkflow_055", profileDirectory) + EditorText.Get("MainWindow_EditWorkflow_056") +
            definitionLimitWarning + "\n\n" + changeSummary,
            EditorText.Get("MainWindow_EditWorkflow_057"));
        if (!confirmation)
        {
            AppendStatus(EditorText.Format("MainWindow_EditWorkflow_058", operationDetails));
            return;
        }
        if (confirmationRevision != _editRevision || _editService is null ||
            (_preparedQuantityItemEdit is null && _preparedTrinketEdit is null && _preparedHeroEdit is null && _preparedTownEventEdit is null))
        {
            AppendStatus(EditorText.Get("MainWindow_EditWorkflow_059"), level: DiagnosticLogLevel.Warning);
            return;
        }

        if (!await CheckProfileBeforeOperationAsync(requireUnchanged: true)) return;

        string? savedBackup = null;
        await RunProfileEditAsync(async () =>
        {
            savedBackup = await CommitPreparedEditAsync(_editService, operationDetails);
        });
        if (savedBackup is not null && _syncReady && !_catalogCloseRequested)
            ThemedDialog.ShowMessage(this,
                EditorText.Format("MainWindow_EditWorkflow_062", savedBackup),
                EditorText.Get("MainWindow_EditWorkflow_063"), ThemedDialogKind.Information);
    }

    private async Task<string?> CommitPreparedEditAsync(SaveEditService service, string operationDetails)
    {
        var item = _preparedQuantityItemEdit;
        var townEvent = _preparedTownEventEdit;
        var hero = _preparedHeroEdit;
        var trinket = _preparedTrinketEdit;
        async Task<(string Backup, ProfileCatalogCommit Commit)> WriteFilesAsync()
        {
            if (townEvent is not null || hero is not null)
            {
                var result = townEvent is not null ? await service.CommitAsync(townEvent) : await service.CommitAsync(hero!);
                return (result.BackupDirectory, new ProfileCatalogCommit(result));
            }
            var single = item is not null ? await service.CommitAsync(item) : await service.CommitAsync(trinket!);
            return (single.BackupDirectory, new ProfileCatalogCommit(single) { QuantityEdit = item, TrinketOnly = trinket is not null });
        }

        var committed = false;
        string? backupDirectory = null;
        try
        {
            AppendStatusSafely(EditorText.Format("MainWindow_EditWorkflow_060", operationDetails), "Save edit: start diagnostics");
            var written = await Task.Run(WriteFilesAsync);
            backupDirectory = written.Backup;

            committed = true;
            AppendStatusSafely(EditorText.Format("MainWindow_EditWorkflow_061", operationDetails, backupDirectory), "Save edit: success diagnostics");

            _completedCommit = written.Commit;
            if (CurrentCatalogGrid is { } grid && SelectedKeys(grid).Count > 1) ClearSelection(grid);
            return backupDirectory;
        }
        catch (Exception ex)
        {
            var failureLabel = committed ? EditorText.Get("MainWindow_EditWorkflow_064") : EditorText.Get("MainWindow_EditWorkflow_065");
            CrashDiagnostics.RecordException("Save edit: " + (committed ? "post-commit UI" : "commit"), ex, operationDetails);
            AppendStatusSafely(EditorText.Format("MainWindow_WriteError", failureLabel, EditorText.StatusError(ex), operationDetails),
                "Save edit: failure diagnostics", DiagnosticLogLevel.Error);
            ThemedDialog.ShowMessage(this, ex.Message, failureLabel, ThemedDialogKind.Error);
            return null;
        }
    }

}
