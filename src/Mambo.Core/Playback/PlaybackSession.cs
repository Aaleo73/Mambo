using System.Collections.Immutable;
using System.Globalization;
using System.Threading.Channels;
using Mambo.Core.Contracts;
using Mambo.Core.Networking;
using Mambo.Core.Persistence;
using Mambo.Core.Session;

namespace Mambo.Core.Playback;

/// <summary>内置引擎在修改原生播放列表后核实保留条目，不依赖异步转发的 START_FILE。</summary>
public interface IPlaylistEntryReader
{
    long? FirstPlaylistEntryId { get; }
}

/// <summary>只有收件箱读循环改变播放状态；准备工作完成后投回收件箱。</summary>
public sealed partial class PlaybackSession : IPlaybackSession, IAsyncDisposable
{
    private static readonly string[] RemoveOldEntryCommand = ["playlist-remove", "0"];
    private const string VideoBindingStage = "playback.video.bind";
    private static readonly string[] StopCommand = ["stop"];
    private static readonly string[] NextCommand = ["playlist-next"];
    private static readonly string[] ClearUpcomingCommand = ["playlist-clear"];
    private readonly PlayRequest request;
    private readonly AccountSession account;
    private readonly IEntryPreparer preparer;
    private readonly Func<CancellationToken, Task<IPlayerEngine>> factory;
    private readonly PlaybackReporter reporter;
    private readonly IUiScheduler scheduler;
    private readonly TimeProvider clock;
    private readonly Action<PlaybackSession, PlaybackEndReason> ended;
    private readonly Action<PlaybackEntry, AppError> skipped;
    private readonly Action<AppError>? log;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Channel<Input> inbox = Channel.CreateUnbounded<Input>(new() { SingleReader = true });
    private readonly Dictionary<long, LoadedEntry> loaded = [];
    private readonly Dictionary<int, LoadedEntry> externalPlaylist = [];
    private readonly HashSet<LoadedEntry> preparedEntries = [];
    private readonly HashSet<int> preparing = [];
    private readonly List<Task> background = [];
    private readonly List<Task> preparationWork = [];
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SessionSnapshot snapshot;
    private IPlayerEngine? engine;
    private LoadedEntry? active;
    private LoadedEntry? appended;
    private ITimer? progressTimer, slowTimer, closeTimer;
    private int generation, consecutiveSkips, notificationQueued, throttleScheduled;
    private bool closing, finalized, switching, hasConfirmedPlayback;
    private ITimer? notificationTimer;
    private PlayRequest? retryRequest;
    private PlaybackEndReason closeReason;
    private Task lastStop = Task.CompletedTask;
    private double desiredVolume;
    private double desiredRate = 1;
    private bool desiredMuted;
    private Exception? closeError;
    private readonly Task actor;
    private long videoQualityRevision;
    private VideoQualityChange? videoQualityChange;
    private Task videoQualityWork = Task.CompletedTask;

    public PlaybackSession(PlayRequest request, AccountSession account, IEntryPreparer preparer,
        Func<CancellationToken, Task<IPlayerEngine>> factory, PlaybackReporter reporter,
        IUiScheduler scheduler, TimeProvider clock, double volume,
        Action<PlaybackSession, PlaybackEndReason> ended, Action<PlaybackEntry, AppError> skipped,
        Action<AppError>? log = null, EngineKind initialEngineKind = EngineKind.Embedded)
    {
        this.request = request; this.account = account; this.preparer = preparer; this.factory = factory;
        this.reporter = reporter; this.scheduler = scheduler; this.clock = clock;
        this.ended = ended; this.skipped = skipped; this.log = log;
        desiredVolume = volume;
        snapshot = new() { Entry = new(request.ItemId, "正在准备播放") { VersionKey = request.VersionKey }, Volume = volume,
            EngineKind = initialEngineKind, CapturedAtUtc = clock.GetUtcNow() };
        actor = RunAsync();
    }

    public SessionSnapshot Snapshot => Volatile.Read(ref snapshot);
    public IPlayerEngine? Engine => Volatile.Read(ref engine);
    public ISettingsService? Settings { get; internal set; }
    internal VideoQualityPreferences? VideoQualityPreferences { get; set; }
    public event EventHandler? SnapshotChanged;
    // 这些是后端桥接 API，前端只调用 VideoSurface.Attach/Detach。
    public event Action<IPlayerEngine?>? EngineChanged;
    public event Func<Task>? Detaching;
    public Task Completion => actor;
    internal void Start() => Post(() => { CaptureTrackSettings(); Initialize(); return Task.CompletedTask; });

    private async Task RunAsync()
    {
        await foreach (var input in inbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await input.Action().ConfigureAwait(false); input.Completion?.TrySetResult(); }
            catch (OperationCanceledException) { input.Completion?.TrySetCanceled(); }
            catch (Exception exception)
            {
                var error = SafeError(exception);
                if (input.Completion is { } completion) completion.TrySetException(new AppException(error));
                else if (!closing) Fail(error);
                else log?.Invoke(error);
            }
        }
        if (closeError is { } failure) closed.TrySetException(new AppException(SafeError(failure)));
        else closed.TrySetResult();
    }

    private bool Post(Func<Task> action) => inbox.Writer.TryWrite(new(action));
    internal async Task<(int Prepared, int Loaded, int Tasks)> SampleRetentionAsync(CancellationToken token)
    {
        (int, int, int) counts = default;
        await Command(() =>
        {
            counts = (preparedEntries.Count, loaded.Count, preparationWork.Count + background.Count);
            return Task.CompletedTask;
        }, token).ConfigureAwait(false);
        return counts;
    }
    private Task Command(Func<Task> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!inbox.Writer.TryWrite(new(async () =>
        {
            if (closing) throw new AppException(new(AppErrorKind.Contract, ErrorCodes.SessionClosed, "播放会话已关闭。", false));
            cancellationToken.ThrowIfCancellationRequested();
            await action().ConfigureAwait(false);
        }, completion))) throw new AppException(new(AppErrorKind.Contract, ErrorCodes.SessionClosed, "播放会话已关闭。", false));
        return completion.Task.WaitAsync(cancellationToken);
    }

    private void Initialize()
    {
        AdvanceGeneration();
        var epoch = generation;
        Update(snapshot with { Phase = PlayerPhase.Preparing, Error = null, IsSlowOpening = false });
        TrackPreparation(InitializeAsync(epoch));
    }
    private async Task InitializeAsync(int epoch)
    {
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, account.Token);
        try
        {
            var creatingEngine = factory(preparation.Token);
            var resolvingPlan = ResolveAndPublishPlanAsync(epoch, preparation.Token);
            try
            {
                await Task.WhenAll(resolvingPlan, creatingEngine).ConfigureAwait(false);
            }
            catch
            {
                if (creatingEngine.IsCompletedSuccessfully) await creatingEngine.Result.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            var plan = await resolvingPlan.ConfigureAwait(false);
            var owned = await creatingEngine.ConfigureAwait(false);
            if (preparation.IsCancellationRequested || !Post(async () =>
            {
                if (closing || epoch != generation) { await owned.DisposeAsync().ConfigureAwait(false); return; }
                engine = owned;
                if (owned.Kind != EngineKind.External)
                {
                    // 内置播放器恢复 Mambo 的偏好；外置 mpv 保留自己的配置和脚本状态。
                    await owned.SetAsync("volume", new MpvValue.Number(desiredVolume), lifetime.Token).ConfigureAwait(false);
                    await owned.SetAsync("speed", new MpvValue.Number(desiredRate), lifetime.Token).ConfigureAwait(false);
                    await owned.SetAsync("mute", new MpvValue.Flag(desiredMuted), lifetime.Token).ConfigureAwait(false);
                    await InitializeSubtitleEngineAsync(owned).ConfigureAwait(false);
                }
                scheduler.TryEnqueue(() => { if (Engine == owned && !finalized) EngineChanged?.Invoke(owned); });
                Track(background, ConsumeAsync(owned));
                Update(snapshot with { EngineKind = owned.Kind });
                Prepare(plan.SelectedIndex, plan.StartTicks, append: false);
            })) await owned.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Post(() => { if (!closing && epoch == generation) Fail(SafeError(exception)); return Task.CompletedTask; });
        }
    }

    private async Task<PreparedPlan> ResolveAndPublishPlanAsync(int epoch, CancellationToken cancellationToken)
    {
        var target = retryRequest ?? request;
        var plan = await preparer.ResolvePlanAsync(account, target, cancellationToken).ConfigureAwait(false);
        if (plan.Entries.IsDefaultOrEmpty || plan.SelectedIndex < 0 || plan.SelectedIndex >= plan.Entries.Length || plan.StartTicks < 0)
            throw InvalidCommand();
        if (target.VersionKey is { } version)
        {
            var selected = plan.Entries[plan.SelectedIndex] with { VersionKey = version };
            plan = plan with { Entries = plan.Entries.SetItem(plan.SelectedIndex, selected) };
        }
        Post(() =>
        {
            if (!closing && epoch == generation && !cancellationToken.IsCancellationRequested)
                Update(snapshot with { Entries = plan.Entries, CurrentEntryIndex = plan.SelectedIndex, AutoAdvanceIndex = null,
                    Entry = plan.Entries[plan.SelectedIndex], PositionTicks = plan.StartTicks });
            return Task.CompletedTask;
        });
        return plan;
    }
    private async Task ConsumeAsync(IPlayerEngine owner)
    {
        var shutdownSeen = false;
        try
        {
            await foreach (var message in owner.Events.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                // 原生连播可先于 actor 消费完成；阻止旧 sub-add 完成后向新条目写入旧手选。
                if (ReferenceEquals(owner, Engine) && message is EngineEvent.StartFile start)
                    Volatile.Write(ref nativeEntryStamp, new(owner, start.EntryId));
                shutdownSeen |= message is EngineEvent.Shutdown;
                Post(() => ReferenceEquals(owner, engine) ? HandleAsync(message) : Task.CompletedTask);
            }
        }
        catch (Exception) { /* 引擎结束与显式 Shutdown 走同一条状态路径。 */ }
        if (!shutdownSeen) Post(() => ReferenceEquals(owner, engine) ? HandleAsync(new EngineEvent.Shutdown()) : Task.CompletedTask);
    }

    private void AdvanceGeneration()
    {
        generation++;
        preparing.Clear();
    }

    private void Prepare(int index, long startTicks, bool append)
    {
        if (closing || index < 0 || index >= snapshot.Entries.Length) return;
        if (append && snapshot.StopAfterCurrent) return;
        if (append && engine?.Kind == EngineKind.External && externalPlaylist.ContainsKey(index)) return;
        var epoch = generation;
        if (!preparing.Add(index)) return;
        var entry = snapshot.Entries[index];
        // 跳过失败的预载后，片尾或用户可能在新目标准备好之前就要求切集。
        if (append && engine?.Kind == EngineKind.Embedded && index != snapshot.NextEntryIndex)
            Update(snapshot with { AutoAdvanceIndex = index });
        if (!append) { switching = true; Update(snapshot with { Phase = active?.Confirmed == true ? PlayerPhase.Interstitial : PlayerPhase.Preparing, Error = null }); }
        TrackPreparation(PrepareAsync(epoch, entry, index, startTicks, append));
    }
    private async Task PrepareAsync(int epoch, PlaybackEntry entry, int index, long startTicks, bool append)
    {
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, account.Token);
        try
        {
            if (entry.ItemId == request.ItemId && request.VersionKey is { } version)
                entry = entry with { VersionKey = version };
            var ready = await preparer.PrepareAsync(account, entry, startTicks, preparation.Token).ConfigureAwait(false);
            Post(() => closing || epoch != generation ? Task.CompletedTask : ResolveAsync(new(ready, index), 0, append));
        }
        catch (Exception exception)
        { Post(() => { if (!closing && epoch == generation) PreparationFailed(entry, index, append, SafeError(exception)); return Task.CompletedTask; }); }
    }
    private Task ResolveAsync(LoadedEntry entry, int candidateIndex, bool append)
    {
        if (candidateIndex >= entry.Prepared.Candidates.Length)
        {
            Stop(entry);
            var nativeFailure = entry.LastNativeFailure;
            var diagnosticId = nativeFailure?.DiagnosticId ?? Guid.NewGuid().ToString("N");
            var message = nativeFailure?.Status is { } nativeError
                ? $"片源无法播放，请重试。（错误代码：{nativeError.ToString(CultureInfo.InvariantCulture)}）"
                : "片源无法播放，请重试。";
            PreparationFailed(entry.Prepared.Entry, entry.Index, append, new(AppErrorKind.Player, ErrorCodes.PlaybackFailed,
                message, true, "playback.candidates.exhausted", nativeFailure?.Status, diagnosticId));
            return Task.CompletedTask;
        }
        var cleanup = candidateIndex > 0 && entry.Prepared.Candidates[candidateIndex - 1].PlayMethod == "Transcode" &&
            entry.Prepared.PlaybackInfo.PlaySessionId is { Length: > 0 } abandoned
            ? reporter.CleanupAsync(abandoned, TimeSpan.FromSeconds(1.5)) : Task.CompletedTask;
        entry.Candidate = null;
        entry.CandidateIndex = candidateIndex;
        preparedEntries.Add(entry);
        var epoch = generation;
        TrackPreparation(ResolveWorkerAsync(epoch, entry, candidateIndex, append, cleanup));
        return Task.CompletedTask;
    }
    private async Task ResolveWorkerAsync(int epoch, LoadedEntry entry, int candidateIndex, bool append, Task cleanup)
    {
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, account.Token);
        try
        {
            await cleanup.ConfigureAwait(false);
            if (epoch != Volatile.Read(ref generation))
            {
                Post(() => { Stop(entry); return Task.CompletedTask; });
                return;
            }
            var candidate = await preparer.ResolveCandidateAsync(account, entry.Prepared, candidateIndex, preparation.Token).ConfigureAwait(false);
            Post(() =>
            {
                if (!closing && epoch == generation) return LoadAsync(entry, candidate, append);
                Stop(entry);
                return Task.CompletedTask;
            });
        }
        catch (Exception exception)
        {
            Post(() =>
            {
                if (closing || epoch != generation) { Stop(entry); return Task.CompletedTask; }
                log?.Invoke(SafeError(exception));
                return ResolveAsync(entry, candidateIndex + 1, append);
            });
        }
    }
    private async Task LoadAsync(LoadedEntry entry, ResolvedCandidate candidate, bool append)
    {
        if (engine is null) return;
        try
        {
            append &= active is { Confirmed: true, Ended: false } ||
                (engine.Kind == EngineKind.External && externalPlaylist.Values.Any(value => !value.Ended && value != active));
            if (!append) await PrepareVideoQualityAsync(entry).ConfigureAwait(false);
            entry.Candidate = candidate;
            var fileOptions = engine.Kind == EngineKind.Embedded ? candidate.FileOptions
                .Where(pair => pair.Key is not ("aid" or "sid" or "sub-delay" or "secondary-sid" or "secondary-sub-pos" or "secondary-sub-delay"))
                .Concat(new KeyValuePair<string, string>[] { new("aid", "auto"),
                    new("sid", trackEpoch.SubtitleLanguage == "off" ? "no" : "auto"), new("sub-delay", "0"),
                    new("secondary-sid", "no"), new("secondary-sub-pos", "0"), new("secondary-sub-delay", "0") }).ToArray()
                : (IReadOnlyList<KeyValuePair<string, string>>)candidate.FileOptions;
            entry.NativeId = await engine.LoadAsync(candidate.Url.Address.AbsoluteUri,
                append ? LoadMode.Append : LoadMode.Replace, fileOptions, lifetime.Token).ConfigureAwait(false);
            if (entry.NativeId < 0) throw new InvalidOperationException("播放器未返回播放条目标识。");
            entry.NativeFailureLogged = false;
            entry.Loaded = false;
            entry.WasAppended = append;
            if (!append)
            {
                // 仅在替换成功后释放被丢弃的预载。原片仍要处理迟到的 END_FILE。
                foreach (var old in loaded.Values.ToArray())
                    if (old != active && old != entry) Stop(old);
                loaded.Clear();
                externalPlaylist.Clear();
                if (active is { Ended: false } current) loaded[current.NativeId] = current;
            }
            loaded[entry.NativeId] = entry;
            preparing.Remove(entry.Index);
            if (engine.Kind == EngineKind.External)
            {
                externalPlaylist[entry.Index] = entry;
            }
            if (append)
            {
                if (engine.Kind == EngineKind.External)
                {
                    appended = ExternalNext(active?.Index ?? -1);
                    // 外置 mpv 的列表/选集脚本需要整季后续条目，并保留已播条目供返回。
                    Prepare(entry.Index + 1, 0, append: true);
                }
                else appended = entry;
            }
            else
            {
                // Replace 成功才作废原列表及其预取。等 START_FILE 接手后再响应旧片的结束事件。
                AdvanceGeneration();
                appended = null;
                switching = true;
                Update(snapshot with { Phase = PlayerPhase.Opening, IsSlowOpening = false });
                slowTimer?.Dispose();
                var id = entry.NativeId;
                slowTimer = clock.CreateTimer(_ => Post(() =>
                {
                    if (!closing && loaded.TryGetValue(id, out var slow) && !slow.Confirmed)
                        Update(snapshot with { IsSlowOpening = true });
                    return Task.CompletedTask;
                }), null, TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception exception)
        {
            log?.Invoke(SafeError(exception));
            await ResolveAsync(entry, entry.CandidateIndex + 1, append).ConfigureAwait(false);
        }
    }

    public void ReportVideoBindingFailure(IPlayerEngine owner, int hresult, Func<bool> isCurrent) => Post(async () =>
    {
        if (closing || snapshot.Phase == PlayerPhase.Failed || !ReferenceEquals(engine, owner) ||
            owner.Kind != EngineKind.Embedded || !isCurrent()) return;
        await FailAndStopAsync(owner, new(AppErrorKind.Player, ErrorCodes.PlaybackFailed, "视频画面绑定失败，请重试。", true,
            VideoBindingStage, DiagnosticId: hresult.ToString("X8", CultureInfo.InvariantCulture))).ConfigureAwait(false);
    });

    private async Task FailAndStopAsync(IPlayerEngine owner, AppError error)
    {
        // 原生队列可能已开始播放预载项。使其失效并停机，只保留出错条目的重试位置。
        appended = null;
        foreach (var entry in preparedEntries.ToArray()) Stop(entry);
        Fail(error);
        await StopEngineAsync(owner).ConfigureAwait(false);
    }

    private async Task StopEngineAsync(IPlayerEngine owner)
    {
        try { await owner.CommandAsync(StopCommand, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception exception) { log?.Invoke(SafeError(exception)); }
    }

    private async Task HandleAsync(EngineEvent message)
    {
        // 重试会更换引擎。旧引擎迟到的切集、归零和退出事件不能再改变失败快照。
        if (finalized || snapshot.Phase == PlayerPhase.Failed) return;
        switch (message)
        {
            case EngineEvent.StartFile start when loaded.TryGetValue(start.EntryId, out var entry):
                if (closing) break;
                CancelVideoQualityChange();
                switching = false;
                // START_FILE 是权威条目标识；playlist-pos 只描述播放器内部列表。
                if (active is { Ended: false } old && old != entry) Stop(old);
                if (engine?.Kind == EngineKind.External && entry.Ended)
                {
                    // mpv 中返回/重播同一个原生条目仍是一次新的播放与上报生命周期。
                    entry = new(entry.Prepared, entry.Index)
                    {
                        NativeId = entry.NativeId, Candidate = entry.Candidate, CandidateIndex = entry.CandidateIndex,
                    };
                    loaded[start.EntryId] = entry;
                    externalPlaylist[entry.Index] = entry;
                    preparedEntries.Add(entry);
                }
                ClearTimeline();
                CancelPendingSeek();
                active = entry; appended = appended == entry ? null : appended;
                entry.NativeSeeking = entry.AwaitingSeekPosition = false;
                entry.Seekable = entry.PartiallySeekable = null;
                ResetTrackEntry(entry);
                if (!entry.VideoQualityPrepared) entry.VideoQualityMode = ResolveVideoQualityMode(entry.Prepared.Entry);
                if (engine?.Kind == EngineKind.External) appended = ExternalNext(entry.Index);
                entry.PositionTicks = entry.Prepared.StartTicks;
                Update(snapshot with { Entry = entry.Prepared.Entry, CurrentEntryIndex = entry.Index, AutoAdvanceIndex = null,
                    PositionTicks = entry.PositionTicks, DurationTicks = entry.Prepared.Entry.DurationTicks ?? 0,
                    Phase = PlayerPhase.Opening, Error = null, AudioTracks = [], SubtitleTracks = [],
                    SelectedAudioTrackId = null, SelectedSubtitleTrackId = null, BufferedRanges = [], IsSlowOpening = false,
                    EntryGeneration = entry.Generation, SubtitleDelaySeconds = 0, SecondarySubtitle = null, IsSeeking = false, StopAfterCurrent = false });
                Update(snapshot with { IsVideoQualityChanging = engine is IVideoQualityEngine && engine.Kind == EngineKind.Embedded,
                    VideoQualityError = entry.VideoQualityPreparationError });
                if (entry.WasAppended && engine is { Kind: not EngineKind.External })
                {
                    entry.WasAppended = false;
                    // 自动切集后移除已经结束的第一项，只保留当前项与随后追加项。
                    await engine.CommandAsync(RemoveOldEntryCommand, lifetime.Token).ConfigureAwait(false);
                }
                break;
            case EngineEvent.FileLoaded file when active is { Ended: false } current && !closing:
                current.Loaded = true;
                if (!current.Confirmed && engine?.Kind == EngineKind.Embedded && !file.Chapters.IsDefaultOrEmpty)
                    Update(snapshot with { Timeline = new PlaybackTimeline(file.Chapters, []) });
                if (engine is { Kind: not EngineKind.External })
                {
                    await engine.SetAsync("volume", new MpvValue.Number(desiredVolume), lifetime.Token).ConfigureAwait(false);
                    await engine.SetAsync("speed", new MpvValue.Number(desiredRate), lifetime.Token).ConfigureAwait(false);
                    await engine.SetAsync("mute", new MpvValue.Flag(desiredMuted), lifetime.Token).ConfigureAwait(false);
                    Update(snapshot with { Volume = desiredVolume, PlaybackRate = desiredRate, IsMuted = desiredMuted });
                }
                if (engine is IVideoQualityEngine && engine.Kind == EngineKind.Embedded)
                    StartVideoQualityChange(current, current.VideoQualityMode, null, lifetime.Token, current.VideoQualityPreparationError);
                current.SubtitleLoad ??= CancellationTokenSource.CreateLinkedTokenSource(account.Token, lifetime.Token);
                TrackPreparation(LoadSubtitlesAsync(current, current.SubtitleLoad.Token));
                if (engine?.Kind == EngineKind.Embedded)
                {
                    try { await ResetSubtitleDelayAsync().ConfigureAwait(false); }
                    catch (Exception) { LogSubtitleFailure("playback.subtitle_delay_reset_failed"); }
                    TrackPreparation(LoadLocalSubtitlesAsync(current, current.SubtitleLoad.Token));
                    await ApplyTrackSelectionAsync().ConfigureAwait(false);
                }
                break;
            case EngineEvent.PlaybackRestart when active is { Loaded: true, Ended: false } started && !closing:
                started.NativeSeeking = false;
                if (!started.Confirmed)
                {
                    started.Confirmed = true; hasConfirmedPlayback = true; consecutiveSkips = 0;
                    started.StartTimeTicks = (clock.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks;
                    slowTimer?.Dispose(); slowTimer = null;
                    if (engine?.Kind == EngineKind.Embedded) StartTimeline(started);
                    Update(snapshot with { Phase = PlayerPhase.Playing, IsSlowOpening = false, IsSeeking = false });
                    Observe(reporter.PlayingAsync(started.ReportId, Payload(started)));
                    progressTimer ??= clock.CreateTimer(_ => Post(() => { Progress("TimeUpdate"); return Task.CompletedTask; }),
                        null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
                    progressTimer.Change(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
                    if (appended is null) Prepare(started.Index + 1, 0, append: true);
                }
                else Update(snapshot with { IsSeeking = pendingSeek is not null });
                break;
            case EngineEvent.EndFile end when loaded.TryGetValue(end.EntryId, out var endedEntry):
                if (end.Reason == EngineEndReason.Redirect) break;
                if (active == endedEntry) CancelVideoQualityChange();
                if (end.Reason == EngineEndReason.Error && !closing && !endedEntry.Ended && !endedEntry.NativeFailureLogged)
                {
                    endedEntry.NativeFailureLogged = true;
                    endedEntry.LastNativeFailure = new(AppErrorKind.Player, ErrorCodes.PlaybackFailed,
                        $"片源打开失败（阶段 playback.candidate.end-file，候选 {(endedEntry.CandidateIndex + 1).ToString(CultureInfo.InvariantCulture)}，原生错误 {end.Error.ToString(CultureInfo.InvariantCulture)}）。",
                        true, "playback.candidate.end-file", end.Error, Guid.NewGuid().ToString("N"));
                    log?.Invoke(endedEntry.LastNativeFailure);
                }
                if (!endedEntry.Confirmed && end.Reason == EngineEndReason.Error && !closing)
                {
                    ReleaseSubtitles(endedEntry);
                    endedEntry.Loaded = false;
                    endedEntry.TrackIndexes.Clear();
                    loaded.Remove(end.EntryId);
                    if (active == endedEntry) active = null;
                    if (appended == endedEntry) appended = null;
                    await ResolveAsync(endedEntry, endedEntry.CandidateIndex + 1, append: false).ConfigureAwait(false);
                    break;
                }
                Stop(endedEntry);
                if (closing) { await FinalizeCloseAsync().ConfigureAwait(false); break; }
                if (active != endedEntry) break;
                // 显式换片仍等用户选中的目标。仅有自动预载时，播放中断必须留在原片供重试。
                if (switching) { Update(snapshot with { Phase = PlayerPhase.Interstitial }); break; }
                if (end.Reason == EngineEndReason.Error)
                {
                    await FailAndStopAsync(EngineRequired, new(AppErrorKind.Player, ErrorCodes.PlaybackFailed,
                        $"播放意外中断，请重试。（错误代码：{end.Error.ToString(CultureInfo.InvariantCulture)}）",
                        true, "playback.end-file", end.Error, endedEntry.LastNativeFailure?.DiagnosticId)).ConfigureAwait(false);
                    break;
                }
                if (appended is not null) { Update(snapshot with { Phase = PlayerPhase.Interstitial }); break; }
                if (end.Reason == EngineEndReason.Eof)
                {
                    if (!snapshot.StopAfterCurrent && snapshot.CanNext)
                    { Update(snapshot with { Phase = PlayerPhase.Interstitial }); Prepare(snapshot.NextEntryIndex, 0, false); }
                    else await BeginCloseAsync(snapshot.StopAfterCurrent ? PlaybackEndReason.UserClosed : PlaybackEndReason.SeasonEnded).ConfigureAwait(false);
                }
                break;
            case EngineEvent.PropertyChanged property when !closing:
                await HandleTrackPropertyAsync(property).ConfigureAwait(false);
                break;
            case EngineEvent.Shutdown when !closing:
                if (active is { } interrupted) Stop(interrupted);
                if (engine?.Kind == EngineKind.External)
                    await BeginCloseAsync(snapshot.Error is null ? PlaybackEndReason.UserClosed : PlaybackEndReason.Failed).ConfigureAwait(false);
                else Fail(new(AppErrorKind.Player, ErrorCodes.PlaybackFailed, "播放器已退出。", true));
                break;
            case EngineEvent.QueueOverflow when !closing:
                // 引擎随后补发关键属性快照，继续消费；不能制造一次虚假的停止上报。
                break;
            case EngineEvent.VideoQualityLost when !closing && active is { Ended: false } degraded:
            {
                // 经同一条串行通道回到标准，不会与仍在途中的切换结果互相覆盖；已保存的偏好不动。
                var lost = new AppError(AppErrorKind.Player, "player.video_quality_lost", "画质效果已失效，已切回标准。", false);
                log?.Invoke(lost);
                StartVideoQualityChange(degraded, VideoQualityMode.Standard, null, lifetime.Token, lost);
                break;
            }
            case EngineEvent.Failure when !closing:
                if (active is { } failed) Stop(failed);
                Fail(new(AppErrorKind.Player, ErrorCodes.PlaybackFailed, "播放器事件处理失败，请重试。", true));
                break;
        }
    }

    private LoadedEntry? ExternalNext(int index) => externalPlaylist.Values
        .Where(value => value.Index > index).MinBy(value => value.Index);

    private void PreparationFailed(PlaybackEntry entry, int index, bool append, AppError error)
    {
        preparing.Remove(index);
        if (!append) switching = false;
        if (append || hasConfirmedPlayback)
        {
            scheduler.TryEnqueue(() => { if (!finalized) skipped(entry, error); });
            if (!append && KeepNativePlaylist(index)) return;
            if (++consecutiveSkips <= 3 && index + 1 < snapshot.Entries.Length)
            { Prepare(index + 1, 0, append && active is { Ended: false }); return; }
            if (active is { Confirmed: true, Ended: false }) return;
        }
        Fail(error);
    }

    private bool KeepNativePlaylist(int failedIndex)
    {
        if (active is not { } current) return false;
        // 取消连播后手动跳集，若准备失败前原片已播完，不能继续顺延到其他集。
        if (current.Ended && snapshot.StopAfterCurrent)
        {
            Post(() => BeginCloseAsync(PlaybackEndReason.UserClosed));
            return true;
        }
        // 原片已结束时只等待已有预载项的 START_FILE，不能恢复旧片的播放态。
        if (current.Ended) return appended is not null;
        // 手动跳集尚未替换原片。如果原生连播已切到新片，保留它自己的打开或播放状态。
        if (current.Confirmed && snapshot.Phase == PlayerPhase.Interstitial)
        {
            Update(snapshot with { Phase = PlayerPhase.Playing, IsSlowOpening = false });
            // 跳集准备期间收到的轨道列表尚未应用偏好。
            Post(ApplyTrackSelectionAsync);
            if (appended is null && failedIndex != snapshot.NextEntryIndex)
                Prepare(snapshot.NextEntryIndex, 0, append: true);
        }
        return true;
    }

    private async Task LoadSubtitlesAsync(LoadedEntry entry, CancellationToken token)
    {
        if (entry.Candidate is not { } candidate) return;
        var expected = entry.Generation;
        try
        {
            await foreach (var subtitle in preparer.ResolveSubtitlesAsync(account, entry.Prepared, candidate, token).ConfigureAwait(false))
            {
                if (Post(async () =>
                {
                    if (closing || active != entry || entry.Ended || entry.Generation != expected || !IsNativeEntryCurrent(entry))
                    {
                        await preparer.ReleaseSubtitlesAsync([subtitle]).ConfigureAwait(false);
                        return;
                    }
                    entry.Subtitles = entry.Subtitles.Add(subtitle);
                    try
                    {
                        await AddSubtitleAsync(entry, subtitle.LocalPath, subtitle.Subtitle.Title, subtitle.Subtitle.Language).ConfigureAwait(false);
                    }
                    catch (Exception) { LogSubtitleFailure("playback.server_subtitle_load_failed"); }
                })) continue;
                await preparer.ReleaseSubtitlesAsync([subtitle]).ConfigureAwait(false);
                break;
            }
        }
        catch (Exception exception) { if (!token.IsCancellationRequested) log?.Invoke(SafeError(exception)); }
    }

    private void ReleaseSubtitles(LoadedEntry entry)
    {
        entry.SubtitleLoad?.Cancel();
        entry.SubtitleLoad?.Dispose();
        entry.SubtitleLoad = null;
        if (entry.Subtitles.IsEmpty) return;
        Track(background, preparer.ReleaseSubtitlesAsync(entry.Subtitles));
        entry.Subtitles = [];
    }

    private PlaybackReport Payload(LoadedEntry entry, string? eventName = null) => new()
    {
        ItemId = entry.Prepared.Entry.ItemId, MediaSourceId = entry.Candidate?.Candidate.MediaSource.Id,
        LiveStreamId = entry.Candidate?.Candidate.MediaSource.LiveStreamId, PlaySessionId = entry.Prepared.PlaybackInfo.PlaySessionId,
        PlayMethod = entry.Candidate?.Candidate.PlayMethod ?? "DirectPlay", PositionTicks = entry.PositionTicks,
        CanSeek = entry.Seekable == true && entry.PartiallySeekable == false,
        PlaybackStartTimeTicks = entry.StartTimeTicks, IsPaused = snapshot.IsPaused, IsMuted = snapshot.IsMuted,
        VolumeLevel = snapshot.Volume, PlaybackRate = snapshot.PlaybackRate, EventName = eventName,
        PlaylistIndex = entry.Index, PlaylistLength = snapshot.Entries.Length,
        AudioStreamIndex = TrackIndex(snapshot.SelectedAudioTrackId, TrackKind.Audio, entry),
        SubtitleStreamIndex = TrackIndex(snapshot.SelectedSubtitleTrackId, TrackKind.Subtitle, entry),
    };
    private static int? TrackIndex(string? id, TrackKind kind, LoadedEntry entry)
        => id is not null && entry.TrackIndexes.TryGetValue((kind, id), out var index) ? index : null;
    private void Stop(LoadedEntry entry)
    {
        if (entry.Ended) return;
        entry.Ended = true;
        preparedEntries.Remove(entry);
        // 外置 mpv 支持从原生播放列表回跳，保留仍在其列表里的条目。
        if (externalPlaylist.GetValueOrDefault(entry.Index) != entry && loaded.GetValueOrDefault(entry.NativeId) == entry)
            loaded.Remove(entry.NativeId);
        if (entry == active)
        {
            CancelPendingSeek();
            ClearTimeline();
        }
        if (entry.Confirmed)
        {
            TrackStop(reporter.StoppedAsync(entry.ReportId, entry.Prepared.Entry, Payload(entry),
                entry.Candidate?.Candidate.PlayMethod == "Transcode",
                closeReason == PlaybackEndReason.AppShutdown ? TimeSpan.FromSeconds(1.5) : TimeSpan.FromSeconds(3)));
        }
        else if ((entry.Candidate?.Candidate.PlayMethod == "Transcode" ||
            entry.Candidate is null && entry.CandidateIndex < entry.Prepared.Candidates.Length && entry.Prepared.Candidates[entry.CandidateIndex].PlayMethod == "Transcode") &&
            entry.Prepared.PlaybackInfo.PlaySessionId is { Length: > 0 } sessionId)
        {
            TrackStop(reporter.CleanupAsync(sessionId, TimeSpan.FromSeconds(1.5)));
        }
        ReleaseSubtitles(entry);
    }
    private void TrackStop(Task work)
    {
        lastStop = lastStop.IsCompletedSuccessfully ? work : Task.WhenAll(lastStop, work);
        Observe(work);
    }
    private void Progress(string eventName)
    {
        if (!closing && active is { Confirmed: true, Ended: false } current)
            Observe(reporter.ProgressAsync(current.ReportId, Payload(current, eventName)));
    }
    private void PropertyChanged(EngineEvent.PropertyChanged change)
    {
        var value = change.Value;
        double? number = value switch { MpvValue.Number item => item.Value, MpvValue.WholeNumber item => item.Value, _ => null };
        bool? flag = value is MpvValue.Flag boolean ? boolean.Value : null;
        switch (change.Property)
        {
            case EngineProperty.TimePosition when number is { } seconds && double.IsFinite(seconds) && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds:
                AcceptPosition(TimeSpan.FromSeconds(seconds).Ticks); break;
            case EngineProperty.Duration when number is { } duration && double.IsFinite(duration) && duration >= 0 && duration < TimeSpan.MaxValue.TotalSeconds:
                Update(snapshot with { DurationTicks = TimeSpan.FromSeconds(duration).Ticks }); break;
            case EngineProperty.Pause when flag is { } pause:
                var pauseChanged = snapshot.IsPaused != pause;
                Update(snapshot with { IsPaused = pause });
                if (pauseChanged && engine?.Kind == EngineKind.External) Progress(pause ? "Pause" : "Unpause");
                break;
            case EngineProperty.PausedForCache when flag is { } buffering: Update(snapshot with { IsBuffering = buffering }); break;
            case EngineProperty.Seeking when flag is { } seeking && active is { Ended: false } moving:
                moving.NativeSeeking = seeking;
                if (seeking && moving.Confirmed) moving.AwaitingSeekPosition = true;
                Update(snapshot with { IsSeeking = seeking || pendingSeek is not null }); break;
            case EngineProperty.Seekable when active is { Ended: false } source:
                source.Seekable = flag; break;
            case EngineProperty.PartiallySeekable when active is { Ended: false } partial:
                partial.PartiallySeekable = flag; break;
            case EngineProperty.Speed when (engine?.Kind == EngineKind.External || active is { Loaded: true }) && number is { } speed && double.IsFinite(speed) && speed > 0:
                Update(snapshot with { PlaybackRate = speed }); break;
            case EngineProperty.Volume when (engine?.Kind == EngineKind.External || active is { Loaded: true }) && number is { } volume && double.IsFinite(volume):
                Update(snapshot with { Volume = Math.Clamp(volume, 0, 100) }); break;
            case EngineProperty.Mute when (engine?.Kind == EngineKind.External || active is { Loaded: true }) && flag is { } mute: Update(snapshot with { IsMuted = mute }); break;
            case EngineProperty.AudioTrack:
                Update(snapshot with { SelectedAudioTrackId = TrackId(value) }); break;
            case EngineProperty.SubtitleTrack:
                Update(snapshot with { SelectedSubtitleTrackId = TrackId(value) }); break;
            case EngineProperty.TrackList when value is MpvValue.Array tracks:
                Tracks(tracks); break;
            case EngineProperty.DemuxerCacheState when value is MpvValue.Map cache:
                var ranges = ImmutableArray.CreateBuilder<BufferedRange>();
                if (cache.Values.GetValueOrDefault("seekable-ranges") is MpvValue.Array buffered)
                    foreach (var item in buffered.Values.Take(64).OfType<MpvValue.Map>())
                    {
                        var start = Numeric(item.Values.GetValueOrDefault("start"));
                        var end = Numeric(item.Values.GetValueOrDefault("end"));
                        if (start is >= 0 && end >= start && end < TimeSpan.MaxValue.TotalSeconds)
                            ranges.Add(new(TimeSpan.FromSeconds(start.Value).Ticks, TimeSpan.FromSeconds(end.Value).Ticks));
                    }
                Update(snapshot with { BufferedRanges = ranges.ToImmutable() }); break;
        }
    }
    private static string? CleanLabel(string? value)
    {
        if (value is null || value.Contains("://", StringComparison.Ordinal) || value.Contains('\\') || value.StartsWith('/')) return null;
        var clean = new string(value.Where(character => !char.IsControl(character)).Take(96).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? null : clean;
    }
    private static double? Numeric(MpvValue? value) => value switch
    { MpvValue.Number item when double.IsFinite(item.Value) => item.Value, MpvValue.WholeNumber item => item.Value, _ => null };
    private static string? Text(MpvValue? value) => value is MpvValue.Text text ? text.Value : null;
    private static string? TrackId(MpvValue? value) => value switch
    { MpvValue.Text text when text.Value != "no" => text.Value, MpvValue.WholeNumber item => item.Value.ToString(CultureInfo.InvariantCulture), _ => null };
    private void Observe(Task task) => _ = ObserveAsync(task);
    private async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception exception) { log?.Invoke(SafeError(exception)); }
    }
    private void Fail(AppError error)
    {
        AdvanceGeneration();
        slowTimer?.Dispose();
        progressTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        CancelPendingSeek();
        CancelVideoQualityChange();
        ClearTimeline();
        log?.Invoke(error);
        Update(snapshot with { Phase = PlayerPhase.Failed, Error = error, AutoAdvanceIndex = null, IsSlowOpening = false, IsSeeking = false });
        // 外部播放没有 Mambo 控制页可供关闭，失败后自行释放窗口及会话。
        if (snapshot.EngineKind == EngineKind.External) Post(() => BeginCloseAsync(PlaybackEndReason.Failed));
    }
    private void Update(SessionSnapshot value, bool throttle = false)
    {
        var subtitle = value.SubtitleTracks.FirstOrDefault(track => track.Id == value.SelectedSubtitleTrackId);
        // 选集准备期间原片仍在播放。暂停操作权限，但保留副轨，直到真正换集或原片结束。
        var keepSubtitles = value.EngineKind == EngineKind.Embedded && active is { Loaded: true, Ended: false } &&
            !closing && value.Phase is PlayerPhase.Opening or PlayerPhase.Playing or PlayerPhase.Interstitial;
        var subtitleControls = keepSubtitles && !switching && value.Phase != PlayerPhase.Interstitial;
        value = value with { SubtitleStyleKind = value.SelectedSubtitleTrackId is null ? SubtitleStyleKind.None :
            subtitle?.SubtitleStyleKind ?? SubtitleStyleKind.Unknown,
            SecondarySubtitle = keepSubtitles ? value.SecondarySubtitle : null,
            CanAdjustSubtitleDelay = subtitleControls && value.SelectedSubtitleTrackId is not null,
            CanImportSubtitles = subtitleControls && LocalSubtitles is not null };
        Volatile.Write(ref snapshot, value with { CapturedAtUtc = clock.GetUtcNow() });
        if (throttle)
        {
            notificationTimer ??= clock.CreateTimer(_ => QueueNotification(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (Interlocked.Exchange(ref throttleScheduled, 1) == 0)
                notificationTimer.Change(TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);
        }
        else QueueNotification();
    }
    private void QueueNotification()
    {
        Interlocked.Exchange(ref throttleScheduled, 0);
        if (Interlocked.Exchange(ref notificationQueued, 1) != 0) return;
        if (!scheduler.TryEnqueue(() => { Interlocked.Exchange(ref notificationQueued, 0); SnapshotChanged?.Invoke(this, EventArgs.Empty); }))
            Interlocked.Exchange(ref notificationQueued, 0);
    }

    public Task CloseAsync(CancellationToken cancellationToken = default) => CloseAsync(PlaybackEndReason.UserClosed, cancellationToken);
    public Task CloseAsync(PlaybackEndReason reason, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancelSubtitleLoads();
        Post(() => BeginCloseAsync(reason));
        return closed.Task.WaitAsync(cancellationToken);
    }
    private async Task BeginCloseAsync(PlaybackEndReason reason)
    {
        if (closing) return;
        closing = true; closeReason = reason; AdvanceGeneration();
        CancelPendingSeek();
        ClearTimeline();
        CancelVideoQualityChange();
        if (reason == PlaybackEndReason.AppShutdown) reporter.BeginShutdown(TimeSpan.FromSeconds(1.5));
        slowTimer?.Dispose(); progressTimer?.Dispose();
        Update(snapshot with { Phase = PlayerPhase.Closing, IsSlowOpening = false, IsSeeking = false });
        if (engine is not null && active is { Ended: false })
        {
            await StopEngineAsync(engine).ConfigureAwait(false);
            closeTimer = clock.CreateTimer(_ => Post(FinalizeCloseAsync), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        }
        else await FinalizeCloseAsync().ConfigureAwait(false);
    }
    private async Task FinalizeCloseAsync()
    {
        if (finalized) return;
        finalized = true; closeTimer?.Dispose();
        notificationTimer?.Dispose();
        lifetime.Cancel();
        Exception? finalError = null;
        void RecordFailure(Exception exception)
        {
            finalError ??= exception;
            log?.Invoke(SafeError(exception));
        }
        void StopEntry(LoadedEntry entry)
        {
            try { Stop(entry); }
            catch (Exception exception) { RecordFailure(exception); }
        }
        try { await Task.WhenAll(preparationWork).ConfigureAwait(false); }
        catch (Exception exception) { RecordFailure(exception); }
        preparationWork.Clear();
        if (active is { } current) StopEntry(current);
        foreach (var prepared in preparedEntries.ToArray()) StopEntry(prepared);
        AppError? progressError = null;
        try { await lastStop.ConfigureAwait(false); }
        // 播放进度写入失败需通知用户，但不能阻断注销、换片或退出。引擎释放错误仍由 CloseAsync 返回。
        catch (AppException error) when (error.Error.Kind == AppErrorKind.Persistence) { progressError = error.Error; }
        catch (Exception exception) { RecordFailure(exception); }
        if (Detaching is { } detach)
        {
            foreach (Func<Task> subscriber in detach.GetInvocationList())
            {
                try { await subscriber().ConfigureAwait(false); }
                catch (Exception exception) { RecordFailure(exception); }
            }
        }
        if (engine is { } owner)
        {
            engine = null;
            try { await owner.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { RecordFailure(exception); }
        }
        try { await Task.WhenAll(background.ToArray()).ConfigureAwait(false); }
        catch (Exception exception) { RecordFailure(exception); }
        background.Clear();
        loaded.Clear();
        externalPlaylist.Clear();
        active = appended = null;
        try { await reporter.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { RecordFailure(exception); }
        Update(snapshot with { Phase = PlayerPhase.Closed, IsBuffering = false, IsSeeking = false,
            Error = snapshot.Error ?? progressError });
        scheduler.TryEnqueue(() => EngineChanged?.Invoke(null));
        ended(this, closeReason);
        inbox.Writer.TryComplete();
        lifetime.Dispose();
        closeError = finalError;
    }

    public Task TogglePauseAsync(CancellationToken cancellationToken = default) =>
        Command(() => ApplyPauseAsync(!snapshot.IsPaused), cancellationToken);

    public Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default) =>
        SetPausedAsync(paused, Snapshot.EntryGeneration, cancellationToken);

    public Task SetPausedAsync(bool paused, long expectedEntryGeneration, CancellationToken cancellationToken = default) =>
        TransportCommand(expectedEntryGeneration, () => ApplyPauseAsync(paused), cancellationToken);

    private async Task ApplyPauseAsync(bool paused)
    {
        if (snapshot.IsPaused == paused) return;
        await SetAsync("pause", new MpvValue.Flag(paused)).ConfigureAwait(false);
        Update(snapshot with { IsPaused = paused });
        Progress(paused ? "Pause" : "Unpause");
    }

    // 原生回调、UI 派发与会话队列之间都可能发生切集。最后一次检查必须在队列内完成。
    private Task TransportCommand(long expectedEntryGeneration, Func<Task> action, CancellationToken cancellationToken) =>
        Command(() =>
        {
            if (active is not { Confirmed: true, Ended: false } entry || entry.Generation != expectedEntryGeneration ||
                snapshot.Phase != PlayerPhase.Playing || switching || !IsNativeEntryCurrent(entry))
                throw new AppException(new(AppErrorKind.Player, ErrorCodes.PlaybackBusy, "播放条目已变化，请稍后重试。", true));
            return action();
        }, cancellationToken);

    public Task SetRateAsync(double rate, CancellationToken cancellationToken = default) => Command(async () =>
    { if (!double.IsFinite(rate) || rate is < 0.25 or > 4) throw InvalidCommand();
      await SetAsync("speed", new MpvValue.Number(rate)).ConfigureAwait(false); desiredRate = rate;
      Update(snapshot with { PlaybackRate = rate }); }, cancellationToken);

    public async Task SetVideoQualityModeAsync(VideoQualityMode mode, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Command(() =>
        {
            if (!Enum.IsDefined(mode)) throw InvalidCommand();
            if (engine is not IVideoQualityEngine || engine.Kind != EngineKind.Embedded)
                throw new AppException(new(AppErrorKind.Player, "playback.video_quality_unavailable", "当前播放器不支持画质模式。", false));
            if (active is not { Loaded: true, Ended: false } entry || switching)
                throw new AppException(new(AppErrorKind.Player, ErrorCodes.PlaybackBusy, "画面尚未准备好，请稍后切换画质。", true));
            StartVideoQualityChange(entry, mode, completion, cancellationToken);
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        await completion.Task.ConfigureAwait(false);
    }

    private VideoQualityMode ResolveVideoQualityMode(PlaybackEntry entry)
    {
        if (engine is not { Kind: EngineKind.Embedded }) return VideoQualityMode.Standard;
        try { return VideoQualityPreferences?.Get(account, entry) ?? VideoQualityMode.Standard; }
        catch (OperationCanceledException) { return VideoQualityMode.Standard; }
        catch (AppException error) { log?.Invoke(error.Error); return VideoQualityMode.Standard; }
    }

    private async Task PrepareVideoQualityAsync(LoadedEntry entry)
    {
        if (engine is not IVideoQualityEngine quality || engine.Kind != EngineKind.Embedded) return;
        CancelVideoQualityChange();
        // 已取消的渲染确认先完成回滚，再写入新条目的预设；后台工作不等待 actor 处理结果。
        await videoQualityWork.ConfigureAwait(false);
        entry.VideoQualityMode = ResolveVideoQualityMode(entry.Prepared.Entry);
        entry.VideoQualityPrepared = true;
        entry.VideoQualityPreparationError = null;
        try { await quality.PrepareVideoQualityAsync(entry.VideoQualityMode, lifetime.Token).ConfigureAwait(false); }
        catch (Exception exception)
        {
            entry.VideoQualityPreparationError = VideoQualityFailure(exception);
            log?.Invoke(entry.VideoQualityPreparationError);
            entry.VideoQualityMode = VideoQualityMode.Standard;
            try { await quality.PrepareVideoQualityAsync(VideoQualityMode.Standard, lifetime.Token).ConfigureAwait(false); }
            catch (Exception recovery) { log?.Invoke(VideoQualityFailure(recovery)); }
        }
    }

    private void StartVideoQualityChange(LoadedEntry entry, VideoQualityMode mode, TaskCompletionSource? completion,
        CancellationToken cancellationToken, AppError? retainedError = null)
    {
        CancelVideoQualityChange();
        if (engine is not IVideoQualityEngine quality) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, account.Token, cancellationToken);
        var change = new VideoQualityChange(++videoQualityRevision, engine, entry, mode, completion, cancellation, retainedError);
        videoQualityChange = change;
        Update(snapshot with { IsVideoQualityChanging = true, VideoQualityError = retainedError });
        var previous = videoQualityWork;
        videoQualityWork = ApplyVideoQualityAsync(previous, quality, change);
        Track(background, videoQualityWork);
    }

    private async Task ApplyVideoQualityAsync(Task previous, IVideoQualityEngine quality, VideoQualityChange change)
    {
        Exception? failure = null;
        var restoredStandard = false;
        try
        {
            await previous.ConfigureAwait(false);
            change.Cancellation.Token.ThrowIfCancellationRequested();
            await quality.ApplyVideoQualityAsync(change.Mode, change.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            // 连播复用引擎，原生的最近成功模式可能属于上一部影片。自动恢复失败必须重新
            // 确认标准画质，不能把上一部影片的增强当作当前条目的回退；用户手动切换仍保留旧模式。
            if (change.Completion is null && exception is not OperationCanceledException && !change.Cancellation.IsCancellationRequested)
            {
                try
                {
                    await quality.ApplyVideoQualityAsync(VideoQualityMode.Standard, change.Cancellation.Token).ConfigureAwait(false);
                    restoredStandard = true;
                }
                catch (OperationCanceledException cancelled) { failure = cancelled; }
                catch (Exception recovery)
                {
                    restoredStandard = recovery is AppException { Error.Code: "player.video_quality_reset_to_standard" };
                    log?.Invoke(VideoQualityFailure(recovery));
                }
            }
        }
        if (!Post(() => CompleteVideoQualityAsync(change, failure, restoredStandard)))
        {
            change.Completion?.TrySetCanceled();
            change.Cancellation.Dispose();
        }
    }

    private async Task CompleteVideoQualityAsync(VideoQualityChange change, Exception? failure, bool restoredStandard)
    {
        try
        {
            if (closing || finalized || change.Revision != videoQualityRevision || engine != change.Engine || active != change.Entry || change.Entry.Ended)
            { change.Completion?.TrySetCanceled(); return; }
            videoQualityChange = null;
            if (failure is not null)
            {
                var error = failure is OperationCanceledException ? null : VideoQualityFailure(failure);
                var recoveredStandard = restoredStandard || error?.Code == "player.video_quality_reset_to_standard";
                if (recoveredStandard) change.Entry.VideoQualityMode = VideoQualityMode.Standard;
                Update(snapshot with { IsVideoQualityChanging = false,
                    VideoQualityMode = recoveredStandard ? VideoQualityMode.Standard : snapshot.VideoQualityMode,
                    VideoQualityError = change.Completion is null ? error : null });
                if (error is not null)
                {
                    log?.Invoke(error);
                    change.Completion?.TrySetException(new AppException(error));
                }
                else change.Completion?.TrySetCanceled();
                return;
            }
            change.Entry.VideoQualityMode = change.Mode;
            Update(snapshot with { VideoQualityMode = change.Mode, IsVideoQualityChanging = false, VideoQualityError = change.RetainedError });
            if (change.Completion is not null)
            {
                try
                {
                    if (VideoQualityPreferences is { } preferences)
                        await preferences.SaveAsync(account, change.Entry.Prepared.Entry, change.Mode, account.Token).ConfigureAwait(false);
                    change.Completion.TrySetResult();
                }
                catch (OperationCanceledException) { change.Completion.TrySetCanceled(); }
                catch (Exception exception) { change.Completion.TrySetException(new AppException(VideoQualityFailure(exception))); }
            }
        }
        finally { change.Cancellation.Dispose(); }
    }

    private void CancelVideoQualityChange()
    {
        videoQualityRevision++;
        if (videoQualityChange is { } change)
        {
            videoQualityChange = null;
            change.Cancellation.Cancel();
            change.Completion?.TrySetCanceled();
        }
        if (snapshot.IsVideoQualityChanging) Update(snapshot with { IsVideoQualityChanging = false });
    }

    private static AppError VideoQualityFailure(Exception exception) => exception is AppException safe ? safe.Error :
        new(AppErrorKind.Player, "playback.video_quality_failed", "画质模式未能应用，已保留可用画面。", true);
    public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default) => Command(async () =>
    { if (!double.IsFinite(volume) || volume is < 0 or > 100) throw InvalidCommand();
      if (engine is not null) await SetAsync("volume", new MpvValue.Number(volume)).ConfigureAwait(false);
      desiredVolume = volume; Update(snapshot with { Volume = volume }); }, cancellationToken);
    public Task SetMutedAsync(bool muted, CancellationToken cancellationToken = default) => Command(async () =>
    { await SetAsync("mute", new MpvValue.Flag(muted)).ConfigureAwait(false); desiredMuted = muted;
      Update(snapshot with { IsMuted = muted }); }, cancellationToken);
    private async Task SetAsync(string name, MpvValue value) => await EngineRequired.SetAsync(name, value, lifetime.Token).ConfigureAwait(false);
    private IPlayerEngine EngineRequired => engine ?? throw new AppException(new(AppErrorKind.Player, ErrorCodes.PlaybackBusy, "播放器尚未准备好。", true));
    public Task PreviousAsync(CancellationToken cancellationToken = default) => Command(() => SwitchAsync(snapshot.CurrentEntryIndex - 1), cancellationToken);
    public Task NextAsync(CancellationToken cancellationToken = default) => Command(() => SwitchAsync(snapshot.NextEntryIndex), cancellationToken);
    public Task PreviousAsync(long expectedEntryGeneration, CancellationToken cancellationToken = default) =>
        TransportCommand(expectedEntryGeneration, () => SwitchAsync(snapshot.CurrentEntryIndex - 1), cancellationToken);
    public Task NextAsync(long expectedEntryGeneration, CancellationToken cancellationToken = default) =>
        TransportCommand(expectedEntryGeneration, () => SwitchAsync(snapshot.NextEntryIndex), cancellationToken);
    public Task CancelAutoAdvanceAsync(long expectedEntryGeneration, CancellationToken cancellationToken = default) => Command(async () =>
    {
        if (active is not { Confirmed: true, Ended: false } current || current.Generation != expectedEntryGeneration ||
            engine?.Kind != EngineKind.Embedded || switching || !snapshot.CanNext || !IsNativeEntryCurrent(current))
            throw InvalidCommand();
        if (snapshot.StopAfterCurrent) return;
        if (appended is { } next)
        {
            // playlist-clear 保留的是命令执行时的当前集。若已切集，保留新集的映射，
            // 且 START_FILE 到达时不能再用 playlist-remove 0 删除仅剩的新集。
            await engine.CommandAsync(ClearUpcomingCommand, lifetime.Token).ConfigureAwait(false);
            next.WasAppended = false;
            if (!IsNativeEntryCurrent(current) ||
                engine is IPlaylistEntryReader reader && reader.FirstPlaylistEntryId == next.NativeId)
            {
                switching = true;
                throw new AppException(new(AppErrorKind.Player, ErrorCodes.PlaybackBusy, "已切换到下一集，无法取消本次连播。", false));
            }
            appended = null;
            Stop(next);
        }
        AdvanceGeneration();
        Update(snapshot with { StopAfterCurrent = true, AutoAdvanceIndex = null });
    }, cancellationToken);
    public Task SelectEntryAsync(string itemId, CancellationToken cancellationToken = default) => Command(() =>
    { var index = -1; for (var i = 0; i < snapshot.Entries.Length; i++) if (snapshot.Entries[i].ItemId == itemId) { index = i; break; }
      return SwitchAsync(index); }, cancellationToken);
    private async Task SwitchAsync(int index)
    {
        if (index < 0 || index >= snapshot.Entries.Length) throw InvalidCommand();
        if (index == snapshot.CurrentEntryIndex) return;
        var owner = EngineRequired;
        CancelVideoQualityChange();
        if (appended is { } next && next.Index == index)
        {
            await owner.CommandAsync(NextCommand, lifetime.Token).ConfigureAwait(false);
            if (owner.Kind == EngineKind.Embedded || switching) AdvanceGeneration(); // 放弃仍在准备中的跳集请求。
            switching = true;
        }
        else { AdvanceGeneration(); Prepare(index, 0, false); }
    }
    public Task StepFrameAsync(FrameStepDirection direction, CancellationToken cancellationToken = default) => Command(async () =>
    { if (!Enum.IsDefined(direction)) throw InvalidCommand(); await EngineRequired.CommandAsync(new[] {
        direction == FrameStepDirection.Forward ? "frame-step" : "frame-back-step" }, lifetime.Token).ConfigureAwait(false); }, cancellationToken);
    public Task RetryAsync(CancellationToken cancellationToken = default) => Command(async () =>
    {
        if (snapshot.Phase != PlayerPhase.Failed) return;
        CancelVideoQualityChange();
        AdvanceGeneration();
        foreach (var prepared in preparedEntries.ToArray()) Stop(prepared);
        try { await lastStop.ConfigureAwait(false); }
        catch (Exception exception) { log?.Invoke(SafeError(exception)); }
        lastStop = Task.CompletedTask;
        if (engine is { } old)
        {
            if (Detaching is { } detach) foreach (Func<Task> subscriber in detach.GetInvocationList()) await subscriber().ConfigureAwait(false);
            engine = null; await old.DisposeAsync().ConfigureAwait(false);
        }
        retryRequest = snapshot.Entry is { } retry && !snapshot.Entries.IsEmpty
            ? new(retry.ItemId, snapshot.PositionTicks) { VersionKey = retry.ItemId == request.ItemId ? request.VersionKey : null }
            : request;
        hasConfirmedPlayback = false;
        consecutiveSkips = 0;
        loaded.Clear(); externalPlaylist.Clear(); preparing.Clear(); preparedEntries.Clear(); active = appended = null; switching = false;
        Initialize();
    }, cancellationToken);
    public async ValueTask DisposeAsync() => await CloseAsync(PlaybackEndReason.AppShutdown).ConfigureAwait(false);
    private void TrackPreparation(Task work) => Track(preparationWork, work);

    // 仅由会话消息循环维护。失败任务仍交给关闭路径观察并上报。
    private static void Track(List<Task> tasks, Task work)
    {
        tasks.RemoveAll(static task => task.IsCompletedSuccessfully);
        if (!work.IsCompletedSuccessfully) tasks.Add(work);
    }
    private static AppException InvalidCommand() => new(new(AppErrorKind.Contract, ErrorCodes.InvalidArgument, "播放操作参数无效。", false));
    internal static AppError SafeError(Exception exception) => exception is AppException safe ? safe.Error
        : new(AppErrorKind.Player, ErrorCodes.PlaybackFailed, exception is OperationCanceledException ? "播放准备已取消。" : "播放失败，请重试。", true);

    private sealed record Input(Func<Task> Action, TaskCompletionSource? Completion = null);
    private sealed record VideoQualityChange(long Revision, IPlayerEngine Engine, LoadedEntry Entry, VideoQualityMode Mode,
        TaskCompletionSource? Completion, CancellationTokenSource Cancellation, AppError? RetainedError);
    private sealed partial class LoadedEntry(PreparedEntry prepared, int index)
    {
        public PreparedEntry Prepared { get; } = prepared;
        public int Index { get; } = index;
        public string ReportId { get; } = Guid.NewGuid().ToString("D");
        public int CandidateIndex { get; set; }
        public bool NativeFailureLogged { get; set; }
        public AppError? LastNativeFailure { get; set; }
        public ResolvedCandidate? Candidate { get; set; }
        public long NativeId { get; set; }
        public bool Loaded { get; set; }
        public bool WasAppended { get; set; }
        public VideoQualityMode VideoQualityMode { get; set; }
        public bool VideoQualityPrepared { get; set; }
        public AppError? VideoQualityPreparationError { get; set; }
        public bool Confirmed { get; set; }
        public bool Ended { get; set; }
        public long PositionTicks { get; set; }
        public long StartTimeTicks { get; set; }
        public Dictionary<(TrackKind, string), int> TrackIndexes { get; } = [];
        public CancellationTokenSource? SubtitleLoad { get; set; }
        public ImmutableArray<ResolvedSubtitle> Subtitles { get; set; } = [];
    }
}
