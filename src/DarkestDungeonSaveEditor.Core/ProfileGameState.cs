using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// Parse scene flags once per decoded game. Path-only reads can still use
// RaidSaveLocation without requiring an active expedition or an item catalog.
internal sealed record ProfileGameState(bool InRaid, string DungeonId, RaidSaveLocation Location, bool HasRaidResidue)
{
    internal QuantityItemSaveContext Context => InRaid ? QuantityItemSaveContext.Raid : QuantityItemSaveContext.Town;

    internal static ProfileGameState Read(ActiveContentSnapshot content)
    {
        var gamePath = Path.Combine(content.Profile.ProfileDirectory, "persist.game.json");
        using var stream = File.OpenRead(gamePath);
        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(content.SourceGameSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Get("ProfileGameState_001"));

        return FromGame(content.Profile.ProfileDirectory, JsonSupport.ReadObject(content.DecodedGamePath));
    }

    internal static ProfileGameState FromGame(string directory, JsonObject game)
    {
        var (inRaid, dungeon) = ReadScene(game);
        var location = RaidSaveLocation.FromGame(directory, game);
        var hasRaid = File.Exists(location.RaidPath);
        if (inRaid && !hasRaid)
            throw new InvalidOperationException(EditorText.Get("ProfileGameState_004"));
        return new(inRaid, dungeon, location, !inRaid && hasRaid);
    }

    internal static (bool InRaid, string DungeonId) ReadScene(JsonObject game)
    {
        var flags = ReadFlags(game);
        if (flags.InRaid != (flags.DungeonId != "none"))
            throw new InvalidDataException(EditorText.Get("ProfileGameState_003"));
        return flags;
    }

    // Map writes verify the selected pair under lock. Forced returns check the
    // original fields before replacing them. Neither uses the item file as a flag.
    internal static (bool InRaid, string DungeonId) ReadFlags(JsonObject game)
    {
        var root = JsonSupport.RequireObject(game, "base_root");
        if (root["inraid"] is not JsonValue flag || !flag.TryGetValue<bool>(out var inRaid) ||
            root["raiddungeon"] is not JsonValue id || !id.TryGetValue<string>(out var dungeon) ||
            string.IsNullOrWhiteSpace(dungeon))
            throw new InvalidDataException(EditorText.Get("ProfileGameState_002"));
        return (inRaid, dungeon);
    }
}
