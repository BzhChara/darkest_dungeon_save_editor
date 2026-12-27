using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    private sealed class QuestReferences(bool orderKnown)
    {
        public HashSet<uint> Seen { get; } = [];
        public bool CanVerify { get; set; } = orderKnown;
        public List<(LootCode Code, bool Uncertain, string Evidence)> Loot { get; } = [];
    }

    private static bool VisitReferenceJson(JsonElement root, ScannedContentFile file, QuantityItemIndex index,
        IEnumerable<string> knownLootTables, QuantityItemSaveContext context,
        Dictionary<string, List<string>> evidence, Dictionary<string, List<string>> incompleteEvidence,
        Dictionary<string, List<string>> uncertainLootEvidence, QuestReferences quests, Dictionary<uint, string>? eventIds,
        OrderedDefinitionReadState? eventReads, List<string> issues)
    {
        var path = file.File.RelativePath;
        var town = context == QuantityItemSaveContext.Town;
        static JsonElement Child(JsonElement node, string key) =>
            NativeJsonReader.TryGetProperty(node, key, out var child) ? child : default;
        static IEnumerable<JsonElement> Array(JsonElement node) =>
            node.ValueKind == JsonValueKind.Array ? node.EnumerateArray() : [];
        static IEnumerable<JsonElement> List(JsonElement node, string key) => NativeJsonReader.Array(node, key);
        static string String(JsonElement node, string key) => NativeJsonReader.ReadCString(node, key);
        void Item(JsonElement node) => MarkResolved(index.Resolve(String(node, "type"), String(node, "id")), evidence, path);
        void Items(IEnumerable<JsonElement> nodes) { foreach (var node in nodes) Item(node); }
        void QuestItem(JsonElement node, string source, bool verified)
        {
            var type = String(node, "type");
            if (string.IsNullOrWhiteSpace(type)) return;
            var matches = index.ResolveItemReference(type, String(node, "id"));
            foreach (var item in matches)
            {
                var usable = verified && matches.Count == 1 && !item.HasProviderConflict;
                AddEvidence(usable ? evidence : incompleteEvidence, item.CatalogKey, source);
            }
        }
        void Currencies(JsonElement node)
        {
            foreach (var cost in List(node, "currency_cost"))
                MarkResolved(index.ResolveCurrencyHash(String(cost, "type")), evidence, path);
        }
        void Inventory(JsonElement node) => Items(NativeJsonReader.Slots(Child(node, "items")));
        void Reward(JsonElement node)
        {
            Inventory(Child(node, "items_definition"));
            Inventory(Child(node, "threshold_loot"));
        }
        void Uncertain(JsonElement node, string jsonPath = "$", string? memberName = null)
        {
            if ((memberName is null && node.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) ||
                !ReferencePathCanAffectContext(file.MountedPath, context)) return;
            // This is valid parsed JSON: equivalent escaped spellings must
            // provide the same uncertainty. Raw-text recovery is only for
            // malformed files whose JSON strings cannot be decoded reliably.
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            if (memberName is not null) tokens.Add(memberName);
            void Collect(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.String) tokens.Add(value.GetString()!);
                else if (value.ValueKind == JsonValueKind.Array)
                    foreach (var child in value.EnumerateArray()) Collect(child);
                else if (value.ValueKind == JsonValueKind.Object)
                {
                    var members = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var member in value.EnumerateObject())
                        if (members.Add(member.Name)) { tokens.Add(member.Name); Collect(member.Value); }
                }
            }
            Collect(node);
            var identities = index.Identities.Where(identity => tokens.Contains(identity.Identity))
                .OrderBy(identity => identity.Identity, StringComparer.Ordinal).ToArray();
            var tables = knownLootTables.Where(tokens.Contains).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            var location = $"{path} ({jsonPath})";
            foreach (var identity in identities)
            {
                MarkResolved(identity.CatalogKeys, incompleteEvidence, EditorText.Format("QuantityItemReferenceAnalyzer_JsonRoots_001", location));
            }
            foreach (var table in tables)
            {
                AddEvidence(uncertainLootEvidence, table, EditorText.Format("QuantityItemReferenceAnalyzer_JsonRoots_002", location));
            }
            if (identities.Length > 0 || tables.Length > 0)
                issues.Add(EditorText.Format("QuantityItemReferenceAnalyzer_JsonRoots_004", file.File.Path, jsonPath,
                    JsonSerializer.Serialize(identities.Select(identity => identity.Identity)), JsonSerializer.Serialize(tables)));
        }

        switch (file.JsonKind)
        {
            case NativeReferenceJsonKind.TownEvents:
                if (!town) return true;
                var complete = true;
                // Decode the whole file before publishing first-result identities
                // or evidence, so a later string decode failure cannot leave a partial winner.
                var events = List(root, "events").Select(node => (
                    Id: String(node, "id"),
                    ItemKeys: List(node, "data").Where(data =>
                    {
                        var type = Loc2LocalizationReader.HashName(NativeJsonReader.ReadBoundedString(data, "type", 63));
                        return type == Loc2LocalizationReader.HashName("bonus_currency") || type == Loc2LocalizationReader.HashName("event_cost");
                    }).SelectMany(data => index.ResolveCurrencyHash(String(data, "string_data"))).ToArray())).ToArray();
                foreach (var entry in events)
                {
                    var id = entry.Id;
                    if (id.Length == 0)
                    {
                        complete = false;
                        issues.Add($"Town event has no usable ID; item-reference analysis is incomplete: {path}");
                        continue;
                    }
                    var hash = Loc2LocalizationReader.HashName(id);
                    if (eventIds is not null && !eventIds.TryAdd(hash, id))
                    {
                        if (eventIds[hash] != id)
                        {
                            complete = false;
                            issues.Add($"Town event IDs share a native hash; item-reference analysis is incomplete: {eventIds[hash]} / {id}");
                        }
                        continue;
                    }
                    // Only the first event result's data is executed. The native
                    // event parser has no generic cost/loot/item/notes object walker.
                    eventReads?.RecordDefinition(id);
                    var verified = eventReads is null || eventReads.IsVerified(id);
                    MarkResolved(entry.ItemKeys, verified ? evidence : incompleteEvidence,
                        verified ? path : EditorText.Format("QuantityItemReferenceAnalyzer_JsonRoots_003", path));
                }
                return complete;

            case NativeReferenceJsonKind.Provision:
                if (town) break;
                foreach (var key in new[] { "raid_starting_length_inventory_item_lists", "default_store_inventory_item_lists" })
                    foreach (var list in List(root, key)) Items(Array(list));
                foreach (var hero in List(root, "raid_starting_hero_class_item_lists")) Items(List(hero, "item_lists"));
                break;

            case NativeReferenceJsonKind.Estate:
                if (town)
                    foreach (var currency in List(root, "currencies"))
                        MarkResolved(index.ResolveCurrencyHash(String(currency, "id")), evidence, path);
                break;

            case NativeReferenceJsonKind.PlotQuests:
                foreach (var plot in List(root, "plot_quests"))
                {
                    if (!town) Inventory(Child(plot, "additional_provisions"));
                    else
                    {
                        Inventory(Child(Child(plot, "estate_inventory_dependency"), "items_definition"));
                        var quest = Child(plot, "quest");
                        Reward(Child(quest, "completion_reward"));
                        foreach (var reward in NativeJsonReader.Slots(Child(quest, "threshold_rewards"))) Reward(reward);
                    }
                }
                break;

            case NativeReferenceJsonKind.QuestGeneration:
                if (town)
                {
                    var rewards = Child(Child(root, "generation"), "rewards");
                    foreach (var difficulty in List(rewards, "item_table"))
                        foreach (var length in Array(difficulty)) Items(Array(length));
                    foreach (var heirloom in List(rewards, "heirloom_amount_table"))
                        MarkResolved(index.ResolveCurrencyHash(String(heirloom, "type")), evidence, path);
                }
                break;

            case NativeReferenceJsonKind.QuestTypes:
                if (town) break;
                if (root.ValueKind != JsonValueKind.Object) return false;
                foreach (var goal in List(root, "goals").Reverse())
                {
                    var id = String(goal, "id");
                    if (id.Length != 0 && !quests.Seen.Add(NativeResourceIdentity.HashCString(id))) continue;
                    var source = id.Length == 0 ? path : $"{path} ({id})";
                    foreach (var start in List(goal, "starting_items"))
                        QuestItem(start, source, quests.CanVerify);

                    var data = Child(goal, "data");
                    var goalType = String(goal, "type");
                    if (goalType is not ("gather" or "activate"))
                    {
                        Uncertain(data, "$.goals[].data");
                        continue;
                    }

                    // Even for malformed goals, keep the bounded references as clues.
                    // A raw token scan alone misses names longer than native item or table fields.
                    var valid = id.Length > 0 && QuestCompletionSaveEditor.Goal.Read(goal) is { Amount: > 0, Error: null };
                    if (!valid) Uncertain(data, "$.goals[].data");
                    var verified = valid && quests.CanVerify;
                    if (goalType == "gather") QuestItem(Child(data, "item"), source, verified);

                    var extra = String(data, "additional_loot");
                    if (extra.Length > 0)
                        quests.Loot.Add((ReadLootCode(extra, 31), !verified, source));
                }
                break;

            case NativeReferenceJsonKind.Districts:
                foreach (var building in List(root, "buildings"))
                {
                    if (town) Currencies(building);
                    foreach (var buff in List(building, "buff_list"))
                    {
                        var type = String(buff, "type");
                        if (type == "DistrictSupplyBuffData")
                        {
                            var target = String(buff, "target_inventory");
                            if (town && target == "estate" || !town && target == "provision")
                                MarkResolved(index.Resolve(String(buff, "item_type"), String(buff, "item_name")), evidence, path);
                            else if (target is not ("estate" or "provision")) Uncertain(buff, "$.buildings[].buff_list[]");
                        }
                        else if (type == "DistrictReplacementInventoryEffectBuffData" && !town)
                            MarkResolved(index.Resolve(String(buff, "item_type"), String(buff, "item_id")), evidence, path);
                    }
                }
                break;

            case NativeReferenceJsonKind.Building:
                if (!town) break;
                VisitBuildingReferences(Child(root, "data"), NativeResourceFileRules.BuildingId(file.MountedPath, [])!,
                    (currency, jsonPath) => MarkResolved(index.ResolveCurrencyHash(String(currency, "type")),
                        evidence, $"{path} ({jsonPath})"), Uncertain);
                Uncertain(Child(root, "requirements"), "$.requirements");
                break;
            case NativeReferenceJsonKind.Unverified:
                Uncertain(root);
                break;
        }
        return true;
    }
}
