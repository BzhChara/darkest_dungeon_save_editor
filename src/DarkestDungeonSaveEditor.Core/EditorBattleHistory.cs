using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record EditorBattlePlacement(string AreaId, string TileId, int MashType, int MashIndex,
    IReadOnlyList<string> MonsterIds);

/// <summary>Only published map changes establish placement ownership.</summary>
internal sealed class EditorBattleHistory
{
    internal const string CleanupOperation = "ReconcileEditorBattles";

    internal static bool RecordsPlacements(string operation) => operation is
        nameof(BattleMapEditKind.PlaceBattle) or nameof(BattleMapEditKind.DeleteContent) or
        nameof(BattleMapEditKind.PlaceContent) or CleanupOperation;

    internal static JsonObject PlacementData(JsonObject manifest, bool maintenance)
    {
        var data = new JsonObject();
        if (maintenance)
        {
            data["Maps"] = manifest["Maps"]!.DeepClone();
            return data;
        }

        foreach (var name in new[] { "RaidSaveRelativeDirectory", "RaidIdentity", "AreaId", "TileId" })
            data[name] = manifest[name]?.DeepClone();
        if (manifest["encounter"] is JsonObject encounter)
        {
            var placement = new JsonObject();
            foreach (var name in new[] { "MashType", "MashIndex", "MonsterIds" })
                placement[name] = encounter[name]?.DeepClone();
            data["encounter"] = placement;
        }
        return data;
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

    private sealed record Entry(string Path, DateTime Time, string Operation, JsonObject Data);
    private readonly Dictionary<string, List<Entry>> _byDirectory = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _profileDirectory;
    internal string Stamp { get; }
    internal bool HasRecords => _byDirectory.Count != 0;

    internal EditorBattleHistory(SaveEditorLocations locations, SaveProfile profile, CancellationToken cancellationToken)
    {
        _profileDirectory = profile.ProfileDirectory;
        var stamp = new StringBuilder();
        foreach (var path in ProfileBackupPaths.Records(ProfileBackupPaths.History(locations, profile)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = JsonSupport.ReadObject(path);
            var operation = JsonSupport.ReadString(record, "operation");
            if (!RecordsPlacements(operation) || !ProfileBackupPaths.Matches(record, profile)) continue;
            if (!SaveCommitMarker.IsComplete(record, _profileDirectory))
                throw new InvalidDataException(EditorText.Format("EditorBattleHistory_002", path));
            var time = record["CommittedAtUtc"]!.GetValue<DateTime>();
            stamp.Append(path).Append('|').Append(File.GetLastWriteTimeUtc(path).Ticks).Append('|').Append(time.Ticks).AppendLine();

            if (operation == CleanupOperation)
            {
                var maps = record["Maps"] as JsonArray ?? throw new InvalidDataException(path);
                foreach (var node in maps) Add(node as JsonObject ?? throw new InvalidDataException(path));
            }
            else Add(record);

            void Add(JsonObject data)
            {
                var directory = RaidSaveLocation.NormalizeRelative(
                    data["RaidSaveRelativeDirectory"]?.GetValue<string>() ?? throw new InvalidDataException(path));
                if (!_byDirectory.TryGetValue(directory, out var entries)) _byDirectory[directory] = entries = [];
                if (entries.LastOrDefault()?.Path == path) throw new InvalidDataException(path);
                entries.Add(new(path, time, operation, data));
            }
        }
        Stamp = stamp.ToString();
    }

    internal IReadOnlyList<EditorBattlePlacement> ForMap(BattleMapSnapshot snapshot)
    {
        var relative = Path.GetRelativePath(_profileDirectory, Path.GetDirectoryName(snapshot.MapSavePath)!);
        var directory = relative == "." ? string.Empty : RaidSaveLocation.NormalizeRelative(relative);
        if (!_byDirectory.TryGetValue(directory, out var entries)) return [];

        var placements = new Dictionary<(string, string), EditorBattlePlacement>();
        var ordered = entries.Where(entry => entry.Operation != CleanupOperation ||
                (snapshot.RaidIdentity.Length > 0 && JsonSupport.ReadString(entry.Data, "RaidIdentity") == snapshot.RaidIdentity))
            .OrderBy(entry => entry.Time).ThenBy(entry => entry.Path, StringComparer.Ordinal).ToArray();
        // A maintenance commit replaces only this expedition's earlier placements.
        var retired = Array.FindLastIndex(ordered, record => record.Operation == CleanupOperation);
        if (retired >= 0)
        {
            var survivors = ordered[retired].Data["Placements"] as JsonArray ?? throw new InvalidDataException(ordered[retired].Path);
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
                    throw new InvalidDataException(EditorText.Format("EditorBattleHistory_002", ordered[retired].Path));
            }
        }
        foreach (var record in ordered.Skip(retired + 1))
        {
            var data = record.Data;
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
