using System.Text;
using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    private sealed partial class LootBuffSources
    {
        private readonly List<NativeEffectReferences.Reference> unverifiedRuntimeRoots = [];
        private readonly HashSet<uint> selectedTorchKeys = [NativeResourceIdentity.HashCString("default")];
        private void UnverifiedRuntimeRoot(NativeEffectReferences.Reference entry) => unverifiedRuntimeRoots.Add(entry);

        internal bool ReadRuntime(RaidInputs raid, TrinketHeroDependencies heroes,
            IReadOnlySet<uint> obtainableQuirkActOuts, bool quirksComplete, IReadOnlyDictionary<uint, NativeEffectReferences.Reference[]?> buffs,
            Action<NativeEffectReferences.Reference, bool> reference)
        {
            void Source(Action<Action<NativeEffectReferences.Reference>> read)
            {
                var prior = failures;
                var found = new List<NativeEffectReferences.Reference>();
                try { read(found.Add); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                    InvalidDataException or EncoderFallbackException or DecoderFallbackException)
                { Incomplete(EditorText.StatusError(error)); }
                foreach (var entry in found) reference(entry, prior == failures);
            }
            Source(ReadItemUse);
            Source(add =>
            {
                if (!heroes.IsComplete) Incomplete(EditorText.Get("ItemUsage_Flashback"));
                ReadFlashbacks(heroes, add);
            });
            Source(ReadTorch);
            Source(ReadItemEffects);
            Source(ReadInventoryReplacements);
            Source(ReadQuestModifiers);
            Source(ReadRules);
            Source(add => ReadActivities(buffs, add));
            Source(add => ReadTraitActOuts(heroes, add));
            Source(add =>
            {
                if (!quirksComplete) Incomplete(EditorText.Get("ItemUsage_Quirk"));
                ReadQuirkActOuts(obtainableQuirkActOuts, heroes, add);
            });
            Source(add => ReadCurioEffects(raid, add));
            Source(ReadTraps);
            foreach (var entry in unverifiedRuntimeRoots) reference(entry, false);
            return failures == 0;
        }

        private JsonElement Object(JsonElement node, string key, bool required = false)
        {
            if (!NativeJsonReader.TryGetProperty(node, key, out var value))
            {
                if (required) Incomplete(EditorText.Format("ItemUsage_MissingObject", key));
                return default;
            }
            if (value.ValueKind == JsonValueKind.Object) return value;
            Incomplete(EditorText.Format("ItemUsage_InvalidObject", key));
            return default;
        }

        private IEnumerable<JsonElement> Objects(JsonElement node, string key, bool required = false)
        {
            foreach (var entry in Array(node, key, required))
            {
                if (entry.ValueKind != JsonValueKind.Object) { Incomplete(EditorText.Format("ItemUsage_InvalidRecord", key)); continue; }
                yield return entry;
            }
        }

        private float Number(JsonElement node, string key, float fallback = 0)
        {
            if (!NativeJsonReader.TryGetProperty(node, key, out var value)) return fallback;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var result) && float.IsFinite(result)) return result;
            Incomplete(EditorText.Format("ItemUsage_InvalidNumber", key));
            return fallback;
        }

        private void BuffList(JsonElement node, string key, Action<NativeEffectReferences.Reference> add, int? bytes = null)
        {
            foreach (var id in Strings(node, key, bytes)) add(new(id, Buff: true));
        }

        private void EffectList(JsonElement node, string key, Action<NativeEffectReferences.Reference> add,
            bool combat, int? bytes = null)
        {
            foreach (var id in Strings(node, key, bytes)) add(new(id, Combat: combat));
        }

        private sealed record TorchSetting(List<NativeEffectReferences.Reference> Links, List<TorchItemEffects> Items);

        private void ReadTorch(Action<NativeEffectReferences.Reference> add)
        {
            var prior = failures;
            // 0x4C13E0 uses flags 9; 0x4C16E0 replaces the entire map value.
            // The key is bounded to 511 bytes before hashing, not its 63-byte label.
            var settings = new Dictionary<uint, Extracted<TorchSetting>>();
            foreach (var document in Documents("scripts", NativeResourceFileRules.IsRaidSettingsFile, additive: true))
                foreach (var entry in Objects(document, "torch_settings_data_table"))
                {
                    var key = Text(entry, "key", 511, required: true);
                    if (key.Length == 0) { Incomplete(EditorText.Get("ItemUsage_TorchKey")); continue; }
                    var data = Object(entry, "data", required: true);
                    settings[NativeResourceIdentity.HashCString(key)] = Extract(() => ReadSetting(data));
                }
            foreach (var (key, value) in settings)
            {
                // Loading a map value does not select it. Other selectors are
                // retained as uncertain named paths until their activation is modeled.
                var setting = Use(value);
                var selected = selectedTorchKeys.Contains(key);
                possibleTorchStates.Add(setting.Items);
                if (selected) torchStates.Add(setting.Items);
                var collect = selected ? add : UnverifiedRuntimeRoot;
                foreach (var link in setting.Links) collect(link);
            }

            TorchSetting ReadSetting(JsonElement data)
            {
                var links = new List<NativeEffectReferences.Reference>();
                Action<NativeEffectReferences.Reference> collect = links.Add;
                var itemEffects = new List<TorchItemEffects>();
                BuffList(data, "hero_buff_list", collect, 127);
                BuffList(data, "monster_buff_list", collect, 127);
                EffectList(data, "hero_effect_list", collect, combat: false, 127);
                EffectList(data, "monster_effect_list", collect, combat: false, 127);
                foreach (var entry in Objects(data, "torch_setting_item_buffs"))
                {
                    // 0x430DD2/0x4310E0 only apply the first supply/torch
                    // match; other item entries are not generic use Buffs.
                    if (NativeResourceIdentity.HashCString(Text(entry, "item_type", 127)) != NativeResourceIdentity.HashCString("supply") ||
                        NativeResourceIdentity.HashCString(Text(entry, "item_name", 127)) != NativeResourceIdentity.HashCString("torch")) continue;
                    if (!HasItem(entry, "item_type", "item_name", 127)) continue;
                    BuffList(entry, "hero_buff_list", collect, 127);
                    BuffList(entry, "monster_buff_list", collect, 127);
                    break;
                }
                foreach (var entry in Objects(data, "torch_setting_item_performer_effects"))
                {
                    if (!HasItem(entry, "item_type", "item_name", 127) || !IsUsable(Text(entry, "item_type", 127))) continue;
                    var normal = Strings(entry, "effect_list", 127).ToArray();
                    var sequences = new List<IReadOnlyList<string>>();
                    foreach (var id in normal) collect(new(id));
                    foreach (var sequence in Array(entry, "sequential_effect_list"))
                    {
                        if (sequence.ValueKind != JsonValueKind.Array) { Incomplete(EditorText.Get("ItemUsage_TorchSequence")); continue; }
                        var ids = new List<string>();
                        sequences.Add(ids);
                        foreach (var value in sequence.EnumerateArray())
                        {
                            if (value.ValueKind != JsonValueKind.String) { Incomplete(EditorText.Get("ItemUsage_TorchEffect")); continue; }
                            var id = String(value, 127);
                            ids.Add(id);
                        }
                    }
                    itemEffects.Add(new((NativeResourceIdentity.HashCString(Text(entry, "item_type", 127)),
                        NativeResourceIdentity.HashCString(Text(entry, "item_name", 127))), normal, sequences));
                }
                return new(links, itemEffects);
            }

            foreach (var item in useItems.Values.Where(item => IsUsable(item.Type)))
            {
                foreach (var includeUnverified in new[] { false, true })
                {
                    var states = ItemTorchStates(item, includeUnverified);
                    var collect = includeUnverified ? UnverifiedRuntimeRoot : add;
                    foreach (var count in ReachableUseCounts(item, states))
                        foreach (var entry in states.SelectMany(state => state))
                            if (entry.Sequence.Count > 0)
                                foreach (var id in entry.Sequence[Math.Min(count, entry.Sequence.Count - 1)]) collect(new(id));
                }
            }
            torchComplete = failures == prior;
        }

        private void ReadRules(Action<NativeEffectReferences.Reference> add)
        {
            // Omission preserves a field; an explicitly present array replaces it
            // (0x44F9F0). This is different from replacing a torch map value.
            var onset = new List<string>();
            var recovery = new List<string>();
            var stall = "";
            foreach (var document in Documents("shared", NativeResourceFileRules.IsSharedRuleFile, allowEmpty: true))
            {
                if (NativeJsonReader.TryGetProperty(document, "stun_onset_buffs", out _)) onset = Strings(document, "stun_onset_buffs", 63).ToList();
                if (NativeJsonReader.TryGetProperty(document, "stun_recovery_buffs", out _)) recovery = Strings(document, "stun_recovery_buffs", 63).ToList();
                if (NativeJsonReader.TryGetProperty(document, "stall_stress_effect_name", out _)) stall = Text(document, "stall_stress_effect_name", 63);
            }
            foreach (var id in onset.Concat(recovery)) add(new(id, Buff: true));
            add(new(stall));
        }

        private void ReadQuestModifiers(Action<NativeEffectReferences.Reference> add)
        {
            // 0x465DB0 bounds IDs to 63 bytes; 0x616320 keeps the last hash.
            // Conditions are
            // potential quest states, not predicates on the currently open save.
            var modifiers = Library(Documents("campaign/quest", NativeResourceFileRules.IsQuestModifierFile), "modifiers", entry =>
            {
                var condition = Text(entry, "condition_type", 63, required: true);
                return condition is "always" or "wave_kill_count"
                    ? Strings(entry, "hero_buffs").Concat(Strings(entry, "monster_buffs")).ToArray()
                    : System.Array.Empty<string>();
            }, idBytes: 63);
            foreach (var modifier in modifiers.Values)
                foreach (var id in Use(modifier)) add(new(id, Buff: true));
        }

        private sealed record Flashback(string Torch, List<NativeEffectReferences.Reference> Links);

        private void ReadFlashbacks(TrinketHeroDependencies heroes, Action<NativeEffectReferences.Reference> add)
        {
            var prior = failures;
            var torchKeys = new HashSet<uint>();
            // Completed-camp Buffs visit every declaration (0x5CB390). Active
            // starting Effects/results instead look up the FIRST bounded ID
            // (0x5A4570/0x5CAD96), after candidate selection from the whole list.
            var first = new Dictionary<uint, Extracted<Flashback>?>();
            var eligible = new HashSet<uint>();
            foreach (var document in Documents("raid/flashback", NativeResourceFileRules.IsFlashbackFile))
            foreach (var entry in Objects(document, "flashbacks", required: true))
            {
                // 0x4BD1E0 requires ANY matching class, not every listed class.
                var hasHero = Strings(entry, "required_hero_class_ids").Any(id => heroes.Contains(id) != false);
                if (hasHero) BuffList(entry, "completed_camping_start_buffs", add);
                var id = NativeResourceIdentity.HashCString(Text(entry, "id", 63, required: true));
                if (id == 0) continue;
                if (!first.ContainsKey(id)) first[id] = hasHero ? Extract(() => ReadStart(entry)) : null;
                if (first[id] is not null && !eligible.Contains(id) && hasHero &&
                    Number(entry, "chance") > 0 && Text(entry, "start_type", 63) == "camp_finish") eligible.Add(id);
            }
            foreach (var (id, value) in first)
            {
                if (value is null || !eligible.Contains(id)) continue;
                var start = Use(value);
                if (start.Torch.Length > 0) torchKeys.Add(NativeResourceIdentity.HashCString(start.Torch));
                foreach (var link in start.Links) add(link);
            }
            if (failures == prior && heroes.IsComplete) selectedTorchKeys.UnionWith(torchKeys);

            Flashback ReadStart(JsonElement entry)
            {
                var links = new List<NativeEffectReferences.Reference>();
                var required = Strings(entry, "required_hero_class_ids").ToArray();
                var torchKey = Text(entry, "torch_settings", 63);
                EffectList(entry, "required_heroes_starting_effects", links.Add, combat: false);
                foreach (var result in Objects(entry, "results"))
                {
                    if (Text(result, "type", 63) != "buff") continue;
                    var target = Text(result, "target_type", 63);
                    if (target is not ("hero" or "required_hero" or "not_required_hero")) continue;
                    if (target == "not_required_hero" && heroes.Ids.All(id => required.Any(name => NativeResourceIdentity.HashCString(name) == id))) continue;
                    links.Add(new(Text(result, "string_data", 63), Buff: true));
                }
                return new(torchKey, links);
            }
        }
    }
}
