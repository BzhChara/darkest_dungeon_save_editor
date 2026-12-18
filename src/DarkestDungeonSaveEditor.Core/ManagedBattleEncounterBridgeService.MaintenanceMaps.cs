using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class ManagedBattleEncounterBridgeService
{
    private sealed record BattleChange(EditorBattlePlacement Original, int? NewIndex);

    private sealed record MapMaintenance(BattleMapSnapshot Snapshot, string RelativeDirectory, bool Active,
        IReadOnlyList<BattleChange> Changes, IReadOnlyList<EditorBattlePlacement> Survivors);

    private async Task<List<MapMaintenance>> PlanMapsAsync(ActiveContentSnapshot finalContent, SaveProfile profile,
        bool inRaid, Dictionary<(string Dungeon, int Difficulty, int Type), HashSet<int>> oldBridgeBindings,
        HashSet<(string Dungeon, int Difficulty, int Type)> affectedBridgeTables,
        Dictionary<string, string> originalFiles, List<string> reasons, CancellationToken token)
    {
        var reader = new BattleMapSnapshotReader(_codec);
        _battleHistory ??= new EditorBattleHistory(_codec, _locations);
        var plans = new List<MapMaintenance>();
        var tables = new Dictionary<(string, int, int), IReadOnlyList<BattleEncounterDefinition>>();
        var foreign = finalContent.Sources.Where(source => IsOtherLocalBridge(profile, source)).ToArray();

        async Task InspectAsync(BattleMapSnapshot map, string relative, bool active)
        {
            // Even an unchanged pair can be a dependency of a package update.
            originalFiles[map.MapSavePath] = map.MapSha256;
            originalFiles[map.RaidSavePath] = map.RaidSha256;
            var placements = await _battleHistory.ReadAsync(profile, map, token).ConfigureAwait(false);
            foreach (var area in map.Areas)
            foreach (var tile in area.Tiles)
            {
                var key = (map.DungeonId, map.Difficulty, tile.MashType);
                if (EditorBattleHistory.IsBattle(tile.Content) && affectedBridgeTables.Contains(key) &&
                    oldBridgeBindings[key].Contains(tile.MashIndex) &&
                    !placements.Any(entry => entry.AreaId == area.AreaId && entry.TileId == tile.TileId))
                    throw new InvalidOperationException(EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_016",
                        area.AreaId, tile.TileId) + EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_017"));
            }

            var changes = new List<BattleChange>();
            var survivors = new List<EditorBattlePlacement>();
            foreach (var placement in placements)
            {
                var key = (map.DungeonId, map.Difficulty, placement.MashType);
                if (!tables.TryGetValue(key, out var rows))
                    tables[key] = rows = BattleEncounterCatalog.ReadMaintenanceTable(finalContent,
                        map.DungeonId, map.Difficulty, placement.MashType);
                // Duplicates can have different weights. Keep a valid binding, then
                // use the first equivalent formation in the final runtime order.
                var match = rows.Where(row => row.CanPlaceDirectly &&
                        row.MonsterIds.SequenceEqual(placement.MonsterIds, StringComparer.Ordinal) &&
                        !foreign.Any(source => IsWithinDirectory(row.SourcePath, source.Directory)))
                    .OrderByDescending(row => row.MashIndex == placement.MashIndex).FirstOrDefault();
                if (match?.MashIndex is int index)
                    survivors.Add(placement with { MashIndex = index });
                if (match?.MashIndex == placement.MashIndex) continue;
                changes.Add(new(placement, match?.MashIndex));
                reasons.Add(EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_007",
                    Path.GetRelativePath(profile.ProfileDirectory, map.MapSavePath), placement.AreaId, placement.TileId,
                    placement.MashType, placement.MashIndex, match?.MashIndex?.ToString() ?? "–"));
            }
            if (changes.Count > 0) plans.Add(new(map, relative, active, changes, survivors));
        }

        if (inRaid)
        {
            var current = await reader.LoadAsync(profile.ProfileDirectory, token).ConfigureAwait(false);
            await InspectAsync(current, profile.RaidSaveRelativeDirectory, true).ConfigureAwait(false);
        }
        foreach (var retained in ProfileSaveFiles.PersistentMaps(profile.ProfileDirectory))
        {
            if (inRaid && retained.MapPath.Equals(profile.MapSavePath, StringComparison.OrdinalIgnoreCase)) continue;
            var map = await reader.LoadPersistentAsync(profile.ProfileDirectory, retained.RelativeDirectory, token).ConfigureAwait(false);
            await InspectAsync(map, retained.RelativeDirectory, false).ConfigureAwait(false);
        }
        return plans;
    }

    private async Task<string> StageMapAsync(SaveProfile profile, MapMaintenance plan, string directory,
        List<BattleMapWriteGuard> guards, CancellationToken token)
    {
        var snapshot = plan.Snapshot;
        var guard = plan.Active
            ? await BattleMapWriteGuard.LoadAsync(profile, snapshot, _codec, directory, token).ConfigureAwait(false)
            : await BattleMapWriteGuard.LoadRetainedAsync(profile, snapshot, _codec, directory, token, plan.RelativeDirectory).ConfigureAwait(false);
        guards.Add(guard);
        foreach (var change in plan.Changes)
            BattleMapSaveEditor.UpdateRecordedBattle(guard.MapDocument, change.Original, change.NewIndex);
        var proposed = Path.Combine(directory, "map.proposed.json");
        var encoded = Path.Combine(directory, "map.encoded.json");
        var roundTrip = Path.Combine(directory, "map.roundtrip.json");
        JsonSupport.WriteObject(proposed, guard.MapDocument);
        await _codec.EncodeAsync(proposed, encoded, snapshot.MapSavePath, token).ConfigureAwait(false);
        await _codec.DecodeAsync(encoded, roundTrip, token).ConfigureAwait(false);
        if (!JsonNode.DeepEquals(guard.MapDocument, JsonSupport.ReadObject(roundTrip)) ||
            (DsonSaveCodec.IsDson(snapshot.MapSavePath) && !RevisionMatches(snapshot.MapSavePath, encoded)))
            throw new InvalidDataException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_021"));
        return encoded;
    }
}
