using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealPlaybackSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedEpisodeChangeReconcilesSecondarySubtitleWithOriginalTracks(bool removed)
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 3);
        var target = harness.Preparer.Hold("entry-2");
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        var primary = SubtitleTrack(1, "zh", "中文", "srt");
        EmitTracks(harness.Engine, primary, SubtitleTrack(2, "en", "英文", "srt"));
        await UntilAsync(() => session.Snapshot.SelectedSubtitleTrackId == "1");
        var generation = session.Snapshot.EntryGeneration;
        await session.SelectSecondarySubtitleAsync("2", generation, token);
        await session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.MoveDown, generation, "2", token);
        await session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.Later, generation, "2", token);
        await session.SelectEntryAsync("entry-2", token);
        Assert.False(session.Snapshot.CanAdjustSubtitleDelay);
        await Assert.ThrowsAsync<AppException>(() => session.SelectSecondarySubtitleAsync(null, generation, token));
        if (removed)
        {
            EmitTracks(harness.Engine, primary);
            await UntilAsync(() => session.Snapshot.SubtitleTracks.Length == 1);
        }
        target.SetException(new InvalidOperationException());
        await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Playing);
        Assert.Equal(generation, session.Snapshot.EntryGeneration);
        if (removed)
            await UntilAsync(() => session.Snapshot.SecondarySubtitle is null);
        else
        {
            Assert.Equal(new SecondarySubtitle("2", 5, 1), session.Snapshot.SecondarySubtitle);
            await session.SelectSecondarySubtitleAsync(null, generation, token);
        }
        Assert.Null(session.Snapshot.SecondarySubtitle);
        Assert.Equal(new MpvValue.Text("no"), harness.Engine.Values["secondary-sid"]);
    }

    [Fact]
    public async Task SecondarySubtitleIsIndependentAndCannotWritePreferencesOrReportingIndex()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(seriesId: "series");
        harness.Preparer.MediaStreams = [new() { Index = 0, Type = "Subtitle", Codec = "subrip" }];
        var session = await harness.StartPlayingAsync();
        EmitTracks(harness.Engine, SubtitleTrack(1, "zh", "简体", "subrip"), SubtitleTrack(2, "en", "英文", "webvtt"));
        await UntilAsync(() => session.Snapshot.SelectedSubtitleTrackId == "1");
        var generation = session.Snapshot.EntryGeneration;
        var epoch = harness.TrackPreferences.Capture();
        var entry = session.Snapshot.Entry!;
        await session.SetSubtitleDelayAsync(-.3, generation, "1", token);
        await session.SelectSecondarySubtitleAsync("2", generation, token);
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.MoveDown, generation, "2", token)));
        await session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.Later, generation, "2", token);
        Assert.Equal(new SecondarySubtitle("2", 15, 1), session.Snapshot.SecondarySubtitle);
        Assert.Equal(new MpvValue.Number(15), harness.Engine.Values["secondary-sub-pos"]);
        Assert.Equal(new MpvValue.Number(.1), harness.Engine.Values["secondary-sub-delay"]);
        Assert.Equal("1", session.Snapshot.SelectedSubtitleTrackId);
        Assert.Equal(-.3, session.Snapshot.SubtitleDelaySeconds);
        Assert.Null(harness.TrackPreferences.Get(harness.Account, entry, TrackKind.Subtitle, epoch));
        await session.TogglePauseAsync(token);
        await UntilAsync(() => harness.Reports.Any(r => r.Kind == "Progress"));
        Assert.Equal(0, harness.Reports.Last().Integer("SubtitleStreamIndex"));
        await session.SelectSubtitleTrackAsync(null, token);
        Assert.Equal("2", session.Snapshot.SecondarySubtitle?.TrackId);
        await session.TogglePauseAsync(token);
        await UntilAsync(() => harness.Reports.Count(r => r.Kind == "Progress") == 2);
        Assert.False(harness.Reports.Last().Body.TryGetProperty("SubtitleStreamIndex", out _));
        await session.SelectSecondarySubtitleAsync(null, generation, token);
        Assert.Null(session.Snapshot.SecondarySubtitle);
        Assert.True(harness.TrackPreferences.Get(harness.Account, entry, TrackKind.Subtitle, epoch)?.Disabled);
    }

    [Fact]
    public async Task SecondaryRejectsDuplicatesAndUnsupportedFormatsAndReleasesBeforePromotion()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        var session = await harness.StartPlayingAsync();
        EmitTracks(harness.Engine, SubtitleTrack(1, "zh", "简体", "srt"), SubtitleTrack(2, "en", "英文", "VTT"),
            SubtitleTrack(3, "ja", "日语", "ass"), SubtitleTrack(4, "fr", "法语", "hdmv_pgs_subtitle"));
        await UntilAsync(() => session.Snapshot.SelectedSubtitleTrackId == "1");
        var generation = session.Snapshot.EntryGeneration;
        foreach (var invalid in new[] { "1", "3", "4", "9" })
            await Assert.ThrowsAsync<AppException>(() => session.SelectSecondarySubtitleAsync(invalid, generation, token));
        harness.Engine.FailNextProperty = "secondary-sid";
        await Assert.ThrowsAsync<AppException>(() => session.SelectSecondarySubtitleAsync("2", generation, token));
        Assert.Null(session.Snapshot.SecondarySubtitle);
        await session.SelectSecondarySubtitleAsync("2", generation, token);
        harness.Engine.FailNextProperty = "secondary-sub-pos";
        await Assert.ThrowsAsync<AppException>(() => session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.MoveDown, generation, "2", token));
        Assert.Equal(new SecondarySubtitle("2"), session.Snapshot.SecondarySubtitle);
        harness.Engine.FailNextProperty = "secondary-sid";
        await Assert.ThrowsAsync<AppException>(() => session.SelectSubtitleTrackAsync("2", token));
        Assert.Equal("2", session.Snapshot.SecondarySubtitle?.TrackId);
        Assert.Equal("1", session.Snapshot.SelectedSubtitleTrackId);
        await session.SelectSubtitleTrackAsync("2", token);
        Assert.Null(session.Snapshot.SecondarySubtitle);
        Assert.Equal("2", session.Snapshot.SelectedSubtitleTrackId);
        Assert.Equal(new MpvValue.Text("no"), harness.Engine.Values["secondary-sid"]);
        await session.SelectSecondarySubtitleAsync("1", generation, token);
        await Assert.ThrowsAsync<AppException>(() => session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.Later, generation, "2", token));
        EmitTracks(harness.Engine, SubtitleTrack(2, "en", "英文", "VTT"));
        await UntilAsync(() => session.Snapshot.SecondarySubtitle is null);
    }

    [Fact]
    public async Task SecondarySelectionAndOffsetsCannotSurviveEpisodeSwitchOrRetry()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 2);
        var session = await harness.StartPlayingAsync();
        async Task<long> EnableAsync()
        {
            EmitTracks(harness.Engine, SubtitleTrack(1, "zh", "简体", "subrip"), SubtitleTrack(2, "en", "英文", "srt"));
            await UntilAsync(() => session.Snapshot.SelectedSubtitleTrackId == "1");
            var generation = session.Snapshot.EntryGeneration;
            await session.SelectSecondarySubtitleAsync("2", generation, token);
            await session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.MoveDown, generation, "2", token);
            await session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.Earlier, generation, "2", token);
            return generation;
        }

        var first = await EnableAsync();
        await UntilAsync(() => harness.Engine.Loads.Any(load => load.Mode == LoadMode.Append));
        await session.NextAsync(token);
        await UntilAsync(() => session.Snapshot.EntryGeneration != first);
        await harness.ConfirmAsync(session);
        Assert.Null(session.Snapshot.SecondarySubtitle);
        await Assert.ThrowsAsync<AppException>(() => session.SelectSecondarySubtitleAsync("2", first, token));
        var second = await EnableAsync();
        await Assert.ThrowsAsync<AppException>(() => session.AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment.MoveDown, first, "2", token));
        session.ReportVideoBindingFailure(harness.Engine, unchecked((int)0x80004005), static () => true);
        await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Failed);
        Assert.Null(session.Snapshot.SecondarySubtitle);
        await session.RetryAsync(token);
        await UntilAsync(() => harness.Engines.Count == 2 && !harness.Engine.Loads.IsEmpty);
        await harness.ConfirmAsync(session);
        Assert.NotEqual(second, session.Snapshot.EntryGeneration);
        Assert.Null(session.Snapshot.SecondarySubtitle);
        await Assert.ThrowsAsync<AppException>(() => session.SelectSecondarySubtitleAsync("2", second, token));
    }
}
