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
    // 每个条目最多保留 24 个结果，包括短暂的失败记录；换片和关闭时全部释放。
    private readonly LinkedList<(FrameSource Source, BitmapSource? Bitmap, long RetryAt)> seekFrameCache = new();
    private readonly record struct FrameSource(ImageRef? Image, int PixelWidth, long Ticks);
    private readonly record struct FrameTarget(ImageRef? Frame, ImageRef? Chapter, int PixelWidth, long? Bucket);
    private FrameTarget? seekFrameTarget;
    private FrameSource? pendingSeekFrame;
    private DispatcherQueueTimer? seekFrameTimer;
    private long nextSeekFrameAt;
    private CancellationTokenSource? seekFrameRequest;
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
        Canvas.SetLeft(SeekTip, Math.Clamp(x - SeekTip.ActualWidth / 2, 0, Math.Max(0, SeekHost.ActualWidth - SeekTip.ActualWidth)));
        Canvas.SetTop(SeekTip, -SeekTip.ActualHeight - 2);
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
        SeekTip.Visibility = Visibility.Collapsed;
        seekFrameTarget = null;
        nextSeekFrameAt = 0;
        pendingSeekFrame = null;
        seekFrameTimer?.Stop();
        var request = seekFrameRequest;
        seekFrameRequest = null;
        request?.Cancel();
        ShowSeekFrame(null);
    }

    private void SelectSeekFrame(ImageRef? frame, ImageRef? fallback, long ticks)
    {
        var pixelWidth = frame is not null && XamlRoot is { } root
            ? ImageLoader.GetPixelWidth(SeekFrame.Width, root.RasterizationScale) : 0;
        long? bucket = session is IPlaybackFramePreview && !ViewModel.IsExternal && timelineDuration > 0
            ? SeekPreview.FrameBucket(ticks, timelineDuration) : null;
        var target = new FrameTarget(frame, fallback, pixelWidth, bucket);
        if (seekFrameTarget == target) return;
        if (seekFrameTarget is null) nextSeekFrameAt = Environment.TickCount64 + 35;
        seekFrameTarget = target;
        ResolveSeekFrame(target);
    }

    private void ResolveSeekFrame(FrameTarget target)
    {
        pendingSeekFrame = null;
        if (target.PixelWidth > 0 && (localSeekImages ?? ImageLoader.Current) is { } loader)
        {
            if (target.Frame is { } image && ShowOrQueueFrame(new(image, target.PixelWidth, 0), loader)) return;
            if (target.Chapter is { } chapter && chapter != target.Frame &&
                ShowOrQueueFrame(new(chapter, target.PixelWidth, 0), loader)) return;
        }
        if (target.Bucket is { } ticks && ShowOrQueueFrame(new(null, 0, ticks), null)) return;
        ShowSeekFrame(null, target.Frame is not null || target.Bucket.HasValue ? "预览暂不可用" : "");
    }

    // false 表示该来源刚刚失败，可继续尝试下一来源。命中有效位图则直接复用。
    private bool ShowOrQueueFrame(FrameSource source, ImageLoader? loader)
    {
        for (var node = seekFrameCache.First; node is not null; node = node.Next)
        {
            if (node.Value.Source != source) continue;
            seekFrameCache.Remove(node);
            if (node.Value.Bitmap is null && Environment.TickCount64 >= node.Value.RetryAt) break;
            seekFrameCache.AddFirst(node);
            if (node.Value.Bitmap is not { } bitmap) return false;
            ShowSeekFrame(bitmap);
            return true;
        }
        if (source.Image is { } image && loader?.TryGetDecoded(image, source.PixelWidth) is { } cached)
        {
            ShowSeekFrame(cached);
            return true;
        }

        pendingSeekFrame = source;
        ShowSeekFrame(null, "正在加载预览…");
        // 按启动间隔限流。慢请求完成后，最新位置不再额外等一轮节流。
        if (seekFrameRequest is not null || seekFrameTimer is { IsRunning: true }) return true;
        if (seekFrameTimer is null)
        {
            seekFrameTimer = DispatcherQueue.CreateTimer();
            seekFrameTimer.IsRepeating = false;
            seekFrameTimer.Tick += OnSeekFrameTick;
        }
        seekFrameTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, nextSeekFrameAt - Environment.TickCount64));
        seekFrameTimer.Start();
        return true;
    }

    private async void OnSeekFrameTick(DispatcherQueueTimer sender, object args)
    {
        if (pendingSeekFrame is not { } source || seekFrameRequest is not null || !SeekTipVisible) return;
        nextSeekFrameAt = Environment.TickCount64 + 90;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = request.Token;
        seekFrameRequest = request;
        BitmapSource? result = null;
        try
        {
            if (source.Image is { } image)
            {
                if ((localSeekImages ?? ImageLoader.Current) is { } loader)
                    result = await loader.LoadAsync(image, source.PixelWidth, 1, ImagePriority.Visible, token);
            }
            else if (session is IPlaybackFramePreview preview)
            {
                var frame = await preview.GetFrameAsync(timelineGeneration, source.Ticks, token);
                if (frame is not null && !token.IsCancellationRequested)
                {
                    // 原生读取不占用 UI 线程；XAML 位图及其像素缓冲只在恢复到调度线程后操作。
                    var bitmap = new WriteableBitmap(frame.Width, frame.Height);
                    using var pixels = bitmap.PixelBuffer.AsStream();
                    pixels.Write(frame.Pixels.Span);
                    bitmap.Invalidate();
                    result = bitmap;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (AppException) { } // 取预览失败不是主播放错误，也不假定是网络故障。
        finally
        {
            if (ReferenceEquals(seekFrameRequest, request) && seekFrameTarget is { } target)
            {
                seekFrameRequest = null;
                if (seekFrameCache.Count >= 24) seekFrameCache.RemoveLast();
                seekFrameCache.AddFirst((source, result, Environment.TickCount64 + 30_000));
                ResolveSeekFrame(target);
            }
        }
    }

    private void ShowSeekFrame(BitmapSource? bitmap, string status = "")
    {
        SeekFrame.Source = bitmap;
        SeekFrame.Visibility = bitmap is null ? Visibility.Collapsed : Visibility.Visible;
        SeekFrameStatus.Text = status;
        SeekFrameStatus.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
