using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static class ProfileContentConfiguration
{
    public static string GetKey(string decodedGamePath) => GetKey(JsonSupport.ReadObject(decodedGamePath));

    // Progress, scene, timestamp and other game-save fields are NOT content configuration.
    // Object property order is immaterial, but the numbered Mod entries retain their order.
    public static string GetKey(JsonObject gameRoot)
        => GetCapturedKey(Capture(gameRoot));

    internal static string GetCapturedKey(JsonObject configuration)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configuration.ToJsonString())));

    internal static JsonObject Capture(JsonObject gameRoot)
    {
        var root = JsonSupport.RequireObject(gameRoot, "base_root");
        return new JsonObject
        {
            ["game_mode"] = ReadGameMode(root),
            ["dlc"] = Canonicalize(ReadDlc(root)),
            ["applied_ugcs_1_0"] = Canonicalize(ReadAppliedMods(root))
        };
    }

    internal static string ReadGameMode(JsonObject root)
    {
        var mode = JsonSupport.ReadString(root, "game_mode");
        return mode.Length == 0 ? "base" : mode;
    }

    // Since beta.1, an absent list means no enabled Mods. Validate any present value
    // as an object on both load and recheck.
    internal static JsonObject ReadAppliedMods(JsonObject root) =>
        ReadList(root, "applied_ugcs_1_0", "ActiveContentResolver_InvalidModList");

    internal static JsonObject ReadDlc(JsonObject root) =>
        ReadList(root, "dlc", "ActiveContentResolver_InvalidDlcList");

    private static JsonObject ReadList(JsonObject root, string field, string errorKey)
    {
        if (!root.TryGetPropertyValue(field, out var node)) return new JsonObject();
        return node as JsonObject ?? throw new InvalidDataException(EditorText.Get(errorKey));
    }

    private static JsonNode? Canonicalize(JsonNode? node) => node switch
    {
        JsonObject value => new JsonObject(value.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Canonicalize(pair.Value)))),
        JsonArray value => new JsonArray(value.Select(Canonicalize).ToArray()),
        _ => node?.DeepClone()
    };
}
