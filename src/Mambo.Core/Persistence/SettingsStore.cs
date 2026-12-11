using System.Text.Json;
using System.Text.Json.Serialization;
using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using static Mambo.Core.Persistence.SettingsMigrations;

namespace Mambo.Core.Persistence;

public sealed record SettingsDocument
{
    public int Version { get; init; } = 1;
    [JsonRequired]
    public AppSettings Settings { get; init; } = new() { DeviceId = Guid.NewGuid() };
    public ConnectionDefaults Connection { get; init; } = new();
    public Dictionary<string, LibraryQuery> Preferences { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, VideoQualityMode> VideoQualityPreferences { get; init; } = new(StringComparer.Ordinal);
    public long AudioLanguageRevision { get; init; }
    public long SubtitleLanguageRevision { get; init; }
    public Dictionary<string, TrackPreferenceRecord> TrackPreferences { get; init; } = new(StringComparer.Ordinal);
}

public sealed class SettingsStore : ISettingsService, IDisposable
{
    private readonly AppPaths paths;
    private readonly IUiScheduler scheduler;
    private readonly IExternalPlayerValidator? externalPlayerValidator;
    private readonly SemaphoreSlim writer = new(1, 1);
    private SettingsDocument document;
    private volatile bool disposed;
    private int externalPlayerStatus;
    private long validationGeneration;
    private CancellationTokenSource? validationCancellation;
    public SettingsStore(AppPaths paths, IUiScheduler scheduler, IExternalPlayerValidator? externalPlayerValidator = null)
    {
        this.paths = paths; this.scheduler = scheduler;
        this.externalPlayerValidator = externalPlayerValidator;
        var primary = Load(paths.Settings);
        document = primary?.Document ?? Load(paths.Settings + ".bak")?.Document ?? new SettingsDocument();
        // 恢复备份或首次生成设备标识后修复主文件；不能用损坏的主文件覆盖有效备份。
        if (primary is null || primary.NeedsRewrite) AtomicFile.WriteAsync(paths.Settings, Serialize(document)).GetAwaiter().GetResult();
        externalPlayerStatus = (int)StatusFor(document.Settings);
    }
    public AppSettings Current => Volatile.Read(ref document).Settings;
    public ConnectionDefaults ConnectionDefaults => Volatile.Read(ref document).Connection;
    public ExternalPlayerStatus ExternalPlayerStatus => (ExternalPlayerStatus)Volatile.Read(ref externalPlayerStatus);
    public string LogDirectory => Path.Combine(paths.Root, "logs");
    public event EventHandler? Changed;
    public Task UpdateAsync(AppSettings settings, CancellationToken cancellationToken = default) => UpdateAsync(_ => settings, cancellationToken);
    public Task UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default) => MutateAsync(current =>
    {
        ArgumentNullException.ThrowIfNull(update);
        var value = update(current.Settings);
        Validate(value);
        if (value.DeviceId != current.Settings.DeviceId) throw Invalid("设备标识不可修改。");
        // 指纹只允许由验证器产生；表单更新不能替换它。修改路径会撤销原批准。
        if (value.ExternalMpvApproval is not null && value.ExternalMpvApproval != current.Settings.ExternalMpvApproval)
            throw ApprovalRequired("请通过验证按钮批准外部播放器。");
        if (!SamePath(value.ExternalMpvPath, current.Settings.ExternalMpvPath))
            value = value with { PlaybackMode = PlaybackMode.Embedded, ExternalMpvApproval = null };
        if (value.PlaybackMode == PlaybackMode.External && !MatchesApproval(value))
            throw ApprovalRequired("请先验证外部播放器，再启用外部播放。");
        var audioChanged = value.PreferredAudioLanguage != current.Settings.PreferredAudioLanguage;
        var subtitleChanged = value.PreferredSubtitleLanguage != current.Settings.PreferredSubtitleLanguage;
        return current with
        {
            Settings = value,
            AudioLanguageRevision = audioChanged ? checked(current.AudioLanguageRevision + 1) : current.AudioLanguageRevision,
            SubtitleLanguageRevision = subtitleChanged ? checked(current.SubtitleLanguageRevision + 1) : current.SubtitleLanguageRevision,
            TrackPreferences = audioChanged || subtitleChanged ? ClearTrackKinds(current.TrackPreferences, audioChanged, subtitleChanged) : current.TrackPreferences,
        };
    }, cancellationToken);
    public Task SaveConnectionDefaultsAsync(ConnectionDefaults defaults, CancellationToken cancellationToken = default) => MutateAsync(current =>
    {
        if (defaults.UserName.Length > 256 || System.Text.Encoding.UTF8.GetByteCount(defaults.ServerAddress) > 2048) throw Invalid("服务器表单输入过长。");
        return current with { Connection = defaults };
    }, cancellationToken);
    public async Task ValidateExternalPlayerAsync(string path, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long generation;
        ExternalPlayerStatus previous;
        await writer.WaitAsync(cancellation.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            validationCancellation?.Cancel();
            generation = ++validationGeneration;
            validationCancellation = cancellation;
            previous = ExternalPlayerStatus == ExternalPlayerStatus.Validating ? StatusFor(document.Settings) : ExternalPlayerStatus;
            SetStatus(ExternalPlayerStatus.Validating);
        }
        finally { writer.Release(); }
        Publish();

        try
        {
            if (externalPlayerValidator is null) throw ApprovalRequired("外部播放器验证服务尚未就绪。");
            var approval = await externalPlayerValidator.ValidateAsync(path, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            await writer.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                if (disposed || generation != validationGeneration) return;
                var settings = document.Settings with { ExternalMpvPath = approval.Path, ExternalMpvApproval = approval };
                if (!MatchesApproval(settings)) throw Invalid("外部播放器验证结果无效。");
                // 基于此刻的设置合并，保留验证期间音量、主题等独立更新。
                await SaveLockedAsync(document with { Settings = settings }, cancellation.Token).ConfigureAwait(false);
                SetStatus(ExternalPlayerStatus.Approved);
            }
            finally { writer.Release(); }
            Publish();
        }
        catch (OperationCanceledException)
        {
            await RestoreStatusAsync(generation, previous).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is AppException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            try { await InvalidateApprovalAsync(generation, cancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                await RestoreStatusAsync(generation, previous).ConfigureAwait(false);
                throw;
            }
            if (exception is AppException) throw;
            throw Invalid("无法验证外部播放器，请重新选择有效的 mpv 程序。");
        }
        finally
        {
            await writer.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { if (ReferenceEquals(validationCancellation, cancellation)) validationCancellation = null; }
            finally { writer.Release(); }
        }
    }

    /// <summary>创建外部引擎前复核已批准指纹；文件变动只能通过用户再次验证批准。</summary>
    public async Task<ExternalMpvApproval?> GetApprovedExternalPlayerAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var settings = Current;
        if (settings.PlaybackMode != PlaybackMode.External) return null;
        var approval = settings.ExternalMpvApproval;
        var generation = Volatile.Read(ref validationGeneration);
        var valid = approval is not null && MatchesApproval(settings) && externalPlayerValidator is not null &&
            await externalPlayerValidator.VerifyAsync(approval, cancellationToken).ConfigureAwait(false);
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = document.Settings;
            if (generation != validationGeneration || current.PlaybackMode != PlaybackMode.External || current.ExternalMpvApproval != approval ||
                !SamePath(current.ExternalMpvPath, settings.ExternalMpvPath)) return null;
            if (valid) return approval;
            await SaveLockedAsync(document with { Settings = current with { PlaybackMode = PlaybackMode.Embedded, ExternalMpvApproval = null } }, cancellationToken).ConfigureAwait(false);
            ++validationGeneration;
            validationCancellation?.Cancel();
            SetStatus(ExternalPlayerStatus.Invalid);
        }
        finally { writer.Release(); }
        Publish();
        return null;
    }

    public Task<long> GetCacheSizeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => MeasureCache(cancellationToken), cancellationToken);
    }
    internal Func<CancellationToken, Task>? CacheClearer { get; set; }
    public Task ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return CacheClearer?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }
    internal LibraryQuery Preference(string key) => Volatile.Read(ref document).Preferences.GetValueOrDefault(key) ?? new();
    internal Task SavePreferenceAsync(string key, LibraryQuery? query, CancellationToken token) => MutateAsync(current =>
    {
        var preferences = new Dictionary<string, LibraryQuery>(current.Preferences, StringComparer.Ordinal);
        if (query is null) preferences.Remove(key); else preferences[key] = query;
        return current with { Preferences = preferences };
    }, token);
    internal VideoQualityMode? VideoQualityPreference(string key) => Volatile.Read(ref document).VideoQualityPreferences.TryGetValue(key, out var mode) ? mode : null;
    internal Task SaveVideoQualityPreferenceAsync(string key, VideoQualityMode mode, CancellationToken token) => MutateAsync(current =>
    {
        if (!Enum.IsDefined(mode)) throw Invalid("画质模式无效。");
        // 整份文档每次保存都会重写，只留最近选择过的内容：这一项重新排到末尾，超出上限从最早的一端丢弃。
        var kept = current.VideoQualityPreferences.Where(pair => pair.Key != key).ToArray();
        var preferences = new Dictionary<string, VideoQualityMode>(StringComparer.Ordinal);
        foreach (var pair in kept.Skip(Math.Max(0, kept.Length - (VideoQualityPreferenceLimit - 1)))) preferences[pair.Key] = pair.Value;
        preferences[key] = mode;
        return current with { VideoQualityPreferences = preferences };
    }, token);
    internal TrackPreferenceEpoch CaptureTrackEpoch() => Epoch(Volatile.Read(ref document));
    private static TrackPreferenceEpoch Epoch(SettingsDocument current) => new(current.Settings.PreferredAudioLanguage,
        current.Settings.PreferredSubtitleLanguage, current.AudioLanguageRevision, current.SubtitleLanguageRevision);
    private static bool SameEpoch(SettingsDocument current, TrackKind kind, TrackPreferenceEpoch epoch) => kind == TrackKind.Audio ?
        current.AudioLanguageRevision == epoch.AudioRevision && current.Settings.PreferredAudioLanguage == epoch.AudioLanguage :
        current.SubtitleLanguageRevision == epoch.SubtitleRevision && current.Settings.PreferredSubtitleLanguage == epoch.SubtitleLanguage;
    internal TrackChoice? TrackPreference(string key, TrackKind kind, TrackPreferenceEpoch epoch)
    {
        var current = Volatile.Read(ref document);
        if (!SameEpoch(current, kind, epoch) || !current.TrackPreferences.TryGetValue(key, out var preference)) return null;
        return kind == TrackKind.Audio ? preference.Audio : preference.Subtitle;
    }
    internal Task SaveTrackPreferenceAsync(string key, TrackKind kind, TrackChoice? choice, TrackPreferenceEpoch epoch, CancellationToken token) => MutateAsync(current =>
    {
        // 校验在写锁内：语言改回原值也不允许旧会话复活已清空的选择。
        if (!SameEpoch(current, kind, epoch)) return current;
        var previous = current.TrackPreferences.GetValueOrDefault(key) ?? new();
        var record = kind == TrackKind.Audio ? previous with { Audio = choice } : previous with { Subtitle = choice };
        var preferences = new Dictionary<string, TrackPreferenceRecord>(StringComparer.Ordinal);
        var kept = current.TrackPreferences.Where(pair => pair.Key != key).ToArray();
        var present = record.Audio is not null || record.Subtitle is not null;
        foreach (var pair in kept.Skip(Math.Max(0, kept.Length - (TrackPreferenceLimit - (present ? 1 : 0))))) preferences[pair.Key] = pair.Value;
        if (present) preferences[key] = record;
        return current with { TrackPreferences = preferences };
    }, token);
    private static Dictionary<string, TrackPreferenceRecord> ClearTrackKinds(Dictionary<string, TrackPreferenceRecord> values, bool audio, bool subtitle)
    {
        var result = new Dictionary<string, TrackPreferenceRecord>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            var record = new TrackPreferenceRecord(audio ? null : value.Audio, subtitle ? null : value.Subtitle);
            if (record.Audio is not null || record.Subtitle is not null) result[key] = record;
        }
        return result;
    }
    private async Task MutateAsync(Func<SettingsDocument, SettingsDocument> update, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var value = update(document);
            if (ReferenceEquals(value, document)) return;
            var pathChanged = !SamePath(value.Settings.ExternalMpvPath, document.Settings.ExternalMpvPath);
            var approvalRemoved = document.Settings.ExternalMpvApproval is not null && value.Settings.ExternalMpvApproval is null;
            await SaveLockedAsync(value, token).ConfigureAwait(false);
            if (pathChanged || approvalRemoved)
            {
                ++validationGeneration;
                validationCancellation?.Cancel();
                SetStatus(string.IsNullOrEmpty(value.Settings.ExternalMpvPath) ? ExternalPlayerStatus.UsingEmbedded : ExternalPlayerStatus.Invalid);
            }
            else if (ExternalPlayerStatus != ExternalPlayerStatus.Validating && ExternalPlayerStatus != ExternalPlayerStatus.Invalid)
                SetStatus(StatusFor(value.Settings));
        }
        finally { writer.Release(); }
        Publish();
    }
    private async Task SaveLockedAsync(SettingsDocument value, CancellationToken token)
    {
        await AtomicFile.WriteAsync(paths.Settings, Serialize(value), true, token).ConfigureAwait(false);
        Volatile.Write(ref document, value);
    }
    private async Task RestoreStatusAsync(long generation, ExternalPlayerStatus previous)
    {
        await writer.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { if (!disposed && generation == validationGeneration) SetStatus(previous); }
        finally { writer.Release(); }
        Publish();
    }
    private async Task InvalidateApprovalAsync(long generation, CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed || generation != validationGeneration) return;
            await SaveLockedAsync(document with { Settings = document.Settings with { PlaybackMode = PlaybackMode.Embedded, ExternalMpvApproval = null } }, token).ConfigureAwait(false);
            SetStatus(ExternalPlayerStatus.Invalid);
        }
        finally { writer.Release(); }
        Publish();
    }
    private void SetStatus(ExternalPlayerStatus status) => Volatile.Write(ref externalPlayerStatus, (int)status);
    private void Publish() => scheduler.TryEnqueue(() => { if (!disposed) Changed?.Invoke(this, EventArgs.Empty); });
    private long MeasureCache(CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            // 不调用 AppPaths 的目录创建属性，也不扫描 outbox、日志或用户选择的目录。
            if (!IsOrdinaryDirectory(paths.Root)) return 0;
            var total = MeasureDirectory(Path.Combine(paths.Root, "cache"), token);
            var mpvRoot = Path.Combine(paths.Root, "mpv");
            if (IsOrdinaryDirectory(mpvRoot)) total = checked(total + MeasureDirectory(Path.Combine(mpvRoot, "shader-cache"), token));
            token.ThrowIfCancellationRequested();
            return total;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OverflowException)
        {
            throw new AppException(new(AppErrorKind.Persistence, ErrorCodes.PersistenceFailed, "无法读取缓存占用，请稍后重试。", true));
        }
    }
    private static long MeasureDirectory(string root, CancellationToken token)
    {
        if (!IsOrdinaryDirectory(root)) return 0;
        var boundary = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var directories = new Stack<string>();
        directories.Push(root);
        long total = 0;
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (!IsOrdinaryDirectory(directory)) continue;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Path.GetFullPath(entry).StartsWith(boundary, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry);
                        else total = checked(total + new FileInfo(entry).Length);
                    }
                    catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { }
                }
            }
            catch (DirectoryNotFoundException) { }
        }
        return total;
    }
    private static bool IsOrdinaryDirectory(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }
    private static ExternalPlayerStatus StatusFor(AppSettings value) => MatchesApproval(value) ? ExternalPlayerStatus.Approved :
        string.IsNullOrEmpty(value.ExternalMpvPath) ? ExternalPlayerStatus.UsingEmbedded : ExternalPlayerStatus.Invalid;
    private static byte[] Serialize(SettingsDocument value) => JsonSerializer.SerializeToUtf8Bytes(value, StorageJsonContext.Default.SettingsDocument);
    private static SettingsMigrationResult? Load(string path)
    {
        try
        {
            var bytes = AtomicFile.Read(path);
            return bytes is null ? null : SettingsMigrations.Apply(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or AppException) { return null; }
    }
    private static AppException ApprovalRequired(string text) => new(new(AppErrorKind.Player, ErrorCodes.ExternalApprovalRequired, text, false));
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Interlocked.Increment(ref validationGeneration);
        // 验证调用持有并释放其 CTS；Dispose 不销毁仍在使用的写锁。
        try { validationCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        Changed = null;
        CacheClearer = null;
    }
}
