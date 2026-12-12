namespace NtfsSearch.Core;

internal readonly record struct SpaceDirectory(ulong Id, string Path);

internal readonly record struct SpaceDelta(long Added, long Released, long MovedIn = 0, long MovedOut = 0)
{
    public static SpaceDelta operator +(SpaceDelta a, SpaceDelta b) =>
        new(a.Added + b.Added, a.Released + b.Released, a.MovedIn + b.MovedIn, a.MovedOut + b.MovedOut);
}

/// <summary>一次发布只比较首尾可见状态，避免把分帧、中间层合并和改名计为先删后建。</summary>
internal sealed class SpaceChangeBatch
{
    private readonly HashSet<ulong> files = [];
    private readonly Dictionary<ulong, string> moved = [];

    internal bool Incomplete { get; private set; }

    internal void Touch(ulong file) => files.Add(file);
    internal void MoveDirectory(ulong directory, string path) => moved[directory] = path;

    internal Dictionary<SpaceDirectory, SpaceDelta> Measure(IReadOnlyList<SearchIndex> before,
        IReadOnlyList<SearchIndex> after, CancellationToken token = default)
    {
        Dictionary<SpaceDirectory, SpaceDelta> changes = [];
        List<(SpaceDirectory Parent, long? Size)> oldLinks = [], newLinks = [];
        foreach (ulong reference in files)
        {
            token.ThrowIfCancellationRequested();
            ReadLinks(before, reference, oldLinks);
            ReadLinks(after, reference, newLinks);
            if (oldLinks.Exists(static link => link.Size is null) || newLinks.Exists(static link => link.Size is null))
                Incomplete = true;
            // 硬链接按路径计数，先匹配仍在同一目录的路径，再将两边的剩余链接配对为移动。
            for (int i = oldLinks.Count - 1; i >= 0; i--)
            {
                var old = oldLinks[i];
                int j = newLinks.FindIndex(item => item.Parent == old.Parent);
                if (j < 0) continue;
                Compare(old, newLinks[j]);
                oldLinks.RemoveAt(i);
                newLinks.RemoveAt(j);
            }
            int common = Math.Min(oldLinks.Count, newLinks.Count);
            for (int i = 0; i < common; i++) Compare(oldLinks[i], newLinks[i]);
            for (int i = common; i < oldLinks.Count; i++)
                Accumulate(oldLinks[i].Parent, new(0, oldLinks[i].Size ?? 0));
            for (int i = common; i < newLinks.Count; i++)
                Accumulate(newLinks[i].Parent, new(newLinks[i].Size ?? 0, 0));
        }

        // 目录搬迁不产生后代文件的 USN。沿用索引刚解析出的新路径，只在路径实际变化时汇总未单独更新的行。
        if (moved.Count != 0)
            foreach (var layer in before)
            {
                if (ReferenceEquals(layer.Directories, after.FirstOrDefault(i => i.Records == layer.Records)?.Directories)) continue;
                var totals = new long[layer.Directories.Length];
                for (int i = 0; i < totals.Length; i++)
                    if (!moved.ContainsKey(layer.DirectoryReferences![i])) totals[i] = -1;
                for (int id = 0; id < layer.Count; id++)
                {
                    if ((id & 65535) == 0) token.ThrowIfCancellationRequested();
                    ref readonly var row = ref layer.Records[id];
                    if (totals[row.Directory] < 0 || row.IsDirectory || !layer.IsVisible(id)
                        || files.Contains(layer.FileReferences![id])) continue;
                    if (layer.HasSize(id)) totals[row.Directory] += layer.Size(id);
                    else Incomplete = true;
                }
                for (int i = 0; i < totals.Length; i++)
                {
                    ulong directory = layer.DirectoryReferences![i];
                    if (totals[i] <= 0 || !moved.TryGetValue(directory, out string? path) || path == layer.Directories[i]) continue;
                    Accumulate(new(directory, layer.Directories[i]), new(0, 0, 0, totals[i]));
                    Accumulate(new(directory, path), new(0, 0, totals[i]));
                }
            }
        return changes;

        void Compare((SpaceDirectory Parent, long? Size) old, (SpaceDirectory Parent, long? Size) current)
        {
            if (old.Size is not long previous || current.Size is not long size) return;
            if (old.Parent != current.Parent)
            {
                long transfer = Math.Min(previous, size);
                Accumulate(old.Parent, new(0, 0, 0, transfer));
                Accumulate(current.Parent, new(0, 0, transfer));
            }
            if (size > previous) Accumulate(current.Parent, new(size - previous, 0));
            if (size < previous) Accumulate(old.Parent, new(0, previous - size));
        }
        void Accumulate(SpaceDirectory parent, SpaceDelta delta)
        {
            if (delta != default) changes[parent] = changes.GetValueOrDefault(parent) + delta;
        }
    }

    private static void ReadLinks(IReadOnlyList<SearchIndex> layers, ulong reference,
        List<(SpaceDirectory Parent, long? Size)> links)
    {
        links.Clear();
        foreach (var layer in layers)
        {
            var (first, count) = layer.FindFileRange(reference);
            for (int id = first; id < first + count; id++)
            {
                if (!layer.IsVisible(id) || layer.Records[id].IsDirectory) continue;
                int parent = layer.Records[id].Directory;
                links.Add((new(layer.DirectoryReferences![parent], layer.Directories[parent]),
                    layer.HasSize(id) ? layer.Size(id) : null));
            }
        }
    }
}
