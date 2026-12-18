using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record ModManifestEntry(string RawLine, string RelativePath);

internal sealed record ParsedModManifest(string Sha256, IReadOnlyList<ModManifestEntry> Entries)
{
    public IEnumerable<ModManifestEntry> Matching(params string[] suffixes) =>
        Entries.Where(entry => suffixes.Any(suffix =>
            entry.RelativePath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)));
}

// Lifetime is one check and the catalogs built from it. Publication checks start fresh.
// Concurrent sources can point at the same physical Mod directory.
internal sealed class ModManifestBatch(string suffix = "")
{
    private readonly ConcurrentDictionary<string, Lazy<ParsedModManifest>> _files = new(StringComparer.OrdinalIgnoreCase);

    public ParsedModManifest Read(string manifestPath) =>
        _files.GetOrAdd(Path.GetFullPath(manifestPath), static (path, filter) =>
            new Lazy<ParsedModManifest>(() => ModManifestFile.Capture(path, filter)), suffix).Value;

    public ParsedModManifest? Find(string path) =>
        _files.TryGetValue(Path.GetFullPath(path), out var file) ? file.Value : null;
}

internal static class ModManifestFile
{
    // The fingerprint and all filtered queries must describe the very same bytes.
    internal static ParsedModManifest Capture(string manifestPath, string suffix = "")
    {
        Require(manifestPath);
        byte[] bytes;
        try { bytes = File.ReadAllBytes(manifestPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(manifestPath, ex);
        }

        using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
        var entries = ParseEntries(manifestPath, Lines(reader), line => ModManifestPath.Extract(line, suffix));
        return new(Convert.ToHexString(SHA256.HashData(bytes)), entries);
    }

    private static IEnumerable<string> Lines(TextReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }

    public static void Require(string manifestPath)
    {
        if (!Exists(manifestPath))
            throw new InvalidDataException(EditorText.Format("ModManifestFile_001", Path.GetDirectoryName(manifestPath)));
    }

    public static bool Exists(string manifestPath)
    {
        try
        {
            if ((File.GetAttributes(manifestPath) & FileAttributes.Directory) != 0)
            {
                throw new InvalidDataException(EditorText.Format("ModManifestFile_002", manifestPath));
            }

            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(manifestPath, ex);
        }
    }

    public static IReadOnlyList<ModManifestEntry> ReadEntries(string manifestPath, params string[] suffixes) =>
        CatalogBuild.Current?.CheckedManifest(manifestPath)?.Matching(suffixes).ToArray()
            ?? ReadEntries(manifestPath, line => ModManifestPath.Extract(line, suffixes));

    public static IReadOnlyList<ModManifestEntry> ReadEntries(
        string manifestPath,
        Func<string, string?> extractPath)
    {
        try
        {
            var lines = CatalogBuild.Current?.Lines(manifestPath) ?? File.ReadLines(manifestPath);
            return ParseEntries(manifestPath, lines, extractPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(manifestPath, ex);
        }
    }

    private static IReadOnlyList<ModManifestEntry> ParseEntries(string manifestPath, IEnumerable<string> lines,
        Func<string, string?> extractPath)
    {
        // Materialize and validate before returning anything: a failed read
        // must not expose a partial manifest or trigger manifest-free fallback.
        var root = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var entries = new List<ModManifestEntry>();
        var lineNumber = 0;
        foreach (var line in lines)
        {
            lineNumber++;
            try
            {
                var relativePath = extractPath(line);
                if (relativePath is null)
                {
                    continue;
                }

                _ = Path.GetFullPath(Path.Combine(root, relativePath));
                entries.Add(new ModManifestEntry(line, relativePath));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                throw new InvalidDataException(
                    EditorText.Format("ModManifestFile_003", lineNumber, manifestPath), ex);
            }
        }

        return entries;
    }

    private static InvalidDataException Unreadable(string manifestPath, Exception exception) =>
        new(EditorText.Format("ModManifestFile_004", manifestPath), exception);
}
