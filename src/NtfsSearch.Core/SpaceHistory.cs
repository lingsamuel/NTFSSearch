namespace NtfsSearch.Core;

internal readonly record struct SpaceSample(long TimeMs, long FreeBytes);
internal sealed record GrowthCacheStatus(long UsedBytes, long LimitBytes, string? ArchiveError);

/// <summary>活动时段在缓存锁内修改。归档和查询只借用已封口的时段，不持有卷索引。</summary>
internal sealed class SpaceBucket(string volume, DateOnly day, long startMs)
{
    internal string Volume { get; } = volume;
    internal DateOnly Day { get; } = day;
    internal long StartMs { get; } = startMs;
    internal long EndMs { get; set; } = startMs + 1;
    internal bool Coarse { get; set; }
    internal bool Incomplete { get; set; }
    internal Dictionary<SpaceDirectory, SpaceDelta> Deltas { get; } = [];
    internal List<SpaceSample> Samples { get; } = [];

    // x64 字典每槽含哈希、链、目录身份与四个计数，另有桶号。容量包含空槽。
    // 字符串按 UTF-16 和 8 字节对齐估算，固定部分含两个集合、对象头和链表节点。
    internal long Bytes => 320L + Deltas.EnsureCapacity(0) * 60L + Samples.Capacity * 16L;

    internal void Add(SpaceDirectory directory, SpaceDelta delta)
    {
        Deltas[directory] = Deltas.GetValueOrDefault(directory) + delta;
    }

    internal SpaceBucket? TryMerge(SpaceBucket later)
    {
        // 不重复的目录明细无法靠合并减少条数。此时只有降采样有收益才需要重建字典。
        if (Samples.Count + later.Samples.Count <= 4 && Deltas.Count > 0 && later.Deltas.Count > 0)
        {
            var (smaller, larger) = Deltas.Count < later.Deltas.Count ? (Deltas, later.Deltas) : (later.Deltas, Deltas);
            if (!smaller.Keys.Any(larger.ContainsKey)) return null;
        }
        var merged = new SpaceBucket(Volume, Day, StartMs)
        {
            EndMs = later.EndMs, Coarse = true, Incomplete = Incomplete || later.Incomplete
        };
        merged.Deltas.EnsureCapacity(Math.Max(Deltas.Count, later.Deltas.Count));
        foreach (var (directory, delta) in Deltas) merged.Add(directory, delta);
        foreach (var (directory, delta) in later.Deltas) merged.Add(directory, delta);
        var samples = Samples.Concat(later.Samples).ToArray();
        if (samples.Length > 0)
            merged.Samples.AddRange(new[] { samples[0], samples.MinBy(s => s.FreeBytes),
                samples.MaxBy(s => s.FreeBytes), samples[^1] }.Distinct().OrderBy(s => s.TimeMs));
        return merged.Bytes < Bytes + later.Bytes ? merged : null;
    }
}

/// <summary>所有卷共享历史预算。采集只接触内存，归档及回读使用独立的串行锁。</summary>
internal sealed partial class SpaceHistory(string? directory, TimeProvider clock)
{
    private readonly object gate = new();
    private readonly object archiveGate = new();
    private readonly LinkedList<SpaceBucket> buckets = [];
    private readonly Dictionary<string, SpaceBucket> active = [];
    private readonly SpaceHistoryArchive? archive = directory is null ? null : new(directory);
    private GrowthSettings settings = new();
    private long used, limit;
    private NtfsVolume[] monitored = [];
    private SpaceBucket[] writing = [];
    private long lastWrite = clock.GetTimestamp();
    private string? archiveError;
    private bool failed;
    private readonly Dictionary<string, (long EndMs, bool Evicted)> continuation = [];
    private Dictionary<string, (string Text, int References)> paths = new(StringComparer.Ordinal);
    private long pathBytes;
    // 路径表的每个槽包含键、规范字符串引用、引用计数、链和桶号。相同路径跨时段仅计一次。
    private long Used => used + pathBytes + paths.EnsureCapacity(0) * 36L;

    internal GrowthCacheStatus Status { get { lock (gate) return new(Used, limit, archiveError); } }
    internal bool Enabled => Volatile.Read(ref limit) != 0;

    // 暂时断开但仍有待写数据的卷也占用预算，避免重新扫描时清空尚未保存的历史。
    internal void Configure(GrowthSettings value, NtfsVolume[] volumes)
    {
        lock (gate)
        {
            if (settings.Archive != value.Archive || settings.Enabled != value.Enabled)
                lastWrite = clock.GetTimestamp();
            settings = value;
            monitored = volumes;
            UpdateLimit();
        }
    }

    private void UpdateLimit()
    {
        var participating = monitored.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var bucket in buckets) participating.Add(bucket.Volume);
        foreach (var bucket in writing) participating.Add(bucket.Volume);
        limit = settings.Budget(participating.Count);
        if (limit == 0) continuation.Clear();
        Trim();
    }

    /// <summary>每批只取一次观察时间，缓存满也不会触发文件访问。</summary>
    internal void RecordBatch(string volume, Dictionary<SpaceDirectory, SpaceDelta> changes, bool incomplete = false)
    {
        if (changes.Count == 0 && !incomplete) return;
        lock (gate)
        {
            var now = clock.GetLocalNow();
            foreach (var (parent, delta) in changes) Add(volume, parent, delta, now);
            if (limit > 0 && incomplete)
            {
                GetBucket(volume, now).Incomplete = true;
                Trim();
            }
        }
    }

    internal void Record(string volume, SpaceDirectory parent, SpaceDelta delta)
    {
        lock (gate) Add(volume, parent, delta, clock.GetLocalNow());
    }

    private void Add(string volume, SpaceDirectory parent, SpaceDelta delta, DateTimeOffset now)
    {
        if (limit == 0 || delta == default) return;
        var bucket = GetBucket(volume, now);
        long previous = bucket.Bytes;
        if (!bucket.Deltas.ContainsKey(parent))
        {
            if (!paths.TryGetValue(parent.Path, out var entry))
            {
                entry = (parent.Path, 0);
                pathBytes += TextBytes(parent.Path);
            }
            paths[entry.Text] = (entry.Text, entry.References + 1);
            parent = parent with { Path = entry.Text };
        }
        bucket.Add(parent, delta);
        used += bucket.Bytes - previous;
        Trim();
    }

    private static long TextBytes(string text) => (22L + text.Length * 2L + 7) & ~7L;

    private void ReleasePath(string path)
    {
        var entry = paths[path];
        if (entry.References > 1) paths[path] = (entry.Text, entry.References - 1);
        else
        {
            paths.Remove(path);
            pathBytes -= TextBytes(path);
        }
    }

    private void Release(SpaceBucket bucket)
    {
        used -= bucket.Bytes;
        foreach (var parent in bucket.Deltas.Keys) ReleasePath(parent.Path);
        if (paths.Count * 3 < paths.EnsureCapacity(0)) paths.TrimExcess();
        if (paths.Count == 0) paths = new(StringComparer.Ordinal);
    }

    /// <summary>重扫、断流或采样失败时切断连续观察期，短暂断连也不能自动续接。</summary>
    internal void Interrupt(string volume)
    {
        lock (gate)
        {
            active.Remove(volume);
            continuation.Remove(volume);
        }
    }

    // 定期记录观测范围。没有变化的在线时段与未监控时段必须可区分。
    internal void Sample(string volume, long? freeBytes)
    {
        lock (gate)
        {
            if (limit == 0) return;
            var bucket = GetBucket(volume, clock.GetLocalNow());
            if (freeBytes is long bytes)
            {
                long previous = bucket.Bytes;
                bucket.Samples.Add(new(bucket.EndMs - 1, bytes));
                used += bucket.Bytes - previous;
            }
            Trim();
        }
    }

    private SpaceBucket GetBucket(string volume, DateTimeOffset now)
    {
        long ms = now.ToUnixTimeMilliseconds();
        var day = DateOnly.FromDateTime(now.DateTime);
        long start = ms;
        if (active.TryGetValue(volume, out var current) && ms >= current.EndMs - 1)
        {
            // 后台每五秒确认在线状态。休眠或掉线后重新开始覆盖区间。
            if (ms - current.EndMs <= 15000)
            {
                // 心跳不一定恰好落在午夜，旧桶只能覆盖到新的一天开始。
                if (current.Day != day) start = Midnight(now);
                current.EndMs = start;
                if (current.Day == day && ms - current.StartMs < settings.BucketMinutes * 60000L)
                {
                    current.EndMs++;
                    return current;
                }
            }
        }
        bool incomplete = false;
        if (continuation.Remove(volume, out var previous))
        {
            // 同批变化共用时间戳。淘汰后重建的桶可能覆盖同一毫秒，只看时间范围会漏报缺口。
            long end = previous.EndMs;
            if (previous.Evicted) incomplete = ms == end - 1;
            else if (ms - end is >= 0 and <= 15000)
            {
                start = Math.Max(end, Midnight(now));
                // 上一段已封存，补足午夜前的在线时长，不把新一天的增量算到昨天。
                if (end < start) Append(volume, day.AddDays(-1), end, start);
            }
        }
        var bucket = Append(volume, day, start, ms + 1);
        bucket.Incomplete = incomplete;
        return active[volume] = bucket;
    }

    private SpaceBucket Append(string volume, DateOnly day, long start, long end)
    {
        var bucket = new SpaceBucket(volume, day, start) { EndMs = end };
        buckets.AddLast(bucket);
        used += bucket.Bytes;
        return bucket;
    }

    private long Midnight(DateTimeOffset now) =>
        new DateTimeOffset(now.Date, clock.LocalTimeZone.GetUtcOffset(now.Date)).ToUnixTimeMilliseconds();

    private void Trim()
    {
        // 每轮按时间顺序成对合并。整轮没有收益后再淘汰，避免每次淘汰都重试其余所有候选。
        while (Used > limit && limit > 0 && buckets.Count > 1)
            if (!MergePass()) break;
        while (Used > limit && buckets.First is { } first)
        {
            var old = first.Value;
            if (active.GetValueOrDefault(old.Volume) == old)
            {
                active.Remove(old.Volume);
                if (limit > 0) continuation[old.Volume] = (old.EndMs, true);
            }
            else if (continuation.TryGetValue(old.Volume, out var last) && last.EndMs == old.EndMs)
                continuation[old.Volume] = (old.EndMs, true);
            Release(old);
            buckets.RemoveFirst();
        }
    }

    private bool MergePass()
    {
        Dictionary<string, LinkedListNode<SpaceBucket>> older = [];
        bool reduced = false;
        for (var next = buckets.First; next is not null && Used > limit; next = next.Next)
        {
            var current = next.Value;
            if (!older.TryGetValue(current.Volume, out var node) || node.Value.Day != current.Day
                || node.Value.EndMs != current.StartMs || node.Value.TryMerge(current) is not { } merged)
            {
                older[current.Volume] = next;
                continue;
            }
            var old = node.Value;
            used += merged.Bytes - current.Bytes - old.Bytes;
            foreach (var key in old.Deltas.Keys)
                if (current.Deltas.ContainsKey(key)) ReleasePath(key.Path);
            if (active.GetValueOrDefault(current.Volume) == current)
            {
                active.Remove(current.Volume);
                continuation[current.Volume] = (current.EndMs, false);
            }
            next.Value = merged;
            buckets.Remove(node);
            older.Remove(current.Volume);
            reduced = true;
        }
        return reduced;
    }

    private bool Due => clock.GetElapsedTime(lastWrite).TotalMinutes >= settings.WriteMinutes;

    /// <summary>只有周期到期和正常退出可调用实际写入。成功的块逐一移交给存档，其余仍受缓存上限约束。</summary>
    internal void Flush(bool exiting = false)
    {
        if (archive is null) return;
        lock (gate)
            if (!exiting && !Due) return;
        lock (archiveGate)
        {
            GrowthSettings options;
            SpaceBucket[] pending;
            lock (gate)
            {
                options = settings;
                if (!options.Enabled || !options.Archive || (!Due && (!exiting || failed))) return;
                if (buckets.Count == 0) return;
                foreach (var pair in active) continuation[pair.Key] = (pair.Value.EndMs, false);
                writing = pending = buckets.ToArray();
                buckets.Clear();
                active.Clear();
            }
            int committed = 0;
            string? error = null;
            try
            {
                pending = pending.OrderBy(b => b.Day).ThenBy(b => b.Volume, StringComparer.Ordinal).ThenBy(b => b.StartMs).ToArray();
                archive.Append(pending, count => committed += count);
                archive.Prune(DateOnly.FromDateTime(clock.GetLocalNow().DateTime), options);
            }
            catch (Exception e) when (SpaceHistoryArchive.IsStorageError(e)) { error = e.Message; }
            finally
            {
                lock (gate)
                {
                    for (int i = 0; i < committed; i++) Release(pending[i]);
                    if (committed < pending.Length)
                        foreach (var bucket in pending.Skip(committed).OrderByDescending(b => b.StartMs)) buckets.AddFirst(bucket);
                    lastWrite = clock.GetTimestamp();
                    failed = error is not null;
                    archiveError = error;
                    writing = [];
                    UpdateLimit();
                }
            }
        }
    }
}
