using NtfsSearch.Core;
using Xunit;

namespace NtfsSearch.Tests;

public sealed class IncrementalSearchTests
{
    [Fact]
    public void NonAsciiTermSkipsCompactAsciiNamesButKeepsParentAndBoundaryMatches()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\docs\", "report.txt");
        builder.Add(@"C:\游戏\", "report.txt");
        builder.Add(@"C:\docs\", "游戏.txt");
        var index = builder.Build();
        var catalog = new SearchCatalog();
        catalog.Publish("C", index);
        Assert.Equal(2, Query(catalog, "游戏").TotalCount);
        var memo = index.Names.TryRentWorkspace("游戏", false)!;
        try { Assert.Equal(0, memo[index.Records[0].NameId]); }
        finally { index.Names.ReturnWorkspace(); }
        Assert.Equal(@"C:\游戏\report.txt", Assert.Single(Query(catalog, @"游戏\re").Rows).FullPath);
        Assert.Equal(@"C:\docs\游戏.txt", Assert.Single(Query(catalog, @"docs\游").Rows).FullPath);
    }

    private static SearchResult Query(SearchCatalog catalog, string text, SortField sort = SortField.Name,
        int offset = 0, bool descending = false, bool matchPath = true, SearchFilter? filter = null,
        CancellationToken token = default)
        => catalog.SearchDesktop(text, sort, descending, matchPath, offset, 7, token, includeDirectorySizes: false, filter);

    [Fact]
    public void PagesAndColumnsReuseMatchesAfterAnExternalQuery()
    {
        var builder = new IndexBuilder();
        for (int i = 0; i < 40000; i++)
            builder.Add($@"C:\path{i}\", $"item-{i}", i % 5, i % 7);
        var catalog = new SearchCatalog();
        catalog.Publish("C", builder.Build());
        var first = Query(catalog, "item");
        var expected = catalog.Search("item", SortField.Size, true, offset: 7, limit: 7);
        Assert.Equal(0, catalog.SearchHttp("absent", SortField.Path, false, true, 0, 0, default, new(), () => { }).TotalCount);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var page = Query(catalog, "item", SortField.Size, 7, true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(first.TotalCount, page.TotalCount);
        Assert.Equal(expected.Rows, page.Rows);
        Assert.True(allocated < 24000, $"换列翻页分配 {allocated:N0} 字节，不应重建四万个目录的匹配状态。");
    }

    [Fact]
    public void ChangingWordsReusesReleasedBuffersWithoutLeavingOldHits()
    {
        const int count = 32768;
        var builder = new IndexBuilder(count, false, precomputeSort: false);
        for (int i = 0; i < count; i++) builder.Add($@"C:\group{i}\", "file");
        var catalog = new SearchCatalog();
        catalog.Publish("C", builder.Build());
        long Matches(string text) => catalog.SearchDesktop(text, SortField.Name, false, true, 0, 0, default).TotalCount;
        Assert.Equal(count, Matches("group"));
        Assert.Equal(1, Matches("32767"));
        long start = GC.GetAllocatedBytesForCurrentThread();
        long hits = Matches("absent");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(0, hits);
        Assert.True(allocated < count / 2, $"第三次换词分配了 {allocated:N0} 字节。");
        Assert.Equal(1, Matches(@"group1\"));
        Assert.Equal(1, Matches(@"group1\fi"));
        Assert.Equal(0, Matches(@"group1\fin"));
        Assert.Equal(count, Matches("file"));
    }

    [Fact]
    public void ExtendingTermDoesNotCheckNamesOutsideThePreviousMatches()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "alpha");
        builder.Add(@"C:\", "amber");
        builder.Add(@"C:\", "blue");
        var index = builder.Build();
        var catalog = new SearchCatalog();
        catalog.Publish("C", index);
        Assert.Equal(2, Query(catalog, "a").TotalCount);
        Assert.Equal("alpha", Assert.Single(Query(catalog, "al").Rows).Name);
        // 名称缓存中零表示从未检查；不命中的 blue 不应进入追加词的候选集合。
        var checkedNames = index.Names.TryRentWorkspace("al", false)!;
        try { Assert.Equal(0, checkedNames[index.Records[2].NameId]); }
        finally { index.Names.ReturnWorkspace(); }
    }

    [Fact]
    public void SparseOrderIsNotReallocatedForTheNextPage()
    {
        var builder = new IndexBuilder();
        for (int i = 0; i < 12000; i++) builder.Add(@"C:\", $"log{i:D5}", 12000 - i);
        var catalog = new SearchCatalog();
        catalog.Publish("C", builder.Build());
        Query(catalog, "log", SortField.Size);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var page = Query(catalog, "log", SortField.Size, 7);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal("log11992", page.Rows[0].Name);
        Assert.True(allocated < 12000 * sizeof(int), $"第二页分配了 {allocated:N0} 字节。");
    }

    [Fact]
    public void HidingAnUnrelatedRowKeepsTheSparsePermutation()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "outside");
        for (int i = 0; i < 12000; i++) builder.Add(@"C:\", $"log{i:D5}");
        var index = builder.Build();
        var catalog = new SearchCatalog();
        catalog.Publish("C", index);
        Query(catalog, "log");
        var hidden = new ulong[(index.Count + 63) / 64];
        hidden[0] = 1;
        catalog.Publish("C", index.WithView(hidden, index.Directories, default));
        long start = GC.GetAllocatedBytesForCurrentThread();
        var page = Query(catalog, "log", offset: 7);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal("log00007", page.Rows[0].Name);
        Assert.True(allocated < 12000 * sizeof(int), $"无关更新后重排分配了 {allocated:N0} 字节。");
    }

    [Fact]
    public void BroadOrderStartFollowsDirectionAndVisibleMatches()
    {
        const int count = 40000;
        var builder = new IndexBuilder();
        for (int i = 0; i < count; i++)
            builder.Add(@"C:\", $"{(i % 2 == 0 ? "before" : "target")}{i:D5}", i, count - i);
        var index = builder.Build();
        var catalog = new SearchCatalog();
        var hidden = new ulong[(count + 63) / 64];
        hidden[0] = 0b1010;
        foreach (var view in new[] { index.WithView(hidden, index.Directories, default), index })
        {
            catalog.Publish("C", view);
            foreach (var column in Enum.GetValues<SortField>())
            foreach (bool reverse in new[] { false, true })
            foreach (int offset in new[] { 0, 7, 0 })
            {
                var expected = view.Search("target", column, reverse, offset: offset, limit: 7);
                var page = Query(catalog, "target", column, offset, reverse);
                Assert.Equal(expected.TotalCount, page.TotalCount);
                Assert.Equal(expected.Rows, page.Rows);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditedQueriesMatchFreshSearchAcrossEveryBoundary(bool precomputeSort)
    {
        var builder = new IndexBuilder(0, false, precomputeSort: precomputeSort);
        string[] parents = [@"C:\foo\", @"C:\a\b\", @"C:\My Files\", @"C:\游乐\", @"C:\Σ\"];
        string[] names = ["bar.log", "File.txt", "Café.zip", "游戏.bin", "foo", "Σςσ", "𐐀.data", "孤\ud800", "My Files"];
        for (int i = 0; i < 257; i++)
            builder.Add(parents[i % parents.Length], names[i % names.Length] + i, i, i % 5);
        var index = builder.Build();
        var catalog = new SearchCatalog();
        catalog.Publish("C", index);
        string[] edits = ["f", "fo", "foo", "foo/", @"foo\b", @"foo\ba", @"foo\bar", @"foo\bar log",
            "foo", "foo abc", "foo abcd", "foo b", "FOO", "My F", "\"My F", "\"My Files\"", "My Files",
            "游", "游戏", "游戏 b", "a", "a/", "a/b/", "a/b/f", "σ", "σς", "σςσ", "\ud801", "𐐨",
            "孤\ud800", "nonexistent", "nonexistent2", "bar", "bar", "", ".txt", ".txt 2"];
        int n = 0;
        foreach (bool matchPath in new[] { false, true })
            foreach (string text in edits)
            {
                var sort = (SortField)(n % 4);
                int offset = n % 3;
                bool descending = n++ % 2 == 0;
                var expected = index.Search(text, sort, descending, matchPath, offset, 7);
                var result = Query(catalog, text, sort, offset, descending, matchPath);
                Assert.Equal(expected.TotalCount, result.TotalCount);
                Assert.Equal(expected.Rows, result.Rows);
            }
    }

    [Fact]
    public void FiltersAndScopeArePartOfTheMatchAndMutableExtensionsAreSnapshotted()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\a\", "x.txt", 10);
        builder.Add(@"C:\b\", "a.log", 20);
        builder.Add(@"C:\b\", "aa.log", 30);
        var catalog = new SearchCatalog();
        catalog.Publish("C", builder.Build());
        string[] extensions = [".txt"];
        var filter = new SearchFilter(FileExtensions: extensions);
        Assert.Equal("x.txt", Assert.Single(Query(catalog, "", filter: filter).Rows).Name);
        extensions[0] = ".log";
        Assert.Equal(2, Query(catalog, "", filter: filter).TotalCount);
        Assert.Equal(2, Query(catalog, "a", filter: filter with { FileExtensions = [".LOG"] }).TotalCount);
        Assert.Equal("aa.log", Assert.Single(Query(catalog, "a", filter: filter with { MinSizeBytes = 25 }).Rows).Name);
        Assert.Equal(2, Query(catalog, "a", matchPath: false).TotalCount);
        Assert.Equal(3, Query(catalog, "a").TotalCount);
        Assert.Equal(2, Query(catalog, "a", matchPath: false).TotalCount);
        Assert.Equal("x.txt", Assert.Single(Query(catalog, @"a\x", matchPath: false).Rows).Name);
        Assert.Equal(0, Query(catalog, "", filter: new(IncludeFiles: false)).TotalCount);
        Assert.Equal(3, Query(catalog, "").TotalCount);
    }

    [Fact]
    public void SameRecordsRespectHiddenRowsRenamesReplacementAndNewLayers()
    {
        var builder = new IndexBuilder(0, false, precomputeSort: false);
        for (int i = 0; i < 129; i++) builder.Add(@"C:\old\", $"file-{i:D3}", i);
        var original = builder.Build();
        var catalog = new SearchCatalog();
        catalog.Publish("C", original);
        Assert.Equal(129, Query(catalog, "old").TotalCount);
        var hidden = original.WithView([1, 1, 1], original.Directories, default);
        catalog.Publish("C", hidden);
        Assert.Equal(126, Query(catalog, "old").TotalCount);
        Assert.Equal(126, Query(catalog, @"old\file").TotalCount);
        catalog.Publish("C", original);
        var restored = Query(catalog, @"old\file", SortField.Size, descending: true);
        Assert.Equal(129, restored.TotalCount);
        Assert.Equal(128, restored.Rows[0].Id);
        var moved = original.WithView(null, original.Directories.WithChanges([(0, @"C:\new\")]), default);
        catalog.Publish("C", moved);
        Assert.Equal(0, Query(catalog, @"old\file").TotalCount);
        var delta = new IndexBuilder();
        delta.Add(@"C:\old\", "file-new");
        catalog.PublishLayers("C", [moved, delta.Build()]);
        Assert.Equal("file-new", Assert.Single(Query(catalog, @"old\file").Rows).Name);
        catalog.RemoveExcept([]);
        Assert.Equal(0, Query(catalog, @"old\file").TotalCount);
        catalog.Publish("C", original);
        Assert.Equal(129, Query(catalog, @"old\file").TotalCount);
    }

    [Fact]
    public void ConcurrentAndCancelledQueriesKeepIndependentResults()
    {
        var catalog = new SearchCatalog();
        var builder = new IndexBuilder();
        for (int i = 0; i < 2000; i++) builder.Add($@"C:\{i % 23}\", $"file-{i}.txt", i);
        var index = builder.Build();
        catalog.Publish("C", index);
        string[] words = ["f", "file-1", @"1\file", "2 txt", ".t", "file-19", "not-found"];
        var oracle = words.Select(q => index.Search(q, limit: 7)).ToArray();
        Parallel.For(0, 100, i =>
        {
            int j = i % words.Length;
            if (i % 7 == 0)
                Assert.Throws<OperationCanceledException>(() => Query(catalog, words[j], token: new(true)));
            var actual = Query(catalog, words[j]);
            Assert.Equal(oracle[j].TotalCount, actual.TotalCount);
            Assert.Equal(oracle[j].Rows, actual.Rows);
        });
    }

    [Fact]
    public void UpdatingDirectoryTotalsInvalidatesOnlyTheAffectedSizeOrder()
    {
        var builder = new IndexBuilder(0, false, precomputeSort: false);
        builder.Add(@"C:\", "group-a", isDirectory: true, fileReference: 10, parentReference: 5);
        builder.Add(@"C:\", "group-b", isDirectory: true, fileReference: 20, parentReference: 5);
        builder.Add(@"C:\group-a\", "first", 10, fileReference: 15, parentReference: 10);
        builder.Add(@"C:\group-b\", "second", 20, fileReference: 25, parentReference: 20);
        var live = new LiveVolumeIndex(builder.Build(), new(1, 0));
        var catalog = new SearchCatalog();
        var aggregation = new DirectorySizeAggregation(@"C:\");
        SearchResult Run()
        {
            catalog.PublishLayers("C", live.Layers);
            var volume = catalog.FindVolume("C")!;
            Assert.True(catalog.SetDirectorySizes(volume, aggregation.Update(live.Layers, default)));
            return catalog.SearchDesktop("group-", SortField.Size, false, false, 0, 10, default);
        }

        var original = Run();
        Assert.Equal("group-a", original.Rows[0].Name);
        // 目录行可见性没有改变，文件大小更新仍会反转两个目录的大小顺序。
        Assert.True(live.Apply(new LiveTransaction(new(1, 0), new(1, 1),
            [new(15, false, [new(10, @"C:\group-a\", "first")], 35)])));
        var updated = Run();
        Assert.Equal("group-b", updated.Rows[0].Name);
        Assert.Equal(2, updated.TotalCount);
        Assert.Equal("group-a", original.Rows[0].Name);
    }

    [Fact]
    public void EqualTotalsAfterVisibilitySwapDoNotKeepTheOldRows()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "data0");
        builder.Add(@"C:\", "data1");
        var index = builder.Build();
        var catalog = new SearchCatalog();
        foreach (ulong hidden in new ulong[] { 1, 2, 1, 2 })
        {
            catalog.Publish("C", index.WithView([hidden], index.Directories, default));
            Assert.Equal(hidden == 1 ? "data1" : "data0", Assert.Single(Query(catalog, "data").Rows).Name);
        }
    }
}
