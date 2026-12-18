using System.Security.Cryptography;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record EffectiveInventoryCapacity(
    int MaxSlots, ActiveContentSource Source, string SourcePath, string SourceSha256)
{
    internal bool UseStackLimits { get; init; }
}

internal static class InventorySystemConfigCatalog
{
    internal static EffectiveInventoryCapacity? ReadCapacity(
        IReadOnlyList<ActiveContentSource> sources, string type, List<string> issues)
    {
        var candidates = new List<ContentFileCandidate>();
        var prefixes = ContentFileOverlay.GetEnabledDlcPrefixes(sources);
        var unresolved = false;
        foreach (var source in sources)
        {
            if (!Directory.Exists(source.Directory))
            {
                issues.Add($"Inventory config content source is missing: {source.Directory}");
                unresolved = true;
                continue;
            }
            candidates.AddRange(ContentFileDiscovery.EnumerateDefinitions(source, prefixes, issues,
                    "inventory", "darkest", "Inventory system config", NativeResourceFileRules.IsInventoryConfigFile, StringComparer.Ordinal)
                .Select(path => new ContentFileCandidate(source, path)));
        }

        var resolutionIssues = new List<string>();
        var files = NativeContentFileResolver.Resolve(candidates, sources, "Inventory system config", resolutionIssues);
        issues.AddRange(resolutionIssues);
        if (unresolved || resolutionIssues.Count > 0) return null;

        var targetHash = HashType(type);
        EffectiveInventoryCapacity? capacity = null;
        var useStackLimits = false;
        var lastAssignmentPath = string.Empty;
        foreach (var file in files)
        {
            try
            {
                // Parse and fingerprint the same captured bytes for preview/commit guards.
                var bytes = File.ReadAllBytes(file.Path);
                // The shared reader stops at NUL while retaining earlier records.
                // Fingerprint all bytes, including the unread tail, for save guards.
                var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
                foreach (var (kind, body) in NativeDarkestReader.ReadRecordsFromText(Encoding.UTF8.GetString(bytes)))
                {
                    if (kind != "inventory_system_config") continue;
                    var declaredType = NativeDarkestReader.ReadString(body, ".type") ?? string.Empty;
                    if (HashType(declaredType) != targetHash) continue;
                    if (!declaredType.Equals(type, StringComparison.Ordinal))
                    {
                        issues.Add($"Inventory type '{declaredType}' collides with native type '{type}'; capacity is unresolved: {file.Path}");
                        unresolved = true;
                        continue;
                    }

                    // Native 0x1404D3A14 and 0x1404D3A4F assign these fields independently.
                    // A later declaration may override just one field of the same inventory.
                    if (NativeDarkestReader.ReadBoolean(body, ".use_stack_limits") is { } enabled)
                        useStackLimits = enabled;
                    if (NativeDarkestReader.FindValue(body, ".max_slots") < 0) continue;
                    lastAssignmentPath = file.Path;
                    var slots = NativeDarkestReader.ReadInt(body, ".max_slots");
                    capacity = slots is > 0
                        ? new EffectiveInventoryCapacity(slots.Value, file.Source, file.Path, sha256)
                        : null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                issues.Add($"Failed to read inventory system config '{file.Path}': {ex.Message}");
                unresolved = true;
            }
        }

        if (unresolved) return null;
        if (capacity is null)
        {
            issues.Add(lastAssignmentPath.Length == 0
                ? $"No active positive {type} max_slots assignment was found; capacity editing is disabled."
                : $"The final {type} max_slots assignment is invalid or non-positive; capacity editing is disabled instead of falling back to an earlier value: {lastAssignmentPath}");
            return null;
        }
        return capacity with { UseStackLimits = useStackLimits };
    }

    private static uint HashType(string type)
    {
        // The native type reader writes a 64-byte, NUL-terminated UTF-8 buffer.
        uint hash = 0;
        foreach (var value in Encoding.UTF8.GetBytes(type).Take(63))
        {
            if (value == 0) break;
            hash = unchecked(hash * 53 + value);
        }
        return hash;
    }
}
