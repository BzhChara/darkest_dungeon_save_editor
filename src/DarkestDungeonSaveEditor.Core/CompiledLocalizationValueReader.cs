using System.Buffers.Binary;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

internal static class CompiledLocalizationValueReader
{
    // Both binary formats use the same value records after validating their distinct layouts.
    public static string[] Read(
        byte[] bytes,
        string path,
        string format,
        int valueTableOffset,
        int stringDataOffset,
        int valueCount,
        LocalizationEntryDiagnostics diagnostics)
    {
        var values = new string[valueCount];
        for (var index = 0; index < valueCount; index++)
        {
            var recordOffset = checked(valueTableOffset + index * 12);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset, 4));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset + 4, 4));
            if ((ulong)offset + length > (ulong)(bytes.Length - stringDataOffset))
            {
                throw new InvalidDataException(EditorText.Format("Localization_StringBounds", format, path, index));
            }

            if (length == 0)
            {
                throw new InvalidDataException(EditorText.Format("Localization_StringEmpty", format, path, index));
            }

            var absoluteOffset = checked(stringDataOffset + (int)offset);
            var byteLength = checked((int)length);
            if (bytes[absoluteOffset + byteLength - 1] != 0)
            {
                throw new InvalidDataException(EditorText.Format("Localization_StringEnd", format, path, index));
            }

            // Catch only value decoding failures, never table/index/boundary errors.
            try
            {
                values[index] = Loc2LocalizationReader.DecodeValue(
                    bytes.AsSpan(absoluteOffset, byteLength - 1), path, (uint)index, format);
            }
            catch (DecoderFallbackException)
            {
                values[index] = string.Empty;
                diagnostics.Skip("CompiledLocalizationValueReader_001", "CompiledLocalizationValueReader_002", index);
            }
            catch (InvalidDataException)
            {
                values[index] = string.Empty;
                diagnostics.Skip("CompiledLocalizationValueReader_001", "CompiledLocalizationValueReader_003", index);
            }
        }

        return values;
    }
}
