using System.Text;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed record RosterQuirk(string Id, BilingualContentName Name, bool? Positive, bool Disease, bool Locked)
{
    internal string? VerificationKey { get; init; }
    public string VerificationWarning => VerificationKey is { } key ? EditorText.Get(key) : string.Empty;
    public int? EvolutionRemaining { get; internal init; }
    public HeroQuirkEvolutionDurationType? EvolutionDurationType { get; internal init; }
}
public sealed record HeroPoseFiles(string Skeleton, string Atlas, string Texture);
public sealed record HeroAppearance(string? Portrait, HeroPoseFiles? Idle, string? GuildHeader);
public sealed record RecruitedHero(string Id, string Name, string ClassId, BilingualContentName ClassName,
    HeroResolve? Resolve, double? Stress, int? Skin, IReadOnlyList<RosterQuirk> Quirks, RosterStats Stats, HeroAppearance? Appearance)
{
    public int? Level => Resolve?.Level;
    public IReadOnlyDictionary<string, float> Personal { get; internal init; } = new Dictionary<string, float>();
}

public sealed record HeroResolve(int Level, int Xp, int Floor, int? Next)
{
    public double Progress => Next is int next ? (double)(Xp - Floor) / (next - Floor) : 1;

    internal static HeroResolve? Read(int? xp, IReadOnlyList<int> thresholds)
    {
        // The hero catalog verifies a strictly increasing sequence starting at zero.
        if (xp is not >= 0 || thresholds.Count == 0) return null;
        int level = thresholds.Count(x => x <= xp.Value) - 1;
        return new(level, xp.Value, thresholds[level], level + 1 < thresholds.Count ? thresholds[level + 1] : null);
    }
}

internal sealed record RosterModifier(string Type, string Stat, double? Amount, string Rule, bool Inverse,
    string RuleString, double? RuleFloat = null, bool Temporary = false);

// Persist only values, never JsonNodes or decoded paths from the rotating scratch directories.
internal sealed record RosterEntry(string Id, string Name, string ClassId, int? Xp, double? Stress, int? Skin, int? Weapon, int? Armour,
    int? ModeId, string AfflictionId, IReadOnlyList<(string Id, bool Locked, int? EvolutionRemaining)> Quirks, IReadOnlyList<string> Trinkets,
    IReadOnlyList<RosterModifier> Effects)
{
    internal IReadOnlyDictionary<string, float> Personal { get; init; } = new Dictionary<string, float>();
    internal string VirtueId { get; init; } = "";

    // The game compares at most 64 bytes of the ID. A prefix may end inside a UTF-8 character.
    private static readonly IComparer<byte[]> QuirkIds = Comparer<byte[]>.Create((left, right) =>
        left.AsSpan(0, Math.Min(64, left.Length)).SequenceCompareTo(right.AsSpan(0, Math.Min(64, right.Length))));

    internal static IReadOnlyList<RosterEntry> Read(JsonObject root, string? onlyHero = null)
    {
        static string String(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static bool Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        static double? Number(JsonNode? node) =>
            node is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) ? n : null;
        // 28385 saves combat effects too. Even duration -1 can be cleared by source at
        // quest end. Keep town effects while assigned, plus town event, vampire and district.
        static bool IsTemporary(JsonObject buff) =>
            JsonSupport.ReadInt(buff, "source") is not (10 or 22 or 23 or 26) ||
            JsonSupport.ReadInt(buff, "duration") != -1 || Flag(buff["remove_on_battle_complete"]) ||
            String(buff["duration_type"]) is not ("after_turn" or "till_removed" or "none");
        var entries = new List<RosterEntry>();
        if (root["heroes"] is not JsonObject heroes) return entries;
        foreach (var (id, item) in heroes)
        {
            if (onlyHero != null && id != onlyHero) continue;
            if (item is not JsonObject record || record["hero_file_data"] is not JsonObject file ||
                file["raw_data"] is not JsonObject data || data["base_root"] is not JsonObject hero ||
                JsonSupport.ReadInt(hero, "roster.status") == 3 || hero["actor"] is not JsonObject actor) continue;
            var quirks = new List<(string Id, bool Locked, int? EvolutionRemaining)>();
            if (hero["quirks"] is JsonObject traits)
                foreach (var (key, trait) in traits)
                {
                    var q = trait as JsonObject;
                    quirks.Add((key, Flag(q?["is_locked"]), JsonSupport.ReadInt(q, "evolution_duration_remaining")));
                }
            var trinkets = new List<string>();
            if (hero["trinkets"] is JsonObject bag && bag["items"] is JsonObject slots)
                foreach (var (_, value) in slots)
                    if (value is JsonObject slot && String(slot["id"]) is { Length: > 0 } key)
                        trinkets.Add(key);
            var effects = new List<RosterModifier>();
            var personal = new Dictionary<string, float>(StringComparer.Ordinal);
            if (actor["buff_group"] is JsonObject buffs)
                foreach (var (_, value) in buffs)
                {
                    if (value is not JsonObject buff) continue;
                    var kind = JsonSupport.ReadInt(buff, "stat_type") switch
                    {
                        2 => "combat_stat_add", 3 => "combat_stat_multiply", 11 => "resistance", _ => null
                    };
                    if (kind is null) continue;
                    var key = String(buff["stat_sub_type"]);
                    if (PersonalStat.ByKey.TryGetValue(key, out var stat) && PersonalStat.Matches(buff, stat))
                        personal[key] = (float)buff["amount"]!.GetValue<double>();
                    // Steam x64 28385, rule_type table at 0x140079340. Target conditions
                    // (e.g. 30, target_is_vampire) never describe the selected hero.
                    var rule = JsonSupport.ReadInt(buff, "rule") switch
                    {
                        0 => "always", 6 => "stress_below", 7 => "stress_above", 8 => "afflicted", 9 => "virtued",
                        27 => "in_mode", 29 => "is_vampire", 31 => "has_quirk", 46 => "no_trinkets",
                        50 => "negative_quirk_above", _ => "conditional"
                    };
                    effects.Add(new(kind, key, Number(buff["amount"]), rule, Flag(buff["is_false_rule"]),
                        String(buff["ruledata_string"]), Number(buff["ruledata_number"]), IsTemporary(buff)));
                }
            var ordered = quirks.OrderByDescending(q => q.Locked)
                .ThenBy(q => Encoding.UTF8.GetBytes(NativeJsonReader.CString(q.Id)), QuirkIds).ToArray();
            entries.Add(new(id, String(actor["name"]), String(hero["heroClass"]), JsonSupport.ReadInt(hero, "resolveXp"),
                Number(hero["m_Stress"]),
                JsonSupport.ReadInt(actor, "colour_variation"), JsonSupport.ReadInt(hero, "weapon_rank"),
                JsonSupport.ReadInt(hero, "armour_rank"), JsonSupport.ReadInt(actor, "current_mode_id"),
                String(hero["affliction_type_id"]), ordered, trinkets, effects)
                { Personal = personal, VirtueId = String(hero["virtue_type_id"]) });
        }
        return entries;
    }
}

public sealed class HeroRoster
{
    private readonly IReadOnlyList<RosterEntry> _entries;
    private readonly HeroClassCatalogResult _catalog;
    private readonly IReadOnlyList<TrinketDefinition> _trinkets;
    private readonly IReadOnlyDictionary<uint, string[]>? _sets;
    private readonly IReadOnlyDictionary<uint, string[]>? _traitBuffs;
    public IReadOnlyList<RecruitedHero> Heroes { get; }
    public string? GameDirectory { get; }

    private HeroRoster(ProfileCatalogState state, HeroClassCatalogResult catalog,
        IReadOnlyList<TrinketDefinition> trinkets, HeroRoster? previous)
    {
        _entries = state.Roster;
        _catalog = catalog;
        _trinkets = trinkets;
        GameDirectory = state.Content.Sources.FirstOrDefault(s => s.Kind == "base")?.Directory;
        var classes = catalog.HeroClasses.ToDictionary(h => h.Id, StringComparer.Ordinal);
        var traits = catalog.InitialQuirks.ToDictionary(q => NativeResourceIdentity.HashCString(q.Id));
        var items = trinkets.ToLookup(t => NativeResourceIdentity.HashCString(t.Id));
        var known = previous?.Heroes.ToDictionary(row => row.Id);
        bool Reuse(RosterEntry entry) => known?.TryGetValue(entry.Id, out var prior) == true &&
            prior.ClassId == entry.ClassId && prior.Skin == entry.Skin;
        var skins = new Dictionary<string, (string Stem, string? Folder)>();
        foreach (var entry in _entries)
        {
            if (Reuse(entry) || !classes.TryGetValue(entry.ClassId, out var hero) || hero.HasProviderConflict ||
                !SafeSegment(hero.Id)) continue;
            var folder = entry.Skin is >= 0 && entry.Skin.Value < hero.SkinFolders.Count
                ? hero.SkinFolders[entry.Skin.Value] : null;
            skins[entry.Id] = ($"heroes/{hero.Id}/", folder != null && SafeSegment(folder) ? folder + "/" : null);
        }
        IEnumerable<string> Requests(RosterEntry entry)
        {
            if (!skins.TryGetValue(entry.Id, out var skin)) yield break;
            yield return skin.Stem + entry.ClassId + "_guild_header.png";
            if (skin.Folder is null) yield break;
            var asset = $"anim/{entry.ClassId}.sprite.idle";
            yield return skin.Stem + skin.Folder + entry.ClassId + "_portrait_roster.png";
            yield return skin.Stem + asset + ".skel";
            yield return skin.Stem + asset + ".atlas";
            yield return skin.Stem + skin.Folder + asset + ".png";
        }
        var images = skins.Count == 0 ? null : NativeContentFileResolver.ResolveOpenRequests(
            state.Content.Sources, _entries.SelectMany(Requests).Distinct(StringComparer.Ordinal), "Hero portrait", []);
        string? PathFor(string key) => images?.GetValueOrDefault(key)?.Path;
        HeroAppearance? Appearance(RosterEntry entry)
        {
            if (Reuse(entry)) return known![entry.Id].Appearance;
            if (!skins.TryGetValue(entry.Id, out var skin)) return null;
            var header = PathFor(skin.Stem + entry.ClassId + "_guild_header.png");
            if (skin.Folder is null) return header is null ? null : new(null, null, header);
            var asset = $"anim/{entry.ClassId}.sprite.idle";
            var pose = PathFor(skin.Stem + asset + ".skel") is { } skeleton &&
                PathFor(skin.Stem + asset + ".atlas") is { } atlas &&
                PathFor(skin.Stem + skin.Folder + asset + ".png") is { } texture
                ? new HeroPoseFiles(skeleton, atlas, texture) : null;
            return new(PathFor(skin.Stem + skin.Folder + entry.ClassId + "_portrait_roster.png"), pose, header);
        }
        // Load passes a previous roster only within the same hero catalog.
        var sets = ReferenceEquals(previous?._trinkets, trinkets) ? previous?._sets : null;
        var traitBuffs = previous?._traitBuffs;
        Heroes = _entries.Select(entry =>
        {
            var hero = classes.GetValueOrDefault(entry.ClassId);
            var resolve = HeroResolve.Read(entry.Xp, catalog.ResolveLevelThresholds);
            var modifiers = new List<RosterModifier>(entry.Effects);
            bool missingData = false;
            void Include(IEnumerable<string> ids, List<RosterModifier> target)
            {
                foreach (var id in ids)
                {
                    if (!catalog.RosterBuffs.TryGetValue(NativeResourceIdentity.HashCString(id), out var modifier))
                        missingData = true;
                    else if (modifier is not null) target.Add(modifier);
                }
            }
            void IncludeTrait(string id)
            {
                if (id.Length == 0) return;
                traitBuffs ??= QuantityItemReferenceAnalyzer.ReadAfflictionDefinitions(state.Content);
                if (traitBuffs.TryGetValue(NativeResourceIdentity.HashCString(id), out var ids))
                    Include(ids, modifiers);
                else missingData = true;
            }
            IncludeTrait(entry.AfflictionId);
            IncludeTrait(entry.VirtueId);
            var quirks = new List<RosterQuirk>();
            var definitions = new List<HeroInitialQuirkDefinition>();
            foreach (var (id, locked, remaining) in entry.Quirks)
            {
                var trait = traits.GetValueOrDefault(NativeResourceIdentity.HashCString(id));
                if (trait is not null)
                {
                    definitions.Add(trait);
                    Include(trait.BuffIds, modifiers);
                }
                else missingData = true;
                quirks.Add(new(id, trait?.LocalizedName ?? BilingualContentName.Empty,
                    trait?.IsPositive, trait?.IsDisease == true, locked)
                    {
                        EvolutionRemaining = remaining, EvolutionDurationType = trait?.Evolution?.DurationType,
                        VerificationKey = trait is null ? "QuirkCheck_Missing" : trait.VerificationKey
                    });
            }
            var trinketModifiers = new List<RosterModifier>();
            var members = new Dictionary<uint, HashSet<uint>>();
            foreach (var id in entry.Trinkets)
            {
                var hash = NativeResourceIdentity.HashCString(id);
                var item = items[hash].FirstOrDefault();
                if (item is null || item.HasProviderConflict) { missingData = true; continue; }
                Include(item.BuffIds, trinketModifiers);
                if (item.SetId is not uint set) { missingData = true; continue; }
                if (set == 0) continue;
                if (!members.TryGetValue(set, out var ids)) members[set] = ids = [];
                if (!ids.Add(hash) || ids.Count != 2) continue;
                sets ??= QuantityItemReferenceAnalyzer.ReadEquippedSetDefinitions(state.Content);
                if (sets.TryGetValue(set, out var buffs)) Include(buffs, trinketModifiers);
                else missingData = true;
            }
            return new RecruitedHero(entry.Id, entry.Name, entry.ClassId, hero?.LocalizedName ?? BilingualContentName.Empty,
                resolve, entry.Stress, entry.Skin, quirks, RosterStats.Calculate(entry, hero, resolve?.Level,
                    definitions, modifiers, trinketModifiers, missingData), Appearance(entry))
                { Personal = entry.Personal };
        }).ToArray();
        // An unreadable library yields an empty result. Allow a later read to retry it.
        _sets = sets is { Count: > 0 } ? sets : null;
        _traitBuffs = traitBuffs is { Count: > 0 } ? traitBuffs : null;
    }

    internal HeroClassCatalogResult Catalog => _catalog;
    internal bool Matches(ProfileCatalogState state) => ReferenceEquals(_entries, state.Roster);

    internal RecruitedHero Recalculate(ProfileCatalogState state, JsonObject root, string heroId) =>
        Load(new CatalogBuild(), state with { Roster = RosterEntry.Read(root, heroId) }, _catalog, _trinkets, this)
            .Heroes.Single();

    private static bool SafeSegment(string name) => name.Length > 0 && name is not ("." or "..") &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    public static HeroRoster Load(CatalogBuild build, ProfileCatalogState state, HeroClassCatalogResult catalog,
        IReadOnlyList<TrinketDefinition> trinkets, HeroRoster? previous = null) =>
        previous is not null && ReferenceEquals(state.Roster, previous._entries) &&
        ReferenceEquals(catalog, previous._catalog) && ReferenceEquals(trinkets, previous._trinkets)
            ? previous : build.Read(() => new HeroRoster(state, catalog, trinkets,
                ReferenceEquals(catalog, previous?._catalog) ? previous : null));
}
