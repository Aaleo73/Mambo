using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Mambo.App.Themes;

/// <summary>
/// 悬浮下拉菜单与播放面板共用的合成器入退场：透明度、短距位移与朝锚点边缘的轻微缩放同步运动，
/// 让阴影和菜单卡片同帧出现或退场，并支持中途平滑反向。
/// </summary>
internal sealed class MenuTransition : IDisposable
{
    private readonly FrameworkElement host;
    private readonly Visual visual;
    private readonly float travel;
    private readonly Vector3 hiddenScale;
    private Vector3 hiddenTranslation;
    private CompositionScopedBatch? batch;
    private TaskCompletionSource? completion;
    private long generation;
    private long batchGeneration;
    private bool targetVisible;
    private bool disposed;

    internal MenuTransition(FrameworkElement host, float travel = 6, float scaleX = 0.98f, float scaleY = 0.94f)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.host = host;
        this.travel = travel;
        hiddenScale = new(scaleX, scaleY, 1);
        hiddenTranslation = new(0, -travel, 0);
        ElementCompositionPreview.SetIsTranslationEnabled(host, true);
        visual = ElementCompositionPreview.GetElementVisual(host);
        visual.Properties.InsertVector3("Translation", hiddenTranslation);
        visual.Scale = hiddenScale;
        visual.Opacity = 0;
        host.Visibility = Visibility.Collapsed;
    }

    internal event Action? Collapsed;

    internal bool TargetVisible => targetVisible;
    internal bool IsRunning => completion is not null;
    internal Task PendingTransition => completion?.Task ?? Task.CompletedTask;

    internal Task OpenAsync(double width, double height, bool opensUp, bool animate)
    {
        if (disposed) return Task.CompletedTask;
        var anchorY = opensUp ? (float)height : 0f;
        visual.CenterPoint = new Vector3((float)width / 2f, anchorY, 0);
        hiddenTranslation = new Vector3(0, opensUp ? travel : -travel, 0);
        if (!targetVisible && completion is null)
        {
            visual.Properties.InsertVector3("Translation", hiddenTranslation);
            visual.Scale = hiddenScale;
            visual.Opacity = 0;
        }
        return ChangeAsync(visible: true, animate);
    }

    internal Task CloseAsync(bool animate) => ChangeAsync(visible: false, animate);

    private Task ChangeAsync(bool visible, bool animate)
    {
        if (disposed) return Task.CompletedTask;
        if (!animate || !Motion.AnimationsEnabled || !Motion.IsActive(host) || Motion.IsEntranceSuppressed(host))
        {
            Settle(visible);
            return Task.CompletedTask;
        }
        if (targetVisible == visible && (visible ? host.Visibility == Visibility.Visible : host.Visibility == Visibility.Collapsed))
            return PendingTransition;

        var superseded = completion;
        generation++;
        ReleaseBatch();
        targetVisible = visible;
        completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = completion.Task;
        superseded?.TrySetResult();
        host.Visibility = Visibility.Visible;
        try
        {
            var compositor = visual.Compositor;
            batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batchGeneration = generation;
            batch.Completed += OnCompleted;
            var duration = visible ? Motion.Feedback : Motion.Exit;
            using var easing = Motion.CreateEasing(compositor, visible ? Motion.EaseOut : Motion.EaseIn);
            using var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = duration;
            fade.InsertKeyFrame(1, visible ? 1f : 0f, easing);
            using var move = compositor.CreateVector3KeyFrameAnimation();
            move.Duration = duration;
            move.InsertKeyFrame(1, visible ? Vector3.Zero : hiddenTranslation, easing);
            using var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            scale.InsertKeyFrame(1, visible ? Vector3.One : hiddenScale, easing);
            // 只写终点关键帧，中途反转时从合成器当前呈现值顺滑折返。
            visual.StartAnimation("Opacity", fade);
            visual.Properties.StartAnimation("Translation", move);
            visual.StartAnimation("Scale", scale);
            batch.End();
        }
        catch
        {
            Settle(visible);
            throw;
        }
        return result;
    }

    private void OnCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (disposed || !ReferenceEquals(sender, batch) || batchGeneration != generation) return;
        Settle(targetVisible);
    }

    internal void Settle() => Settle(targetVisible);

    internal void Settle(bool visible)
    {
        if (disposed) return;
        var wasVisible = host.Visibility == Visibility.Visible || targetVisible || completion is not null;
        generation++;
        targetVisible = visible;
        ReleaseBatch();
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        visual.StopAnimation("Scale");
        visual.Opacity = visible ? 1f : 0f;
        visual.Properties.InsertVector3("Translation", visible ? Vector3.Zero : hiddenTranslation);
        visual.Scale = visible ? Vector3.One : hiddenScale;
        host.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var finished = completion;
        completion = null;
        finished?.TrySetResult();
        if (!visible && wasVisible) Collapsed?.Invoke();
    }

    private void ReleaseBatch()
    {
        if (batch is null) return;
        batch.Completed -= OnCompleted;
        batch.Dispose();
        batch = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        Settle(false);
        disposed = true;
    }
}
