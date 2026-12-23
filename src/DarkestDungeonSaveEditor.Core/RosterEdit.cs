using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public enum RosterAction { Add, Replace, Remove, Lock, Unlock, Personal }

// The input form can be reopened for a correction only when the saved data is still valid.
public sealed class RosterInputException(string message) : InvalidOperationException(message) { }

public sealed record RosterEdit(string HeroId, RosterAction Action, string? Original = null,
    IReadOnlyList<string>? Additions = null, IReadOnlyDictionary<string, float>? Changes = null);

public sealed record RosterPreview(RecruitedHero Before, RecruitedHero After, RosterAction Action,
    IReadOnlyList<string> Warnings);

public sealed record PreparedRosterEdit(string SessionId, SaveProfile Profile, RosterPreview Preview,
    ActiveContentSnapshot Content, string ContentFingerprint, string? TownHash, PreparedSaveFile File);

// Shared by the picker and the writer. Resolve existing saved aliases with the game's ID rules.
public sealed class RosterQuirkSelection
{
    private readonly Dictionary<string, HeroInitialQuirkDefinition> _byId;
    private readonly HeroInitialQuirkDefinition[] _kept;
    private readonly Dictionary<uint, int> _holders;
    public HeroClassCatalogResult Catalog { get; }
    public RosterQuirk? Replacing { get; }
    public bool Disease { get; }

    public RosterQuirkSelection(HeroRoster roster, RecruitedHero hero, bool disease, RosterQuirk? replacing)
    {
        Catalog = roster.Catalog;
        Replacing = replacing;
        Disease = disease;
        _byId = Catalog.InitialQuirks.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var saved = Catalog.InitialQuirks.ToDictionary(q => NativeResourceIdentity.HashCString(q.Id));
        _kept = hero.Quirks.Where(q => q.Id != replacing?.Id)
            .Select(q => saved.GetValueOrDefault(NativeResourceIdentity.HashCString(q.Id))
                ?? throw new InvalidOperationException(EditorText.Format("Roster_UnknownQuirk", q.Id))).ToArray();
        // Count living holders once per picker or preview. Each hero counts at most once per native ID.
        _holders = roster.Heroes.SelectMany(h => h.Quirks.Select(q => NativeResourceIdentity.HashCString(q.Id)).Distinct())
            .GroupBy(hash => hash).ToDictionary(group => group.Key, group => group.Count());
    }

    private static bool Positive(HeroInitialQuirkDefinition q) => q.IsPositive == true;
    private static bool Negative(HeroInitialQuirkDefinition q) => !q.IsDisease && q.IsPositive == false;

    internal HeroInitialQuirkDefinition[] Resolve(IReadOnlyCollection<string> ids)
    {
        if (Replacing != null && ids.Count > 1) throw new InvalidOperationException(EditorText.Get("Roster_SelectOne"));
        var added = ids.Select(id => _byId.GetValueOrDefault(id)
            ?? throw new InvalidOperationException(EditorText.Format("Roster_UnknownQuirk", id))).ToArray();
        if (added.Any(q => q.IsDisease != Disease || Replacing is not null &&
                NativeResourceIdentity.HashCString(q.Id) == NativeResourceIdentity.HashCString(Replacing.Id)))
            throw new InvalidOperationException(EditorText.Get("Roster_SelectDifferent"));
        HeroInitialQuirkDefinition[] all = [.. _kept, .. added];
        StagecoachHeroCandidateFactory.ValidateSelectedQuirks(Catalog, all, _kept.Length);
        // Manual acquisition must not silently displace existing traits. In particular
        // each Crimson Curse stage consumes three disease slots.
        var limits = Catalog.InitialQuirkLimits;
        void CheckSlots(Func<HeroInitialQuirkDefinition, bool> matches, int? limit)
        {
            if (!added.Any(matches)) return;
            var used = all.Where(matches).Sum(q => (long)q.SlotSize);
            if (all.Any(q => matches(q) && q.SlotSize < 0) || used > limit)
                throw new InvalidOperationException(EditorText.Format("Roster_Slots", used, limit));
        }
        CheckSlots(q => q.IsDisease, limits.Diseases);
        CheckSlots(Positive, limits.Positive);
        CheckSlots(Negative, limits.Negative);
        foreach (var quirk in added)
            if (quirk.RosterLimit is > 0 && _holders.GetValueOrDefault(NativeResourceIdentity.HashCString(quirk.Id)) >= quirk.RosterLimit)
                throw new RosterInputException(EditorText.Format("Roster_RosterLimit", quirk.Id, quirk.RosterLimit));
        return added;
    }

    public void Validate(IReadOnlyCollection<string> ids)
    {
        if (ids.Count > 0) Resolve(ids);
    }

    public string Summary(IReadOnlyCollection<string> ids)
    {
        var all = _kept.Concat(ids.Select(id => _byId[id])).ToArray();
        var limits = Catalog.InitialQuirkLimits;
        string Count(Func<HeroInitialQuirkDefinition, bool> matches, int? limit)
        {
            var entries = all.Where(matches).ToArray();
            var max = limit?.ToString() ?? "?";
            var count = $"{entries.Length}/{max}";
            return entries.Any(q => q.SlotSize != 1)
                ? EditorText.Format("Roster_CountWithSlots", count, $"{entries.Sum(q => (long)q.SlotSize)}/{max}")
                : count;
        }
        return Disease ? EditorText.Format("Roster_DiseaseSlots", Count(q => q.IsDisease, limits.Diseases))
            : EditorText.Format("Roster_QuirkSlots", Count(Positive, limits.Positive), Count(Negative, limits.Negative));
    }
}

internal static class RosterMutation
{
    internal static IReadOnlyList<string> Apply(JsonObject document, HeroRoster roster,
        RosterEdit request, JsonObject? town)
    {
        var root = JsonSupport.RequireObject(document, "base_root");
        var before = roster.Heroes.SingleOrDefault(h => h.Id == request.HeroId)
            ?? throw new InvalidOperationException(EditorText.Get("Roster_Changed"));
        var hero = JsonSupport.RequireObject(root, "heroes", before.Id, "hero_file_data", "raw_data", "base_root");
        var actor = JsonSupport.RequireObject(hero, "actor");
        var warnings = new List<string>();
        var ids = request.Additions ?? [];
        var action = request.Action;
        if (!Enum.IsDefined(action) ||
            (action is RosterAction.Remove or RosterAction.Replace or RosterAction.Lock or RosterAction.Unlock) != (request.Original != null) ||
            (action is RosterAction.Add or RosterAction.Replace) != (ids.Count != 0) ||
            (action == RosterAction.Personal) != (request.Changes != null))
            throw new InvalidOperationException(EditorText.Get("Roster_Changed"));

        if (action == RosterAction.Personal)
            PersonalStat.Apply(actor, request.Changes!);
        else
        {
            var traits = JsonSupport.RequireObject(hero, "quirks");
            RosterQuirk? old = null;
            if (request.Original is { } original)
            {
                old = before.Quirks.SingleOrDefault(q => q.Id == original);
                if (old is null || traits[original] is not JsonObject state)
                    throw new InvalidOperationException(EditorText.Get("Roster_Changed"));
                if (action is RosterAction.Lock or RosterAction.Unlock)
                {
                    bool locked = action == RosterAction.Lock;
                    if (old.Disease || old.Positive is null || old.Locked == locked)
                        throw new InvalidOperationException(EditorText.Get("Roster_Changed"));
                    var limits = roster.Catalog.InitialQuirkLimits;
                    var cap = old.Positive.Value ? limits.LockedPositive : limits.LockedNegative;
                    if (locked && (cap is null || before.Quirks.Count(q =>
                        !q.Disease && q.Positive == old.Positive && q.Locked) >= cap))
                        throw new InvalidOperationException(EditorText.Format("Roster_LockLimit", cap?.ToString() ?? "?"));
                    state["is_locked"] = locked;
                }
                else if (action == RosterAction.Remove) traits.Remove(original);
            }
            if (ids.Count != 0)
            {
                var disease = old?.Disease ?? roster.Catalog.InitialQuirks.FirstOrDefault(q => q.Id == ids[0])?.IsDisease
                    ?? throw new InvalidOperationException(EditorText.Get("Roster_Changed"));
                var added = new RosterQuirkSelection(roster, before, disease, old).Resolve(ids);
                var seed = RandomNumberGenerator.GetInt32(int.MaxValue);
                var fresh = new JsonObject();
                foreach (var definition in added)
                {
                    var remaining = StagecoachHeroCandidateFactory.ResolveEvolutionDuration(seed, definition);
                    var state = StagecoachHeroCandidateFactory.NewQuirkState(remaining);
                    state["trinketId"] = 0;
                    fresh[definition.Id] = state;
                    if (definition.Evolution is { } evolution)
                    {
                        warnings.Add(EditorText.Format("Roster_Evolving", EditorText.ContentName(definition.LocalizedName, definition.Id),
                            remaining, EditorText.Get(evolution.DurationType switch
                            {
                                HeroQuirkEvolutionDurationType.CombatEnd => "QuirkEvolution_CombatEnd",
                                HeroQuirkEvolutionDurationType.QuestEnd => "QuirkEvolution_QuestEnd",
                                _ => "QuirkEvolution_Turns"
                            })));
                        if (evolution.CausesDeath) warnings.Add(EditorText.Get("Roster_ExpiryDeath"));
                    }
                }
                if (added.Any(q => q.DefinitionLimit is > 0))
                {
                    var candidate = new JsonObject { ["quirks"] = fresh };
                    foreach (var limit in StagecoachHeroSaveEditor.AnalyzeQuirkLimits(town!, document, candidate, added))
                        if (limit.ExceedsDefinitionLimit) warnings.Add(EditorText.Format("Roster_Singleton", limit.QuirkId));
                }
                // DSON preserves the order of surviving fields and appends new keys.
                if (old is not null) traits.Remove(old.Id);
                foreach (var (key, value) in fresh) traits.Add(key, value!.DeepClone());
            }
            if (action is RosterAction.Add or RosterAction.Replace or RosterAction.Remove)
            {
                var changed = ids.Select(NativeResourceIdentity.HashCString).ToHashSet();
                if (old != null) changed.Add(NativeResourceIdentity.HashCString(old.Id));
                if (roster.Catalog.InitialQuirks.Any(q => q.IsDisease &&
                        changed.Contains(NativeResourceIdentity.HashCString(q.Id)) && q.HasVampireTag))
                    warnings.Add(EditorText.Get("Roster_Curse"));
            }
        }

        return warnings;
    }

    internal static RosterPreview Preview(JsonObject verified, ProfileCatalogState snapshot, HeroRoster roster,
        RosterEdit request, IReadOnlyList<string> warnings)
    {
        var before = roster.Heroes.Single(h => h.Id == request.HeroId);
        var after = roster.Recalculate(snapshot, JsonSupport.RequireObject(verified, "base_root"), before.Id);
        var values = after.Stats.Values;
        bool Edited(string key) => request.Changes?.ContainsKey(key) == true ||
            values.GetValueOrDefault(key) != before.Stats.Values.GetValueOrDefault(key) ||
            after.Stats.WithTemporaryEffects.GetValueOrDefault(key) != before.Stats.WithTemporaryEffects.GetValueOrDefault(key) ||
            after.Stats.WithoutTrinkets.GetValueOrDefault(key) != before.Stats.WithoutTrinkets.GetValueOrDefault(key);
        var healthChanged = Edited("max_hp");
        if (healthChanged || request.Action is RosterAction.Add or RosterAction.Remove or RosterAction.Replace)
            ValidateHealth(roster.Catalog, before, after, healthChanged);
        // Rounding can hide a reversed range, e.g. 14.52–14.40 displays as 15–15.
        static bool Reversed(IReadOnlyDictionary<string, double> stats) =>
            stats.TryGetValue("damage_low", out var low) && stats.TryGetValue("damage_high", out var high) &&
            (float)low > (float)high;
        if ((Edited("damage_low") || Edited("damage_high")) &&
            (Reversed(values) || Reversed(after.Stats.WithTemporaryEffects) || Reversed(after.Stats.WithoutTrinkets)))
            throw new RosterInputException(EditorText.Get("Roster_InvalidDamage"));
        return new(before, after, request.Action, warnings);
    }

    private static void ValidateHealth(HeroClassCatalogResult catalog, RecruitedHero before, RecruitedHero after,
        bool healthChanged)
    {
        var definitions = catalog.InitialQuirks.ToDictionary(q => NativeResourceIdentity.HashCString(q.Id));
        HeroMaxHpModifier[] Modifiers(RecruitedHero hero) => hero.Quirks.SelectMany(q =>
            definitions.GetValueOrDefault(NativeResourceIdentity.HashCString(q.Id))?.MaxHpModifiers ?? []).ToArray();

        var personal = after.Personal.GetValueOrDefault("max_hp");
        var modifiers = Modifiers(after);
        // A quirk can activate a trinket or saved effect without having HP modifiers of its own.
        if (!healthChanged && modifiers.SequenceEqual(Modifiers(before))) return;

        if (after.Stats.EquipmentHp is not double baseHp)
        {
            if (personal < 0 && personal < before.Personal.GetValueOrDefault("max_hp"))
                throw new RosterInputException(EditorText.Get("Roster_UnknownHp"));
            return;
        }
        static bool Valid(IReadOnlyDictionary<string, double> stats) =>
            stats.TryGetValue("max_hp", out var hp) && hp > 0 && hp <= float.MaxValue;
        if (!Valid(after.Stats.Values) || !Valid(after.Stats.WithTemporaryEffects) || !Valid(after.Stats.WithoutTrinkets))
            throw new RosterInputException(EditorText.Get("Roster_InvalidHp"));

        // A persistent edit must also work without trinkets and when quirk conditions change.
        try
        {
            StagecoachHeroCandidateFactory.ValidateAllReachableMaxHpStates(after.ClassId, baseHp + personal, modifiers);
        }
        catch (InvalidOperationException)
        {
            throw new RosterInputException(EditorText.Get("Roster_UnsafeHp"));
        }
    }
}
