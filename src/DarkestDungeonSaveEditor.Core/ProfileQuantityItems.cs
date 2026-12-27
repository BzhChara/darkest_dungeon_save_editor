namespace DarkestDungeonSaveEditor.Core;

// Each scene can reuse its own definitions until a resource change invalidates both.
internal sealed class ProfileQuantityItems
{
    private readonly Dictionary<QuantityItemSaveContext, QuantityItemCatalogResult> _byScene = new();

    internal IReadOnlyList<string>? CachedIssues(QuantityItemSaveContext scene) => _byScene.GetValueOrDefault(scene)?.Issues;

    // MergeSavedItems opens translations only for saved identities absent from
    // the previous catalog. A changed amount alone does not read any resources.
    internal bool HasNewSaveOnlyItems(QuantityItemCatalogResult current)
    {
        if (!_byScene.TryGetValue(current.SaveContext, out var prior) ||
            current.SourceSaveSha256 == prior.SourceSaveSha256) return false;
        return current.Items.Where(item => item.IsSaveOnly)
            .ExceptBy(prior.Items.Select(NativeQuantityItemIdentity.FromDefinition),
                NativeQuantityItemIdentity.FromDefinition).Any();
    }

    internal static string FileName(QuantityItemSaveContext scene) =>
        scene == QuantityItemSaveContext.Raid ? "persist.raid.json" : "persist.estate.json";

    internal void Publish(QuantityItemCatalogResult items, bool contentChanged = false)
    {
        if (contentChanged) _byScene.Clear();
        _byScene[items.SaveContext] = items;
    }

    internal async Task<QuantityItemCatalogResult> LoadAsync(ProfileCatalogFiles files, bool contentChanged)
    {
        var name = FileName(files.Scene);
        var hash = files.Hashes[name]!;
        var items = contentChanged ? null : _byScene.GetValueOrDefault(files.Scene);
        if (items is null || items.SourceSaveSha256 != hash)
        {
            var root = await files.ReadAsync(name).ConfigureAwait(false);
            items = items is not null
                ? QuantityItemCatalog.RefreshSavedAmounts(files.Content, items, root, hash)
                : files.Scene == QuantityItemSaveContext.Raid
                    ? QuantityItemCatalog.LoadRaid(files.Content, root, hash)
                    : QuantityItemCatalog.Load(files.Content, root, hash);
        }
        return WithSceneNotice(files, items);
    }

    private static QuantityItemCatalogResult WithSceneNotice(ProfileCatalogFiles files, QuantityItemCatalogResult items) =>
        files.Scene == QuantityItemSaveContext.Town
            ? QuantityItemCatalog.WithRaidResidueNotice(items, files.Hashes["persist.raid.json"] is not null)
            : items;

    internal static async Task<QuantityItemCatalogResult?> RefreshCommittedAsync(
        ProfileCatalogFiles files, QuantityItemCatalogResult quantities, ProfileCatalogCommit commit)
    {
        var quantityFile = FileName(files.Scene);
        var raid = files.Scene == QuantityItemSaveContext.Raid;
        var finalHash = files.Hashes[quantityFile]!;
        if (commit.QuantityEdit is { } edit)
        {
            if (edit.ContentGuard.SaveContext != quantities.SaveContext ||
                !edit.ContentGuard.SourceGameSha256.Equals(files.Content.SourceGameSha256, StringComparison.OrdinalIgnoreCase) ||
                !edit.EncodedSha256.Equals(finalHash, StringComparison.OrdinalIgnoreCase) ||
                !edit.OriginalSha256.Equals(quantities.SourceSaveSha256, StringComparison.OrdinalIgnoreCase)) return null;
            var changes = edit.Changes.ToDictionary(c => NativeQuantityItemIdentity.FromDefinition(c.Item), c => c.Preview);
            // Multiple catalog rows can share a wallet balance. Keep its preview for every row.
            var matched = new HashSet<NativeQuantityItemIdentity>();
            var items = new List<QuantityItemDefinition>(quantities.Items.Count);
            foreach (var item in quantities.Items)
            {
                var identity = NativeQuantityItemIdentity.FromDefinition(item);
                if (!changes.TryGetValue(identity, out var preview))
                {
                    items.Add(item);
                    continue;
                }
                matched.Add(identity);
                var count = preview.ResultingMatchingEntries;
                if (count == 0 && item.IsSaveOnly) continue;
                items.Add(item with { CurrentAmount = preview.TargetAmount, IsPresentInSave = count > 0, SavedEntryCount = count });
            }
            if (matched.Count != changes.Count) return null;
            return quantities with { Items = items.ToArray(), SourceSaveSha256 = finalHash,
                RaidOccupiedSlots = raid ? edit.Changes[^1].Preview.ResultingInventoryEntries : quantities.RaidOccupiedSlots };
        }
        if (commit.TrinketOnly)
            return quantities with { SourceSaveSha256 = finalHash };
        return WithSceneNotice(files, QuantityItemCatalog.RefreshSavedAmounts(files.Content, quantities,
            await files.ReadAsync(quantityFile).ConfigureAwait(false), finalHash));
    }
}
