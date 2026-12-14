using NtfsSearch.Core;
using Xunit;

namespace NtfsSearch.Tests;

public class SearchTests
{
    [Fact]
    public void LargePathScanPreservesBoundariesAndIndependentQueries()
    {
        const int count = 131075;
        var builder = new IndexBuilder(count, false, precomputeSort: false);
        for (int i = 0; i < count; i++)
            builder.Add($@"C:\{(i % 2 == 0 ? "Test" : "测试")}\part{i}\", "report.txt");
        var index = builder.Build();
        Parallel.Invoke(
            () => Assert.Equal((count + 1) / 2, index.Search("test part report", limit: 0).TotalCount),
            () => Assert.Equal(count / 2, index.Search("测试 report", limit: 0).TotalCount),
            () =>
            {
                foreach (int i in new[] { 0, 32767, 32768, 65535, 65536, count - 1 })
                {
                    var row = Assert.Single(index.Search($@"txt part{i}\rep", matchPath: false).Rows);
                    Assert.Equal(i, row.Id);
                }
            });
    }

    [Fact]
    public void WordLimitIsIndependentOfReadyVolumes()
    {
        var catalog = new SearchCatalog();
        string query = string.Join(' ', Enumerable.Range(1, 65));
        var before = Assert.Throws<SearchQueryLimitException>(() => catalog.Search(query));
        catalog.Publish("C", new IndexBuilder().Build());
        var after = Assert.Throws<SearchQueryLimitException>(() => catalog.Search(query));
        Assert.Equal(64, before.Limit);
        Assert.Equal(before.Message, after.Message);
    }

    [Fact]
    public void NameOnlyTermsSkipDirectoryTablesAndStillHonorExplicitPaths()
    {
        var builder = new IndexBuilder(20000, false, precomputeSort: false);
        for (int i = 0; i < 20000; i++) builder.Add($@"C:\dir{i}\", "report.txt");
        var catalog = new SearchCatalog();
        catalog.Publish("C", builder.Build());
        const string query = "report txt port rep";
        catalog.Search(query, matchPath: false, limit: 0);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var result = catalog.Search(query, matchPath: false, limit: 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(20000, result.TotalCount);
        Assert.Equal(1, catalog.Search(@"txt dir123\rep", matchPath: false).TotalCount);
        Assert.Equal(0, catalog.Search("txt dir123", matchPath: false).TotalCount);
        Assert.True(allocated < 20000, $"仅名称查询分配 {allocated:N0} 字节。");
    }

    [Fact]
    public void DesktopMetadataFollowsTheSelectedPathAcrossVolumesAndRefreshes()
    {
        const ulong reference = 0xF001000000000012;
        var catalog = new SearchCatalog();
        var first = new IndexBuilder();
        first.Add(@"C:\", "shared.TXT", 7, fileReference: reference, parentReference: 5);
        first.Add(@"C:\", "shared.ab cd", 7, fileReference: reference, parentReference: 5);
        var second = new IndexBuilder();
        second.Add(@"D:\", "shared.TXT", 7, fileReference: reference, parentReference: 5);
        catalog.PublishLayers("C", [first.Build()], null, "volume-c");
        catalog.PublishLayers("D", [second.Build()], null, "volume-d");
        SearchResult Page() => catalog.SearchDesktop("", SortField.Path, false, true, 0, 10, default, includeDirectorySizes: false);
        var original = Page();
        var replacement = new IndexBuilder();
        replacement.Add(@"C:\", "shared.TXT", isDirectory: true, fileReference: 42, parentReference: 5);
        catalog.PublishLayers("C", [replacement.Build()], null, "replacement-c");
        Assert.Equal(new[] { @"C:\shared.ab cd", @"C:\shared.TXT", @"D:\shared.TXT" }, original.Rows.Select(r => r.FullPath));
        Assert.Equal(("volume-c", reference, ""), original.DesktopRows![0]);
        Assert.Equal(("volume-c", reference, ".txt"), original.DesktopRows[1]);
        Assert.Equal(("volume-d", reference, ".txt"), original.DesktopRows[2]);
        Assert.Equal(("replacement-c", 42UL, ""), Page().DesktopRows![0]);
    }

    [Fact]
    public void PathPrefixDoesNotAllocateAStringPerDirectory()
    {
        var builder = new IndexBuilder(10_000, false, precomputeSort: false);
        for (int i = 0; i < 10_000; i++) builder.Add($@"C:\dir{i}\", "report.txt");
        var index = builder.Build();
        const string query = @"dir9001\report";
        index.Search(query, limit: 0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = index.Search(query, limit: 0);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1, result.TotalCount);
        // 保留目录状态字节和少量查询工作区，避免把路径前缀复制一万遍。
        Assert.True(bytes < 100_000, $"路径查询分配了 {bytes:N0} 字节");
    }

    [Fact]
    public void UnregisteredSuffixesDoNotAccumulateDuringCollection()
    {
        var builder = new IndexBuilder(10_002, false, precomputeSort: false);
        for (int i = 0; i < 10_000; i++) builder.Add(@"C:\", $"pkg.{i:x8}");
        builder.Add(@"C:\", "readme");
        builder.Add(@"C:\", "report.TXT");
        var catalog = new SearchCatalog();
        catalog.Publish("C", builder.Build());
        string[] registered = [".txt", ".dll"];
        catalog.GetFileExtensions(default, registered);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = catalog.GetFileExtensions(default, registered);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(new[] { "", ".txt" }, result);
        Assert.True(bytes < 100_000, $"后缀汇总分配了 {bytes:N0} 字节");
    }

    private static SearchIndex Sample()
    {
        var b = new IndexBuilder();
        b.Add(@"C:\hello world\", "Report.TXT", 30, 300);
        b.Add(@"D:\work\", "hello-other-world.txt", 10, 100);
        b.Add(@"D:\work\", "hello world.txt", 20, 200);
        b.Add(@"D:\工作\", "报告 ÄÖ.txt", null, null);
        b.Add(@"D:\work\", "folder", null, 50, true);
        return b.Build();
    }

    [Fact]
    public void SpacesAreAndAndQuotedSpacesAreLiteral()
    {
        var index = Sample();
        Assert.Equal(3, index.Search("hello world").TotalCount);
        Assert.Equal(2, index.Search("\"hello world\"").TotalCount);
        Assert.Equal(2, index.Search("hello world", matchPath: false).TotalCount);
        Assert.Equal(1, index.Search("\"hello world\"", matchPath: false).TotalCount);
    }

    [Theory]
    [InlineData("work\\hello", 2)]
    [InlineData("\\工作\\报告", 1)]
    [InlineData("äö", 1)]
    [InlineData("\"hello world", 2)]
    [InlineData("no-such-name", 0)]
    public void PathsUnicodeAndIncompleteInput(string query, int count) =>
        Assert.Equal(count, Sample().Search(query).TotalCount);

    [Theory]
    [InlineData("work/hello", 2)]
    [InlineData(@"D:/work\hello", 2)]
    [InlineData("\"C:/hello world/Report.TXT\"", 1)]
    [InlineData("/工作/报告", 1)]
    public void SearchAcceptsEitherPathSeparator(string query, int count)
    {
        var index = Sample();
        foreach (bool matchPath in new[] { true, false })
        {
            var actual = index.Search(query, matchPath: matchPath);
            var expected = index.Search(query.Replace('/', '\\'), matchPath: matchPath);
            Assert.Equal(count, actual.TotalCount);
            Assert.Equal(expected.Rows, actual.Rows);
        }
    }

    [Fact]
    public void WslDriveRootsAreRecognizedOnlyAtTheBeginningOfAQueryTerm()
    {
        const string text = @"""/mnt/d/My Files"" /mnt/C C:/mnt/c/local ""/folder /mnt/c/local"" /mnt/copy \mnt\d\x";
        Assert.Equal(new[] { @"D:\My Files", @"C:\", @"C:\mnt\c\local", @"\folder \mnt\c\local", @"\mnt\copy", @"\mnt\d\x" },
            SearchQuery.Parse(text, allowWslPaths: true));
        Assert.Equal(new[] { @"\mnt\c\local" }, SearchQuery.Parse("/mnt/c/local"));
    }

    [Theory]
    [InlineData(@"C:\HELLO\hello-other-world.txt", "hello-other-world.txt", "HELLO world", true, "HELLO|hello|world")]
    [InlineData(@"C:\HELLO\hello-other-world.txt", "hello-other-world.txt", "HELLO world", false, "hello|world")]
    [InlineData(@"C:\HELLO\hello world.txt", "hello world.txt", "\"HELLO WORLD\"", true, "hello world")]
    [InlineData(@"D:\Project Files\report.txt", "report.txt", "\"D:/PROJECT FILES\\report\"", false, @"D:\Project Files\report")]
    [InlineData(@"C:\数据\ababa.txt", "ababa.txt", "aba ba", true, "ababa")]
    [InlineData(@"C:\数据\ababa.txt", "ababa.txt", "", true, "")]
    public void MatchRangesPreserveOriginalSpellingAndSearchScope(string path, string name, string query, bool matchPath, string expected)
    {
        var ranges = SearchQuery.MatchRanges(path, name.Length, SearchQuery.Parse(query), matchPath);
        Assert.Equal(expected, string.Join('|', ranges.Chunk(2).Select(range => path[range[0]..range[1]])));
    }

    [Fact]
    public void AllSortsAndPagesMatchIndependentOracle()
    {
        var index = Sample();
        foreach (var field in Enum.GetValues<SortField>())
            foreach (bool descending in new[] { false, true })
            {
                var rows = Enumerable.Range(0, index.Count).Select(index.GetRow).ToArray();
                Func<SearchRow, object?> key = field switch
                {
                    SortField.Name => r => r.Name,
                    SortField.Path => r => r.FullPath,
                    SortField.Size => r => r.Size,
                    _ => r => r.ModifiedUtcTicks
                };
                var known = rows.Where(r => key(r) is not null);
                var unknown = rows.Where(r => key(r) is null);
                var comparer = Comparer<object?>.Create((a, b) => a is string x && b is string y
                    ? StringComparer.OrdinalIgnoreCase.Compare(x, y) : Comparer<object?>.Default.Compare(a, b));
                var ordered = descending ? known.OrderByDescending(key, comparer) : known.OrderBy(key, comparer);
                var expected = ordered.Concat(unknown.OrderBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase))
                    .Select(r => r.FullPath).ToArray();
                var actual = index.Search("", field, descending, offset: 1, limit: 3);
                Assert.Equal(5, actual.TotalCount);
                Assert.Equal(expected.Skip(1).Take(3), actual.Rows.Select(r => r.FullPath));
            }
    }

    [Fact]
    public void PathOrderingUsesWholePathNotOnlyParentDirectory()
    {
        var b = new IndexBuilder();
        foreach (var (parent, name) in new[] { (@"C:\", "z"), (@"C:\a\", "file"), (@"C:\", "a.txt"), (@"C:\", "a") })
            b.Add(parent, name);
        var index = b.Build();
        Assert.Equal(new[] { @"C:\a", @"C:\a.txt", @"C:\a\file", @"C:\z" },
            index.Search("", SortField.Path).Rows.Select(r => r.FullPath));
    }

    [Fact]
    public void CancellationAndBoundsAreEnforced()
    {
        var index = Sample();
        Assert.Throws<OperationCanceledException>(() => index.Search("a", cancellationToken: new(true)));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Search("", offset: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Search("", limit: -1));
        Assert.Empty(index.Search("", offset: 100).Rows);
    }

    [Fact]
    public void FilteredLargeResultUsesGlobalSort()
    {
        var b = new IndexBuilder(30_000);
        for (int i = 0; i < 30_000; i++) b.Add(@"C:\data\", $"file{i:D6}.txt", 30_000 - i, i);
        var index = b.Build();
        var result = index.Search("txt", SortField.Size, offset: 20_000, limit: 3);
        Assert.Equal(30_000, result.TotalCount);
        Assert.Equal(new long?[] { 20_001, 20_002, 20_003 }, result.Rows.Select(r => r.Size));
    }

    [Fact]
    public void MetadataFiltersComposeWithTextAndKeepGlobalCountsAndPages()
    {
        var first = new IndexBuilder();
        first.Add(@"C:\", "report-a", 10, 200, createdUtcTicks: 100);
        first.Add(@"C:\", "report-missing-created", 20, 205);
        first.Add(@"C:\", "report-directory", modifiedUtcTicks: 200, isDirectory: true, createdUtcTicks: 100);
        var second = new IndexBuilder();
        second.Add(@"D:\", "report-b", 20, 209, createdUtcTicks: 109);
        second.Add(@"D:\", "report-modified-end", 20, 210, createdUtcTicks: 100);
        second.Add(@"D:\", "report-created-end", 20, 209, createdUtcTicks: 110);
        second.Add(@"D:\", "other", 15, 205, createdUtcTicks: 105);
        var catalog = new SearchCatalog();
        catalog.Publish("first", first.Build());
        catalog.Publish("second", second.Build());

        var filter = new SearchFilter(MinSizeBytes: 10, MaxSizeBytes: 20,
            ModifiedFromUtcTicks: 200, ModifiedBeforeUtcTicks: 210,
            CreatedFromUtcTicks: 100, CreatedBeforeUtcTicks: 110);
        var page = catalog.Search("report", SortField.Size, descending: true, offset: 1, limit: 1, filter: filter);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(@"C:\report-a", Assert.Single(page.Rows).FullPath);
        Assert.Equal(3, catalog.Search("", filter: filter, limit: 0).TotalCount);
    }

    [Fact]
    public void ExactNameFiltersBeforeCountingAndPagingAcrossVolumes()
    {
        var first = new IndexBuilder();
        first.Add(@"C:\", "myexplorer.exe", 1);
        first.Add(@"C:\", "explorer.exe.bak", 2);
        first.Add(@"C:\explorer.exe\", "other.exe", 3);
        first.Add(@"C:\Windows\", "explorer.exe", 4);
        var second = new IndexBuilder();
        second.Add(@"D:\", "EXPLORER.EXE", 5);
        second.Add(@"D:\tools\", "Explorer.exe", isDirectory: true);
        var catalog = new SearchCatalog();
        catalog.Publish("first", first.Build());
        catalog.Publish("second", second.Build());

        var filter = new SearchFilter(ExactName: "Explorer.exe");
        Assert.Equal(3, catalog.Search("", filter: filter, limit: 0).TotalCount);
        var page = catalog.Search("", SortField.Size, offset: 1, limit: 1, filter: filter with { IncludeDirectories = false });
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(@"D:\EXPLORER.EXE", Assert.Single(page.Rows).FullPath);
        Assert.Equal(@"C:\Windows\explorer.exe", Assert.Single(catalog.Search("Windows", filter: filter).Rows).FullPath);
        Assert.Equal(0, catalog.Search("Windows", filter: filter with { MinSizeBytes = 5 }).TotalCount);
        Assert.Equal("报告 ÄÖ.txt", Assert.Single(Sample().Search("", filter: new(ExactName: "报告 äö.TXT")).Rows).Name);
    }

    [Fact]
    public void FileTypesAndExtensionsComposeWithMetadataBeforePaging()
    {
        var first = new IndexBuilder();
        first.Add(@"C:\", "report.txt", 20);
        first.Add(@"C:\", "report.txt.bak", 20);
        first.Add(@"C:\", "report-folder.txt", isDirectory: true);
        var second = new IndexBuilder();
        second.Add(@"D:\", "report.TXT", 40);
        second.Add(@"D:\", "report-small.txt", 10);
        second.Add(@"D:\", "report", 30);
        var catalog = new SearchCatalog();
        catalog.Publish("first", first.Build());
        catalog.Publish("second", second.Build());

        var filter = new SearchFilter(MinSizeBytes: 20, IncludeDirectories: false, FileExtensions: [".TXT", ""]);
        var page = catalog.Search("report", SortField.Size, offset: 1, limit: 1, filter: filter);
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(@"D:\report", Assert.Single(page.Rows).FullPath);

        var folders = catalog.Search("", filter: new(IncludeFiles: false, FileExtensions: [".bak"]));
        Assert.Equal("report-folder.txt", Assert.Single(folders.Rows).Name);
        Assert.Equal(0, catalog.Search("", filter: new(IncludeFiles: false, IncludeDirectories: false)).TotalCount);
    }

    [Fact]
    public void ExtensionChoicesAreCaseInsensitiveAndRefreshWithThePublishedIndex()
    {
        var first = new IndexBuilder();
        first.Add(@"C:\", "report.TXT");
        first.Add(@"C:\", "report.", isDirectory: false);
        first.Add(@"C:\", "folder.pdf", isDirectory: true);
        var second = new IndexBuilder();
        second.Add(@"D:\", "copy.txt");
        second.Add(@"D:\", "a.tar.gz");
        var catalog = new SearchCatalog();
        catalog.Publish("first", first.Build());
        catalog.Publish("second", second.Build());

        Assert.Equal(new[] { "", ".gz", ".txt" }, catalog.GetFileExtensions(default));
        catalog.RemoveExcept(["first"]);
        Assert.Equal(new[] { "", ".txt" }, catalog.GetFileExtensions(default));
    }

    [Fact]
    public void RegisteredExtensionChoicesRequireAnIndexedFile()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "report.TXT");
        builder.Add(@"C:\", "report.007");
        builder.Add(@"C:\", "README");
        builder.Add(@"C:\", "folder.jpg", isDirectory: true);
        var catalog = new SearchCatalog();
        catalog.Publish("disk", builder.Build());

        Assert.Equal(new[] { "", ".txt" }, catalog.GetFileExtensions(default, [".tXt", ".png", ".jpg"]));
        var manual = catalog.Search("", filter: new(IncludeDirectories: false, FileExtensions: [".007"]));
        Assert.Equal("report.007", Assert.Single(manual.Rows).Name);
    }

    [Theory]
    [InlineData("DotNetty.Common, Version=0.7.0.0, Culture=neutral, PublicKeyToken=bc13ca065fa06c29", "")]
    [InlineData("Microsoft.Identity.Client.Desktop, Version=4.42.1.0, Culture=neutral, PublicKeyToken=0a613f4dd989e8ae", "")]
    [InlineData("semver@v3.1.0+incompatible", ".0+incompatible")]
    [InlineData("report.ab cd", "")]
    [InlineData("report.ab cd.json", ".json")]
    [InlineData("report copy.007", ".007")]
    [InlineData("report.foo\u00a0bar", ".foo\u00a0bar")]
    [InlineData(".gitignore", ".gitignore")]
    public void ExtensionChoicesAndMatchingFollowWindowsShell(string name, string extension)
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\", name);
        var catalog = new SearchCatalog();
        catalog.Publish("disk", builder.Build());

        Assert.Equal(extension, Assert.Single(catalog.GetFileExtensions(default)));
        var file = Assert.Single(catalog.Search("", filter: new(FileExtensions: [extension])).Rows);
        Assert.Equal(name, file.Name);
    }

    [Fact]
    public void GoChecksumLookupVersionsAreExtensionless()
    {
        const string defaultLookup = @"C:\go-codes\pkg\mod\cache\download\sumdb\sum.golang.org\lookup\github.com\blang\";
        const string customLookup = @"D:\modules\cache\download\sumdb\mirror.example\go\lookup\example.org\";
        const string ordinaryCache = @"D:\modules\cache\download\sumdb\mirror.example\tile\";
        var builder = new IndexBuilder();
        builder.Add(defaultLookup, "semver@v3.1.0+incompatible");
        builder.Add(customLookup, "sample@v1.2.3-!r!c.1");
        builder.Add(customLookup, "sample@v0.0.0-20210102030405-acde0123abcd");
        builder.Add(customLookup, "sample@v1.2.3.zip");
        builder.Add(ordinaryCache, "other@v1.0.0+incompatible");
        var catalog = new SearchCatalog();
        catalog.Publish("disk", builder.Build());

        Assert.Equal(new[] { "", ".0+incompatible", ".zip" }, catalog.GetFileExtensions(default));
        var result = catalog.Search("", filter: new(FileExtensions: [""]));
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(new[] { "sample@v0.0.0-20210102030405-acde0123abcd", "sample@v1.2.3-!r!c.1",
            "semver@v3.1.0+incompatible" }, result.Rows.Select(row => row.Name));
    }

    [Fact]
    public void ZeroByteSizeMatchesAndMissingSizeDoesNot()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "empty", 0);
        builder.Add(@"C:\", "unknown");
        builder.Add(@"C:\", "directory", isDirectory: true);
        builder.Add(@"C:\", "big", (long)int.MaxValue + 1);
        var index = builder.Build();
        Assert.Equal("empty", Assert.Single(index.Search("", filter: new(MaxSizeBytes: 0)).Rows).Name);
        Assert.Equal("big", Assert.Single(index.Search("", filter: new(MinSizeBytes: (long)int.MaxValue + 1)).Rows).Name);
    }

    [Fact]
    public void InvalidMetadataRangeIsRejectedEvenWhenNoVolumesAreReady()
    {
        var catalog = new SearchCatalog();
        Assert.Throws<ArgumentException>(() => catalog.Search("", filter: new(MinSizeBytes: 2, MaxSizeBytes: 1)));
    }

    [Fact]
    public void DirectorySpellingIsPreservedInCaseSensitiveNtfsTrees()
    {
        var b = new IndexBuilder();
        b.Add(@"C:\Case\", "a.txt"); b.Add(@"C:\case\", "b.txt");
        var index = b.Build();
        Assert.Equal(@"C:\case\b.txt", index.GetRow(1).FullPath);
    }

    [Fact]
    public void FilteredResultsAndTiesMatchIndependentPathOracle()
    {
        var random = new Random(42);
        var b = new IndexBuilder();
        for (int i = 0; i < 4000; i++)
            b.Add($"C:\\dir{random.Next(30):D2}\\child{random.Next(5)}\\", $"file{random.Next(100):D3} hello world.txt", random.Next(4), random.Next(4));
        var index = b.Build();
        var all = Enumerable.Range(0, index.Count).Select(index.GetRow).ToArray();
        foreach (string query in new[] { "dir01 file", "child2\\file0", "\"hello world\"", "missing" })
            foreach (bool descending in new[] { false, true })
            {
                var terms = query.Trim('"').Split(query.StartsWith('"') ? '\0' : ' ');
                var matches = all.Where(r => terms.All(t => r.FullPath.Contains(t, StringComparison.OrdinalIgnoreCase)));
                var expected = descending
                    ? matches.OrderByDescending(r => r.FullPath, StringComparer.OrdinalIgnoreCase).ThenByDescending(r => r.Id)
                    : matches.OrderBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Id);
                var actual = index.Search(query, SortField.Path, descending, offset: 5, limit: 31);
                Assert.Equal(matches.LongCount(), actual.TotalCount);
                Assert.Equal(expected.Skip(5).Take(31).Select(r => r.Id), actual.Rows.Select(r => r.Id));
            }
    }

    [Fact]
    public void CancellationDuringSortIsObservedWithinBoundedComparisons()
    {
        using var source = new CancellationTokenSource();
        int comparisons = 0;
        var values = Enumerable.Range(0, 100_000).Reverse().ToArray();
        Assert.Throws<OperationCanceledException>(() => SortIndex.Sort(values, (a, b) =>
        {
            if (++comparisons == 100) source.Cancel();
            return a.CompareTo(b);
        }, source.Token));
        Assert.InRange(comparisons, 100, 4096);
    }

    [Fact]
    public void ParallelSortMatchesOracleAcrossPartitionBoundaries()
    {
        var values = Enumerable.Range(0, 1_100_003).Select(i => (int)((long)i * 7919 % 1_100_003)).ToArray();
        int[] sorted = SortIndex.Sort(values, (a, b) => a.CompareTo(b), default);
        Assert.Equal(Enumerable.Range(0, values.Length), sorted);
    }

    [Fact]
    public void ParallelSortPreservesCancellationException()
    {
        using var source = new CancellationTokenSource();
        var values = Enumerable.Range(0, 1_100_003).Reverse().ToArray();
        int calls = 0;
        Assert.Throws<OperationCanceledException>(() => SortIndex.Sort(values, (a, b) =>
        {
            if (Interlocked.Increment(ref calls) == 100) source.Cancel();
            return a.CompareTo(b);
        }, source.Token));
    }

    [Fact]
    public void SharedMergeBufferCanBeReusedAcrossColumns()
    {
        var scratch = new int[1_100_100];
        for (int column = 0; column < 2; column++)
        {
            var values = Enumerable.Range(0, 1_100_003).Reverse().ToArray();
            var result = SortIndex.Sort(values, (a, b) => a.CompareTo(b), default, scratch);
            Assert.Same(values, result);
            Assert.Equal(Enumerable.Range(0, values.Length), result);
        }
    }
}
