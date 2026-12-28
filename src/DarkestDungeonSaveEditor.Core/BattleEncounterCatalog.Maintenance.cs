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
            // Existing fingerprints include the original, language-independent discovery messages.
            var mashFiles = EnumerateMashFiles(source, prefixes, issues, forFingerprint: true);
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
        parts.AddRange(issues.Select(CatalogIssueCode.DiscoveryKey).Order(StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
    }

    private static AvailableMonsterDefinitions ReadMaintenanceMonsters(IReadOnlyList<ActiveContentSource> sources)
    {
        var issues = new List<string>();
        var monsters = ResolveAvailableMonsterDefinitions(sources, issues);
        RequireCompleteMaintenanceScan(issues);
        return monsters;
    }

    internal static IReadOnlyList<BattleEncounterDefinition> ReadMaintenanceTable(
        ActiveContentSnapshot content, string dungeonId, int difficulty, int mashType, bool authoredOnly = false) =>
        new MaintenanceTables(content).Read(dungeonId, difficulty, mashType, authoredOnly);

    // One source set in one reconciliation. Authored rows need no monster lookup.
    internal sealed class MaintenanceTables(ActiveContentSnapshot content)
    {
        // One set of files contains halls, rooms and bosses. Only runtime indexes
        // depend on the type and the monsters available in this phase.
        private sealed record Table(ILookup<int, BattleEncounterDefinition> Authored, HashSet<int> Unparsed)
        {
            internal Dictionary<int, BattleEncounterDefinition[]> Runtime { get; } = [];
        }

        private readonly Dictionary<(string Dungeon, int Difficulty), Table> _tables = [];
        private AvailableMonsterDefinitions? _monsters;
        private AvailableMonsterDefinitions Monsters => _monsters ??= ReadMaintenanceMonsters(content.Sources);
        internal IReadOnlyList<ActiveContentSource> Sources => content.Sources;

        // Uninitialized classes still occupy native slots, but cannot be placed.
        internal IReadOnlyDictionary<string, int?> AllSizes => Monsters.Sizes;
        internal bool HasUnknownSize(string id) => Monsters.HasUnknownSize(id);

        internal IReadOnlyDictionary<string, int?> ReadUsableSizes()
        {
            var usable = Monsters.Ids;
            return AllSizes.Where(pair => usable.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        }

        private Table ParseTable(string dungeonId, int difficulty, int mashType)
        {
            var issues = new List<string>();
            var files = ResolveEffectiveMashFiles(content.Sources, dungeonId, difficulty, issues);
            var fingerprints = files.Select(file => CaptureMashFingerprint(file, issues)).ToArray();
            if (issues.Count > 0)
                throw new InvalidOperationException(EditorText.Format("BattleEncounterCatalog_Maintenance_001",
                    dungeonId, difficulty, mashType, CatalogIssueCode.DiscoveryMessage(issues[0])));
            var guard = new BattleEncounterTableGuard(dungeonId, difficulty,
                Path.Combine(content.Profile.ProfileDirectory, "persist.game.json"), content.SourceGameSha256,
                content.Sources, fingerprints, ComputeTableFingerprint(fingerprints)) { Resolution = content.Resolution };
            var unparsed = new HashSet<int>();
            var rows = files.SelectMany(file => ParseFile(file, content.Sources, guard, issues, unparsed))
                .Where(row => row.SourceKind == BattleEncounterSourceKind.Standard).ToLookup(row => row.MashType);
            return new(rows, unparsed);
        }

        internal IReadOnlyList<BattleEncounterDefinition> Read(string dungeonId, int difficulty, int mashType,
            bool authoredOnly = false)
        {
            var key = (dungeonId, difficulty);
            if (!_tables.TryGetValue(key, out var table))
            {
                table = ParseTable(dungeonId, difficulty, mashType);
                // An invalid row blocks its own type. Keep the failure markers
                // alongside the other types when one of those is used.
                if (!table.Unparsed.Contains(mashType)) _tables.Add(key, table);
            }
            var rows = table.Authored[mashType];
            if (authoredOnly)
            {
                if (table.Unparsed.Contains(mashType)) throw new InvalidDataException(EditorText.Get("BattleEncounterCatalog_Maintenance_002"));
                return rows.ToArray();
            }
            if (table.Runtime.TryGetValue(mashType, out var cached)) return cached;
            var monsters = Monsters;
            var runtimeRows = RuntimeRows(rows, monsters);
            if (table.Unparsed.Contains(mashType) || !HasProvenFileOrder(runtimeRows, out _) ||
                !HasProvenRowCounts(runtimeRows, monsters, out _))
                throw new InvalidOperationException(EditorText.Format("BattleEncounterCatalog_Maintenance_003", dungeonId, difficulty, mashType));
            return table.Runtime[mashType] = runtimeRows.Select((row, index) => row with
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
            throw new IOException(EditorText.Format("BattleEncounterCatalog_Maintenance_005", CatalogIssueCode.DiscoveryMessage(failure)));
    }
}
