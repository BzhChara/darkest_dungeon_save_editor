using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class MainWindow
{
    // Set only by a successful writer. The shared edit runner owns this result
    // until the map gate has been released and the matching view is ready.
    private ProfileCatalogCommit? _completedCommit;

    private async Task<bool> TryRefreshCommitAsync(ProfileCatalogCommit commit)
    {
        if (_catalogSnapshotReader is not { } reader || _catalogFileHashes is not { } published ||
            _catalogSyncCancellation is null || !_syncReady || _syncRequested || _syncInProgress ||
            _contentRefreshRequested || _syncInvalidated || _catalogCloseRequested || ObserveGameProcess()) return false;

        var token = _catalogSyncCancellation.Token;
        var generation = _catalogGeneration;
        var gameVersion = _gameStateVersion;
        bool Interrupted() => token.IsCancellationRequested || generation != _catalogGeneration ||
            _catalogCloseRequested || ObserveGameProcess() || gameVersion != _gameStateVersion ||
            _syncRequested || _syncInvalidated;
        _syncReady = false;
        try
        {
            var previousQuantities = reader.CurrentSnapshot?.QuantityItems;
            var snapshot = await Task.Run(() => reader.RefreshCommittedAsync(commit, published, token), token);
            if (snapshot is null || Interrupted()) return false;
            RecordQuantitySaveIssues(previousQuantities, snapshot.QuantityItems, _loadingDiagnostics);

            // Map commands already rendered their readback. A backpack write
            // also changes persist.raid.json, so the map needs a fresh guard.
            if (commit.Files.Any(file => file.FileName is "persist.map.json" or "persist.raid.json") &&
                !BattleMapPanel.DisplaysExpedition(snapshot))
            {
                await BattleMapPanel.SynchronizeProfileAsync(snapshot, contentChanged: false, token);
                if (Interrupted() || !BattleMapPanel.DisplaysExpedition(snapshot)) return false;
            }
            if (commit.Files.Any(file => file.FileName is "persist.quest.json" or "persist.progression.json"))
                QuestBoardPanel.SynchronizeProfile(snapshot.QuestBoard, snapshot.QuestBoardCatalog, contentChanged: false);
            if (commit.Files.Any(file => file.FileName == "persist.roster.json") && _heroCatalog is { } catalog)
            {
                var previousRoster = RosterPanel.Source;
                var accessories = _allTrinkets;
                var roster = await Task.Run(() => HeroRoster.Load(new CatalogBuild(), snapshot, catalog, accessories, previousRoster), token);
                if (Interrupted()) return false;
                RosterPanel.SetRoster(roster);
            }
            if (!ReferenceEquals(_allItems, snapshot.QuantityItems.Items))
            {
                var previous = _allItems;
                _allItems = snapshot.QuantityItems.Items;
                try { RefreshCatalogRowsPreservingInput(sceneChanged: false, contentChanged: false); }
                catch
                {
                    // The normal sync uses reference equality to decide whether to rebind the rows.
                    _allItems = previous;
                    throw;
                }
            }
            _catalogQuestBoardArtworkFingerprint = snapshot.QuestBoardArtworkFingerprint;
            _catalogFileHashes = snapshot.FileHashes;
            CompleteUnchangedSync(snapshot);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            CrashDiagnostics.RecordException("Post-write refresh", error);
            return false;
        }
    }
}
