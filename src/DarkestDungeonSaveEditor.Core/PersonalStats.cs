using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// Amounts use native units throughout the model. The UI converts once at the input boundary.
public sealed record PersonalStat(string Key, string Label, int Scale = 1, bool Percent = false, bool Resistance = false)
{
    public string EffectId => "ddse_personal_v1_" + Key;
    internal int Type => Resistance ? 11 : 2;

    public static IReadOnlyList<PersonalStat> All { get; } = Array.AsReadOnly<PersonalStat>([
        new("max_hp", "Roster_Hp"), new("defense_rating", "Roster_Dodge", 100),
        new("protection_rating", "Roster_Prot", 100, true), new("speed_rating", "Roster_Speed"),
        new("attack_rating", "Roster_Acc", 100), new("crit_chance", "Roster_Crit", 100, true),
        new("damage_low", "Roster_Low"), new("damage_high", "Roster_High"),
        new("stun", "Roster_Stun", 100, true, true), new("poison", "Roster_Poison", 100, true, true),
        new("disease", "Roster_Disease", 100, true, true), new("death_blow", "Roster_Death", 100, true, true),
        new("move", "Roster_Move", 100, true, true), new("bleed", "Roster_Bleed", 100, true, true),
        new("debuff", "Roster_Debuff", 100, true, true), new("trap", "Roster_Trap", 100, true, true)
    ]);

    public static IReadOnlyDictionary<string, PersonalStat> ByKey { get; } = All.ToFrozenDictionary(s => s.Key, StringComparer.Ordinal);

    internal static bool Matches(JsonObject effect, PersonalStat stat) =>
        effect["id"] is JsonValue id && id.TryGetValue<string>(out var name) && name == stat.EffectId &&
        effect["stat_sub_type"] is JsonValue key && key.TryGetValue<string>(out var sub) && sub == stat.Key &&
        JsonSupport.ReadInt(effect, "stat_type") == stat.Type && JsonSupport.ReadInt(effect, "source") == 22 &&
        JsonSupport.ReadInt(effect, "duration") == -1 && JsonSupport.ReadInt(effect, "rule") == 0 &&
        JsonNode.DeepEquals(effect["duration_type"], "till_removed") &&
        JsonNode.DeepEquals(effect["is_false_rule"], false) &&
        JsonNode.DeepEquals(effect["remove_on_battle_complete"], false) &&
        effect["amount"] is JsonValue amount && amount.TryGetValue<double>(out var n) && float.IsFinite((float)n);

    private JsonObject NewEffect(float value) => new()
    {
        ["stat_type"] = Type, ["stat_sub_type"] = Key, ["amount"] = JsonSupport.Float(value),
        ["duration"] = -1, ["duration_type"] = "till_removed", ["source"] = 22, ["sourcedata_number"] = 0,
        ["rule"] = 0, ["is_false_rule"] = false, ["id"] = EffectId, ["target"] = 0,
        ["remove_if_not_active"] = false, ["remove_on_battle_complete"] = false,
        ["ruledata_number"] = 0, ["ruledata_string"] = "", ["fx"] = "", ["is_clear_debuff_valid"] = true,
        ["has_description"] = true, ["source_guid"] = 0, ["source_class_id"] = 0,
        ["damageSourceType"] = 0, ["guarded_guid"] = 0
    };

    internal static void Apply(JsonObject actor, IReadOnlyDictionary<string, float> changes)
    {
        var group = JsonSupport.RequireObject(actor, "buff_group");
        bool changed = false;
        foreach (var (key, value) in changes)
        {
            if (!ByKey.TryGetValue(key, out var stat) || !float.IsFinite(value))
                throw new InvalidOperationException(EditorText.Get("Roster_InvalidAmount"));
            var matches = group.Where(pair => pair.Value is JsonObject buff &&
                JsonNode.DeepEquals(buff["id"], stat.EffectId)).ToArray();
            if (matches.Length != 0)
            {
                if (matches.Length != 1 || matches[0].Value is not JsonObject effect || !Matches(effect, stat))
                    throw new InvalidDataException(EditorText.Format("Roster_Ambiguous", stat.EffectId));
                if (value == 0) group.Remove(matches[0].Key);
                else if ((float)effect["amount"]!.GetValue<double>() != value) effect["amount"] = JsonSupport.Float(value);
                else continue;
            }
            else
            {
                if (value == 0) continue;
                var next = JsonSupport.ReadInt(actor, "buff_group_next_guid");
                if (next is not (>= 0 and < int.MaxValue) ||
                    !group.TryAdd(next.Value.ToString(CultureInfo.InvariantCulture), stat.NewEffect(value)))
                    throw new InvalidDataException(EditorText.Get("Roster_BadCounter"));
                actor["buff_group_next_guid"] = next.Value + 1;
            }
            changed = true;
        }
        if (!changed) throw new InvalidOperationException(EditorText.Get("Roster_Unchanged"));
    }
}
