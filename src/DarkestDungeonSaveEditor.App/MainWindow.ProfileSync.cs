using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class MainWindow : Window
{
    private ProfileCatalogSnapshotReader? _catalogSnapshotReader;
    private CancellationTokenSource? _catalogSyncCancellation;
    private CancellationTokenSource? _catalogLoadCancellation;
    private Task? _catalogLoadTask;
    private Task? _catalogSyncTask;
    private TaskCompletionSource? _profileOperationFinished;
    private CancellationTokenSource? _previewCancellation;
    private Task<EditorBattleMaintenanceResult>? _bridgeMaintenanceTask;
    private bool _catalogLoading;
    private bool _catalogCloseRequested;
    private bool _contentRefreshRequested;
    private ManagedBattleEncounterBridgeService? _battleMaintenance;
    private string? _catalogContentFingerprint;
    private string? _catalogQuestBoardArtworkFingerprint;
    private string? _catalogBattleMapArtworkFingerprint;
    private string? _lastMaintenanceMessage;
    private string? _maintenanceGameDirectory;
    private string? _maintenanceLocalModDirectory;
    private IReadOnlyDictionary<string, string?>? _catalogFileHashes;
    private string? _catalogConfigurationKey;
    private string? _lastSyncError;
    private int _catalogGeneration;
    private int _busyDepth;
    private bool _syncRequested;
    private bool _syncInProgress;
    private bool _syncApplying;
    private bool _syncInvalidated;
    private int _catalogOperationGeneration;
    private bool _battleMaintenanceDeferred;
    private bool _maintenanceRetryPending;
    private bool _syncReady;
    private bool _restoringCatalogSelection;
    private bool _completingProfileEdit;
    private bool _cancelledBeforeWrite;
    // Loading locks the UI while still allowing its own initial sync to run.
    private bool IsProfileOperationBusy => _busyDepth > 0 || _syncApplying;
    private bool IsBusy => _catalogLoading || _checkingProfileOperation || _completingProfileEdit || IsProfileOperationBusy;

    private Task RunProfileEditAsync(Func<Task> edit) =>
        RunProfileOperationAsync(_ => edit(), isPreview: false);

    private async Task RunProfileOperationAsync(Func<CancellationToken, Task> operation, bool isPreview)
    {
        if (_catalogCloseRequested || _profileOperationFinished is not null) return;
        // Register before invoking UI callbacks: a modal dialog can dispatch Close
        // before the caller of an async method gets its Task back.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _profileOperationFinished = finished;
        using var previewCancellation = isPreview ? new CancellationTokenSource() : null;
        _previewCancellation = previewCancellation;
        try
        {
            SetBusy(true);
            previewCancellation?.Token.ThrowIfCancellationRequested();
            await operation(previewCancellation?.Token ?? CancellationToken.None);
        }
        catch (OperationCanceledException) when (previewCancellation?.IsCancellationRequested == true) { }
        finally
        {
            try
            {
                if (isPreview) SetBusy(false);
                else await CompleteProfileEditAsync();
            }
            finally
            {
                _previewCancellation = null;
                _profileOperationFinished = null;
                finished.SetResult();
            }
        }
    }

    private async Task CompleteProfileEditAsync()
    {
        // Hand the writer's UI lock to synchronization before releasing its write
        // lock. The reader must be allowed to run while controls remain disabled.
        _completingProfileEdit = true;
        try
        {
            var committed = _completedCommit;
            _completedCommit = null;
            var cancelled = _cancelledBeforeWrite && committed is null;
            _cancelledBeforeWrite = false;
            InvalidatePreparedEdit();
            // Only an explicit decline before the writer ran may skip recovery.
            // Failed writes and untracked changes (e.g. force town) still need a read.
            var needsSync = !cancelled && (committed is null || !await TryRefreshCommitAsync(committed));
            if (needsSync) RequestProfileSync();
            SetBusy(false);
            if (needsSync || _syncRequested || _syncInProgress) await DrainProfileSyncAsync();
        }
        finally
        {
            _completingProfileEdit = false;
            // A failed sync leaves _syncReady false: reload/path selection can be
            // used for recovery, but map, preview and apply remain unavailable.
            UpdateEnabledState();
        }
    }

    private async Task StartProfileSyncAsync(ActiveContentSnapshot content, QuantityItemCatalogResult items,
        DsonSaveCodec codec, string gameDirectory, string? workshopDirectory, string? localModDirectory,
        string contentFingerprint, SaveEditorLocations? locations = null)
    {
        StopProfileSync(cancelCatalogLoad: false);
        var generation = _catalogGeneration;
        // A previous reader must finish cancellation/codec cleanup before the new
        // load can publish a snapshot or finish closing the window.
        if (_catalogSyncTask is { } previousSync) await previousSync;
        if (_catalogCloseRequested || generation != _catalogGeneration) throw new OperationCanceledException();
        RequireGameStopped();
        _catalogConfigurationKey = ProfileContentConfiguration.GetKey(content.DecodedGamePath);
        _catalogContentFingerprint = contentFingerprint;
        _catalogSnapshotReader = new(content, items, codec, gameDirectory, workshopDirectory, localModDirectory,
            workspaceRoot: locations?.WorkspaceDirectory, initialContentFingerprint: contentFingerprint);
        _battleMaintenance = new ManagedBattleEncounterBridgeService(codec, locations, _gameRunningProbe);
        _maintenanceGameDirectory = gameDirectory;
        _maintenanceLocalModDirectory = localModDirectory;
        _catalogSyncCancellation = new CancellationTokenSource();
        var token = _catalogSyncCancellation.Token;
        RequestProfileSync(refreshContent: true); // Catch writes since the initial load.
        await DrainProfileSyncAsync();
        token.ThrowIfCancellationRequested();
        if (_catalogCloseRequested || generation != _catalogGeneration) throw new OperationCanceledException();
        if (!_syncReady)
            throw new IOException(EditorText.Get("MainWindow_ProfileSync_001") + _lastSyncError);
    }

    private void StopProfileSync(bool cancelCatalogLoad = true)
    {
        if (cancelCatalogLoad) _catalogLoadCancellation?.Cancel();
        unchecked { _catalogGeneration++; }
        _catalogSyncCancellation?.Cancel();
        _catalogSyncCancellation?.Dispose();
        _catalogSyncCancellation = null;
        _waitForStableProfile = false;
        _contentRefreshRequested = false;
        _battleMaintenance = null;
        _catalogContentFingerprint = null;
        _catalogQuestBoardArtworkFingerprint = null;
        _catalogBattleMapArtworkFingerprint = null;
        _lastMaintenanceMessage = null;
        _catalogSnapshotReader = null;
        _catalogFileHashes = null;
        _catalogConfigurationKey = null;
        _lastSyncError = null;
        _syncRequested = false;
        _syncReady = false;
        _syncApplying = false;
        _syncInvalidated = false;
        _battleMaintenanceDeferred = false;
        _maintenanceRetryPending = false;
        if (ProfileSyncStatusTextBlock is not null)
        {
            LocalizedUi.Set(ProfileSyncStatusTextBlock, TextBlock.TextProperty, () => EditorText.Get("MainWindow_ProfileSync_002"));
            ProfileSyncStatusTextBlock.ToolTip = null;
        }
    }

    private void RequestProfileSync(bool invalidatePreview = true, bool refreshContent = false)
    {
        if (_catalogCloseRequested || _catalogSnapshotReader is null || _catalogSyncCancellation is null) return;
        if (ObserveGameProcess())
        {
            _syncRequested = false;
            ShowGameRunningStatus();
            UpdateEnabledState();
            return;
        }
        _syncRequested = true;
        _contentRefreshRequested |= refreshContent;
        // Operation checks preserve the current preview until a change is detected.
        if (invalidatePreview)
        {
            _syncInvalidated = true;
            _syncReady = false;
            // Do not clear objects used by an in-flight commit.
            if (!IsBusy)
            {
                InvalidatePreparedEdit();
                BattleMapPanel.DismissProfileMenu();
            }
            LocalizedUi.Set(ProfileSyncStatusTextBlock, TextBlock.TextProperty, () => _catalogLoading ? EditorText.Get("MainWindow_ProfileSync_003") :
                IsBusy ? EditorText.Get("MainWindow_ProfileSync_004") : EditorText.Get("MainWindow_ProfileSync_005"));
            UpdateEnabledState();
        }
        _ = DrainProfileSyncAsync();
    }

    private Task DrainProfileSyncAsync()
    {
        if (_syncInProgress) return _catalogSyncTask ?? Task.CompletedTask;
        if (_catalogCloseRequested) return Task.CompletedTask;
        if (ObserveGameProcess())
        {
            _syncRequested = false;
            ShowGameRunningStatus();
            return Task.CompletedTask;
        }
        if (IsProfileOperationBusy || !_syncRequested || _catalogSnapshotReader is null ||
            _catalogSyncCancellation is null) return Task.CompletedTask;
        return _catalogSyncTask = RunProfileSyncAsync();
    }

    private async Task RunProfileSyncAsync()
    {
        _syncInProgress = true;
        var generation = _catalogGeneration;
        var reader = _catalogSnapshotReader!;
        var maintenance = _battleMaintenance;
        var maintenanceGameDirectory = _maintenanceGameDirectory;
        var maintenanceLocalModDirectory = _maintenanceLocalModDirectory;
        var token = _catalogSyncCancellation!.Token;
        var operationGeneration = _catalogOperationGeneration;
        var refreshContent = false;
        try
        {
            while (!_catalogCloseRequested && _syncRequested && !IsProfileOperationBusy && generation == _catalogGeneration)
            {
                if (ObserveGameProcess()) return;
                var gameStateVersion = _gameStateVersion;
                _syncRequested = false;
                _syncInvalidated = false;
                operationGeneration = _catalogOperationGeneration;
                refreshContent = _contentRefreshRequested;
                _contentRefreshRequested = false;
                if (_waitForStableProfile && _activeContentSnapshot is { } active)
                {
                    await WaitForStableProfileAsync(active.Profile, token);
                    if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                    if (ObserveGameProcess()) return;
                    if (gameStateVersion != _gameStateVersion) { _syncRequested = true; continue; }
                    _waitForStableProfile = false;
                }
                var snapshot = await Task.Run(() => reader.ReadAsync(token, refreshContent), token);
                if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                if (ObserveGameProcess()) return;
                if (gameStateVersion != _gameStateVersion) { _syncRequested = true; continue; }
                // Retain resource-check intent until publication has also passed
                // its guards, including checks triggered by configuration changes.
                refreshContent |= HasCatalogContentChanges(snapshot);
                if (IsProfileOperationBusy) { _syncRequested = true; return; }
                if (operationGeneration != _catalogOperationGeneration) { _syncRequested = true; continue; }
                var unchanged = IsPublishedSnapshot(snapshot);
                var needsMaintenance = NeedsBattleMaintenance(snapshot);
                if (unchanged)
                {
                    if (!((_battleMaintenanceDeferred || _maintenanceRetryPending) &&
                          maintenance is { CanRetryDeferredMaintenance: true } && maintenanceGameDirectory is not null))
                    {
                        CompleteUnchangedSync(snapshot);
                        continue;
                    }
                    // A later explicit check may retry failed maintenance. Inspect first,
                    // preserving the preview if no write can be performed yet.
                    EditorBattleMaintenanceResult? inspection = null;
                    Exception? inspectionError = null;
                    try
                    {
                        inspection = await Task.Run(() => maintenance.ReconcileAsync(snapshot.Content,
                            maintenanceGameDirectory, maintenanceLocalModDirectory, token, inspectOnly: true), token);
                    }
                    catch (Exception error) when (error is not OperationCanceledException) { inspectionError = error; }
                    if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                    if (ObserveGameProcess()) return;
                    if (gameStateVersion != _gameStateVersion) { _syncRequested = true; continue; }
                    if (IsProfileOperationBusy) { _syncRequested = true; return; }
                    if (operationGeneration != _catalogOperationGeneration) { _syncRequested = true; continue; }
                    if (inspectionError is not null) ReportMaintenanceError(inspectionError, maintenance);
                    else
                    {
                        _maintenanceRetryPending = false;
                        _battleMaintenanceDeferred = inspection!.RetryWhenGameExits;
                    }
                    if (inspection is not { RequiresWrite: true })
                    {
                        CompleteUnchangedSync(snapshot);
                        continue;
                    }
                }
                // From this point maintenance can write, and catalog publication replaces UI objects.
                // Enter exclusively on the dispatcher, after checking for a user operation.
                _syncApplying = true;
                _syncReady = false;
                InvalidatePreparedEdit();
                BattleMapPanel.DismissProfileMenu();
                LocalizedUi.Set(ProfileSyncStatusTextBlock, TextBlock.TextProperty, () => _catalogLoading ? EditorText.Get("MainWindow_ProfileSync_003") : EditorText.Get("MainWindow_ProfileSync_005"));
                UpdateEnabledState();
                try
                {
                    if (maintenance is not null && maintenanceGameDirectory is not null && needsMaintenance)
                    {
                        EditorBattleMaintenanceResult? result = null;
                        try
                        {
                            _bridgeMaintenanceTask = Task.Run(() => maintenance.ReconcileAsync(snapshot.Content,
                                maintenanceGameDirectory, maintenanceLocalModDirectory, token), token);
                            result = await _bridgeMaintenanceTask;
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                            ReportMaintenanceError(error, maintenance);
                            if (_catalogCloseRequested) return;
                            // Unproven encounter indexes must not disable inventory/hero
                            // workflows. Map writes repeat maintenance before committing.
                            refreshContent = true;
                            snapshot = await Task.Run(() => reader.ReadAsync(token, refreshContent: true), token);
                        }
                        finally { _bridgeMaintenanceTask = null; }
                        if (_catalogCloseRequested || generation != _catalogGeneration || token.IsCancellationRequested) return;
                        if (result is not null)
                        {
                            _maintenanceRetryPending = false;
                            _battleMaintenanceDeferred = result.RetryWhenGameExits;
                        }
                        if (result is { } reported && (reported.Changed || reported.Deferred) && _lastMaintenanceMessage != reported.Message)
                        {
                            AppendStatus(reported.Message);
                            _lastMaintenanceMessage = reported.Message;
                        }
                        if (result is { Changed: true })
                        {
                            InvalidatePreparedEdit();
                            BattleMapPanel.DismissProfileMenu();
                            refreshContent = true;
                            snapshot = await Task.Run(() => reader.ReadAsync(token, refreshContent: true), token);
                        }
                        if (result is { Deferred: false }) _lastMaintenanceMessage = null;
                    }
                    if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                    if (ObserveGameProcess()) return;
                    if (gameStateVersion != _gameStateVersion) { _syncRequested = true; continue; }
                    if (IsPublishedSnapshot(snapshot))
                    {
                        CompleteUnchangedSync(snapshot);
                        continue;
                    }
                    if (_busyDepth > 0) { _syncRequested = true; return; }
                    InvalidatePreparedEdit();
                    // Artwork-only refresh experiment (disabled 2026-11-03):
                    // var contentChanged = snapshot.ConfigurationKey != _catalogConfigurationKey ||
                    //     (_catalogContentFingerprint is not null && _catalogContentFingerprint != snapshot.ContentFingerprint);
                    var contentChanged = HasCatalogContentChanges(snapshot);
                    var changedFiles = _catalogFileHashes is null ? [] : ProfileCatalogSnapshotReader.WatchedFileNames
                        .Where(name => snapshot.FileHashes[name] != _catalogFileHashes[name]).ToArray();
                    var trinkets = contentChanged
                        ? await Task.Run(() => TrinketCatalog.Load(snapshot.Content), token) : null;
                    var events = contentChanged
                        ? await Task.Run(() => TownEventCatalog.Load(snapshot.Content), token) : null;
                    var heroes = contentChanged
                        ? await Task.Run(() => HeroClassCatalog.Load(snapshot.Content), token) : null;
                    if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                    if (ObserveGameProcess()) return;
                    if (gameStateVersion != _gameStateVersion) { _syncRequested = true; continue; }
                    if (_busyDepth > 0) { _syncRequested = true; return; }

                    await BattleMapPanel.SynchronizeProfileAsync(snapshot, contentChanged, token);
                    if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                    var currentHashes = await Task.Run(() => ProfileCatalogSnapshotReader.CaptureHashes(
                        snapshot.Content.Profile), token);
                    if (!ProfileCatalogSnapshotReader.HashesEqual(snapshot.FileHashes, currentHashes))
                        throw new IOException(EditorText.Get("MainWindow_ProfileSync_006"));
                    if (contentChanged && snapshot.ContentFingerprint != await Task.Run(() =>
                            ProfileCatalogContentFingerprint.Capture(snapshot.Content.Sources, token), token))
                        throw new IOException(EditorText.Get("MainWindow_ProfileSync_007"));
                    if (snapshot.QuestBoardArtworkFingerprint != _catalogQuestBoardArtworkFingerprint &&
                        snapshot.QuestBoardArtworkFingerprint != await Task.Run(() => QuestBoardArtwork.Capture(
                            snapshot.Content.Sources, snapshot.QuestBoard, snapshot.QuestBoardCatalog, token), token))
                        throw new IOException(EditorText.Get("MainWindow_ProfileSync_007"));
                    if (snapshot.BattleMapArtworkFingerprint != _catalogBattleMapArtworkFingerprint &&
                        snapshot.BattleMapArtworkFingerprint != await Task.Run(() => BattleMapArtwork.Capture(
                            snapshot.Content.Sources, token), token))
                        throw new IOException(EditorText.Get("MainWindow_ProfileSync_007"));
                    if (generation != _catalogGeneration || token.IsCancellationRequested) return;
                    if (ObserveGameProcess()) return;
                    if (gameStateVersion != _gameStateVersion) { _syncRequested = true; continue; }
                    if (_busyDepth > 0) { _syncRequested = true; return; }

                    var sceneChanged = _quantitySaveContext != snapshot.QuantityItems.SaveContext;
                    var itemsChanged = !ReferenceEquals(_allItems, snapshot.QuantityItems.Items);
                    _activeContentSnapshot = snapshot.Content;
                    _catalogProfileDirectory = snapshot.Content.Profile.ProfileDirectory;
                    _catalogGameSaveSha256 = snapshot.Content.SourceGameSha256;
                    _catalogEstateSaveSha256 = snapshot.FileHashes["persist.estate.json"];
                    _catalogQuantitySaveSha256 = snapshot.QuantityItems.SourceSaveSha256;
                    _quantitySaveContext = snapshot.QuantityItems.SaveContext;
                    _allItems = snapshot.QuantityItems.Items;
                    _raidInventoryStorage = snapshot.QuantityItems.RaidStorage;
                    QuestBoardPanel.SynchronizeProfile(snapshot.QuestBoard, snapshot.QuestBoardCatalog, contentChanged);
                    if (snapshot.QuestBoard is { } board && (contentChanged || changedFiles.Contains("persist.quest.json")))
                    {
                        var boardDiagnostics = new CatalogDiagnosticBatch();
                        boardDiagnostics.Add(EditorText.Get("QuestBoard_WindowTitle"), board.Issues);
                        if (snapshot.QuestBoardCatalog is { } questCatalog)
                            boardDiagnostics.Add(EditorText.Get("QuestBoard_WindowTitle"), questCatalog.Issues);
                        CrashDiagnostics.RecordCatalogDiagnostics(boardDiagnostics);
                    }
                    if (trinkets is not null && heroes is not null)
                    {
                        _allTrinkets = trinkets.Trinkets;
                        _trinketStorage = trinkets.Storage;
                        _allHeroes = heroes.HeroClasses;
                        _allEvents = events!.Events;
                        _heroCatalog = heroes;
                        var diagnostics = new CatalogDiagnosticBatch();
                        diagnostics.Add(EditorText.Get("MainWindow_CatalogLoading_005"), snapshot.Content.Issues);
                        diagnostics.Add(EditorText.Get("MainWindow_CatalogLoading_010"), snapshot.QuantityItems.Issues);
                        diagnostics.Add(EditorText.Get("MainWindow_CatalogLoading_008"), trinkets.Issues);
                        diagnostics.Add(EditorText.Get("MainWindow_CatalogLoading_009"), heroes.Issues);
                        diagnostics.Add(EditorText.Get("TownEvent_Tab"), events!.Issues);
                        CrashDiagnostics.RecordCatalogDiagnostics(diagnostics);
                        AppendStatus(EditorText.Get("MainWindow_ProfileSync_008"));
                    }
                    LocalizedUi.Set(ItemTab, HeaderedContentControl.HeaderProperty, () => _quantitySaveContext == QuantityItemSaveContext.Raid
                        ? EditorText.Get("MainWindow_CatalogLoading_011") : EditorText.Get("MainWindow_CatalogLoading_012"));
                    var hadSelectedItem = ItemTab.IsSelected && ItemGrid.SelectedItem is ItemRow;
                    if (itemsChanged || contentChanged)
                        RefreshCatalogRowsPreservingInput(sceneChanged, contentChanged);
                    _catalogFileHashes = snapshot.FileHashes;
                    _catalogConfigurationKey = snapshot.ConfigurationKey;
                    _catalogContentFingerprint = snapshot.ContentFingerprint;
                    _catalogQuestBoardArtworkFingerprint = snapshot.QuestBoardArtworkFingerprint;
                    _catalogBattleMapArtworkFingerprint = snapshot.BattleMapArtworkFingerprint;
                    _syncReady = !_syncInvalidated;
                    if (changedFiles.Length > 0)
                    {
                        CrashDiagnostics.RecordStatus(EditorText.Format("MainWindow_ProfileSync_009", snapshot.Content.Profile.ProfileId) +
                            EditorText.Format("MainWindow_ProfileSync_010", FormatQuantitySaveContext(_quantitySaveContext), string.Join("、", changedFiles)) +
                            EditorText.Format("MainWindow_ProfileSync_011", _allItems.Count(item => !item.IsHiddenByDefault), _allItems.Count(item => item.IsHiddenByDefault)) +
                            EditorText.Format("MainWindow_ProfileSync_012", snapshot.QuantityItems.RaidOccupiedSlots, contentChanged));
                    }
                    if (sceneChanged)
                    {
                        var message = EditorText.Get(_quantitySaveContext == QuantityItemSaveContext.Raid
                            ? "MainWindow_ProfileSync_SwitchedToRaid" : "MainWindow_ProfileSync_SwitchedToTown");
                        if (hadSelectedItem && ItemGrid.SelectedItem is null)
                            message = EditorText.Format("MainWindow_ProfileSync_ReselectItem", message);
                        AppendStatus(message);
                    }
                    if (_lastSyncError is not null) AppendStatus(EditorText.Get("MainWindow_ProfileSync_014"));
                    _lastSyncError = null;
                    LocalizedUi.Set(ProfileSyncStatusTextBlock, TextBlock.TextProperty, () => EditorText.Format("BattleMapView_LiveRefresh_008", snapshot.ReadAtUtc.ToLocalTime()));
                    LocalizedUi.Set(ProfileSyncStatusTextBlock, FrameworkElement.ToolTipProperty, () => EditorText.Get("MainWindow_ProfileSync_015"));
                    UpdateCatalogMode();
                }
                finally
                {
                    if (generation == _catalogGeneration) _syncApplying = false;
                    UpdateEnabledState();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation != _catalogGeneration) return;
            _contentRefreshRequested |= refreshContent;
            _syncReady = false;
            _syncRequested = false;
            if (ObserveGameProcess()) return;
            _syncRequested = false;
            LocalizedUi.Set(ProfileSyncStatusTextBlock, TextBlock.TextProperty, () => EditorText.Get("MainWindow_ProfileSync_016"));
            ProfileSyncStatusTextBlock.ToolTip = ex.Message;
            if (_lastSyncError != ex.Message)
                CrashDiagnostics.RecordStatus(EditorText.Format("MainWindow_ProfileSync_017", ex.Message), DiagnosticLogLevel.Warning);
            _lastSyncError = ex.Message;
        }
        finally
        {
            _syncInProgress = false;
            if (_gameRunning)
            {
                _syncRequested = false;
                ShowGameRunningStatus();
            }
            UpdateEnabledState();
            // A new profile may have been loaded while the old task was cancelling.
            if (generation != _catalogGeneration && _syncRequested)
                _ = DrainProfileSyncAsync();
        }
    }

    private bool IsPublishedSnapshot(ProfileCatalogSnapshot snapshot) =>
        _catalogFileHashes is not null && _catalogContentFingerprint is not null &&
        _catalogQuestBoardArtworkFingerprint is not null && _catalogBattleMapArtworkFingerprint is not null &&
        !HasCatalogContentChanges(snapshot) &&
        ProfileCatalogSnapshotReader.HashesEqual(_catalogFileHashes, snapshot.FileHashes);

    // One policy for catalog rebuilding, retry intent and battle maintenance.
    // Initial loading has already built the definition catalogs; an uninitialized
    // artwork stamp requires publication, not a second full load.
    private bool HasCatalogContentChanges(ProfileCatalogSnapshot snapshot) =>
        _catalogConfigurationKey != snapshot.ConfigurationKey ||
        (_catalogContentFingerprint is not null && _catalogContentFingerprint != snapshot.ContentFingerprint) ||
        (_catalogQuestBoardArtworkFingerprint is not null && _catalogQuestBoardArtworkFingerprint != snapshot.QuestBoardArtworkFingerprint) ||
        (_catalogBattleMapArtworkFingerprint is not null && _catalogBattleMapArtworkFingerprint != snapshot.BattleMapArtworkFingerprint);

    // Artwork-only refresh experiment (disabled): maintenance excluded art stamps:
    // _catalogConfigurationKey != snapshot.ConfigurationKey || _catalogContentFingerprint != snapshot.ContentFingerprint
    private bool NeedsBattleMaintenance(ProfileCatalogSnapshot snapshot) =>
        _catalogFileHashes is null || _battleMaintenanceDeferred || _maintenanceRetryPending ||
        HasCatalogContentChanges(snapshot) ||
        new[] { "persist.game.json", "persist.map.json", "persist.raid.json", "raid_save", "retained_raids" }
            .Any(name => _catalogFileHashes.GetValueOrDefault(name) != snapshot.FileHashes.GetValueOrDefault(name));

    private void ReportMaintenanceError(Exception error, ManagedBattleEncounterBridgeService maintenance)
    {
        var message = EditorText.Get("MainWindow_ProfileSync_018") + error.Message;
        if (_lastMaintenanceMessage != message) AppendStatus(message);
        _lastMaintenanceMessage = message;
        _maintenanceRetryPending = true;
        _battleMaintenanceDeferred = !maintenance.CanRetryDeferredMaintenance;
    }

    private void CompleteUnchangedSync(ProfileCatalogSnapshot snapshot)
    {
        if (_lastSyncError is not null) AppendStatus(EditorText.Get("MainWindow_ProfileSync_014"));
        _lastSyncError = null;
        var wasReady = _syncReady;
        _syncReady = !_syncInvalidated;
        if (!wasReady && _syncReady)
        {
            LocalizedUi.Set(ProfileSyncStatusTextBlock, TextBlock.TextProperty, () => EditorText.Format("BattleMapView_LiveRefresh_008", snapshot.ReadAtUtc.ToLocalTime()));
            LocalizedUi.Set(ProfileSyncStatusTextBlock, FrameworkElement.ToolTipProperty, () => EditorText.Get("MainWindow_ProfileSync_015"));
        }
    }

}
