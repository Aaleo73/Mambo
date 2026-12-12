using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mambo.App.Shell;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

public sealed partial class SidebarLibraryItem : ObservableObject
{
    internal SidebarLibraryItem(MediaLibrary library)
    {
        Id = library.Id;
        Name = library.Name;
        Kind = library.Kind;
        IconKey = IconFor(library.Name, library.Kind);
    }

    /// <summary>
    /// 侧栏图标。服务器只给"电影 / 剧集"两种类型，十几个库排在一起分不出来，所以先按库名里的常见词区分，
    /// 认不出来再按类型。只影响图标，不影响库的行为。
    /// </summary>
    internal static string IconFor(string name, LibraryKind kind)
    {
        if (ContainsAny(name, "演唱会", "音乐", "MV")) return "IconMusic";
        if (ContainsAny(name, "综艺", "真人秀", "脱口秀")) return "IconMic";
        if (ContainsAny(name, "儿童", "少儿", "亲子")) return "IconSmile";
        if (ContainsAny(name, "纪录", "记录片")) return "IconGlobe";
        if (ContainsAny(name, "动漫", "动画", "番剧")) return "IconSparkle";
        return kind switch
        {
            LibraryKind.Movies => "IconFilm",
            LibraryKind.TvShows => "IconTv",
            _ => "IconFolder",
        };
    }

    private static bool ContainsAny(string text, params string[] words) =>
        words.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    public string Id { get; }
    public string Name { get; }
    /// <summary>Icons.xaml 里的图标键。</summary>
    public string IconKey { get; }
    internal LibraryKind Kind { get; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }
}

/// <summary>外壳状态：会话、侧栏媒体库、导航高亮与标题栏标题。</summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly ISessionService session;
    private readonly ILibraryService library;
    private readonly Navigator navigator;
    private IQuery<ImmutableArray<MediaLibrary>>? libraries;
    private CancellationTokenSource? accountScope;
    private (string ServerId, string UserId)? accountKey;
    private bool sessionKnown;

    public ShellViewModel(ISessionService session, ILibraryService library, Navigator navigator)
    {
        this.session = session;
        this.library = library;
        this.navigator = navigator;
        session.Changed += OnSessionChanged;
        navigator.Navigated += OnNavigated;
        navigator.StateChanged += OnNavigatorStateChanged;
        ApplySession(initial: true);
        UpdateNavigationState();
    }

    public ObservableCollection<SidebarLibraryItem> Libraries { get; } = [];

    /// <summary>首次收到会话通知前，未登录视为恢复中，避免启动时闪出引导页。</summary>
    [ObservableProperty]
    public partial SessionState State { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchTip))]
    public partial bool IsLoggedIn { get; private set; }

    public string SearchTip => IsLoggedIn ? "搜索（Ctrl+F）" : "连接服务器后可用";

    [ObservableProperty]
    public partial bool HasLibraries { get; private set; }

    [ObservableProperty]
    public partial bool CanGoBack { get; private set; }

    [ObservableProperty]
    public partial bool CanGoForward { get; private set; }

    [ObservableProperty]
    public partial bool IsHomeActive { get; private set; }

    [ObservableProperty]
    public partial bool IsRecentActive { get; private set; }

    [ObservableProperty]
    public partial bool IsSettingsActive { get; private set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial string TitleText { get; set; } = "";

    public IReadOnlyList<MediaLibrary> LibraryModels { get; private set; } = [];

    /// <summary>账号变化（登录、注销、失效）时触发，外壳据此丢弃页面并重置历史。</summary>
    public event EventHandler? AccountChanged;

    public void Dispose()
    {
        session.Changed -= OnSessionChanged;
        navigator.Navigated -= OnNavigated;
        navigator.StateChanged -= OnNavigatorStateChanged;
        DisposeLibraries();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        sessionKnown = true;
        ApplySession(initial: false);
    }

    private void ApplySession(bool initial)
    {
        var current = session.Current;
        State = !sessionKnown && session.State == SessionState.LoggedOut ? SessionState.Restoring : session.State;
        IsLoggedIn = session.State == SessionState.LoggedIn || (current is not null && session.State == SessionState.Restoring);
        (string, string)? key = current is null ? null : (current.ServerId, current.UserId);
        if (key == accountKey && !initial) return;
        var changed = key != accountKey;
        accountKey = key;
        DisposeLibraries();
        if (key is not null)
        {
            accountScope = new CancellationTokenSource();
            libraries = library.ObserveLibraries(accountScope.Token);
            libraries.Updated += OnLibrariesUpdated;
            OnLibrariesUpdated(null, EventArgs.Empty);
        }
        if (changed && !initial)
        {
            SearchText = "";
            AccountChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnLibrariesUpdated(object? sender, EventArgs e)
    {
        var items = libraries.ItemsOrEmpty();
        LibraryModels = items;
        // 后台刷新得到相同的库时不重建，避免侧栏闪烁。
        if (!items.Select(l => (l.Id, l.Name, l.Kind)).SequenceEqual(Libraries.Select(l => (l.Id, l.Name, l.Kind))))
        {
            Libraries.Clear();
            foreach (var item in items) Libraries.Add(new SidebarLibraryItem(item));
        }
        HasLibraries = Libraries.Count > 0;
        UpdateNavigationState();
    }

    private void DisposeLibraries()
    {
        if (libraries is not null)
        {
            libraries.Updated -= OnLibrariesUpdated;
            libraries.Dispose();
            libraries = null;
        }
        accountScope?.Cancel();
        accountScope?.Dispose();
        accountScope = null;
        LibraryModels = [];
        Libraries.Clear();
        HasLibraries = false;
    }

    private void OnNavigated(object? sender, NavigatedEventArgs e)
    {
        if (e.To.Route.Kind == PageKind.Search) SearchText = e.To.Route.Parameter ?? "";
        UpdateNavigationState();
    }

    private void OnNavigatorStateChanged(object? sender, EventArgs e) => UpdateNavigationState();

    private void UpdateNavigationState()
    {
        var route = navigator.Current.Route;
        CanGoBack = navigator.CanGoBack;
        CanGoForward = navigator.CanGoForward;
        IsHomeActive = route.Kind == PageKind.Home;
        IsRecentActive = route.Kind == PageKind.Recent;
        IsSettingsActive = route.Kind == PageKind.Settings;
        foreach (var item in Libraries) item.IsActive = route.Kind == PageKind.Library && route.Parameter == item.Id;
    }
}
