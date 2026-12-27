using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

public static class TrinketCatalog
{
    private static readonly string[] TransformFieldNames =
    [
        "transform_on_quest_complete",
        "transform_on_wearer_killed",
        "transform_on_trigger_limit_exhausted"
    ];

    private static readonly string[] StatefulFieldNames =
    [
        "quest_uses",
        "quest_progressive_art",
        "trigger_limit",
        "trigger_progressive_art",
        "transform_on_trigger_limit_exhausted",
        "destroy_on_triggers_exhausted",
        "blocks_other_slot_trigger_expend",
        "blocks_other_slot_quest_uses_expend",
        "on_quest_complete_additional_effects"
    ];

    public static TrinketCatalogResult Load(ActiveContentSnapshot activeContent)
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        using var buildScope = CatalogBuild.BeginIfNeeded();
        var issues = new List<string>();
        var definitions = LoadDefinitions(activeContent, issues);
        var localization = ContentLocalizationCatalog.Load(
            activeContent,
            definitions.Select(definition => definition.Id).SelectMany(ContentLocalizationCatalog.GetTrinketKeys));
        issues.AddRange(localization.Issues);

        var merged = definitions.Select(definition => definition with
            {
                LocalizedName = localization.GetTrinketName(definition.Id),
                LocalizedSource = ContentSourceLabelFormatter.Create(
                    definition.Source,
                    definition.AllSources,
                    activeContent.Sources,
                    useDeclaredEffectiveSource: true)
            })
            .OrderBy(definition => definition.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var definition in merged.Where(item => item.SaveIdentityIssue.Length > 0))
            issues.Add($"Trinket '{definition.Id}' ({definition.SourcePath}): {definition.SaveIdentityIssue}");
        var storageCatalog = TrinketStorageCatalog.Load(activeContent);
        issues.AddRange(storageCatalog.Issues);
        return new TrinketCatalogResult(
            merged,
            storageCatalog.Storage,
            issues.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    // Saved rewards use the same admission and first-ID rules, but need neither
    // the storage configuration nor translations for every trinket.
    internal static IReadOnlyList<TrinketDefinition> LoadDefinitions(ActiveContentSnapshot activeContent, List<string> issues)
    {
        var definitions = new List<TrinketDefinition>();
        var fileCandidates = new List<ContentFileCandidate>();
        var heroes = TrinketHeroDependencies.Load(activeContent, issues);
        var buffs = TrinketBuffDependencies.Load(activeContent, issues);
        var enabledDlcPrefixes = ContentFileOverlay.GetEnabledDlcPrefixes(activeContent.Sources);
        foreach (var source in activeContent.Sources.OrderBy(item => item.LoadOrder))
        {
            foreach (var path in ContentFileDiscovery.EnumerateDefinitions(source, enabledDlcPrefixes, issues,
                "trinkets", "json", "Trinket file", NativeResourceFileRules.IsTrinketFile, StringComparer.OrdinalIgnoreCase))
            {
                fileCandidates.Add(new ContentFileCandidate(source, path));
            }
        }

        var resolutionIssues = new List<string>();
        var files = NativeContentFileResolver.Resolve(fileCandidates, activeContent.Sources, "Trinket definition", resolutionIssues);
        issues.AddRange(resolutionIssues);
        var reads = new OrderedDefinitionReadState<uint>(firstMatch: true, orderKnown: resolutionIssues.Count == 0);
        foreach (var file in files)
        {
            ScanFile(file, heroes, buffs, definitions, issues, reads);
        }

        return definitions.GroupBy(definition => NativeResourceIdentity.HashCString(definition.Id))
            .Select(group =>
            {
                var winner = MergeDefinitions(group.ToArray());
                if (!reads.IsVerified(group.Key)) return winner with { HasProviderConflict = true, Source = "unresolved" };
                if (!winner.HasProviderConflict && NativeResourceIdentity.DescribeHashResolution(
                        group, winner, item => item.Id, item => item.SourcePath, "Catalog_TrinketHashResolution") is { } notice)
                    issues.Add(notice);
                return winner;
            })
            .ToArray();
    }

    private static void ScanFile(
        EffectiveContentFile file,
        TrinketHeroDependencies heroes,
        TrinketBuffDependencies buffs,
        List<TrinketDefinition> definitions,
        List<string> issues,
        OrderedDefinitionReadState<uint> reads)
    {
        var path = file.Path;
        try
        {
            using var document = NativeJsonReader.OpenDefinitionLibrary(path);
            if (document is null) return;
            var root = document.RootElement;
            if (!NativeJsonReader.TryGetProperty(root, "entries", out var entries) ||
                entries.ValueKind != JsonValueKind.Array)
            {
                reads.RecordFailure();
                issues.Add($"Trinket file has no entries array: {path}");
                return;
            }

            var sourcesFor = file.BuildDefinitionSourceLookup(provider => ReadTrinketIds(provider.Path));
            var parsed = new List<TrinketDefinition>();
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !NativeJsonReader.TryGetProperty(entry, "id", out var idNode) ||
                    idNode.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var id = idNode.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                // Native references use full C-string hashes, not literal names.
                // Every required class must be present in the actor table.
                var heroRequirements = NativeJsonReader.Array(entry, "hero_class_requirements").ToArray();
                var heroStates = heroRequirements
                    .Select(value => value.ValueKind == JsonValueKind.String ? heroes.Contains(value.GetString()!) : false)
                    .ToArray();
                if (heroStates.Contains(false))
                {
                    var reasons = new List<string>();
                    var missingHeroes = heroRequirements
                        .Where((value, index) => value.ValueKind == JsonValueKind.String && heroStates[index] == false)
                        .Select(value => value.GetString()!).Distinct(StringComparer.Ordinal).ToArray();
                    if (missingHeroes.Length > 0)
                        reasons.Add(EditorText.Format("TrinketCatalog_MissingHeroClasses",
                            string.Join(", ", missingHeroes.Select(value => $"'{value}'"))));
                    if (heroRequirements.Any(value => value.ValueKind != JsonValueKind.String))
                        reasons.Add(EditorText.Get("TrinketCatalog_InvalidHeroRequirements"));
                    issues.Add(EditorText.Format("TrinketCatalog_IgnoredDefinition", id, string.Join("; ", reasons), path));
                    continue;
                }

                // The native loader discards entries with missing ordinary Buffs
                // before first-ID selection. An unreadable dependency is unknown,
                // so retain the candidate as read-only instead of choosing a later ID.
                var buffRequirements = NativeJsonReader.Array(entry, "buffs").ToArray();
                var buffStates = buffRequirements
                    .Select(value => value.ValueKind == JsonValueKind.String ? buffs.Contains(value.GetString()!) : null)
                    .ToArray();
                if (buffStates.Contains(false))
                {
                    var missingBuffs = buffRequirements.Where((_, index) => buffStates[index] == false)
                        .Select(value => value.GetString()!).Distinct(StringComparer.Ordinal);
                    issues.Add(EditorText.Format("TrinketCatalog_IgnoredDefinition", id,
                        EditorText.Format("TrinketCatalog_MissingBuffs", string.Join(", ", missingBuffs.Select(value => $"'{value}'"))), path));
                    continue;
                }
                var unresolvedBuffs = buffStates.Contains(null);
                if (unresolvedBuffs)
                    issues.Add($"Trinket '{id}' Buff dependencies could not be verified and are read-only: {path}");
                var unresolvedHeroes = heroStates.Contains(null);
                if (unresolvedHeroes)
                    issues.Add($"Trinket '{id}' hero dependencies could not be verified and are read-only: {path}");
                var unresolvedDependencies = unresolvedBuffs || unresolvedHeroes;

                var statefulFields = StatefulFieldNames
                    .Where(name => NativeJsonReader.TryGetProperty(entry, name, out _))
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                // 0x1404F3D7D / 0x1404F4012: optional signed Int32 fields.
                // A wrong-typed first member leaves the native default (-1);
                // zero is a real count, and later duplicate members are ignored.
                var questUses = ReadInt(entry, "quest_uses");
                var triggerLimit = ReadInt(entry, "trigger_limit");
                var definition = new TrinketDefinition(
                    id,
                    ReadString(entry, "rarity"),
                    ReadInt(entry, "limit"),
                    ReadInt(entry, "price"),
                    unresolvedDependencies ? "unresolved" : file.Source.Id,
                    Path.GetFullPath(path),
                    statefulFields.Length > 0,
                    statefulFields,
                    unresolvedDependencies,
                    sourcesFor(id))
                {
                    QuestUses = questUses,
                    SetId = ReadSetId(entry),
                    BuffIds = buffRequirements.Where(value => value.ValueKind == JsonValueKind.String)
                        .Select(value => value.GetString()!).ToArray(),
                    TriggerLimit = triggerLimit,
                    // Keep event reward metadata on the same admitted entry as
                    // the counters. Re-reading the first raw ID can revive an
                    // earlier entry discarded for missing class/Buff dependencies.
                    OriginDungeon = NativeJsonReader.ReadString(entry, "origin_dungeon"),
                    TransformTargetIds = TransformFieldNames.Select(name => NativeJsonReader.ReadString(entry, name))
                        .Where(target => target.Length > 0).ToArray()
                };

                parsed.Add(definition);
            }
            foreach (var definition in parsed)
            {
                definitions.Add(definition);
                reads.RecordDefinition(NativeResourceIdentity.HashCString(definition.Id));
            }
        }
        catch (Exception ex)
        {
            reads.RecordFailure();
            issues.Add($"Failed to read trinket file '{path}': {ex.Message}");
        }
    }

    private static IEnumerable<string> ReadTrinketIds(string path)
    {
        using var document = NativeJsonReader.OpenDefinitionLibrary(path);
        if (document is null) yield break;
        var root = document.RootElement;
        if (!NativeJsonReader.TryGetProperty(root, "entries", out var entries) ||
            entries.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object &&
                NativeJsonReader.TryGetProperty(entry, "id", out var idNode) &&
                idNode.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(idNode.GetString()))
            {
                yield return idNode.GetString()!;
            }
        }
    }

    private static TrinketDefinition MergeDefinitions(IReadOnlyList<TrinketDefinition> candidates)
    {
        // 0x1404F6480: lookup stops at the first ID hash in the loaded vector.
        // Keep instance fields from that entry only; later definitions do not
        // turn an ordinary trinket into a consumable/stateful one.
        var winner = candidates[0];
        return winner with
        {
            AllSources = candidates.SelectMany(candidate => candidate.AllSources)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    // An undecodable optional set name cannot disqualify a file of ordinary trinkets.
    private static uint? ReadSetId(JsonElement entry)
    {
        try { return NativeResourceIdentity.HashCString(NativeJsonReader.ReadString(entry, "set_id")); }
        catch (InvalidOperationException) { return null; }
    }

    private static string ReadString(JsonElement value, string name)
    {
        return NativeJsonReader.TryGetProperty(value, name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()?.Trim() ?? string.Empty
            : string.Empty;
    }

    private static int? ReadInt(JsonElement value, string name)
    {
        return NativeJsonReader.TryGetProperty(value, name, out var node) &&
               node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var result)
            ? result
            : null;
    }

}
