using System.Numerics;

namespace NtfsSearch.Core;

/// <summary>
/// 一层已完成的桌面匹配。位图描述原始记录，隐藏行在计数和输出时扣除。
/// 只有相同记录数组和父路径表可复用。每次请求独占新实例，发布后的匹配结果只读。
/// </summary>
internal sealed class DesktopMatches(SearchQuery query, SearchIndex index, ulong[] bits, long total,
    byte[]? lastTermDirectories)
{
    internal SearchQuery Query { get; } = query;
    internal DirectoryPaths Paths { get; } = index.Directories;
    internal ulong[] Bits { get; } = bits;
    internal long Total { get; } = total;
    internal byte[]? LastTermDirectories { get; } = lastTermDirectories;
    private readonly ulong[]? hidden = index.HiddenRows;
    private (SortField Field, bool Descending, DirectorySizeOrder? Sizes, int[] Rows)? sparse;
    private (SortField Field, bool Descending, List<int> Rows, int Next)? prefix;
    private ulong[]? spareBits;
    private byte[]? spareDirectories;

    // 由目录在确认上一轮没有其他读者后调用。只接收数组，不能连带保留旧查询和排列。
    internal void RecycleFrom(DesktopMatches previous)
    {
        spareBits = Bits == previous.Bits ? previous.spareBits : previous.Bits;
        spareDirectories = LastTermDirectories == previous.LastTermDirectories
            ? previous.spareDirectories : previous.LastTermDirectories;
    }

    // 并发查询至多一个取得空闲缓冲。取消时丢弃已取出的半成品，不影响已发布的匹配。
    internal ulong[]? TakeBits() => Interlocked.Exchange(ref spareBits, null);
    internal byte[]? TakeDirectories() => Interlocked.Exchange(ref spareDirectories, null);

    // 纯可见性更新共享文本匹配。允许旧行重新可见，不能只从上次的可见命中中扣减。
    internal DesktopMatches Reuse(SearchIndex view, CancellationToken token)
    {
        long count = Total;
        bool changed = false;
        if (view.HiddenRows != hidden)
        {
            for (int word = 0; word < Bits.Length; word++)
            {
                if ((word & 4095) == 0) token.ThrowIfCancellationRequested();
                ulong before = Bits[word] & ~(hidden?[word] ?? 0);
                ulong after = view.VisibleMatches(Bits, word);
                if (before == after) continue;
                changed = true;
                count += BitOperations.PopCount(after) - BitOperations.PopCount(before);
            }
        }
        // 同数目的删除与恢复也可能改变行序，以可见命中位是否相同为准。
        return new(Query, view, Bits, count, LastTermDirectories)
        {
            sparse = changed ? null : sparse,
            prefix = changed ? null : prefix
        };
    }

    // 大结果只记已消费的行号和下次读取位置，容量上限与直接排序相同。并发读者仍能读完旧前缀。
    internal (IReadOnlyList<int> Rows, int Next) ReadPrefix(SortField field, bool descending)
        => prefix is { } p && p.Field == field && p.Descending == descending ? (p.Rows, p.Next) : ([], 0);

    internal void RememberPrefix(SortField field, bool descending, List<int> rows, int next)
        => prefix = (field, descending, rows, next);

    // 只保留上次实际使用的一份稀疏排列。目录大小是独立发布的，更新后不能沿用旧大小顺序。
    internal int[]? FindOrder(SortField sort, bool descending, DirectorySizeOrder? sizes)
        => sparse is { } order && order.Field == sort && order.Descending == descending && order.Sizes == sizes
            ? order.Rows : null;

    internal void RememberOrder(SortField sort, bool descending, DirectorySizeOrder? sizes, int[] rows)
        => sparse = (sort, descending, sizes, rows);
}
