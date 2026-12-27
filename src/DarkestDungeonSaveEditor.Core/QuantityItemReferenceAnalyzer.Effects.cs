using System.Text;
using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    private sealed class LootEffect
    {
        public string Loot { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public NativeEffectReferences.Links Links { get; } = new();
    }

    private sealed record LootTrinket(Extracted<SetMember?> Member, string[] Buffs, NativeEffectReferences.Reference[] Triggers);
    private sealed record LootQuirk(uint Id, bool Random, string[]? Buffs, string Path);

    // Escaped strings can fail at GetString, even in syntactically valid JSON.
    // Only selected definitions should surface a malformed reference.
    private static T[]? ReadReferences<T>(IEnumerable<T> values)
    {
        try { return values.ToArray(); }
        catch (InvalidOperationException) { return null; }
    }

    private static List<ContentFileCandidate> FindEffectCandidates(ActiveContentSnapshot content,
        IReadOnlyList<string> prefixes, ContentFileRule rule, Func<string, IReadOnlyList<string>, bool, bool> accepts,
        string label, ContentFileResolution resolution)
    {
        var candidates = new List<ContentFileCandidate>();
        foreach (var source in content.Sources)
        {
            try
            {
                var paths = ContentFileDiscovery.EnumerateQuery(source, prefixes, resolution, label,
                    path => accepts(path, prefixes, source.Kind is "local" or "workshop"), null, [rule]);
                candidates.AddRange(paths.Select(path => new ContentFileCandidate(source, path)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                resolution.Fail(EditorText.Format("ItemUsage_ListEffects", source.Directory, EditorText.ReadError(error)));
            }
        }
        return candidates;
    }

    private sealed partial class RaidInputs(ActiveContentSnapshot content)
    {
        private readonly IReadOnlyList<string> prefixes = ContentFileOverlay.GetEnabledDlcPrefixes(content.Sources);
        private readonly List<string> graphIssues = [];
        private readonly Dictionary<uint, LootEffect> effects = [];
        private bool complete = true;

        // Decide before scanning actors and curios whether their links can
        // lead to loot. An unreadable effect file still requires analysis.
        internal static RaidInputs? CreateIfNeeded(ActiveContentSnapshot content)
        {
            var raid = new RaidInputs(content);
            raid.ReadEffects();
            return raid.complete && raid.effects.Values.All(effect => effect.Loot.Length == 0) ? null : raid;
        }

        private void ReadEffects()
        {
            foreach (var file in Files("effects", "*darkest", NativeResourceFileRules.IsEffectFile, effects: true)) Read(file, () =>
            {
                foreach (var (kind, body) in NativeDarkestReader.ReadRecords(file.Path))
                {
                    if (kind != "effect") continue;
                    var id = NativeJsonReader.BoundedCString(NativeDarkestReader.ReadString(body, ".name") ?? "", 63);
                    if (id.Length == 0) continue;
                    var hash = NativeResourceIdentity.HashCString(id);
                    if (!effects.TryGetValue(hash, out var effect)) effects[hash] = effect = new();
                    // RVA 0x4F0D38 clears this buffer before every record, including
                    // duplicate IDs. Omitted and explicit empty gain_loot both clear.
                    effect.Loot = NativeJsonReader.BoundedCString(NativeDarkestReader.ReadString(body, ".gain_loot") ?? "", 31);
                    effect.Source = file.RelativePath;
                    effect.Links.Append(NativeEffectReferences.Links.Read(body));
                }
            });
        }

        private IReadOnlyList<EffectiveContentFile> Files(string directory, string pattern,
            Func<string, IReadOnlyList<string>, bool, bool> accepts, bool effects = false)
        {
            var resolution = new ContentFileResolution(graphIssues);
            var candidates = FindEffectCandidates(content, prefixes, new(directory, pattern), accepts, "Effect loot", resolution);
            var result = effects ? NativeContentFileResolver.ResolveEffectFiles(candidates, content.Sources, "Effect loot", resolution)
                : NativeContentFileResolver.Resolve(candidates, content.Sources, "Effect loot", resolution);
            complete &= resolution.OrderKnown;
            return result;
        }

        private void Read(EffectiveContentFile file, Action action)
        {
            try { action(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or InvalidOperationException or EncoderFallbackException or DecoderFallbackException)
            {
                complete = false;
                graphIssues.Add(EditorText.Format("Resource_ReadFailed", file.Path, EditorText.JsonReadError(error)));
            }
        }

        private Dictionary<uint, T> JsonLibrary<T>(string directory, Func<string, IReadOnlyList<string>, bool, bool> accepts,
            string arrayName, Func<JsonElement, string, T> extract, bool first, out bool libraryComplete,
            Func<JsonElement, bool>? admitted = null, List<T>? declarations = null)
        {
            var priorComplete = complete;
            complete = true;
            var entries = new Dictionary<uint, T>();
            foreach (var file in Files(directory, "*json", accepts)) Read(file, () =>
            {
                using var document = NativeJsonReader.OpenDefinitionLibrary(file.Path);
                if (document is null) return;
                var root = document.RootElement;
                if (!NativeJsonReader.TryGetProperty(root, arrayName, out var array) || array.ValueKind != JsonValueKind.Array)
                    throw new JsonException(EditorText.Format("ItemUsage_MissingArray", arrayName));
                foreach (var entry in array.EnumerateArray())
                {
                    var id = NativeJsonReader.ReadCString(entry, "id");
                    if (id.Length == 0) continue;
                    if (admitted is not null && !admitted(entry)) continue;
                    var hash = NativeResourceIdentity.HashCString(id);
                    if (first && entries.ContainsKey(hash)) continue;
                    var definition = extract(entry, file.Path);
                    declarations?.Add(definition);
                    entries[hash] = definition;
                }
            });
            libraryComplete = complete;
            complete &= priorComplete;
            return entries;
        }

        internal bool ResolveLoot(Dictionary<string, List<string>> lootRoots,
            Dictionary<string, List<string>> uncertainRoots, List<string> issues)
        {
            T[] SelectedReferences<T>(T[]? references, string path)
            {
                if (references is not null) return references;
                complete = false;
                graphIssues.Add(EditorText.Format("Resource_ReadFailed", path, EditorText.Get("Resource_InvalidJsonText")));
                return [];
            }

            var foundLoot = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var unverifiedLoot = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            static IEnumerable<string> Ids(JsonElement node, string key) => NativeJsonReader.Array(node, key)
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => NativeJsonReader.CString(value.GetString()!));
            var queue = new Queue<(bool Buff, string Id, bool Combat, bool Verified)>();
            void Buff(string id, bool verified = true) { if (id.Length > 0) queue.Enqueue((true, id, true, verified)); }
            void Reference(NativeEffectReferences.Reference reference, bool verified = true)
            {
                if (reference.Id.Length > 0)
                    queue.Enqueue((reference.Buff, reference.Id, reference.Buff || reference.Combat, verified));
            }
            // Preserve the existing quantity policy when no effective gain_loot
            // participates. An unresolved Mod can invalidate an observed graph,
            // but must not change unrelated legacy-only catalogs.
            complete &= !ActiveContentResolver.HasUnresolvedSources(content);
            var buffs = JsonLibrary("shared/buffs", NativeResourceFileRules.IsBuffFile, "buffs",
                (entry, _) => ReadReferences(NativeEffectReferences.BuffTriggers(entry)), first: false, out var buffsComplete);
            var sharedComplete = complete;
            var heroes = TrinketHeroDependencies.Load(content, graphIssues);
            complete &= heroes.IsComplete;
            var quirkDeclarations = new List<LootQuirk>();
            _ = JsonLibrary("shared/quirk", NativeResourceFileRules.IsQuirkFile, "quirks",
                (entry, path) => new LootQuirk(NativeResourceIdentity.HashCString(NativeJsonReader.ReadCString(entry, "id")),
                    NativeJsonReader.TryGetProperty(entry, "random_chance", out var chance) &&
                    chance.ValueKind == JsonValueKind.Number && chance.TryGetSingle(out var value) && value > 0 && float.IsFinite(value),
                    ReadReferences(Ids(entry, "buffs")), path), first: false,
                out var quirksComplete, declarations: quirkDeclarations);
            var quirkGroups = quirkDeclarations.GroupBy(entry => entry.Id).ToArray();
            // Random acquisition returns the actual definition pointer. ID-based
            // save/effect/evolution lookups select the last object instead.
            var obtainableQuirkActOuts = quirkGroups.Where(group => group.Count() == 1 || group.First().Random)
                .Select(group => group.Key).ToHashSet();
            var townEvents = JsonLibrary("campaign/town_events", NativeResourceFileRules.IsTownEventFile, "events",
                (row, _) => NativeJsonReader.Array(row, "data")
                    .Where(entry => NativeResourceIdentity.HashCString(NativeJsonReader.ReadBoundedString(entry, "type", 63)) ==
                                    NativeResourceIdentity.HashCString("embark_party_buff"))
                    .Select(entry => NativeJsonReader.ReadCString(entry, "string_data")).ToArray(),
                first: true, out var eventsComplete);
            var sources = new LootBuffSources(content, graphIssues);
            var trinkets = JsonLibrary("trinkets", NativeResourceFileRules.IsTrinketFile, "entries",
                (entry, _) => new LootTrinket(sources.ReadMember(entry),
                    Ids(entry, "buffs").ToArray(), NativeEffectReferences.TrinketTriggers(entry).ToArray()), first: true, out var trinketsComplete, entry =>
            {
                // Native admission precedes first-ID selection. A discarded earlier
                // entry must not shadow a later valid one.
                if (NativeJsonReader.Array(entry, "hero_class_requirements").Any(value =>
                        value.ValueKind != JsonValueKind.String || heroes.Contains(value.GetString()!) == false)) return false;
                var required = NativeJsonReader.Array(entry, "buffs").ToArray();
                if (required.Any(value => value.ValueKind != JsonValueKind.String)) complete = false;
                return !buffsComplete || !Ids(entry, "buffs").Any(id => !buffs.ContainsKey(NativeResourceIdentity.HashCString(id)));
            });
            var availableCamping = new HashSet<uint>();
            var camping = JsonLibrary("raid/camping", NativeResourceFileRules.IsCampingSkillFile, "skills",
                (skill, path) => (Path: path, References: ReadReferences(NativeEffectReferences.Camping(skill))),
                first: true, out var campingComplete, skill =>
            {
                // Each declaration grants class access, but runtime lookup uses the
                // first stored skill record (the same rule as HeroClassCatalog).
                if (Ids(skill, "hero_classes").Any(id => heroes.Contains(id) != false))
                    availableCamping.Add(NativeResourceIdentity.HashCString(NativeJsonReader.ReadCString(skill, "id")));
                return true;
            });
            complete &= ActorIssues.Count == 0;
            graphIssues.AddRange(ActorIssues);
            foreach (var (link, verified) in Actors) Reference(link, verified);
            foreach (var entry in quirkGroups.SelectMany(group => group.Where(quirk => quirk.Random).Append(group.Last())))
                foreach (var id in SelectedReferences(entry.Buffs, entry.Path)) Buff(id, quirksComplete);
            foreach (var ids in townEvents.Values)
                foreach (var id in ids) Buff(id, eventsComplete);
            foreach (var entry in trinkets.Values)
            {
                foreach (var id in entry.Buffs) Buff(id, trinketsComplete && heroes.IsComplete);
                foreach (var reference in entry.Triggers) Reference(reference, trinketsComplete && heroes.IsComplete);
            }
            // A failed source library prevents an unused-item verdict, but cannot
            // invalidate independent roots. Each new source family carries its
            // own certainty; shared Effect/Buff provider failures still affect all.
            var sourcesComplete = sources.Read(this, heroes, trinkets, trinketsComplete, Buff);
            sourcesComplete &= sources.ReadRuntime(this, heroes, obtainableQuirkActOuts, quirksComplete, buffs, Reference);
            foreach (var (id, skill) in camping)
            {
                if (!availableCamping.Contains(id)) continue;
                foreach (var reference in SelectedReferences(skill.References, skill.Path))
                    Reference(reference, campingComplete && heroes.IsComplete);
            }
            var visited = new HashSet<(bool Buff, uint Id, bool Combat, bool Verified)>();
            while (queue.TryDequeue(out var next))
            {
                var hash = NativeResourceIdentity.HashCString(next.Id);
                if (!visited.Add((next.Buff, hash, next.Combat, next.Verified))) continue;
                if (next.Buff)
                {
                    if (!buffs.TryGetValue(hash, out var buff)) continue;
                    if (buff is null)
                    {
                        complete = false;
                        graphIssues.Add(EditorText.Format("Inventory_InvalidBuffTrigger", next.Id));
                        continue;
                    }
                    foreach (var reference in buff) Reference(reference, next.Verified);
                }
                else if (effects.TryGetValue(hash, out var effect))
                {
                    if (next.Combat && effect.Loot.Length > 0)
                        AddEvidence(next.Verified ? foundLoot : unverifiedLoot, effect.Loot,
                            $"{effect.Source}: gain_loot {effect.Loot}" + (next.Verified ? "" : " (unverified source or activation)"));
                    foreach (var reference in effect.Links.Targets()) Reference(reference, next.Verified);
                }
            }
            issues.AddRange(graphIssues);
            foreach (var pair in foundLoot)
                foreach (var evidence in pair.Value) AddEvidence(sharedComplete ? lootRoots : uncertainRoots, pair.Key, evidence);
            foreach (var pair in unverifiedLoot)
                foreach (var evidence in pair.Value) AddEvidence(uncertainRoots, pair.Key, evidence);
            return complete && sourcesComplete;
        }
    }
}
