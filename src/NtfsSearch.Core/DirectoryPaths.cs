using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace NtfsSearch.Core;

/// <summary>按原目录槽访问冻结的完整父路径。块内保留原始大小写，视图之间只复制发生修改的覆盖表。</summary>
internal sealed class DirectoryPaths : IReadOnlyList<string>
{
    // 仅压缩能在固定栈缓冲中展开的路径。长路径、非 ASCII 和孤立代理项直接借用 UTF-16。
    internal const int ScratchLength = 256;
    private const int BlockSize = 256;
    private readonly Block[] blocks;
    internal int Length { get; }
    int IReadOnlyCollection<string>.Count => Length;

    private DirectoryPaths(Block[] blocks, int length) => (this.blocks, Length) = (blocks, length);

    // 文本只在调用者需要持有它时物化。扫描、比较和写出使用 Get。
    public string this[int slot] => blocks[slot / BlockSize].Changes?[slot % BlockSize]
        ?? Get(slot, stackalloc char[ScratchLength]).ToString();
    public IEnumerator<string> GetEnumerator()
    {
        for (int i = 0; i < Length; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>返回值可能借用 scratch，下一次解码前必须消费完。每个并存的路径各用一份缓冲。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<char> Get(int slot, Span<char> scratch)
    {
        ref readonly var block = ref blocks[slot / BlockSize];
        int local = slot % BlockSize;
        if (block.Changes is { } changes && changes[local] is { } path) return path;
        return block.Read(local, scratch);
    }

    internal long StorageBytes => (long)blocks.Length * Unsafe.SizeOf<Block>() + blocks.Sum(b => b.StorageBytes);

    internal bool SharesSlot(DirectoryPaths other, int slot)
    {
        ref readonly var a = ref blocks[slot / BlockSize];
        ref readonly var b = ref other.blocks[slot / BlockSize];
        return a.Entries == b.Entries && (a.Changes == b.Changes
            || ReferenceEquals(a.Changes?[slot % BlockSize], b.Changes?[slot % BlockSize]));
    }

    internal bool SamePath(DirectoryPaths other, int slot)
        => this == other || SharesSlot(other, slot) || TextEquals(slot, other, slot);

    internal bool TextEquals(int slot, DirectoryPaths other, int otherSlot)
        => Get(slot, stackalloc char[ScratchLength]).SequenceEqual(other.Get(otherSlot, stackalloc char[ScratchLength]));

    /// <summary>按目录槽提交已解析的差异。覆盖只指向最新文本，不保留历史视图链。</summary>
    internal DirectoryPaths WithChanges(List<(int Slot, string Path)> changes)
    {
        if (changes.Count == 0) return this;
        var next = (Block[])blocks.Clone();
        Span<char> scratch = stackalloc char[ScratchLength];
        foreach (var (slot, path) in changes)
        {
            int page = slot / BlockSize, local = slot % BlockSize;
            ref var block = ref next[page];
            if (block.Changes == blocks[page].Changes)
                block.Changes = block.Changes is null ? new string?[block.Entries.Length] : (string?[])block.Changes.Clone();
            block.Changes![local] = block.Read(local, scratch).SequenceEqual(path) ? null : path;
        }
        return new(next, Length);
    }

    // 每个块按实际文本长度分配。负偏移为 UTF-16 的按位取反值，两种编码都以字符数保存长度。
    private struct Block
    {
        internal readonly (int Offset, int Length)[] Entries;
        private readonly byte[] ascii;
        private readonly char[] utf16;
        internal string?[]? Changes;

        internal Block(ReadOnlySpan<string> paths)
        {
            Entries = new (int, int)[paths.Length];
            int bytes = 0, chars = 0;
            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                bool compact = path.Length <= ScratchLength && Ascii.IsValid(path);
                Entries[i] = (compact ? bytes : ~chars, path.Length);
                if (compact) bytes += path.Length;
                else chars = checked(chars + path.Length);
            }
            ascii = bytes == 0 ? [] : IndexArrays.Persistent<byte>(bytes);
            utf16 = chars == 0 ? [] : IndexArrays.Persistent<char>(chars);
            for (int i = 0; i < paths.Length; i++)
            {
                int start = Entries[i].Offset;
                if (start < 0) paths[i].CopyTo(utf16.AsSpan(~start));
                else Ascii.FromUtf16(paths[i], ascii.AsSpan(start), out _);
            }
        }

        internal readonly long StorageBytes => (long)Entries.Length * Unsafe.SizeOf<(int, int)>()
            + ascii.Length + (long)utf16.Length * sizeof(char)
            + (Changes?.Sum(s => s is null ? IntPtr.Size : 32L + 2L * s.Length) ?? 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ReadOnlySpan<char> Read(int local, Span<char> scratch)
        {
            var (start, length) = Entries[local];
            if (start < 0) return utf16.AsSpan(~start, length);
            var result = scratch[..length];
            Ascii.ToUtf16(ascii.AsSpan(start, length), result, out _);
            return result;
        }
    }

    // 边读边封块，避免加载快照时同时保留全卷字符串和压缩后的文本。
    internal sealed class Builder
    {
        private readonly List<Block> blocks = [];
        private readonly List<string> pending = [];
        internal int Count { get; private set; }

        internal void Add(string path)
        {
            pending.Add(path);
            Count++;
            if (pending.Count == BlockSize) Flush();
        }

        private void Flush()
        {
            blocks.Add(new(CollectionsMarshal.AsSpan(pending)));
            pending.Clear();
        }

        internal DirectoryPaths Build()
        {
            if (pending.Count > 0) Flush();
            return new(blocks.ToArray(), Count);
        }
    }
}
