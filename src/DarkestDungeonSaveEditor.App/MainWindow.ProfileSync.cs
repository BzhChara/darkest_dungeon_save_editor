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
    private long? _catalogRevision;
    private string? _catalogQuestBoardArtworkFingerprint;
    private string? _catalogBattleMapArtworkFingerprint;
    private string? _lastMaintenanceMessage;
    private string? _maintenanceGameDirectory;
    private string? _maintenanceLocalModDirectory;
    private IReadOnlyDictionary<string, string?>? _catalogFileHashes;
    private string? _lastSyncError;
    private string? _lastSyncDiagnostic;
    private int _catalogGeneration;
    private int _busyDepth;
    private bool _syncRequested;
    private bool _syncInProgress;
    private bool _syncApplying;
    private bool _syncInvalidated;
    private int _catalogOperationGeneration;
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

    private async Task StartProfileSyncAsync(ActiveContentSnapshot content, DsonSaveCodec codec,
        string gameDirectory, string? workshopDirectory, string? localModDirectory, SaveEditorLocations? locations = null)
    {
        StopProfileSync(cancelCatalogLoad: false);
        var generation = _catalogGeneration;
        // A previous reader must finish cancellation/codec cleanup before the new
        // load can publish a snapshot or finish closing the window.
        if (_catalogSyncTask is { } previousSync) await previousSync;
        if (_catalogCloseRequested || generation != _catalogGeneration) throw new OperationCanceledException();
        RequireGameStopped();
        _catalogSnapshotReader = new(content, codec, gameDirectory, workshopDirectory, localModDirectory,
            workspaceRoot: locations?.WorkspaceDirectory);
        _battleMaintenance = new ManagedBattleEncounterBridgeService(codec, locations, _gameRunningProbe);
        BattleMapPanel.InitializeProfile(content, codec, gameDirectory, workshopDirectory, localModDirectory, _battleMaintenance);
        _maintenanceGameDirectory = gameDirectory;
        _maintenanceLocalModDirectory = localModDirectory;
        _catalogSyncCancellation = new CancellationTokenSource();
        var token = _catalogSyncCancellation.Token;
        RequestProfileSync(refreshContent: true);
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
        _catalogRevision = null;
        _catalogQuestBoardArtworkFingerprint = null;
        _catalogBattleMapArtworkFingerprint = null;
        _lastMaintenanceMessage = null;
        _catalogSnapshotReader = null;
        _catalogFileHashes = null;
        _lastSyncError = _lastSyncDiagnostic = null;
        _syncRequested = false;
        _syncReady = false;
        _syncApplying = false;
        _syncInvalidated = false;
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
        bool IsCurrentProfile() =>
            !_catalogCloseRequested && generation == _catalogGeneration && !token.IsCancellationRequested;

        var refreshContent = false;
        try
        {
            while (_syncRequested && !IsProfileOperationBusy && IsCurrentProfile() && !ObserveGameProcess())
            {
                var gameStateVersion = _gameStateVersion;
                _syncRequested = false;
                _syncInvalidated = false;
                var operationGeneration = _catalogOperationGeneration;
                refreshContent = _contentRefreshRequested;
                _contentRefreshRequested = false;

                bool CanContinue()
                {
                    if (!IsCurrentProfile() || ObserveGameProcess()) return false;
                    // Only a user operation can interrupt a read. Publication holds our own _syncApplying lock.
                    if (gameStateVersion == _gameStateVersion && operationGeneration == _catalogOperationGeneration &&
                        _busyDepth == 0) return true;
                    _syncRequested = true;
                    _contentRefreshRequested |= refreshContent;
                    return false;
                }

                if (_waitForStableProfile)
                {
                    await WaitForStableProfileAsync(reader.Profile, token);
                    if (!CanContinue()) continue;
                    _waitForStableProfile = false;
                }
                using var read = await reader.BeginReadAsync(token);
                var build = new CatalogBuild();
                var state = await Task.Run(() => read.InspectAsync(build, refreshContent, token), token);
                if (!CanContinue()) continue;
                // Retain resource-check intent until publication has also passed
                // its guards, including checks triggered by configuration changes.
                refreshContent |= HasCatalogContentChanges(state);
                var unchanged = IsPublishedSnapshot(state);
                var needsMaintenance = NeedsBattleMaintenance(state);
                if (unchanged)
                {
                    if (!_maintenanceRetryPending || maintenance is not { CanRetryDeferredMaintenance: true } ||
                        maintenanceGameDirectory is null)
                    {
                        CompleteUnchangedSync(state);
                        continue;
                    }
                    // A later explicit check may retry failed maintenance. Inspect first,
                    // preserving the preview if no write can be performed yet.
                    EditorBattleMaintenanceResult? inspection = null;
                    Exception? inspectionError = null;
                    try
                    {
                        inspection = await Task.Run(() => maintenance.ReconcileAsync(state.Content,
                            maintenanceGameDirectory, maintenanceLocalModDirectory, token, inspectOnly: true), token);
                    }
                    catch (Exception error) when (error is not OperationCanceledException) { inspectionError = error; }
                    if (!CanContinue()) continue;
                    if (inspectionError is not null) ReportMaintenanceError(inspectionError);
                    else _maintenanceRetryPending = inspection!.RetryWhenGameExits;
                    if (inspection is not { RequiresWrite: true })
                    {
                        CompleteUnchangedSync(state);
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
                            _bridgeMaintenanceTask = Task.Run(() => maintenance.ReconcileAsync(state.Content,
                                maintenanceGameDirectory, maintenanceLocalModDirectory, token), token);
                            result = await _bridgeMaintenanceTask;
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            if (!IsCurrentProfile()) return;
                            ReportMaintenanceError(error);
                        }
                        finally { _bridgeMaintenanceTask = null; }
                        if (!IsCurrentProfile()) return;
                        if (result is not null) _maintenanceRetryPending = result.RetryWhenGameExits;
                        if (!CanContinue()) continue;
                        if (result is { } reported && (reported.Changed || reported.Deferred) && _lastMaintenanceMessage != reported.Message)
                        {
                            AppendStatus(reported.Message);
                            _lastMaintenanceMessage = reported.Message;
                        }
                        // A failed write can also change files before recovery. Inspect again before publication.
                        if (result is null or { Changed: true })
                        {
                            refreshContent = true;
                            build = new CatalogBuild();
                            state = await Task.Run(() => read.InspectAsync(build, refreshContent: true, token), token);
                            if (!CanContinue()) continue;
                        }
                        if (result is { Deferred: false }) _lastMaintenanceMessage = null;
                    }
                    if (IsPublishedSnapshot(state))
                    {
                        CompleteUnchangedSync(state);
                        continue;
                    }
                    InvalidatePreparedEdit();
                    var contentChanged = HasCatalogContentChanges(state);
                    var firstLoad = _catalogRevision is null;
                    var changedFiles = _catalogFileHashes is null ? [] : ProfileCatalogSnapshotReader.WatchedFileNames
                        .Where(name => state.FileHashes[name] != _catalogFileHashes[name]).ToArray();

                    // All jobs use one checked source order and one manifest batch.
                    // Join even on failure before the reader releases its scratch slot.
                    var diagnosticBatch = _loadingDiagnostics ?? new CatalogDiagnosticBatch();
                    if (firstLoad) CrashDiagnostics.SetStage("LoadCatalog: building content catalogs");
                    var quantityTask = contentChanged || read.Scene != _quantitySaveContext
                        ? diagnosticBatch.CaptureAsync(EditorText.Get("MainWindow_CatalogLoading_010"),
                            () => read.LoadQuantityItemsAsync(token), catalog => catalog.Issues, read.CachedQuantityIssues)
                        : read.LoadQuantityItemsAsync(token);
                    var boardTask = read.LoadQuestBoardAsync(token);
                    var trinketTask = contentChanged ? Task.Run(() => diagnosticBatch.Capture(EditorText.Get("MainWindow_CatalogLoading_008"),
                        () => build.LoadTrinkets(state.Content), catalog => catalog.Issues), token) : null;
                    var eventTask = contentChanged ? Task.Run(() => diagnosticBatch.Capture(EditorText.Get("TownEvent_Tab"),
                        () => build.LoadTownEvents(state.Content), catalog => catalog.Issues), token) : null;
                    var heroTask = contentChanged ? Task.Run(() => diagnosticBatch.Capture(EditorText.Get("MainWindow_CatalogLoading_009"),
                        () => build.LoadHeroes(state.Content), catalog => catalog.Issues), token) : null;
                    var mapTask = BattleMapPanel.PrepareProfileAsync(state, read.Scene, contentChanged, token, build, diagnosticBatch);
                    await Task.WhenAll(quantityTask, boardTask, trinketTask ?? Task.CompletedTask,
                        eventTask ?? Task.CompletedTask, heroTask ?? Task.CompletedTask, mapTask);
                    if (!CanContinue()) continue;
                    var checkBoard = state.QuestBoardArtworkFingerprint != _catalogQuestBoardArtworkFingerprint;
                    // Game launch can interrupt a local edit after the reader advanced but
                    // before the panel dropped its old icons. Its cache then has a different baseline.
                    var reloadBoardImages = contentChanged || (checkBoard &&
                        reader.CurrentSnapshot?.QuestBoardArtworkFingerprint != _catalogQuestBoardArtworkFingerprint);
                    var checkMap = state.BattleMapArtworkFingerprint != _catalogBattleMapArtworkFingerprint;
                    var map = await mapTask;
                    var checkDefinitions = contentChanged || map?.RebuiltDefinitions == true;
                    var roster = RosterPanel.Source;
                    if (contentChanged || changedFiles.Contains("persist.roster.json") || roster is null)
                    {
                        var classes = heroTask?.Result ?? _heroCatalog!;
                        var accessories = trinketTask?.Result.Trinkets ?? _allTrinkets;
                        roster = await Task.Run(() => HeroRoster.Load(build, state, classes, accessories, roster), token);
                        if (!CanContinue()) continue;
                    }
                    await Task.Run(() => read.Validate(token, checkDefinitions, checkBoard, checkMap), token);
                    if (!CanContinue()) continue;

                    var previous = contentChanged ? null : reader.CurrentSnapshot;
                    var snapshot = read.Commit(token);
                    map?.Publish();
                    var sceneChanged = _quantitySaveContext != snapshot.QuantityItems.SaveContext;
                    var itemsChanged = !ReferenceEquals(_allItems, snapshot.QuantityItems.Items);
                    if (!contentChanged && !sceneChanged)
                        RecordQuantitySaveIssues(previous?.QuantityItems, snapshot.QuantityItems, diagnosticBatch);
                    _activeContentSnapshot = snapshot.Content;
                    _catalogProfileDirectory = snapshot.Content.Profile.ProfileDirectory;
                    _quantitySaveContext = snapshot.QuantityItems.SaveContext;
                    _allItems = snapshot.QuantityItems.Items;
                    _raidInventoryStorage = snapshot.QuantityItems.RaidStorage;
                    QuestBoardPanel.SynchronizeProfile(snapshot.QuestBoard, snapshot.QuestBoardCatalog, reloadBoardImages);
                    RosterPanel.SetRoster(roster);
                    if (snapshot.QuestBoard is { } board && (contentChanged || sceneChanged ||
                        changedFiles.Contains("persist.quest.json") || changedFiles.Contains("persist.progression.json")))
                    {
                        var module = EditorText.Get("QuestBoard_WindowTitle");
                        diagnosticBatch.Add(module, board.Issues, previous?.QuestBoard?.Issues);
                        if (snapshot.QuestBoardCatalog is { } questCatalog)
                            diagnosticBatch.Add(module, questCatalog.Issues, previous?.QuestBoardCatalog?.Issues);
                    }
                    if (trinketTask is not null && heroTask is not null && eventTask is not null)
                    {
                        var trinkets = await trinketTask;
                        var heroes = await heroTask;
                        _allTrinkets = trinkets.Trinkets;
                        _trinketStorage = trinkets.Storage;
                        _allHeroes = heroes.HeroClasses;
                        _allEvents = (await eventTask).Events;
                        _heroCatalog = heroes;
                    }
                    // Initial loading owns its summary and drains it after synchronization.
                    if (_loadingDiagnostics is null)
                    {
                        if (contentChanged)
                            diagnosticBatch.Add(EditorText.Get("MainWindow_CatalogLoading_005"), snapshot.Content.Issues);
                        CrashDiagnostics.RecordCatalogDiagnostics(diagnosticBatch);
                        if (contentChanged) AppendStatus(EditorText.Get("MainWindow_ProfileSync_008"));
                    }
                    LocalizedUi.Set(ItemTab, HeaderedContentControl.HeaderProperty, () => _quantitySaveContext == QuantityItemSaveContext.Raid
                        ? EditorText.Get("MainWindow_CatalogLoading_011") : EditorText.Get("MainWindow_CatalogLoading_012"));
                    var hadSelectedItem = ItemTab.IsSelected && _itemKeys.Count > 0;
                    if (firstLoad)
                    {
                        CrashDiagnostics.SetStage("LoadCatalog: populating visible rows");
                        PopulateHeroLevels(_heroCatalog!);
                        UpdateCatalogMode();
                        ApplyFilter();
                    }
                    else if (itemsChanged || contentChanged)
                        RefreshCatalogRowsPreservingInput(sceneChanged, contentChanged);
                    _catalogFileHashes = snapshot.FileHashes;
                    _catalogRevision = snapshot.CatalogRevision;
                    _catalogQuestBoardArtworkFingerprint = snapshot.QuestBoardArtworkFingerprint;
                    _catalogBattleMapArtworkFingerprint = snapshot.BattleMapArtworkFingerprint;
                    _syncReady = !_syncInvalidated;
                    if (changedFiles.Length > 0)
                    {
                        CrashDiagnostics.RecordStatus(EditorText.Format("MainWindow_ProfileSync_009", snapshot.Content.Profile.ProfileId) +
                            EditorText.Format("MainWindow_ProfileSync_010", FormatQuantitySaveContext(_quantitySaveContext),
                                string.Join(EditorText.Get("Text_ListSeparator"), changedFiles)) +
                            EditorText.Format("MainWindow_ProfileSync_011", _allItems.Count(item => !item.IsHiddenByDefault), _allItems.Count(item => item.IsHiddenByDefault)) +
                            EditorText.Format("MainWindow_ProfileSync_012", snapshot.QuantityItems.RaidOccupiedSlots, contentChanged));
                    }
                    if (sceneChanged && !firstLoad)
                    {
                        var message = EditorText.Get(_quantitySaveContext == QuantityItemSaveContext.Raid
                            ? "MainWindow_ProfileSync_SwitchedToRaid" : "MainWindow_ProfileSync_SwitchedToTown");
                        if (hadSelectedItem && _itemKeys.Count == 0)
                            message = EditorText.Format("MainWindow_ProfileSync_ReselectItem", message);
                        AppendStatus(message);
                    }
                    if (_lastSyncError is not null) AppendStatus(EditorText.Get("MainWindow_ProfileSync_014"));
                    _lastSyncError = _lastSyncDiagnostic = null;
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
            var message = EditorText.StatusError(ex);
            ProfileSyncStatusTextBlock.ToolTip = message;
            if (_lastSyncDiagnostic != ex.Message || _lastSyncError != message)
                CrashDiagnostics.RecordStatus(EditorText.Format("MainWindow_ProfileSync_017", message),
                    DiagnosticLogLevel.Warning, message == ex.Message && ex.InnerException is null ? null : ex);
            _lastSyncDiagnostic = ex.Message;
            _lastSyncError = message;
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

    private bool IsPublishedSnapshot(ProfileCatalogState snapshot) =>
        _catalogFileHashes is not null && !HasCatalogContentChanges(snapshot) &&
        _catalogQuestBoardArtworkFingerprint == snapshot.QuestBoardArtworkFingerprint &&
        _catalogBattleMapArtworkFingerprint == snapshot.BattleMapArtworkFingerprint &&
        ProfileCatalogSnapshotReader.HashesEqual(_catalogFileHashes, snapshot.FileHashes);

    // The reader distinguishes actual resource changes from showing or hiding the board.
    private bool HasCatalogContentChanges(ProfileCatalogState snapshot) =>
        _catalogRevision != snapshot.CatalogRevision;

    private bool NeedsBattleMaintenance(ProfileCatalogState snapshot) =>
        _catalogFileHashes is null || _maintenanceRetryPending ||
        HasCatalogContentChanges(snapshot) ||
        new[] { "persist.game.json", "persist.map.json", "persist.raid.json", "raid_save", "retained_raids" }
            .Any(name => _catalogFileHashes.GetValueOrDefault(name) != snapshot.FileHashes.GetValueOrDefault(name));

    private void ReportMaintenanceError(Exception error)
    {
        var message = EditorText.Get("MainWindow_ProfileSync_018") + EditorText.StatusError(error);
        if (_lastMaintenanceMessage != message) AppendStatus(message);
        _lastMaintenanceMessage = message;
        _maintenanceRetryPending = true;
    }

    private void CompleteUnchangedSync(ProfileCatalogState snapshot)
    {
        if (_lastSyncError is not null) AppendStatus(EditorText.Get("MainWindow_ProfileSync_014"));
        _lastSyncError = _lastSyncDiagnostic = null;
        var wasReady = _syncReady;
        _syncReady = !_syncInvalidated;
        if (!wasReady && _syncReady)
        {
            LocalizedUi.Set(ProfileSyncStatusTextBlock, TextBlock.TextProperty, () => EditorText.Format("BattleMapView_LiveRefresh_008", snapshot.ReadAtUtc.ToLocalTime()));
            LocalizedUi.Set(ProfileSyncStatusTextBlock, FrameworkElement.ToolTipProperty, () => EditorText.Get("MainWindow_ProfileSync_015"));
        }
    }

}
