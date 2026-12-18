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

    private static bool MatchesExpedition(BattleMapSnapshot map, ProfileCatalogState profile) =>
        map.MapSavePath.Equals(profile.Content.Profile.MapSavePath, StringComparison.OrdinalIgnoreCase) &&
        map.MapSha256.Equals(profile.FileHashes["persist.map.json"], StringComparison.OrdinalIgnoreCase) &&
        map.RaidSha256.Equals(profile.FileHashes["persist.raid.json"], StringComparison.OrdinalIgnoreCase);

    public async Task SynchronizeProfileAsync(ProfileCatalogSnapshot profileSnapshot, bool contentChanged,
        CancellationToken cancellationToken, CatalogBuild? build = null)
    {
        var map = await PrepareProfileAsync(profileSnapshot, profileSnapshot.QuantityItems.SaveContext,
            contentChanged, cancellationToken, build ?? new CatalogBuild());
        cancellationToken.ThrowIfCancellationRequested();
        map?.Publish();
    }

    internal sealed record PreparedMap(Action Publish, bool RebuiltDefinitions = false);

    // The shared monitor waits for all pages and the final disk check before
    // applying this action on the dispatcher. A failed read leaves the old map intact.
    internal async Task<PreparedMap?> PrepareProfileAsync(ProfileCatalogState profileSnapshot, QuantityItemSaveContext scene,
        bool contentChanged, CancellationToken cancellationToken, CatalogBuild build, CatalogDiagnosticBatch? diagnostics = null)
    {
        var generation = _profileGeneration;
        if (_profileDirectory is null || _snapshotReader is null ||
            !Path.GetFullPath(_profileDirectory).Equals(
                Path.GetFullPath(profileSnapshot.Content.Profile.ProfileDirectory), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _profileGeneration) return null;
            var content = profileSnapshot.Content;
            void PublishContent()
            {
                _activeContentSnapshot = content;
                _profile = content.Profile;
                if (contentChanged || _mapArtworkFingerprint is null)
                {
                    DismissProfileMenu();
                    ConfigureOriginalMapAssets(_gameDirectory, content, profileSnapshot.BattleMapImagePaths);
                    _mapArtworkFingerprint = profileSnapshot.BattleMapArtworkFingerprint;
                    foreach (var cell in _cells) RefreshCellVisual(cell);
                }
            }

            if (scene == QuantityItemSaveContext.Town)
            {
                return new PreparedMap(() =>
                {
                    if (generation != _profileGeneration) return;
                    PublishContent();
                    if (contentChanged)
                    {
                        _encounterCatalog = null;
                        _roomAttachmentCatalog = null;
                    }
                    if (_currentSnapshot is not null || _isRaidAvailable)
                    {
                        if (UsesSharedProfileMonitor) ClearRaidState();
                        else ShowUnavailableState("BattleMapView_ProfileSync_001", "BattleMapView_LiveRefresh_006");
                    }
                });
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
                return new PreparedMap(() =>
                {
                    if (generation != _profileGeneration) return;
                    PublishContent();
                    _encounterCatalog = null;
                    _roomAttachmentCatalog = null;
                    RenderSnapshot(snapshot, fitToView: false);
                });
            }

            var priorEncounters = _encounterCatalog;
            var encountersTask = contentChanged || priorEncounters is null || priorEncounters.DungeonId != snapshot.DungeonId ||
                priorEncounters.Difficulty != snapshot.Difficulty
                ? Task.Run(() => build.LoadEncounters(content, snapshot), cancellationToken) : Task.FromResult(priorEncounters);
            var attachmentsTask = ReadAttachmentsAsync();
            await Task.WhenAll(encountersTask, attachmentsTask);
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _profileGeneration) return null;
            var encounters = await encountersTask;
            var attachments = await attachmentsTask;
            if (diagnostics is not null)
            {
                RecordEncounterDiagnostics(snapshot, encounters, diagnostics);
                if (attachments is not null) RecordAttachmentDiagnostics(snapshot, attachments, diagnostics);
            }

            var rebuiltDefinitions = !ReferenceEquals(encounters, priorEncounters) ||
                (attachments is not null && !ReferenceEquals(attachments, _roomAttachmentCatalog));
            return new PreparedMap(() =>
            {
                if (generation != _profileGeneration) return;
                PublishContent();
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
                if (!ReferenceEquals(snapshot, _currentSnapshot))
                    RenderSnapshot(snapshot, fitToView: _currentSnapshot is null || _fitToView);
            }, rebuiltDefinitions);

            async Task<BattleRoomAttachmentCatalogResult?> ReadAttachmentsAsync()
            {
                var cached = _roomAttachmentCatalog;
                if (!contentChanged && cached is not null && cached.Guard.RequestedDungeonId == snapshot.DungeonId &&
                    cached.Guard.RequestedDifficulty == snapshot.Difficulty) return cached;
                try
                {
                    return await Task.Run(() =>
                        build.LoadRoomAttachments(content, snapshot.DungeonId, snapshot.Difficulty), cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    // Match initial loading: an unavailable prop catalog must
                    // not keep every other page in the shared sync retry loop.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != _profileGeneration) return null;
                    CrashDiagnostics.RecordException("BattleMap: room attachment catalog", error,
                        EditorText.Format("BattleMapView_ProfileLifecycle_014", content.Profile.ProfileId, snapshot.DungeonId, snapshot.Difficulty));
                    return null;
                }
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }
}
