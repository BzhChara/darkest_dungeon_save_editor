using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private void AddRecruits(IReadOnlyDictionary<string, JsonObject> saves, TownEventDefinition definition,
        TownEventEffect effect, string type, List<string> changes)
    {
        var ordinary = type == "stage_coach_bonus_recruits";
        var count = type is "quirked_recruit" or "specific_recruit" ? 1 : ordinary ? Math.Max(0, Integer(effect.NumberData)) : Count(effect.NumberData);
        if (count > 4096) throw new InvalidDataException("Too many event recruits.");
        var level = type is "quirked_recruit" or "specific_recruit" ? Integer(effect.NumberData) :
            type == "bonus_recruit_stage_coach_level" ? HighestStagecoachLevel(saves) : 0;
        if (level < 0 || level >= Heroes.ResolveLevelThresholds.Count)
            throw new InvalidDataException($"Invalid event recruit level: {level}.");
        for (var index = 0; index < count; index++)
        {
            var upgrade = ordinary ? ChooseStagecoachUpgrade(saves) : null;
            var recruitLevel = upgrade is null ? level : TownEventSaveEditor.RequiredInt(upgrade, "level");
            var hero = ordinary ? ChooseStagecoachClass(saves) : type == "quirked_recruit"
                ? ChooseRecruitClass(saves)
                : Heroes.HeroClasses.FirstOrDefault(hero => Hash(hero.Id) == Hash(effect.StringData))
                    ?? throw new InvalidDataException(EditorText.Format("TownEvent_MissingHero", effect.StringData));
            // The event retains the full string hash, but its comma-separated
            // quirk list is read from a separate 64-byte character buffer.
            var forcedIds = type == "quirked_recruit" ? NativeJsonReader.BoundedCString(effect.StringData, 63).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) :
                upgrade?["starting_quirks"] is JsonArray initial ? initial.Select(id => id!.GetValue<string>()).ToArray() : [];
            var forced = forcedIds
                .Select(id => Heroes.InitialQuirks.FirstOrDefault(quirk => Hash(quirk.Id) == Hash(id))?.Id
                    ?? throw new InvalidDataException($"Unresolved event quirk: {id}.")).ToArray();
            var quirks = ChooseNaturalQuirks(saves, hero, forced, upgrade);
            // Native AddResolveXp calls 0x1405CB4A0: purchases eligible equipment
            // and combat upgrades, refreshes ranks, then fills the new maximum HP.
            var generated = StagecoachHeroCandidateFactory.GenerateWithQuirkDefinitions(Heroes, hero, _random.Next(), recruitLevel, quirks);
            generated.Candidate["is_from_town_event"] = !ordinary;
            var skills = JsonSupport.RequireObject(generated.Candidate, "skills");
            var unlocked = generated.InitiallyUnlockedCombatSkills;
            var extraPurchases = AddExtraRecruitSkills(hero, skills, upgrade, unlocked);
            var allowedTrees = HeroSkillPurchaseTargets.Equipment(hero.Id).Values
                .Concat(HeroSkillPurchaseTargets.Combat(hero.Id,
                    recruitLevel > 0 ? hero.CombatSkillIds :
                    unlocked.Concat(extraPurchases.Combat)).Values)
                .Concat(HeroSkillPurchaseTargets.Camping(hero.Id,
                    JsonSupport.RequireObject(skills, "selected_camping_skills").Select(pair => pair.Key).Concat(extraPurchases.Camping)).Values)
                .ToHashSet(StringComparer.Ordinal);
            var purchases = generated.UpgradePurchases.Where(purchase => allowedTrees.Contains(purchase.TreeId)).ToArray();
            if (!ordinary)
            {
                StagecoachHeroSaveEditor.AddEventCandidate(saves["persist.town.json"], saves["persist.roster.json"],
                    saves["persist.upgrades.json"], saves["persist.town_event.json"], generated.Candidate, purchases);
            }
            else
            {
                // Native ordinary-store generation inserts into that store
                // before upgrade quirks are applied. A forced shard_hungry
                // must not reroute an event bonus into the shard shop.
                var result = StagecoachHeroSaveEditor.AddCandidateToPool(saves["persist.town.json"], saves["persist.roster.json"],
                    saves["persist.upgrades.json"], generated.Candidate, purchases, StagecoachRecruitPool.Ordinary);
                CopyContents(saves["persist.town.json"], result.UpdatedTown);
                CopyContents(saves["persist.roster.json"], result.UpdatedRoster);
                CopyContents(saves["persist.upgrades.json"], result.UpdatedUpgrades);
            }
        }
        changes.Add(EditorText.Format(ordinary ? "TownEvent_StagecoachCandidates" : "TownEvent_EventCandidates", count));
    }

    private HeroClassDefinition[] EligibleRecruitClasses(IReadOnlyDictionary<string, JsonObject> saves)
    {
        var history = (TownEventSaveEditor.Root(saves, "town_event")["result_event_history"] as JsonArray)!
            .Select(node => node!.GetValue<int>()).ToHashSet();
        var eligible = Heroes.HeroClasses.Where(hero => !hero.HasProviderConflict && hero.Generation?.IsEnabled == true &&
            (hero.Generation.TownEventDependency.Length == 0 || history.Contains(unchecked((int)Hash(hero.Generation.TownEventDependency)))))
            .ToArray();
        if (eligible.Length == 0) throw new InvalidDataException(EditorText.Get("TownEvent_NoRecruitClasses"));
        return eligible;
    }

    private HeroClassDefinition ChooseRecruitClass(IReadOnlyDictionary<string, JsonObject> saves)
    {
        var eligible = EligibleRecruitClasses(saves);
        // Event quirked_recruit passes no deck-history pointer: the native
        // generator uses one equal-weight entry per eligible class in that case.
        return eligible[_random.Next(eligible.Length)];
    }

    private IReadOnlyList<HeroInitialQuirkDefinition> ChooseNaturalQuirks(IReadOnlyDictionary<string, JsonObject> saves,
        HeroClassDefinition hero, IReadOnlyCollection<string> forced, JsonObject? upgrade)
    {
        var selected = new List<HeroInitialQuirkDefinition>();
        var generation = hero.Generation ?? throw new InvalidDataException(
            EditorText.Format("TownEvent_MissingGeneration", hero.Id, hero.SourcePath));
        // Native GetQuirksToExclude (0x1405C6D90) queries the roster and
        // stagecoach. Event-owned offers do not enter either query; counting
        // them here would add a singleton restriction absent from the game.
        var used = RosterHeroes(saves)
            .Concat(SavedObjects(JsonSupport.RequireObject(TownEventSaveEditor.Root(saves, "town"), "buildings", "stage_coach", "store"))
                .SelectMany(pool => SavedObjects(pool["generated"]))).ToArray();
        foreach (var positive in new[] { true, false })
        {
            var min = positive ? generation.PositiveQuirksMin : generation.NegativeQuirksMin;
            var max = positive ? generation.PositiveQuirksMax : generation.NegativeQuirksMax;
            // Build 28385, 0x58A40D and 0x58A473 draw from max - min + 1.
            // The native zero-width draw returns 0. Next(min, min) likewise yields min.
            if (min is null or < 0 or > 4096 || max is null or < 0 or > 4096 || max + 1 < min)
            {
                var sources = positive ? generation.PositiveQuirkSources : generation.NegativeQuirkSources;
                throw new InvalidDataException(EditorText.Format("TownEvent_InvalidRecruitQuirks", hero.Id,
                    positive ? "number_of_positive_quirks" : "number_of_negative_quirks",
                    min?.ToString(CultureInfo.InvariantCulture) ?? "?", sources.Min ?? hero.SourcePath,
                    max?.ToString(CultureInfo.InvariantCulture) ?? "?", sources.Max ?? hero.SourcePath));
            }
            var limit = (positive ? Heroes.InitialQuirkLimits.Positive : Heroes.InitialQuirkLimits.Negative)
                ?? throw new InvalidDataException("Unknown recruit quirk limit.");
            var existing = selected.Count(q => q.IsPositive == positive);
            var count = Math.Min(_random.Next(min.Value, max.Value + 1), Math.Max(0, limit - existing));
            AddRandom(positive, count);
        }
        foreach (var id in forced)
        {
            var quirk = Heroes.InitialQuirks.Single(item => item.Id == id);
            if (selected.Any(chosen => Hash(chosen.Id) == Hash(id))) continue;
            selected.RemoveAll(chosen => quirk.IncompatibleQuirkIds.Any(other => Hash(other) == Hash(chosen.Id)) ||
                chosen.IncompatibleQuirkIds.Any(other => Hash(other) == Hash(id)));
            var sameKind = selected.Where(q => q.IsDisease == quirk.IsDisease && q.IsPositive == quirk.IsPositive).ToArray();
            var limit = quirk.IsDisease ? Heroes.InitialQuirkLimits.Diseases :
                quirk.IsPositive == true ? Heroes.InitialQuirkLimits.Positive : Heroes.InitialQuirkLimits.Negative;
            if (limit is null or <= 0) throw new InvalidDataException("Unknown event quirk limit.");
            if (sameKind.Length >= limit) selected.Remove(sameKind[_random.Next(sameKind.Length)]);
            selected.Add(quirk);
        }
        if (upgrade is not null)
        {
            foreach (var positive in new[] { true, false })
            {
                var extra = JsonSupport.ReadInt(upgrade,
                    positive ? "number_of_extra_positive_quirks" : "number_of_extra_negative_quirks") ?? 0;
                if (extra < 0 || extra > 4096) throw new InvalidDataException("Invalid extra recruit quirk count.");
                var limit = positive ? Heroes.InitialQuirkLimits.Positive : Heroes.InitialQuirkLimits.Negative;
                var existing = selected.Count(q => q.IsPositive == positive);
                AddRandom(positive, Math.Min(extra, Math.Max(0, (limit ?? 0) - existing)));
            }
        }
        return selected;

        void AddRandom(bool positive, int count)
        {
            // A later readable definition can restore an ID lookup after a
            // failed file, but cannot restore the missing random pool weights.
            if (count > 0 && !Heroes.RandomInitialQuirksComplete)
                throw new InvalidDataException("Random recruit quirk definitions could not be fully verified.");
            for (var index = 0; index < count; index++)
            {
                // RequiresSaveContext is not a native exclusion: singleton
                // quirks (for example twilight_dreamer) remain random draws
                // when the roster/coach context below permits them.
                var candidates = Heroes.RandomInitialQuirks.Where(q => q.Kind == HeroInitialQuirkKind.Natural &&
                    q.WriteStatus is HeroInitialQuirkWriteStatus.Direct or HeroInitialQuirkWriteStatus.RequiresSaveContext && q.IsPositive == positive &&
                    !q.IsDisease && q.RandomChance > 0 && !selected.Any(chosen => Hash(chosen.Id) == Hash(q.Id)) &&
                    !hero.IncompatibleInitialQuirkIds.Any(id => Hash(id) == Hash(q.Id)) &&
                    !q.IncompatibleQuirkIds.Any(id => selected.Any(chosen => Hash(chosen.Id) == Hash(id))) &&
                    !selected.Any(chosen => chosen.IncompatibleQuirkIds.Any(other => Hash(other) == Hash(q.Id))) &&
                    (q.DefinitionLimit is not > 0 || used.Count(candidate => candidate["quirks"] is JsonObject qs &&
                        qs.Any(pair => Hash(pair.Key) == Hash(q.Id))) < q.DefinitionLimit)).ToArray();
                if (candidates.Length == 0) break;
                var roll = _random.NextDouble() * candidates.Sum(q => q.RandomChance!.Value);
                var chosen = candidates[^1];
                foreach (var candidate in candidates)
                {
                    roll -= candidate.RandomChance!.Value;
                    if (roll < 0) { chosen = candidate; break; }
                }
                selected.Add(chosen);
            }
        }
    }

    private IEnumerable<JsonObject> StagecoachUpgrades()
    {
        var building = OpenResource("campaign/town/buildings/stage_coach/stage_coach.building.json");
        var store = DefinitionRows(building["data"], "stores")
            .Single(store => Hash(JsonSupport.ReadRawString(store, "id")) == Hash("hero_recruit"));
        return DefinitionRows(store["data"]!.AsObject(), "upgraded_recruits_upgrades");
    }

    private int HighestStagecoachLevel(IReadOnlyDictionary<string, JsonObject> saves) =>
        StagecoachUpgrades().Where(upgrade => Purchased(saves, upgrade))
            .Select(upgrade => TownEventSaveEditor.RequiredInt(upgrade, "level")).DefaultIfEmpty(0).Max();

    private static void CopyContents(JsonObject target, JsonObject source)
    {
        target.Clear();
        foreach (var pair in source) target[pair.Key] = pair.Value?.DeepClone();
    }
}
