using CommunityToolkit.Mvvm.ComponentModel;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

public sealed partial class SearchViewModel : ObservableObject, IDisposable
{
    private readonly IPagedQuery<MediaItem> query;
    private bool retryMore;
    private int refreshGeneration;
    public SearchViewModel(ILibraryService library, string text)
    {
        QueryTag = $"“{text}”";
        NoResultsTitle = $"没有找到“{text}”";
        query = library.ObserveSearch(text);
        Cards = new PagedCards(query, CardContext.Search, landscape: true);
        query.Updated += OnUpdated;
        UpdateState();
    }

    public string QueryTag { get; }
    public string NoResultsTitle { get; }
    public PagedCards Cards { get; }
    internal int AdditionalPages { get; private set; }

    [ObservableProperty]
    public partial bool HasNoResults { get; private set; }

    [ObservableProperty]
    public partial bool CanLoadMore { get; private set; }

    private void OnUpdated(object? sender, EventArgs args) => UpdateState();

    private void UpdateState()
    {
        CanLoadMore = query.IsInitialized && query.HasMore && !query.IsLoading && query.Error is null;
        HasNoResults = query.IsInitialized && !query.HasMore && query.Items.IsEmpty && query.Error is null;
    }

    internal async Task LoadMoreAsync()
    {
        if (!query.IsInitialized || !query.HasMore || query.IsLoading) return;
        retryMore = true;
        var generation = refreshGeneration;
        await Cards.LoadMoreAsync();
        if (generation == refreshGeneration && query.Error is null) AdditionalPages++;
    }

    internal async Task RefreshAsync()
    {
        refreshGeneration++;
        retryMore = false;
        await Cards.RefreshAsync();
        if (query.Error is null) AdditionalPages = 0;
    }

    internal Task RetryAsync() => retryMore ? LoadMoreAsync() : RefreshAsync();

    public void Dispose()
    {
        query.Updated -= OnUpdated;
        Cards.Dispose();
    }
}
