using NtfsSearch.Core;
using Xunit;

namespace NtfsSearch.Tests;

public sealed class SpaceHistoryTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    private readonly Clock clock = new();
    private const string Volume = "C";
    private static readonly SpaceDirectory Cache = new(10, @"C:\cache\");
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = new(2026, 12, 12, 23, 50, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Seconds(int seconds) => Now = Now.AddSeconds(seconds);
        public void Advance(int minutes) => Now = Now.AddMinutes(minutes);
    }
    private long Now => clock.Now.ToUnixTimeMilliseconds();
    private static NtfsVolume[] Volumes(int count) => Enumerable.Range(0, count)
        .Select(i => new NtfsVolume(i == 0 ? Volume : i.ToString(), @"C:\", 10000, "")).ToArray();
    private SpaceHistory Start(GrowthSettings? settings = null, int volumes = 1)
    {
        var history = new SpaceHistory(directory, clock);
        history.Configure(settings ?? new(), Volumes(volumes));
        return history;
    }
    private SpaceHistoryResult Read(SpaceHistory history, string path = "", string volume = Volume) =>
        history.Query(volume, @"C:\", path, Now - 86400000L, Now + 1);
    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    [Fact]
    public void ObservedGrowthAndMovesUsePublishedFileIdentity()
    {
        var history = Start();
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "cache", isDirectory: true, fileReference: 10, parentReference: 5);
        builder.Add(@"C:\cache\", "log", 30, fileReference: 43, parentReference: 10);
        var index = new LiveVolumeIndex(builder.Build(), new(1, 0));
        void Apply(params IndexedFileState[] files)
        {
            var before = index.Layers;
            var old = index.Position!;
            index.SpaceChanges = new();
            index.Apply(new LiveTransaction(old, new(1, old.NextUsn + 1), files));
            index.CompactIfNeeded();
            history.RecordBatch(Volume, index.SpaceChanges.Measure(before, index.Layers));
        }
        Apply(new IndexedFileState(43, false, [new(10, Cache.Path, "log")], 80));
        Apply(new IndexedFileState(43, false, [new(10, Cache.Path, "renamed")], 80));
        Apply(new IndexedFileState(10, true, [new(5, @"C:\", "moved")]));
        Apply(new IndexedFileState(43, false, [new(5, @"C:\", "log")], 90));
        Apply(new IndexedFileState(43, false, []));
        var rows = Read(history).Rows;
        var cache = Assert.Single(rows, row => row.Name == "cache");
        Assert.Equal(50, cache.Added);
        Assert.Equal(80, cache.MovedOut);
        var moved = Assert.Single(rows, row => row.Name == "moved");
        Assert.Equal(80, moved.MovedIn);
        Assert.Equal(80, moved.MovedOut);
        var direct = Assert.Single(rows, row => row.Direct);
        Assert.Equal(10, direct.Added);
        Assert.Equal(90, direct.Released);
        Assert.Equal(80, direct.MovedIn);
        Assert.True(Assert.Single(Read(history, Cache.Path).Rows).Direct);
    }

    [Fact]
    public void DirectoryMovesIncludeEverySurvivingLinkAndCountConcurrentGrowthOnce()
    {
        var builder = new IndexBuilder(8, false, IndexMetadata.FileSize, precomputeSort: false);
        builder.Add(@"C:\", "cache", isDirectory: true, fileReference: 10, parentReference: 5);
        for (ulong i = 0; i < 6; i++)
            builder.Add(Cache.Path, $"f{i}", 10, fileReference: 20 + i, parentReference: 10);
        builder.Add(Cache.Path, "link", 10, fileReference: 20, parentReference: 10);
        var live = new LiveVolumeIndex(builder.Build(), new(1, 0));
        // 首次移动触发大范围排序换基线，反向移动时要按上次可见的路径结算。
        foreach (var (from, to) in new[] { (Cache.Path, @"C:\moved\"), (@"C:\moved\", Cache.Path) })
        {
            var before = live.Layers;
            var start = live.Position!;
            live.SpaceChanges = new();
            live.Apply(new LiveTransaction(start, new(1, start.NextUsn + 1),
                [new(10, true, [new(5, @"C:\", to[3..^1])]), new(21, false, [new(10, to, "f1")], 11 + start.NextUsn)]));
            var changes = live.SpaceChanges.Measure(before, live.Layers);
            long moved = 70 + start.NextUsn;
            Assert.Equal(new SpaceDelta(0, 0, 0, moved), changes[new(10, from)]);
            Assert.Equal(new SpaceDelta(1, 0, moved, 0), changes[new(10, to)]);
            Assert.False(live.SpaceChanges.Incomplete);
        }
    }

    [Fact]
    public void SettingsAndMemoryUseRealCapacityAndSharedLimit()
    {
        var settings = DesktopSettings.Load(directory);
        Assert.Equal(480, settings.Growth.WriteMinutes);
        var history = Start(settings.Growth, 10);
        Assert.Equal(500L << 20, history.Status.LimitBytes);
        var changed = settings with { Growth = settings.Growth with { PerVolumeMiB = 12, WriteMinutes = 62 } };
        changed.Save(directory);
        Assert.Equal(changed, DesktopSettings.Load(directory));
        history.Configure(changed.Growth, Volumes(10));
        Assert.Equal(120L << 20, history.Status.LimitBytes);
        history.Record(Volume, Cache, new(31, 0));
        long before = history.Status.UsedBytes;
        Assert.True(before > Cache.Path.Length * 2);
        history.Record(Volume, Cache, new(0, 31));
        Assert.Equal(before, history.Status.UsedBytes);
        history.Record(Volume, new(20, @"C:\" + new string('x', 200) + "\\"), new(7, 0));
        Assert.True(history.Status.UsedBytes >= before + 400);
        var cache = Assert.Single(Read(history).Rows, row => row.Name == "cache");
        Assert.Equal(31, cache.Added);
        Assert.Equal(31, cache.Released);
    }

    [Fact]
    public void EvictionWithinOneBatchRemainsPartialAfterSamplingAndArchiving()
    {
        var history = Start(new(LimitMiB: 1));
        long from = Now;
        var changes = Enumerable.Range(1, 20000)
            .ToDictionary(i => new SpaceDirectory((ulong)i, $@"C:\temp\{i}\"), _ => new SpaceDelta(1, 0));
        history.RecordBatch(Volume, changes);
        for (int i = 0; i < 12; i++)
        {
            clock.Seconds(5);
            history.Sample(Volume, 123);
        }
        var current = history.Query(Volume, @"C:\", "", from, Now);
        Assert.InRange(Assert.Single(current.Rows).Added, 1, changes.Count - 1);
        Assert.InRange(history.Status.UsedBytes, 1, 1 << 20);
        Assert.False(Directory.Exists(directory));
        history.Flush(exiting: true);
        var restored = Start().Query(Volume, @"C:\", "", from, Now);
        Assert.Equal(current.Rows, restored.Rows);
        Assert.True(current.Partial);
        Assert.True(restored.Partial);
    }

    [Fact]
    public void HistorySeparatesCaseSensitiveDirectoriesEvenAfterDriveLetterChange()
    {
        var history = Start();
        history.Record(Volume, new(10, @"C:\Cache\"), new(100, 0));
        history.Record(Volume, new(11, @"C:\cache\"), new(25, 0));
        history.Flush(exiting: true);
        history.Record(Volume, new(12, @"D:\Cache\sub\"), new(3, 0));
        var rows = history.Query(Volume, @"D:\", "", Now, Now + 1).Rows;
        Assert.Equal(new[] { ("Cache", 103L), ("cache", 25L) }, rows.Select(row => (row.Name, row.Added)));
        var nested = history.Query(Volume, @"D:\", @"d:\Cache\", Now, Now + 1).Rows;
        Assert.Equal(100, Assert.Single(nested, row => row.Direct).Added);
        Assert.Equal(3, Assert.Single(nested, row => row.Name == "sub").Added);
    }

    [Fact]
    public void PressureAndMidnightNeverWriteAndOldIntervalsLosePrecisionFirst()
    {
        var history = Start(new(LimitMiB: 1));
        for (int i = 0; i < 50; i++)
        {
            for (int j = 0; j < 400; j++)
                history.Record(Volume, new((ulong)j, $@"C:\cache\{j}\"), new(1, 2));
            history.Sample(Volume, 500 - i);
            history.Flush();
            for (int tick = 0; tick < 60; tick++)
            {
                clock.Seconds(5);
                history.Sample(Volume, null);
            }
        }
        Assert.False(Directory.Exists(directory));
        Assert.InRange(history.Status.UsedBytes, 1, 1 << 20);
        var result = Read(history);
        Assert.True(result.Coarse);
        Assert.Single(result.Coverage);
        Assert.Equal(20000, Assert.Single(result.Rows).Added);
        Assert.Equal(40000, result.Rows.Single().Released);
        Assert.Contains(result.Samples, sample => sample.FreeBytes == 500);
        Assert.Contains(result.Samples, sample => sample.FreeBytes == 451);
        for (int i = 0; i < 24000; i++)
            history.Record(Volume, new((ulong)i, $@"C:\temp\{i}\"), new(1, 0));
        history.Flush();
        Assert.False(Directory.Exists(directory));
        Assert.True(Read(history).Partial);
        Assert.InRange(history.Status.UsedBytes, 1, 1 << 20);
    }

    [Fact]
    public void DailyArchiveResumesWithoutDuplicatesAndTrimsOnlyOwnData()
    {
        var history = Start();
        history.Record(Volume, Cache, new(21, 0));
        history.Sample(Volume, 60);
        clock.Advance(20);
        history.Record(Volume, Cache, new(0, 13));
        history.Record("D", Cache, new(123, 0));
        clock.Advance(459);
        history.Flush();
        Assert.False(Directory.Exists(directory));
        clock.Advance(1);
        history.Flush();
        Assert.Equal(2, Directory.GetFiles(directory).Length);
        Assert.All(Directory.GetFiles(directory), path => Assert.True(NativePathExclusion.IsPortableDataName(Path.GetFileName(path))));
        Assert.Equal(0, history.Status.UsedBytes);
        history.Record(Volume, Cache, new(7, 0));
        Assert.Equal(28, Assert.Single(Read(history).Rows).Added);
        history.Flush(exiting: true);
        var restored = Start();
        var result = Read(restored);
        Assert.Equal(28, Assert.Single(result.Rows).Added);
        Assert.Equal(13, result.Rows.Single().Released);
        Assert.Equal(60, Assert.Single(result.Samples).FreeBytes);
        Assert.Equal(123, Assert.Single(Read(restored, volume: "D").Rows).Added);
        string userFile = Path.Combine(directory, "space-user.txt");
        File.WriteAllText(userFile, "保留");
        restored.Configure(new(Days: 1), Volumes(1));
        restored.Record(Volume, Cache, new(1, 0));
        restored.Flush(exiting: true);
        Assert.Equal("保留", File.ReadAllText(userFile));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
        Assert.Equal(8, Assert.Single(Read(restored).Rows).Added);
    }

    [Fact]
    public void FailureAndSleepDoNotCauseWriteBursts()
    {
        var history = Start();
        history.Record(Volume, Cache, new(11, 0));
        File.WriteAllText(directory, "occupied");
        clock.Advance(2040);
        history.Flush();
        Assert.NotNull(history.Status.ArchiveError);
        File.Delete(directory);
        clock.Advance(479);
        history.Flush();
        Assert.False(Directory.Exists(directory));
        clock.Advance(1);
        history.Flush();
        Assert.Null(history.Status.ArchiveError);
        Assert.Single(Directory.GetFiles(directory));
        history.Record(Volume, Cache, new(8, 0));
        history.Flush();
        Assert.Empty(Read(Start()).Rows);
    }

    [Fact]
    public void CoverageSurvivesScheduledHandoffButDoesNotJoinOfflineTime()
    {
        var history = Start(new(WriteMinutes: 1));
        for (int i = 0; i < 26; i++)
        {
            history.Sample(Volume, i);
            history.Flush();
            clock.Seconds(5);
        }
        Assert.Single(Read(history).Coverage);
        clock.Advance(90);
        history.Sample(Volume, 900);
        var result = Read(history);
        Assert.Equal(2, result.Coverage.Count);
        Assert.Equal(27, result.Samples.Count);
        Assert.Equal(900, result.Samples.Last().FreeBytes);
    }

    [Fact]
    public void TruncatedTailAndForeignFilesDoNotAffectCommittedIntervals()
    {
        var history = Start();
        history.Record(Volume, Cache, new(10, 0));
        history.Flush(exiting: true);
        string path = Directory.GetFiles(directory).Single();
        using (var stream = File.Open(path, FileMode.Append)) stream.Write([1, 2, 3]);
        clock.Advance(1);
        var restarted = Start();
        string userFile = Path.Combine(directory, "space-20200101.ntgrowth");
        File.WriteAllText(userFile, "用户文件");
        Assert.Equal(10, Assert.Single(Read(restarted).Rows).Added);
        restarted.Record(Volume, Cache, new(13, 0));
        restarted.Flush(exiting: true);
        Assert.Equal(23, Assert.Single(Read(Start()).Rows).Added);
        Assert.Equal("用户文件", File.ReadAllText(userFile));
    }

    [Fact]
    public void DisabledArchiveNeverWritesAndNoHistoryDoesNotCreateFiles()
    {
        var history = Start(new(Archive: false));
        history.Record(Volume, Cache, new(10, 0));
        clock.Advance(720);
        history.Flush();
        history.Flush(exiting: true);
        Assert.False(Directory.Exists(directory));
        Assert.Equal(10, Assert.Single(Read(history).Rows).Added);
        history.Configure(new(Enabled: false), Volumes(1));
        Assert.Equal(0, history.Status.UsedBytes);
        history.Record(Volume, Cache, new(10, 0));
        Assert.Empty(Read(history).Rows);
        Start().Flush(exiting: true);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task SharedCacheUnderConcurrentSearchRetainsAllDirectoriesAndOnlyAppendsOnce()
    {
        var history = Start(volumes: 9);
        var index = DemoData.Create(100000);
        var expected = index.Search("hello", limit: 0).TotalCount;
        Assert.True(expected > 0);
        long start = GC.GetTotalMemory(true);
        var capture = Task.Run(() =>
        {
            for (int v = 0; v < 9; v++)
                for (int i = 0; i < 16000; i++)
                {
                    var parent = new SpaceDirectory((ulong)i, $@"C:\cache\volume{v}\directory-{i:D6}\");
                    history.Record(v.ToString(), parent, new(i + 1, i));
                    history.Record(v.ToString(), parent, new(2, 0));
                }
        });
        var stopwatch = new System.Diagnostics.Stopwatch();
        List<double> times = [];
        do
        {
            stopwatch.Restart();
            Assert.Equal(expected, index.Search("hello", limit: 0).TotalCount);
            times.Add(stopwatch.Elapsed.TotalMilliseconds);
        } while (!capture.IsCompleted);
        await capture;
        var status = history.Status;
        long actual = GC.GetTotalMemory(true) - start;
        times.Sort();
        output.WriteLine($"cache estimate {status.UsedBytes}, managed difference {actual}, queries {times.Count}, P95 {times[(times.Count-1)*95/100]:N3} ms");
        Assert.InRange(status.UsedBytes, 1, status.LimitBytes);
        clock.Advance(480);
        stopwatch.Restart();
        history.Flush();
        stopwatch.Stop();
        Assert.Null(history.Status.ArchiveError);
        var file = new FileInfo(Assert.Single(Directory.GetFiles(directory)));
        long bytes = file.Length;
        output.WriteLine($"archive {bytes} bytes, elapsed {stopwatch.Elapsed.TotalMilliseconds:N1} ms");
        Assert.True(bytes > 0);
        history.Flush();
        file.Refresh();
        Assert.Equal(bytes, file.Length);
        var row = Assert.Single(Read(history, volume: "8").Rows);
        Assert.Equal(48000, row.Added - row.Released);
        Assert.Equal(16000, Read(history, @"C:\cache\volume8\", "8").Rows.Length);
    }

    [Fact]
    public void InterruptionsAndDriveLetterChangesPreserveOnlyObservedGrowth()
    {
        var history = Start();
        history.Record(Volume, Cache, new(13, 0));
        history.Interrupt(Volume);
        clock.Seconds(3);
        history.Record(Volume, Cache, new(4, 0));
        history.Flush(exiting: true);
        var result = Start().Query(Volume, @"D:\", "", Now - 60000, Now + 1000);
        Assert.Equal(2, result.Coverage.Count);
        var row = Assert.Single(result.Rows);
        Assert.Equal(@"D:\cache\", row.Path);
        Assert.Equal(17, row.Added);
    }

    [Fact]
    public void UnknownSizeNeverAppearsAsCompleteZeroGrowth()
    {
        var history = Start();
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "log", null, fileReference: 123, parentReference: 5);
        var live = new LiveVolumeIndex(builder.Build(), new(1, 0)) { SpaceChanges = new() };
        var before = live.Layers;
        var from = Now;
        history.Sample(Volume, 200);
        live.Apply(new LiveTransaction(new(1, 0), new(1, 1), [new(123, false, [])]));
        history.RecordBatch(Volume, live.SpaceChanges.Measure(before, live.Layers), live.SpaceChanges.Incomplete);
        clock.Seconds(5);
        history.Sample(Volume, 300);
        var result = history.Query(Volume, @"C:\", "", from, Now);
        Assert.True(result.Partial);
        Assert.Empty(result.Rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DayBoundaryBetweenSamplesMatchesArchiveOnBothSides(bool flushBeforeMidnight)
    {
        var history = Start();
        clock.Seconds(599);
        history.Record(Volume, Cache, new(15, 0));
        if (flushBeforeMidnight) history.Flush(exiting: true);
        long midnight = Now + 1000;
        clock.Seconds(5);
        history.Record(Volume, Cache, new(3, 0));
        void Check()
        {
            Assert.Single(Read(history).Coverage);
            Assert.Equal(3, Assert.Single(history.Query(Volume, @"C:\", "", midnight, Now + 1).Rows).Added);
            Assert.Equal(15, Assert.Single(history.Query(Volume, @"C:\", "", midnight - 2000, midnight).Rows).Added);
        }
        Check();
        history.Flush(exiting: true);
        Check();
    }

    [Fact]
    public void DisconnectedVolumesCountOnlyWhileHoldingUnsavedData()
    {
        var history = Start();
        history.Record(Volume, Cache, new(2, 0));
        history.Configure(new(), [new("other", @"D:\", 10000, "")]);
        Assert.Equal(128L << 20, history.Status.LimitBytes);
        history.Flush(exiting: true);
        Assert.Equal(64L << 20, history.Status.LimitBytes);
    }

    [Fact]
    public void DiskQuotaPrunesOldestDailyFiles()
    {
        var history = Start(new(DiskMiB: 1));
        var random = new Random(1);
        var buffer = new byte[64];
        for (int day = 0; day < 3; day++)
        {
            for (int i = 0; i < 5000; i++)
            {
                random.NextBytes(buffer);
                history.Record(Volume, new SpaceDirectory((ulong)i, $@"C:\{day}\{Convert.ToHexString(buffer)}\"), new(1, 0));
            }
            history.Flush(exiting: true);
            Assert.Null(history.Status.ArchiveError);
            if (day < 2) clock.Advance(1440);
        }
        var files = Directory.GetFiles(directory);
        Assert.InRange(files.Length, 1, 2);
        Assert.InRange(files.Sum(f => new FileInfo(f).Length), 1, 1L << 20);
        var result = history.Query(Volume, @"C:\", "", Now - 4L * 86400000, Now + 1);
        Assert.Contains(result.Rows, row => row.Name == "2" && row.Added == 5000);
        Assert.DoesNotContain(result.Rows, row => row.Name == "0");
    }

    [Fact]
    public void ReducingBudgetDoesNotRebuildAllRemainingPairsForEveryEviction()
    {
        long Shrink(int periods)
        {
            var history = Start(new(BucketMinutes: 1));
            for (int period = 0; period < periods; period++)
            {
                for (int i = 0; i < 10000; i++)
                {
                    ulong id = (ulong)(period * 10000 + i);
                    history.Record(Volume, new(id, $@"C:\data\{id}\"), new(1, 0));
                }
                for (int i = 0; i < 12; i++)
                {
                    clock.Seconds(5);
                    history.Sample(Volume, null);
                }
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            history.Configure(new(LimitMiB: 1), Volumes(1));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.InRange(history.Status.UsedBytes, 0, 1 << 20);
            Assert.False(Directory.Exists(directory));
            return allocated;
        }

        // 比较同日、相邻且目录完全不重合的时段，防止每淘汰一段就重建所有候选字典。
        clock.Advance(20);
        long four = Shrink(4), eight = Shrink(8);
        output.WriteLine($"trim allocation for 4/8 periods: {four}/{eight}");
        Assert.True(eight < four * 3);
    }
}
