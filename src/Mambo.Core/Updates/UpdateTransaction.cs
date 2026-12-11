using System.Text.Json;
using Mambo.Core.Contracts;

namespace Mambo.Core.Updates;

/// <summary>只改动发布清单中的应用文件。先备份并落盘日志，再替换；失败时恢复。</summary>
public static class UpdateTransaction
{
    private const string CleanupPrefix = UpdateFiles.TransactionDirectory + "-cleanup-";

    public static Task VerifyAsync(string applicationDirectory, string stagingDirectory, CancellationToken token = default) =>
        VerifyAsync(applicationDirectory, stagingDirectory, UpdateFiles.ReadManifest(UpdateFiles.Resolve(stagingDirectory, "update.json")), token);

    public static async Task VerifyAsync(string applicationDirectory, string stagingDirectory, ComponentUpdateManifest manifest, CancellationToken token = default)
    {
        UpdateFiles.EnsurePlainPath(applicationDirectory);
        UpdateFiles.EnsurePlainPath(stagingDirectory);
        UpdateFiles.Validate(manifest);
        var payload = Path.Combine(stagingDirectory, "payload");
        foreach (var file in manifest.Components.SelectMany(static c => c.Files))
        {
            var staged = UpdateFiles.Resolve(payload, file.Path);
            var source = File.Exists(staged) ? staged : UpdateFiles.Resolve(applicationDirectory, file.Path);
            if (!await UpdateFiles.MatchesAsync(source, file, token).ConfigureAwait(false))
                throw new AppUpdateException("更新文件发生变化或不完整，请重新下载。");
        }
    }

    public static Task ApplyAsync(string applicationDirectory, string stagingDirectory, CancellationToken token = default) =>
        ApplyCoreAsync(applicationDirectory, stagingDirectory, null, token);

    public static Task ApplyAsync(string applicationDirectory, string stagingDirectory, ComponentUpdateManifest manifest, CancellationToken token = default) =>
        ApplyCoreAsync(applicationDirectory, stagingDirectory, manifest, token);

    private static async Task ApplyCoreAsync(string applicationDirectory, string stagingDirectory, ComponentUpdateManifest? manifest, CancellationToken token)
    {
        var root = Path.GetFullPath(applicationDirectory);
        var transaction = Path.Combine(root, UpdateFiles.TransactionDirectory);
        UpdateFiles.EnsurePlainPath(transaction);
        CleanDetachedTransactions(root);
        if (Directory.Exists(transaction)) throw new AppUpdateException("上次更新尚未恢复，请先恢复后重试。");
        manifest ??= UpdateFiles.ReadManifest(UpdateFiles.Resolve(stagingDirectory, "update.json"));
        await VerifyAsync(root, stagingDirectory, manifest, token).ConfigureAwait(false);
        var files = manifest.Components.SelectMany(static c => c.Files).ToArray();
        var targetPaths = files.Select(static f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changes = new List<UpdateFile>();
        foreach (var file in files)
            if (!await UpdateFiles.MatchesAsync(UpdateFiles.Resolve(root, file.Path), file, token).ConfigureAwait(false)) changes.Add(file);
        // Obsolete shipped files are removed only when they still match the old release.
        // Custom files, the uninstaller and user-modified old files are preserved.
        var obsolete = new List<string>();
        var installedPath = UpdateFiles.Resolve(root, "release-manifest.json");
        if (File.Exists(installedPath))
        {
            if (new FileInfo(installedPath).Length > UpdateFiles.MaximumManifestBytes) throw UpdateFiles.Invalid();
            var installed = JsonSerializer.Deserialize(File.ReadAllBytes(installedPath), ComponentJsonContext.Default.InstalledReleaseManifest);
            if (installed?.Files is not { Length: <= 10000 }) throw UpdateFiles.Invalid();
            if (!ReleaseVersion.TryParse(installed.Version, out var installedVersion) ||
                !ReleaseVersion.TryParse(manifest.Version, out var targetVersion) || targetVersion.CompareTo(installedVersion) <= 0)
                throw new AppUpdateException("这个更新已过期，请重新检查更新。");
            foreach (var file in installed.Files)
            {
                UpdateFiles.ValidateFile(file);
                if (!targetPaths.Contains(file.Path) && await UpdateFiles.MatchesAsync(UpdateFiles.Resolve(root, file.Path), file, token).ConfigureAwait(false))
                    obsolete.Add(file.Path);
            }
        }
        var touched = changes.Select(static file => file.Path).Concat(obsolete).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var existing = touched.Where(path => File.Exists(UpdateFiles.Resolve(root, path))).ToArray();
        var added = touched.Except(existing, StringComparer.OrdinalIgnoreCase).ToArray();
        Directory.CreateDirectory(transaction);
        try
        {
            foreach (var relative in existing)
            {
                token.ThrowIfCancellationRequested();
                var backup = UpdateFiles.Resolve(Path.Combine(transaction, "backup"), relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(UpdateFiles.Resolve(root, relative), backup);
            }
            foreach (var file in changes)
            {
                token.ThrowIfCancellationRequested();
                var next = UpdateFiles.Resolve(Path.Combine(transaction, "next"), file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(next)!);
                File.Copy(UpdateFiles.Resolve(Path.Combine(stagingDirectory, "payload"), file.Path), next);
                if (!await UpdateFiles.MatchesAsync(next, file, token).ConfigureAwait(false))
                    throw new AppUpdateException("更新文件发生变化或不完整，请重新下载。");
            }
            // No application file is touched until every backup and replacement is ready.
            WriteDurable(Path.Combine(transaction, "journal.tmp"), JsonSerializer.SerializeToUtf8Bytes(new UpdateJournal(existing, added), ComponentJsonContext.Default.UpdateJournal));
            File.Move(Path.Combine(transaction, "journal.tmp"), Path.Combine(transaction, "journal.json"));
            foreach (var file in changes)
            {
                token.ThrowIfCancellationRequested();
                var destination = UpdateFiles.Resolve(root, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(UpdateFiles.Resolve(Path.Combine(transaction, "next"), file.Path), destination, overwrite: true);
            }
            foreach (var relative in obsolete) File.Delete(UpdateFiles.Resolve(root, relative));
            foreach (var file in files)
                if (!await UpdateFiles.MatchesAsync(UpdateFiles.Resolve(root, file.Path), file, token).ConfigureAwait(false))
                    throw new AppUpdateException("更新后校验失败，正在恢复原版本。");
            WriteDurable(Path.Combine(transaction, "committed"), [1]);
        }
        catch
        {
            Recover(root);
            throw;
        }
        // Cleanup failure must never roll back a committed update.
        try { RetireTransaction(transaction); }
        catch (Exception error) when (IsCleanupError(error)) { }
    }

    public static void Recover(string applicationDirectory)
    {
        var root = Path.GetFullPath(applicationDirectory);
        var transaction = Path.Combine(root, UpdateFiles.TransactionDirectory);
        UpdateFiles.EnsurePlainPath(transaction);
        CleanDetachedTransactions(root);
        if (!Directory.Exists(transaction)) return;
        var journalPath = Path.Combine(transaction, "journal.json");
        if (!File.Exists(Path.Combine(transaction, "committed")) && File.Exists(journalPath))
        {
            UpdateFiles.EnsurePlainPath(journalPath);
            if (new FileInfo(journalPath).Length > UpdateFiles.MaximumManifestBytes) throw UpdateFiles.Invalid();
            var journal = JsonSerializer.Deserialize(File.ReadAllBytes(journalPath), ComponentJsonContext.Default.UpdateJournal);
            if (journal?.Existing is not { Length: <= 10000 } || journal.Added is not { Length: <= 10000 }) throw UpdateFiles.Invalid();
            // Reject the whole recovery plan before restoring or deleting any application file.
            foreach (var relative in journal.Existing.Concat(journal.Added)) UpdateFiles.ValidateRelativePath(relative);
            foreach (var relative in journal.Existing)
            {
                var backup = UpdateFiles.Resolve(Path.Combine(transaction, "backup"), relative);
                var destination = UpdateFiles.Resolve(root, relative);
                // Leave unchanged/locked files alone; a failure may have happened before their replacement.
                if (File.Exists(destination) && FilesEqual(backup, destination)) continue;
                File.Copy(backup, destination, overwrite: true);
            }
            foreach (var relative in journal.Added) File.Delete(UpdateFiles.Resolve(root, relative));
        }
        RetireTransaction(transaction);
    }

    private static void RetireTransaction(string transaction)
    {
        var detached = Path.Combine(Path.GetDirectoryName(transaction)!, CleanupPrefix + Guid.NewGuid().ToString("N"));
        UpdateFiles.EnsurePlainPath(transaction);
        UpdateFiles.EnsurePlainPath(detached);
        Directory.Move(transaction, detached);
        TryClean(detached);
    }

    private static void CleanDetachedTransactions(string root)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root, CleanupPrefix + "*"))
                TryClean(directory);
        }
        catch (Exception error) when (IsCleanupError(error)) { }
    }

    private static bool IsCleanupError(Exception error) =>
        error is IOException or UnauthorizedAccessException or AppUpdateException;

    private static bool FilesEqual(string first, string second)
    {
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        return a.Length == b.Length && System.Security.Cryptography.SHA256.HashData(a).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(b));
    }

    internal static void WriteDurable(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    internal static void TryClean(string directory)
    {
        try { Clean(directory); }
        catch (Exception error) when (IsCleanupError(error)) { }
    }

    private static void Clean(string directory)
    {
        if (!Directory.Exists(directory)) return;
        UpdateFiles.EnsurePlainPath(directory);
        // Never follow a reparse point, including one added during an interrupted update.
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            UpdateFiles.EnsurePlainPath(entry);
            if (Directory.Exists(entry)) Clean(entry);
            else File.Delete(entry);
        }
        Directory.Delete(directory);
    }
}
