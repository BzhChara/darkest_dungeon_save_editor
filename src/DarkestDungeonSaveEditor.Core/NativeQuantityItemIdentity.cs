using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// Catalog keys retain authored names for references and stale-definition guards.
// Saved items instead bind through bounded native type/ID hashes.
internal readonly record struct NativeQuantityItemIdentity(
    QuantityItemStorageKind StorageKind, uint Type, uint Id)
{
    internal static NativeQuantityItemIdentity FromSaved(
        QuantityItemStorageKind kind, string type, string id) =>
        new(kind, NativeInventoryIdentity.HashSavedField(type),
            kind == QuantityItemStorageKind.Wallet ? 0 : NativeInventoryIdentity.HashSavedField(id));

    internal static NativeQuantityItemIdentity FromDefinition(QuantityItemDefinition definition) =>
        definition.IsSaveOnly
            ? FromSaved(definition.StorageKind, definition.PersistedType, definition.PersistedId)
            : new(definition.StorageKind, NativeResourceIdentity.HashCString(definition.PersistedType),
                definition.StorageKind == QuantityItemStorageKind.Wallet
                    ? 0 : NativeResourceIdentity.HashCString(definition.PersistedId));

    // A wallet is keyed by type alone. Raid supplies can omit the ID, but a
    // malformed value must never be treated as the empty ID of another item.
    internal static (string? Type, string? Id) ReadFields(JsonObject item, QuantityItemStorageKind kind)
    {
        string? Text(string field, bool allowEmpty = false) =>
            item[field] is JsonValue value && value.TryGetValue<string>(out var text) &&
            (allowEmpty || !string.IsNullOrWhiteSpace(text)) ? text : null;
        var id = kind switch
        {
            QuantityItemStorageKind.Wallet => string.Empty,
            QuantityItemStorageKind.RaidInventory when !item.ContainsKey("id") => string.Empty,
            _ => Text("id", allowEmpty: kind == QuantityItemStorageKind.RaidInventory)
        };
        return (Text("type"), id);
    }

    internal bool Matches(JsonObject item)
    {
        var (type, id) = ReadFields(item, StorageKind);
        if (type is null || id is null)
            throw new InvalidDataException(JsonSupport.InvalidField(item, type is null ? "type" : "id"));
        return this == FromSaved(StorageKind, type, id);
    }

    internal static bool IsSavedTrinketType(string type) =>
        NativeInventoryIdentity.HashSavedField(type) == NativeResourceIdentity.HashCString("trinket");
}
