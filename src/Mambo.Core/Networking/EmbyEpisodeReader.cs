using System.Globalization;
using Mambo.Core.Contracts;
using Mambo.Core.Session;

namespace Mambo.Core.Networking;

/// <summary>按服务器实际返回条数分页读取剧集，单页大小不作为整季集数上限。</summary>
internal sealed class EmbyEpisodeReader(EmbyApi api, RequestScheduler? scheduler = null)
{
    private const int PageSize = 500;

    public async Task<EmbyItem[]> ReadAllAsync(AccountSession account, string parentId, string fields, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, account.Token);
        var cancellation = linked.Token;
        var path = "Users/" + EmbyApi.Escape(account.Secret.UserId) + "/Items?ParentId=" + EmbyApi.Escape(parentId) +
            "&IncludeItemTypes=Episode&Recursive=true&SortBy=ParentIndexNumber,IndexNumber,SortName&SortOrder=Ascending&Limit=" +
            PageSize.ToString(CultureInfo.InvariantCulture) + "&Fields=" + EmbyApi.Escape(fields) + "&StartIndex=";
        var items = new List<EmbyItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var pagePath = path + offset.ToString(CultureInfo.InvariantCulture);
            var response = await (scheduler is null ? api.ItemsAsync(account, pagePath, cancellation) :
                scheduler.RunAsync(ct => api.ItemsAsync(account, pagePath, ct), scopeToken: cancellation)).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var rows = response.Items ?? [];
            if (rows.Length > PageSize || response.TotalRecordCount < 0 || offset > int.MaxValue - rows.Length)
                throw InvalidResponse();
            var progressed = false;
            foreach (var row in rows)
                if (EmbyMapper.Identity(row?.Id) is { } id && seen.Add(id)) progressed = true;
            var more = HasMore(offset, rows.Length, response.TotalRecordCount, progressed);
            if (progressed) items.AddRange(rows);
            offset += rows.Length;
            if (!more) break;
        }
        return items.ToArray();
    }

    // 服务端可限制实际页长。无总数时探测至空页或重复页，有总数却无法前进时保留原游标重试。
    internal static bool HasMore(int offset, int received, int? total, bool progressed)
    {
        if (!progressed)
        {
            if (offset < total || (offset == 0 && received > 0)) throw InvalidResponse();
            return false;
        }
        return total is null || offset + received < total;
    }

    private static AppException InvalidResponse() => new(ErrorText.InvalidResponse("加载剧集"));
}
