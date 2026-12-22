using System.Globalization;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

internal static class RosterPresentation
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static IEnumerable<PersonalStat> ForCell(string? key) => PersonalStat.All.Where(s =>
        key == null || s.Key == key || (key == "damage_low" && s.Key == "damage_high"));

    internal static string Value(RosterStats stats, PersonalStat stat)
    {
        if (!stats.Values.TryGetValue(stat.Key, out var v)) return "–";
        var number = stat.Key is "max_hp" or "damage_low" or "damage_high"
            ? Math.Ceiling((float)v) : Math.Round(v * stat.Scale, 3);
        var format = stat.Key switch
        {
            "attack_rating" => "+0.##;-0.##;+0",
            "defense_rating" => "0.##",
            "crit_chance" => "0.0'%'",
            _ => stat.Percent ? "0'%'" : "0"
        };
        return (number == 0 ? 0 : number).ToString(format, Invariant);
    }

    internal static string Input(PersonalStat stat, float value) =>
        (double.Parse(value.ToString("R", Invariant), Invariant) * stat.Scale).ToString("G9", Invariant);

    internal static string Amount(PersonalStat stat, float value) =>
        (value > 0 ? "+" : "") + Input(stat, value) + (stat.Percent ? "%" : "");

    internal static string Hero(RecruitedHero hero) =>
        $"{(hero.Name.Length == 0 ? hero.Id : hero.Name)}  ·  {EditorText.ContentName(hero.ClassName, hero.ClassId)}" +
        (hero.Level is int level ? "  ·  " + EditorText.Format("Roster_Level", level) : "");

    internal static string Describe(RosterPreview preview)
    {
        var (before, after, action, warnings) = preview;
        var lines = new List<string> { Hero(before), "" };
        static string Name(RosterQuirk q) => EditorText.ContentName(q.Name, q.Id);
        if (action != RosterAction.Personal)
        {
            var old = before.Quirks.Except(after.Quirks).SingleOrDefault();
            var added = after.Quirks.Except(before.Quirks).ToArray();
            if (action is RosterAction.Lock or RosterAction.Unlock)
                lines.Add(EditorText.Get(old!.Positive == true
                    ? old.Locked ? "Roster_Unlock" : "Roster_Lock"
                    : old.Locked ? "Roster_Weaken" : "Roster_Reinforce") + "  ·  " + Name(old));
            else
            {
                if (old != null)
                    lines.Add("−  " + Name(old) + (old.Locked
                        ? "  ·  " + EditorText.Get(old.Positive == true ? "Roster_Locked" : "Roster_Reinforced") : ""));
                foreach (var q in added) lines.Add("+  " + Name(q) + "   (" + q.Id + ")");
            }
        }
        else
        {
            lines.Add(EditorText.Get("Roster_Personal"));
            foreach (var stat in PersonalStat.All)
            {
                var from = before.Personal.GetValueOrDefault(stat.Key);
                var to = after.Personal.GetValueOrDefault(stat.Key);
                if (from != to || before.Personal.ContainsKey(stat.Key) != after.Personal.ContainsKey(stat.Key))
                    lines.Add($"{EditorText.Get(stat.Label)}    {Amount(stat, from)} → {Amount(stat, to)}");
            }
        }
        var panel = new List<string>();
        foreach (var stat in PersonalStat.All)
        {
            var from = Value(before.Stats, stat);
            var to = Value(after.Stats, stat);
            if (from != to || (from != "–" && before.Personal.GetValueOrDefault(stat.Key) != after.Personal.GetValueOrDefault(stat.Key)))
                panel.Add($"{EditorText.Get(stat.Label)}    {from} → {to}");
        }
        if (panel.Count != 0)
        {
            lines.Add("");
            lines.Add(EditorText.Get("Roster_Projected"));
            lines.AddRange(panel);
        }
        if (before.Stats.HasMissingData || after.Stats.HasMissingData) lines.Add(EditorText.Get("Roster_MissingData"));
        if (before.Stats.ConditionalStats.Count != 0 || after.Stats.ConditionalStats.Count != 0)
            lines.Add(EditorText.Get("Roster_Conditional"));
        lines.AddRange(warnings);
        return string.Join(Environment.NewLine, lines);
    }
}
