namespace Mambo.Core.Persistence;

public sealed class AppPaths
{
    public AppPaths(string? root = null)
    {
        Root = Path.GetFullPath(root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mambo"));
        Directory.CreateDirectory(Root);
    }
    public string Root { get; }
    public string Settings => Path.Combine(Root, "settings.json");
    public string QueryCache => DirectoryPath("cache", "query");
    internal string ImageDirectory => Path.Combine(Root, "cache", "images");
    public string Images => Directory.CreateDirectory(ImageDirectory).FullName;
    public string BulletChatCache => DirectoryPath("cache", "bullet-chat");
    public string BulletChatHistory => Path.Combine(Root, "bullet-chat-history.json");
    public string Outbox => Path.Combine(DirectoryPath("outbox"), "stop-reports.json");
    public string Logs => DirectoryPath("logs");
    public string ShaderCache => DirectoryPath("mpv", "shader-cache");

    // 统计、清除与淘汰共用同一批文件。只读枚举不创建目录，也不跟随目录联接。
    internal IEnumerable<FileInfo> ImageFiles() => CacheFiles("images", "*.img", recursive: true);
    internal IEnumerable<FileInfo> BulletChatFiles() => CacheFiles("bullet-chat", "*.json");
    internal IEnumerable<FileInfo> QueryFiles(string scope) => CacheFiles("query", QueryName(scope));
    internal IEnumerable<FileInfo> AllQueryFiles() => CacheFiles("query", "*.json");
    internal string QueryFile(string scope) => Path.Combine(QueryCache, QueryName(scope));

    private static string QueryName(string scope)
    {
        if (scope.Length != 64 || scope.Any(c => !char.IsAsciiHexDigit(c))) throw new ArgumentException("缓存作用域无效。", nameof(scope));
        return scope + ".json";
    }

    private IEnumerable<FileInfo> CacheFiles(string child, string pattern, bool recursive = false)
    {
        var cache = Path.Combine(Root, "cache");
        var folder = Path.Combine(cache, child);
        if (!IsOrdinaryDirectory(Root) || !IsOrdinaryDirectory(cache) || !IsOrdinaryDirectory(folder)) return [];
        return new DirectoryInfo(folder).EnumerateFiles(pattern, new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        });
    }

    private static bool IsOrdinaryDirectory(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private string DirectoryPath(params string[] parts)
    {
        var path = Path.Combine([Root, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }
}
