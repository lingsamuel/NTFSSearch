using NtfsSearch.Core;

namespace NtfsSearch.App;

internal sealed partial class DesktopSession
{
    private readonly SpaceHistory history;
    private CancellationTokenSource? historyCancellation;
    private Task? historyQuery;

    private void ConfigureHistory()
    {
        var growth = settings.Growth;
        history.Configure(IndexesFileSize ? growth : growth with { Enabled = false }, host.MonitoredVolumes());
    }

    /// <summary>采样只访问已进入实时监控的卷，不打开分析窗口时同样记录。每卷用单调时钟独立计时。</summary>
    private async Task ObserveHistoryAsync(CancellationToken token)
    {
        var clock = TimeProvider.System;
        Dictionary<string, long> sampled = [];
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (history.Enabled)
                {
                    var options = settings.Growth;
                    foreach (var volume in host.MonitoredVolumes())
                    {
                        string key = volume.Id;
                        long? free = null;
                        if (!sampled.TryGetValue(key, out long last) ||
                            clock.GetElapsedTime(last).TotalMinutes >= options.SampleMinutes)
                        {
                            free = host.ReadSpaceVolumeCapacity(volume)?.FreeBytes;
                            if (free is null) history.Interrupt(key);
                            sampled[key] = clock.GetTimestamp();
                        }
                        history.Sample(key, free);
                    }
                }
                else sampled.Clear();
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // 查询和归档需要互斥，采样独立运行，较慢的存档回读不应在曲线上留下停机缺口。
    private async Task ArchiveHistoryAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token)) history.Flush();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void RequestHistory(DesktopRequest request, CancellationToken token)
    {
        historyCancellation?.Cancel();
        var previous = historyQuery;
        var previousCancellation = historyCancellation;
        historyCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancellation = historyCancellation.Token;
        historyQuery = Task.Run(async () =>
        {
            // 快速切盘或钻取时只保留最新查询，不让多次全月回读并行争用内存。
            if (previous is not null) await previous;
            previousCancellation?.Dispose();
            if (cancellation.IsCancellationRequested) return;
            SpaceHistoryResult result = new(request.Root, true, false, 0, [], [], []);
            string? error = null;
            try
            {
                var volume = host.CaptureAnalysisVolumes().FirstOrDefault(item =>
                    string.Equals(request.Root, item.Volume.Root, StringComparison.OrdinalIgnoreCase)).Volume;
                if (volume is null) error = locale.Text("backend.history.unavailable");
                else result = history.Query(volume.Id, volume.Root, request.Path,
                    request.FromMs, request.ToMs, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception e) when (SpaceHistoryArchive.IsStorageError(e) || e is ArgumentException) { error = e.Message; }
            if (!cancellation.IsCancellationRequested)
                publish(new
                {
                    Type = "spaceHistory", request.RequestId, request.Root, request.FromMs, request.ToMs,
                    result.Path, result.Partial, result.Coarse, result.ResolutionMs, result.Coverage, result.Samples,
                    result.Rows, Error = error
                });
        });
    }
}
