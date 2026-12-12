using System.Runtime.InteropServices;

namespace NtfsSearch.Core;

internal sealed partial class SpaceUsageIndex
{
    // 0 表示没有关系，1 是卷根。只有后台汇总持有槽号，发布给查询的合计仍按索引行号保存。
    private const int Root = 1;
    private const int BlockSize = 512;
    private readonly Dictionary<ulong, int> folders = [];
    private readonly List<Folder[]> blocks = [];
    private readonly Dictionary<int, string?> anchors = [];
    private readonly Dictionary<int, ReadOnlyMemory<char>> extraNames = [];
    private int nextSlot = Root + 1;
    private int freeHead;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct Folder
    {
        internal ulong Id;
        internal int Parent, FirstChild, NextSibling, PreviousSibling;
        // 正数借用不变基线行号加一，负数为增量目录，零表示没有目录行。
        internal int NameRow;
        internal readonly bool Indexed => NameRow != 0;
        internal Usage Usage;
        internal long DirectFiles;
    }

    // 每块单独分配，增加块不会使调用方已取出的 ref 失效。
    private ref Folder Node(int slot) => ref blocks[(slot - 1) / BlockSize][(slot - 1) % BlockSize];

    private ReadOnlyMemory<char> FolderName(int slot)
    {
        int row = Node(slot).NameRow;
        return row > 0 ? layers[0].Index.NameMemory(row - 1) : extraNames.GetValueOrDefault(slot);
    }

    // 只有增量层会在同一棵树中重排或淘汰，因此只单独借用这些名称片段。
    private void SetFolderName(int slot, SearchIndex? index, int row)
    {
        if (index is not null && index.Records != layers[0].Index.Records)
        {
            Node(slot).NameRow = -1;
            extraNames[slot] = index.NameMemory(row);
        }
        else
        {
            Node(slot).NameRow = index is null ? 0 : row + 1;
            extraNames.Remove(slot);
        }
    }

    private int GetFolder(ulong reference)
    {
        if (DirectoryPathResolver.IsRoot(reference)) return Root;
        if (folders.TryGetValue(reference, out int slot)) return slot;
        if (freeHead != 0)
        {
            slot = freeHead;
            freeHead = Node(slot).NextSibling;
        }
        else
        {
            slot = nextSlot++;
            if ((slot - 1) % BlockSize == 0) blocks.Add(new Folder[BlockSize]);
        }
        Node(slot) = new() { Id = reference };
        folders.Add(reference, slot);
        return slot;
    }

    // 仅在父子和兄弟链接已断开后回收。清掉名称的借用，空闲槽串成单链表。
    private void ReleaseFolder(int slot)
    {
        anchors.Remove(slot);
        extraNames.Remove(slot);
        folders.Remove(Node(slot).Id);
        Node(slot) = new() { NextSibling = freeHead };
        freeHead = slot;
    }

    private void AddChild(int parent, int child)
    {
        ref var first = ref Node(parent).FirstChild;
        Node(child).NextSibling = first;
        if (first != 0) Node(first).PreviousSibling = child;
        first = child;
    }

    private void RemoveChild(int parent, int child)
    {
        ref var node = ref Node(child);
        if (node.PreviousSibling != 0) Node(node.PreviousSibling).NextSibling = node.NextSibling;
        else Node(parent).FirstChild = node.NextSibling;
        if (node.NextSibling != 0) Node(node.NextSibling).PreviousSibling = node.PreviousSibling;
        node.PreviousSibling = node.NextSibling = 0;
    }

    // 只有缺少自身目录行的节点才需要持有完整路径。优先从最新增量层找新锚，已有锚直接复用。
    private void ResolveAnchorPaths(CancellationToken token)
    {
        int missing = anchors.Count(pair => pair.Value is null);
        if (missing == 0) return;
        for (int i = layers.Length - 1; i >= 0; i--)
        {
            var index = layers[i].Index;
            for (int row = 0; row < index.Count; row++)
            {
                if ((row & 4095) == 0) Checkpoint(token);
                if (!index.IsVisible(row)) continue;
                int d = index.Records[row].Directory;
                if (!folders.TryGetValue(index.DirectoryReferences![d], out int slot)
                    || !anchors.TryGetValue(slot, out var path) || path is not null) continue;
                anchors[slot] = index.Directories[d];
                if (--missing == 0) return;
            }
        }
        throw new InvalidDataException("空间分析缺少父目录路径。");
    }
}
