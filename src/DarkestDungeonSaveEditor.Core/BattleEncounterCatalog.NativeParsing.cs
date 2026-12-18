using System.Security.Cryptography;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

public static partial class BattleEncounterCatalog
{
    private static readonly UTF8Encoding EncounterUtf8 = new(false, true);

    // The digest covers the original bytes, including a BOM and any data after
    // a NUL. Only the native declaration reader decides where parsing stops.
    private sealed class MashDocument
    {
        internal string Sha256 { get; }
        private readonly Lazy<MashRecord[]> _records;
        private readonly Lazy<bool>? _declarationCheck;
        private bool _sawIndexedRow;
        internal IReadOnlyList<MashRecord> Records => _records.Value;

        internal MashDocument(string path, bool checkOnly)
        {
            var bytes = File.ReadAllBytes(path);
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            _records = new(() => ReadRows(bytes).ToArray());
            // A fingerprint or alias check needs only the first declaration.
            if (checkOnly)
                _declarationCheck = new(() => NativeDarkestReader.ReadRecordsFromText(Text(bytes))
                    .Any(record => record.Kind is "hall" or "room" or "boss"));
        }

        internal bool HasIndexedRows
        {
            get
            {
                if (_declarationCheck is not null) return _declarationCheck.Value;
                // A malformed later declaration still fails Records, but the
                // order check already found the first indexed declaration.
                try { return Records.Count != 0; }
                catch (InvalidDataException) when (_sawIndexedRow) { return true; }
            }
        }

        private static string Text(byte[] data)
        {
            using var reader = new StreamReader(new MemoryStream(data, writable: false));
            return reader.ReadToEnd();
        }

        private IEnumerable<MashRecord> ReadRows(byte[] data)
        {
            foreach (var record in NativeDarkestReader.ReadRecordsWithLocationsFromText(Text(data)))
            {
                var type = record.Kind switch { "hall" => 0, "room" => 1, "boss" => 2, _ => -1 };
                if (type < 0) continue;
                _sawIndexedRow = true;
                yield return new MashRecord(type, record);
            }
        }
    }

    // Decode each requested row once. Source, query, guard and placement index
    // belong to the occurrence of that row in a table, not to the file.
    private sealed class MashRecord(int type, NativeDarkestReader.Record record)
    {
        internal int MashType => type;
        internal int SourceLine { get; } = record.SourceLine;
        internal int RecordIndex { get; } = record.RecordIndex;
        private readonly Lazy<Formation> _formation = new(() => DecodeFormation(record.Body));
        internal Formation Decode() => _formation.Value;
    }

    private sealed record Formation(IReadOnlyList<string> Monsters, string? RoamingId, double Weight, bool ExtraSlots);

    private static Formation DecodeFormation(string body)
    {
        // Empty quoted actors occupy native slots. Only four 32-byte slots
        // reach AddMashEntry, including when the list is empty or missing.
        var slots = NativeDarkestReader.ReadRawStringSlots(body, ".types", 5).ToArray();
        var monsters = slots.Take(4).Select(token => ReadEncounterString(token, 31))
            .Where(token => token.Length > 0).ToArray();
        var roamingId = NativeDarkestReader.ReadString(body, ".random_dungeon_roaming_id") is { } value
            ? ReadEncounterString(value, 63) : null;
        return new(Array.AsReadOnly(monsters), roamingId, ReadNativeChance(body), slots.Length > 4);
    }

    private static string ReadEncounterString(string value, int maximumBytes)
    {
        var bytes = EncounterUtf8.GetBytes(value);
        return EncounterUtf8.GetString(bytes, 0, Math.Min(bytes.Length, maximumBytes));
    }

    // MashGuide uses GetFloat's last-field, native float and percent semantics;
    // only the consumer's absent-field default differs from the shared reader.
    private static double ReadNativeChance(string body) => NativeDarkestReader.ReadFloat(body, ".chance") ?? 0;
}
