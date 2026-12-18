using System.Security.Cryptography;
using System.Text;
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

    internal static void RequireRaidIdentity(BattleMapEditKind kind, string identity)
    {
        if (RecordsPlacements(kind.ToString()) && string.IsNullOrWhiteSpace(identity))
            throw new InvalidOperationException(EditorText.Get("EditorBattleHistory_MissingRaidIdentity"));
    }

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

    private static InvalidDataException Incomplete(string path) =>
        new(EditorText.Format("EditorBattleHistory_002", path));

    private static string ReadId(JsonNode? value, string path) =>
        value is JsonValue text && text.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id)
            ? id : throw Incomplete(path);

    private static (string Area, string Tile) ReadPosition(JsonObject data, string path) =>
        (ReadId(data["AreaId"], path), ReadId(data["TileId"], path));

    // Manual records nest the encounter. Maintenance survivors store it beside the position.
    private static EditorBattlePlacement ReadPlacement(JsonObject position, JsonObject? encounter, string path)
    {
        var (area, tile) = ReadPosition(position, path);
        if (encounter is null || JsonSupport.ReadInt(encounter, "MashType") is not int type || type is < 0 or > 2 ||
            JsonSupport.ReadInt(encounter, "MashIndex") is not int index || index < 0 ||
            encounter["MonsterIds"] is not JsonArray { Count: >= 1 and <= 4 } monsters)
            throw Incomplete(path);
        return new(area, tile, type, index, monsters.Select(id => ReadId(id, path)).ToArray());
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
            _ = ReadId(record["SessionId"], path);
            if (!SaveCommitMarker.IsSha256(ReadId(record["OriginalSha256"], path)) ||
                !SaveCommitMarker.IsSha256(ReadId(record["FinalSha256"], path)) ||
                record["CommittedAtUtc"] is not JsonValue value || !value.TryGetValue<DateTime>(out var time) || time == default)
                throw Incomplete(path);
            stamp.Append(path).Append('|').Append(File.GetLastWriteTimeUtc(path).Ticks).Append('|').Append(time.Ticks).AppendLine();

            if (operation == CleanupOperation)
            {
                if (record["Maps"] is not JsonArray { Count: > 0 } maps) throw Incomplete(path);
                for (var i = 0; i < maps.Count; i++)
                    Add(maps[i] as JsonObject ?? throw Incomplete(path), primary: i == 0);
            }
            else Add(record, primary: true);

            void Add(JsonObject data, bool primary)
            {
                if (data["RaidSaveRelativeDirectory"] is not JsonValue route || !route.TryGetValue<string>(out var relative))
                    throw Incomplete(path);
                var directory = RaidSaveLocation.NormalizeRelative(relative);
                if (directory.Split(Path.DirectorySeparatorChar).Any(ProfileSaveFiles.IsBackupDirectory))
                    throw Incomplete(path);
                // A multi-map commit uses the first changed map as its receipt target.
                var map = new RaidSaveLocation(_profileDirectory, directory).MapPath;
                if (primary && !ProfileBackupPaths.SameDirectory(ReadId(record["TargetPath"], path), map))
                    throw Incomplete(path);
                if (!_byDirectory.TryGetValue(directory, out var entries)) _byDirectory[directory] = entries = [];
                if (entries.LastOrDefault()?.Path == path) throw Incomplete(path);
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
        bool MatchesRaid(Entry entry)
        {
            var identity = JsonSupport.ReadString(entry.Data, "RaidIdentity");
            if (identity.Length == 0 || snapshot.RaidIdentity.Length == 0)
                throw new InvalidOperationException(EditorText.Get("EditorBattleHistory_004"));
            return identity == snapshot.RaidIdentity;
        }

        var ordered = entries.OrderBy(entry => entry.Time).ThenBy(entry => entry.Path, StringComparer.Ordinal).ToArray();
        // A maintenance commit replaces only this expedition's earlier placements.
        var retired = Array.FindLastIndex(ordered, record => record.Operation == CleanupOperation && MatchesRaid(record));
        if (retired >= 0)
        {
            var maintenance = ordered[retired];
            if (maintenance.Data["Placements"] is not JsonArray survivors) throw Incomplete(maintenance.Path);
            foreach (var node in survivors)
            {
                if (node is not JsonObject cell) throw Incomplete(maintenance.Path);
                var placement = ReadPlacement(cell, cell, maintenance.Path);
                if (!placements.TryAdd((placement.AreaId, placement.TileId), placement)) throw Incomplete(maintenance.Path);
            }
        }
        foreach (var record in ordered.Skip(retired + 1))
        {
            if (record.Operation == CleanupOperation || !MatchesRaid(record)) continue;
            var data = record.Data;
            if (record.Operation != nameof(BattleMapEditKind.PlaceBattle))
            {
                placements.Remove(ReadPosition(data, record.Path));
                continue;
            }
            var placement = ReadPlacement(data, data["encounter"] as JsonObject, record.Path);
            placements[(placement.AreaId, placement.TileId)] = placement;
        }
        return placements.Values.Where(entry => snapshot.Areas.Any(area => area.AreaId == entry.AreaId &&
            area.Tiles.Any(tile => tile.TileId == entry.TileId && tile.MashType == entry.MashType &&
                tile.MashIndex == entry.MashIndex && IsBattle(tile.Content)))).ToArray();
    }

    internal static bool IsBattle(BattleMapTileContent content) => content is BattleMapTileContent.Battle or
        BattleMapTileContent.Ambush or BattleMapTileContent.GuardedCurio or BattleMapTileContent.GuardedTreasure or
        BattleMapTileContent.AmbushCurio or BattleMapTileContent.AmbushTreasure;
}
