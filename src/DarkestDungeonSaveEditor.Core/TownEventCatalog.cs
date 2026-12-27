using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

public static class TownEventCatalog
{
    // Event lookup is first matching native hash (x64 build 27890,
    // 0x14058DB51). File overlays must be resolved before this selection.
    public static TownEventCatalogResult Load(ActiveContentSnapshot content)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var buildScope = CatalogBuild.BeginIfNeeded();
        var issues = new List<string>();
        var prefixes = ContentFileOverlay.GetEnabledDlcPrefixes(content.Sources);
        var candidates = new List<ContentFileCandidate>();
        foreach (var source in content.Sources.OrderBy(source => source.LoadOrder))
        {
            var isMod = source.Kind is "workshop" or "local";
            foreach (var path in ContentFileDiscovery.EnumerateQuery(source, prefixes, issues, "Town event",
                         relative => NativeResourceFileRules.IsTownEventFile(relative, isMod ? prefixes : [], isMod),
                         new ContentFileRule("campaign/town_events", "*")))
                candidates.Add(new ContentFileCandidate(source, path));
        }

        var resolution = new ContentFileResolution(issues);
        var files = NativeContentFileResolver.Resolve(candidates, content.Sources, "Town event", resolution);
        var reads = new OrderedDefinitionReadState<int>(firstMatch: true, orderKnown: resolution.OrderKnown);
        var definitions = new List<TownEventDefinition>();
        foreach (var file in files)
        {
            try
            {
                using var document = NativeJsonReader.OpenDefinitionLibrary(file.Path);
                if (document is null) continue;
                var root = document.RootElement;
                if (!NativeJsonReader.TryGetProperty(root, "events", out var events) ||
                    events.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException(EditorText.Get("TownEvent_EventsNotArray"));

                var parsed = new List<TownEventDefinition>();
                foreach (var entry in events.EnumerateArray())
                {
                    var id = NativeJsonReader.ReadCString(entry, "id");
                    if (id.Length == 0) continue;
                    var (rows, invalidField) = NativeJsonReader.ReadEventEffects(entry);
                    var effects = rows.Select(row => new TownEventEffect(row.Type, row.StringData, row.NumberData ?? 0)).ToArray();
                    parsed.Add(new TownEventDefinition(id, effects, file.Source.Id, file.Path, false)
                    {
                        InvalidEffectField = invalidField,
                        TriggerRules = TownEventTriggerRules.Read(entry),
                        // Only nonemptiness is consumed here. Native truncation
                        // can split UTF-8, but cannot change its first-byte gate.
                        InteractionTextureId = NativeJsonReader.ReadCString(entry, "interaction_texture_id")
                    });
                }
                foreach (var definition in parsed)
                {
                    definitions.Add(definition);
                    reads.RecordDefinition(definition.NativeId);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or InvalidOperationException or ArgumentException)
            {
                reads.RecordFailure();
                issues.Add(EditorText.Format("TownEvent_ReadFile", file.Path, EditorText.JsonReadError(error)));
            }
        }

        var localization = ContentLocalizationCatalog.Load(content,
            definitions.SelectMany(definition => ContentLocalizationCatalog.GetTownEventKeys(definition.Id)));
        issues.AddRange(localization.Issues);
        var groups = definitions.GroupBy(definition => definition.NativeId).ToArray();
        var currencies = groups.SelectMany(group => group.First().Effects).Any(effect =>
            TownEventInitializer.KnownEffectType(effect) is "event_cost" or "bonus_currency")
            ? ReadCurrencies(content, issues) : null;
        var result = groups.Select(group =>
        {
            var winner = group.First();
            return winner with
            {
                HasProviderConflict = !reads.IsVerified(group.Key),
                Currencies = currencies,
                LocalizedName = localization.GetTownEventName(winner.Id),
                LocalizedDescription = localization.GetTownEventDescription(winner.Id),
                LocalizedSource = ContentSourceLabelFormatter.Create(
                    reads.IsVerified(group.Key) ? winner.Source : "unresolved",
                    group.Select(definition => definition.Source), content.Sources, useDeclaredEffectiveSource: true)
            };
        }).OrderBy(definition => definition.Id, StringComparer.Ordinal).ToArray();
        return new TownEventCatalogResult(result, issues.Distinct(StringComparer.Ordinal).ToArray());
    }

    // Build 28385, 0x452FC0 registers estate currencies independently of inventory items.
    // Both cost and bonus lookups keep the last matching currency hash.
    private static IReadOnlyDictionary<uint, QuantityItemDefinition>? ReadCurrencies(
        ActiveContentSnapshot content, List<string> issues)
    {
        var resolution = new ContentFileResolution(issues);
        var files = ContentFileDiscovery.ResolveFiles(content.Sources, new("campaign/estate", "*json"),
            (path, mod, prefixes) => NativeResourceFileRules.ReferenceJsonKind(path, mod ? prefixes : [], mod)
                == NativeReferenceJsonKind.Estate, "Town event currency", resolution);
        var complete = resolution.OrderKnown;
        var result = new Dictionary<uint, QuantityItemDefinition>();
        foreach (var file in files)
        {
            try
            {
                using var document = NativeJsonReader.OpenDefinitionLibrary(file.Path);
                if (document is null) continue;
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException(EditorText.Get("Resource_InvalidRoot"));
                if (!NativeJsonReader.TryGetProperty(root, "currencies", out var rows)) continue;
                if (rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException(EditorText.Get("TownEvent_InvalidCurrencies"));
                foreach (var row in rows.EnumerateArray())
                {
                    var id = NativeJsonReader.ReadBoundedString(row, "id", NativeInventoryIdentity.MaximumSaveBytes);
                    if (id.Length == 0) continue;
                    result[TownEventInitializer.Hash(id)] = new(id, "", QuantityItemStorageKind.Wallet,
                        null, null, 0, file.Source.Id, file.Path, false, file.ProviderSources);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                complete = false;
                issues.Add(EditorText.Format("TownEvent_ReadCurrencies", file.Path, EditorText.ReadError(error)));
            }
        }
        // An incomplete table cannot prove a reward is unregistered.
        return complete ? result : null;
    }
}
