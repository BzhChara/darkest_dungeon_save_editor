using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    private void ValidateProfile(SaveProfile profile)
    {
        var expectedEstatePath = Path.GetFullPath(Path.Combine(profile.ProfileDirectory, "persist.estate.json"));
        if (!expectedEstatePath.Equals(Path.GetFullPath(profile.EstateSavePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Estate save path is outside the selected profile directory.");
        }

        if (!File.Exists(expectedEstatePath))
        {
            throw new FileNotFoundException("persist.estate.json was not found in the selected profile.", expectedEstatePath);
        }

        RequireNoUnfinishedTransaction(_locations, profile);
    }

    internal static void RequireNoUnfinishedTransaction(SaveEditorLocations locations, SaveProfile profile)
    {
        RequireNoUnfinishedSave(locations, profile);
        var pending = ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).FirstOrDefault();
        if (pending.Backup is not null)
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_PendingMaintenance", pending.Backup));
    }

    internal static string[] BackupDirectories(string root)
    {
        try { return Directory.GetDirectories(root); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unreadable", root), error);
        }
    }

    // File.Exists also returns false for an inaccessible folder or a directory
    // occupying the marker path. Only an absent marker permits an edit.
    internal static bool HasJournalFile(string backup, string name)
    {
        try
        {
            var entry = new DirectoryInfo(backup).EnumerateFileSystemInfos(name).FirstOrDefault();
            if (entry is DirectoryInfo) throw new InvalidDataException(entry.FullName);
            return entry is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unreadable", Path.Combine(backup, name)), error);
        }
    }

    // Maintenance recovery may resume its own journal, but must not replace a map
    // that is still part of an interrupted multi-file save.
    internal static void RequireNoUnfinishedSave(SaveEditorLocations locations, SaveProfile profile)
    {
        foreach (var backup in ProfileBackupPaths.SaveTransactionDirectories(locations, profile).OrderDescending(StringComparer.OrdinalIgnoreCase))
        {
            var path = Path.Combine(backup, "transaction-state.json");
            string status, operation;
            try
            {
                if (!HasJournalFile(backup, "transaction-state.json")) continue;
                var state = JsonSupport.ReadObject(path);
                status = JsonSupport.ReadString(state, "status");
                if (status.Equals("committed", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("restored", StringComparison.OrdinalIgnoreCase)) continue;
                // Original stagecoach journals predate the operation field.
                operation = JsonSupport.ReadString(state, "operation");
                if (operation.Length == 0) operation = "add-stagecoach-hero";
            }
            catch (Exception error)
            {
                if (BelongsToOtherProfile(backup, profile)) continue;
                throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unreadable", path), error);
            }
            if (BelongsToOtherProfile(backup, profile)) continue;
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unfinished", operation, status, backup));
        }
    }

    // Copies may share both the account and slot. Only a readable manifest
    // identifying a different directory can exclude a pending or broken journal.
    private static bool BelongsToOtherProfile(string backup, SaveProfile profile)
    {
        if (!HasJournalFile(backup, "backup-manifest.json")) return false;
        var path = Path.Combine(backup, "backup-manifest.json");
        try
        {
            var recorded = JsonSupport.ReadString(JsonSupport.ReadObject(path), "ProfileDirectory");
            if (!Path.IsPathFullyQualified(recorded)) throw new InvalidDataException(path);
            return !ProfileBackupPaths.SameDirectory(recorded, profile.ProfileDirectory);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unreadable", path), error);
        }
    }

    private static void ValidateUnchangedDuringCopy(
        string livePath,
        string sourceCopyPath,
        string originalHash,
        string saveLabel)
    {
        var copyHash = ComputeSha256(sourceCopyPath);
        var currentHash = ComputeSha256(livePath);
        if (!copyHash.Equals(originalHash, StringComparison.OrdinalIgnoreCase) ||
            !currentHash.Equals(originalHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The {saveLabel} save changed while the edit workspace was being prepared.");
        }
    }

    private static string GetProfileSavePath(SaveProfile profile, string fileName)
    {
        return Path.GetFullPath(Path.Combine(profile.ProfileDirectory, fileName));
    }

    private static void ValidateRequiredSaveFile(string path, string fileName)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"{fileName} was not found in the selected profile.", path);
        }
    }

    private static void ValidatePreparedFile(
        SaveProfile profile,
        PreparedSaveFile preparedFile,
        string expectedFileName)
    {
        var expectedPath = GetProfileSavePath(profile, expectedFileName);
        if (!preparedFile.FileName.Equals(expectedFileName, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(preparedFile.TargetPath).Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Prepared {expectedFileName} target is outside the selected profile directory.");
        }

        ValidateRequiredSaveFile(expectedPath, expectedFileName);
        if (!File.Exists(preparedFile.EncodedPath))
        {
            throw new FileNotFoundException(
                $"Prepared encoded {expectedFileName} was not found.",
                preparedFile.EncodedPath);
        }
    }

    private static void ValidateActiveContentSnapshot(
        SaveProfile profile,
        ActiveContentSnapshot activeContent)
    {
        ActiveContentResolver.ValidateSourceBindings(activeContent.Resolution, activeContent.Sources);
        if (!ProfileBackupPaths.SameDirectory(activeContent.Profile.ProfileDirectory, profile.ProfileDirectory))
        {
            throw new InvalidOperationException(
                "The active content snapshot belongs to a different save profile.");
        }

        var gameSavePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        if (!File.Exists(gameSavePath) ||
            !ComputeSha256(gameSavePath).Equals(activeContent.SourceGameSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The active Mod/DLC configuration changed after the content catalog was loaded; reload the catalog.");
        }
    }

    private static IReadOnlyList<PreparedContentFileFingerprint> CaptureManifestFingerprints(
        IReadOnlyList<ActiveContentSource> sources)
    {
        return sources
            .Where(source => source.Kind is "workshop" or "local")
            .Select(source => Path.GetFullPath(Path.Combine(source.Directory, "modfiles.txt")))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => File.Exists(path)
                ? new PreparedContentFileFingerprint(path, true, ComputeSha256(path))
                : new PreparedContentFileFingerprint(path, false, string.Empty))
            .ToArray();
    }

    private static void ValidateManifestFingerprints(
        IReadOnlyList<PreparedContentFileFingerprint> fingerprints,
        string changeContext)
    {
        foreach (var fingerprint in fingerprints)
        {
            var exists = File.Exists(fingerprint.Path);
            if (exists != fingerprint.Exists ||
                (exists && !ComputeSha256(fingerprint.Path).Equals(
                    fingerprint.Sha256,
                    StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"An active Mod manifest changed {changeContext}: {fingerprint.Path}");
            }
        }
    }

    private static bool RevisionMatches(string leftPath, string rightPath)
    {
        using var left = File.OpenRead(leftPath);
        using var right = File.OpenRead(rightPath);
        if (left.Length < 8 || right.Length < 8)
        {
            return false;
        }

        left.Position = 4;
        right.Position = 4;
        Span<byte> leftRevision = stackalloc byte[4];
        Span<byte> rightRevision = stackalloc byte[4];
        left.ReadExactly(leftRevision);
        right.ReadExactly(rightRevision);
        return leftRevision.SequenceEqual(rightRevision);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string ComputeSha256(Stream stream)
    {
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value, JsonSupport.SerializerOptions), Utf8NoBom);
    }
}
