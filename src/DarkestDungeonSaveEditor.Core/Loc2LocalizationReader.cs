using System.Buffers.Binary;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

internal static class Loc2LocalizationReader
{
    private const int HeaderSize = 12;
    private const int BucketTableSize = 4096;
    private const int HashRecordOffset = HeaderSize + BucketTableSize;
    private const int HashRecordSize = 12;
    private const int GroupRecordSize = 8;
    private const int ValueRecordSize = 12;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static IReadOnlyDictionary<string, string> Read(
        string path,
        IReadOnlyCollection<string> requestedKeys,
        ICollection<string> issues)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(requestedKeys);
        ArgumentNullException.ThrowIfNull(issues);

        return CompiledLocalizationTable.Read(path, CompiledLocalizationTable.GroupKeys(requestedKeys), issues, Parse);
    }

    internal static CompiledLocalizationTable Parse(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0) return CompiledLocalizationTable.Empty(path);
        var layout = ReadLayout(bytes, path);
        var index = ReadAndValidateIndex(bytes, path, layout);
        var diagnostics = new LocalizationEntryDiagnostics(path);
        var decodedValues = CompiledLocalizationValueReader.Read(bytes, path, "LOC2",
            layout.ValueTableOffset, layout.StringDataOffset, layout.ValueRecordCount, diagnostics);
        return new(index, decodedValues, diagnostics);
    }

    internal static uint HashName(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var hash = 0u;
        foreach (var valueByte in Encoding.UTF8.GetBytes(value))
        {
            unchecked
            {
                hash = hash * 53u + valueByte;
            }
        }

        return hash;
    }

    private static Loc2Layout ReadLayout(byte[] bytes, string path)
    {
        if (bytes.Length < HashRecordOffset)
        {
            throw new InvalidDataException(
                EditorText.Format("Localization_Short", "LOC2", path));
        }

        var groupTableOffset = ReadOffset(bytes, 0, path, "Localization_GroupTable");
        var valueTableOffset = ReadOffset(bytes, 4, path, "Localization_ValueTable");
        var stringDataOffset = ReadOffset(bytes, 8, path, "Localization_Data");
        if (groupTableOffset < HashRecordOffset ||
            groupTableOffset > valueTableOffset ||
            valueTableOffset > stringDataOffset ||
            stringDataOffset > bytes.Length)
        {
            throw new InvalidDataException(
                EditorText.Format("Localization_Loc2Offsets", path, groupTableOffset, valueTableOffset, stringDataOffset, bytes.Length));
        }

        var hashBytes = groupTableOffset - HashRecordOffset;
        var groupBytes = valueTableOffset - groupTableOffset;
        var valueBytes = stringDataOffset - valueTableOffset;
        if (hashBytes % HashRecordSize != 0 ||
            groupBytes % GroupRecordSize != 0 ||
            valueBytes % ValueRecordSize != 0)
        {
            throw new InvalidDataException(EditorText.Format("Localization_Alignment", "LOC2", path));
        }

        var hashRecordCount = hashBytes / HashRecordSize;
        var groupRecordCount = groupBytes / GroupRecordSize;
        if (hashRecordCount != groupRecordCount)
        {
            throw new InvalidDataException(
                EditorText.Format("Localization_Counts", path, hashRecordCount, groupRecordCount));
        }

        return new Loc2Layout(
            groupTableOffset,
            valueTableOffset,
            stringDataOffset,
            hashRecordCount,
            groupRecordCount,
            valueBytes / ValueRecordSize);
    }

    private static IReadOnlyDictionary<uint, CompiledValueGroup> ReadAndValidateIndex(
        byte[] bytes,
        string path,
        Loc2Layout layout)
    {
        var groups = new CompiledValueGroup[layout.GroupRecordCount];
        for (var groupIndex = 0; groupIndex < layout.GroupRecordCount; groupIndex++)
        {
            var groupOffset = checked(layout.GroupTableOffset + groupIndex * GroupRecordSize);
            var firstValueIndex = ReadUInt32(bytes, groupOffset);
            var valueCount = ReadUInt32(bytes, groupOffset + 4);
            if ((ulong)firstValueIndex + valueCount > (ulong)layout.ValueRecordCount)
            {
                throw new InvalidDataException(
                    EditorText.Format("Localization_Range", "LOC2", path, firstValueIndex, valueCount));
            }

            groups[groupIndex] = new CompiledValueGroup((int)firstValueIndex, (int)valueCount);
        }

        var groupByHash = new Dictionary<uint, CompiledValueGroup>(layout.HashRecordCount);
        for (var recordIndex = 0; recordIndex < layout.HashRecordCount; recordIndex++)
        {
            var recordOffset = HashRecordOffset + recordIndex * HashRecordSize;
            var hash = ReadUInt32(bytes, recordOffset);
            var groupIndex = ReadUInt32(bytes, recordOffset + 4);
            if (groupIndex >= layout.GroupRecordCount)
            {
                throw new InvalidDataException(
                    EditorText.Format("Localization_Group", path, groupIndex));
            }

            if (!groupByHash.TryAdd(hash, groups[groupIndex]) && hash != 0)
            {
                throw new InvalidDataException(
                    EditorText.Format("Localization_DuplicateHash", "LOC2", path, hash));
            }
        }

        return groupByHash;
    }

    // Legacy LOC uses the same compiled string colour controls as LOC2.
    internal static string DecodeValue(
        ReadOnlySpan<byte> valueBytes,
        string path,
        uint valueIndex,
        string format = "LOC2")
    {
        ReadOnlySpan<byte> colourOpen = "<c>"u8;
        ReadOnlySpan<byte> colourClose = "</c>"u8;
        var filtered = new List<byte>(valueBytes.Length);
        for (var index = 0; index < valueBytes.Length;)
        {
            var remaining = valueBytes[index..];
            if (remaining.StartsWith(colourOpen))
            {
                const int compiledColourTagLength = 3 + 6;
                if (remaining.Length < compiledColourTagLength)
                {
                    throw new InvalidDataException(
                        EditorText.Format("Localization_Tag", format, path, valueIndex));
                }

                index += compiledColourTagLength;
                continue;
            }

            if (remaining.StartsWith(colourClose))
            {
                index += colourClose.Length;
                continue;
            }

            filtered.Add(valueBytes[index]);
            index++;
        }

        return StrictUtf8.GetString(filtered.ToArray());
    }

    private static int ReadOffset(byte[] bytes, int offset, string path, string labelKey)
    {
        var value = ReadUInt32(bytes, offset);
        if (value > int.MaxValue)
        {
            throw new InvalidDataException(EditorText.Format("Localization_Loc2Offset", path, EditorText.Get(labelKey), value));
        }

        return (int)value;
    }

    private static uint ReadUInt32(byte[] bytes, int offset)
    {
        if (offset < 0 || offset > bytes.Length - sizeof(uint))
        {
            throw new InvalidDataException(EditorText.Format("Localization_ReadOffset", offset));
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, sizeof(uint)));
    }

    private sealed record Loc2Layout(
        int GroupTableOffset,
        int ValueTableOffset,
        int StringDataOffset,
        int HashRecordCount,
        int GroupRecordCount,
        int ValueRecordCount);
}
