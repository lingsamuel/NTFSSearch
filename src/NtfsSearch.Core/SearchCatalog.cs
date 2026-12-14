using System.Diagnostics;

namespace NtfsSearch.Core;

public sealed class SearchCatalog
{
    private static readonly HashSet<object> NoSortOwners = [];
    private readonly object gate = new();
    private readonly Dictionary<string, PublishedSearchVolume> indexes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> generations = new(StringComparer.Ordinal);
    private PublishedSearchVolume[] published = [];
    private long version;
    // 发布后字典只读，每个请求通过局部引用读取上一轮，避免长期存活的记录数组拖住历史结果。
    private Dictionary<IndexRecord[], DesktopMatches> desktopMatches = [];
    private long desktopRevision;
    private int desktopReaders;
    private SearchSortSelection? desktopSort;
    private SearchSortSelection[]? precomputedSorts;
    private HashSet<object> sortOwners = NoSortOwners;
    public long Count => Volatile.Read(ref published).Sum(p => p.Layers.Sum(i => (long)i.VisibleCount));
    public int VolumeCount => Volatile.Read(ref published).Length;
    internal bool Contains(string key) => PublishedLayers(key) is not null;
    internal IReadOnlyList<SearchIndex>? PublishedLayers(string key) => FindVolume(key)?.Layers;
    internal IReadOnlyList<PublishedSearchVolume> PublishedVolumes => Volatile.Read(ref published);
    internal PublishedSearchVolume? FindVolume(string key) => Volatile.Read(ref published).FirstOrDefault(p => p.Id == key);
    public long Version => Interlocked.Read(ref version);
    internal bool PrecomputeSort => Volatile.Read(ref precomputedSorts) is not null;
    public event Action? Changed;

    /// <summary>按当前已发布视图汇总可见文件后缀，可按注册后缀缩小候选。调用者应在后台执行。</summary>
    internal string[] GetFileExtensions(CancellationToken token, string[]? registeredExtensions = null)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = Volatile.Read(ref published);
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lookup = extensions.GetAlternateLookup<ReadOnlySpan<char>>();
        var registered = registeredExtensions is null ? null : new HashSet<string>(registeredExtensions, StringComparer.OrdinalIgnoreCase);
        var candidates = registered?.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> scratch = stackalloc char[255];
        foreach (var volume in snapshot)
            foreach (var index in volume.Layers)
                for (int id = 0; id < index.Count; id++)
                {
                    if ((id & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (!index.IsVisible(id) || index.Records[id].IsDirectory) continue;
                    // 先用名称片段查询注册集合，避免为未注册的版本号、哈希等候选分配字符串。
                    var extension = index.FileExtension(id, scratch);
                    if (extension.IsEmpty || candidates is null || candidates.Value.Contains(extension))
                        lookup.Add(extension);
                }

        token.ThrowIfCancellationRequested();
        return extensions.Select(extension => extension.ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>即时切换当前目录的排序策略，沿用桌面当前列已经完成的排列。</summary>
    internal bool SetPrecomputeSort(bool enabled)
    {
        lock (gate)
        {
            if (enabled == (precomputedSorts is not null)) return false;
            if (enabled)
            {
                var next = Enum.GetValues<SortField>().Select(field =>
                    desktopSort is { } selected && selected.Field == field ? selected : new SearchSortSelection(field)).ToArray();
                foreach (var selection in next)
                {
                    selection.UpdateOwners(sortOwners);
                    selection.SetWarmSession(next);
                }
                Volatile.Write(ref precomputedSorts, next);
            }
            else
            {
                foreach (var selection in precomputedSorts!)
                {
                    selection.SetWarmSession(null);
                    if (selection != desktopSort) selection.UpdateOwners(NoSortOwners);
                }
                Volatile.Write(ref precomputedSorts, null);
            }
            return true;
        }
    }

    // HTTP 只使用普通行的排列。后台补建时，缺少任意卷的排列均按冷查询处理。
    internal bool SortIsPrecomputed(SortField sort)
    {
        lock (gate)
        {
            if (precomputedSorts is not { } selections) return false;
            return IsSortReady(published, selections[(int)sort]);
        }
    }

    private static bool IsSortReady(PublishedSearchVolume[] snapshot, SearchSortSelection selection)
        => snapshot.All(volume => volume.Layers.All(index => index.Count == 0 || index.PrecomputeSort
            || index.IsSortCached(selection)));

    /// <summary>由后台调用，优先补建桌面当前列。检查点必须允许取消，不能等待同列查询结束。</summary>
    internal void WarmSorts(CancellationToken token, Action<CancellationToken>? checkpoint = null)
    {
        SearchSortSelection[] selections;
        PublishedSearchVolume[] snapshot;
        SortField currentField;
        lock (gate)
        {
            if (precomputedSorts is not { } active) return;
            selections = active;
            snapshot = published;
            currentField = desktopSort?.Field ?? SortField.Name;
        }
        Action? check = checkpoint is null ? null : () => checkpoint(token);
        WarmColumn(selections[(int)currentField]);
        foreach (var selection in selections)
            if (selection.Field != currentField) WarmColumn(selection);

        void WarmColumn(SearchSortSelection selection)
        {
            foreach (var volume in snapshot)
            {
                var sizes = selection.Field == SortField.Size ? volume.DirectorySizes : null;
                for (int layer = 0; layer < volume.Layers.Count; layer++)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(selections, Volatile.Read(ref precomputedSorts))) return;
                    var index = volume.Layers[layer];
                    if (index.Count == 0 || index.PrecomputeSort || !index.IsSortAvailable(selection.Field)) continue;
                    index.WarmSort(selection, selections, token, check);
                    if (sizes is { Length: > 0 } && sizes[layer].HasKnownDirectories)
                        sizes[layer].WarmSort(selection, selections, token, check);
                }
            }
        }
    }

    public void Publish(string volumeId, SearchIndex index)
        => PublishLayers(volumeId, [index]);

    public void PublishLayers(string volumeId, IReadOnlyList<SearchIndex> layers, string? generation = null)
        => PublishLayers(volumeId, layers, generation, null);

    internal void PublishLayers(string volumeId, IReadOnlyList<SearchIndex> layers, string? generation, string? volumeName)
    {
        ArgumentNullException.ThrowIfNull(layers);
        lock (gate)
        {
            indexes[volumeId] = CreateVolumeView(volumeId, layers, volumeName);
            generations[volumeId] = generation;
            PublishSnapshot();
        }
        Changed?.Invoke();
    }

    public bool PublishLiveLayers(string volumeId, string generation, IReadOnlyList<SearchIndex> layers)
    {
        lock (gate)
        {
            if (!generations.TryGetValue(volumeId, out string? current) || current != generation) return false;
            indexes[volumeId] = CreateVolumeView(volumeId, layers, indexes[volumeId].VolumeName);
            PublishSnapshot();
        }
        Changed?.Invoke(); return true;
    }

    public void RemoveExcept(IEnumerable<string> volumeIds)
    {
        var keep = volumeIds.ToHashSet(StringComparer.Ordinal);
        bool changed = false;
        lock (gate)
        {
            foreach (string key in indexes.Keys.Where(k => !keep.Contains(k)).ToArray()) { changed |= indexes.Remove(key); generations.Remove(key); }
            if (changed) PublishSnapshot();
        }
        if (changed) Changed?.Invoke();
    }

    private void PublishSnapshot()
    {
        var snapshot = indexes.Values.OrderBy(volume => volume.Id, StringComparer.Ordinal).ToArray();
        UpdateSortOwners(snapshot);
        desktopMatches = KeepCurrentMatches(snapshot, desktopMatches);
        Volatile.Write(ref published, snapshot);
        Interlocked.Increment(ref version);
    }

    private static Dictionary<IndexRecord[], DesktopMatches> KeepCurrentMatches(PublishedSearchVolume[] snapshot,
        Dictionary<IndexRecord[], DesktopMatches> matches)
    {
        if (matches.Count == 0) return matches;
        var current = new Dictionary<IndexRecord[], DesktopMatches>(matches.Count);
        foreach (var volume in snapshot)
            foreach (var layer in volume.Layers)
                if (matches.TryGetValue(layer.Records, out var prior) && prior.Paths == layer.Directories)
                    current[layer.Records] = prior;
        return current;
    }

    private PublishedSearchVolume CreateVolumeView(string volumeId, IReadOnlyList<SearchIndex> layers, string? volumeName)
    {
        var view = new PublishedSearchVolume(volumeId, layers.ToArray()) { VolumeName = volumeName };
        if (layers.Count != 0 && indexes.TryGetValue(volumeId, out var previous) && previous.Layers.Count != 0
            && previous.Layers[0].Records == layers[0].Records)
            view.DirectorySortOwners = previous.DirectorySortOwners;
        return view;
    }

    internal bool SetDirectorySizes(PublishedSearchVolume volume, DirectorySizeOrder[]? sizes)
    {
        lock (gate)
        {
            if (indexes.GetValueOrDefault(volume.Id) != volume) return false;
            volume.DirectorySortOwners = sizes?.Where(order => !order.Index.PrecomputeSort && order.HasKnownDirectories)
                .SelectMany(order => order.SortOwners).ToArray() ?? [];
            UpdateSortOwners(published);
            volume.DirectorySizes = sizes;
            return true;
        }
    }

    private void UpdateSortOwners(PublishedSearchVolume[] snapshot)
    {
        sortOwners = [];
        foreach (var volume in snapshot)
        {
            foreach (var index in volume.Layers)
            {
                if (index.PrecomputeSort) continue;
                sortOwners.Add(index.BaselineSortSource);
                if (index.HasOrderCorrections) sortOwners.Add(index.SortSource);
            }
            sortOwners.UnionWith(volume.DirectorySortOwners);
        }
        if (precomputedSorts is { } selections)
            foreach (var selection in selections) selection.UpdateOwners(sortOwners);
        else desktopSort?.UpdateOwners(sortOwners);
    }

    public SearchResult Search(string text, SortField sort = SortField.Name, bool descending = false,
        bool matchPath = true, int offset = 0, int limit = 100, CancellationToken cancellationToken = default,
        SearchFilter? filter = null)
        => Search(text, sort, descending, matchPath, offset, limit, cancellationToken, filter, includeDirectorySizes: false, desktop: false);

    internal SearchResult SearchDesktop(string text, SortField sort, bool descending,
        bool matchPath, int offset, int limit, CancellationToken cancellationToken, bool includeDirectorySizes = true,
        SearchFilter? filter = null)
        => Search(text, sort, descending, matchPath, offset, limit, cancellationToken, filter, includeDirectorySizes, desktop: true);

    internal SearchResult SearchHttp(string text, SortField sort, bool descending, bool matchPath, int offset, int limit,
        CancellationToken cancellationToken, SearchFilter filter, Action beforeColdSort, bool allowWslPaths = false)
        => Search(text, sort, descending, matchPath, offset, limit, cancellationToken, filter,
            includeDirectorySizes: false, desktop: false, beforeColdSort, allowWslPaths);

    private SearchResult Search(string text, SortField sort, bool descending, bool matchPath, int offset, int limit,
        CancellationToken cancellationToken, SearchFilter? filter, bool includeDirectorySizes, bool desktop,
        Action? beforeColdSort = null, bool allowWslPaths = false)
    {
        var timer = Stopwatch.StartNew();
        var search = new SearchQuery(text, matchPath, filter, sort, offset, limit, cancellationToken, allowWslPaths);
        Dictionary<IndexRecord[], DesktopMatches>? previous = null;
        var cursors = new List<Cursor>();
        var queries = new List<PreparedSearch>();
        var queue = new PriorityQueue<Cursor, Priority>(Comparer<Priority>.Create((a, b) =>
        {
            int comparison = a.DirectorySizes is null && b.DirectorySizes is null
                ? SearchIndex.CompareAcross(a.Index, a.Id, b.Index, b.Id, sort, descending)
                : SearchIndex.CompareSizes(a.Index, a.Id, a.Size, b.Index, b.Id, b.Size, descending);
            return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(a.VolumeId, b.VolumeId);
        }));
        try
        {
            var (snapshot, selection, sortReady) = CaptureSearch(sort, desktop, beforeColdSort is not null && limit > 0,
                out long revision, out previous);
            // 先给已知冷查询完整预算；实际读取排列时仍检查缓存是否已被逐出。
            if (limit > 0 && !sortReady) beforeColdSort?.Invoke();
            var next = previous is null ? null : new Dictionary<IndexRecord[], DesktopMatches>(previous.Count);
            long total = 0;
            bool pending = false, failed = false;
            bool sortDirectories = includeDirectorySizes && sort == SortField.Size;
            foreach (var volume in snapshot)
            {
                var sizes = sortDirectories ? volume.DirectorySizes : null;
                for (int layer = 0; layer < volume.Layers.Count; layer++)
                {
                    // 匹配与计数绑定本次发布视图。每层只生成一份匹配位图。
                    var index = volume.Layers[layer];
                    DesktopMatches? prior = null;
                    previous?.TryGetValue(index.Records, out prior);
                    var query = index.Prepare(search, cancellationToken, desktop, prior);
                    if (query.Retained is { } retained) next![index.Records] = retained;
                    total += query.TotalCount;
                    if (query.TotalCount == 0 || limit == 0)
                    {
                        query.Dispose();
                        continue;
                    }
                    queries.Add(query);
                    if (sortDirectories && volume.SupportsDirectorySizes)
                    {
                        pending |= sizes is null;
                        failed |= sizes is { Length: 0 };
                    }
                    var order = sizes is { Length: > 0 } && sizes[layer].HasKnownDirectories ? sizes[layer] : null;
                    // 稀疏命中也要在第一次读取时排序。它不占用全列缓存，也不改变 HTTP 冷排序期限。
                    bool needsSort = !query.RequiresFullOrder
                        ? query.Retained?.FindOrder(sort, descending, order) is null
                        : selection is not null && !index.PrecomputeSort
                            && (!index.IsSortCached(selection) || order is not null && !order.IsPrecomputed(selection));
                    var cursor = new Cursor(volume, layer, query.Ids(sort, descending, cancellationToken, order, selection, beforeColdSort).GetEnumerator(),
                        sizes, order, needsSort);
                    cursors.Add(cursor);
                }
            }
            if (offset < total) InitializeCursors(cursors, queue, cancellationToken);
            var rows = new List<SearchRow>(Math.Min(limit, 1024));
            List<(string? VolumeName, ulong? FileReference, string Extension)>? desktopRows = desktop ? new(rows.Capacity) : null;
            List<DirectorySearchRow>? directoryRows = null;
            long skipped = 0;
            while (rows.Count < limit && queue.TryDequeue(out var cursor, out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (skipped++ >= offset)
                {
                    int id = cursor.Ids.Current;
                    var row = cursor.Index.GetRow(id);
                    // 仅为桌面当前页读取操作身份和后缀，均来自命中时的视图，避免刷新后错配行号。
                    if (desktopRows is not null)
                        desktopRows.Add((cursor.Volume.VolumeName, cursor.Index.FileReferences?[id],
                            row.IsDirectory ? "" : cursor.Index.FileExtension(id, row.Name.AsSpan()).ToString().ToLowerInvariant()));
                    if (includeDirectorySizes && row.IsDirectory)
                        (directoryRows ??= []).Add(new(rows.Count, cursor.Volume, cursor.Layer, id, cursor.SortSizes));
                    rows.Add(row);
                }
                if (rows.Count == limit) break;
                if (cursor.Ids.MoveNext()) queue.Enqueue(cursor, cursor.Priority);
            }
            if (next is not null) PublishMatches(snapshot, revision, next, cancellationToken);
            return new(total, rows, timer.Elapsed)
            {
                VolumesReady = snapshot.Length, DirectoryRows = directoryRows, DesktopRows = desktopRows,
                DesktopTerms = desktop ? search.Terms : [],
                DirectorySortPending = pending, DirectorySortFailed = failed
            };
        }
        finally
        {
            if (previous is not null)
                lock (gate) desktopReaders--;
            foreach (var cursor in cursors) cursor.Ids.Dispose();
            foreach (var query in queries) query.Dispose();
        }
    }

    // 排序、归并和行构造均完成后才替换最近一次结果。取消和较晚完成的旧请求都不能抢占新输入。
    private void PublishMatches(PublishedSearchVolume[] snapshot, long revision,
        Dictionary<IndexRecord[], DesktopMatches> next, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (revision != desktopRevision) return;
            if (snapshot != published) next = KeepCurrentMatches(published, next);
            if (desktopReaders == 1)
            {
                foreach (var (records, current) in next)
                    if (desktopMatches.TryGetValue(records, out var old) && old.Paths == current.Paths)
                        current.RecycleFrom(old);
            }
            desktopMatches = next;
        }
    }

    private static void InitializeCursors(List<Cursor> cursors, PriorityQueue<Cursor, Priority> queue, CancellationToken token)
    {
        List<Cursor>? pending = null;
        foreach (var cursor in cursors)
        {
            if (cursor.NeedsSort) (pending ??= []).Add(cursor);
            else if (cursor.Ids.MoveNext()) queue.Enqueue(cursor, cursor.Priority);
        }
        if (pending is null) return;
        if (pending.Count == 1) pending[0].Ready = pending[0].Ids.MoveNext();
        else
        {
            // 各层独立准备首个候选，队列仍由调用线程按原顺序归并。
            Parallel.ForEach(pending, new ParallelOptions { CancellationToken = token,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) }, cursor => cursor.Ready = cursor.Ids.MoveNext());
        }
        foreach (var cursor in pending)
            if (cursor.Ready) queue.Enqueue(cursor, cursor.Priority);
    }

    private (PublishedSearchVolume[] Snapshot, SearchSortSelection? Selection, bool SortReady) CaptureSearch(
        SortField sort, bool desktop, bool checkSortReadiness,
        out long revision, out Dictionary<IndexRecord[], DesktopMatches>? previous)
    {
        lock (gate)
        {
            // 同时捕获匹配、排列与卷视图，避免换卷时把旧请求算作新请求。
            revision = desktop ? ++desktopRevision : 0;
            previous = desktop ? desktopMatches : null;
            if (desktop) desktopReaders++;
            var snapshot = published;
            if (precomputedSorts is { } selections)
            {
                var warm = selections[(int)sort];
                if (desktop) desktopSort = warm;
                return (snapshot, warm, !checkSortReadiness || IsSortReady(snapshot, warm));
            }
            if (desktopSort is { } current && current.Field == sort) return (snapshot, current, false);
            if (!desktop && sortOwners.Count == 0) return (snapshot, null, false);
            var selection = new SearchSortSelection(sort);
            if (desktop)
            {
                desktopSort?.UpdateOwners(NoSortOwners);
                selection.UpdateOwners(sortOwners);
                desktopSort = selection;
            }
            return (snapshot, selection, false);
        }
    }

    private readonly record struct Priority(string VolumeId, SearchIndex Index, int Id, DirectorySizeOrder? DirectorySizes)
    {
        internal Int128? Size => Index.EffectiveSize(Id, DirectorySizes);
    }

    private sealed class Cursor(PublishedSearchVolume volume, int layer, IEnumerator<int> ids,
        DirectorySizeOrder[]? sortSizes, DirectorySizeOrder? directorySizes, bool needsSort)
    {
        public PublishedSearchVolume Volume { get; } = volume;
        public int Layer { get; } = layer;
        public SearchIndex Index { get; } = volume.Layers[layer];
        public IEnumerator<int> Ids { get; } = ids;
        public DirectorySizeOrder[]? SortSizes { get; } = sortSizes;
        public bool NeedsSort { get; } = needsSort;
        public bool Ready { get; set; }
        public Priority Priority => new(Volume.Id, Index, Ids.Current, directorySizes);
    }
}
