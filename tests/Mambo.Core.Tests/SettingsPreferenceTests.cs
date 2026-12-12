using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using Mambo.Core.Contracts;
using Mambo.Core.Data;
using Mambo.Core.Images;
using Mambo.Core.Persistence;
using Mambo.Core.Playback;
using Mambo.Core.Session;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Mambo.Core.Tests;

public sealed class SettingsPreferenceTests
{
    [Fact]
    public void LegacyDocumentMigratesMissingLayoutAndDecodingFields()
    {
        var result = SettingsMigrations.Apply("""
            {"Version":1,"Settings":{"DeviceId":"11111111-1111-1111-1111-111111111111","Volume":45}}
            """u8);

        Assert.NotNull(result);
        Assert.True(result.NeedsRewrite);
        var settings = result.Document.Settings;
        Assert.True(settings.UseEpisodeGrid);
        Assert.False(settings.EpisodePanelCollapsed);
        Assert.Equal(HardwareDecodingMode.Auto, settings.HardwareDecoding);
        Assert.Equal(45, settings.Volume);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), settings.DeviceId);
    }

    [Fact]
    public void InvalidLanguageAndOutOfRangeOpacityAreRepairedWithoutChangingValidValues()
    {
        var document = new SettingsDocument();
        var damaged = document with { Settings = document.Settings with
        {
            PreferredSubtitleLanguage = "invalid-language",
            BulletChat = new BulletChatSettings { Opacity = 2, FontScale = 1.5 },
        } };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(damaged, StorageJsonContext.Default.SettingsDocument);

        var result = SettingsMigrations.Apply(bytes);

        Assert.NotNull(result);
        Assert.True(result.NeedsRewrite);
        Assert.Equal("zh", result.Document.Settings.PreferredSubtitleLanguage);
        Assert.Equal(new BulletChatSettings().Opacity, result.Document.Settings.BulletChat.Opacity);
        Assert.Equal(1.5, result.Document.Settings.BulletChat.FontScale);
    }

    [Fact]
    public void CurrentDocumentPreservesExplicitChoicesWithoutRewrite()
    {
        var document = new SettingsDocument();
        document = document with { Settings = document.Settings with
        {
            UseEpisodeGrid = false,
            EpisodePanelCollapsed = true,
            HardwareDecoding = HardwareDecodingMode.Off,
        } };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, StorageJsonContext.Default.SettingsDocument);

        var result = SettingsMigrations.Apply(bytes);

        Assert.NotNull(result);
        Assert.False(result.NeedsRewrite);
        Assert.Equal(document.Settings, result.Document.Settings);
    }

    [Fact]
    public async Task PreferencesPersistAcrossRestartAndRemainIsolatedByAccount()
    {
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        var first = Secret();
        var second = first with { UserId = Guid.NewGuid().ToString("N"), AccessToken = Guid.NewGuid().ToString("N") };
        using var accounts = new AccountContext();
        accounts.Set(new AccountSession(first));
        var query = new LibraryQuery { Sort = LibrarySort.Name, Direction = SortDirection.Ascending, Genres = ["科幻"], Years = [2020, 2024], OfficialRatings = ["PG"] };
        using (var settings = new SettingsStore(directory.Paths, scheduler))
        using (var preferences = new LibraryPreferences(settings, accounts, scheduler))
        {
            await preferences.SetAsync("demo-library", query, TestContext.Current.CancellationToken);
            Assert.Equal(LibrarySort.Name, preferences.Get("demo-library").Sort);
            accounts.Set(new AccountSession(second));
            Assert.Equal(LibrarySort.DateCreated, preferences.Get("demo-library").Sort);
            await preferences.SetAsync("demo-library", new LibraryQuery { Sort = LibrarySort.ProductionYear }, TestContext.Current.CancellationToken);
            accounts.Set(new AccountSession(first));
            Assert.Equal(LibrarySort.Name, preferences.Get("demo-library").Sort);
        }

        using var reopened = new SettingsStore(directory.Paths, scheduler);
        using var reloaded = new LibraryPreferences(reopened, accounts, scheduler);
        var restored = reloaded.Get("demo-library");
        Assert.Equal(query.Sort, restored.Sort);
        Assert.Equal(query.Direction, restored.Direction);
        Assert.Equal(["科幻"], restored.Genres);
        Assert.Equal([2020, 2024], restored.Years);
        Assert.Equal(["PG"], restored.OfficialRatings);
        var json = await File.ReadAllTextAsync(directory.Paths.Settings, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(first.ServerAddress, json);
        Assert.DoesNotContain(first.AccessToken, json);
        Assert.DoesNotContain(second.AccessToken, json);
    }

    [Fact]
    public async Task ResetRemovesOnlyCurrentAccountsLibraryPreference()
    {
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        using var accounts = new AccountContext();
        var first = Secret();
        var second = first with { UserId = Guid.NewGuid().ToString("N") };
        accounts.Set(new AccountSession(first));
        using var settings = new SettingsStore(directory.Paths, scheduler);
        using var preferences = new LibraryPreferences(settings, accounts, scheduler);
        await preferences.SetAsync("first-library", new LibraryQuery { Sort = LibrarySort.Name }, TestContext.Current.CancellationToken);
        await preferences.SetAsync("second-library", new LibraryQuery { Sort = LibrarySort.Runtime }, TestContext.Current.CancellationToken);
        accounts.Set(new AccountSession(second));
        await preferences.SetAsync("first-library", new LibraryQuery { Sort = LibrarySort.CommunityRating }, TestContext.Current.CancellationToken);
        await preferences.ResetAsync("first-library", TestContext.Current.CancellationToken);
        Assert.Equal(LibrarySort.DateCreated, preferences.Get("first-library").Sort);
        accounts.Set(new AccountSession(first));
        Assert.Equal(LibrarySort.Name, preferences.Get("first-library").Sort);
        Assert.Equal(LibrarySort.Runtime, preferences.Get("second-library").Sort);
    }

    [Fact]
    public async Task PreferenceNotificationsUseUiSchedulerAndDiscardThePreviousAccount()
    {
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        using var accounts = new AccountContext();
        var first = Secret();
        accounts.Set(new AccountSession(first));
        using var settings = new SettingsStore(directory.Paths, scheduler);
        using var preferences = new LibraryPreferences(settings, accounts, scheduler);
        var received = new List<LibraryPreferenceChangedEventArgs>();
        var callbackThread = -1;
        preferences.Changed += (_, value) => { received.Add(value); callbackThread = Environment.CurrentManagedThreadId; };
        await preferences.SetAsync("demo-library", new LibraryQuery { Sort = LibrarySort.Name }, TestContext.Current.CancellationToken);
        Assert.Empty(received);
        accounts.Set(new AccountSession(first with { UserId = Guid.NewGuid().ToString("N") }));
        await DrainUntilAsync(scheduler, () => received.Count == 1);
        Assert.Equal(LibrarySort.DateCreated, Assert.Single(received).Query.Sort);
        Assert.Equal(scheduler.LastDrainingThread, callbackThread);
    }

    [Fact]
    public async Task CancellationAndInvalidInputDoNotPersistAChangedPreference()
    {
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        using var accounts = new AccountContext();
        accounts.Set(new AccountSession(Secret()));
        using var settings = new SettingsStore(directory.Paths, scheduler);
        using var preferences = new LibraryPreferences(settings, accounts, scheduler);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preferences.SetAsync("demo-library", new LibraryQuery { Sort = LibrarySort.Name }, cancellation.Token));
        Assert.Equal(LibrarySort.DateCreated, preferences.Get("demo-library").Sort);
        var failure = await Assert.ThrowsAsync<AppException>(() => preferences.SetAsync(new string('库', 86), new LibraryQuery(), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCodes.InvalidArgument, failure.Error.Code);
        await Assert.ThrowsAsync<AppException>(() => preferences.SetAsync("demo-library", new LibraryQuery { Years = [0] }, TestContext.Current.CancellationToken));
        Assert.Equal(LibrarySort.DateCreated, preferences.Get("demo-library").Sort);
    }

    [Fact]
    public async Task DisposeSuppressesPendingNotificationsAndRejectsFurtherWrites()
    {
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        using var accounts = new AccountContext();
        accounts.Set(new AccountSession(Secret()));
        using var settings = new SettingsStore(directory.Paths, scheduler);
        var preferences = new LibraryPreferences(settings, accounts, scheduler);
        var changes = 0;
        preferences.Changed += (_, _) => changes++;
        await preferences.SetAsync("demo-library", new LibraryQuery { Sort = LibrarySort.Name }, TestContext.Current.CancellationToken);
        preferences.Dispose();
        scheduler.Drain();
        Assert.Equal(0, changes);
        Assert.Throws<ObjectDisposedException>(() => preferences.Get("demo-library"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => preferences.ResetAsync("demo-library", TestContext.Current.CancellationToken));
        preferences.Dispose();
    }

    [Fact]
    public async Task SettingsMutationsPreserveUnrelatedFieldsAndStableDeviceIdentity()
    {
        using var directory = new SettingsDirectory();
        using var settings = new SettingsStore(directory.Paths, new PreferenceScheduler());
        var deviceId = settings.Current.DeviceId;
        await Task.WhenAll(
            settings.UpdateAsync(value => value with { Volume = 25 }, TestContext.Current.CancellationToken),
            settings.UpdateAsync(value => value with { HdrMode = HdrMode.Off }, TestContext.Current.CancellationToken));
        Assert.Equal(25, settings.Current.Volume);
        Assert.Equal(HdrMode.Off, settings.Current.HdrMode);
        Assert.Equal(deviceId, settings.Current.DeviceId);
        Assert.True(File.Exists(directory.Paths.Settings + ".bak"));
        await Assert.ThrowsAsync<AppException>(() => settings.UpdateAsync(value => value with { DeviceId = Guid.NewGuid() }, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewerOrLockedSettingsSurviveStartupAndAutomaticWrites(bool newer)
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        var path = directory.Paths.Settings;
        var scheduler = new PreferenceScheduler();
        Guid id;
        using (var settings = new SettingsStore(directory.Paths, scheduler))
        {
            id = settings.Current.DeviceId;
            await settings.UpdateAsync(value => value with { Volume = 25 }, token);
            await settings.UpdateAsync(value => value with { Volume = 50 }, token);
        }
        if (newer) await File.WriteAllTextAsync(path, """{"vErSiOn":2,"Settings":[]}""", token);
        var original = await File.ReadAllBytesAsync(path, token);
        var backup = await File.ReadAllBytesAsync(path + ".bak", token);
        using var locked = newer ? null : File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        using var restored = new SettingsStore(directory.Paths, scheduler);
        locked?.Dispose();
        Assert.Equal(AppErrorKind.Persistence, restored.StartupWarning?.Kind);
        Assert.Equal(id, restored.Current.DeviceId);
        Assert.Equal(25, restored.Current.Volume);
        await restored.UpdateAsync(value => value with { Volume = 75 }, token);
        Assert.Equal(75, restored.Current.Volume);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
        Assert.Equal(backup, await File.ReadAllBytesAsync(path + ".bak", token));
        using var reopened = new SettingsStore(directory.Paths, scheduler);
        Assert.Equal(newer ? 25 : 50, reopened.Current.Volume);
        Assert.Equal(id, reopened.Current.DeviceId);
    }

    [Fact]
    public async Task NewerBackupSurvivesNormalSettingsUpdates()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        const string newer = """{"Version":2,"Settings":[]}""";
        var backup = directory.Paths.Settings + ".bak";
        using (var initial = new SettingsStore(directory.Paths, new PreferenceScheduler())) { }
        await File.WriteAllTextAsync(backup, newer, token);
        using (var store = new SettingsStore(directory.Paths, new PreferenceScheduler()))
            await store.UpdateAsync(value => value with { Volume = 37 }, token);
        Assert.Equal(newer, await File.ReadAllTextAsync(backup, token));
        using var reopened = new SettingsStore(directory.Paths, new PreferenceScheduler());
        Assert.Equal(37, reopened.Current.Volume);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Version\":1,\"Settings\":null}")]
    public async Task DamagedSettingsRecoverAndRepairPrimaryWithoutOverwritingTheGoodBackup(string damaged)
    {
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        Guid deviceId;
        using (var settings = new SettingsStore(directory.Paths, scheduler))
        {
            deviceId = settings.Current.DeviceId;
            await settings.UpdateAsync(value => value with { Volume = 25 }, TestContext.Current.CancellationToken);
            await settings.UpdateAsync(value => value with { Volume = 50 }, TestContext.Current.CancellationToken);
        }
        var backup = await File.ReadAllTextAsync(directory.Paths.Settings + ".bak", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(directory.Paths.Settings, damaged, TestContext.Current.CancellationToken);
        using (var restored = new SettingsStore(directory.Paths, scheduler))
        {
            Assert.Equal(deviceId, restored.Current.DeviceId);
            Assert.Equal(25, restored.Current.Volume);
        }
        Assert.Equal(backup, await File.ReadAllTextAsync(directory.Paths.Settings + ".bak", TestContext.Current.CancellationToken));
        using var reopened = new SettingsStore(directory.Paths, scheduler);
        Assert.Equal(deviceId, reopened.Current.DeviceId);
        Assert.Equal(25, reopened.Current.Volume);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"Version\":1}")]
    [InlineData("{\"Version\":1,\"Settings\":null}")]
    public async Task InvalidPrimaryAndBackupPersistOneNewDeviceIdentity(string damaged)
    {
        using var directory = new SettingsDirectory();
        await File.WriteAllTextAsync(directory.Paths.Settings, damaged, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(directory.Paths.Settings + ".bak", damaged, TestContext.Current.CancellationToken);
        Guid deviceId;
        using (var recovered = new SettingsStore(directory.Paths, new PreferenceScheduler()))
        {
            deviceId = recovered.Current.DeviceId;
            Assert.NotEqual(Guid.Empty, deviceId);
        }
        using var reopened = new SettingsStore(directory.Paths, new PreferenceScheduler());
        Assert.Equal(deviceId, reopened.Current.DeviceId);
    }

    [Fact]
    public async Task NullOptionalFieldsAndDefaultPreferenceArraysAreRepairedWithoutResettingSettings()
    {
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        using var accounts = new AccountContext();
        accounts.Set(new AccountSession(Secret()));
        var scope = accounts.Current!.Scope;
        var deviceId = Guid.NewGuid();
        var damaged = $$"""
            {
              "Version":1,
              "Settings":{"DeviceId":"{{deviceId}}","Volume":45},
              "Connection":{"ServerAddress":null,"UserName":null},
              "Preferences":{
                "ignored-null":null,
                "ignored-enum":{"Sort":99},
                "{{scope}}|empty":{"Sort":1,"Genres":null,"Years":null,"OfficialRatings":null},
                "{{scope}}|filtered":{"Sort":2,"Genres":["科幻",null,"","科幻"],"Years":[0,2024,2024,10000],"OfficialRatings":["PG",null,""]}
              }
            }
            """;
        await File.WriteAllTextAsync(directory.Paths.Settings, damaged, TestContext.Current.CancellationToken);
        using var settings = new SettingsStore(directory.Paths, scheduler);
        using var preferences = new LibraryPreferences(settings, accounts, scheduler);
        Assert.Equal(deviceId, settings.Current.DeviceId);
        Assert.Equal(45, settings.Current.Volume);
        Assert.Empty(settings.ConnectionDefaults.ServerAddress);
        Assert.Empty(settings.ConnectionDefaults.UserName);
        var empty = preferences.Get("empty");
        Assert.Equal(LibrarySort.Name, empty.Sort);
        Assert.False(empty.Genres.IsDefault);
        Assert.False(empty.Years.IsDefault);
        Assert.False(empty.OfficialRatings.IsDefault);
        Assert.Empty(empty.Genres);
        var filtered = preferences.Get("filtered");
        Assert.Equal(["科幻"], filtered.Genres);
        Assert.Equal([2024], filtered.Years);
        Assert.Equal(["PG"], filtered.OfficialRatings);
        var repaired = await File.ReadAllTextAsync(directory.Paths.Settings, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("ignored-null", repaired);
        Assert.DoesNotContain("ignored-enum", repaired);
        using var reopened = new SettingsStore(directory.Paths, scheduler);
        Assert.Equal(deviceId, reopened.Current.DeviceId);
    }

    [Fact]
    public async Task NullOptionalSectionsBecomeUsableEmptyDefaults()
    {
        using var directory = new SettingsDirectory();
        var deviceId = Guid.NewGuid();
        var damaged = $$"""{"Version":1,"Settings":{"DeviceId":"{{deviceId}}"},"Connection":null,"Preferences":null}""";
        await File.WriteAllTextAsync(directory.Paths.Settings, damaged, TestContext.Current.CancellationToken);
        using var accounts = new AccountContext();
        accounts.Set(new AccountSession(Secret()));
        var scheduler = new PreferenceScheduler();
        using var settings = new SettingsStore(directory.Paths, scheduler);
        using var preferences = new LibraryPreferences(settings, accounts, scheduler);
        Assert.Equal(deviceId, settings.Current.DeviceId);
        Assert.Empty(settings.ConnectionDefaults.ServerAddress);
        Assert.Empty(settings.ConnectionDefaults.UserName);
        Assert.Empty(preferences.Get("demo-library").Genres);
        await preferences.SetAsync("demo-library", new LibraryQuery { Sort = LibrarySort.Name }, TestContext.Current.CancellationToken);
        Assert.Equal(LibrarySort.Name, preferences.Get("demo-library").Sort);
    }

    [Fact]
    public async Task ClearCacheWaitsForTheCompositionRootAndPropagatesSafeStorageFailures()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "此文件删除共享权限验证需要 Windows。");
        using var directory = new SettingsDirectory();
        using var runtime = CreateRuntime(directory.Paths, new FakeTimeProvider());
        var key = new ImageRequestKey(Guid.NewGuid().ToString("N"), "demo-item", ImageKind.Primary, "version-1", 160);
        await runtime.ImageCache.StoreAsync(key, new byte[] { 1, 2, 3 }, cancellationToken: TestContext.Current.CancellationToken);
        var image = Assert.Single(Directory.GetFiles(directory.Paths.Images, "*.img", SearchOption.AllDirectories));
        using (var locked = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.ThrowsAsync<AppException>(() => runtime.Settings.ClearCacheAsync(TestContext.Current.CancellationToken));
            Assert.Equal(AppErrorKind.Persistence, failure.Error.Kind);
            Assert.Equal(ErrorCodes.PersistenceFailed, failure.Error.Code);
            Assert.DoesNotContain(directory.Paths.Root, failure.Message);
            Assert.Null(failure.InnerException);
        }
        await runtime.Settings.ClearCacheAsync(TestContext.Current.CancellationToken);
        Assert.Empty(Directory.GetFiles(directory.Paths.Images, "*.img", SearchOption.AllDirectories));
        Assert.Equal(0, runtime.ImageCache.MemoryBytes);
    }

    [Fact]
    public async Task CacheClearWithoutLoginKeepsAllAccountQueries()
    {
        using var directory = new SettingsDirectory();
        using var runtime = CreateRuntime(directory.Paths, new FakeTimeProvider());
        using var account = new AccountSession(Secret());
        var query = Path.Combine(directory.Paths.QueryCache, account.Scope + ".json");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(query, "{}", token);
        Assert.Equal(0, await runtime.Settings.GetCacheSizeAsync(token));
        await runtime.Settings.ClearCacheAsync(token);
        Assert.True(File.Exists(query));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CacheSizeAndClearShareScopeAndRefreshLiveLibraries(int lockedBytes)
    {
        if (lockedBytes != 0) Assert.SkipUnless(OperatingSystem.IsWindows(), "文件共享删除权限验证需要 Windows。");
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        var paths = directory.Paths;
        using var runtime = CreateRuntime(paths, new FakeTimeProvider());
        var current = new AccountSession(Secret());
        runtime.Accounts.Set(current);
        using var other = new AccountSession(Secret());
        var query = Path.Combine(paths.QueryCache, current.Scope + ".json");
        var chat = Path.Combine(paths.BulletChatCache, "response.json");
        var image = Path.Combine(Directory.CreateDirectory(Path.Combine(paths.Images, "ab")).FullName, "poster.img");
        var preserved = new[] { Path.Combine(paths.QueryCache, other.Scope + ".json"), Path.Combine(paths.ShaderCache, "shader.bin"),
            Path.Combine(paths.Images, "partial.img.tmp"), paths.BulletChatHistory };
        foreach (var file in preserved) await File.WriteAllBytesAsync(file, new byte[8], token);
        await File.WriteAllBytesAsync(query, new byte[1], token);
        await File.WriteAllBytesAsync(chat, new byte[2], token);
        await File.WriteAllBytesAsync(image, new byte[4], token);
        Assert.Equal(7, await runtime.Settings.GetCacheSizeAsync(token));
        var loads = 0;
        using var live = runtime.QueryCache.Observe(new QueryKey(current.Scope, "libraries"), current,
            _ => Task.FromResult<ImmutableArray<MediaLibrary>>([new("library", ++loads == 1 ? "旧库" : "新库", LibraryKind.Movies)]), scopeToken: token);
        Assert.Equal("旧库", Assert.Single(live.Current).Name);
        if (lockedBytes == 0) await runtime.Settings.ClearCacheAsync(token);
        else
        {
            using var file = File.Open(lockedBytes == 1 ? query : chat, FileMode.Open, FileAccess.Read, FileShare.Read);
            var failure = await Assert.ThrowsAsync<AppException>(() => runtime.Settings.ClearCacheAsync(token));
            Assert.Equal(AppErrorKind.Persistence, failure.Error.Kind);
            Assert.DoesNotContain(paths.Root, failure.Message);
        }
        Assert.Equal("新库", Assert.Single(live.Current).Name);
        Assert.Equal(2, loads);
        Assert.Equal(lockedBytes, await runtime.Settings.GetCacheSizeAsync(token));
        Assert.Equal(lockedBytes == 1, File.Exists(query));
        Assert.Equal(lockedBytes == 2, File.Exists(chat));
        Assert.False(File.Exists(image));
        Assert.All(preserved, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task SettingsCacheCleanupPreservesSubtitlesBesideExecutable()
    {
        using var directory = new SettingsDirectory();
        using var runtime = CreateRuntime(directory.Paths, new FakeTimeProvider());
        var subtitleDirectory = Path.Combine(AppContext.BaseDirectory, "Subtitles", "test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(subtitleDirectory);
        var subtitleFile = Path.Combine(subtitleDirectory, "preserved.srt");
        try
        {
            await File.WriteAllTextAsync(subtitleFile, "synthetic subtitle", TestContext.Current.CancellationToken);
            await runtime.Settings.ClearCacheAsync(TestContext.Current.CancellationToken);
            Assert.Equal("synthetic subtitle", await File.ReadAllTextAsync(subtitleFile, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(subtitleFile);
            Directory.Delete(subtitleDirectory);
        }
    }

    [Fact]
    public async Task BackendCanStartWithAnInaccessibleStopDirectory()
    {
        using var directory = new SettingsDirectory();
        var blocked = Path.Combine(directory.Paths.Root, "outbox");
        await File.WriteAllTextAsync(blocked, "occupied", TestContext.Current.CancellationToken);
        using var runtime = CreateRuntime(directory.Paths);
        Assert.Equal(AppErrorKind.Persistence, runtime.Outbox.StartupWarning?.Kind);
        await runtime.Session.RestoreAsync(TestContext.Current.CancellationToken);
        Assert.Null(runtime.Accounts.Current);
        Assert.Equal("occupied", await File.ReadAllTextAsync(blocked, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogoutCleanupFailureCannotSharePostersBetweenUsers(bool lockImage)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "文件共享删除权限验证需要 Windows。");
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        using var handler = new PosterHandler();
        await using var runtime = new BackendRuntime(directory.Paths, new EmptySecretStore(), new PreferenceScheduler(),
            new WeakReferenceMessenger(), UnexpectedPlayback, apiHandler: handler, imageHandler: handler);
        var first = new AccountSession(Secret());
        runtime.Accounts.Set(first);
        var poster = new ImageRef("same-item", ImageKind.Primary, "tag");
        var original = await runtime.Images.FetchAsync(poster, 160, cancellationToken: token);
        await runtime.ImageCache.WaitForPendingWritesAsync().WaitAsync(token);
        var image = Assert.Single(Directory.GetFiles(directory.Paths.Images, "*.img", SearchOption.AllDirectories));
        var query = Path.Combine(directory.Paths.QueryCache, first.Scope + ".json");
        await File.WriteAllTextAsync(query, "{}", token);
        using (var file = File.Open(lockImage ? image : query, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.ThrowsAsync<AppException>(() => runtime.Session.LogoutAsync(token));
            Assert.Equal(AppErrorKind.Persistence, failure.Error.Kind);
        }
        Assert.Null(runtime.Accounts.Current);
        Assert.Equal(lockImage, File.Exists(image));
        Assert.Equal(!lockImage, File.Exists(query));
        runtime.Accounts.Set(new AccountSession(first.Secret with { UserId = Guid.NewGuid().ToString("N") }));
        var other = await runtime.Images.FetchAsync(poster, 160, cancellationToken: token);
        Assert.Equal(1, original.Span[0]);
        Assert.Equal(2, other.Span[0]);
    }

    private sealed class PosterHandler : HttpMessageHandler
    {
        private int downloads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            if (request.Method == HttpMethod.Get)
                response.Content = new ByteArrayContent([(byte)Interlocked.Increment(ref downloads)]);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task ClosingBeforePreviewStartedKeepsStoredVolume()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        await using var runtime = CreateRuntime(directory.Paths, new FakeTimeProvider(), scheduler);
        await runtime.Settings.UpdateAsync(value => value with { Volume = 37 }, token);
        await runtime.Playback.PreviewAsync(token);
        var close = runtime.CloseAsync();
        await DrainUntilAsync(scheduler, () => close.IsCompleted);
        await close;
        Assert.Equal(37, runtime.Settings.Current.Volume);
    }

    [Fact]
    public async Task VolumeBurstPersistsOnlyLastValueAndCloseCapturesUndeliveredChange()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        var clock = new FakeTimeProvider();
        await using var runtime = CreateRuntime(directory.Paths, clock, scheduler);
        var session = await runtime.Playback.PreviewAsync(token);
        scheduler.Drain();
        var writes = 0;
        runtime.Settings.Changed += (_, _) => writes++;
        try
        {
            for (var value = 1; value <= 20; value++)
            {
                await session.SetVolumeAsync(value, token);
                scheduler.Drain();
            }
            clock.Advance(TimeSpan.FromSeconds(1));
            await DrainUntilAsync(scheduler, () => runtime.Settings.Current.Volume == 20 && writes > 0);
            Assert.Equal(1, writes);
            await runtime.Settings.UpdateAsync(value => value with { UseEpisodeGrid = false }, token);
            await session.SetVolumeAsync(61, token);
        }
        finally
        {
            var close = runtime.CloseAsync();
            await DrainUntilAsync(scheduler, () => close.IsCompleted);
            await close;
        }
        using var reopened = new SettingsStore(directory.Paths, scheduler);
        Assert.Equal(61, reopened.Current.Volume);
        Assert.False(reopened.Current.UseEpisodeGrid);
    }

    [Fact]
    public async Task RestoringTheAccountLoadsSnapshotsBeforeTheFirstUiObservation()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        var secret = Secret();
        using var account = new AccountSession(secret);
        var persistence = new QueryPersistence(directory.Paths);
        await persistence.SaveAsync(account.Scope, new(StringComparer.Ordinal)
        {
            ["libraries|"] = new() { Kind = "libraries", UpdatedAt = DateTimeOffset.UtcNow,
                Libraries = [new("restored", "已缓存", LibraryKind.Movies)] },
        }, token);
        await using var runtime = new BackendRuntime(directory.Paths, new EmptySecretStore { Saved = secret },
            new PreferenceScheduler(), new WeakReferenceMessenger(), UnexpectedPlayback, apiHandler: new OfflineOnceHandler());
        await runtime.Session.RestoreAsync(token);
        File.Delete(Path.Combine(directory.Paths.QueryCache, account.Scope + ".json"));
        using var libraries = runtime.QueryCache.Observe(new(account.Scope, "libraries"), runtime.Accounts.Current!,
            _ => Task.FromResult(ImmutableArray<MediaLibrary>.Empty), scopeToken: token);
        Assert.Equal("restored", Assert.Single(libraries.Current).Id);
    }

    [Fact]
    public async Task UnavailableImageCacheDirectoryDoesNotPreventStartupOrMemoryHits()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        var blocked = Path.Combine(directory.Paths.Root, "cache");
        await File.WriteAllTextAsync(blocked, "occupied", token);
        await using var runtime = CreateRuntime(directory.Paths);
        var key = new ImageRequestKey("scope", "item", ImageKind.Primary, "tag", 160);
        await runtime.ImageCache.StoreAsync(key, new byte[] { 1, 2 }, cancellationToken: token);
        await runtime.ImageCache.WaitForPendingWritesAsync().WaitAsync(token);
        Assert.Equal(2, (await runtime.ImageCache.TryGetAsync(key, token))?.Length);
        Assert.Equal("occupied", await File.ReadAllTextAsync(blocked, token));
    }

    [Fact]
    public async Task FailedPlaybackCloseStillSavesPendingHomeSnapshot()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        using var runtime = CreateRuntime(directory.Paths, new FakeTimeProvider(), new InlineScheduler());
        var account = new AccountSession(Secret());
        runtime.Accounts.Set(account);
        using var query = runtime.QueryCache.Observe(new QueryKey(account.Scope, "libraries"), account,
            _ => Task.FromResult<ImmutableArray<MediaLibrary>>([new("library", "测试库", LibraryKind.Movies)]), scopeToken: token);
        var path = Path.Combine(directory.Paths.QueryCache, account.Scope + ".json");
        Assert.False(File.Exists(path));
        var session = await runtime.Playback.PreviewAsync(token);
        var failure = new InvalidOperationException("模拟播放结束回调失败。");
        runtime.Playback.SessionEnded += (_, _) => throw failure;
        var close = runtime.CloseAsync();
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => close.WaitAsync(token)));
        Assert.Equal(PlayerPhase.Closed, session.Snapshot.Phase);
        Assert.True(File.Exists(path));
        Assert.Same(close, runtime.CloseAsync());
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public bool TryEnqueue(Action callback) { callback(); return true; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopNotifiesOnceUnlessRedeliveredAfterLiveReportEnds(bool retryDuringCleanup)
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new SettingsDirectory();
        var scheduler = new PreferenceScheduler();
        var messenger = new WeakReferenceMessenger();
        var messages = new List<PlaybackStopped>();
        messenger.Register<List<PlaybackStopped>, PlaybackStopped>(messages, static (list, message) => list.Add(message));
        var clock = new FakeTimeProvider();
        var handler = new OfflineOnceHandler();
        await using var runtime = new BackendRuntime(directory.Paths, new EmptySecretStore(), scheduler, messenger,
            UnexpectedPlayback, clock, apiHandler: handler);
        var account = new AccountSession(Secret());
        runtime.Accounts.Set(account);
        Assert.False(runtime.Playback.HasPreviewPlayer);
        await using var reporter = new PlaybackReporter(account, runtime.Api, runtime.Outbox, scheduler, messenger, clock);
        if (retryDuringCleanup)
            handler.OnCleanup = () => runtime.Outbox.FlushAsync(account, TimeSpan.FromSeconds(3), token);
        Task StopAsync(string id) => reporter.StoppedAsync(Guid.NewGuid().ToString("N"),
            new(id, "测试单集") { SeriesId = "show", SeasonId = "season" },
            new() { ItemId = id, PlaybackStartTimeTicks = 100, PositionTicks = 200, PlaySessionId = "session" },
            retryDuringCleanup, TimeSpan.FromSeconds(3));

        await StopAsync("offline").WaitAsync(token);
        scheduler.Drain();
        Assert.Equal(new PlaybackStopped("offline", "show", "season") { IsConfirmed = retryDuringCleanup }, Assert.Single(messages));
        if (retryDuringCleanup)
        {
            Assert.Empty(runtime.Outbox.Snapshot);
            return;
        }
        Assert.Single(runtime.Outbox.Snapshot);
        messages.Clear();
        await StopAsync("live").WaitAsync(token);
        scheduler.Drain();
        Assert.Empty(runtime.Outbox.Snapshot);
        Assert.Equal([new PlaybackStopped("offline") { RefreshMissingParents = true }, new PlaybackStopped("live", "show", "season")], messages);
    }

    private sealed class OfflineOnceHandler : HttpMessageHandler
    {
        public Func<Task>? OnCleanup { get; set; }
        private bool first = true;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (first && request.RequestUri!.AbsolutePath.EndsWith("/Stopped", StringComparison.Ordinal))
            {
                first = false;
                return new(System.Net.HttpStatusCode.ServiceUnavailable);
            }
            if (request.Method == HttpMethod.Delete && OnCleanup is { } cleanup) await cleanup();
            return new(System.Net.HttpStatusCode.OK);
        }
    }

    private static BackendRuntime CreateRuntime(AppPaths paths, TimeProvider? clock = null, IUiScheduler? scheduler = null) =>
        new(paths, new EmptySecretStore(), scheduler ?? new PreferenceScheduler(), new WeakReferenceMessenger(), UnexpectedPlayback, clock);

    private static Task<IPlayerEngine> UnexpectedPlayback(CancellationToken _) =>
        throw new InvalidOperationException("设置测试不应启动播放器。");

    private static SessionSecret Secret()
    {
        var address = new UriBuilder(Uri.UriSchemeHttps, Guid.NewGuid().ToString("N") + ".invalid").Uri.AbsoluteUri;
        return new(address, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "读者", Guid.NewGuid().ToString("N"));
    }

    private static async Task DrainUntilAsync(PreferenceScheduler scheduler, Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition()) { scheduler.Drain(); if (!condition()) await Task.Delay(1, timeout.Token); }
    }

    private sealed class PreferenceScheduler : IUiScheduler
    {
        private readonly ConcurrentQueue<Action> callbacks = new();
        public int LastDrainingThread { get; private set; }
        public bool TryEnqueue(Action callback) { callbacks.Enqueue(callback); return true; }
        public void Drain()
        {
            LastDrainingThread = Environment.CurrentManagedThreadId;
            while (callbacks.TryDequeue(out var callback)) callback();
        }
    }

    private sealed class SettingsDirectory : IDisposable
    {
        public AppPaths Paths { get; } = new(Path.Combine(Path.GetTempPath(), "MamboTests", Guid.NewGuid().ToString("N")));
        public void Dispose()
        {
            var expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "MamboTests")) + Path.DirectorySeparatorChar;
            if (!Paths.Root.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("测试目录不在预期路径内。");
            if (Directory.Exists(Paths.Root)) Directory.Delete(Paths.Root, true);
        }
    }

    private sealed class EmptySecretStore : ISecretStore
    {
        public SessionSecret? Saved { get; init; }
        public Task<SessionSecret?> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);
        public Task WriteAsync(SessionSecret secret, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
