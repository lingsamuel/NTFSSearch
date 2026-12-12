using System.Numerics;

namespace NtfsSearch.Core;

internal sealed partial class SpaceUsageIndex
{
    internal SpaceUsageIndex Update(IReadOnlyList<SearchIndex> indexes, CancellationToken token = default)
    {
        Checkpoint(token);
        changedDirectories?.Clear();
        if (layers.Length == 0 || indexes.Count == 0 || layers[0].Index.Records != indexes[0].Records)
            return Create(rootPath, indexes, token, includeFileRows, yieldToSearch);
        if (layers.Length == indexes.Count && layers.Select(layer => layer.Index).SequenceEqual(indexes)) return this;

        var previousLayers = layers.ToDictionary(layer => layer.Index.Records);
        var nextLayers = new Layer[indexes.Count];
        var changedFolders = new HashSet<int>();
        var fileChanges = new Dictionary<int, FileChange>();
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            if (previousLayers.Remove(index.Records, out var previous))
            {
                nextLayers[i] = previous.WithView(index);
                CompareVisibility(previous.Index, index, Collect, token);
            }
            else
            {
                nextLayers[i] = new Layer(index, includeFileRows, token);
                CollectLayer(index, add: true);
            }
        }
        foreach (var previous in previousLayers.Values) CollectLayer(previous.Index, add: false);

        var relations = new List<(int Folder, int Parent, SearchIndex? Index, int Row)>(changedFolders.Count);
        var touched = new HashSet<int>(changedFolders);
        foreach (var folder in changedFolders)
        {
            Checkpoint(token);
            var (parent, source, row) = LocateDirectory(Node(folder).Id, indexes);
            relations.Add((folder, parent, source, row));
            if (parent != 0) touched.Add(parent);
        }

        if (relations.Any(relation => relation.Parent != Node(relation.Folder).Parent
                || !(relation.Index?.NameMemory(relation.Row) ?? default).Span.SequenceEqual(FolderName(relation.Folder).Span))
            || fileChanges.Any(change => change.Key != Root && !Node(change.Key).Indexed && change.Value.Count != 0
                && (Node(change.Key).DirectFiles == 0 || Node(change.Key).DirectFiles + change.Value.Count == 0)))
            foreach (var anchor in anchors.Keys)
            {
                Checkpoint(token);
                Detach(anchor, Node(anchor).Parent);
                touched.Add(anchor);
            }

        // 先断开旧边再连新边。父子同时移动时，任意更新顺序都只会搬运一次各自的子树计数。
        foreach (var (folder, parent, _, _) in relations)
        {
            int oldParent = Node(folder).Parent;
            if (oldParent == 0 || oldParent == parent) continue;
            Detach(folder, oldParent);
            touched.Add(oldParent);
        }
        foreach (var (folder, parent, source, row) in relations)
        {
            SetFolderName(folder, source, row);
            if (parent == 0) continue;
            anchors.Remove(folder);
            if (Node(folder).Parent == 0) Attach(folder, parent);
        }
        foreach (var (folder, change) in fileChanges)
        {
            Node(folder).DirectFiles += change.Count;
            Adjust(folder, change.Usage);
            touched.Add(folder);
        }
        foreach (var folder in touched)
        {
            Checkpoint(token);
            ref var node = ref Node(folder);
            // 同批的后代可能已经沿父链回收了这个槽，不能把空闲链中的槽再回收一次。
            if (folder == Root || node.Indexed || folders.GetValueOrDefault(node.Id) != folder) continue;
            if (node.DirectFiles != 0 || node.FirstChild != 0) anchors.TryAdd(folder, null);
            else PruneAnchor(folder);
        }
        layers = nextLayers;
        AttachAnchors(token, updateUsage: true);
        return this;

        void CollectLayer(SearchIndex index, bool add)
        {
            for (int id = 0; id < index.Count; id++)
            {
                if ((id & 4095) == 0) Checkpoint(token);
                if (index.IsVisible(id)) Collect(index, id, add);
            }
        }

        void Collect(SearchIndex index, int id, bool add)
        {
            ref readonly var row = ref index.Records[id];
            if (row.IsDirectory)
            {
                ulong reference = index.FileReferences![id];
                changedDirectories?.Add(reference);
                if (!DirectoryPathResolver.IsRoot(reference)) changedFolders.Add(GetFolder(reference));
                return;
            }
            var folder = GetFolder(index.DirectoryReferences![row.Directory]);
            var size = ReadSize(index, id);
            var change = fileChanges.GetValueOrDefault(folder);
            fileChanges[folder] = add ? new(change.Count + 1, change.Usage + size) : new(change.Count - 1, change.Usage - size);
        }
    }

    private (int Parent, SearchIndex? Index, int Row) LocateDirectory(ulong reference,
        IReadOnlyList<SearchIndex> indexes)
    {
        for (int layer = indexes.Count - 1; layer >= 0; layer--)
        {
            var index = indexes[layer];
            var (start, count) = index.FindFileRange(reference);
            for (int id = start + count - 1; id >= start; id--)
            {
                ref readonly var row = ref index.Records[id];
                if (row.IsDirectory && index.IsVisible(id))
                    return (GetFolder(index.DirectoryReferences![row.Directory]), index, id);
            }
        }
        return default;
    }

    private void CompareVisibility(SearchIndex previous, SearchIndex current,
        Action<SearchIndex, int, bool> change, CancellationToken token)
    {
        if (previous.HiddenRows == current.HiddenRows) return;
        int words = (int)(((long)current.Count + 63) / 64);
        for (int i = 0; i < words; i++)
        {
            if ((i & 1023) == 0) Checkpoint(token);
            ulong oldHidden = previous.HiddenRows?[i] ?? 0;
            ulong newHidden = current.HiddenRows?[i] ?? 0;
            ulong changed = oldHidden ^ newHidden;
            while (changed != 0)
            {
                int bit = BitOperations.TrailingZeroCount(changed);
                bool isVisible = (newHidden & (1UL << bit)) == 0;
                change(isVisible ? current : previous, i * 64 + bit, isVisible);
                changed &= changed - 1;
            }
        }
    }

    private void Attach(int folder, int parent, bool updateUsage = true)
    {
        for (int ancestor = parent; ancestor != 0; ancestor = Node(ancestor).Parent)
            if (ancestor == folder) throw new InvalidDataException("空间分析的目录层级包含循环。");
        Node(folder).Parent = parent;
        AddChild(parent, folder);
        if (updateUsage) Adjust(parent, Node(folder).Usage);
    }

    private void PruneAnchor(int folder)
    {
        while (folder != 0 && folder != Root)
        {
            ref var node = ref Node(folder);
            if (node.Indexed || node.DirectFiles != 0 || node.FirstChild != 0) break;
            int parent = node.Parent;
            if (parent != 0) Detach(folder, parent);
            ReleaseFolder(folder);
            folder = parent;
        }
    }

    private void Detach(int folder, int parent)
    {
        Adjust(parent, default(Usage) - Node(folder).Usage);
        RemoveChild(parent, folder);
        Node(folder).Parent = 0;
    }

    private void Adjust(int folder, Usage delta)
    {
        if (delta == default) return;
        for (int current = folder; current != 0; current = Node(current).Parent)
        {
            Node(current).Usage += delta;
            changedDirectories?.Add(Node(current).Id);
        }
    }

    private readonly record struct FileChange(long Count, Usage Usage);
}
