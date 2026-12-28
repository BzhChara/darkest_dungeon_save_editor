using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    // The UI schedules the worker. Use the same task completion rules as an
    // async method, including the original cancellation exception and token.
    internal static Task<TResult> CommitAsTask<TResult>(Func<TResult> commit)
    {
        var completion = AsyncTaskMethodBuilder<TResult>.Create();
        try { completion.SetResult(commit()); }
        catch (Exception error) { completion.SetException(error); }
        return completion.Task;
    }

    internal static SaveCommitResult CommitSingle(SaveBackup backup, GuardedSaveReplacement replacement,
        Action validateAfter)
    {
        try
        {
            replacement.Replace();
            validateAfter();
            var result = new SaveCommitResult(backup.ProfileDirectory, replacement.TargetPath, backup.Directory,
                replacement.OriginalSha256, replacement.Verify(), DateTime.UtcNow);
            SaveCommitMarker.Publish(backup, result);
            replacement.Complete();
            return result;
        }
        catch (Exception error) when (replacement.HasReplaced)
        {
            SaveFileRecovery recovery;
            try { recovery = replacement.Recover(); }
            catch (Exception restoreError)
            {
                throw new AggregateException(EditorText.Format("SaveTransaction_SingleRecoveryFailed",
                    backup.Operation, replacement.TargetPath, backup.Directory, replacement.DisplacedPath), error, restoreError);
            }
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_SingleFailed", backup.Operation,
                replacement.TargetPath, GuardedSaveReplacement.DescribeRecovery(recovery), backup.Directory,
                replacement.DisplacedPath), error);
        }
    }

    private SaveCommitResult CommitSingleFile(SaveProfile profile, string sessionId, string operation, object details,
        string target, string encoded, string originalHash, string encodedHash,
        IReadOnlyList<PreparedContentFileFingerprint> manifests, IEnumerable<string?> definitions, Action validate)
    {
        RequireGameStopped();
        ValidateProfile(profile);
        validate();
        if (!ComputeSha256(target).Equals(originalHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Format("SaveGuard_TargetChangedAfterPreview", Path.GetFileName(target)));
        if (!ComputeSha256(encoded).Equals(encodedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Format("SaveGuard_PreparedFileChanged", Path.GetFileName(target)));

        var backup = ProfileSaveFiles.CreateBackup(_locations, profile, sessionId, operation, details, (target, originalHash));
        if (!ComputeSha256(target).Equals(originalHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Format("SaveGuard_ChangedDuringBackup", backup.Directory));

        var paths = definitions.Where(path => !string.IsNullOrWhiteSpace(path))
            .Append(Path.Combine(profile.ProfileDirectory, "persist.game.json"))
            .Concat(manifests.Where(file => file.Exists).Select(file => file.Path))
            .Select(path => Path.GetFullPath(path!)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        var locks = new List<FileStream>();
        try
        {
            foreach (var path in paths) locks.Add(File.OpenRead(path));
            validate();
            using var replacement = CreateReplacement(target, encoded, originalHash, encodedHash);
            return CommitSingle(backup, replacement, validate);
        }
        finally
        {
            foreach (var stream in locks) stream.Dispose();
        }
    }

    private MultiFileSaveCommitResult CommitFiles(SaveProfile profile, string sessionId, string operation,
        IReadOnlyList<PreparedSaveFile> files, object details, Action<IReadOnlyList<PreparedSaveFile>, bool> validate,
        object? stateDetails = null, IReadOnlyList<PreparedSaveFile>? resultOrder = null)
    {
        validate([], true);
        var backup = ProfileSaveFiles.CreateBackup(_locations, profile, sessionId, operation, details,
            files.Select(file => (file.TargetPath, file.OriginalSha256)).ToArray());
        var replacements = new List<GuardedSaveReplacement>();
        var replaced = new List<PreparedSaveFile>();
        var published = false;
        void State(string status, string? error = null)
        {
            var record = backup.Record(stateDetails ?? new { });
            record.Add("ProfileDirectory", profile.ProfileDirectory);
            record.Add("updatedAtUtc", DateTime.UtcNow);
            record.Add("status", status);
            record.Add("replacedFiles", JsonSerializer.SerializeToNode(replaced.Select(file =>
                Path.GetRelativePath(profile.ProfileDirectory, file.TargetPath))));
            record.Add("error", error);
            SaveCommitMarker.WriteAtomic(backup.PendingPath, record, update: true);
        }

        void TryState(string status, Exception error)
        {
            // A journal failure must never interrupt rollback.
            try { State(status, error.Message); }
            catch (Exception) { }
        }

        State("backup_complete");
        try
        {
            foreach (var file in files)
            {
                validate(replaced, false);
                State("replacing_" + file.FileName);
                var replacement = CreateReplacement(file.TargetPath, file.EncodedPath, file.OriginalSha256, file.EncodedSha256);
                replacements.Add(replacement);
                try { replacement.Replace(); }
                finally { if (replacement.HasReplaced) replaced.Add(file); }
                State("replaced_" + file.FileName);
            }

            validate(replaced, true);
            var results = (resultOrder ?? files).Select(file => new SaveFileCommitResult(file.FileName,
                file.TargetPath, file.OriginalSha256, replacements.Single(item =>
                    item.TargetPath.Equals(Path.GetFullPath(file.TargetPath), StringComparison.OrdinalIgnoreCase)).Verify())).ToArray();
            var result = new MultiFileSaveCommitResult(profile.ProfileDirectory, backup.Directory, results, DateTime.UtcNow);
            SaveCommitMarker.Publish(backup, result);
            published = true;
            File.Delete(backup.PendingPath);
            foreach (var replacement in replacements) replacement.Complete();
            return result;
        }
        catch (Exception error)
        {
            TryState("commit_failed_restoring", error);
            var failures = new List<Exception>();
            if (published)
            {
                try { File.Delete(Path.Combine(backup.Directory, "commit-result.json")); }
                catch (Exception cleanup) { failures.Add(cleanup); }
            }
            RestoreReplacedFiles(files, replacements, failures);
            if (failures.Count > 0)
            {
                TryState("restore_failed", failures[0]);
                throw new AggregateException(EditorText.Format("SaveTransaction_RecoveryFailed", operation, backup.Directory, backup.PendingPath),
                    new[] { error }.Concat(failures));
            }
            backup.ClearPendingAfterRollback(error);
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_Restored", operation, backup.Directory), error);
        }
        finally
        {
            foreach (var replacement in replacements) replacement.Dispose();
        }
    }

    private static void RestoreReplacedFiles(IReadOnlyList<PreparedSaveFile> allFiles,
        IReadOnlyList<GuardedSaveReplacement> replacements, List<Exception> restoreErrors)
    {
        foreach (var replacement in replacements.Reverse())
        {
            try
            {
                var recovery = replacement.Recover();
                if (recovery is SaveFileRecovery.KeptExternal or SaveFileRecovery.RestoredExternal)
                    throw new IOException(GuardedSaveReplacement.DescribeRecovery(recovery));
            }
            catch (Exception error)
            {
                restoreErrors.Add(new IOException(EditorText.Format("SaveTransaction_FileRecoveryFailed",
                    replacement.TargetPath, replacement.DisplacedPath), error));
            }
        }

        foreach (var file in allFiles)
        {
            try
            {
                var replacement = replacements.SingleOrDefault(item => item.HasReplaced &&
                    item.TargetPath.Equals(file.TargetPath, StringComparison.OrdinalIgnoreCase));
                var currentHash = replacement is null ? ComputeSha256(file.TargetPath) : replacement.CurrentHash();
                if (!currentHash.Equals(file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    restoreErrors.Add(new IOException(
                        $"After rollback, {file.FileName} does not match the file used for preview."));
                }
            }
            catch (Exception error)
            {
                restoreErrors.Add(error);
            }
        }
    }
}
