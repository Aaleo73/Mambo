using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mambo.Core.Contracts;
using Mambo.Core.Networking;

namespace Mambo.Core.Playback;

internal static class PlaybackVersions
{
    // 详情的源顺序与开播时可能不同。按具体条目和源 ID 匹配，禁止用序号、文件路径或标题猜测。
    private static string Key(string itemId, string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(itemId + "\0" + id)));

    private static IEnumerable<EmbyMediaSource> DistinctSources(EmbyMediaSource[]? sources) =>
        (sources ?? []).Where(s => s is not null && EmbyMapper.Identity(s.Id) is not null)
            .GroupBy(s => s.Id, StringComparer.Ordinal).Where(group => group.Count() == 1).Select(group => group.First());

    internal static ImmutableArray<PlaybackVersion> Describe(string itemId, EmbyMediaSource[]? sources)
    {
        var versions = ImmutableArray.CreateBuilder<PlaybackVersion>();
        foreach (var source in DistinctSources(sources))
        {
            var video = source.MediaStreams?.FirstOrDefault(s => s?.Type?.Equals("Video", StringComparison.OrdinalIgnoreCase) == true);
            var parts = new List<string> { $"版本 {versions.Count + 1}" };
            if (video?.Height is > 0 and <= 32768) parts.Add($"{video.Height}p");
            if (StreamCandidateBuilder.SafeFormat(video?.Codec) is { } codec) parts.Add(codec.ToUpperInvariant());
            if (StreamCandidateBuilder.SafeFormat(source.Container) is { } format) parts.Add(format.ToUpperInvariant());
            if (source.Bitrate is > 0) parts.Add((source.Bitrate.Value / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps");
            if (source.RunTimeTicks is > 0) parts.Add($"{(long)Math.Ceiling(TimeSpan.FromTicks(source.RunTimeTicks.Value).TotalMinutes)} 分钟");
            versions.Add(new(Key(itemId, source.Id!), string.Join(" · ", parts)));
        }
        return versions.Count > 1 ? versions.DrainToImmutable() : [];
    }

    internal static EmbyMediaSource Require(string itemId, EmbyMediaSource[]? sources, string version) =>
        DistinctSources(sources).FirstOrDefault(s => Key(itemId, s.Id!) == version)
            ?? throw Unavailable();

    internal static AppException Unavailable() => new(new(AppErrorKind.Player, ErrorCodes.ItemNotPlayable,
        "所选版本已不可用，请返回详情页刷新或选择自动。", false));
}
