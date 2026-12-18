using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class BattleMapView : UserControl
{
    public void SetRaidAvailability(
        bool isAvailable,
        string? profileId = null,
        string? gameDirectory = null)
    {
        unchecked
        {
            _profileGeneration++;
        }
        CancelScheduledRefreshRetry();
        StopProfileMonitoring();
        _profileDirectory = null;
        _profileId = profileId;
        _profile = null;
        _codec = null;
        _activeContentSnapshot = null;
        _workshopDirectory = null;
        _localModDirectory = null;
        _snapshotReader = null;
        _editService = null;
        _forceTownSaveService = null;
        _managedEncounterBridgeService = null;
        _encounterCatalog = null;
        _roomAttachmentCatalog = null;
        _currentSnapshot = null;
        ConfigureOriginalMapAssets(gameDirectory);
        _selectedCell = null;
        if (isAvailable)
        {
            BuildPrototypeMap();
            ShowMapSurface();
            LocalizedUi.Set(MapTitleTextBlock, TextBlock.TextProperty, () => EditorText.Format("BattleMapView_ProfileLifecycle_001", (string.IsNullOrWhiteSpace(profileId) ? EditorText.Get("BattleMapView_MapConstruction_001") : profileId)));
            LocalizedUi.Set(MapSelectionTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_ProfileLifecycle_002"));
            LocalizedUi.Set(LiveStatusTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_ProfileLifecycle_003"));
            UpdateMapBadge();
            _fitToView = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitMapToViewport));
            return;
        }

        ShowUnavailableState("BattleMapView_ProfileLifecycle_004", "BattleMapView_ProfileLifecycle_005");
    }

    internal void InitializeProfile(SaveProfile profile, DsonSaveCodec codec, string? gameDirectory,
        ActiveContentSnapshot? activeContent, string? workshopDirectory, string? localModDirectory)
    {
        var profileDirectory = Path.GetFullPath(profile.ProfileDirectory);
        unchecked { _profileGeneration++; }
        DismissProfileMenu();
        CancelScheduledRefreshRetry();
        StopProfileMonitoring();
        _profileDirectory = profileDirectory;
        _profileId = string.IsNullOrWhiteSpace(profile.ProfileId)
            ? Path.GetFileName(profileDirectory)
            : profile.ProfileId;
        _profile = profile;
        _codec = codec;
        _activeContentSnapshot = activeContent;
        _workshopDirectory = string.IsNullOrWhiteSpace(workshopDirectory)
            ? null
            : Path.GetFullPath(workshopDirectory);
        _localModDirectory = string.IsNullOrWhiteSpace(localModDirectory)
            ? null
            : Path.GetFullPath(localModDirectory);
        _snapshotReader = new BattleMapSnapshotReader(codec);
        _editService = new BattleMapEditService(codec, SaveLocations, GameRunningProbe);
        _forceTownSaveService = new ForceTownSaveService(codec, SaveLocations, GameRunningProbe);
        _managedEncounterBridgeService = new ManagedBattleEncounterBridgeService(codec, SaveLocations, GameRunningProbe);
        _encounterCatalog = null;
        _roomAttachmentCatalog = null;
        _currentSnapshot = null;
        _gameDirectory = gameDirectory;
        _mapArtworkFingerprint = null;
    }

    private static void RecordEncounterDiagnostics(BattleMapSnapshot snapshot, BattleEncounterCatalogResult encounters,
        CatalogDiagnosticBatch diagnosticBatch)
    {
        var directByType = encounters.DirectEncounters
            .GroupBy(encounter => encounter.MashType)
            .ToDictionary(group => group.Key, group => group.Count());
        var bridgeByType = encounters.BridgeEncounters
            .GroupBy(encounter => encounter.MashType)
            .ToDictionary(group => group.Key, group => group.Count());
        diagnosticBatch.Add(EditorText.Get("BattleMapView_Commands_032"), encounters.Issues);
        CrashDiagnostics.RecordStatus(
            EditorText.Format("BattleMapView_ProfileLifecycle_008", snapshot.DungeonId, snapshot.Difficulty) +
            EditorText.Format("BattleMapView_ProfileLifecycle_009", directByType.GetValueOrDefault(0)) +
            EditorText.Format("BattleMapView_ProfileLifecycle_010", directByType.GetValueOrDefault(1)) +
            EditorText.Format("BattleMapView_ProfileLifecycle_011", directByType.GetValueOrDefault(2)) +
            EditorText.Format("BattleMapView_ProfileLifecycle_012", bridgeByType.GetValueOrDefault(0)) +
            EditorText.Format("BattleMapView_ProfileLifecycle_010", bridgeByType.GetValueOrDefault(1)) +
            EditorText.Format("BattleMapView_ProfileLifecycle_011", bridgeByType.GetValueOrDefault(2)) +
            EditorText.Get("BattleMapView_ProfileLifecycle_013"));
    }

    private static void RecordAttachmentDiagnostics(BattleMapSnapshot snapshot, BattleRoomAttachmentCatalogResult attachments,
        CatalogDiagnosticBatch diagnosticBatch)
    {
        diagnosticBatch.Add(EditorText.Get("BattleMapView_ProfileLifecycle_015"), attachments.Issues);
        CrashDiagnostics.RecordStatus(
            EditorText.Format("BattleMapView_ProfileLifecycle_016", attachments.Curios.Count) +
            EditorText.Format("BattleMapView_ProfileLifecycle_017", attachments.Treasures.Count) +
            EditorText.Format("BattleMapView_ProfileLifecycle_018", attachments.HallCurios.Count) +
            EditorText.Format("BattleMapView_ProfileLifecycle_019", snapshot.DungeonId) +
            EditorText.Format("BattleMapView_ProfileLifecycle_020", attachments.GetCandidates(BattleRoomAttachmentKind.Trap, snapshot.DungeonId).Count) +
            EditorText.Format("BattleMapView_ProfileLifecycle_021", attachments.GetCandidates(BattleRoomAttachmentKind.Obstacle, snapshot.DungeonId).Count) +
            EditorText.Get("BattleMapView_ProfileLifecycle_022"));
    }

    public async Task<BattleMapSnapshot?> LoadProfileAsync(
        SaveProfile profile,
        DsonSaveCodec codec,
        string? gameDirectory,
        ActiveContentSnapshot? activeContent = null,
        string? workshopDirectory = null,
        string? localModDirectory = null,
        CancellationToken cancellationToken = default,
        CatalogDiagnosticBatch? diagnosticBatch = null,
        CatalogBuild? build = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(codec);
        var ownsDiagnosticBatch = diagnosticBatch is null;
        diagnosticBatch ??= new CatalogDiagnosticBatch();
        InitializeProfile(profile, codec, gameDirectory, activeContent, workshopDirectory, localModDirectory);
        var profileDirectory = _profileDirectory!;
        var generation = _profileGeneration;
        build ??= new CatalogBuild();
        ConfigureOriginalMapAssets(gameDirectory, activeContent, build: build);
        ShowUnavailableState("BattleMapView_ProfileLifecycle_006", "BattleMapView_ProfileLifecycle_007");

        BattleMapSnapshot? snapshot = null;
        try
        {
            var location = await RaidSaveLocation.ReadAsync(profileDirectory, codec, cancellationToken);
            var mapExists = File.Exists(location.MapPath);
            var raidExists = File.Exists(location.RaidPath);
            if (mapExists && raidExists)
            {
                snapshot = await LoadSnapshotWithRetryAsync(_snapshotReader!, profileDirectory, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _profileGeneration)
                {
                    return null;
                }

                if (activeContent is not null && !snapshot.IsWaveBattle && !snapshot.IsTutorialRaid)
                {
                    try
                    {
                        _encounterCatalog = await Task.Run(
                            () => build.LoadEncounters(activeContent, snapshot),
                            cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        RecordEncounterDiagnostics(snapshot, _encounterCatalog, diagnosticBatch);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _encounterCatalog = null;
                        CrashDiagnostics.RecordException(
                            "BattleMap: encounter catalog",
                            ex,
                            EditorText.Format("BattleMapView_ProfileLifecycle_014", profile.ProfileId, snapshot.DungeonId, snapshot.Difficulty));
                    }
                    if (generation != _profileGeneration)
                    {
                        return null;
                    }

                    try
                    {
                        _roomAttachmentCatalog = await Task.Run(
                            () => build.LoadRoomAttachments(activeContent, snapshot.DungeonId, snapshot.Difficulty),
                            cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        RecordAttachmentDiagnostics(snapshot, _roomAttachmentCatalog, diagnosticBatch);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _roomAttachmentCatalog = null;
                        CrashDiagnostics.RecordException(
                            "BattleMap: room attachment catalog",
                            ex,
                            EditorText.Format("BattleMapView_ProfileLifecycle_014", profile.ProfileId, snapshot.DungeonId, snapshot.Difficulty));
                    }
                    if (generation != _profileGeneration)
                    {
                        return null;
                    }
                }

                RenderSnapshot(snapshot, fitToView: true);
            }
            else if (!mapExists && !raidExists)
            {
                ShowUnavailableState("BattleMapView_ProfileLifecycle_023", "BattleMapView_LiveRefresh_006");
            }
            else
            {
                ShowUnavailableState("BattleMapView_LiveRefresh_002", "BattleMapView_LiveRefresh_003");
                ScheduleRefreshRetry(generation);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            if (generation == _profileGeneration)
            {
                ShowUnavailableState("BattleMapView_ProfileLifecycle_024", "BattleMapView_LiveRefresh_003");
                ScheduleRefreshRetry(generation);
            }
            throw;
        }
        finally
        {
            if (ownsDiagnosticBatch)
            {
                CrashDiagnostics.RecordCatalogDiagnostics(diagnosticBatch);
            }
            if (generation == _profileGeneration)
            {
                StartProfileMonitoring();
            }
        }

        // Close the small initial-read/monitor-baseline race. If the game completed another
        // write between those operations, this hash comparison immediately adopts that state.
        if (!UsesSharedProfileMonitor && generation == _profileGeneration)
        {
            await RefreshLiveSnapshotAsync(generation);
        }

        return snapshot;
    }

    public void ClearProfile() => SetRaidAvailability(false);

    private void ShowMapSurface()
    {
        _isRaidAvailable = true;
        MapCanvas.Visibility = Visibility.Visible;
        MapCanvas.IsHitTestVisible = !_isApplyingEdit;
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        PrototypeBadge.Visibility = Visibility.Visible;
        ZoomOutButton.IsEnabled = true;
        ZoomInButton.IsEnabled = true;
        ResetZoomButton.IsEnabled = true;
        UpdateForceActionAvailability();
    }

    private void ClearRaidState()
    {
        DismissProfileMenu();
        _isRaidAvailable = false;
        _selectedCell = null;
        _currentSnapshot = null;
        _cells.Clear();
        UpdateForceActionAvailability();
    }

    private void ShowUnavailableState(string messageKey, string liveStatusKey, params object[] messageArguments)
    {
        ClearRaidState();
        MapCanvas.Children.Clear();
        MapCanvas.Visibility = Visibility.Collapsed;
        EmptyStatePanel.Visibility = Visibility.Visible;
        LocalizedUi.Set(EmptyStateTitleTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_008"));
        LocalizedUi.Set(EmptyStateTextBlock, TextBlock.TextProperty, () => EditorText.Format(messageKey, messageArguments));
        PrototypeBadge.Visibility = Visibility.Collapsed;
        ZoomOutButton.IsEnabled = false;
        ZoomInButton.IsEnabled = false;
        ResetZoomButton.IsEnabled = false;
        ZoomTextBlock.Text = "100%";
        ForceTownButton.IsEnabled = false;
        ForceCompleteQuestButton.IsEnabled = false;
        LocalizedUi.Set(MapTitleTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_ProfileLifecycle_025"));
        LocalizedUi.Set(MapSelectionTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_ProfileLifecycle_026"));
        LocalizedUi.Set(LiveStatusTextBlock, TextBlock.TextProperty, () => EditorText.Get(liveStatusKey));
    }

}
