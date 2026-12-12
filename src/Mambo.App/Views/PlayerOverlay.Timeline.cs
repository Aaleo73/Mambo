using System.Runtime.InteropServices.WindowsRuntime;
using Mambo.App.Images;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.Core.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WinRT;

namespace Mambo.App.Views;

public sealed partial class PlayerOverlay
{
    private const double SeekInset = 7; // 悬停时滑块的半径，和缓冲段、指针取点共用坐标。
    private readonly ImageLoader? localSeekImages;
    private PlaybackTimeline seekTimeline = PlaybackTimeline.Empty;
    private long timelineDuration, timelineGeneration;
    private double timelineWidth;
    private long seekTipSecond = -1;
    private readonly LinkedList<(FrameSource Source, BitmapSource? Bitmap, long RetryAt)> seekFrameCache = new();
    private readonly FrameLane seekImages = new(), seekVideo = new();
    private SeekPreview? seekFrameTarget;
    private int seekFrameWidth;
    private bool seekReverse;
    private DispatcherQueueTimer? seekFrameTimer;
    private long seekTargetChangedAt, seekWakeAt;

    // 服务器图片与独立取帧各至多一项。慢章节图不能挡住取帧，迟到的时间轴也能直接接管。
    private sealed class FrameLane
    {
        internal FrameSource? Active;
        internal CancellationTokenSource? Request;
        internal bool Prefetch;
        internal long NextStart;

        internal void Cancel()
        {
            var request = Request;
            Request = null;
            Active = null;
            request?.Cancel();
        }
    }

    private double SeekTrackWidth => Math.Max(0, SeekHost.ActualWidth - 2 * SeekInset);

    private void RefreshSeekTimeline()
    {
        var snapshot = ViewModel.Snapshot;
        if (timelineGeneration != snapshot.EntryGeneration)
        {
            ResetSeekInteraction();
            seekFrameCache.Clear();
            timelineGeneration = snapshot.EntryGeneration;
        }
        else if (!ViewModel.CanControl && (seekPointerInside || draggingSeek)) ResetSeekInteraction();
        var duration = snapshot.DurationTicks;
        var next = ViewModel.CanControl && !ViewModel.IsExternal && duration > 0 ? snapshot.Timeline : PlaybackTimeline.Empty;
        var width = SeekTrackWidth;
        if (ReferenceEquals(seekTimeline, next) && timelineDuration == duration && timelineWidth == width) return;
        var redraw = seekTimeline.Chapters != next.Chapters || timelineDuration != duration || timelineWidth != width;
        seekTimeline = next;
        timelineDuration = duration;
        timelineWidth = width;
        if (redraw) DrawChapterMarkers();
        if (SeekTipVisible) UpdateSeekTip();
    }

    private void DrawChapterMarkers()
    {
        var used = 0;
        var previous = double.NegativeInfinity;
        foreach (var chapter in seekTimeline.Chapters)
        {
            if (chapter.StartTicks >= timelineDuration || timelineWidth <= 0) break;
            if (chapter.StartTicks <= 0) continue;
            var x = SeekInset + (double)chapter.StartTicks / timelineDuration * timelineWidth;
            // 小于标记宽度的章节共用一个刻度；悬停取名仍使用完整章节表。
            if (x - previous < 4) continue;
            Border marker;
            if (used < ChapterCanvas.Children.Count) marker = ChapterCanvas.Children[used].As<Border>();
            else
            {
                marker = XamlResources.Border(XamlResources.Template(Resources, "ChapterMarkerTemplate"));
                ChapterCanvas.Children.Add(marker);
            }
            Canvas.SetLeft(marker, x - marker.Width / 2);
            previous = x;
            used++;
        }
        while (ChapterCanvas.Children.Count > used) ChapterCanvas.Children.RemoveAt(ChapterCanvas.Children.Count - 1);
    }

    private void OnSeekTipSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!disposed && !presentationFrozen && SeekTipVisible) PositionSeekTip();
    }

    private void PositionSeekTip()
    {
        var x = SeekInset + (SeekSlider.Maximum > 0 ? seekTipSeconds / SeekSlider.Maximum : 0) * SeekTrackWidth;
        SeekTipOffset.X = Math.Clamp(x - SeekTip.ActualWidth / 2, 0, Math.Max(0, SeekHost.ActualWidth - SeekTip.ActualWidth));
        SeekTipOffset.Y = -SeekTip.ActualHeight - BottomBar.RowSpacing - TransportRow.ActualHeight - 8;
        SeekGuide.Visibility = draggingSeek ? Visibility.Collapsed : Visibility.Visible;
        SeekGuideOffset.X = x - SeekGuide.Width / 2;
        SeekGuideOffset.Y = (SeekHost.ActualHeight - SeekGuide.Height) / 2;
    }

    private void ResetSeekInteraction()
    {
        seekEditVersion++;
        seekPointerInside = false;
        if (draggingSeek)
        {
            draggingSeek = pointerPressed = false;
            ViewModel.CancelSeekPreview();
        }
        HideSeekTip();
    }

    private void HideSeekTip()
    {
        if (!SeekTipVisible) return;
        SeekTip.Visibility = SeekGuide.Visibility = Visibility.Collapsed;
        seekFrameTarget = null;
        seekReverse = false;
        seekFrameTimer?.Stop();
        seekImages.Cancel();
        seekVideo.Cancel();
        ShowSeekFrame(null, false, "");
        if (ViewModel.ShowUpNext || ViewModel.ShowSkipIntro) UpdateStatus();
    }

    private void SelectSeekFrame(long ticks)
    {
        var preview = session as IPlaybackFramePreview;
        var target = SeekPreview.At(seekTimeline, ticks, timelineDuration, preview?.CanPreviewFrames(timelineGeneration) == true);
        // 关键帧可能在一秒中间切换。按真实指针查索引，不能把分桶起点的上一帧当成当前帧。
        var lookup = target.Bucket.HasValue ? preview!.LookupFrame(timelineGeneration, ticks) : default;
        if (lookup.SampleId is int id) target = target.ForSample(ticks, id, seekFrameTarget);
        var width = (target.Thumbnail is not null || target.Chapter?.Image is not null) && XamlRoot is { } root
            ? Math.Min(320, ImageLoader.GetPixelWidth(SeekFrameBox.Width, root.RasterizationScale)) : 0;
        if (seekFrameTarget == target && seekFrameWidth == width) return;
        if (seekFrameTarget is { } previous && previous.ThumbnailIndex != target.ThumbnailIndex)
            seekReverse = target.ThumbnailIndex < previous.ThumbnailIndex;
        if (seekFrameTarget is null || seekFrameTarget.Value.Chapter != target.Chapter)
        {
            SeekChapterText.Text = target.Chapter?.Name ?? "";
            SeekChapterText.Visibility = target.Chapter is null ? Visibility.Collapsed : Visibility.Visible;
        }
        seekTargetChangedAt = Environment.TickCount64;
        if (seekFrameTarget is null) seekVideo.NextStart = seekTargetChangedAt + 35;
        seekFrameTarget = target;
        seekFrameWidth = width;
        ResolveSeekFrame(lookup.SampleId is not null ? lookup : null);
    }

    private void ResolveSeekFrame(PlaybackPreviewLookup? known = null)
    {
        if (seekFrameTarget is not { } target) return;
        var now = Environment.TickCount64;
        var loader = localSeekImages ?? ImageLoader.Current;
        FrameSource? image = null, video = null;
        BitmapSource? bitmap = null;
        var status = "";
        var isChapter = false;
        if (seekFrameWidth > 0 && loader is not null)
        {
            if (target.Thumbnail is { } thumbnail)
                image = new(thumbnail.Image, thumbnail.StartTicks, seekFrameWidth);
            if (image is { } frame && !LookupFrame(frame, out bitmap)) image = null;
            if (image is null && target.Chapter is { Image: { } art } chapter)
            {
                var cover = new FrameSource(art, chapter.StartTicks, seekFrameWidth);
                if (LookupFrame(cover, out bitmap))
                {
                    image = cover;
                    isChapter = true;
                }
            }
        }

        var coarse = isChapter || target.IsApproximate;
        var decodeAt = now;
        if (target.Bucket is long ticks && (image is null || coarse || bitmap is null) && session is IPlaybackFramePreview preview)
        {
            var lookup = known ?? preview.LookupFrame(timelineGeneration, ticks);
            var sample = new FrameSource(null, ticks, SampleId: lookup.SampleId, ChapterStart: target.Chapter?.StartTicks ?? 0);
            var canLoad = LookupFrame(sample, out var decoded);
            if (decoded is null && lookup.Frame is { } hit)
            {
                canLoad = false;
                if (sample.Accepts(hit.SampleTicks))
                {
                    decoded = VideoBitmap(hit);
                    CacheFrame(sample with { SampleTicks = hit.SampleTicks }, decoded);
                }
            }
            else if (lookup.SampleTicks is long time && !sample.Accepts(time)) canLoad = false;
            if (decoded is not null)
            {
                bitmap = decoded;
                image = null;
                coarse = false;
            }
            else if (canLoad && (image is null || coarse && ticks > image.Value.Ticks))
            {
                video = sample;
                // 有现成粗图时，仅在指针停稳后读视频，不随扫动额外开流。
                if (image is not null) decodeAt = seekTargetChangedAt + 180;
            }
        }

        var fetchImage = bitmap is null ? image : null;
        var prefetch = false;
        if (bitmap is not null && image is not null && !isChapter && video is null &&
            target.Neighbor(seekTimeline, seekReverse) is { } neighbor)
        {
            var next = new FrameSource(neighbor.Image, neighbor.StartTicks, seekFrameWidth);
            if (LookupFrame(next, out var cached) && cached is null)
            {
                fetchImage = next;
                prefetch = true;
            }
        }
        if (bitmap is not null && coarse) status = isChapter ? "章节图" : "参考画面";
        if ((bitmap is null && fetchImage is not null || video is not null) &&
            NearbyFrame(target, bitmap is null ? -1 : image.GetValueOrDefault().Ticks) is { } nearby)
        {
            bitmap = nearby;
            status = "附近画面";
        }
        ShowSeekFrame(bitmap, fetchImage is not null || video is not null, status);

        var imageAt = ScheduleFrame(seekImages, fetchImage, prefetch ? seekTargetChangedAt + 75 : now, now, prefetch);
        var videoAt = ScheduleFrame(seekVideo, video, decodeAt, now, false);
        var wakeAt = Math.Min(imageAt, videoAt);
        if (wakeAt == long.MaxValue)
        {
            seekFrameTimer?.Stop();
            return;
        }
        if (seekFrameTimer is { IsRunning: true } && seekWakeAt <= wakeAt) return;
        if (seekFrameTimer is null)
        {
            seekFrameTimer = DispatcherQueue.CreateTimer();
            seekFrameTimer.IsRepeating = false;
            seekFrameTimer.Tick += OnSeekFrameTick;
        }
        seekWakeAt = wakeAt;
        seekFrameTimer.Stop();
        seekFrameTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, wakeAt - now));
        seekFrameTimer.Start();
    }

    // false 表示近期失败；true + null 表示需要加载。
    private bool LookupFrame(FrameSource source, out BitmapSource? bitmap)
    {
        for (var node = seekFrameCache.First; node is not null; node = node.Next)
        {
            if (!node.Value.Source.Matches(source)) continue;
            seekFrameCache.Remove(node);
            if (node.Value.Bitmap is null && Environment.TickCount64 >= node.Value.RetryAt) break;
            seekFrameCache.AddFirst(node);
            bitmap = node.Value.Bitmap;
            return bitmap is not null;
        }
        bitmap = source.Image is { } image ? (localSeekImages ?? ImageLoader.Current)?.TryGetDecoded(image, source.PixelWidth) : null;
        return true;
    }

    private BitmapSource? NearbyFrame(SeekPreview target, long best)
    {
        BitmapSource? nearest = null;
        foreach (var (source, bitmap, _) in seekFrameCache)
        {
            var actual = source.Image is null ? source.SampleTicks : source.Ticks;
            if (bitmap is null || source.Image?.Kind == ImageKind.Chapter || actual is not long ticks ||
                ticks <= best || !target.CanBridge(ticks, timelineDuration)) continue;
            best = ticks;
            nearest = bitmap;
        }
        return nearest;
    }

    private void OnSeekFrameTick(DispatcherQueueTimer sender, object args)
    {
        seekWakeAt = long.MaxValue;
        ResolveSeekFrame();
    }

    private long ScheduleFrame(FrameLane lane, FrameSource? source, long due, long now, bool prefetch)
    {
        if (source is null)
        {
            lane.Cancel();
            return long.MaxValue;
        }
        if (lane.Active is { } active && active.Matches(source.Value))
        {
            if (!prefetch) lane.Prefetch = false;
            return long.MaxValue;
        }
        // 连续扫动时让正在取的样本完成；停住后打断旧位置，不等其网络超时。
        if (lane.Active is not null && !lane.Prefetch) due = Math.Max(due, seekTargetChangedAt + 120);
        due = Math.Max(due, lane.NextStart);
        if (due > now) return due;
        lane.Cancel();
        lane.Active = source;
        lane.Prefetch = prefetch;
        lane.NextStart = now + (source.Value.Image is null ? 90 : 50);
        ReadSeekFrame(lane, source.Value);
        return long.MaxValue;
    }

    private async void ReadSeekFrame(FrameLane lane, FrameSource source)
    {
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(source.Image is null ? 10 : 3));
        var token = request.Token;
        lane.Request = request;
        BitmapSource? result = null;
        try
        {
            // 即使服务同步命中，也等本轮两条通道都完成调度再重新选择画面。
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (source.Image is { } image)
            {
                if ((localSeekImages ?? ImageLoader.Current) is { } loader)
                    result = await loader.LoadAsync(image, source.PixelWidth, 1,
                        lane.Prefetch ? ImagePriority.Prefetch : ImagePriority.Visible, token);
            }
            else if (session is IPlaybackFramePreview preview)
            {
                var frame = await preview.GetFrameAsync(timelineGeneration, source.Ticks, token);
                if (frame is not null && !token.IsCancellationRequested && source.Accepts(frame.SampleTicks))
                {
                    result = VideoBitmap(frame);
                    source = source with { SampleId = frame.SampleId, SampleTicks = frame.SampleTicks };
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (AppException) { } // 预览失败不影响主播放。
        finally
        {
            if (ReferenceEquals(lane.Request, request))
            {
                lane.Request = null;
                lane.Active = null;
                if (!lane.Prefetch || result is not null)
                    CacheFrame(result is null ? source with { SampleId = null } : source, result);
                if (!lane.Prefetch) ResolveSeekFrame();
            }
        }
    }

    private static WriteableBitmap VideoBitmap(PlaybackPreviewFrame frame)
    {
        var bitmap = new WriteableBitmap(frame.Width, frame.Height);
        using var pixels = bitmap.PixelBuffer.AsStream();
        pixels.Write(frame.Pixels.Span);
        bitmap.Invalidate();
        return bitmap;
    }

    private void CacheFrame(FrameSource source, BitmapSource? bitmap)
    {
        if (seekFrameCache.Count >= 48) seekFrameCache.RemoveLast();
        seekFrameCache.AddFirst((source, bitmap, Environment.TickCount64 + 5_000));
    }

    private void ShowSeekFrame(BitmapSource? bitmap, bool loading, string status)
    {
        if (!ReferenceEquals(SeekFrame.Source, bitmap)) SeekFrame.Source = bitmap;
        SeekFrameBox.Visibility = bitmap is not null || loading ? Visibility.Visible : Visibility.Collapsed;
        SeekLoading.IsActive = bitmap is null && loading;
        SeekFrameStatus.Text = status;
        SeekFrameBadge.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
