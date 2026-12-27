using System.Buffers.Binary;

namespace DarkestDungeonSaveEditor.Core;

internal static class LocLocalizationReader
{
    private const int HashRecordOffset = 8 + 4096;
    private const int RecordSize = 12;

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
        if (bytes.Length < HashRecordOffset)
        {
            throw new InvalidDataException(EditorText.Format("Localization_Short", "LOC", path));
        }

        var valueTableOffset = ReadOffset(bytes, 0, path);
        var stringDataOffset = ReadOffset(bytes, 4, path);
        if (valueTableOffset < HashRecordOffset || valueTableOffset > stringDataOffset ||
            stringDataOffset > bytes.Length)
        {
            throw new InvalidDataException(EditorText.Format("Localization_LocOffsets", path, valueTableOffset, stringDataOffset));
        }

        if ((valueTableOffset - HashRecordOffset) % RecordSize != 0 ||
            (stringDataOffset - valueTableOffset) % RecordSize != 0)
        {
            throw new InvalidDataException(EditorText.Format("Localization_Alignment", "LOC", path));
        }

        var valueCount = (stringDataOffset - valueTableOffset) / RecordSize;
        var groups = ReadAndValidateIndex(bytes, path, valueTableOffset, valueCount);
        var diagnostics = new LocalizationEntryDiagnostics(path);
        var values = CompiledLocalizationValueReader.Read(
            bytes, path, "LOC", valueTableOffset, stringDataOffset, valueCount, diagnostics);
        return new(groups, values, diagnostics);
    }

    private static IReadOnlyDictionary<uint, CompiledValueGroup> ReadAndValidateIndex(
        byte[] bytes,
        string path,
        int valueTableOffset,
        int valueCount)
    {
        var groups = new Dictionary<uint, CompiledValueGroup>();
        for (var offset = HashRecordOffset; offset < valueTableOffset; offset += RecordSize)
        {
            // Unlike LOC2, LOC stores each hash's value count and first index here,
            // without a separate group table. The bucket table is not needed for lookup.
            var hash = ReadUInt32(bytes, offset);
            var count = ReadUInt32(bytes, offset + 4);
            var first = ReadUInt32(bytes, offset + 8);
            if ((ulong)first + count > (ulong)valueCount)
            {
                throw new InvalidDataException(EditorText.Format("Localization_Range", "LOC", path, first, count));
            }

            if (!groups.TryAdd(hash, new CompiledValueGroup((int)first, (int)count)) && hash != 0)
            {
                throw new InvalidDataException(EditorText.Format("Localization_DuplicateHash", "LOC", path, hash));
            }
        }

        return groups;
    }

    private static int ReadOffset(byte[] bytes, int offset, string path)
    {
        var value = ReadUInt32(bytes, offset);
        if (value > int.MaxValue)
        {
            throw new InvalidDataException(EditorText.Format("Localization_LocOffset", path, value));
        }

        return (int)value;
    }

    private static uint ReadUInt32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, sizeof(uint)));
}
