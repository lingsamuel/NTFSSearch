using System.Buffers;
using System.Diagnostics;
using System.Numerics;

namespace NtfsSearch.Core;

public sealed partial class SearchIndex
{
    internal const int DirectMatchSortLimit = 16_384;

    public SearchResult Search(string text, SortField sort = SortField.Name, bool descending = false,
        bool matchPath = true, int offset = 0, int limit = 100, CancellationToken cancellationToken = default,
        SearchFilter? filter = null)
    {
        var timer = Stopwatch.StartNew();
        var search = new SearchQuery(text, matchPath, filter, sort, offset, limit, cancellationToken);
        using var query = Prepare(search, cancellationToken);
        var rows = new List<SearchRow>(Math.Min(limit, Math.Min(Count, 1024)));
        if (query.TotalCount == Count && !HasOrderCorrections)
        {
            int end = (int)Math.Min(Count, (long)offset + limit);
            if (offset < end)
            {
                var (order, known) = ResolveSortOrder(sort, cancellationToken);
                for (int i = offset; i < end; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    rows.Add(GetRow(order[descending && i < known ? known - 1 - i : i]));
                }
            }
            return new(Count, rows, timer.Elapsed);
        }
        if (limit > 0 && offset < query.TotalCount)
        {
            long skipped = 0;
            foreach (int id in query.Ids(sort, descending, cancellationToken))
            {
                if (skipped++ < offset) continue;
                rows.Add(GetRow(id));
                if (rows.Count == limit) break;
            }
        }
        return new(query.TotalCount, rows, timer.Elapsed);
    }

    internal PreparedSearch Prepare(string text, bool matchPath, CancellationToken cancellationToken, SearchFilter? filter = null)
    {
        return Prepare(new SearchQuery(text, matchPath, filter, SortField.Name, 0, 0, cancellationToken), cancellationToken);
    }

    internal PreparedSearch Prepare(SearchQuery search, CancellationToken cancellationToken,
        bool desktop = false, DesktopMatches? previous = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var filter = search.Filter;
        var terms = search.Predicates;
        if (filter is { IncludeFiles: false, IncludeDirectories: false }) return new(this, null, 0);
        if (terms.Length == 0 && filter is null) return new(this, null, VisibleCount);
        // 调用方已按记录数组查找。还要检查完整路径表，目录移动可能保留同一批记录。
        if (previous?.Paths != Directories) previous = null;
        int startTerm = previous is null ? -1 : search.ReusableTerms(previous.Query);
        if (startTerm == terms.Length)
        {
            var current = previous!.Reuse(this, cancellationToken);
            return new(this, current.Bits, current.Total, current);
        }
        var spareBits = previous?.TakeBits();
        var spareDirectories = previous?.TakeDirectories();
        if (startTerm < 0)
        {
            previous = null;
            startTerm = 0;
        }
        var states = search.MatchDirectories(Directories, cancellationToken, startTerm, previous, spareDirectories);
        var extensions = search.Extensions;
        if (previous is not null)
        {
            // 旧位图已经验证相同的元数据条件及后缀。
            filter = null;
            extensions = null;
        }
        int words = (int)(((long)Count + 63) / 64);
        // 所有位图字都会写入，只有本次扫描完整结束才会把数组交给桌面缓存。
        var bits = desktop ? spareBits ?? new ulong[words] : ArrayPool<ulong>.Shared.Rent(Math.Max(words, 1));
        long total = 0;
        byte[]? memo = null;
        try
        {
            if (startTerm == 0 && terms.Length > 0 && terms[0].Name.Length > 0)
                memo = Names.TryRentWorkspace(terms[0].Name, terms[0].PrefixLength != 0);
            void Scan(int startRow, int endRow)
            {
                int from = startRow / 64, to = (int)(((long)endRow + 63) / 64);
                Span<char> scratch = stackalloc char[255];
                var extensionLookup = extensions?.GetAlternateLookup<ReadOnlySpan<char>>();
                long local = 0;
                for (int w = from; w < to; w++)
                {
                    if ((w & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                    int first = w * 64;
                    ulong candidates = previous?.Bits[w] ?? (ulong.MaxValue >> (64 - Math.Min(64, Count - first)));
                    if (!desktop && HiddenRows is not null) candidates &= ~HiddenRows[w];
                    ulong mask = 0;
                    while (candidates != 0)
                    {
                        int id = first + BitOperations.TrailingZeroCount(candidates);
                        candidates &= candidates - 1;
                        ref readonly var record = ref Records[id];
                        if (filter is not null && !filter.Matches(this, id, scratch)) continue;
                        bool matches = true;
                        for (int t = startTerm; t < terms.Length; t++)
                        {
                            byte state = states[t]?[record.Directory] ?? 0;
                            if (state == 1) continue;
                            if (state == 3) { matches = false; break; }
                            ref readonly var term = ref terms[t];
                            if (term.NeedsUnicode && Names.IsAscii(record.NameId)) { matches = false; break; }
                            byte cached = t == 0 && memo is not null ? memo[record.NameId] : (byte)0;
                            if (cached != 0) { if (cached == 1) { matches = false; break; } continue; }
                            bool found = Names.Matches(record.NameId, term.Name, term.Ascii, term.NeedsUnicode, state == 2, scratch);
                            if (t == 0 && memo is not null) memo[record.NameId] = found ? (byte)2 : (byte)1;
                            if (!found) { matches = false; break; }
                        }
                        if (!matches) continue;
                        // 只对其余条件已经命中的文件读取后缀，直接查询字符片段以避免分配字符串。
                        if (extensionLookup is { } lookup && !record.IsDirectory
                            && !lookup.Contains(FileExtension(id, scratch))) continue;
                        mask |= 1UL << (id - first);
                    }
                    bits[w] = mask;
                    local += BitOperations.PopCount(VisibleMatches(bits, w));
                }
                Interlocked.Add(ref total, local);
            }
            SearchQuery.ScanRanges(Count, cancellationToken, Scan);

            cancellationToken.ThrowIfCancellationRequested();
            var retained = desktop ? new DesktopMatches(search, this, bits, total, states.LastOrDefault()) : null;
            return new(this, bits, total, retained);
        }
        catch { if (!desktop) ArrayPool<ulong>.Shared.Return(bits); throw; }
        finally { if (memo is not null) Names.ReturnWorkspace(); }
    }

    // 桌面缓存包括暂时隐藏的行。所有计数和按位图取行的路径都必须应用当前视图。
    internal ulong VisibleMatches(ulong[] bits, int word) => bits[word] & ~(HiddenRows?[word] ?? 0);

    private int[] SortMatches(ulong[] bits, int total, SortField sort, bool descending, CancellationToken token,
        DirectorySizeOrder? directorySizes)
    {
        var ids = new int[total];
        int next = 0, words = (int)(((long)Count + 63) / 64);
        for (int w = 0; w < words; w++)
        {
            if ((w & 4095) == 0) token.ThrowIfCancellationRequested();
            ulong mask = VisibleMatches(bits, w);
            while (mask != 0)
            {
                ids[next++] = w * 64 + BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
            }
        }
        return SortIndex.Sort(ids, (a, b) => directorySizes is null ? CompareAcross(this, a, this, b, sort, descending)
            : CompareSizes(this, a, EffectiveSize(a, directorySizes), this, b, EffectiveSize(b, directorySizes), descending), token);
    }

    internal IEnumerable<int> EnumerateMatches(ulong[]? bits, long total, SortField sort, bool descending, CancellationToken token,
        DirectorySizeOrder? directorySizes = null, SearchSortSelection? selection = null, Action? beforeColdSort = null,
        DesktopMatches? retained = null)
    {
        if (bits is not null && total <= DirectMatchSortLimit)
        {
            var ids = retained?.FindOrder(sort, descending, directorySizes)
                ?? SortMatches(bits, (int)total, sort, descending, token, directorySizes);
            retained?.RememberOrder(sort, descending, directorySizes, ids);
            foreach (int id in ids) { token.ThrowIfCancellationRequested(); yield return id; }
            yield break;
        }
        if (!PrecomputeSort) selection ??= new(sort);
        if (directorySizes is not { HasKnownDirectories: true })
        {
            // 只有单个连续排列才对应稳定的位置。目录修正流和混合大小排序仍由原有归并处理。
            var tracking = HasOrderCorrections ? null : retained;
            var (prefix, position) = tracking?.ReadPrefix(sort, descending) ?? (Array.Empty<int>(), 0);
            for (int i = 0; i < prefix.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                yield return prefix[i];
            }
            List<int>? appended = null;
            foreach (int id in EnumerateOrdered(sort, descending, token, selection: selection,
                beforeColdSort: beforeColdSort, startPosition: position))
            {
                position++;
                if (!Matches(id)) continue;
                if (tracking is not null && (appended?.Count ?? prefix.Count) < DirectMatchSortLimit)
                {
                    // 只有确实越过已读部分时才复制，重复访问同一页无需新建行号数组。
                    appended ??= new(prefix);
                    appended.Add(id);
                    tracking.RememberPrefix(sort, descending, appended, position);
                }
                yield return id;
            }
            yield break;
        }

        // 已知目录与文件归并完才访问未知段。大量目录命中时，第一页可直接从已知值开始。
        using var regular = EnumerateOrdered(sort, descending, token, knownOnly: true, selection, beforeColdSort).Where(Matches).GetEnumerator();
        using var folders = directorySizes.Ordered(descending, token, selection).Where(Matches).GetEnumerator();
        bool hasRegular = (bits is null || HasMatchingFile()) && regular.MoveNext();
        bool hasFolder = folders.MoveNext();
        while (hasRegular || hasFolder)
        {
            if (hasFolder && (!hasRegular || CompareSizes(this, folders.Current, directorySizes.GetSize(folders.Current),
                this, regular.Current, EffectiveSize(regular.Current, null), descending) < 0))
            {
                yield return folders.Current;
                hasFolder = folders.MoveNext();
            }
            else
            {
                yield return regular.Current;
                hasRegular = regular.MoveNext();
            }
        }
        foreach (int id in EnumerateOrdered(sort, descending, token, knownOnly: false, selection, beforeColdSort))
            if (Matches(id) && (!Records[id].IsDirectory || !directorySizes.GetSize(id).HasValue)) yield return id;

        bool Matches(int id) => IsVisible(id) && (bits is null || (bits[id / 64] & (1UL << (id % 64))) != 0);

        // 目录独占的宽查询从位图确认没有文件，避免顺着文件排列遍历整卷。
        bool HasMatchingFile()
        {
            int words = (int)(((long)Count + 63) / 64);
            for (int word = 0; word < words; word++)
            {
                if ((word & 4095) == 0) token.ThrowIfCancellationRequested();
                ulong mask = VisibleMatches(bits!, word);
                while (mask != 0)
                {
                    if (HasSize(word * 64 + BitOperations.TrailingZeroCount(mask))) return true;
                    mask &= mask - 1;
                }
            }
            return false;
        }
    }
}
