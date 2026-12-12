using Mambo.Core.Contracts;

namespace Mambo.App.Shell;

/// <summary>
/// 统一的播放入口：启动中再次点击无效，同一项目正在播放时也无效；
/// 已有内容在播放时先确认替换。
/// </summary>
public sealed class PlaybackLauncher(IPlaybackService playback, DialogService dialogs, ToastService toasts)
{
    private static readonly object HintGate = new();
    private static PlaybackLaunchHint? pendingHint;
    private static long pendingHintAt;

    internal static PlaybackLaunchHint? ConsumeHint(IPlaybackSession session)
    {
        lock (HintGate)
        {
            if (pendingHint is not { } hint) return null;
            if (Environment.TickCount64 - pendingHintAt > 10_000)
            {
                pendingHint = null;
                return null;
            }
            if (!hint.Matches(session)) return null;
            pendingHint = null;
            return hint;
        }
    }

    internal static void ResetForAccount() => RecordHint(null);

    private static void RecordHint(PlaybackLaunchHint? hint)
    {
        lock (HintGate)
        {
            pendingHint = hint;
            pendingHintAt = hint is null ? 0 : Environment.TickCount64;
        }
    }

    private static void ClearHint(PlaybackLaunchHint? hint)
    {
        if (hint is null) return;
        lock (HintGate)
        {
            if (ReferenceEquals(pendingHint, hint)) pendingHint = null;
        }
    }

    public async Task PlayAsync(string itemId, long? startTicks = null, PlaybackLaunchHint? hint = null, string? versionKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(itemId);
        if (playback.IsStarting || dialogs.IsOpen) return;
        if (playback.Current?.Snapshot.Entry?.Matches(itemId, versionKey) == true) return;
        var generation = toasts.AccountGeneration;
        var replace = false;
        if (playback.Current is not null)
        {
            if (!await dialogs.ConfirmAsync(new ConfirmRequest("切换播放？", "当前播放将结束并保存进度。", "切换", danger: true))) return;
            if (generation != toasts.AccountGeneration) return;
            replace = true;
        }
        RecordHint(hint);
        try
        {
            await playback.PlayAsync(new PlayRequest(itemId, startTicks, replace) { VersionKey = versionKey });
        }
        catch (AppException ex) when (ex.Error.Code is ErrorCodes.PlaybackBusy)
        {
            ClearHint(hint);
        }
        catch (AppException ex)
        {
            ClearHint(hint);
            toasts.ShowPlaybackError(generation, "播放失败：" + ex.Error.Message, () => _ = PlayAsync(itemId, startTicks, hint, versionKey));
        }
        catch (OperationCanceledException)
        {
            ClearHint(hint);
        }
    }
}
