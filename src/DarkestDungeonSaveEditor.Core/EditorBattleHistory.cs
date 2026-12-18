using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record EditorBattlePlacement(string AreaId, string TileId, int MashType, int MashIndex,
    IReadOnlyList<string> MonsterIds);

/// <summary>Successful map commits are the placement journal; failed previews/backups never grant ownership.</summary>
internal sealed class EditorBattleHistory
{
    internal const string CleanupOperation = "ReconcileEditorBattles";

    internal static bool RecordsPlacements(string operation) => operation is
        nameof(BattleMapEditKind.PlaceBattle) or nameof(BattleMapEditKind.DeleteContent) or
        nameof(BattleMapEditKind.PlaceContent) or CleanupOperation;

    // beta.1 shipped single-map maintenance journals. Version 3 adds per-map survivors.
    internal static int MaintenanceVersion(JsonObject manifest, string backup)
    {
        var version = JsonSupport.ReadInt(manifest, "version");
        if (version is not (2 or 3))
            throw new InvalidDataException(EditorText.Format("Maintenance_UnsupportedVersion", backup));
        return version.Value;
    }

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

    private sealed record Entry(string Backup, DateTime? Time, string Operation, JsonObject Data, bool MultiMap);
    private readonly Dictionary<string, List<Entry>> _byDirectory = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _profileDirectory;
    internal string Stamp { get; }
    internal bool HasRecords => _byDirectory.Count != 0;

    internal EditorBattleHistory(SaveEditorLocations locations, SaveProfile profile, CancellationToken cancellationToken)
    {
        _profileDirectory = profile.ProfileDirectory;
        var stamp = new StringBuilder();
        foreach (var backup in ProfileBackupPaths.Directories(locations, profile).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Unmarked backups include released versions. Always classify them from the manifest.
            if (backup.EndsWith(ProfileBackupPaths.NonBattleSuffix, StringComparison.Ordinal)) continue;
            var marker = new FileInfo(Path.Combine(backup, "commit-result.json"));
            var manifestPath = new FileInfo(Path.Combine(backup, "backup-manifest.json"));
            if (!marker.Exists || !manifestPath.Exists) continue;
            var manifest = JsonSupport.ReadObject(manifestPath.FullName);
            var operation = JsonSupport.ReadString(manifest, "operation");
            if (!RecordsPlacements(operation)) continue;
            if (!ProfileBackupPaths.Matches(manifest, profile)) continue;
            if (operation == CleanupOperation && File.Exists(Path.Combine(backup, "maintenance-recovered.json"))) continue;

            var commit = SaveCommitMarker.ReadComplete(marker.FullName, _profileDirectory);
            var time = commit?["CommittedAtUtc"]?.GetValue<DateTime>();
            stamp.Append(backup).Append('|').Append(manifestPath.LastWriteTimeUtc.Ticks).Append('|')
                .Append(marker.LastWriteTimeUtc.Ticks).Append('|').Append(time?.Ticks).AppendLine();

            var multiMap = operation == CleanupOperation && MaintenanceVersion(manifest, backup) == 3;
            if (multiMap)
            {
                var maps = manifest["Maps"] as JsonArray ?? throw new InvalidDataException(manifestPath.FullName);
                foreach (var node in maps) Add(node as JsonObject ?? throw new InvalidDataException(manifestPath.FullName));
            }
            else Add(manifest);

            void Add(JsonObject data)
            {
                var path = data["RaidSaveRelativeDirectory"]?.GetValue<string>();
                if (multiMap && path is null) throw new InvalidDataException(manifestPath.FullName);
                var directory = RaidSaveLocation.NormalizeRelative(path ?? string.Empty);
                if (!_byDirectory.TryGetValue(directory, out var entries)) _byDirectory[directory] = entries = [];
                entries.Add(new(backup, time, operation, data, multiMap));
            }
        }
        Stamp = stamp.ToString();
    }

    internal IReadOnlyList<EditorBattlePlacement> ForMap(BattleMapSnapshot snapshot)
    {
        var relative = Path.GetRelativePath(_profileDirectory, Path.GetDirectoryName(snapshot.MapSavePath)!);
        var directory = relative == "." ? string.Empty : RaidSaveLocation.NormalizeRelative(relative);
        if (!_byDirectory.TryGetValue(directory, out var entries)) return [];

        var records = new List<Entry>();
        foreach (var entry in entries)
        {
            if (entry.Operation == CleanupOperation && (snapshot.RaidIdentity.Length == 0 ||
                JsonSupport.ReadString(entry.Data, "RaidIdentity") != snapshot.RaidIdentity)) continue;
            if (entry.Time is null)
                throw new InvalidDataException(EditorText.Format("EditorBattleHistory_002", Path.Combine(entry.Backup, "commit-result.json")));
            // The same maintenance commit may affect several maps, but each only once.
            if (entry.MultiMap && (entry.Data["Placements"] is not JsonArray || records.LastOrDefault()?.Backup == entry.Backup))
                throw new InvalidDataException(Path.Combine(entry.Backup, "backup-manifest.json"));
            records.Add(entry);
        }
        var placements = new Dictionary<(string, string), EditorBattlePlacement>();
        var ordered = records.OrderBy(record => record.Time).ThenBy(record => record.Backup, StringComparer.Ordinal).ToArray();
        // Older cleanups retired every placement. A multi-map commit replaces only
        // the matching expedition's history with its surviving, reindexed cells.
        var retired = Array.FindLastIndex(ordered, record => record.MultiMap ||
            (record.Operation == CleanupOperation && record.Data["Invalidated"]?.GetValue<bool>() == true));
        if (retired >= 0 && ordered[retired].MultiMap && ordered[retired].Data["Placements"] is JsonArray survivors)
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
                    throw new InvalidDataException(EditorText.Format("EditorBattleHistory_002", ordered[retired].Backup));
            }
        }
        foreach (var record in ordered.Skip(retired + 1))
        {
            var data = record.Data;
            if (record.Operation == CleanupOperation) continue;
            var identity = JsonSupport.ReadString(data, "RaidIdentity");
            if (identity.Length == 0 || snapshot.RaidIdentity.Length == 0)
                throw new InvalidOperationException(EditorText.Get("EditorBattleHistory_004"));
            if (identity != snapshot.RaidIdentity) continue;
            var area = JsonSupport.ReadString(data, "AreaId");
            var tile = JsonSupport.ReadString(data, "TileId");
            if (record.Operation != "PlaceBattle")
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

    internal static bool IsBattle(BattleMapTileContent content) => content is BattleMapTileContent.Battle or
        BattleMapTileContent.Ambush or BattleMapTileContent.GuardedCurio or BattleMapTileContent.GuardedTreasure or
        BattleMapTileContent.AmbushCurio or BattleMapTileContent.AmbushTreasure;
}
