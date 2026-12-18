using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record EditorBattlePlacement(string AreaId, string TileId, int MashType, int MashIndex,
    IReadOnlyList<string> MonsterIds);

/// <summary>Successful map commits are the placement journal; failed previews/backups never grant ownership.</summary>
internal sealed class EditorBattleHistory(DsonSaveCodec codec, SaveEditorLocations locations)
{
    internal const string CleanupOperation = "ReconcileEditorBattles";
    private readonly Dictionary<string, (string Hash, string Identity)> _legacyIdentities = new(StringComparer.OrdinalIgnoreCase);

    internal static string RaidIdentity(JsonObject map, JsonObject raid)
    {
        var root = JsonSupport.RequireObject(raid, "base_root");
        // generated_N and fixed-map topology can both recur. The raid start stamp
        // must participate; never infer ownership from the map shape alone.
        if (root["start_elapsed_time"] is not JsonValue stamp || !stamp.TryGetValue<long>(out _)) return string.Empty;
        var instance = JsonSupport.RequireObject(root, "raid_instance");
        var staticAreas = JsonSupport.RequireObject(map, "base_root", "map", "static_dynamic", "static_save", "base_root", "areas");
        var topology = new JsonObject();
        foreach (var area in staticAreas.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (area.Value is not JsonObject value) throw new InvalidDataException(EditorText.Get("EditorBattleHistory_001"));
            var tiles = new JsonObject();
            foreach (var tile in JsonSupport.RequireObject(value, "tiles").OrderBy(pair => pair.Key, StringComparer.Ordinal))
                tiles[tile.Key] = new JsonObject { ["type"] = tile.Value?["type"]?.DeepClone(),
                    ["mappos"] = tile.Value?["mappos"]?.DeepClone(), ["door_to"] = tile.Value?["door_to"]?.DeepClone() };
            topology[area.Key] = new JsonObject { ["id"] = value["id"]?.DeepClone(), ["kind"] = value["kind"]?.DeepClone(), ["tiles"] = tiles };
        }
        var identity = new JsonObject { ["start"] = stamp.DeepClone(), ["topology"] = topology };
        foreach (var name in new[] { "id", "map_name", "dungeon", "difficulty", "length", "type", "is_plot_quest" })
            identity[name] = instance[name]?.DeepClone();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToJsonString())));
    }

    internal async Task<IReadOnlyList<EditorBattlePlacement>> ReadAsync(SaveProfile profile, BattleMapSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var relative = Path.GetRelativePath(profile.ProfileDirectory, Path.GetDirectoryName(snapshot.MapSavePath)!);
        var raidDirectory = relative == "." ? string.Empty : RaidSaveLocation.NormalizeRelative(relative);
        var records = new List<(JsonObject Manifest, string Directory, DateTime Time, JsonArray? Placements)>();
        foreach (var backup in ProfileBackupPaths.Directories(locations, profile).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var marker = Path.Combine(backup, "commit-result.json");
            var manifestPath = Path.Combine(backup, "backup-manifest.json");
            if (!File.Exists(marker) || !File.Exists(manifestPath)) continue;
            var manifest = JsonSupport.ReadObject(manifestPath);
            var operation = JsonSupport.ReadString(manifest, "operation");
            if (operation is not ("PlaceBattle" or "DeleteContent" or "PlaceContent" or CleanupOperation)) continue;
            if (!ProfileBackupPaths.Matches(manifest, profile)) continue;
            if (operation == CleanupOperation && File.Exists(Path.Combine(backup, "maintenance-recovered.json"))) continue;
            bool SameRaidDirectory(JsonObject entry, bool required = false)
            {
                var path = entry["RaidSaveRelativeDirectory"]?.GetValue<string>();
                if (required && path is null) throw new InvalidDataException(manifestPath);
                return RaidSaveLocation.NormalizeRelative(path ?? string.Empty).Equals(raidDirectory, StringComparison.OrdinalIgnoreCase);
            }
            JsonArray? updated = null;
            if (operation == CleanupOperation && JsonSupport.ReadInt(manifest, "version") >= 3)
            {
                var maps = manifest["Maps"] as JsonArray ?? throw new InvalidDataException(manifestPath);
                var map = maps.Select(node => node as JsonObject ?? throw new InvalidDataException(manifestPath))
                    .SingleOrDefault(entry => SameRaidDirectory(entry, required: true) && snapshot.RaidIdentity.Length != 0 &&
                        JsonSupport.ReadString(entry, "RaidIdentity") == snapshot.RaidIdentity);
                if (map is null) continue;
                updated = map["Placements"] as JsonArray ?? throw new InvalidDataException(manifestPath);
            }
            else
            {
                if (!SameRaidDirectory(manifest)) continue;
                if (operation == CleanupOperation && (snapshot.RaidIdentity.Length == 0 ||
                        JsonSupport.ReadString(manifest, "RaidIdentity") != snapshot.RaidIdentity)) continue;
            }
            if (!SaveCommitMarker.IsComplete(marker, profile.ProfileDirectory))
                throw new InvalidDataException(EditorText.Format("EditorBattleHistory_002", marker));
            var commit = JsonSupport.ReadObject(marker);
            var time = commit["CommittedAtUtc"]?.GetValue<DateTime>() ?? throw new InvalidDataException(EditorText.Format("EditorBattleHistory_003", marker));
            records.Add((manifest, backup, time, updated));
        }
        var placements = new Dictionary<(string, string), EditorBattlePlacement>();
        var ordered = records.OrderBy(record => record.Time).ThenBy(record => record.Directory, StringComparer.Ordinal).ToArray();
        // Older cleanups retired every placement. A multi-map commit replaces only
        // the matching expedition's history with its surviving, reindexed cells.
        var retired = Array.FindLastIndex(ordered, record => record.Placements is not null ||
            (JsonSupport.ReadString(record.Manifest, "operation") == CleanupOperation && record.Manifest["Invalidated"]?.GetValue<bool>() == true));
        if (retired >= 0 && ordered[retired].Placements is { } survivors)
        {
            foreach (var node in survivors)
            {
                // Zero is a valid type and index. An omitted constructor argument
                // must never acquire ownership of the first hallway encounter.
                if (node is not JsonObject cell ||
                    JsonSupport.ReadInt(cell, "MashType") is not (>= 0 and <= 2) ||
                    JsonSupport.ReadInt(cell, "MashIndex") is not >= 0 ||
                    cell.Deserialize<EditorBattlePlacement>(JsonSupport.SerializerOptions) is not { MonsterIds.Count: > 0 and <= 4 } placement ||
                    placement.MonsterIds.Any(string.IsNullOrWhiteSpace) ||
                    string.IsNullOrWhiteSpace(placement.AreaId) || string.IsNullOrWhiteSpace(placement.TileId) ||
                    !placements.TryAdd((placement.AreaId, placement.TileId), placement))
                    throw new InvalidDataException(EditorText.Format("EditorBattleHistory_002", ordered[retired].Directory));
            }
        }
        foreach (var record in ordered.Skip(retired + 1))
        {
            var data = record.Manifest;
            if (JsonSupport.ReadString(data, "operation") == CleanupOperation) continue;
            var identity = JsonSupport.ReadString(data, "RaidIdentity");
            if (identity.Length == 0) identity = await ReadLegacyIdentityAsync(record.Directory, data, cancellationToken).ConfigureAwait(false);
            if (identity.Length == 0 || snapshot.RaidIdentity.Length == 0)
                throw new InvalidOperationException(EditorText.Get("EditorBattleHistory_004"));
            if (identity != snapshot.RaidIdentity) continue;
            var area = JsonSupport.ReadString(data, "AreaId");
            var tile = JsonSupport.ReadString(data, "TileId");
            if (JsonSupport.ReadString(data, "operation") != "PlaceBattle")
            {
                placements.Remove((area, tile));
                continue;
            }
            var encounter = JsonSupport.RequireObject(data, "encounter");
            placements[(area, tile)] = new(area, tile, encounter["MashType"]!.GetValue<int>(),
                encounter["MashIndex"]!.GetValue<int>(), encounter["MonsterIds"]!.AsArray().Select(id => id!.GetValue<string>()).ToArray());
        }
        return placements.Values.Where(entry => snapshot.Areas.Any(area => area.AreaId == entry.AreaId &&
            area.Tiles.Any(tile => tile.TileId == entry.TileId && tile.MashType == entry.MashType &&
                tile.MashIndex == entry.MashIndex && IsBattle(tile.Content)))).ToArray();
    }

    private async Task<string> ReadLegacyIdentityAsync(string directory, JsonObject manifest, CancellationToken token)
    {
        var location = await RaidSaveLocation.ReadAsync(directory, codec, token, allowMissingGame: true).ConfigureAwait(false);
        var mapPath = location.MapPath;
        var raidPath = location.RaidPath;
        var mapHash = Hash(mapPath);
        var raidHash = Hash(raidPath);
        if (!mapHash.Equals(JsonSupport.ReadString(manifest, "MapOriginalSha256"), StringComparison.OrdinalIgnoreCase) ||
            !raidHash.Equals(JsonSupport.ReadString(manifest, "RaidOriginalSha256"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(EditorText.Format("EditorBattleHistory_005", directory));
        var key = mapHash + raidHash;
        if (_legacyIdentities.TryGetValue(directory, out var cached) && cached.Hash == key) return cached.Identity;
        var captured = await new BattleMapSnapshotReader(codec).LoadAsync(directory, token).ConfigureAwait(false);
        _legacyIdentities[directory] = (key, captured.RaidIdentity);
        return captured.RaidIdentity;
    }

    internal static bool IsBattle(BattleMapTileContent content) => content is BattleMapTileContent.Battle or
        BattleMapTileContent.Ambush or BattleMapTileContent.GuardedCurio or BattleMapTileContent.GuardedTreasure or
        BattleMapTileContent.AmbushCurio or BattleMapTileContent.AmbushTreasure;

    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
}
