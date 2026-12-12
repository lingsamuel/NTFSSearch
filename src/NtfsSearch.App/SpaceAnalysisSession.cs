using System.Globalization;
using System.Runtime.InteropServices;
using NtfsSearch.Core;

namespace NtfsSearch.App;

// 每次导航建立独立的观察身份，同卷的旧批次也不能通知新视图。
internal sealed record SpaceActivityObservation(string VolumeKey);

// 与桌面消息循环同步安排工作；同一时间只有一个任务能读取或更新汇总。
internal sealed class SpaceAnalysisSession(SearchHost host, Action<object> publish, Action<Action> post, Func<DesktopLocale> locale)
{
    private const int VisibleItems = 200;
    private const int DetailDirectoryLimit = 32;
    private readonly QueryRefreshState work = new();
    private readonly uint doubleClickMilliseconds = OperatingSystem.IsWindows() ? GetDoubleClickTime() : 500;
    private readonly int doubleClickWidth = OperatingSystem.IsWindows() ? GetSystemMetricsForDpi(36, 96) : 4;
    private readonly int doubleClickHeight = OperatingSystem.IsWindows() ? GetSystemMetricsForDpi(37, 96) : 4;
    private readonly object activityGate = new();
    private readonly HashSet<ulong> pendingParents = [];
    private readonly Dictionary<(string Volume, string Path), SpaceExclusion> exclusions = [];
    private long exclusionRevision;
    private SpaceActivityObservation? observation;
    private ulong[] detailDirectories = [];
    private ulong[] detailBranch = [];
    private long detailId, lastDetailId;
    private (long RequestId, string Root, ulong Directory, string? Path, string? VolumeKey)? selection;
    private (string Root, ulong[] BreadcrumbIds, string? VolumeKey) pathOrigin;
    private (long RequestId, DesktopText Text)? pathError;
    private long latestRequestId;
    private SpaceUsageIndex? usage;
    private ulong[] trail = [];
    private string? displayedVolumeKey;
    private string[] lastRoots = [];
    private IReadOnlyList<SearchIndex>? lastLayers;
    private string? volumeKey;
    private string? activeRoot;
    private CancellationTokenSource? cancellation;
    private Task? task;
    private bool suspended;

    internal void View(long requestId, string root, string directoryId)
        => Navigate(requestId, root, ParseDirectoryId(directoryId), null);

    internal void ViewPath(long requestId, string input, string originRoot, string[]? originBreadcrumbIds, string? originVolumeKey)
    {
        if (requestId < latestRequestId) return;
        pathOrigin = (originRoot, originBreadcrumbIds?.Select(ParseDirectoryId).ToArray() ?? [], originVolumeKey);
        if (SpaceUsageIndex.NormalizeLocalPath(input) is { } path)
        {
            Navigate(requestId, path[..3], 0, path);
            return;
        }
        latestRequestId = requestId;
        ReportPathError(requestId, new("backend.space.absoluteLocalPath", ("example", @"D:\Games")));
    }

    private void Navigate(long requestId, string root, ulong directory, string? path)
    {
        if (requestId < latestRequestId) return;
        latestRequestId = requestId;
        pathError = null;
        Observe(null);
        detailDirectories = [];
        detailBranch = [];
        detailId = lastDetailId = 0;
        selection = (requestId, root, directory, path, null);
        work.RequestUser();
        if (activeRoot is not null && !string.IsNullOrEmpty(root) && !SameRoot(root, activeRoot))
            ResetVolume();
        TryStart();
    }

    internal void Details(long requestId, long revision, string[]? directoryIds, string[]? manualDirectoryIds, string[]? branchIds)
    {
        if (selection?.RequestId != requestId || revision <= detailId) return;
        detailId = revision;
        // 预算只限制自动取数，手动选择的分支可继续逐层请求。
        detailDirectories = (manualDirectoryIds ?? []).Concat((directoryIds ?? []).Take(DetailDirectoryLimit))
            .Select(ParseDirectoryId).Distinct().ToArray();
        detailBranch = branchIds?.Select(ParseDirectoryId).ToArray() ?? [];
        work.RequestRefresh();
        work.RefreshWindowElapsed();
        TryStart();
    }

    internal void Exclude(long requestId, string? key, string pathKey, string? fileReference)
    {
        if (selection?.RequestId != requestId || key is null || key != displayedVolumeKey) return;
        string path = DesktopFileActions.DecodePath(pathKey);
        ulong? reference = fileReference is null ? null : ulong.Parse(fileReference, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (exclusions.TryAdd((key, path), new(path, reference))) ExclusionsChanged();
    }

    internal void Restore(long requestId, string? key, string pathKey)
    {
        if (selection?.RequestId != requestId) return;
        if (pathKey.Length == 0)
        {
            if (exclusions.Count == 0) return;
            exclusions.Clear();
        }
        else if (key is null || !exclusions.Remove((key, DesktopFileActions.DecodePath(pathKey)))) return;
        ExclusionsChanged();
    }

    private void ExclusionsChanged()
    {
        exclusionRevision++;
        work.RequestUser();
        TryStart();
    }

    internal bool QueueActivity(SpaceActivityObservation source, IReadOnlyCollection<ulong> parents)
    {
        lock (activityGate)
        {
            if (!ReferenceEquals(source, observation)) return false;
            pendingParents.UnionWith(parents);
            return true;
        }
    }

    private void Observe(string? key)
    {
        lock (activityGate)
        {
            if (observation?.VolumeKey == key) return;
            observation = key is null ? null : new(key);
            pendingParents.Clear();
            host.ObserveAnalysisVolume(observation);
        }
    }

    private ulong[] TakeActivity()
    {
        lock (activityGate)
        {
            if (pendingParents.Count == 0) return [];
            var changed = pendingParents.ToArray();
            pendingParents.Clear();
            return changed;
        }
    }

    internal void Refresh()
    {
        if (selection is null || suspended) return;
        var views = host.CaptureAnalysisVolumes();
        if (activeRoot is not null && !ContainsVolume(views)) ResetVolume();
        work.RequestRefresh();
        work.RefreshWindowElapsed();
        TryStart(views);
    }

    internal void RefreshLocale()
    {
        if (pathError is { } current && current.RequestId == latestRequestId)
            PublishPathError(current.RequestId, current.Text);
    }

    // 返回搜索时释放卷统计。保留导航请求和排除项，切回后按最新的索引恢复。
    internal void SetVisible(bool visible)
    {
        if (suspended == !visible) return;
        suspended = !visible;
        if (suspended)
        {
            Observe(null);
            work.Cancel();
            ResetVolume();
        }
        else if (selection is not null)
        {
            work.RequestUser();
            TryStart();
        }
    }

    internal void Close(long requestId)
    {
        if (requestId < latestRequestId) return;
        latestRequestId = requestId;
        pathError = null;
        suspended = false;
        selection = null;
        exclusions.Clear();
        Observe(null);
        trail = [];
        displayedVolumeKey = null;
        work.Cancel();
        ResetVolume();
    }

    internal async Task StopAsync()
    {
        Close(long.MaxValue);
        work.Close();
        var source = cancellation;
        if (task is not null) await task;
        source?.Dispose();
    }

    private void ResetVolume()
    {
        cancellation?.Cancel();
        activeRoot = volumeKey = null;
        lastRoots = [];
        lastLayers = null;
        usage = null;
    }

    private void TryStart((NtfsVolume Volume, IReadOnlyList<SearchIndex> Layers)[]? views = null)
    {
        if (suspended || selection is not { } target || !work.TryStart(out var request)) return;
        // 活动在索引发布后入队。先取活动，再取得至少包含这些变更的索引视图。
        var changedParents = TakeActivity();
        if (changedParents.Length > 0 || views is null) views = host.CaptureAnalysisVolumes();
        var ordered = views.OrderBy(view => view.Volume.Root, StringComparer.OrdinalIgnoreCase).ToArray();
        var selected = ordered.FirstOrDefault(view => SameRoot(view.Volume.Root, target.Root));
        if (selected.Volume is null && target.Path is not null)
        {
            work.Complete(request, null);
            var status = host.ReadDesktopVolumeStatus(target.Root);
            object? detail = (object?)status.Text ?? status.Diagnostic;
            ReportPathError(target.RequestId, detail is null
                ? new("backend.space.noIndex", ("root", target.Root))
                : new("backend.space.waitingForIndex", ("root", target.Root), ("detail", detail)));
            return;
        }
        if (selected.Volume is null && ordered.Length > 0) selected = ordered[0];
        string[] roots = ordered.Select(view => view.Volume.Root).ToArray();
        string? key = selected.Volume is { } volume ? VolumeCache.Key(volume) : null;
        bool sameVolume = key == volumeKey;
        if (key != observation?.VolumeKey) changedParents = [];
        if (!request.UserInitiated && sameVolume && detailId == lastDetailId && changedParents.Length == 0 && roots.SequenceEqual(lastRoots)
            && (selected.Layers == lastLayers || selected.Layers is not null && lastLayers is not null && selected.Layers.SequenceEqual(lastLayers)))
        {
            work.Complete(request, null);
            return;
        }
        if (!sameVolume) ResetVolume();
        volumeKey = key;
        lastRoots = roots;
        lastLayers = selected.Layers;
        lastDetailId = detailId;
        if (selected.Volume is null)
        {
            work.Complete(request, null);
            trail = [];
            displayedVolumeKey = null;
            Observe(null);
            Publish(target.RequestId, roots, null, null, null, 0, [], []);
            return;
        }

        string root = selected.Volume.Root;
        bool sameDisplayedVolume = key == displayedVolumeKey;
        bool sameLocation = target.VolumeKey is { } originKey ? key == originKey : sameVolume || sameDisplayedVolume;
        ulong directory = SameRoot(root, target.Root) && sameLocation ? target.Directory : 0;
        var source = new CancellationTokenSource();
        activeRoot = root;
        cancellation = source;
        task = ExecuteAsync(request, target.RequestId, roots, selected.Volume, directory, target.Path, selected.Layers!,
            usage, sameDisplayedVolume ? trail : [], detailId, detailDirectories, detailBranch, changedParents,
            exclusions.Where(entry => entry.Key.Volume == key).Select(entry => entry.Value).ToArray(), source);
    }

    private async Task ExecuteAsync(QueryRequest request, long requestId, string[] roots, NtfsVolume volume, ulong directory, string? path,
        IReadOnlyList<SearchIndex> layers, SpaceUsageIndex? previous, ulong[] fallback, long detailsRevision,
        ulong[] detailsRequested, ulong[] branch, ulong[] changedParents, SpaceExclusion[] excluded, CancellationTokenSource source)
    {
        string root = volume.Root;
        SpaceUsageIndex? updated = null;
        SpaceFolder? result = null;
        DesktopText? error = null;
        Dictionary<ulong, SpaceItem[]?> details = [];
        List<ulong[]> activityPaths = [];
        try
        {
            (updated, result, error) = await Task.Run<(SpaceUsageIndex, SpaceFolder?, DesktopText?)>(() =>
            {
                var token = source.Token;
                // Update 可原地更新目录树。先保留变更前的目录链，移动或删除后仍可定位原分支。
                if (!request.UserInitiated && changedParents.Length > 0 && previous is not null)
                    activityPaths = previous.ActivityPaths(directory, changedParents);
                var index = previous?.Update(layers, token) ?? SpaceUsageIndex.Create(root, layers, token);
                var filter = index.CreateFilter(excluded, token);
                if (path is not null)
                {
                    var (found, ambiguous) = index.FindDirectory(path, token);
                    if (!found.HasValue)
                        return (index, null, new(ambiguous ? "backend.space.ambiguousPath" : "backend.space.pathNotIndexed"));
                    if (index.IsExcluded(found.Value, filter))
                        return (index, null, new("backend.space.excludedPath"));
                    directory = found.Value;
                }
                else if (!IsVisible(directory))
                    directory = fallback.Reverse().FirstOrDefault(IsVisible);
                var folder = index.Read(directory, VisibleItems, token, filter);
                if (!request.UserInitiated && changedParents.Length > 0)
                    activityPaths.AddRange(index.ActivityPaths(directory, changedParents));
                foreach (ulong id in detailsRequested)
                    if (id != directory) details.Add(id, IsVisible(id) ? index.Read(id, VisibleItems, token, filter).Children : null);
                if (index.FindBrokenBranch(directory, branch) is { } broken) details[broken] = null;
                return (index, folder, null);

                bool IsVisible(ulong id) => index.Contains(id) && !index.IsExcluded(id, filter);
            }, source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception failure) { error = new("backend.space.analysisFailed", ("detail", failure.Message)); }
        post(() =>
        {
            bool cancelled = source.IsCancellationRequested;
            source.Dispose();
            cancellation = null;
            activeRoot = null;
            if (!cancelled && !ContainsVolume(host.CaptureAnalysisVolumes()))
            {
                ResetVolume();
                work.RequestRefresh();
                work.RefreshWindowElapsed();
                cancelled = true;
            }
            if (!cancelled) usage = updated;
            if (work.Complete(request, null) && !cancelled)
            {
                if (path is not null && error is not null) ReportPathError(requestId, error);
                else
                {
                    bool sameScene = false;
                    if (result is not null)
                    {
                        ulong previousDirectory = trail.LastOrDefault();
                        sameScene = displayedVolumeKey == volumeKey && previousDirectory == directory;
                        if (!sameScene) Observe(null);
                        trail = result.Breadcrumbs.Select(crumb => crumb.Id).ToArray();
                        displayedVolumeKey = volumeKey;
                        selection = (requestId, root, directory, null, volumeKey);
                        Observe(volumeKey);
                    }
                    Publish(requestId, roots, volume, result, locale().Text(error), detailsRevision, details, sameScene ? activityPaths : []);
                }
            }
            TryStart();
        });
    }

    private void ReportPathError(long requestId, DesktopText message)
    {
        // 桌面可能已忽略后端发出的旧结果，失败时从提交地址时实际显示的目录恢复。
        displayedVolumeKey = pathOrigin.VolumeKey;
        trail = pathOrigin.BreadcrumbIds;
        selection = (requestId, pathOrigin.Root, trail.LastOrDefault(), null, pathOrigin.VolumeKey);
        pathError = (requestId, message);
        PublishPathError(requestId, message);
        // 路径查找可能已读到最新索引，但当前树图尚未使用这个版本。
        work.RequestUser();
        TryStart();
    }

    private void PublishPathError(long requestId, DesktopText message)
        => publish(new { Type = "spacePathError", RequestId = requestId, Message = locale().Text(message) });

    private void Publish(long requestId, string[] roots, NtfsVolume? volume, SpaceFolder? folder, string? error,
        long detailsRevision, Dictionary<ulong, SpaceItem[]?> details, List<ulong[]> activityPaths)
        => publish(new
        {
            Type = "spaceAnalysis", RequestId = requestId, Roots = roots, Root = volume?.Root, VolumeKey = volumeKey, Error = error,
            // 缓存键还包含挂载路径。Shell 操作使用与搜索结果相同的卷名和文件引用号。
            VolumeName = volume?.Id,
            DoubleClickMilliseconds = doubleClickMilliseconds, DoubleClickWidth = doubleClickWidth,
            DoubleClickHeight = doubleClickHeight, DetailId = detailsRevision,
            Details = details.ToDictionary(pair => pair.Key.ToString("X16"),
                pair => pair.Value is { } items ? SerializeItems(items) : null),
            ActivityPaths = activityPaths.Select(path => path.Select(id => id.ToString("X16"))), ExclusionRevision = exclusionRevision,
            Exclusions = exclusions.Select(entry => new
            {
                VolumeKey = entry.Key.Volume, entry.Value.Path, Key = DesktopFileActions.EncodePath(entry.Value.Path)
            }),
            Folder = folder is null ? null : new
            {
                folder.Path,
                Breadcrumbs = folder.Breadcrumbs.Select(crumb => new { Id = crumb.Id.ToString("X16"), crumb.Name }),
                Bytes = folder.Bytes.ToString(CultureInfo.InvariantCulture), SizeText = FileSizeDisplay.Format(folder.Bytes),
                folder.UnknownFiles, folder.IsEmpty,
                Children = SerializeItems(folder.Children)
            }
        });

    private static IEnumerable<object> SerializeItems(IEnumerable<SpaceItem> items)
        => items.Select(item => new
        {
            DirectoryId = item.DirectoryId?.ToString("X16"), FileReference = item.FileReference?.ToString("X16"),
            item.Name, item.Count,
            Key = item.Path is { } path ? DesktopFileActions.EncodePath(path) : null,
            Bytes = item.Bytes.ToString(CultureInfo.InvariantCulture), SizeText = FileSizeDisplay.Format(item.Bytes)
        });

    [DllImport("user32")] private static extern uint GetDoubleClickTime();
    // 96 DPI 对应 WebView 默认 CSS 坐标，36/37 是系统双击矩形的宽和高。
    [DllImport("user32")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private bool ContainsVolume((NtfsVolume Volume, IReadOnlyList<SearchIndex> Layers)[] views)
        => views.Any(view => VolumeCache.Key(view.Volume) == volumeKey);

    private static bool SameRoot(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static ulong ParseDirectoryId(string id)
        => ulong.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong directory) ? directory : 0;
}
