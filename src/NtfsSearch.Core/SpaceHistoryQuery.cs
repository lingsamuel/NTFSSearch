namespace NtfsSearch.Core;

internal sealed record HistoryRow(string Name, string Path, bool Direct,
    long Added, long Released, long MovedIn, long MovedOut);
internal readonly record struct HistoryRange(long StartMs, long EndMs);
internal sealed record SpaceHistoryResult(string Path, bool Partial, bool Coarse, long ResolutionMs,
    List<HistoryRange> Coverage, List<SpaceSample> Samples, HistoryRow[] Rows);

/// <summary>存档和未落盘数据使用同一查询，只累计所选路径的直接下一级，避免重复计算祖先。</summary>
internal sealed class SpaceHistoryQuery(string path, long from, long to)
{
    private readonly Dictionary<string, SpaceDelta> rows = new(StringComparer.Ordinal);
    private readonly List<SpaceSample> samples = [];
    private readonly List<HistoryRange> coverage = [];
    private bool coarse;
    private long resolution;
    internal bool Partial { get; set; }
    internal bool Overlaps(long start, long end) => start < to && end > from;

    internal void Include(long start, long end, bool merged, bool incomplete)
    {
        coarse |= merged || start < from || end > to;
        resolution = Math.Max(resolution, end - start);
        Partial |= incomplete;
        coverage.Add(new(Math.Max(start, from), Math.Min(end, to)));
    }

    internal void Sample(SpaceSample sample)
    {
        if (sample.TimeMs >= from && sample.TimeMs < to) samples.Add(sample);
    }

    internal void Accumulate(string parent, SpaceDelta delta)
    {
        // 已按卷 GUID 过滤。盘符可以改变，卷内路径须保持 NTFS 区分大小写的目录边界。
        if (parent.Length < 3 || !parent.AsSpan(2).StartsWith(path.AsSpan(2), StringComparison.Ordinal)) return;
        int separator = parent.IndexOf('\\', path.Length);
        var key = separator < 0 ? path : string.Concat(path.AsSpan(), parent.AsSpan(path.Length, separator + 1 - path.Length));
        rows[key] = rows.GetValueOrDefault(key) + delta;
    }

    internal SpaceHistoryResult Finish()
    {
        List<HistoryRange> spans = [];
        foreach (var span in coverage.OrderBy(s => s.StartMs))
        {
            if (spans.Count == 0 || span.StartMs > spans[^1].EndMs) spans.Add(span);
            else spans[^1] = new(spans[^1].StartMs, Math.Max(span.EndMs, spans[^1].EndMs));
        }
        // 允许最新一次后台在线检查与用户点击之间的几秒偏差。
        bool partial = Partial || spans.Count != 1 || spans[0].StartMs > from || spans[0].EndMs < to - 15000;
        var result = rows.Select(pair =>
        {
            var delta = pair.Value;
            bool direct = pair.Key.Length == path.Length;
            return new HistoryRow(direct ? "" : pair.Key[path.Length..^1], pair.Key, direct,
                delta.Added, delta.Released, delta.MovedIn, delta.MovedOut);
        }).OrderByDescending(row => row.Added - row.Released).ThenByDescending(row => row.Added)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();
        samples.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        return new(path, partial, coarse, resolution, spans, samples, result);
    }
}

internal sealed partial class SpaceHistory
{
    /// <summary>内存与磁盘交接期间查询等待同一批提交，不会同时读到某个时段的两份副本。</summary>
    internal SpaceHistoryResult Query(string volume, string root, string path, long from, long to,
        CancellationToken token = default)
    {
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) path = root;
        path = path.TrimEnd('\\') + "\\";
        var query = new SpaceHistoryQuery(path, from, to);
        DateOnly Day(long ms) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
            DateTimeOffset.FromUnixTimeMilliseconds(ms), clock.LocalTimeZone).DateTime);
        lock (archiveGate)
        {
            token.ThrowIfCancellationRequested();
            SpaceBucket[] frozen;
            lock (gate)
            {
                var selected = buckets.Where(b => b.Volume == volume && query.Overlaps(b.StartMs, b.EndMs));
                active.TryGetValue(volume, out var current);
                frozen = selected.Where(b => b != current).ToArray();
                if (current is not null && query.Overlaps(current.StartMs, current.EndMs)) Read(current);
            }
            foreach (var bucket in frozen) Read(bucket);
            archive?.Read(volume, Day(from), Day(to), query, token);
        }
        return query.Finish();

        void Read(SpaceBucket bucket)
        {
            query.Include(bucket.StartMs, bucket.EndMs, bucket.Coarse, bucket.Incomplete);
            foreach (var sample in bucket.Samples) query.Sample(sample);
            int i = 0;
            foreach (var (parent, delta) in bucket.Deltas)
            {
                if ((i++ & 1023) == 0) token.ThrowIfCancellationRequested();
                query.Accumulate(parent.Path, delta);
            }
        }
    }
}
