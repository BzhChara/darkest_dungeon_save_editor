using System.Security.Cryptography;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

public static partial class BattleEncounterCatalog
{
    // Includes file bytes, inventories and mount order. Save hashes alone do not
    // change when Steam updates an already enabled Mod in place.
    public static string CaptureContentFingerprint(IReadOnlyList<ActiveContentSource> sources)
    {
        using var check = CatalogBuild.BeginManifestCheck(out var manifests);
        return CaptureContentFingerprint(sources, manifests);
    }

    internal static string CaptureContentFingerprint(IReadOnlyList<ActiveContentSource> sources, ModManifestBatch manifests)
    {
        var issues = new List<string>();
        var prefixes = ContentFileOverlay.GetEnabledDlcPrefixes(sources);
        var parts = new List<string>();
        foreach (var source in sources)
        {
            parts.Add($"{source.Id}|{source.Kind}|{source.LoadOrder}|{Path.GetFullPath(source.Directory)}|{source.VirtualPathPrefix}");
            var manifestPath = Path.Combine(source.Directory, "modfiles.txt");
            var manifest = (source.Kind is "local" or "workshop") && Directory.Exists(source.Directory)
                ? manifests.Read(manifestPath) : null;
            var mashFiles = EnumerateMashFiles(source, prefixes, issues);
            var paths = NativeContentFileResolver.IncludeModeOverrides(source, sources, mashFiles, issues, manifests)
                .Concat(EnumerateMonsterInfoFiles(source, prefixes, issues))
                .Concat(NativeContentFileResolver.EnumerateActorOpenFiles(source, prefixes, "monsters", issues, manifest))
                .Concat(new[] { manifestPath, Path.Combine(source.Directory, "project.xml"),
                    Path.Combine(source.Directory, ManagedBattleEncounterBridgeService.ManifestFileName) }.Where(File.Exists));
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            {
                var digest = manifest is not null && path == manifestPath
                    ? manifest.Sha256.ToLowerInvariant() : File.Exists(path) ? ComputeSha256(path) : "missing";
                parts.Add($"{Path.GetFullPath(path)}|{digest}");
            }
        }
        // Missing files affect the fingerprint, internal diagnostic codes do not.
        parts.AddRange(issues.Select(CatalogIssueCode.DiscoveryMessage).Order(StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
    }

    private static AvailableMonsterDefinitions ReadMaintenanceMonsters(IReadOnlyList<ActiveContentSource> sources)
    {
        var issues = new List<string>();
        var monsters = ResolveAvailableMonsterDefinitions(sources, issues);
        RequireCompleteMaintenanceScan(issues);
        return monsters;
    }

    private static IReadOnlyDictionary<string, int?> UsableSizes(AvailableMonsterDefinitions monsters) =>
        monsters.Sizes.Where(pair => monsters.Ids.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, int?> ReadMaintenanceMonsterSizes(
        IReadOnlyList<ActiveContentSource> sources, bool usableOnly = false)
    {
        var monsters = ReadMaintenanceMonsters(sources);
        return usableOnly ? UsableSizes(monsters) : monsters.Sizes;
    }

    internal static IReadOnlyList<BattleEncounterDefinition> ReadMaintenanceTable(
        ActiveContentSnapshot content, string dungeonId, int difficulty, int mashType, bool authoredOnly = false) =>
        new MaintenanceTables(content).Read(dungeonId, difficulty, mashType, authoredOnly);

    // One source set in one reconciliation. Authored rows need no monster lookup.
    internal sealed class MaintenanceTables(ActiveContentSnapshot content)
    {
        private AvailableMonsterDefinitions? _monsters;
        private AvailableMonsterDefinitions Monsters => _monsters ??= ReadMaintenanceMonsters(content.Sources);
        internal IReadOnlyList<ActiveContentSource> Sources => content.Sources;
        internal IReadOnlyDictionary<string, int?> ReadUsableSizes() => UsableSizes(Monsters);

        internal IReadOnlyList<BattleEncounterDefinition> Read(string dungeonId, int difficulty, int mashType,
            bool authoredOnly = false)
        {
            var issues = new List<string>();
            var files = ResolveEffectiveMashFiles(content.Sources, dungeonId, difficulty, issues);
            var fingerprints = files.Select(file => CaptureMashFingerprint(file, issues)).ToArray();
            if (issues.Count > 0)
                throw new InvalidOperationException(EditorText.Format("BattleEncounterCatalog_Maintenance_001", dungeonId, difficulty, mashType, issues[0]));
            var guard = new BattleEncounterTableGuard(dungeonId, difficulty,
                Path.Combine(content.Profile.ProfileDirectory, "persist.game.json"), content.SourceGameSha256,
                content.Sources, fingerprints, ComputeTableFingerprint(fingerprints)) { Resolution = content.Resolution };
            var unparsed = new HashSet<int>();
            var rows = files.SelectMany(file => ParseFile(file, content.Sources, guard, issues, unparsed))
                .Where(row => row.SourceKind == BattleEncounterSourceKind.Standard && row.MashType == mashType).ToArray();
            if (authoredOnly)
            {
                if (unparsed.Contains(mashType)) throw new InvalidDataException(EditorText.Get("BattleEncounterCatalog_Maintenance_002"));
                return rows;
            }
            var monsters = Monsters;
            var runtimeRows = RuntimeRows(rows, monsters);
            if (unparsed.Contains(mashType) || !HasProvenFileOrder(runtimeRows, out _) ||
                !HasProvenRowCounts(runtimeRows, monsters, out _))
                throw new InvalidOperationException(EditorText.Format("BattleEncounterCatalog_Maintenance_003", dungeonId, difficulty, mashType));
            return runtimeRows.Select((row, index) => row with
            {
                MashIndex = index,
                CanPlaceDirectly = row.MonsterIds.Count > 0 && row.MonsterIds.All(monsters.Ids.Contains),
                UnavailableReason = row.MonsterIds.Count == 0 ? EditorText.Get("BattleEncounterCatalog_Maintenance_004") : row.UnavailableReason
            }).ToArray();
        }
    }

    private static void RequireCompleteMaintenanceScan(IEnumerable<string> issues)
    {
        // A missing file is evidence of removal. Access failures or invalid paths
        // are not evidence that every monster in that source was removed.
        var failure = issues.FirstOrDefault(issue => CatalogIssueCode.Code(issue) != CatalogIssueCode.MissingContent);
        if (failure is not null)
            throw new IOException(EditorText.Format("BattleEncounterCatalog_Maintenance_005", failure));
    }
}
