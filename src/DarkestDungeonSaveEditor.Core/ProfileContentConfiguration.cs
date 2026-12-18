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
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Capture(gameRoot).ToJsonString())));

    internal static JsonObject Capture(JsonObject gameRoot)
    {
        var root = JsonSupport.RequireObject(gameRoot, "base_root");
        var mode = JsonSupport.ReadString(root, "game_mode").Trim();
        return new JsonObject
        {
            ["game_mode"] = string.IsNullOrWhiteSpace(mode) ? "base" : mode,
            ["dlc"] = Canonicalize(root["dlc"]),
            ["applied_ugcs_1_0"] = Canonicalize(ReadAppliedMods(root))
        };
    }

    // Older saves may omit the list entirely. A present value must be a
    // numbered object, even when empty. Keep that distinction during rechecks.
    internal static JsonObject ReadAppliedMods(JsonObject root)
    {
        if (!root.TryGetPropertyValue("applied_ugcs_1_0", out var node)) return new JsonObject();
        return node as JsonObject ?? throw new InvalidDataException(EditorText.Get("ActiveContentResolver_InvalidModList"));
    }

    private static JsonNode? Canonicalize(JsonNode? node) => node switch
    {
        JsonObject value => new JsonObject(value.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Canonicalize(pair.Value)))),
        JsonArray value => new JsonArray(value.Select(Canonicalize).ToArray()),
        _ => node?.DeepClone()
    };
}
