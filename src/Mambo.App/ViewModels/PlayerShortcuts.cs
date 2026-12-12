using Windows.System;

namespace Mambo.App.ViewModels;

internal enum PlayerAction
{
    Pause, SeekBackward, SeekForward, VolumeDown, VolumeUp, Mute,
    Slower, Faster, FrameBackward, FrameForward,
    CycleSubtitle, CycleAudio, BulletChat, Episodes,
    Fullscreen, Dismiss, Close, Shortcuts,
}

/// <summary>播放层的键位定义同时是速查表的只读行。按系统虚拟键匹配，不解析输入法产生的字符。</summary>
public sealed partial class PlayerShortcut
{
    internal PlayerAction Action { get; }
    internal VirtualKey Key { get; }
    internal bool Alt { get; }
    internal bool CanRepeat { get; }
    public string Label { get; }
    public string KeyText { get; }
    public string RepeatText => CanRepeat ? "可长按" : "";

    internal PlayerShortcut(PlayerAction action, VirtualKey key, string label, string? keyText = null, bool repeat = false, bool alt = false)
    {
        Action = action;
        Key = key;
        Alt = alt;
        Label = label;
        CanRepeat = repeat;
        KeyText = (alt ? "Alt+" : "") + (keyText ?? key.ToString());
    }
}

internal static class PlayerShortcuts
{
    // ItemsRepeater 需要具体集合类型的 WinRT 投影。
    internal static readonly List<PlayerShortcut> All =
    [
        new(PlayerAction.Pause, VirtualKey.Space, "播放 / 暂停", "空格"),
        new(PlayerAction.SeekBackward, VirtualKey.Left, "后退 5 秒", "←", repeat: true),
        new(PlayerAction.SeekForward, VirtualKey.Right, "前进 5 秒", "→", repeat: true),
        new(PlayerAction.VolumeDown, VirtualKey.Down, "音量降低 5", "↓", repeat: true),
        new(PlayerAction.VolumeUp, VirtualKey.Up, "音量提高 5", "↑", repeat: true),
        new(PlayerAction.Mute, VirtualKey.M, "静音 / 取消静音"),
        new(PlayerAction.Slower, (VirtualKey)219, "降低倍速", "[", repeat: true),
        new(PlayerAction.Faster, (VirtualKey)221, "提高倍速", "]", repeat: true),
        new(PlayerAction.FrameBackward, (VirtualKey)188, "上一帧", ",", repeat: true),
        new(PlayerAction.FrameForward, (VirtualKey)190, "下一帧", ".", repeat: true),
        new(PlayerAction.CycleSubtitle, VirtualKey.C, "切换字幕"),
        new(PlayerAction.CycleAudio, VirtualKey.V, "切换音轨"),
        new(PlayerAction.BulletChat, VirtualKey.D, "开关弹幕"),
        new(PlayerAction.Episodes, VirtualKey.E, "展开 / 收起选集（窗口模式）"),
        new(PlayerAction.Fullscreen, VirtualKey.F11, "切换全屏"),
        new(PlayerAction.Dismiss, VirtualKey.Escape, "关闭浮层、退出画中画或全屏、结束播放", "Esc"),
        new(PlayerAction.Close, VirtualKey.Left, "关闭播放", "←", alt: true),
        new(PlayerAction.Shortcuts, VirtualKey.F1, "快捷键速查"),
    ];

    internal static PlayerShortcut? Find(VirtualKey key, bool alt, bool control)
    {
        foreach (var shortcut in All)
        {
            if (shortcut.Key != key) continue;
            // 保留 Esc、F11 和 Alt+← 的优先级，其余播放键不截获 Alt / Ctrl 组合。
            if (shortcut.Action is PlayerAction.Dismiss or PlayerAction.Fullscreen ||
                (shortcut.Alt ? alt : !alt && !control)) return shortcut;
        }
        return null;
    }

    internal static string ToolTip(PlayerAction action, string? label = null, PlayerAction? other = null)
    {
        var shortcut = All.First(item => item.Action == action);
        var keys = other is null ? shortcut.KeyText : shortcut.KeyText + " / " + All.First(item => item.Action == other).KeyText;
        return $"{label ?? shortcut.Label}（{keys}）";
    }
}
