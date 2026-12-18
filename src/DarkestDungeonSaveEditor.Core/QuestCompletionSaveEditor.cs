using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed record QuestCompletionPreview(string QuestId, int GoalCount, int DeletedBattles, long AddedItems, bool MovedParty)
{
    public string Summary => EditorText.Format("QuestCompletion_Summary", QuestId, GoalCount, DeletedBattles, AddedItems) +
        (MovedParty ? Environment.NewLine + EditorText.Get("QuestCompletion_Moved") : string.Empty);
}

public sealed record PreparedQuestCompletionEdit(string SessionId, SaveProfile Profile, QuestCompletionPreview Preview,
    ActiveContentSnapshot Content, string ContentFingerprint, IReadOnlyDictionary<string, string> SourceHashes,
    string WorkspaceDirectory, IReadOnlyList<PreparedSaveFile> Files, DateTime PreparedAtUtc);

internal static class QuestCompletionSaveEditor
{
    // Preserve invalid amounts until the selected goal is checked. A missing amount means zero.
    internal sealed record Goal(string Id, string Type, int? Amount, double? Percentage, string ItemType, string ItemId,
        string? Error = null)
    {
        internal static Goal Read(JsonElement node)
        {
            // Other quests can contain ill-formed escaped strings. Only a
            // selected goal can block this edit.
            try { return ReadFields(node); }
            catch (InvalidOperationException error) { return new("", "", null, null, "", "", error.Message); }
        }

        private static Goal ReadFields(JsonElement node)
        {
            var type = NativeJsonReader.ReadCString(node, "type");
            NativeJsonReader.TryGetProperty(node, "data", out var data);
            NativeJsonReader.TryGetProperty(data, "item", out var item);
            var source = type == "gather" ? item : data;
            int? amount = 0;
            if (NativeJsonReader.TryGetProperty(source, "amount", out var value))
                amount = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
                    ? count : null;
            var gathering = type == "gather" && amount > 0;
            return new(NativeJsonReader.ReadCString(node, "id"), type, amount, NativeJsonReader.ReadFloat(data, "percentage"),
                gathering ? NativeJsonReader.ReadCString(item, "type") : "", gathering ? NativeJsonReader.ReadCString(item, "id") : "");
        }

        internal int RequireAmount() => Amount ?? throw new InvalidDataException("Invalid quest goal amount.");
    }

    // Native goal restore/start/predicates: 0x140572710, 0x140579F80, 0x14057A740.
    // See docs/quest-completion.md. Only main goals are modified; progression is separate.
    internal static (JsonObject Map, JsonObject Raid, QuestCompletionPreview Preview) Complete(
        JsonObject map, JsonObject raid, BattleMapSnapshot snapshot,
        IReadOnlyDictionary<uint, Goal> definitions, Func<JsonObject, QuantityItemCatalogResult> inventoryCatalog)
    {
        if (snapshot.IsWaveBattle) throw new InvalidOperationException(EditorText.Get("QuestCompletion_Wave"));
        BattleMapSaveEditor.ValidateStationaryRaidState(raid);
        var updatedMap = (JsonObject)map.DeepClone();
        var updatedRaid = (JsonObject)raid.DeepClone();
        var instance = JsonSupport.RequireObject(updatedRaid, "base_root", "raid_instance");
        var ids = instance["goal_ids"] as JsonArray;
        if (ids is null || ids.Count == 0) throw new InvalidOperationException(EditorText.Get("QuestCompletion_NoGoals"));
        var goals = ids.Select(node => node?.GetValue<string>() ?? throw new InvalidDataException("Invalid goal ID."))
            .Select(id => (Id: id, Hash: NativeInventoryIdentity.HashSavedField(id)))
            .DistinctBy(goal => goal.Hash).ToArray();
        var deleted = new HashSet<(string Area, string Tile)>();
        var addedItems = 0L;
        QuantityItemCatalogResult? catalog = null;
        var staticAreas = JsonSupport.RequireObject(updatedMap, "base_root", "map", "static_dynamic", "static_save", "base_root", "areas");
        bool OrdinaryRoom(BattleMapAreaSnapshot area) => area.Kind == BattleMapAreaKind.Room &&
            staticAreas[area.AreaId] is JsonObject room &&
            !Enumerable.Range(0, 8).Any(index => room["door" + index] is JsonObject door && JsonSupport.ReadInt(door, "type") == 2);

        foreach (var goal in goals)
        {
            if (!definitions.TryGetValue(goal.Hash, out var definition))
                throw new InvalidOperationException(EditorText.Format("QuestCompletion_MissingGoal", goal.Id));
            if (definition.Error is { } error) throw new InvalidOperationException(error);
            var type = definition.Type;
            JsonObject State()
            {
                var matches = instance.Where(pair => pair.Value is JsonObject &&
                    NativeResourceIdentity.HashCString(pair.Key) == goal.Hash).ToArray();
                if (matches.Length > 1) throw new InvalidDataException("Ambiguous saved quest goal state.");
                if (matches.Length == 1) return (JsonObject)matches[0].Value!;
                var state = new JsonObject();
                instance[definition.Id] = state;
                return state;
            }
            void Counter(string name, int target, string? targetName = null)
            {
                var state = State();
                var current = state.ContainsKey(name) ? JsonSupport.ReadInt(state, name)
                    ?? throw new InvalidDataException("Invalid saved quest counter: " + name) : 0;
                // These native predicates compare unsigned counters. Never reduce progress.
                if (unchecked((uint)current) < (uint)target) state[name] = target;
                else if (!state.ContainsKey(name)) state[name] = current;
                if (targetName is not null) state[targetName] = target;
            }

            switch (type)
            {
                case "explore_room":
                    Counter("explored_room_count", Threshold(definition, snapshot.Areas.Count(OrdinaryRoom)), "target_room_count");
                    break;
                case "battle_room":
                    // Current count resets on reload. Delete the remaining qualifying fights
                    // so the percentage-based target recomputes to zero. Fixed amounts do not.
                    if (definition.RequireAmount() != 0)
                        throw new InvalidOperationException(EditorText.Format("QuestCompletion_FixedBattle", goal.Id));
                    // Multiplication by zero hides malformed percentages. Validate
                    // the objective itself before removing any room contents.
                    if (definition.Percentage is not (> 0 and <= 1))
                        throw new InvalidDataException(EditorText.Format("QuestCompletion_InvalidBattlePercentage", goal.Id));
                    foreach (var area in snapshot.Areas.Where(OrdinaryRoom))
                    foreach (var tile in area.Tiles.Where(tile => tile.StaticType == 3 &&
                                 tile.RawContent is 1 or 2 or 6 or 10 or 11 or 12))
                        if (deleted.Add((area.AreaId, tile.TileId)))
                            BattleMapSaveEditor.DeleteContent(updatedMap, updatedRaid, snapshot, area.AreaId, tile.TileId);
                    State()["current_battle_count"] = 0;
                    State()["target_battle_count"] = 0;
                    break;
                case "kill_monster":
                    Counter("monster_kill_count", definition.RequireAmount());
                    break;
                case "activate":
                    Counter("curios_activated_count", definition.RequireAmount());
                    break;
                case "encounter_monster":
                    Counter("monster_encounter_count", definition.RequireAmount());
                    break;
                case "deaths_door":
                    Counter("current_deaths_door_count", definition.RequireAmount(), "target_deaths_door_count");
                    break;
                case "trait_applied":
                    Counter("current_trait_count", definition.RequireAmount(), "target_trait_count");
                    break;
                case "gather":
                    var amount = definition.RequireAmount();
                    if (amount == 0) break;
                    catalog ??= inventoryCatalog(updatedRaid);
                    var identity = new NativeQuantityItemIdentity(QuantityItemStorageKind.RaidInventory,
                        NativeResourceIdentity.HashCString(definition.ItemType), NativeResourceIdentity.HashCString(definition.ItemId));
                    var matches = catalog.Items.Where(candidate => !candidate.IsSaveOnly &&
                        NativeQuantityItemIdentity.FromDefinition(candidate) == identity).ToArray();
                    if (matches.Length != 1 || matches[0].HasProviderConflict || catalog.DefinitionReadFailures.Count > 0)
                        throw new InvalidOperationException(EditorText.Format("QuestCompletion_Item", definition.ItemId));
                    var currentAmount = RaidInventorySaveEditor.CountAmount(updatedRaid, matches[0]);
                    if (currentAmount >= amount) break;
                    var capacity = catalog.RaidStorage?.MaxSlots
                        ?? throw new InvalidOperationException(EditorText.Get("QuestCompletion_Storage"));
                    updatedRaid = RaidInventorySaveEditor.SetAmount(updatedRaid, matches[0], amount, capacity).UpdatedRoot;
                    instance = JsonSupport.RequireObject(updatedRaid, "base_root", "raid_instance");
                    addedItems += amount - currentAmount;
                    break;
                case "tutorial_room":
                    throw new InvalidOperationException(EditorText.Get("BattleMapView_Tutorial_Message"));
                case "survival":
                    throw new InvalidOperationException(EditorText.Get("QuestCompletion_Wave"));
                case "battle" when definition.RequireAmount() != 0:
                    throw new InvalidOperationException(EditorText.Format("QuestCompletion_FixedBattle", goal.Id));
                default:
                    throw new InvalidOperationException(EditorText.Format("QuestCompletion_Unsupported", goal.Id, type));
            }
        }
        return (updatedMap, updatedRaid, new QuestCompletionPreview(JsonSupport.ReadString(instance, "id"),
            goals.Length, deleted.Count, addedItems, MovedParty: false));
    }

    private static int Threshold(Goal definition, int count)
    {
        var amount = definition.RequireAmount();
        if (amount != 0) return amount;
        var percentage = (float)(definition.Percentage ?? 0);
        var target = (float)count * percentage;
        if (!float.IsFinite(target) || target < 0 || target >= int.MaxValue)
            throw new InvalidDataException("Invalid quest goal percentage.");
        return (int)target; // Native float32 multiplication followed by truncation.
    }
}
