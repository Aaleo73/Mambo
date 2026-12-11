using Mambo.App.Shell;
using Mambo.Core.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT;

namespace Mambo.App.Views;

public sealed partial class PlayerOverlay
{
    internal void ToggleEpisodes() => ToggleEpisodePanel(animate: true);

    private void ToggleEpisodePanel(bool animate)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.HasEpisodes) return;
        episodePanelCollapsed = !episodePanelCollapsed;
        UpdateEpisodePanel(animate && CanAnimate);
        layoutSave = SaveEpisodePreferenceAsync(null, episodePanelCollapsed, layoutSave);
        // 标题栏的收起 / 展开按钮要立刻换提示，不等退场结束
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateEpisodePanel(bool animate = false)
    {
        if (disposed || presentationFrozen) return;
        var available = ViewModel.HasEpisodes && !window.IsFullscreen;
        var visible = available && !episodePanelCollapsed;
        if (visible != episodeTransition.TargetVisible)
        {
            // 逻辑收起立即禁输入并交还焦点；退场结束才折叠，画面那时再变宽。
            if (!visible && XamlRoot is not null && IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, EpisodePanel))
                Focus(FocusState.Programmatic);
            EpisodePanel.IsHitTestVisible = visible;
            _ = visible ? episodeTransition.OpenAsync(animate) : episodeTransition.CloseAsync(animate);
        }
        if (available == episodesAvailable) return;
        episodesAvailable = available;
        UpdateCornerRadiusReferences();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEpisodePanelVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (disposed || presentationFrozen) return;
        UpdateViewportFrame();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCornerRadiusReferences();
        UpdateViewportClip();
        if (!disposed && !presentationFrozen) LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEpisodeListClick(object sender, RoutedEventArgs e) => SetEpisodeLayout(false);
    private void OnEpisodeGridClick(object sender, RoutedEventArgs e) => SetEpisodeLayout(true);

    private void SetEpisodeLayout(bool grid)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        EpisodeListScroll.Visibility = grid ? Visibility.Collapsed : Visibility.Visible;
        EpisodeGridScroll.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        ApplyEpisodeLayoutVisuals(grid);
        // 写入按点击次序串行；原子变换保留同时修改的其他设置。关闭播放页不取消已确认的偏好。
        layoutSave = SaveEpisodePreferenceAsync(grid, null, layoutSave);
    }

    private void ApplyEpisodeLayoutVisuals(bool grid)
    {
        EpisodeGridActiveBg.Opacity = grid ? 1 : 0;
        EpisodeGridButton.Opacity = grid ? 1 : 0.58;
        EpisodeListActiveBg.Opacity = grid ? 0 : 1;
        EpisodeListButton.Opacity = grid ? 0.58 : 1;
    }

    private async Task SaveEpisodePreferenceAsync(bool? grid, bool? collapsed, Task previousSave)
    {
        await previousSave;
        try
        {
            await settings.UpdateAsync(current => current with
            {
                UseEpisodeGrid = grid ?? current.UseEpisodeGrid,
                EpisodePanelCollapsed = collapsed ?? current.EpisodePanelCollapsed
            });
        }
        catch (Exception exception) when (exception is AppException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // ToastService 是窗口级服务；外部会话关闭后也不能静默隐藏保存失败。
            toasts.Show(ToastKind.Warning, "选集偏好暂时未能保存，下次打开会使用原设置。");
        }
        catch (OperationCanceledException)
        {
            toasts.Show(ToastKind.Warning, "选集偏好保存已取消，下次打开会使用原设置。");
        }
    }

    private void OnEpisodeClick(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || sender is not Button { Tag: string id }) return;
        SelectEpisode(id);
    }

    private void SelectEpisode(string itemId)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || !ViewModel.Episodes.Any(episode => episode.ItemId == itemId)) return;
        Run(() => session.SelectEntryAsync(itemId, lifetime.Token));
    }

    private void OnEpisodeElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        // 退场树首次布局仍可能实现模板；冻结后只隔离新节点，最终 Dispose 才移除此钩子。
        if (disposed || presentationFrozen)
        {
            if (args.Element is Button retired) retired.Click -= OnEpisodeClick;
            DisableFrozenInput(args.Element);
            return;
        }
        // Both episode templates have a Button as their root.
        var button = args.Element.As<Button>();
        if (!episodeButtons.Any(reference => reference.TryGetTarget(out var existing) && ReferenceEquals(existing, button)))
            episodeButtons.Add(new(button));
    }

    private void DetachEpisodeTemplateEvents(DependencyObject node)
    {
        if (node is Button button) button.Click -= OnEpisodeClick;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            DetachEpisodeTemplateEvents(VisualTreeHelper.GetChild(node, index));
    }

    internal async Task FlushPreferencesAsync()
    {
        // 关闭期间禁止再发起布局修改；外部调用也能等到其观察时刻的最新一笔写入。
        Task pending;
        do
        {
            pending = layoutSave;
            await pending;
        } while (!ReferenceEquals(pending, layoutSave));
    }
}
