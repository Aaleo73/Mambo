using System.Collections.Immutable;
using System.Text;
using CommunityToolkit.Mvvm.Messaging;
using Mambo.Core.Contracts;

namespace Mambo.Core.Fakes;

/// <summary>A pure managed preview player. It never creates mpv or opens a media URL.</summary>
public sealed class FakePlaybackService : IPlaybackService, IDisposable, IAsyncDisposable
{
    private readonly DemoCatalog catalog;
    private readonly FakeOperation operation;
    private readonly FakeOptions options;
    private readonly IImageService images;
    private readonly TimeProvider clock;
    private readonly IUiScheduler scheduler;
    private readonly IMessenger messenger;
    private readonly ISettingsService? settings;
    private readonly object gate = new();
    private FakePlaybackSession? current;
    private bool isStarting;
    private bool disposed;

    public FakePlaybackService(DemoCatalog catalog, FakeOperation operation, FakeOptions options,
        TimeProvider clock, IUiScheduler scheduler, IMessenger messenger, ISettingsService? settings = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(messenger);
        this.catalog = catalog;
        this.operation = operation;
        images = new FakeImageService(catalog, operation);
        this.options = options;
        this.clock = clock;
        this.scheduler = scheduler;
        this.messenger = messenger;
        this.settings = settings;
    }

    public IPlaybackSession? Current { get { lock (gate) return current is { IsClosed: false } ? current : null; } }
    public bool IsStarting { get { lock (gate) return isStarting; } }
    public event EventHandler? Changed;
    public event EventHandler<PlaybackSessionEventArgs>? SessionStarted;
    public event EventHandler<PlaybackSessionEventArgs>? SessionEnded;
    public event EventHandler<PlaybackEntrySkippedEventArgs>? EntrySkipped;

    public async Task<IPlaybackSession> PlayAsync(PlayRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.ItemId) || Encoding.UTF8.GetByteCount(request.ItemId) > 256 ||
            request.ItemId.Any(char.IsControl) || request.ItemId is "." or ".." || request.StartTicks < 0)
            throw Error(ErrorCodes.InvalidArgument, "播放请求无效。");
        FakePlaybackSession? previous;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is { IsClosed: true }) current = null;
            if (current is not null && (current.ItemId == request.ItemId ||
                catalog.Find(request.ItemId) is { Kind: MediaKind.Series or MediaKind.Season } container &&
                SelectEpisode(container)?.Id == current.ItemId))
                return current;
            if (isStarting)
                throw Error(ErrorCodes.PlaybackBusy, "正在打开播放，请稍候。");
            if (current is not null && !request.ReplaceCurrent)
                throw Error(ErrorCodes.ReplaceConfirmationRequired, "正在播放其他项目，请先确认切换播放。");
            previous = current;
            isStarting = true;
        }
        NotifyChanged();
        try
        {
            if (previous is not null)
                await previous.CloseAsync(PlaybackEndReason.Replaced, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            FakePlaybackSession created;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                created = new FakePlaybackSession([new PlaybackEntry(request.ItemId, "正在准备播放")], 0, request.StartTicks ?? 0, operation, options,
                    clock, scheduler, messenger, images, OnClosed, OnEntrySkipped, () => Resolve(request), settings);
                current = created;
                isStarting = false;
            }
            scheduler.TryEnqueue(() =>
            {
                lock (gate) if (disposed || created.IsClosed || !ReferenceEquals(current, created)) return;
                SessionStarted?.Invoke(this, new PlaybackSessionEventArgs(created));
                Changed?.Invoke(this, EventArgs.Empty);
            });
            created.Start();
            return created;
        }
        catch
        {
            lock (gate) isStarting = false;
            NotifyChanged();
            throw;
        }
    }

    public Task<IPlaybackSession> PreviewAsync(CancellationToken cancellationToken = default) =>
        PreviewAsync(false, cancellationToken);

    public Task<IPlaybackSession> PreviewAsync(bool replaceCurrent, CancellationToken cancellationToken = default) =>
        PlayAsync(new PlayRequest("demo-episode-001-01-01", 0, replaceCurrent), cancellationToken);

    private (ImmutableArray<PlaybackEntry> Entries, int Index, long Start) Resolve(PlayRequest request)
    {
        if (request.StartTicks < 0)
            throw Error("demo.playback.position", "播放起点不能小于零。");
        var item = catalog.Find(request.ItemId) ?? throw Error(ErrorCodes.ItemNotFound, "未找到演示媒体。");
        if (item.Kind is MediaKind.Series or MediaKind.Season)
            item = SelectEpisode(item)
                ?? throw Error(ErrorCodes.ItemNotPlayable, "这个演示节目没有可播放的剧集。");
        if (item.Kind is not (MediaKind.Movie or MediaKind.Episode or MediaKind.Video))
            throw Error(ErrorCodes.ItemNotPlayable, "这个项目暂时不能播放。");
        var plan = item.Kind == MediaKind.Episode && item.SeasonId is not null
            ? catalog.AllItems.Where(candidate => candidate.Kind == MediaKind.Episode && candidate.SeasonId == item.SeasonId)
                .OrderBy(candidate => candidate.ParentIndexNumber).ThenBy(candidate => candidate.IndexNumber)
                .ThenBy(candidate => candidate.SortName, StringComparer.Ordinal).Select(ToEntry).ToImmutableArray()
            : [ToEntry(item)];
        var index = -1;
        for (var i = 0; i < plan.Length; i++)
            if (plan[i].ItemId == item.Id) { index = i; break; }
        if (index < 0) { plan = [ToEntry(item)]; index = 0; }
        return (plan, index, request.StartTicks ?? item.UserData.PlaybackPositionTicks);
    }

    private MediaItem? SelectEpisode(MediaItem container)
    {
        var episodes = catalog.AllItems.Where(candidate => candidate.Kind == MediaKind.Episode &&
            (container.Kind == MediaKind.Series ? candidate.SeriesId == container.Id : candidate.SeasonId == container.Id))
            .OrderBy(candidate => candidate.ParentIndexNumber).ThenBy(candidate => candidate.IndexNumber)
            .ThenBy(candidate => candidate.SortName, StringComparer.Ordinal).ToArray();
        return episodes.FirstOrDefault(candidate => candidate.UserData.PlaybackPositionTicks >= TimeSpan.FromSeconds(30).Ticks)
            ?? episodes.FirstOrDefault(candidate => !candidate.UserData.Played)
            ?? episodes.FirstOrDefault();
    }

    private static PlaybackEntry ToEntry(MediaItem item) => new(item.Id,
        item.Kind == MediaKind.Episode ? $"{item.SeriesName} · 第{item.IndexNumber}集 {item.Name}" : item.Name)
    {
        SeriesId = item.SeriesId,
        SeasonId = item.SeasonId,
        SeriesName = item.SeriesName, EpisodeName = item.Name, UserData = item.UserData,
        Image = item.Images.FirstOrDefault(image => image.Kind == ImageKind.Thumb) ?? item.Images.FirstOrDefault(),
        SeasonNumber = item.ParentIndexNumber,
        EpisodeNumber = item.IndexNumber,
        EpisodeLabel = item.Kind == MediaKind.Episode ? $"S{item.ParentIndexNumber:00}E{item.IndexNumber:00}" : null,
        DurationTicks = item.RunTimeTicks ?? TimeSpan.FromMinutes(24).Ticks,
        ProductionYear = item.ProductionYear ?? item.PremiereDate?.Year,
    };

    private void OnClosed(FakePlaybackSession session, PlaybackEndReason reason)
    {
        lock (gate)
        {
            if (disposed) return;
            if (ReferenceEquals(current, session)) current = null;
        }
        SessionEnded?.Invoke(this, new PlaybackSessionEventArgs(session, reason));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnEntrySkipped(PlaybackEntry entry, AppError error) =>
        EntrySkipped?.Invoke(this, new PlaybackEntrySkippedEventArgs(entry, error));

    private void NotifyChanged() => scheduler.TryEnqueue(() =>
    {
        lock (gate) if (disposed) return;
        Changed?.Invoke(this, EventArgs.Empty);
    });

    private static AppException Error(string code, string message) =>
        new(new AppError(AppErrorKind.Player, code, message, false));

    public void Dispose()
    {
        FakePlaybackSession? session;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            session = current;
            current = null;
        }
        session?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        FakePlaybackSession? session;
        lock (gate) session = current;
        if (session is not null) await session.CloseAsync().ConfigureAwait(false);
        Dispose();
    }
}
