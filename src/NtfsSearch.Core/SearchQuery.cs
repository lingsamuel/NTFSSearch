using System.Collections.Concurrent;
using System.Text;

namespace NtfsSearch.Core;

// 保留参数异常语义，并让桌面能够按当前语言显示查询限制。
internal sealed class SearchQueryLimitException(int limit, bool countsCharacters) : ArgumentException(
    countsCharacters ? $"查询最多 {limit} 个字符。" : $"查询最多 {limit} 个条件。", "text")
{
    internal int Limit { get; } = limit;
    internal bool CountsCharacters { get; } = countsCharacters;
}

// 各卷和增量层共享同一组名称谓词。目录状态和匹配位图只属于各自的索引层。
internal sealed class SearchQuery
{
    private const int MaxQueryTerms = 64;
    private const int MaxQueryCharacters = 4096;
    private readonly bool matchPath;
    internal string[] Terms { get; }
    internal (int PrefixLength, string Name, byte[]? Ascii, bool NeedsUnicode)[] Predicates { get; }
    internal SearchFilter? Filter { get; }
    internal HashSet<string>? Extensions { get; }

    internal SearchQuery(string text, bool matchPath, SearchFilter? filter, SortField sort, int offset, int limit,
        CancellationToken token, bool allowWslPaths = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        if (!Enum.IsDefined(sort)) throw new ArgumentOutOfRangeException(nameof(sort));
        if (text.Length > MaxQueryCharacters) throw new SearchQueryLimitException(MaxQueryCharacters, countsCharacters: true);
        token.ThrowIfCancellationRequested();
        filter?.Validate();
        Filter = filter?.IsEmpty == true ? null : filter;
        this.matchPath = matchPath;
        Terms = Parse(text, allowWslPaths);
        if (Terms.Length > MaxQueryTerms) throw new SearchQueryLimitException(MaxQueryTerms, countsCharacters: false);
        Extensions = Filter?.CreateExtensionSet();
        // 后缀按集合比较，不能用调用方可修改的数组引用判断两次查询是否相同。
        if (Filter?.FileExtensions is not null) Filter = Filter with { FileExtensions = null };
        Predicates = new (int, string, byte[]?, bool)[Terms.Length];
        for (int i = 0; i < Terms.Length; i++)
        {
            int prefix = Terms[i].LastIndexOf('\\') + 1;
            string name = Terms[i][prefix..];
            var ascii = AsciiQuery.Encode(name);
            Predicates[i] = (prefix, name, ascii, ascii is null && AsciiQuery.RequiresUnicode(name));
        }
    }

    /// <summary>返回可跳过的完整条件数。负值表示不能从上次命中缩小范围。</summary>
    internal int ReusableTerms(SearchQuery previous)
    {
        if (matchPath != previous.matchPath || Filter != previous.Filter
            || (Extensions is null ? previous.Extensions is not null
                : previous.Extensions is null || !Extensions.SetEquals(previous.Extensions))
            || Terms.Length < previous.Terms.Length) return -1;

        for (int i = 0; i < previous.Terms.Length; i++)
        {
            string prior = previous.Terms[i];
            if (Terms[i] == prior) continue;
            if (i != previous.Terms.Length - 1 || !Terms[i].StartsWith(prior, StringComparison.Ordinal)) return -1;
            // 补齐代理对会改变大小写折叠的单位。仅名称模式输入首个分隔符时，条件会扩展到父路径。
            if (char.IsHighSurrogate(prior[^1]) && char.IsLowSurrogate(Terms[i][prior.Length])) return -1;
            if (!matchPath && previous.Predicates[i].PrefixLength == 0 && Predicates[i].PrefixLength != 0) return -1;
            return i;
        }
        return previous.Terms.Length;
    }

    internal byte[]?[] MatchDirectories(DirectoryPaths directories, CancellationToken token,
        int startTerm, DesktopMatches? previous, byte[]? spareDirectories)
    {
        var states = new byte[]?[Terms.Length];
        bool needsPaths = false;
        for (int i = startTerm; i < Terms.Length; i++)
        {
            // 仅名称条件不访问父目录。显式路径仍需检查完整命中或跨越目录和文件名的匹配。
            if (!matchPath && Predicates[i].PrefixLength == 0) continue;
            needsPaths = true;
            if (i == Terms.Length - 1 && spareDirectories is not null)
            {
                // 未命中的目录可跳过写入，循环使用的数组必须先恢复为未命中。
                Array.Clear(spareDirectories);
                states[i] = spareDirectories;
            }
            else states[i] = new byte[directories.Length];
        }
        if (!needsPaths) return states;
        // 只有延长同一个无分隔符的词时，旧的父路径未命中才能直接沿用。
        var prior = previous is not null && startTerm == previous.Query.Terms.Length - 1
            && Predicates[startTerm].PrefixLength == 0 ? previous.LastTermDirectories : null;
        ScanRanges(directories.Length, token, Match);
        return states;

        // 各段只写自己的槽位，并独占栈缓冲。同一路径只展开一次，供所有搜索词使用。
        void Match(int start, int end)
        {
            Span<char> scratch = stackalloc char[DirectoryPaths.ScratchLength];
            for (int d = start; d < end; d++)
            {
                if ((d & 4095) == 0) token.ThrowIfCancellationRequested();
                int first = prior is not null && prior[d] == 0 ? startTerm + 1 : startTerm;
                if (first == Terms.Length) continue;
                var path = directories.Get(d, scratch);
                for (int i = first; i < Terms.Length; i++)
                {
                    if (states[i] is not { } matches) continue;
                    int length = Predicates[i].PrefixLength;
                    // 后半段可能在文件名内。目录不含非 ASCII 字符时依然要检查跨界的路径前缀。
                    if ((!Predicates[i].NeedsUnicode || !Ascii.IsValid(path))
                        && path.Contains(Terms[i], StringComparison.OrdinalIgnoreCase)) matches[d] = 1;
                    else if (length != 0)
                        matches[d] = path.EndsWith(Terms[i].AsSpan(0, length), StringComparison.OrdinalIgnoreCase)
                            ? (byte)2 : (byte)3;
                }
            }
        }
    }

    // 目录和索引行顺序分两阶段扫描。沿用每段 512 个位图字的分区，避免多个线程写同一个字。
    internal static void ScanRanges(int count, CancellationToken token, Action<int, int> scan)
    {
        if (count < 100_000) scan(0, count);
        else Parallel.ForEach(Partitioner.Create(0, count, 512 * 64),
            new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 16) },
            range => scan(range.Item1, range.Item2));
    }

    /// <summary>按引号边界拆词。仅在调用方允许时识别词首的 WSL 盘符，避免改写普通的 Windows 路径片段。</summary>
    public static string[] Parse(string text, bool allowWslPaths = false)
    {
        var terms = new List<string>();
        var buffer = new StringBuilder();
        bool quoted = false;
        foreach (char c in text)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (!quoted && char.IsWhiteSpace(c)) AddTerm();
            else buffer.Append(c);
        }
        AddTerm();
        return terms.ToArray();

        void AddTerm()
        {
            if (buffer.Length == 0) return;
            string term = buffer.ToString();
            buffer.Clear();
            // 在统一分隔符前识别 /mnt/，保留 \mnt\ 开头的原生路径。
            const string mountRoot = "/mnt/";
            if (allowWslPaths && term.StartsWith(mountRoot, StringComparison.Ordinal)
                && term.AsSpan(mountRoot.Length) is [var drive, .. var path] && char.IsAsciiLetter(drive)
                && (path.IsEmpty || path[0] == '/'))
                term = $"{char.ToUpperInvariant(drive)}:{(path.IsEmpty ? "/" : path)}";
            terms.Add(term.Replace('/', '\\'));
        }
    }

    // 仅用于已选入结果页的路径。UTF-16 的起止位置以完整路径为基准，结束位置不包含在范围内。
    internal static int[] MatchRanges(string fullPath, int nameLength, string[] terms, bool matchPath)
    {
        if (terms.Length == 0) return [];
        ReadOnlySpan<char> path = fullPath.AsSpan();
        Span<int> ends = path.Length <= 512 ? stackalloc int[path.Length] : new int[path.Length];
        ends.Clear();
        foreach (string term in terms)
        {
            // 有路径分隔符的条件始终限定路径，即使搜索范围为「仅名称」。
            int next = matchPath || term.Contains('\\') ? 0 : path.Length - nameLength;
            while (next <= path.Length - term.Length)
            {
                int index = path[next..].IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (index < 0) break;
                int start = next + index;
                ends[start] = Math.Max(ends[start], start + term.Length);
                next = start + 1;
            }
        }

        var ranges = new List<int>();
        for (int start = 0; start < ends.Length;)
        {
            int end = ends[start];
            if (end == 0) { start++; continue; }
            for (int index = start + 1; index < end; index++) end = Math.Max(end, ends[index]);
            ranges.Add(start);
            ranges.Add(end);
            start = end;
        }
        return ranges.ToArray();
    }
}
