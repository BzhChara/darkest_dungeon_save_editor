using System.Globalization;

namespace DarkestDungeonSaveEditor.Core;

/// <summary>Character sheet values. Rates are fractions, damage and HP are unrounded.</summary>
public sealed record RosterStats(IReadOnlyDictionary<string, double> Values, bool HasMissingData,
    IReadOnlyList<string> ConditionalStats)
{
    internal double? EquipmentHp { get; init; }
    internal IReadOnlyDictionary<string, double> WithTemporaryEffects { get; init; } = Values;
    internal IReadOnlyDictionary<string, double> WithoutTrinkets { get; init; } = Values;

    public static IReadOnlyList<string> Resistances { get; } =
        Array.AsReadOnly(PersonalStat.All.Where(s => s.Resistance).Select(s => s.Key).ToArray());

    private static readonly (string Field, string Stat)[] Fields =
    [
        (".atk", "attack_rating"), (".crit", "crit_chance"), (".spd", "speed_rating"),
        (".def", "defense_rating"), (".prot", "protection_rating"), (".hp", "max_hp")
    ];

    internal static IReadOnlyDictionary<string, double> ReadEquipment(string body, IReadOnlyDictionary<string, double>? prior)
    {
        var values = prior is null ? new Dictionary<string, double>() : new Dictionary<string, double>(prior);
        foreach (var (field, key) in Fields)
            if (NativeDarkestReader.ReadFloat(body, field) is { } value) values[key] = value;
        var range = NativeDarkestReader.ReadStringList(body, ".dmg", 2);
        for (int i = 0; i < range.Count; ++i)
            if (float.TryParse(range[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var bound))
                values[i == 0 ? "damage_low" : "damage_high"] = bound;
        return values;
    }

    internal static RosterStats Calculate(RosterEntry entry, HeroClassDefinition? hero, int? level,
        IReadOnlyList<HeroInitialQuirkDefinition> quirks, IReadOnlyList<RosterModifier> effects,
        IReadOnlyList<RosterModifier> trinkets, bool missingData)
    {
        var equipped = trinkets.Count == 0 ? effects : effects.Concat(trinkets);
        var sheet = Evaluate(entry, hero, level, quirks, equipped, missingData, includeTemporary: false);
        // The two additional states are only for edit validation. Reuse the resolved
        // definitions and re-evaluate no_trinkets when removing items and set bonuses.
        var combat = effects.Any(e => e.Temporary && e.Rule != "conditional" &&
            e.Stat is "max_hp" or "damage_low" or "damage_high");
        if (!combat && entry.Trinkets.Count == 0) return sheet;
        return sheet with
        {
            WithTemporaryEffects = combat
                ? Evaluate(entry, hero, level, quirks, equipped, missingData, includeTemporary: true).Values : sheet.Values,
            WithoutTrinkets = entry.Trinkets.Count == 0 ? sheet.Values :
                Evaluate(entry with { Trinkets = [] }, hero, level, quirks, effects, missingData, includeTemporary: false).Values
        };
    }

    private static RosterStats Evaluate(RosterEntry entry, HeroClassDefinition? hero, int? level,
        IReadOnlyList<HeroInitialQuirkDefinition> quirks, IEnumerable<RosterModifier> effects,
        bool missingData, bool includeTemporary)
    {
        var values = new Dictionary<string, double>();
        if (hero?.Equipment is not { } equipment || hero.HasProviderConflict) return new(values, true, []);
        void Equip(IReadOnlyList<HeroEquipmentRank> ranks, int? rank)
        {
            if (rank is not >= 0 || rank.Value >= ranks.Count) { missingData = true; return; }
            foreach (var (key, value) in ranks[rank.Value].Stats) values[key] = values.GetValueOrDefault(key) + value;
        }
        Equip(equipment.Weapon, entry.Weapon);
        Equip(equipment.Armour, entry.Armour);
        double? equipmentHp = values.TryGetValue("max_hp", out var baseHp) ? baseHp : null;
        foreach (var (stat, rate) in hero.Resistances)
        {
            if (stat is "death_blow" or "disease") values[stat] = rate;
            else if (level.HasValue) values[stat] = rate + level.Value * .1;
        }

        var percentages = new Dictionary<string, double>();
        var conditional = new HashSet<string>();
        foreach (var effect in effects)
        {
            if (!values.ContainsKey(effect.Stat)) continue;
            var active = IsActive(effect, entry, quirks);
            // Exclude temporary effects and conditions that need a combat or quest context.
            if (!active.HasValue || (effect.Temporary && !includeTemporary))
            {
                if (!effect.Temporary && effect.Rule is "stress_above" or "stress_below") missingData = true;
                conditional.Add(effect.Stat);
                continue;
            }
            if (active.Value == effect.Inverse) continue;
            if (effect.Amount is not { } amount || !double.IsFinite(amount)) { missingData = true; continue; }
            if (effect.Type == "combat_stat_multiply")
                percentages[effect.Stat] = percentages.GetValueOrDefault(effect.Stat) + amount;
            else values[effect.Stat] += amount;
        }
        foreach (var (stat, multiplier) in percentages) values[stat] *= 1 + multiplier;
        foreach (var id in values.Keys.ToArray())
        {
            if (!double.IsFinite(values[id])) { values.Remove(id); missingData = true; continue; }
            // Bound the adjusted value, not the equipment or an individual modifier.
            // The sheet shows the accuracy modifier before a skill adds its own accuracy.
            values[id] = id switch
            {
                "max_hp" or "damage_low" or "damage_high" or "defense_rating" => Math.Max(0, values[id]),
                "protection_rating" => Math.Clamp(values[id], 0, .8),
                "speed_rating" => Math.Max(-20, values[id]),
                "stun" or "poison" or "bleed" or "debuff" or "move" => Math.Clamp(values[id], 0, 5),
                "death_blow" => Math.Clamp(values[id], 0, .87),
                "disease" or "trap" => Math.Max(0, values[id]),
                _ => values[id]
            };
        }
        return new(values, missingData, conditional.ToArray()) { EquipmentHp = equipmentHp };
    }

    private static bool? IsActive(RosterModifier effect, RosterEntry entry, IReadOnlyList<HeroInitialQuirkDefinition> quirks)
    {
        // Missing definitions only matter if the unknown entries could change the result.
        bool? AtLeast(float count, Func<HeroInitialQuirkDefinition, bool?> matches)
        {
            var known = 0;
            var possible = entry.Quirks.Count;
            foreach (var quirk in quirks)
                switch (matches(quirk))
                {
                    case true: known++; break;
                    case false: possible--; break;
                }
            if (known >= count) return true;
            return possible < count ? false : null;
        }
        var threshold = (float?)effect.RuleFloat;
        return effect.Rule switch
        {
            "always" or "" => true,
            "no_trinkets" => entry.Trinkets.Count == 0,
            "afflicted" => entry.AfflictionId.Length > 0,
            "virtued" => entry.VirtueId.Length > 0,
            "in_mode" when entry.ModeId is int mode && effect.RuleString.Length > 0 =>
                unchecked((uint)mode) == NativeResourceIdentity.HashCString(effect.RuleString),
            "has_quirk" when effect.RuleString.Length > 0 => entry.Quirks.Any(q =>
                NativeResourceIdentity.HashCString(q.Id) == NativeResourceIdentity.HashCString(effect.RuleString)),
            "is_vampire" => AtLeast(1, q => q.HasVampireTag),
            // 28385 compares the raw float, including equality on both sides.
            "stress_above" when entry.Stress is double stress && threshold is float min => (float)stress >= min,
            "stress_below" when entry.Stress is double stress && threshold is float max => (float)stress <= max,
            "negative_quirk_above" when threshold is float count =>
                AtLeast(count, q => q.IsDisease ? false : !q.IsPositive),
            _ => null
        };
    }
}
