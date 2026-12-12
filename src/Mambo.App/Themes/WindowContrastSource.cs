using Mambo.App.Platform;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.System;

namespace Mambo.App.Themes;

/// <summary>
/// 当前窗口的一次原生主题订阅。由 WindowContext 强引用，并在服务容器释放时、
/// 最终 Window.Close 之前于 UI 线程退订；页面卸载仅退订托管观察。
/// </summary>
internal sealed class WindowContrastSource : IDisposable, IAsyncDisposable
{
    private readonly ThemeSettings settings;
    private readonly DispatcherQueue queue;
    private bool disposed;

    public WindowContrastSource(WindowId windowId, DispatcherQueue queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (!queue.HasThreadAccess) throw new InvalidOperationException("窗口主题必须在 UI 线程初始化。");
        this.queue = queue;
        settings = ThemeSettings.CreateForWindowId(windowId);
        HighContrast = settings.HighContrast;
        settings.Changed += OnChanged;
    }

    public bool HighContrast { get; private set; }
    public event Action<bool>? Changed;

    public ValueTask DisposeAsync() => queue.DisposeOnUiThreadAsync(this);

    public void Dispose()
    {
        if (disposed) return;
        if (!queue.HasThreadAccess) throw new InvalidOperationException("窗口主题必须在 UI 线程释放。");
        disposed = true;
        Changed = null;
        // 仅撤销我们自己的订阅，不 Dispose 可能被 WinRT 工厂共享的 ThemeSettings 包装器。
        settings.Changed -= OnChanged;
    }

    private void OnChanged(ThemeSettings sender, object args) => queue.TryEnqueue(() =>
    {
        if (disposed) return;
        HighContrast = settings.HighContrast;
        Changed?.Invoke(HighContrast);
    });
}
