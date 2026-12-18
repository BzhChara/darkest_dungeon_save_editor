using System.IO;
using System.Windows;
using System.Windows.Controls;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class BattleMapView : UserControl
{
    public void ClearProfile()
    {
        unchecked { _profileGeneration++; }
        _profileDirectory = null;
        _profileId = null;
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
        _gameDirectory = null;
        ConfigureOriginalMapAssets(null);
        ShowUnavailableState("BattleMapView_ProfileLifecycle_004");
    }

    internal void InitializeProfile(ActiveContentSnapshot activeContent, DsonSaveCodec codec, string? gameDirectory,
        string? workshopDirectory, string? localModDirectory, ManagedBattleEncounterBridgeService maintenance)
    {
        var profile = activeContent.Profile;
        var profileDirectory = Path.GetFullPath(profile.ProfileDirectory);
        unchecked { _profileGeneration++; }
        DismissProfileMenu();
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
        _managedEncounterBridgeService = maintenance;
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

    private void ShowUnavailableState(string messageKey)
    {
        ClearRaidState();
        MapCanvas.Children.Clear();
        MapCanvas.Visibility = Visibility.Collapsed;
        EmptyStatePanel.Visibility = Visibility.Visible;
        LocalizedUi.Set(EmptyStateTitleTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_008"));
        LocalizedUi.Set(EmptyStateTextBlock, TextBlock.TextProperty, () => EditorText.Get(messageKey));
        PrototypeBadge.Visibility = Visibility.Collapsed;
        ZoomOutButton.IsEnabled = false;
        ZoomInButton.IsEnabled = false;
        ResetZoomButton.IsEnabled = false;
        ZoomTextBlock.Text = "100%";
        ForceTownButton.IsEnabled = false;
        ForceCompleteQuestButton.IsEnabled = false;
        LocalizedUi.Set(MapTitleTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_ProfileLifecycle_025"));
        LocalizedUi.Set(MapSelectionTextBlock, TextBlock.TextProperty, () => EditorText.Get("BattleMapView_ProfileLifecycle_026"));
    }

}
