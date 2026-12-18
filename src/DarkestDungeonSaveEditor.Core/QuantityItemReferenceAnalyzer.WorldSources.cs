using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    private sealed partial class LootBuffSources
    {
        private void ReadCurioEffects(RaidInputs raid, Action<NativeEffectReferences.Reference> add)
        {
            foreach (var row in raid.Curios)
            {
                if (row.Item is { } name)
                {
                    var item = Bound(name, 255);
                    var split = item.IndexOf('#');
                    var type = split < 0 ? "supply" : item[(split + 1)..];
                    var id = split < 0 ? item : item[..split];
                    if (!itemsComplete) Incomplete("Curio item interaction has an incomplete inventory library.");
                    if (!useItems.ContainsKey((NativeResourceIdentity.HashCString(type), NativeResourceIdentity.HashCString(id)))) continue;
                }
                else
                {
                    var weight = NativeDarkestReader.ReadIntPrefix(row.Weight)
                        ?? throw new InvalidDataException("Invalid curio result weight.");
                    if (weight == 0) continue;
                }
                // Effect results are three independent weighted alternatives.
                foreach (var (effect, rawWeight) in row.Choices)
                {
                    var weight = rawWeight.Length == 0 ? 1 : NativeDarkestReader.ReadIntPrefix(rawWeight);
                    if (weight is null) { Incomplete("Invalid curio Effect weight."); continue; }
                    if (weight <= 0) continue;
                    add(new(Bound(effect, 63), Combat: false));
                }
            }
            if (raid.CurioError is not null) throw new InvalidDataException(raid.CurioError);
        }

        private void ReadActivities(IReadOnlyDictionary<uint, NativeEffectReferences.Reference[]?> buffs, Action<NativeEffectReferences.Reference> add)
        {
            // The derived building factories (0x534AB0/0x555DF0/0x54F830)
            // create these activities only; arbitrary JSON IDs create nothing.
            foreach (var (building, activities) in new[]
            {
                ("abbey", new[] { "meditation", "prayer", "flagellation" }),
                ("tavern", new[] { "bar", "gambling", "brothel" }),
                ("sanitarium", new[] { "treatment", "disease_treatment" })
            })
            foreach (var document in Documents("campaign/town/buildings", (path, dlc, manifest) =>
                         NativeResourceFileRules.IsBuildingFile(path, building, dlc, manifest)))
            {
                var data = Object(document, "data");
                foreach (var activity in Objects(data, "activities"))
                {
                    var id = NativeResourceIdentity.HashCString(Text(activity, "id", required: true));
                    if (!activities.Any(name => NativeResourceIdentity.HashCString(name) == id)) continue;
                    var sideEffects = Object(Object(activity, "data"), "side_effects");
                    if (Number(sideEffects, "chance") <= 0) continue;
                    foreach (var result in Objects(sideEffects, "results"))
                    {
                        if (Text(result, "type", 63) != "apply_buff" || Number(result, "chance") <= 0) continue;
                        foreach (var choice in Objects(result, "data"))
                        {
                            if (Number(choice, "chance") <= 0) continue;
                            // Load verifies the full hash, but stores a 63-byte
                            // token for the later ApplyBuff lookup (0x53C397).
                            foreach (var name in Strings(choice, "buff_library_ids"))
                                if (buffs.ContainsKey(NativeResourceIdentity.HashCString(name))) add(new(Bound(name, 63), Buff: true));
                        }
                    }
                }
            }
        }

        private void ReadTraps(Action<NativeEffectReferences.Reference> add)
        {
            var sourceIssues = new List<string>();
            foreach (var id in BattleRoomAttachmentCatalog.ReadTrapEffectReferences(content.Sources, sourceIssues))
                add(new(id, Combat: false));
            foreach (var issue in sourceIssues) Incomplete(issue);
        }
    }
}
