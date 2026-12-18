using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private JsonObject? ChooseStagecoachUpgrade(IReadOnlyDictionary<string, JsonObject> saves)
    {
        // Existing candidates and the previous raid's guaranteed replacements
        // have already been delivered. Only roll the newly added event slots.
        var choices = StagecoachUpgrades()
            .Where(upgrade => Purchased(saves, upgrade)).ToArray();
        var weights = choices.Select(choice =>
        {
            if (!choice.TryGetPropertyValue("chance", out var chance)) return 0d;
            if (chance is JsonValue value && value.TryGetValue<double>(out var weight) && double.IsFinite(weight) && weight >= 0)
                return weight;
            throw new InvalidDataException(EditorText.Format("TownEvent_InvalidRecruitField", "chance"));
        }).ToArray();
        var roll = _random.NextDouble() * Math.Max(1, weights.Sum());
        for (var index = 0; index < choices.Length; index++)
        {
            roll -= weights[index];
            if (roll < 0) return choices[index];
        }
        return null;
    }

    private HeroClassDefinition ChooseStagecoachClass(IReadOnlyDictionary<string, JsonObject> saves)
    {
        var eligible = EligibleRecruitClasses(saves);
        var deck = JsonSupport.RequireObject(Root(saves, "town"), "buildings", "stage_coach", "store", "hero_recruit", "deck_history_version_0");
        // An exhausted deck can be cleared, including entries for classes outside today's pool.
        foreach (var entry in JsonSupport.SavedObjects(deck))
            if (JsonSupport.ReadInt(entry, "count") is null or < 0)
                throw new InvalidDataException(EditorText.Format("TownEvent_InvalidRecruitField", entry.GetPath() + ".count"));
        int DrawCount(string key) => deck[key] is JsonObject entry ? TownEventSaveEditor.RequiredInt(entry, "count") : 0;

        var options = Root(saves, "game")["profile_options"]?["values"];
        var useDeck = true;
        if (options is not null && options.AsObject().TryGetPropertyValue("deck_based_stage_coach", out var option))
        {
            if (option is JsonArray { Count: 2 } values) option = values[0];
            if (option is not JsonValue value || !value.TryGetValue(out useDeck))
                throw new InvalidDataException(EditorText.Format("TownEvent_InvalidRecruitField", "deck_based_stage_coach"));
        }
        var weights = new double[eligible.Length];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            for (var index = 0; index < eligible.Length; index++)
            {
                var hero = eligible[index];
                var generation = hero.Generation!;
                var cards = generation.CardsInDeck ?? throw new InvalidDataException("Missing hero deck size.");
                foreach (var other in Heroes.HeroClasses.Where(other => other.Id != hero.Id && other.Generation?.IsEnabled == true))
                {
                    var reduction = other.Generation!;
                    // Native 0x140581281 reads the other class's card count
                    // (+0x11D4), not the separately parsed reduction amount.
                    var reductionCards = reduction.CardsInDeck ?? 0;
                    if (Hash(reduction.DeckReductionTarget) == Hash(hero.Id) && cards > reductionCards)
                        cards -= reductionCards;
                }
                var key = Hash(hero.Id).ToString(CultureInfo.InvariantCulture);
                var used = DrawCount(key);
                var chance = generation.CardChance ?? throw new InvalidDataException("Missing hero deck chance.");
                if (cards < 0 || chance < 0 || !double.IsFinite(chance))
                    throw new InvalidDataException("Invalid hero deck.");
                weights[index] = useDeck ? Math.Max(0, cards - used) * chance : 1;
            }
            if (weights.Sum() > 0) break;
            if (attempt == 0) deck.Clear();
        }
        var total = weights.Sum();
        if (!(total > 0) || !double.IsFinite(total)) throw new InvalidDataException(EditorText.Get("TownEvent_NoRecruitClasses"));
        var roll = _random.NextDouble() * total;
        var choice = eligible.Length - 1;
        for (var index = 0; index < eligible.Length; index++)
        {
            roll -= weights[index];
            if (roll < 0) { choice = index; break; }
        }
        var selected = eligible[choice];
        var selectedKey = Hash(selected.Id).ToString(CultureInfo.InvariantCulture);
        deck[selectedKey] = new JsonObject { ["count"] = checked(DrawCount(selectedKey) + 1) };
        return selected;
    }

    private static int ExtraRecruitCount(JsonObject upgrade, string field, int maximum = int.MaxValue)
    {
        if (!upgrade.ContainsKey(field)) return 0;
        return JsonSupport.ReadInt(upgrade, field) is int count && count >= 0 && count <= maximum
            ? count : throw new InvalidDataException(EditorText.Format("TownEvent_InvalidRecruitField", field));
    }

    private (IReadOnlyList<string> Combat, IReadOnlyList<string> Camping) AddExtraRecruitSkills(
        HeroClassDefinition hero, JsonObject skills, JsonObject? upgrade, IReadOnlyList<string> unlockedCombat)
    {
        if (upgrade is null) return ([], []);
        string[] Pick(IEnumerable<string> all, IReadOnlyCollection<string> unlocked, string countKey)
        {
            var count = ExtraRecruitCount(upgrade, countKey);
            return all.Where(id => !unlocked.Contains(id, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal)
                .OrderBy(_ => _random.Next()).Take(count).ToArray();
        }
        var combat = Pick(hero.CombatSkillIds.Where(id =>
                hero.CombatSkillSelection.GetValueOrDefault(id) is not { Visible: false } &&
                (hero.CanSelectCombatSkills == false || hero.CombatSkillSelection.GetValueOrDefault(id) is not { ForceSelection: true })),
            unlockedCombat, "number_of_extra_combat_skills");
        var camping = Pick(hero.ClassCampingSkillIds.Concat(hero.SharedCampingSkillIds),
            JsonSupport.RequireObject(skills, "selected_camping_skills").Select(pair => pair.Key).ToArray(), "number_of_extra_camping_skills");
        // Extra skills are purchased; the native generator does not equip all
        // of them beyond the hero's selected-skill limit.
        return (combat, camping);
    }
}
