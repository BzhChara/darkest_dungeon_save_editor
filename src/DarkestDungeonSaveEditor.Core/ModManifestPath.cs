namespace DarkestDungeonSaveEditor.Core;

internal static class ModManifestPath
{
    public static string? Extract(string rawLine, params string[] suffixes)
    {
        ArgumentNullException.ThrowIfNull(rawLine);
        ArgumentNullException.ThrowIfNull(suffixes);

        var path = rawLine.Trim();
        var size = SizeField(path);
        if (!size.IsEmpty) path = path[..^size.Length].TrimEnd();

        return suffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            ? path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)
            : null;
    }

    // Only a trailing field of decimal digits is a size. Paths can contain spaces.
    internal static ReadOnlySpan<char> SizeField(ReadOnlySpan<char> line)
    {
        line = line.Trim();
        var start = line.Length;
        while (start > 0 && !char.IsWhiteSpace(line[start - 1])) start--;
        return start > 0 && !line[start..].ContainsAnyExceptInRange('0', '9') ? line[start..] : [];
    }
}
