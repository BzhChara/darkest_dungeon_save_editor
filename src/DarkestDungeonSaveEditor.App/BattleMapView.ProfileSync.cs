using System.IO;
using System.Windows;
using System.Windows.Controls;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class BattleMapView : UserControl
{
    private readonly ProfileSelectionDialog _picker = new();

    private void MapAvailabilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && MapViewport is not null) DismissProfileMenu();
    }

    public void DismissProfileMenu()
    {
        CloseActiveContextMenu();
        _picker.Dismiss();
        EndMapPan();
    }

    private bool _usesSharedProfileMonitor;
    public bool UsesSharedProfileMonitor
    {
        get => _usesSharedProfileMonitor;
        set
        {
            _usesSharedProfileMonitor = value;
            LiveStatusTextBlock.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            if (value)
            {
                StopProfileMonitoring();
                CancelScheduledRefreshRetry();
            }
        }
    }

    internal bool DisplaysExpedition(ProfileCatalogSnapshot profile) =>
        _currentSnapshot is { } map && MatchesExpedition(map, profile);

    private static bool MatchesExpedition(BattleMapSnapshot map, ProfileCatalogSnapshot profile) =>
        map.MapSavePath.Equals(profile.Content.Profile.MapSavePath, StringComparison.OrdinalIgnoreCase) &&
        map.MapSha256.Equals(profile.FileHashes["persist.map.json"], StringComparison.OrdinalIgnoreCase) &&
        map.RaidSha256.Equals(profile.FileHashes["persist.raid.json"], StringComparison.OrdinalIgnoreCase);

    public async Task SynchronizeProfileAsync(ProfileCatalogSnapshot profileSnapshot, bool contentChanged,
        CancellationToken cancellationToken, CatalogBuild? build = null)
    {
        var generation = _profileGeneration;
        if (_profileDirectory is null || _snapshotReader is null ||
            !Path.GetFullPath(_profileDirectory).Equals(
                Path.GetFullPath(profileSnapshot.Content.Profile.ProfileDirectory), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _profileGeneration) return;
            var content = profileSnapshot.Content;
            _profile = content.Profile;
            // Artwork-only refresh experiment (disabled):
            // if (contentChanged || _mapArtworkFingerprint != profileSnapshot.BattleMapArtworkFingerprint)
            // The shared content policy now includes artwork changes. The empty
            // stamp still initializes this view on its first shared publication.
            if (contentChanged || _mapArtworkFingerprint is null)
            {
                DismissProfileMenu();
                ConfigureOriginalMapAssets(_gameDirectory, content, profileSnapshot.BattleMapImagePaths);
                _mapArtworkFingerprint = profileSnapshot.BattleMapArtworkFingerprint;
                foreach (var cell in _cells) RefreshCellVisual(cell);
            }
            if (profileSnapshot.QuantityItems.SaveContext == QuantityItemSaveContext.Town)
            {
                _activeContentSnapshot = content;
                if (contentChanged)
                {
                    _encounterCatalog = null;
                    _roomAttachmentCatalog = null;
                }
                if (_currentSnapshot is not null || _isRaidAvailable)
                {
                    // The shared monitor switches to the quest board after its final
                    // checks. Retain the disabled frame until that publication, rather
                    // than briefly showing the standalone view's town placeholder.
                    if (UsesSharedProfileMonitor) ClearRaidState();
                    else ShowUnavailableState("BattleMapView_ProfileSync_001", "BattleMapView_LiveRefresh_006");
                }
                return;
            }

            var snapshot = _currentSnapshot;
            if (snapshot is null || !MatchesExpedition(snapshot, profileSnapshot))
            {
                snapshot = await LoadSnapshotWithRetryAsync(_snapshotReader, _profileDirectory, cancellationToken);
            }
            if (!MatchesExpedition(snapshot, profileSnapshot))
                throw new IOException(EditorText.Get("BattleMapView_ProfileSync_002"));

            if (snapshot.IsWaveBattle || snapshot.IsTutorialRaid)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _profileGeneration) return;
                _activeContentSnapshot = content;
                _encounterCatalog = null;
                _roomAttachmentCatalog = null;
                RenderSnapshot(snapshot, fitToView: false);
                return;
            }

            build ??= new CatalogBuild();
            var encounters = _encounterCatalog;
            if (contentChanged || encounters is null || encounters.DungeonId != snapshot.DungeonId ||
                encounters.Difficulty != snapshot.Difficulty)
            {
                encounters = await Task.Run(() => build.LoadEncounters(content, snapshot), cancellationToken);
            }
            var attachments = _roomAttachmentCatalog;
            if (contentChanged || attachments is null || attachments.Guard.RequestedDungeonId != snapshot.DungeonId ||
                attachments.Guard.RequestedDifficulty != snapshot.Difficulty)
            {
                try
                {
                    attachments = await Task.Run(() =>
                        build.LoadRoomAttachments(content, snapshot.DungeonId, snapshot.Difficulty), cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    // Match initial loading: an unavailable prop catalog must
                    // not keep every other page in the shared sync retry loop.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != _profileGeneration) return;
                    attachments = null;
                    CrashDiagnostics.RecordException("BattleMap: room attachment catalog", error,
                        EditorText.Format("BattleMapView_ProfileLifecycle_014", content.Profile.ProfileId, snapshot.DungeonId, snapshot.Difficulty));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _profileGeneration) return;

            // Content configuration is unchanged on ordinary saves. Keep definition fingerprints,
            // while rebinding every candidate to the newly verified game-save hash.
            BattleEncounterDefinition Rebind(BattleEncounterDefinition item) => item with
            {
                TableGuard = item.TableGuard with { GameSaveSha256 = content.SourceGameSha256 }
            };
            _encounterCatalog = encounters with
            {
                TableGuard = encounters.TableGuard with { GameSaveSha256 = content.SourceGameSha256 },
                Encounters = encounters.Encounters.Select(Rebind).ToArray(),
                BridgeEncounters = encounters.BridgeEncounters.Select(Rebind).ToArray()
            };
            _roomAttachmentCatalog = null;
            if (attachments is not null)
            {
                var guard = attachments.Guard with { GameSaveSha256 = content.SourceGameSha256 };
                _roomAttachmentCatalog = attachments with
                {
                    Guard = guard,
                    Definitions = attachments.Definitions.Select(item => item with { CatalogGuard = guard }).ToArray()
                };
            }
            _activeContentSnapshot = content;
            if (!ReferenceEquals(snapshot, _currentSnapshot))
                RenderSnapshot(snapshot, fitToView: _currentSnapshot is null || _fitToView);
        }
        finally
        {
            _refreshGate.Release();
        }
    }
}
