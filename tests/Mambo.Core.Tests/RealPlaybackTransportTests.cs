using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealPlaybackSessionTests
{
    [Fact]
    public async Task ExplicitPauseAndPlayAreIdempotentInsideTheSessionQueue()
    {
        await using var harness = new Harness();
        var ct = TestContext.Current.CancellationToken;
        var session = await harness.StartPlayingAsync();
        var entry = session.Snapshot.EntryGeneration;
        await Task.WhenAll(session.SetPausedAsync(true, entry, ct), session.SetPausedAsync(true, entry, ct));
        Assert.True(session.Snapshot.IsPaused);
        await Task.WhenAll(session.SetPausedAsync(false, entry, ct), session.SetPausedAsync(false, ct));
        Assert.False(session.Snapshot.IsPaused);
        await session.CloseAsync(ct);
        Assert.Equal([true, false], harness.Engine.PropertyWrites.Where(item => item.Property == "pause")
            .Select(item => Assert.IsType<MpvValue.Flag>(item.Value).Value));
        Assert.Equal(["Pause", "Unpause"], harness.Reports.Where(report => report.Kind == "Progress")
            .Select(report => report.Text("EventName")));
    }

    [Fact]
    public async Task BoundTransportCommandsCannotCrossOpeningOrAnEntryChange()
    {
        await using var harness = new Harness(entryCount: 3);
        var ct = TestContext.Current.CancellationToken;
        var session = await harness.StartAsync();
        var first = session.Snapshot.EntryGeneration;
        await Assert.ThrowsAsync<AppException>(() => session.SetPausedAsync(true, first, ct));
        await harness.ConfirmAsync(session);
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        await session.NextAsync(first, ct);
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 1);
        await harness.ConfirmAsync(session);
        await Assert.ThrowsAsync<AppException>(() => session.NextAsync(first, ct));
        await Assert.ThrowsAsync<AppException>(() => session.PreviousAsync(first, ct));
        await Assert.ThrowsAsync<AppException>(() => session.SetPausedAsync(true, first, ct));
        Assert.False(session.Snapshot.IsPaused);
        Assert.Equal(1, session.Snapshot.CurrentEntryIndex);
        await session.PreviousAsync(session.Snapshot.EntryGeneration, ct);
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 0);
        await harness.ConfirmAsync(session);
        await Assert.ThrowsAsync<AppException>(() => session.SetPausedAsync(true, first, ct));
    }
}
