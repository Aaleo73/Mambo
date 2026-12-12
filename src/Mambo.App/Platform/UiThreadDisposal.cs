using Microsoft.UI.Dispatching;

namespace Mambo.App.Platform;

/// <summary>容器等待异步服务后可能在线程池继续。关窗前必须等所属 UI 线程完成释放。</summary>
internal static class UiThreadDisposal
{
    internal static ValueTask DisposeOnUiThreadAsync(this DispatcherQueue? queue, IDisposable resource)
    {
        if (queue is null || queue.HasThreadAccess)
        {
            resource.Dispose();
            return ValueTask.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
        {
            try { resource.Dispose(); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        })) completion.SetException(new InvalidOperationException("无法返回窗口线程释放界面资源。"));
        return new(completion.Task);
    }
}
