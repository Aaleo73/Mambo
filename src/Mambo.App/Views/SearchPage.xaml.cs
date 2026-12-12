using Mambo.App.Shell;
using Mambo.App.ViewModels;
using Mambo.App.Views.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mambo.App.Views;

public sealed partial class SearchPage : UserControl, INavigablePage, IDisposable
{
    private readonly GridLoader loader;

    public SearchPage(SearchViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        loader = new GridLoader(Scroller, () => ViewModel.Cards, ViewModel.LoadMoreAsync);
        // 一页单集可能全部折叠到已有剧集，不能只靠网格高度变化触发续载。
        ViewModel.PageReady += loader.CheckAfterRender;
        Unloaded += OnUnloaded;
    }

    public SearchViewModel ViewModel { get; }

    public void OnNavigatedTo(NavEntry entry, NavigationMode mode, bool created)
    {
        ArgumentNullException.ThrowIfNull(entry);
        loader.SetActive(true);
        if (created) _ = loader.RestoreAsync(entry.VerticalOffset, entry.ViewState is int pages ? pages : 0);
    }

    public void OnNavigatedFrom(NavEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        loader.SetActive(false);
        entry.VerticalOffset = Scroller.VerticalOffset;
        entry.ViewState = ViewModel.AdditionalPages;
    }

    public void Refresh()
    {
        loader.CancelRestore();
        _ = ViewModel.RefreshAsync();
    }

    public void Dispose()
    {
        Unloaded -= OnUnloaded;
        ViewModel.PageReady -= loader.CheckAfterRender;
        loader.Dispose();
        ViewModel.Dispose();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => loader.SetActive(false);
    private void OnScrollViewChanged(ScrollView sender, object args) => loader.CheckScroll();
    private void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e) => loader.Check();
    private void OnRetryClick(object sender, RoutedEventArgs e) => _ = ViewModel.RetryAsync();
}
