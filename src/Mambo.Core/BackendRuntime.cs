using CommunityToolkit.Mvvm.Messaging;
using Mambo.Core.BulletChat;
using Mambo.Core.Contracts;
using Mambo.Core.Data;
using Mambo.Core.Diagnostics;
using Mambo.Core.Images;
using Mambo.Core.Networking;
using Mambo.Core.Persistence;
using Mambo.Core.Playback;
using Mambo.Core.Reliability;
using Mambo.Core.Session;
using Mambo.Core.Subtitles;

namespace Mambo.Core;

/// <summary>真实平台层的显式组合根，前端只获取 Contracts 服务。外壳启动后调用一次 Session.RestoreAsync。</summary>
public sealed class BackendRuntime : IDisposable, IAsyncDisposable
{
    private Task? closing;
    private bool disposed;
    private IPlaybackSession? observedPlayback;
    private double lastVolume;
    private bool volumePending;
    private readonly ITimer volumeTimer;
    private Task volumeWrite = Task.CompletedTask;
    private readonly object volumeGate = new();
    private readonly IUiScheduler scheduler;
    private readonly IMessenger messenger;
    private readonly LocalSubtitleLibrary localSubtitleLibrary;
    public BackendRuntime(AppPaths paths, ISecretStore secrets, IUiScheduler scheduler, IMessenger messenger,
        Func<CancellationToken, Task<IPlayerEngine>> engineFactory, TimeProvider? clock = null,
        HttpMessageHandler? apiHandler = null, HttpMessageHandler? imageHandler = null, HttpMessageHandler? playbackHandler = null,
        IExternalPlayerValidator? externalPlayerValidator = null, HttpMessageHandler? bulletChatHandler = null)
    {
        ArgumentNullException.ThrowIfNull(engineFactory);
        this.scheduler = scheduler; this.messenger = messenger;
        clock ??= TimeProvider.System;
        Log = new(paths);
        Accounts = new();
        Settings = new(paths, scheduler, externalPlayerValidator);
        volumeTimer = clock.CreateTimer(state => _ = FlushVolume(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (Settings.StartupWarning is { } settingsWarning) Log.Error("读取设置", settingsWarning);
        Requests = new(clock);
        Api = new(Settings.Current.DeviceId, apiHandler);
        QueryCache = new(scheduler, new(paths, clock), clock);
        ImageCache = new(paths, clock);
        Images = new(Accounts, ImageCache, Settings.Current.DeviceId, clock, imageHandler, maxConcurrent: 12);
        Outbox = new(paths, Api, clock, error => Log.Error("停止记录死信", error));
        if (Outbox.StartupWarning is { } warning) Log.Error("读取播放进度记录", warning);
        playbackClient = playbackHandler is null ? StreamUrlResolver.CreateClient()
            : new HttpClient(playbackHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var preparer = new EntryPreparer(Api, new StreamUrlResolver(playbackClient), Settings.Current.DeviceId, paths, Requests);
        localSubtitleLibrary = new(Path.Combine(AppContext.BaseDirectory, "Subtitles"), Accounts,
            new LocalSubtitleTargetResolver(Api), error => Log.Error("字幕", error));
        Playback = new PlaybackCoordinator(Accounts, preparer, engineFactory, Api, Outbox, Settings, scheduler, messenger, clock,
            error => Log.Error("播放会话", error), new VideoQualityPreferences(Settings, Accounts),
            new TrackPreferences(Settings, Accounts), localSubtitleLibrary, Requests);
        bulletChatCache = new(paths, clock);
        bulletChatClient = new(bulletChatHandler, bulletChatCache);
        bulletChatHistory = new(paths, clock);
        // 只对内置引擎生效：外置 mpv 的界面与脚本归用户，演示会话没有真实片名可匹配。
        BulletChat = new BulletChatService(Playback, Settings, new DandanplayBulletChatProvider(bulletChatClient, bulletChatHistory, () => Accounts.Current?.Scope),
            scheduler, static kind => kind == EngineKind.Embedded, error => Log.Error("弹幕", error));
        Session = new(Api, secrets, Accounts, scheduler, messenger, Playback, clock,
            flush: (account, token) => Outbox.FlushAsync(account, TimeSpan.FromSeconds(3), token),
            clear: scope => Task.WhenAll(QueryCache.ClearAsync(scope), ImageCache.ClearAsync()),
            restoreQueries: QueryCache.Preload);
        Images.AuthenticationExpired += Session.NotifyAuthenticationExpired;
        Library = new(Accounts, Api, Requests, QueryCache, scheduler, messenger, Outbox);
        Preferences = new(Settings, Accounts, scheduler);
        Outbox.StartRetry(() => Accounts.Current);
        Outbox.Delivered += StopDelivered;
        Settings.CacheClearer = ClearCachesAsync;
        Settings.CacheScope = () => Accounts.Current?.Scope;
        Playback.SessionStarted += ObservePlayback;
        Playback.SessionEnded += StopObservingPlayback;
    }
    public AccountContext Accounts { get; }
    public SettingsStore Settings { get; }
    public RequestScheduler Requests { get; }
    public EmbyApi Api { get; }
    public QueryCache QueryCache { get; }
    public ImageByteCache ImageCache { get; }
    public ImageFetcher Images { get; }
    private readonly HttpClient playbackClient;
    private readonly BulletChatCache bulletChatCache;
    private readonly DandanplayClient bulletChatClient;
    private readonly BulletChatHistory bulletChatHistory;
    public PlaybackCoordinator Playback { get; }
    public BulletChatService BulletChat { get; }
    public StopOutbox Outbox { get; }
    public SessionManager Session { get; }
    public LibraryService Library { get; }
    public LibraryPreferences Preferences { get; }
    public AppLog Log { get; }
    private void StopDelivered(AccountSession account, StopReportRecord record)
    {
        // 当前上报由 PlaybackReporter 携带剧和季标识精准通知。此处只刷新补发的离线记录。
        if (record.ConfirmedWhileLive) return;
        scheduler.TryEnqueue(() =>
        {
            if (disposed || !ReferenceEquals(Accounts.Current, account)) return;
            messenger.Send(new PlaybackStopped(record.ItemId) { RefreshMissingParents = true });
        });
    }
    private async Task ClearCachesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var scope = Accounts.Current?.Scope;
            await Task.WhenAll(
                scope is null ? Task.CompletedTask : Task.Run(() => QueryCache.ResetAsync(scope, cancellationToken), cancellationToken),
                Task.Run(() => ImageCache.ClearAsync(cancellationToken), cancellationToken),
                Task.Run(() => bulletChatCache.Clear(cancellationToken), cancellationToken)).ConfigureAwait(false);
        }
        catch (AppException error) { Log.Error("清理缓存", error.Error); throw; }
    }
    private void ObservePlayback(object? sender, PlaybackSessionEventArgs args)
    {
        if (observedPlayback is not null) observedPlayback.SnapshotChanged -= PlaybackUpdated;
        observedPlayback = args.Session;
        lock (volumeGate)
            if (!volumePending && volumeWrite.IsCompleted) lastVolume = Settings.Current.Volume;
        observedPlayback.SnapshotChanged += PlaybackUpdated;
        _ = SetInitialVolumeAsync(args.Session);
    }
    private async Task SetInitialVolumeAsync(IPlaybackSession session)
    {
        try { await session.SetVolumeAsync(lastVolume).ConfigureAwait(false); }
        catch (AppException) { /* 会话可能已关闭。 */ }
    }
    private void PlaybackUpdated(object? sender, EventArgs args)
    {
        if (disposed || sender != observedPlayback || observedPlayback is null) return;
        if (observedPlayback.Snapshot.Phase != PlayerPhase.Failed) RememberVolume(observedPlayback);
    }
    private void RememberVolume(IPlaybackSession session)
    {
        var volume = session.Snapshot.Volume;
        lock (volumeGate)
        {
            if (volume == lastVolume) return;
            lastVolume = volume;
            volumePending = true;
            volumeTimer.Change(TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
        }
    }
    private Task FlushVolume()
    {
        lock (volumeGate)
        {
            if (volumePending && !disposed)
            {
                volumePending = false;
                volumeWrite = SaveVolumeAsync(volumeWrite, lastVolume);
            }
            return volumeWrite;
        }
    }
    private async Task SaveVolumeAsync(Task previous, double volume)
    {
        try { await previous.ConfigureAwait(false); await Settings.UpdateAsync(value => value with { Volume = volume }).ConfigureAwait(false); }
        catch (AppException error) { Log.Error("保存音量", error.Error); }
    }
    private void StopObservingPlayback(object? sender, PlaybackSessionEventArgs args)
    {
        if (observedPlayback != args.Session) return;
        RememberVolume(args.Session);
        _ = FlushVolume();
        observedPlayback.SnapshotChanged -= PlaybackUpdated; observedPlayback = null;
    }
    public Task CloseAsync() => closing ??= CloseCoreAsync();
    private async Task CloseCoreAsync()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        var observed = observedPlayback;
        try
        {
            if (Playback.Current is { } active)
                await active.CloseAsync(PlaybackEndReason.AppShutdown).ConfigureAwait(false);
        }
        finally
        {
            // 已开始的会话可能尚未送达最后一个通知。未开始的预览只有默认值，不能用来覆盖偏好。
            if (observed is not null) RememberVolume(observed);
            await FlushVolume().ConfigureAwait(false);
            // 即使播放器解绑失败也要完成独立的持久化，随后由关闭任务返回原始错误。
            try { await Outbox.FlushAsync(Accounts.Current, TimeSpan.FromSeconds(1.5), budget.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (AppException error) { Log.Error("退出停止上报", error.Error); }
            try { await QueryCache.FlushAsync().ConfigureAwait(false); }
            catch (AppException error) { Log.Error("保存查询快照", error.Error); }
        }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        volumeTimer.Dispose();
        Settings.CacheClearer = null;
        Settings.CacheScope = null;
        Playback.SessionStarted -= ObservePlayback; Playback.SessionEnded -= StopObservingPlayback;
        Outbox.Delivered -= StopDelivered;
        if (observedPlayback is not null) observedPlayback.SnapshotChanged -= PlaybackUpdated;
        Images.AuthenticationExpired -= Session.NotifyAuthenticationExpired;
        BulletChat.Dispose(); bulletChatClient.Dispose(); bulletChatHistory.Dispose();
        Preferences.Dispose(); Library.Dispose(); Session.Dispose(); Playback.Dispose();
        Images.Dispose(); ImageCache.Dispose(); QueryCache.Dispose(); Outbox.Dispose(); Requests.Dispose();
        playbackClient.Dispose(); localSubtitleLibrary.Dispose(); Api.Dispose(); Accounts.Dispose(); Settings.Dispose(); Log.Dispose();
    }
    public async ValueTask DisposeAsync()
    {
        try { await CloseAsync().ConfigureAwait(false); }
        finally
        {
            try
            {
                await Images.DisposeAsync().ConfigureAwait(false);
                await Outbox.DisposeAsync().ConfigureAwait(false);
                await QueryCache.DisposeAsync().ConfigureAwait(false);
                await ImageCache.DisposeAsync().ConfigureAwait(false);
            }
            finally { Dispose(); }
        }
    }
}
