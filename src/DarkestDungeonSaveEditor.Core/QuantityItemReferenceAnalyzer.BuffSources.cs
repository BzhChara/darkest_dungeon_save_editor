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
        var sources = new LootBuffSources(content, []);
        var entries = read(sources);
        if (!sources.IsComplete) return new Dictionary<uint, string[]>();
        return entries.Where(pair => pair.Value.Issues.Count == 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value);
    }

    // Potential sources in effective content, not a simulation of the current
    // party, purchased districts or random trait generation.
    private sealed partial class LootBuffSources(ActiveContentSnapshot content, List<string> issues)
    {
        private int failures;
        internal bool IsComplete => failures == 0;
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
                if (!trinketsComplete || !heroes.IsComplete) Incomplete(EditorText.Get("ItemUsage_Set"));
                ReadSets(heroes, trinkets, add);
            });
            Source(add =>
            {
                if (!heroes.IsComplete) Incomplete(EditorText.Get("ItemUsage_District"));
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
            issues.Add(EditorText.Format("ItemUsage_EffectSource", CatalogIssueCode.DiscoveryMessage(reason)));
        }

        private IEnumerable<JsonElement> Documents(string directory,
            Func<string, IReadOnlyList<string>, bool, bool> accepts, bool additive = false, bool allowEmpty = false)
        {
            foreach (var file in SourceFiles(directory, "*json", accepts, additive))
            {
                JsonDocument? document;
                try { document = NativeJsonReader.OpenDefinition(file.Path, allowEmpty); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                { Incomplete(EditorText.Format("Resource_ReadFailed", file.Path, EditorText.JsonReadError(error))); continue; }
                if (document is null) continue;
                using (document)
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                    { Incomplete(EditorText.Format("Resource_ReadFailed", file.Path, EditorText.Get("Resource_InvalidRoot"))); continue; }
                    yield return document.RootElement;
                }
            }
        }

        private IReadOnlyList<EffectiveContentFile> SourceFiles(string directory, string pattern,
            Func<string, IReadOnlyList<string>, bool, bool> accepts, bool additive = false)
        {
            var resolution = new ContentFileResolution(issues);
            var candidates = FindEffectCandidates(content, prefixes, new(directory, pattern), accepts, "Effect loot sources", resolution);
            var files = additive
                ? NativeContentFileResolver.ResolveAdditiveFiles(candidates, content.Sources, "Effect loot sources", resolution)
                : NativeContentFileResolver.Resolve(candidates, content.Sources, "Effect loot sources", resolution);
            if (!resolution.OrderKnown) failures++;
            return files;
        }

        private IEnumerable<JsonElement> Array(JsonElement node, string key, bool required = false)
        {
            if (!NativeJsonReader.TryGetProperty(node, key, out var value))
            {
                if (required) Incomplete(EditorText.Format("ItemUsage_MissingArray", key));
                return [];
            }
            if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray();
            Incomplete(EditorText.Format("ItemUsage_InvalidArray", key));
            return [];
        }

        private string Text(JsonElement node, string key, int? bytes = null, bool required = false)
        {
            if (!NativeJsonReader.TryGetProperty(node, key, out var value))
            {
                if (required) Incomplete(EditorText.Format("ItemUsage_MissingString", key));
                return "";
            }
            if (value.ValueKind == JsonValueKind.String) return String(value, bytes);
            Incomplete(EditorText.Format("ItemUsage_InvalidString", key));
            return "";
        }

        private string Bound(string text, int? bytes)
        {
            try { return bytes is { } limit ? NativeJsonReader.BoundedCString(text, limit) : NativeJsonReader.CString(text); }
            catch (Exception error) when (error is EncoderFallbackException or DecoderFallbackException)
            { Incomplete(EditorText.JsonReadError(error)); return ""; }
        }

        private string String(JsonElement value, int? bytes)
        {
            // JsonDocument can retain an escaped unpaired surrogate; decoding
            // that string fails later than parsing the document itself.
            try { return Bound(value.GetString()!, bytes); }
            catch (InvalidOperationException error) { Incomplete(EditorText.JsonReadError(error)); return ""; }
        }

        private IEnumerable<string> Strings(JsonElement node, string key, int? bytes = null)
        {
            foreach (var value in Array(node, key))
            {
                if (value.ValueKind != JsonValueKind.String) { Incomplete(EditorText.Format("ItemUsage_InvalidElement", key)); continue; }
                yield return String(value, bytes);
            }
        }

        private Dictionary<uint, Extracted<T>> Library<T>(IEnumerable<JsonElement> documents,
            string array, Func<JsonElement, T> extract, int? idBytes = null)
        {
            // Native trait and set loaders contribute no rows when the member is absent.
            var requireArray = array is not ("traits" or "sets");
            var result = new Dictionary<uint, Extracted<T>>();
            foreach (var document in documents)
                foreach (var entry in Array(document, array, required: requireArray))
                {
                    var id = Text(entry, "id", idBytes, required: true);
                    if (id.Length > 0) result[NativeResourceIdentity.HashCString(id)] = Extract(() => extract(entry));
                    else Incomplete(EditorText.Format("ItemUsage_EmptyId", array));
                }
            return result;
        }

        internal Extracted<SetMember?> ReadMember(JsonElement entry) => Extract<SetMember?>(() =>
        {
            var id = NativeResourceIdentity.HashCString(Text(entry, "set_id"));
            if (id == 0) return null;
            return new SetMember(id, Strings(entry, "hero_class_requirements").Select(NativeResourceIdentity.HashCString).ToHashSet());
        });

        private IEnumerable<JsonElement> TraitDocuments() =>
            Documents("shared/trait", NativeResourceFileRules.IsTraitFile, allowEmpty: true);

        internal Dictionary<uint, Extracted<string[]>> TraitLibrary() =>
            Library(TraitDocuments(), "traits", row => Strings(row, "buff_ids").ToArray());

        internal Dictionary<uint, Extracted<string[]>> SetLibrary() =>
            Library(Documents("trinkets", NativeResourceFileRules.IsTrinketSetFile, allowEmpty: true),
                "sets", row => Strings(row, "buffs").ToArray());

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
                    else Incomplete(EditorText.Get("ItemUsage_BuildingName"));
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
                        if (!heroes.Ids.IsSubsetOf(raid.HeroIds)) Incomplete(EditorText.Get("ItemUsage_DistrictTags"));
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
