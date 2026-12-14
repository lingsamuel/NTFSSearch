using System.Diagnostics;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using NtfsSearch.Core;

namespace NtfsSearch.App;

/// <summary>同一监听上的 HTTP 与 MCP 查询共用搜索名额和截止时间策略。状态和工具发现不占名额。</summary>
internal sealed class LocalSearchQueries(SearchHost host, IHostApplicationLifetime lifetime) : IDisposable
{
    private readonly ConcurrencyLimiter searches = new(new() { PermitLimit = 4, QueueLimit = 0 });
    private const int MaxPageSize = 1000;
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] DateTimeFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK"];

    public void Dispose() => searches.Dispose();

    /// <summary>取得名额后再读取请求，让慢速 HTTP 请求也受查询时限和并发数约束。</summary>
    internal async ValueTask<(LocalSearchRequest Query, SearchResult Result)> SearchAsync(
        Func<CancellationToken, ValueTask<LocalSearchRequest?>> readQuery, CancellationToken token,
        SearchFilter? nameFilter = null, bool allowWslPaths = false)
    {
        using var lease = searches.AttemptAcquire();
        if (!lease.IsAcquired)
            throw new BadHttpRequestException("本机查询正忙，请稍后重试。", StatusCodes.Status503ServiceUnavailable);

        var stopping = lifetime.ApplicationStopping;
        long started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        deadline.CancelAfter(SearchTimeout);
        var deadlineGate = new object();
        bool deadlineExtended = false;
        try
        {
            var query = await readQuery(deadline.Token);
            if (query is null) throw new ArgumentException("缺少 JSON 查询对象。");
            if (query.Limit is < 0 or > MaxPageSize) throw new ArgumentException($"limit 必须在 0–{MaxPageSize} 之间。");
            SortField sort = query.Sort?.ToLowerInvariant() switch
            {
                "name" => SortField.Name,
                "path" => SortField.Path,
                "size" => SortField.Size,
                "modified" => SortField.Modified,
                _ => throw new ArgumentException("sort 必须为 name、path、size 或 modified。")
            };
            IndexMetadata metadata = host.Metadata;
            if ((sort == SortField.Size || query.MinSizeBytes.HasValue || query.MaxSizeBytes.HasValue)
                && !metadata.HasFlag(IndexMetadata.FileSize))
                throw IndexSettingRequired("索引文件大小");
            if ((sort == SortField.Modified || query.ModifiedFrom is not null || query.ModifiedBefore is not null)
                && !metadata.HasFlag(IndexMetadata.ModifiedTime))
                throw IndexSettingRequired("索引修改时间");
            if ((query.CreatedFrom is not null || query.CreatedBefore is not null)
                && !metadata.HasFlag(IndexMetadata.CreationTime))
                throw IndexSettingRequired("索引创建时间");
            var filter = (nameFilter ?? new SearchFilter()) with
            {
                MinSizeBytes = query.MinSizeBytes, MaxSizeBytes = query.MaxSizeBytes,
                ModifiedFromUtcTicks = ParseUtcTicks(query.ModifiedFrom, "modifiedFrom"),
                ModifiedBeforeUtcTicks = ParseUtcTicks(query.ModifiedBefore, "modifiedBefore"),
                CreatedFromUtcTicks = ParseUtcTicks(query.CreatedFrom, "createdFrom"),
                CreatedBeforeUtcTicks = ParseUtcTicks(query.CreatedBefore, "createdBefore")
            };
            var result = host.Catalog.SearchHttp(query.Text ?? "", sort, query.Descending, query.MatchPath,
                query.Offset, query.Limit, deadline.Token, filter, AllowColdQuery, allowWslPaths);
            deadline.Token.ThrowIfCancellationRequested();
            return (query, result);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            if (stopping.IsCancellationRequested)
                throw new BadHttpRequestException("本机 HTTP 搜索服务正在停止。", StatusCodes.Status503ServiceUnavailable);
            throw new BadHttpRequestException("本机查询超时。", StatusCodes.Status504GatewayTimeout);
        }

        void AllowColdQuery()
        {
            // 各卷可以并行接触冷排列，只延长一次，并从收到请求起计算总时限。
            lock (deadlineGate)
            {
                if (deadlineExtended) return;
                var remaining = LocalSearchEndpoint.OnDemandSortTimeout - Stopwatch.GetElapsedTime(started);
                deadline.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                deadlineExtended = true;
            }
        }
    }

    private static long? ParseUtcTicks(string? value, string field)
    {
        if (value is null) return null;
        bool hasOffset = value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':';
        if (hasOffset && DateTimeOffset.TryParseExact(value, DateTimeFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed)) return parsed.UtcTicks;
        throw new ArgumentException($"{field} 必须为带时区的 ISO 8601 时间戳。");
    }

    internal static DateTime? ToUtc(long? ticks) =>
        ticks is long value && value >= DateTime.MinValue.Ticks && value <= DateTime.MaxValue.Ticks
            ? new DateTime(value, DateTimeKind.Utc) : null;

    private static ArgumentException IndexSettingRequired(string setting) =>
        new($"请在设置中开启「{setting}」并重启应用以使用此查询条件。");
}
