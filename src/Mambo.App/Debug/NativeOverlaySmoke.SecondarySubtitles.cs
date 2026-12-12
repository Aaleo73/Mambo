using Mambo.App.Views;
using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Mambo.Player.LibMpv;
using Windows.System;

namespace Mambo.App.Debug;

internal static partial class NativeOverlaySmoke
{
    private static async Task VerifySecondarySubtitlesAsync(PlayerOverlay player, IPlaybackSession session,
        LibMpvEngine engine, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var generation = session.Snapshot.EntryGeneration;
        foreach (var title in new[] { "MamboPrimary", "MamboSecondary" })
            await engine.CommandAsync(new[] { "sub-add", $"memory://1\n00:00:00,000 --> 01:00:00,000\n{title}\n\n", "auto", title }, ct);
        await WaitAsync(() => session.Snapshot.SubtitleTracks.Count(t => t.Title is "MamboPrimary" or "MamboSecondary") == 2, ct);
        var primary = session.Snapshot.SubtitleTracks.Single(t => t.Title == "MamboPrimary");
        var secondary = session.Snapshot.SubtitleTracks.Single(t => t.Title == "MamboSecondary");
        await session.SelectSubtitleTrackAsync(primary.Id, generation, ct);
        await WaitAsync(() => player.ViewModel.Snapshot.SelectedSubtitleTrackId == primary.Id, ct);
        var panel = player.ShowMenuForSmoke(tracks: true);
        if (!panel.ChooseForSmoke(secondary.Label, "副字幕 · 仅本集")) throw new NativeOverlayCheckException("secondary.unavailable");
        await WaitAsync(() => panel.SubtitleControls.HasSecondarySubtitle &&
            engine.Core.GetProperty("sub-text") is MpvValue.Text { Value: "MamboPrimary" } &&
            engine.Core.GetProperty("secondary-sub-text") is MpvValue.Text { Value: "MamboSecondary" }, ct);
        var original = NativeNumber(engine.Core.GetProperty("sub-pos"));
        InvokeButton(panel, "副字幕下移");
        InvokeButton(panel, "副字幕延后 0.1 秒");
        await WaitAsync(() => session.Snapshot.SecondarySubtitle is { TopPercent: 5, DelayTenths: 1 } &&
            NativeNumber(engine.Core.GetProperty("secondary-sub-pos")) == 5 &&
            NativeNumber(engine.Core.GetProperty("secondary-sub-delay")) is > .099 and < .101 &&
            NativeNumber(engine.Core.GetProperty("sub-pos")) == original && NativeNumber(engine.Core.GetProperty("sub-delay")) == 0, ct);
        if (!panel.ChooseForSmoke("关闭副字幕")) throw new NativeOverlayCheckException("secondary.close");
        await WaitAsync(() => session.Snapshot.SecondarySubtitle is null &&
            engine.Core.GetProperty("sub-text") is MpvValue.Text { Value: "MamboPrimary" } &&
            engine.Core.GetProperty("secondary-sub-text") is not MpvValue.Text { Value.Length: > 0 }, ct);
        await player.DispatchSmokeKeyAsync(VirtualKey.Escape);
        await WaitAsync(() => !player.HasOpenMenu, ct);
    }
}
