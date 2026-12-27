using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// Parse scene flags once per decoded game. Path-only reads can still use
// RaidSaveLocation without requiring an active expedition or an item catalog.
internal sealed record ProfileGameState(bool InRaid, RaidSaveLocation Location)
{
    internal QuantityItemSaveContext Context => InRaid ? QuantityItemSaveContext.Raid : QuantityItemSaveContext.Town;

    internal static ProfileGameState Read(ActiveContentSnapshot content)
    {
        var gamePath = Path.Combine(content.Profile.ProfileDirectory, "persist.game.json");
        using var stream = File.OpenRead(gamePath);
        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(content.SourceGameSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Get("ProfileGameState_001"));

        return FromVerifiedSnapshot(content);
    }

    // The caller has just checked persist.game.json against this snapshot.
    internal static ProfileGameState FromVerifiedSnapshot(ActiveContentSnapshot content) =>
        FromGame(content.Profile.ProfileDirectory, JsonSupport.ReadObject(content.DecodedGamePath));

    internal static ProfileGameState FromGame(string directory, JsonObject game)
    {
        var inRaid = IsInRaid(game);
        var location = RaidSaveLocation.FromGame(directory, game);
        if (inRaid && !File.Exists(location.RaidPath))
            throw new InvalidOperationException(EditorText.Format("ProfileGameState_004", location.RaidPath));
        return new(inRaid, location);
    }

    internal static bool IsInRaid(JsonObject game)
    {
        var flags = ReadFlags(game);
        if (flags.InRaid != (flags.DungeonId != "none"))
            throw new InvalidDataException(EditorText.Get("ProfileGameState_003"));
        return flags.InRaid;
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
