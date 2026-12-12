namespace NtfsSearch.Core;

public interface IAutomaticVolumeBackend
{
    bool CollectorNeedsRestart => false;
    void RequestRebuild(NtfsVolume volume) { }
    void OnPublished(NtfsVolume volume, string? generation) { }
    IReadOnlyList<NtfsVolume> Discover();
    string CacheRevision(NtfsVolume volume);
    Task<CachedVolume?> LoadAsync(NtfsVolume volume, CancellationToken token);
    Task EnsureCollectorAsync(CancellationToken token);
    string ReadStatus(NtfsVolume volume);
    VolumeStatus ReadVolumeStatus(NtfsVolume volume) => new(volume.Root, ReadStatus(volume));
}

public sealed record VolumeStatus(string Root, string Message)
{
    public bool HasError { get; init; }
    internal long? LoadedCount { get; init; }
}

public sealed class AutomaticVolumeLoader(IAutomaticVolumeBackend backend, SearchCatalog catalog, int maxConcurrentLoads = 2)
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, string> attempted = new(StringComparer.Ordinal);
    private VolumeStatus[] statuses = [];
    private bool collectorAttempted;
    public IReadOnlyList<VolumeStatus> Statuses => Volatile.Read(ref statuses);
    public event Action? StatusChanged;

    public async Task RefreshAsync(CancellationToken token = default, bool retryCollector = false)
    {
        await gate.WaitAsync(token);
        try
        {
            var volumes = await Task.Run(backend.Discover, token);
            catalog.RemoveExcept(volumes.Select(VolumeCache.Key));
            foreach (string key in attempted.Keys.Except(volumes.Select(VolumeCache.Key)).ToArray()) attempted.Remove(key);
            if (maxConcurrentLoads < 1) throw new InvalidOperationException("缓存加载并发必须为正数。");
            var oldStatuses = Statuses.ToDictionary(s => s.Root, StringComparer.Ordinal);
            var next = new VolumeStatus[volumes.Count];
            var visible = new bool[volumes.Count];
            var pending = new List<(NtfsVolume Volume, int Position, string Key, string Revision)>();
            for (int position = 0; position < volumes.Count; position++)
            {
                var volume = volumes[position];
                token.ThrowIfCancellationRequested();
                string key = VolumeCache.Key(volume), revision = backend.CacheRevision(volume);
                var status = backend.ReadVolumeStatus(volume);
                visible[position] = catalog.Contains(key);
                if (!attempted.TryGetValue(key, out string? previous) || previous != revision)
                    pending.Add((volume, position, key, revision));
                else if (oldStatuses.TryGetValue(volume.Root, out var old) && status.Message == "等待后台采集") status = old;
                next[position] = status;
            }
            Volatile.Write(ref statuses, next.ToArray()); StatusChanged?.Invoke();
            var statusGate = new object();
            void UpdateStatus(int position, string message, long? loadedCount = null, bool hasError = false)
            {
                lock (statusGate)
                {
                    visible[position] |= loadedCount.HasValue;
                    next[position] = new(volumes[position].Root, message) { HasError = hasError, LoadedCount = loadedCount };
                    Volatile.Write(ref statuses, next.ToArray());
                }
                StatusChanged?.Invoke();
            }
            async Task EnsureCollector()
            {
                if (collectorAttempted && !retryCollector && !backend.CollectorNeedsRestart) return;
                try { await backend.EnsureCollectorAsync(token); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    lock (statusGate)
                    {
                        for (int i = 0; i < next.Length; i++)
                            if (!visible[i]) next[i] = new(volumes[i].Root, e.Message) { HasError = true };
                        Volatile.Write(ref statuses, next.ToArray());
                    }
                    StatusChanged?.Invoke();
                }
                collectorAttempted = true;
            }
            string RequestRebuild(NtfsVolume volume)
            {
                try { backend.RequestRebuild(volume); return ""; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { return "；无法写入重建请求：" + error.Message; }
            }
            // 采集启动与已有缓存恢复独立推进，完成的卷立即发布，不等慢卷或整批结束。
            Task collector = EnsureCollector();
            Task loading = Parallel.ForEachAsync(pending,
                new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = maxConcurrentLoads }, async (work, cancellation) =>
                {
                    try
                    {
                        if (await backend.LoadAsync(work.Volume, cancellation) is { } loaded)
                        {
                            var layers = loaded.Layers ?? [loaded.Index];
                            catalog.PublishLayers(work.Key, layers, loaded.Manifest?.SnapshotFile, work.Volume.Id);
                            backend.OnPublished(work.Volume, loaded.Manifest?.SnapshotFile);
                            string repairError = loaded.UsedBackup ? RequestRebuild(work.Volume) : "";
                            long count = layers.Sum(i => (long)i.VisibleCount);
                            UpdateStatus(work.Position, loaded.UsedBackup ? "缓存损坏，已自动回退上一代，等待重建" + repairError
                                : $"已加载 {count:N0} 个对象", loadedCount: count, hasError: loaded.UsedBackup);
                        }
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        string repairError = e is InvalidDataException ? RequestRebuild(work.Volume) : "";
                        UpdateStatus(work.Position, e.Message + repairError, hasError: true);
                    }
                    // 仅记住已完成或已报告损坏的版本。未调度和中途取消的卷下次仍可重试。
                    lock (statusGate) attempted[work.Key] = work.Revision;
                });
            await Task.WhenAll(collector, loading);
        }
        finally { gate.Release(); }
    }

    public async Task RunAsync(CancellationToken token)
    {
        await RefreshAsync(token);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(token)) await RefreshAsync(token);
    }
}
