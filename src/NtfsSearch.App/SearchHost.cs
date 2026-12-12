using System.Diagnostics;
using NtfsSearch.Core;

namespace NtfsSearch.App;

internal sealed record ApiVolumeStatus(string Root, string Message, bool HasError, bool IsReady);
internal sealed record ApiIndexStatus(long Indexed, int VolumesReady, ApiVolumeStatus[] Volumes);

internal sealed class SearchHost
{
    private readonly SearchCatalog catalog = new();
    internal SortPrecomputeWorker SortPrecompute { get; }
    private readonly AutomaticVolumeLoader? demo;
    private readonly string cacheDirectory;
    private readonly string snapshotPath;
    private readonly bool saveDemoSnapshot;
    private volatile MemoryVolumeBackend? windowsBackend;

    internal SpaceHistory? History { get; set; }

    internal NtfsVolume[] MonitoredVolumes() => windowsBackend?.MonitoredVolumes()
        ?? CaptureAnalysisVolumes().Select(item => item.Volume).ToArray();

    internal SearchCatalog Catalog => catalog;
    internal IndexMetadata Metadata { get; private set; } = IndexMetadata.All;
    internal CollectorMetrics? Metrics => windowsBackend?.Metrics;
    internal event Action? StatusChanged;
    internal event Action<DesktopText, bool>? Progress;
    internal event Action<SpaceActivityObservation, IReadOnlyCollection<ulong>>? FileActivity;

    internal IReadOnlyList<VolumeStatus> ReadDesktopStatuses(DesktopLocale locale)
    {
        if (windowsBackend is { } backend) return backend.ReadStatuses().Select(status => status.Render(locale)).ToArray();
        return demo?.Statuses.Select(status => status.HasError ? status : status with
        {
            Message = locale.Text(DemoStatusText(status))
        }).ToArray() ?? [];
    }

    internal (DesktopText? Text, string? Diagnostic) ReadDesktopVolumeStatus(string root)
    {
        if (windowsBackend is { } backend)
            return (backend.ReadStatuses().FirstOrDefault(status => SameRoot(status.Root))?.Text, null);
        var demoStatus = demo?.Statuses.FirstOrDefault(status => SameRoot(status.Root));
        return demoStatus switch
        {
            null => default,
            { HasError: true } => (null, demoStatus.Message),
            _ => (DemoStatusText(demoStatus), null)
        };

        bool SameRoot(string candidate) => string.Equals(root, candidate, StringComparison.OrdinalIgnoreCase);
    }

    private static DesktopText DemoStatusText(VolumeStatus status) => status.LoadedCount is long count
        ? new("backend.index.demoLoaded", ("count", count)) : new("backend.index.demoDiscovered");

    private IEnumerable<string> ReadVolumeRoots() => windowsBackend?.ReadStatuses().Select(status => status.Root)
        ?? demo?.Statuses.Select(status => status.Root) ?? [];

    /// <summary>读取已发布卷的覆盖范围及当前采集状态，供本机查询客户端使用。</summary>
    internal ApiIndexStatus ReadApiStatus()
    {
        var volumes = windowsBackend?.CaptureSearchStatus();
        if (volumes is null)
        {
            var counts = CaptureAnalysisVolumes().ToDictionary(view => view.Volume.Root,
                view => view.Layers.Sum(layer => (long)layer.VisibleCount), StringComparer.OrdinalIgnoreCase);
            volumes = (demo?.Statuses ?? []).Select(status => (status,
                counts.TryGetValue(status.Root, out long count) ? (long?)count : null)).ToArray();
        }
        return new(volumes.Sum(volume => volume.Indexed.GetValueOrDefault()),
            volumes.Count(volume => volume.Indexed.HasValue),
            volumes.Select(volume => new ApiVolumeStatus(volume.Status.Root, volume.Status.Message,
                volume.Status.HasError, volume.Indexed.HasValue)).ToArray());
    }

    internal void ObserveAnalysisVolume(SpaceActivityObservation? observation)
    {
        if (windowsBackend is { } backend) backend.AnalysisObservation = observation;
    }

    internal SearchHost(int? demoCount = null, string? cacheDirectory = null)
    {
        SortPrecompute = new(catalog);
        catalog.Changed += SortPrecompute.Notify;
        SortPrecompute.SetEnabled(true);
        this.cacheDirectory = cacheDirectory ?? PortableDataDirectory.Resolve();
        snapshotPath = Path.Combine(this.cacheDirectory, ExitSnapshotStore.FileName);
        if (demoCount is int count)
        {
            // 只有隔离的演示数据目录可用于验证快照保存，普通演示不写入程序目录。
            saveDemoSnapshot = cacheDirectory is not null;
            demo = new(new SmokeBackend(count, this), catalog);
            demo.StatusChanged += () => StatusChanged?.Invoke();
        }
    }

    internal void ConfigureIndex(IndexMetadata metadata, bool precomputeSort)
    {
        Metadata = metadata;
        SortPrecompute.SetEnabled(precomputeSort);
    }

    internal async Task RunAutomaticAsync(CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task precompute = SortPrecompute.RunAsync(lifetime.Token);
        try { await CollectAsync(lifetime.Token); }
        finally
        {
            await lifetime.CancelAsync();
            await precompute;
        }
    }

    private async Task CollectAsync(CancellationToken token)
    {
        if (demo is not null)
        {
            await demo.RunAsync(token);
            return;
        }

        var backend = new MemoryVolumeBackend(catalog, ReadStartup, cacheDirectory, Metadata, History);
        backend.StatusChanged += () => StatusChanged?.Invoke();
        backend.Progress += (message, failure) => Progress?.Invoke(message, failure);
        backend.FileActivity += (key, parents) => FileActivity?.Invoke(key, parents);
        windowsBackend = backend;
        await backend.RunAsync(token);
    }

    private IEnumerable<ExitSnapshotVolume> ReadStartup(CancellationToken token, Action<NtfsVolume, bool, int> progress,
        Action<NtfsVolume, IndexMetadata> missingMetadata)
    {
        if (!File.Exists(snapshotPath)) yield break;
        Progress?.Invoke(new("backend.index.restoringFromExit"), false);
        int parallelism = IndexingConcurrencyPolicy.Create(Environment.ProcessorCount,
            VolumeResources.AvailableMemoryBytes()).CacheLoadLimit;
        using var entries = ExitSnapshotStore.LoadVolumes(snapshotPath, token, parallelism, progress,
            Metadata, missingMetadata, precomputeSort: false).GetEnumerator();
        while (true)
        {
            ExitSnapshotVolume current;
            try
            {
                if (!entries.MoveNext()) yield break;
                current = entries.Current;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Progress?.Invoke(new("backend.index.restoreFailed", ("detail", error.Message)), true);
                yield break;
            }
            yield return current;
        }
    }

    internal Task RefreshAsync(CancellationToken token)
        => windowsBackend?.RefreshAsync(token) ?? demo?.RefreshAsync(token) ?? Task.CompletedTask;

    internal void CancelCollection() => windowsBackend?.CancelCollection();

    internal (NtfsVolume Volume, IReadOnlyList<SearchIndex> Layers)[] CaptureAnalysisVolumes()
    {
        if (windowsBackend is { } backend)
            return backend.CapturePublishedViews().Select(view => (view.Volume, view.Layers)).ToArray();
        if (demo is null) return [];
        var views = new List<(NtfsVolume, IReadOnlyList<SearchIndex>)>();
        foreach (var volume in SmokeBackend.Volumes)
            if (catalog.PublishedLayers(VolumeCache.Key(volume)) is { } layers) views.Add((volume, layers));
        return views.ToArray();
    }

    internal SpaceVolumeCapacity? ReadSpaceVolumeCapacity(NtfsVolume volume)
        => demo is null ? SpaceVolumeCapacity.Read(volume) : SmokeBackend.ReadCapacity(volume);

    /// <summary>正常关闭且采集循环退出后保存，冻结每个卷的已发布视图与水位。</summary>
    internal void SaveExitSnapshot(Action<int, int> progress, CancellationToken token = default, Action? beginCommit = null)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<ExitSnapshotVolume> volumes;
        if (windowsBackend is { ReadyToSave: true } backend) volumes = backend.CapturePublishedViews();
        else if (saveDemoSnapshot)
            volumes = CaptureAnalysisVolumes().Select(view => new ExitSnapshotVolume(view.Volume, new(0, 0), view.Layers)).ToArray();
        else return;
        if (volumes.Count > 0) ExitSnapshotStore.Save(snapshotPath, volumes, token, progress, beginCommit);
    }

    internal async Task SmokeTestAsync()
    {
        await demo!.RefreshAsync();
        var result = catalog.Search("\"hello world\"", SortField.Size, descending: true, limit: 200);
        if (catalog.Count != 1000 || result.TotalCount != 59 || result.Rows.Count != 59 ||
            result.Rows[0].Size < result.Rows[^1].Size)
            throw new InvalidOperationException("自动采集后的搜索与排序自检失败。");
    }

    internal async Task<object> AutomaticReadTestAsync(bool requireParallel = false)
    {
        using var deadline = new CancellationTokenSource();
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        Task running = RunAutomaticAsync(deadline.Token);
        try
        {
            while (catalog.Count == 0 || requireParallel && (windowsBackend?.Metrics?.PeakProcesses ?? 0) < 2)
            {
                if (running.IsCompleted) await running;
                await Task.Delay(200, deadline.Token);
            }
            var result = await Task.Run(() => catalog.Search("", limit: 1, cancellationToken: deadline.Token), deadline.Token);
            return new
            {
                DiscoveredRoots = ReadVolumeRoots().ToArray(),
                IndexedVolumes = catalog.VolumeCount,
                IndexedObjects = result.TotalCount,
                SearchHasResults = result.Rows.Count > 0,
                FirstIndexedRoot = result.Rows.FirstOrDefault()?.FullPath[..3],
                Parallel = windowsBackend?.Metrics,
                Mode = "正常自动发现、提权采集、内存发布路径；无手工索引、无主窗口、首卷就绪后停止测试。"
            };
        }
        finally
        {
            windowsBackend?.CancelCollection();
            await deadline.CancelAsync();
            try { await running; } catch (OperationCanceledException) { }
        }
    }

    internal async Task<object> FullAuditAsync(string diagnosticDirectory)
    {
        using var deadline = new CancellationTokenSource();
        deadline.CancelAfter(TimeSpan.FromMinutes(45));
        Task running = RunAutomaticAsync(deadline.Token);
        bool finished = false;
        try
        {
            while (true)
            {
                await WaitForFullAuditReadinessAsync(running, deadline.Token);
                var liveVerification = await AutomaticLiveVerification.RunAsync(catalog, diagnosticDirectory, deadline.Token);
                var rows = new List<object>();
                foreach (string root in ReadVolumeRoots())
                {
                    var result = await Task.Run(() => catalog.Search(root, limit: 0, cancellationToken: deadline.Token), deadline.Token);
                    rows.Add(new { Root = root, Count = result.TotalCount });
                }
                // CRUD或查询期间若日志失效触发修复，等新代提交且发布后重新审计，避免关闭时取消修复子进程。
                if (!windowsBackend!.AuditCanFinish) continue;
                using var process = Process.GetCurrentProcess();
                var memory = new
                {
                    WorkingSetBytes = process.WorkingSet64,
                    PrivateBytes = process.PrivateMemorySize64,
                    ManagedBytes = GC.GetTotalMemory(false),
                    AllocatedBytes = GC.GetTotalAllocatedBytes(false)
                };
                finished = true;
                return new
                {
                    Success = true,
                    Total = catalog.Count,
                    LiveVolumes = windowsBackend.LiveVolumeCount,
                    Volumes = rows,
                    ScansStarted = windowsBackend.Metrics?.ScansStarted,
                    LiveVerification = liveVerification,
                    Memory = memory
                };
            }
        }
        finally
        {
            windowsBackend?.CancelCollection(); await deadline.CancelAsync();
            try { await running; } catch (OperationCanceledException) { }
            if (finished) SaveExitSnapshot((_, _) => { });
        }
    }

    private async Task WaitForFullAuditReadinessAsync(Task running, CancellationToken token)
    {
        while (true)
        {
            while (windowsBackend?.AuditCanFinish != true)
            {
                if (running.IsCompleted) await running;
                await Task.Delay(500, token);
            }
            await Task.Delay(2500, token);
            if (windowsBackend?.AuditCanFinish == true) return;
        }
    }

    private sealed class SmokeBackend(int count, SearchHost host) : IAutomaticVolumeBackend
    {
        internal static readonly NtfsVolume[] Volumes =
            [new("smoke-volume", @"C:\", 1L << 40, "测试"), new("smoke-empty", @"D:\", 2L << 40, "空卷")];
        internal static SpaceVolumeCapacity? ReadCapacity(NtfsVolume volume) =>
            SpaceVolumeCapacity.FromBytes(volume.TotalBytes, volume.TotalBytes / 4 * (volume == Volumes[0] ? 1 : 3));
        public IReadOnlyList<NtfsVolume> Discover() => count == 1000 ? Volumes : [Volumes[0]];
        public string CacheRevision(NtfsVolume volume) => "v1";
        public Task<CachedVolume?> LoadAsync(NtfsVolume volume, CancellationToken token) =>
            Task.FromResult<CachedVolume?>(new(volume == Volumes[0]
                ? DemoData.Create(count, includeDeepBranch: count == 1000, host.Metadata, precomputeSort: false)
                : new IndexBuilder(0, fixedSize: false, host.Metadata, precomputeSort: false).Build(token), false));
        public Task EnsureCollectorAsync(CancellationToken token) => Task.CompletedTask;
        public string ReadStatus(NtfsVolume volume) => "测试磁盘已发现";
    }
}
