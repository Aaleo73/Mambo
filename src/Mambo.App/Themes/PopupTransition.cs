using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Mambo.App.Themes;

/// <summary>单面轻弹层；宿主保留逻辑状态、输入和退场后的卸载所有权。hiddenOffset 为 Zero 时只淡变、不位移。</summary>
internal sealed class PopupTransition : IDisposable
{
    private readonly Vector3 hiddenOffset;
    private readonly FrameworkElement panel;
    private readonly Visual visual;
    private readonly bool deferOpenAnimation;
    private readonly Action? beforeOpenReveal;
    private CompositionScopedBatch? batch;
    private TaskCompletionSource? completion;
    private long generation;
    private long batchGeneration;
    private bool targetVisible;
    private bool disposed;

    internal PopupTransition(FrameworkElement panel, float rise = 4)
        : this(panel, new Vector3(0, rise, 0), deferOpenAnimation: false, beforeOpenReveal: null)
    {
    }

    internal PopupTransition(FrameworkElement panel, Vector3 hiddenOffset, bool deferOpenAnimation = false, Action? beforeOpenReveal = null)
    {
        ArgumentNullException.ThrowIfNull(panel);
        this.panel = panel;
        this.hiddenOffset = hiddenOffset;
        this.deferOpenAnimation = deferOpenAnimation;
        this.beforeOpenReveal = beforeOpenReveal;
        ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
        visual = ElementCompositionPreview.GetElementVisual(panel);
        visual.Properties.InsertVector3("Translation", hiddenOffset);
        visual.Opacity = 0;
        panel.Visibility = Visibility.Collapsed;
    }

    internal bool TargetVisible => targetVisible;
    internal bool IsRunning => completion is not null;
    internal Task PendingTransition => completion?.Task ?? Task.CompletedTask;

    internal Task OpenAsync(bool animate) => ChangeAsync(true, animate);
    internal Task CloseAsync(bool animate) => ChangeAsync(false, animate);

    private Task ChangeAsync(bool visible, bool animate)
    {
        if (disposed) return Task.CompletedTask;
        if (!animate || !Motion.AnimationsEnabled || !Motion.IsActive(panel) || Motion.IsEntranceSuppressed(panel))
        {
            Settle(visible);
            return Task.CompletedTask;
        }
        if (targetVisible == visible) return PendingTransition;

        var wasCollapsed = panel.Visibility != Visibility.Visible;
        var superseded = completion;
        var version = ++generation;
        ReleaseBatch();
        targetVisible = visible;
        completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = completion.Task;
        superseded?.TrySetResult();
        panel.Visibility = Visibility.Visible;
        try
        {
            if (visible && deferOpenAnimation && wasCollapsed)
            {
                // 从 Collapsed 恢复时先在透明态完成首轮布局与虚拟化实现，避免子项在淡入中途闪现或跳滚。
                visual.StopAnimation("Opacity");
                visual.Properties.StopAnimation("Translation");
                visual.Opacity = 0;
                visual.Properties.InsertVector3("Translation", hiddenOffset);
                panel.UpdateLayout();
                if (!panel.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                {
                    if (disposed || version != generation) return;
                    if (!Motion.AnimationsEnabled || !Motion.IsActive(panel) || Motion.IsEntranceSuppressed(panel))
                    {
                        Settle(visible);
                        return;
                    }
                    beforeOpenReveal?.Invoke();
                    StartAnimation(version, visible);
                }))
                {
                    Settle(visible);
                }
                return result;
            }
            StartAnimation(version, visible);
        }
        catch
        {
            Settle(visible);
            throw;
        }
        return result;
    }

    private void StartAnimation(long version, bool visible)
    {
        var compositor = visual.Compositor;
        batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batchGeneration = version;
        batch.Completed += OnCompleted;
        using var easing = Motion.CreateEasing(compositor, visible ? Motion.EaseOut : Motion.EaseIn);
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = visible ? Motion.Feedback : Motion.Exit;
        fade.InsertKeyFrame(1, visible ? 1 : 0, easing);
        using var move = compositor.CreateVector3KeyFrameAnimation();
        move.Duration = fade.Duration;
        move.InsertKeyFrame(1, visible ? Vector3.Zero : hiddenOffset, easing);
        // No stop or starting keyframe: a reversal continues from the current presentation.
        visual.StartAnimation("Opacity", fade);
        visual.Properties.StartAnimation("Translation", move);
        batch.End();
    }

    private void OnCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (disposed || !ReferenceEquals(sender, batch) || batchGeneration != generation) return;
        Settle(targetVisible);
    }

    /// <summary>落到当前逻辑目标，不改变它。</summary>
    internal void Settle() => Settle(targetVisible);

    internal void Settle(bool visible)
    {
        if (disposed) return;
        generation++;
        targetVisible = visible;
        ReleaseBatch();
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        visual.Opacity = visible ? 1 : 0;
        visual.Properties.InsertVector3("Translation", visible ? Vector3.Zero : hiddenOffset);
        panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var finished = completion;
        completion = null;
        finished?.TrySetResult();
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
