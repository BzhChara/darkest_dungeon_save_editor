using System.Text;
using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    private sealed record Extracted<T>(T Value, List<string> Issues);
    private sealed record SetMember(uint Set, HashSet<uint> Classes);

    // The roster only needs the winning Buff lists for currently assigned traits and sets.
    internal static IReadOnlyDictionary<uint, string[]> ReadEquippedSetDefinitions(ActiveContentSnapshot content) =>
        ReadRosterLibrary(content, sources => sources.SetLibrary());

    internal static IReadOnlyDictionary<uint, string[]> ReadAfflictionDefinitions(ActiveContentSnapshot content) =>
        ReadRosterLibrary(content, sources => sources.TraitLibrary());

    private static IReadOnlyDictionary<uint, string[]> ReadRosterLibrary(ActiveContentSnapshot content,
        Func<LootBuffSources, Dictionary<uint, Extracted<string[]>>> read)
    {
        var issues = new List<string>();
        var entries = read(new LootBuffSources(content, issues));
        if (issues.Count != 0) return new Dictionary<uint, string[]>();
        return entries.Where(pair => pair.Value.Issues.Count == 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value);
    }

    // Potential sources in effective content, not a simulation of the current
    // party, purchased districts or random trait generation.
    private sealed partial class LootBuffSources(ActiveContentSnapshot content, List<string> issues)
    {
        private int failures;
        private readonly IReadOnlyList<string> prefixes = ContentFileOverlay.GetEnabledDlcPrefixes(content.Sources);

        internal bool Read(RaidInputs raid, TrinketHeroDependencies heroes,
            IReadOnlyDictionary<uint, LootTrinket> trinkets, bool trinketsComplete, Action<string, bool> buff)
        {
            void Source(Action<Action<string>> read)
            {
                var priorFailures = failures;
                var roots = new List<string>();
                read(roots.Add);
                foreach (var id in roots) buff(id, failures == priorFailures);
            }
            // 0x51B5F0 appends traits; runtime lookup at 0x4833E0 keeps the
            // last matching hash. is_generated only controls the random pool,
            // not application of an already assigned trait.
            Source(add =>
            {
                foreach (var trait in TraitLibrary().Values)
                    foreach (var id in Use(trait)) add(id);
            });
            Source(add =>
            {
                if (!trinketsComplete || !heroes.IsComplete) Incomplete("Set admission has incomplete trinket/hero dependencies.");
                ReadSets(heroes, trinkets, add);
            });
            Source(add =>
            {
                if (!heroes.IsComplete) Incomplete("District rewards have incomplete hero dependencies.");
                ReadDistricts(raid, heroes, add);
            });
            return failures == 0;
        }

        // Extract while the file is open. Only the winning, applicable payload
        // contributes diagnostics, just as when lookup preceded field parsing.
        private List<string>? pendingIssues;

        private Extracted<T> Extract<T>(Func<T> read)
        {
            var parent = pendingIssues;
            pendingIssues = [];
            try { return new(read(), pendingIssues); }
            finally { pendingIssues = parent; }
        }

        private T Use<T>(Extracted<T> entry)
        {
            foreach (var issue in entry.Issues) Incomplete(issue);
            return entry.Value;
        }

        private void Incomplete(string reason)
        {
            if (pendingIssues is not null) { pendingIssues.Add(reason); return; }
            failures++;
            issues.Add("Effect loot sources could not be verified: " + CatalogIssueCode.DiscoveryMessage(reason));
        }

        private IEnumerable<JsonElement> Documents(string directory,
            Func<string, IReadOnlyList<string>, bool, bool> accepts, bool additive = false)
        {
            foreach (var file in SourceFiles(directory, "*json", accepts, additive))
            {
                JsonDocument document;
                try { document = NativeJsonReader.OpenDefinition(file.Path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                { Incomplete($"{file.Path}: {error.Message}"); continue; }
                using (document)
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                    { Incomplete($"{file.Path}: Expected an object."); continue; }
                    yield return document.RootElement;
                }
            }
        }

        private IReadOnlyList<EffectiveContentFile> SourceFiles(string directory, string pattern,
            Func<string, IReadOnlyList<string>, bool, bool> accepts, bool additive = false)
        {
            var candidates = new List<ContentFileCandidate>();
            foreach (var source in content.Sources)
            {
                if (!Directory.Exists(source.Directory)) Incomplete(source.Directory);
                try
                {
                    var priorIssues = issues.Count;
                    candidates.AddRange(ContentFileDiscovery.EnumerateQuery(source, prefixes, issues, "Effect loot sources",
                        path => accepts(path, prefixes, source.Kind is "local" or "workshop"), new ContentFileRule(directory, pattern))
                        .Select(path => new ContentFileCandidate(source, path)));
                    failures += issues.Count - priorIssues;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Incomplete($"{source.Directory}: {error.Message}"); }
            }
            var resolutionIssues = new List<string>();
            var files = additive
                ? NativeContentFileResolver.ResolveAdditiveFiles(candidates, content.Sources, "Effect loot sources", resolutionIssues)
                : NativeContentFileResolver.Resolve(candidates, content.Sources, "Effect loot sources", resolutionIssues);
            failures += resolutionIssues.Count;
            issues.AddRange(resolutionIssues);
            return files;
        }

        private IEnumerable<JsonElement> Array(JsonElement node, string key, bool required = false)
        {
            if (!NativeJsonReader.TryGetProperty(node, key, out var value))
            {
                if (required) Incomplete($"Missing {key} array.");
                return [];
            }
            if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray();
            Incomplete($"Invalid {key} array.");
            return [];
        }

        private string Text(JsonElement node, string key, int? bytes = null, bool required = false)
        {
            if (!NativeJsonReader.TryGetProperty(node, key, out var value))
            {
                if (required) Incomplete($"Missing {key} string.");
                return "";
            }
            if (value.ValueKind == JsonValueKind.String) return String(value, bytes);
            Incomplete($"Invalid {key} string.");
            return "";
        }

        private string Bound(string text, int? bytes)
        {
            try { return bytes is { } limit ? NativeJsonReader.BoundedCString(text, limit) : NativeJsonReader.CString(text); }
            catch (Exception error) when (error is EncoderFallbackException or DecoderFallbackException)
            { Incomplete(error.Message); return ""; }
        }

        private string String(JsonElement value, int? bytes)
        {
            // JsonDocument can retain an escaped unpaired surrogate; decoding
            // that string fails later than parsing the document itself.
            try { return Bound(value.GetString()!, bytes); }
            catch (InvalidOperationException error) { Incomplete(error.Message); return ""; }
        }

        private IEnumerable<string> Strings(JsonElement node, string key, int? bytes = null)
        {
            foreach (var value in Array(node, key))
            {
                if (value.ValueKind != JsonValueKind.String) { Incomplete($"Invalid {key} element."); continue; }
                yield return String(value, bytes);
            }
        }

        private Dictionary<uint, Extracted<T>> Library<T>(string directory,
            Func<string, IReadOnlyList<string>, bool, bool> accepts, string array, Func<JsonElement, T> extract, int? idBytes = null)
        {
            var result = new Dictionary<uint, Extracted<T>>();
            foreach (var document in Documents(directory, accepts))
                foreach (var entry in Array(document, array, required: true))
                {
                    var id = Text(entry, "id", idBytes, required: true);
                    if (id.Length > 0) result[NativeResourceIdentity.HashCString(id)] = Extract(() => extract(entry));
                    else Incomplete($"Empty {array} identity.");
                }
            return result;
        }

        internal Extracted<SetMember?> ReadMember(JsonElement entry) => Extract<SetMember?>(() =>
        {
            var id = NativeResourceIdentity.HashCString(Text(entry, "set_id"));
            if (id == 0) return null;
            return new SetMember(id, Strings(entry, "hero_class_requirements").Select(NativeResourceIdentity.HashCString).ToHashSet());
        });

        internal Dictionary<uint, Extracted<string[]>> TraitLibrary() =>
            Library("shared/trait", NativeResourceFileRules.IsTraitFile, "traits", row => Strings(row, "buff_ids").ToArray());

        internal Dictionary<uint, Extracted<string[]>> SetLibrary() =>
            Library("trinkets", NativeResourceFileRules.IsTrinketSetFile, "sets", row => Strings(row, "buffs").ToArray());

        private void ReadSets(TrinketHeroDependencies heroes, IReadOnlyDictionary<uint, LootTrinket> trinkets, Action<string> buff)
        {
            // 0x501444 replaces the complete hash-keyed set payload, including
            // an omitted/empty Buff list. Entry admission/first-ID selection
            // has already run in the trinket consumer.
            var sets = SetLibrary();
            var members = new Dictionary<uint, List<HashSet<uint>>>();
            foreach (var entry in trinkets.Values)
            {
                if (Use(entry.Member) is not { } member) continue;
                if (!members.TryGetValue(member.Set, out var list)) members[member.Set] = list = [];
                list.Add(member.Classes);
            }
            foreach (var (id, set) in sets)
            {
                if (!members.TryGetValue(id, out var list)) continue;
                // 0x481C95 excludes the same trinket identity, then compares
                // set IDs. Two copies of one item cannot activate a set.
                var applicable = heroes.Ids.Any(hero => list.Count(required => required.Count == 0 || required.Contains(hero)) >= 2);
                if (!applicable) continue;
                foreach (var name in Use(set)) buff(name);
            }
        }

        private IEnumerable<T> Districts<T>(Func<JsonElement, T> extract, bool rejectEmptyName)
        {
            var buildings = new Dictionary<string, Extracted<T>>(StringComparer.Ordinal);
            foreach (var document in Documents("campaign/town/districts", NativeResourceFileRules.IsDistrictFile, additive: true))
            {
                // 0x566293 ORs enabled across files but still loads every
                // building. Existing built districts apply their hero Buffs
                // at 0x5632AB/0x5633F0 without this UI-enable gate.
                foreach (var building in Array(document, "buildings", required: true))
                {
                    // 0x4527B6 bounds the name, strcmp groups it; 0x567030
                    // clears the previous runtime payload before replacing it.
                    var name = Text(building, "name", 127, required: true);
                    if (name.Length > 0 || !rejectEmptyName) buildings[name] = Extract(() => extract(building));
                    else Incomplete("Empty district building name.");
                }
            }
            return buildings.Values.Select(Use);
        }

        private void ReadDistricts(RaidInputs raid, TrinketHeroDependencies heroes, Action<string> buff)
        {
            foreach (var issue in raid.TagIssues) Incomplete(issue);
            var buildings = Districts(building =>
            {
                var ids = new List<string>();
                foreach (var entry in Array(building, "buff_list"))
                {
                    if (NativeResourceIdentity.HashCString(Text(entry, "type", 511, required: true)) !=
                        NativeResourceIdentity.HashCString("DistrictHeroBuffData")) continue;
                    // Storage tokens are 127 bytes (0x450580); consumers copy
                    // them into 63-byte buffers before tag/Buff hash lookup.
                    var required = Strings(entry, "hero_type_tags", 63).Select(NativeResourceIdentity.HashCString).ToArray();
                    var applicable = heroes.Ids.Count > 0 && (required.Length == 0 || required.Any(raid.Tags.Contains));
                    if (!applicable)
                    {
                        if (!heroes.Ids.IsSubsetOf(raid.HeroIds)) Incomplete("District hero tags have missing canonical definitions.");
                        continue;
                    }
                    ids.AddRange(Strings(entry, "buff_list", 63));
                }
                return ids;
            }, rejectEmptyName: true);
            foreach (var building in buildings)
                foreach (var id in building) buff(id);
        }
    }
}
