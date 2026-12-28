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
            throw new InvalidOperationException(EditorText.Format("SaveGuard_WrongTarget", "persist.estate.json"));
        }

        ValidateRequiredSaveFile(expectedEstatePath, "persist.estate.json");

        RequireNoUnfinishedTransaction(_locations, profile);
    }

    internal static void RequireNoUnfinishedTransaction(SaveEditorLocations locations, SaveProfile profile)
    {
        RequireNoUnfinishedSave(locations, profile);
        var pending = ManagedBattleEncounterBridgeService.PendingMaintenance(locations, profile).FirstOrDefault();
        if (pending.Backup is not null)
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_PendingMaintenance", pending.Backup, pending.Path));
    }

    // Only outstanding writes have a journal. A recovered or committed save has none.
    internal static void RequireNoUnfinishedSave(SaveEditorLocations locations, SaveProfile profile)
    {
        foreach (var (path, backup, state) in ProfileBackupPaths.PendingRecords(locations, profile, maintenance: false))
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unfinished",
                JsonSupport.ReadString(state, "operation"), JsonSupport.ReadString(state, "status"), backup, path));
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
            throw new InvalidOperationException(EditorText.Format("SaveGuard_ChangedDuringCopy", saveLabel));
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
            throw new FileNotFoundException(EditorText.Format("SaveGuard_MissingFile", fileName), path);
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
            throw new InvalidOperationException(EditorText.Format("SaveGuard_WrongTarget", expectedFileName));
        }

        ValidateRequiredSaveFile(expectedPath, expectedFileName);
        if (!File.Exists(preparedFile.EncodedPath))
        {
            throw new FileNotFoundException(EditorText.Format("SaveGuard_MissingPreparedFile", expectedFileName),
                preparedFile.EncodedPath);
        }
    }

    private static string ValidateActiveContentSnapshot(
        SaveProfile profile,
        ActiveContentSnapshot activeContent)
    {
        ActiveContentResolver.ValidateSourceBindings(activeContent.Resolution, activeContent.Sources);
        if (!ProfileBackupPaths.SameDirectory(activeContent.Profile.ProfileDirectory, profile.ProfileDirectory))
        {
            throw new InvalidOperationException(EditorText.Get("SaveGuard_CatalogProfileMismatch"));
        }

        var gameSavePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        var hash = File.Exists(gameSavePath) ? ComputeSha256(gameSavePath) : null;
        if (hash is null || !hash.Equals(activeContent.SourceGameSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(EditorText.Get("SaveGuard_GameChanged"));
        }
        return hash;
    }

    private static string ValidateTownSnapshot(SaveProfile profile, ActiveContentSnapshot content)
    {
        var gameHash = ValidateActiveContentSnapshot(profile, content);
        TownSceneGuard.RequireTown(ProfileGameState.FromVerifiedSnapshot(content));
        return gameHash;
    }

    // Reuse the observed hash only within this guard. The next guard starts from disk again.
    private static string? ReadTownSaveHash(SaveProfile profile, string name, string gameHash)
    {
        if (name == "persist.game.json") return gameHash;
        var path = GetProfileSavePath(profile, name);
        return File.Exists(path) ? ComputeSha256(path) : null;
    }

    internal static (T Catalog, IReadOnlyList<PreparedContentFileFingerprint> Fingerprints) ReadCatalogInputs<T>(
        ActiveContentSnapshot content, Func<ActiveContentSnapshot, T> load,
        IReadOnlyList<PreparedContentFileFingerprint>? expected = null)
    {
        var build = new CatalogBuild();
        using var scope = build.EnterRead();
        var fingerprints = CheckManifestInputs(content.Sources, expected, build.CaptureManifestHash);
        return (load(content), fingerprints);
    }

    private static IReadOnlyList<PreparedContentFileFingerprint> CheckManifestInputs(
        IReadOnlyList<ActiveContentSource> sources, IReadOnlyList<PreparedContentFileFingerprint>? expected,
        Func<string, string> hash)
    {
        if (expected is not null)
        {
            ValidateManifestFingerprints(expected, afterPreview: true, hash);
            return expected;
        }
        return sources
            .Where(source => source.Kind is "workshop" or "local")
            .Select(source => Path.GetFullPath(Path.Combine(source.Directory, "modfiles.txt")))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => File.Exists(path)
                ? new PreparedContentFileFingerprint(path, true, hash(path))
                : new PreparedContentFileFingerprint(path, false, string.Empty))
            .ToArray();
    }

    private static void ValidateManifestFingerprints(
        IReadOnlyList<PreparedContentFileFingerprint> fingerprints,
        bool afterPreview, Func<string, string>? hash = null)
    {
        hash ??= ComputeSha256;
        foreach (var fingerprint in fingerprints)
        {
            var exists = File.Exists(fingerprint.Path);
            if (exists != fingerprint.Exists ||
                (exists && !hash(fingerprint.Path).Equals(
                    fingerprint.Sha256,
                    StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(EditorText.Format(afterPreview
                    ? "SaveGuard_ManifestChangedAfterPreview" : "SaveGuard_ManifestChanged", fingerprint.Path));
            }
        }
    }

    private static PreparedContentFileFingerprint[] CaptureDefinitionFiles(IEnumerable<string> paths) =>
        paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new PreparedContentFileFingerprint(path, true, ComputeSha256(path))).ToArray();

    private static void ValidateDefinitionFiles(IEnumerable<PreparedContentFileFingerprint> files)
    {
        foreach (var file in files)
        {
            if (!File.Exists(file.Path))
                throw new InvalidOperationException(EditorText.Format("Inventory_DefinitionFileMissing", file.Path));
            if (!ComputeSha256(file.Path).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(EditorText.Format("Inventory_DefinitionFileChanged", file.Path));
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
