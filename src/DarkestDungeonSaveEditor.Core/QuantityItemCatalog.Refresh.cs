using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static partial class QuantityItemCatalog
{
    /// <summary>Refresh saved state without rescanning definitions, references or translations.</summary>
    public static QuantityItemCatalogResult RefreshSavedAmounts(
        ActiveContentSnapshot content,
        QuantityItemCatalogResult cached,
        JsonObject saveRoot,
        string sourceSha256)
    {
        // Keep diagnostics for reused definitions and translations. Recompute saved-entry warnings.
        var newResourceIssues = new List<string>();
        var saveIssues = new List<string>();
        var items = MergeSavedItems(content, saveRoot, cached.SaveContext, cached.RaidStorage?.MaxSlots, cached.Items,
            cached.DefinitionReadFailures.Count > 0, newResourceIssues, saveIssues, out var occupiedSlots);
        var resources = CombineIssues(cached.ResourceIssues, newResourceIssues);
        return cached with
        {
            Items = items,
            SourceSaveSha256 = sourceSha256,
            ResourceIssues = resources,
            SaveIssues = saveIssues.ToArray(),
            Issues = CombineIssues(resources, saveIssues),
            RaidOccupiedSlots = occupiedSlots
        };
    }

    private static IReadOnlyList<string> CombineIssues(IReadOnlyList<string> existing, List<string> added) =>
        added.Count == 0 ? existing : existing.Union(added, StringComparer.OrdinalIgnoreCase).ToArray();

    private static QuantityItemDefinition[] MergeSavedItems(ActiveContentSnapshot content, JsonObject root,
        QuantityItemSaveContext scene, int? raidCapacity, IReadOnlyList<QuantityItemDefinition> definitions, bool incomplete,
        List<string> resourceIssues, List<string> saveIssues, out int occupiedSlots,
        IReadOnlyDictionary<string, QuantityItemReferenceAnalysis>? references = null)
    {
        var raid = scene == QuantityItemSaveContext.Raid;
        occupiedSlots = 0;
        var entries = raid ? ReadSavedRaidEntries(root, raidCapacity, saveIssues, out occupiedSlots) : ReadSavedEntries(root, saveIssues);
        var saved = entries.GroupBy(entry => entry.NativeIdentity).ToDictionary(group => group.Key,
            group => (Entry: group.First(), Count: group.Count(),
                Amount: SumAmounts(group.Select(entry => entry.Amount), group.Key)));
        var merged = new List<QuantityItemDefinition>(definitions.Count);
        var consumed = new HashSet<NativeQuantityItemIdentity>();
        // Full builds classify and localize every definition. Refreshes reuse those
        // fields and only request names for previously unseen save-only identities.
        var refresh = references is null;
        foreach (var definition in refresh ? definitions.OrderBy(item => item.IsSaveOnly) : definitions.AsEnumerable())
        {
            var identity = NativeQuantityItemIdentity.FromDefinition(definition);
            saved.TryGetValue(identity, out var match);
            if (definition.IsSaveOnly && (match.Count == 0 || consumed.Contains(identity))) continue;
            consumed.Add(identity);
            var reference = references?.GetValueOrDefault(definition.CatalogKey);
            merged.Add(definition with
            {
                CurrentAmount = match.Amount,
                SavedEntryCount = match.Count,
                IsPresentInSave = match.Count > 0,
                ReferenceStatus = refresh ? definition.ReferenceStatus :
                    reference?.Status ?? QuantityItemReferenceStatus.AnalysisIncomplete,
                ReferenceEvidence = refresh ? definition.ReferenceEvidence : reference?.Evidence ?? []
            });
        }

        var firstUntranslated = refresh ? merged.Count : 0;
        foreach (var (key, match) in saved)
        {
            if (consumed.Contains(key)) continue;
            var entry = match.Entry;
            merged.Add(new QuantityItemDefinition(entry.PersistedType, entry.PersistedId,
                entry.StorageKind, null, null, match.Amount, "save", string.Empty, incomplete, [])
            {
                IsPresentInSave = true,
                SavedEntryCount = match.Count,
                ReferenceStatus = QuantityItemReferenceStatus.SaveOnly,
                ReferenceEvidence = [EditorText.Get(incomplete ? "QuantityItemCatalog_Refresh_003" :
                    raid ? "QuantityItemCatalog_Refresh_004" : "QuantityItemCatalog_Refresh_005")]
            });
        }

        if (firstUntranslated < merged.Count)
        {
            var keys = merged.Skip(firstUntranslated).SelectMany(GetLocalizationKeys).Distinct(StringComparer.Ordinal);
            var localization = ContentLocalizationCatalog.Load(content, keys);
            resourceIssues.AddRange(localization.Issues);
            for (var index = firstUntranslated; index < merged.Count; index++)
            {
                var item = merged[index];
                merged[index] = item with
                {
                    LocalizedName = ResolveLocalizedName(localization, item),
                    LocalizedSource = item.IsSaveOnly ? null : ContentSourceLabelFormatter.Create(
                        item.Source, item.AllSources, content.Sources, useDeclaredEffectiveSource: true)
                };
            }
        }
        return merged.OrderBy(item => item.DisplayId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.InventoryType, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
