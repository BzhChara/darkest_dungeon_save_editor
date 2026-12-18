using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    private static bool ParseUpgradeReferences(
        IEnumerable<ScannedContentFile> files, QuantityItemIndex index,
        Dictionary<string, List<string>> activeEvidence,
        Dictionary<string, List<string>> incompleteEvidence, List<string> issues, bool identitiesComplete)
    {
        // 0x1404703D0 retains the last full tree matching its native ID hash.
        // Only the winning tree's costs or parse failure contribute evidence.
        var trees = new Dictionary<uint, (string Id, string Path, List<string> Keys, string[] Uncertain, string? Error)>();
        foreach (var file in files)
        {
            if (file.ReadFailed) { identitiesComplete = false; continue; }
            if (!TryParseJson(file.Text, out var document) || document is null)
            {
                identitiesComplete = false;
                MarkExactIdentities(file.Text, index, incompleteEvidence, EditorText.Format("QuantityItemReferenceAnalyzer_Upgrades_001", file.File.RelativePath));
                issues.Add($"Quantity-item reference scan could not parse active upgrade JSON file: {file.File.Path}");
                continue;
            }
            using (document)
            {
                if (!NativeJsonReader.TryGetProperty(document.RootElement, "trees", out var nodes) ||
                    nodes.ValueKind != JsonValueKind.Array)
                {
                    identitiesComplete = false;
                    issues.Add($"Upgrade definition is missing its trees array: {file.File.Path}");
                    continue;
                }
                foreach (var node in nodes.EnumerateArray())
                {
                    string id;
                    try { id = NativeJsonReader.ReadCString(node, "id"); }
                    catch (InvalidOperationException error)
                    {
                        identitiesComplete = false;
                        issues.Add($"Upgrade tree ID could not be decoded: {file.File.Path} ({error.Message})");
                        continue;
                    }
                    if (id.Length == 0)
                    {
                        identitiesComplete = false;
                        issues.Add($"Upgrade tree has no usable ID; item-reference analysis is incomplete: {file.File.Path}");
                        continue;
                    }
                    var hash = Loc2LocalizationReader.HashName(id);
                    var path = file.File.RelativePath;
                    var keys = new List<string>();
                    try
                    {
                        foreach (var requirement in NativeUpgradeRequirements.Read(node, id))
                            foreach (var cost in NativeJsonReader.Array(requirement, "currency_cost"))
                                keys.AddRange(index.ResolveCurrencyHash(NativeJsonReader.ReadCString(cost, "type")));
                        trees[hash] = (id, path, keys, [], null);
                    }
                    catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
                    {
                        var raw = node.GetRawText();
                        var uncertain = index.Identities.Where(item => ContainsQuotedToken(raw, item.Identity))
                            .SelectMany(item => item.CatalogKeys).ToArray();
                        trees[hash] = (id, path, keys, uncertain, error.Message);
                    }
                }
            }
        }

        var complete = identitiesComplete;
        foreach (var tree in trees.Values)
        {
            // An unreadable later file may contain replacements of these IDs.
            // A malformed cost does not erase earlier costs in the winning tree.
            MarkResolved(tree.Keys, identitiesComplete ? activeEvidence : incompleteEvidence, tree.Path);
            if (tree.Error is null) continue;
            complete = false;
            MarkResolved(tree.Uncertain, incompleteEvidence, EditorText.Format("QuantityItemReferenceAnalyzer_Upgrades_002", tree.Path));
            issues.Add($"Quantity-item upgrade references are incomplete for '{tree.Id}' ({tree.Path}): {tree.Error}");
        }
        return complete;
    }
}
