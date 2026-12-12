using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mambo.Core.Contracts;
using Mambo.Core.Playback;

[assembly: InternalsVisibleTo("Mambo.Core.Tests")]

namespace Mambo.Core.Persistence;

internal sealed record SettingsMigrationResult(SettingsDocument Document, bool NeedsRewrite);

internal static class SettingsMigrations
{
    internal const int VideoQualityPreferenceLimit = 500;
    internal const int TrackPreferenceLimit = 500;

    internal static SettingsMigrationResult? Apply(ReadOnlySpan<byte> bytes)
    {
        // ImmutableArray 是值类型；JSON null 在反序列化时就会失败，先修复这类可选筛选数组。
        var root = JsonNode.Parse(bytes);
        // 新版本的字段结构可能完全不同，必须在任何旧版修复或反序列化之前判断。
        if (root is JsonObject header && header.Any(static pair =>
            pair.Key.Equals(nameof(SettingsDocument.Version), StringComparison.OrdinalIgnoreCase) &&
            pair.Value is JsonValue raw && raw.TryGetValue<long>(out var version) && version > 1))
            throw new InvalidDataException();
        var arraysRepaired = RepairNullPreferenceArrays(root);
        var qualityJsonRepaired = RepairVideoQualityJson(root);
        var tracksJsonRepaired = RepairTrackJson(root);
        var value = arraysRepaired || qualityJsonRepaired || tracksJsonRepaired ? JsonSerializer.Deserialize(root!.ToJsonString(), StorageJsonContext.Default.SettingsDocument) :
            JsonSerializer.Deserialize(bytes, StorageJsonContext.Default.SettingsDocument);
        if (value is null || value.Version != 1 || value.Settings is null) return null;
        var settings = value.Settings;
        // 旧文档没有弹幕设置：缺失的对象反序列化为 null、缺失的数值为 0，逐项落回默认值。
        var bulletChat = NormalizeBulletChat(settings.BulletChat, out var bulletChatRepaired);
        if (bulletChatRepaired) settings = settings with { BulletChat = bulletChat };
        var style = SubtitleStyle.Normalize(settings.SubtitleStyle);
        var styleRepaired = style != settings.SubtitleStyle;
        var languagesRepaired = !TrackSelection.IsPreference(settings.PreferredAudioLanguage, false) || !TrackSelection.IsPreference(settings.PreferredSubtitleLanguage, true);
        settings = settings with { SubtitleStyle = style,
            PreferredAudioLanguage = TrackSelection.IsPreference(settings.PreferredAudioLanguage, false) ? settings.PreferredAudioLanguage : "auto",
            PreferredSubtitleLanguage = TrackSelection.IsPreference(settings.PreferredSubtitleLanguage, true) ? settings.PreferredSubtitleLanguage : "zh" };
        Validate(settings);
        // 源生成反序列化会为缺失的 init-only 布尔成员写入 false；显式迁移旧文档，
        // 不能靠属性初始化器，也不能覆盖用户已保存的列表选择。
        // EpisodePanelCollapsed 缺失时默认为 false，HardwareDecoding 缺失时默认为 Auto（0），均无需回写。
        var episodeLayoutRepaired = root is JsonObject document &&
            document.FirstOrDefault(static property => property.Key.Equals(nameof(SettingsDocument.Settings), StringComparison.OrdinalIgnoreCase)).Value is JsonObject storedSettings &&
            !storedSettings.Any(static property => property.Key.Equals(nameof(AppSettings.UseEpisodeGrid), StringComparison.OrdinalIgnoreCase));
        if (episodeLayoutRepaired) settings = settings with { UseEpisodeGrid = true };
        var externalRepaired = settings.ExternalMpvApproval is not null && !MatchesApproval(settings) ||
            settings.PlaybackMode == PlaybackMode.External && !MatchesApproval(settings);
        if (externalRepaired) settings = settings with { PlaybackMode = PlaybackMode.Embedded, ExternalMpvApproval = null };
        // 非关键字段损坏只丢弃对应输入，不重置有效的设备标识与其他偏好。
        var connection = NormalizeConnection(value.Connection, out var connectionRepaired);
        var preferences = NormalizePreferences(value.Preferences, out var preferencesRepaired);
        var videoQualityPreferences = NormalizeVideoQualityPreferences(value.VideoQualityPreferences, out var qualityPreferencesRepaired);
        var trackPreferences = NormalizeTrackPreferences(value.TrackPreferences, out var trackPreferencesRepaired);
        var needsRewrite = arraysRepaired || connectionRepaired || preferencesRepaired || externalRepaired || episodeLayoutRepaired || bulletChatRepaired || qualityPreferencesRepaired || qualityJsonRepaired ||
            tracksJsonRepaired || styleRepaired || languagesRepaired || trackPreferencesRepaired;
        var documentValue = value with
        {
            Settings = settings,
            Connection = connection,
            Preferences = preferences,
            VideoQualityPreferences = videoQualityPreferences,
            TrackPreferences = trackPreferences,
        };
        return new(documentValue, needsRewrite);
    }

    internal static void Validate(AppSettings? value)
    {
        if (value is null || value.DeviceId == Guid.Empty || !double.IsFinite(value.Volume) || value.Volume is < 0 or > 100 ||
            !Enum.IsDefined(value.PlaybackMode) || !Enum.IsDefined(value.HdrMode) || !Enum.IsDefined(value.HardwareDecoding) ||
            !Enum.IsDefined(value.ThemeMode)) throw Invalid("播放器设置无效。");
        if (value.BulletChat is not { } bulletChat || NormalizeBulletChat(bulletChat, out _) != bulletChat) throw Invalid("弹幕设置无效。");
        if (!TrackSelection.IsPreference(value.PreferredAudioLanguage, false) || !TrackSelection.IsPreference(value.PreferredSubtitleLanguage, true)) throw Invalid("首选语言无效。");
        SubtitleStyle.Validate(value.SubtitleStyle);
    }

    private static bool RepairTrackJson(JsonNode? root)
    {
        if (root is not JsonObject document) return false;
        var repaired = false;
        static KeyValuePair<string, JsonNode?> Field(JsonObject value, string name) => value.FirstOrDefault(property => property.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
        static bool StringValue(JsonNode? node, out string? value)
        {
            value = null;
            return node is JsonValue json && json.TryGetValue(out value);
        }
        var settingsField = Field(document, nameof(SettingsDocument.Settings));
        var clearAudio = false;
        var clearSubtitle = false;
        if (settingsField.Value is JsonObject settings)
        {
            foreach (var (name, subtitle, fallback) in new[] { (nameof(AppSettings.PreferredAudioLanguage), false, "auto"), (nameof(AppSettings.PreferredSubtitleLanguage), true, "zh") })
            {
                var field = Field(settings, name);
                if (field.Key is null) { settings[name] = fallback; repaired = true; continue; }
                if (StringValue(field.Value, out var language) && TrackSelection.IsPreference(language, subtitle)) continue;
                settings[field.Key] = fallback;
                if (subtitle) clearSubtitle = true; else clearAudio = true;
                repaired = true;
            }
            var styleField = Field(settings, nameof(AppSettings.SubtitleStyle));
            var defaults = new SubtitleStyleSettings();
            if (styleField.Value is not JsonObject style)
            {
                settings[styleField.Key ?? nameof(AppSettings.SubtitleStyle)] = JsonSerializer.SerializeToNode(defaults, StorageJsonContext.Default.SubtitleStyleSettings);
                repaired = true;
            }
            else
            {
                foreach (var (name, minimum, maximum, fallback) in new[] { (nameof(SubtitleStyleSettings.FontSize), 18d, 72d, defaults.FontSize),
                    (nameof(SubtitleStyleSettings.OutlineSize), 0d, 6d, defaults.OutlineSize), (nameof(SubtitleStyleSettings.BottomMargin), 0d, 180d, defaults.BottomMargin) })
                {
                    var field = Field(style, name);
                    if (field.Key is not null && field.Value is JsonValue json && json.TryGetValue<double>(out var number) && SubtitleStyle.ValidNumber(number, minimum, maximum)) continue;
                    style[field.Key ?? name] = fallback;
                    repaired = true;
                }
                foreach (var (name, fallback, font) in new[] { (nameof(SubtitleStyleSettings.FontFamily), defaults.FontFamily, true), (nameof(SubtitleStyleSettings.TextColor), defaults.TextColor, false) })
                {
                    var field = Field(style, name);
                    if (field.Key is not null && StringValue(field.Value, out var text) && (font ? SubtitleStyle.ValidFont(text) : SubtitleStyle.ValidColor(text))) continue;
                    style[field.Key ?? name] = fallback;
                    repaired = true;
                }
                var ass = Field(style, nameof(SubtitleStyleSettings.OverrideAssStyle));
                if (ass.Key is not null && !(ass.Value is JsonValue assJson && assJson.TryGetValue<bool>(out _)))
                { style[ass.Key] = false; repaired = true; }
            }
        }
        foreach (var name in new[] { nameof(SettingsDocument.AudioLanguageRevision), nameof(SettingsDocument.SubtitleLanguageRevision) })
        {
            var field = Field(document, name);
            if (field.Key is null) continue;
            if (field.Value is JsonValue json && json.TryGetValue<long>(out var revision) && revision is >= 0 and < long.MaxValue) continue;
            document[field.Key] = 0;
            if (name == nameof(SettingsDocument.AudioLanguageRevision)) clearAudio = true; else clearSubtitle = true;
            repaired = true;
        }
        var tracksField = Field(document, nameof(SettingsDocument.TrackPreferences));
        if (tracksField.Key is not null)
        {
            if (tracksField.Value is not JsonObject tracks)
            { document[tracksField.Key] = new JsonObject(); repaired = true; }
            else foreach (var (key, node) in tracks.ToArray())
            {
                TrackPreferenceRecord? record = null;
                try { if (TrackPreferences.IsValidKey(key) && node is not null) record = JsonSerializer.Deserialize(node, StorageJsonContext.Default.TrackPreferenceRecord); }
                catch (JsonException) { }
                if (record is null) { tracks.Remove(key); repaired = true; continue; }
                var exact = key.AsSpan(64).StartsWith("|item|", StringComparison.Ordinal);
                var audio = !clearAudio && TrackPreferences.ValidChoice(record.Audio, TrackKind.Audio, exact) ? record.Audio : null;
                var subtitle = !clearSubtitle && TrackPreferences.ValidChoice(record.Subtitle, TrackKind.Subtitle, exact) ? record.Subtitle : null;
                if (audio is null && subtitle is null) { tracks.Remove(key); repaired = true; }
                else if (audio != record.Audio || subtitle != record.Subtitle)
                { tracks[key] = JsonSerializer.SerializeToNode(new TrackPreferenceRecord(audio, subtitle), StorageJsonContext.Default.TrackPreferenceRecord); repaired = true; }
            }
        }
        return repaired;
    }

    private static Dictionary<string, TrackPreferenceRecord> NormalizeTrackPreferences(Dictionary<string, TrackPreferenceRecord>? values, out bool repaired)
    {
        repaired = values is null || values.Count > TrackPreferenceLimit;
        var result = new Dictionary<string, TrackPreferenceRecord>(StringComparer.Ordinal);
        if (values is null) return result;
        foreach (var pair in values.Skip(Math.Max(0, values.Count - TrackPreferenceLimit))) result[pair.Key] = pair.Value;
        return result;
    }

    private static bool RepairVideoQualityJson(JsonNode? root)
    {
        if (root is not JsonObject document) return false;
        static bool IsMode(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) && Enum.IsDefined((VideoQualityMode)number);
        var stored = document.FirstOrDefault(static property => property.Key.Equals(nameof(SettingsDocument.VideoQualityPreferences), StringComparison.OrdinalIgnoreCase));
        if (stored.Key is null) return false;
        if (stored.Value is not JsonObject preferences) { document[stored.Key] = new JsonObject(); return true; }
        var repaired = false;
        foreach (var pair in preferences.ToArray())
            if (!IsMode(pair.Value)) { preferences.Remove(pair.Key); repaired = true; }
        return repaired;
    }

    private static Dictionary<string, VideoQualityMode> NormalizeVideoQualityPreferences(Dictionary<string, VideoQualityMode>? values, out bool repaired)
    {
        repaired = values is null;
        var result = new Dictionary<string, VideoQualityMode>(StringComparer.Ordinal);
        if (values is null) return result;
        var valid = values.Where(pair => VideoQualityPreferences.IsValidKey(pair.Key) && Enum.IsDefined(pair.Value)).ToArray();
        repaired = valid.Length != values.Count || valid.Length > VideoQualityPreferenceLimit;
        foreach (var (key, mode) in valid.Skip(Math.Max(0, valid.Length - VideoQualityPreferenceLimit))) result[key] = mode;
        return result;
    }

    private static BulletChatSettings NormalizeBulletChat(BulletChatSettings? value, out bool repaired)
    {
        var defaults = new BulletChatSettings();
        if (value is null) { repaired = true; return defaults; }
        static double Keep(double stored, double minimum, double maximum, double fallback) =>
            double.IsFinite(stored) && stored >= minimum && stored <= maximum ? stored : fallback;
        var result = value with
        {
            Opacity = Keep(value.Opacity, 0.2, 1, defaults.Opacity),
            FontScale = Keep(value.FontScale, 0.6, 2, defaults.FontScale),
            ScrollSeconds = Keep(value.ScrollSeconds, 5, 30, defaults.ScrollSeconds),
            Area = Keep(value.Area, 0.1, 1, defaults.Area),
        };
        if (result.DefaultsVersion != BulletChatSettings.CurrentDefaults)
        {
            // 第 1 版把显示区域的默认值从 0.85 改为 0.25。只迁移仍是旧默认值的设置，用户自己选的保留；
            // 记下版本后，以后再选 0.85 不会被改回去。
            if (result.DefaultsVersion < 1 && result.Area == 0.85) result = result with { Area = defaults.Area };
            result = result with { DefaultsVersion = BulletChatSettings.CurrentDefaults };
        }
        repaired = result != value;
        return result;
    }

    private static ConnectionDefaults NormalizeConnection(ConnectionDefaults? value, out bool repaired)
    {
        repaired = value is null || value.ServerAddress is null || value.UserName is null;
        var address = value?.ServerAddress ?? "";
        var userName = value?.UserName ?? "";
        if (Encoding.UTF8.GetByteCount(address) > 2048) { address = ""; repaired = true; }
        if (userName.Length > 256) { userName = ""; repaired = true; }
        return new ConnectionDefaults(address, userName);
    }

    private static bool RepairNullPreferenceArrays(JsonNode? root)
    {
        if (root is not JsonObject document || document.FirstOrDefault(static property =>
            property.Key.Equals(nameof(SettingsDocument.Preferences), StringComparison.OrdinalIgnoreCase)).Value is not JsonObject preferences) return false;
        var repaired = false;
        foreach (var (_, value) in preferences)
        {
            if (value is not JsonObject query) continue;
            foreach (var (name, array) in query.ToArray())
            {
                if (array is not null || !(name.Equals(nameof(LibraryQuery.Genres), StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(nameof(LibraryQuery.Years), StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(nameof(LibraryQuery.OfficialRatings), StringComparison.OrdinalIgnoreCase))) continue;
                query[name] = new JsonArray();
                repaired = true;
            }
        }
        return repaired;
    }

    private static Dictionary<string, LibraryQuery> NormalizePreferences(Dictionary<string, LibraryQuery>? values, out bool repaired)
    {
        repaired = values is null;
        var result = new Dictionary<string, LibraryQuery>(StringComparer.Ordinal);
        if (values is null) return result;
        foreach (var (key, query) in values)
        {
            if (string.IsNullOrWhiteSpace(key) || query is null || !Enum.IsDefined(query.Sort) || !Enum.IsDefined(query.Direction))
            { repaired = true; continue; }
            var genres = NormalizeArray(query.Genres, static value => !string.IsNullOrWhiteSpace(value) && value.Length <= 256, out var genresRepaired);
            var years = NormalizeArray(query.Years, static value => value is >= 1 and <= 9999, out var yearsRepaired);
            var ratings = NormalizeArray(query.OfficialRatings, static value => !string.IsNullOrWhiteSpace(value) && value.Length <= 256, out var ratingsRepaired);
            repaired |= genresRepaired || yearsRepaired || ratingsRepaired;
            result[key] = query with
            {
                Genres = genres,
                Years = years,
                OfficialRatings = ratings,
            };
        }
        return result;
    }

    private static ImmutableArray<T> NormalizeArray<T>(ImmutableArray<T> values, Func<T, bool> valid, out bool repaired)
    {
        if (values.IsDefault) { repaired = true; return []; }
        var filtered = values.Where(valid).Distinct().ToImmutableArray();
        repaired = filtered.Length != values.Length;
        return repaired ? filtered : values;
    }
    internal static AppException Invalid(string text) => new(new(AppErrorKind.Contract, ErrorCodes.InvalidArgument, text, false));

    internal static bool SamePath(string? left, string? right) => string.Equals(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);
    internal static bool MatchesApproval(AppSettings value) => value.ExternalMpvApproval is { } approval &&
        SamePath(value.ExternalMpvPath, approval.Path) && !string.IsNullOrWhiteSpace(approval.Path) && Path.IsPathFullyQualified(approval.Path) && approval.Size > 0 &&
        approval.LastWriteTimeUtcTicks > 0 && approval.LastWriteTimeUtcTicks <= DateTime.MaxValue.Ticks && !string.IsNullOrWhiteSpace(approval.Version) && approval.Version.Length <= 96 &&
        approval.Sha256 is { Length: 64 } && approval.Sha256.All(static character => char.IsAsciiHexDigit(character));
}
