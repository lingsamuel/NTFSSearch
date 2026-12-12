namespace NtfsSearch.Core;

public sealed partial class LiveVolumeIndex
{
    private static readonly Comparer<ulong> ReferenceOrder = Comparer<ulong>.Create(SearchIndex.CompareReference);

    // 跨层可能有相同身份和不同拼写。仅在身份相同时查原文，避免合并或退出时常驻全卷解码文本。
    private readonly record struct MergeDirectory(ulong Reference, DirectoryPaths Paths, int Slot)
    {
        public bool Equals(MergeDirectory other) => Reference == other.Reference
            && Paths.TextEquals(Slot, other.Paths, other.Slot);
        public override int GetHashCode() => Reference.GetHashCode();
    }

    private static SearchIndex Merge(IReadOnlyList<SearchIndex> indexes, CancellationToken token)
    {
        var builder = new IndexBuilder(indexes.Sum(index => index.VisibleCount), fixedSize: true, indexes[0].Metadata, indexes[0].PrecomputeSort);
        var scratch = new char[255];
        MergeRows(indexes, token, (index, id, directory, first) =>
        {
            ref readonly var row = ref index.Records[id];
            if (first) builder.AddDirectory(index.Directories[row.Directory], index.DirectoryReferences![row.Directory]);
            builder.AddRecord(directory, index.Name(id, scratch), index.HasSize(id) ? index.Size(id) : null,
                index.HasModified(id) ? index.Modified(id) : null, row.IsDirectory, index.FileReferences![id], index.CreatedUtcTicks(id));
        });
        return builder.Build(token);
    }

    /// <summary>内存合并和快照写出共用可见行顺序。按完整 FRN 归并，目录按身份和路径首次出现的顺序编号。</summary>
    internal static void MergeRows(IReadOnlyList<SearchIndex> layers, CancellationToken token,
        Action<SearchIndex, int, int, bool> visit)
    {
        var directories = new Dictionary<MergeDirectory, int>();
        var directoryIds = layers.Select(layer => new int[layer.Directories.Length]).ToArray();
        var queue = new PriorityQueue<(int Layer, int Row), ulong>(layers.Count, ReferenceOrder);
        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            int first = NextVisible(layer, 0, token);
            if (first < layer.Count) queue.Enqueue((i, first), layer.FileReferences![first]);
        }

        // 连续有序的一段只出队一次。走到下一层的最小 FRN 时再把本层剩余部分交还队列。
        while (queue.TryDequeue(out var next, out _))
        {
            var layer = layers[next.Layer];
            var mapped = directoryIds[next.Layer];
            bool hasNext = queue.TryPeek(out _, out ulong boundary);
            int row = next.Row;
            do
            {
                int slot = layer.Records[row].Directory;
                int cached = mapped[slot];
                bool first = false;
                if (cached == 0)
                {
                    var key = new MergeDirectory(layer.DirectoryReferences![slot], layer.Directories, slot);
                    int id = directories.Count;
                    first = directories.TryAdd(key, id);
                    if (!first) id = directories[key];
                    mapped[slot] = cached = id + 1;
                }
                visit(layer, row, cached - 1, first);
                row = NextVisible(layer, row + 1, token);
            } while (row < layer.Count && (!hasNext || SearchIndex.CompareReference(layer.FileReferences![row], boundary) <= 0));
            if (row < layer.Count) queue.Enqueue((next.Layer, row), layer.FileReferences![row]);
        }
    }

    private static int NextVisible(SearchIndex layer, int row, CancellationToken token)
    {
        for (; row < layer.Count; row++)
        {
            if ((row & 16383) == 0) token.ThrowIfCancellationRequested();
            if (layer.IsVisible(row)) break;
        }
        return row;
    }
}
