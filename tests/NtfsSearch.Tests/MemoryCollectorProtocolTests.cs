using NtfsSearch.App;
using NtfsSearch.Core;
using Xunit;

namespace NtfsSearch.Tests;

public sealed class MemoryCollectorProtocolTests
{
    [Fact]
    public async Task SplitJournalKeepsMovedSubtreeWhenOldParentIsDeleted()
    {
        var builder = new IndexBuilder();
        builder.Add(@"C:\", "old", isDirectory: true, fileReference: 10, parentReference: 5);
        builder.Add(@"C:\old\", "nested", isDirectory: true, fileReference: 11, parentReference: 10);
        builder.Add(@"C:\old\nested\", "report.txt", 42, fileReference: 12, parentReference: 11);
        var start = new JournalPosition(1, 0);
        var end = new JournalPosition(1, 1000);
        var live = new LiveVolumeIndex(builder.Build(), start);
        var resolver = new JournalChangeResolver(Path.GetTempPath(), id => id == 11
            ? new(id, true, [new(5, @"C:\", "escaped")]) : new(id, false, []), null);
        var records = new List<JournalRecord> { new(10, 5, 0, 0x8000, 16, "old") };
        for (int i = 1; i <= 511; i++)
            records.Add(new((ulong)(100 + i), 5, i, 0x200, 0, "temp"));
        records.AddRange([new(11, 10, 512, 0x1000, 16, "nested"), new(11, 5, 513, 0x2000, 16, "escaped"),
            new(10, 5, 514, 0x200, 16, "old")]);
        var transaction = resolver.Resolve(new(start, end, records), start);
        using var pipe = new MemoryStream();
        var sender = new CollectorFrameWriter(pipe);
        long sequence = 0;
        foreach (var part in VolumeJournalService.SplitResolved(transaction, resolver, 'C', default))
            await sender.WriteAsync(CollectorFrameKind.Changes, ChangeLogStore.Encode(new(++sequence, part)), default);
        Assert.Equal(2, sequence);
        pipe.Position = 0;
        var reader = new CollectorFrameReader(pipe);
        var frame = await reader.ReadAsync();
        var change = await CollectorWire.ReadChangeAsync(frame, reader.ReadAsync, start, 0, default);
        Assert.True(live.Apply(change));
        Assert.Equal(end, live.Position);
        Assert.Equal(sequence, live.AppliedSequence);
        live.CompactIfNeeded();
        string path = Path.Combine(AppContext.BaseDirectory, $"split-{Guid.NewGuid():N}.ntsnap");
        try
        {
            ExitSnapshotStore.Save(path, [new(new("volume-c", @"C:\", 100, ""), live.Position!, live.Layers)]);
            var restored = Assert.Single(ExitSnapshotStore.Load(path));
            Assert.Equal(end, restored.Position);
            var index = Assert.Single(restored.Layers);
            Assert.Equal(@"C:\escaped\report.txt", Assert.Single(index.Search("report").Rows).FullPath);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task BrokenContinuationNeverReturnsAPartialTransaction()
    {
        var start = new JournalPosition(1, 5);
        var first = new CollectorFrame(CollectorFrameKind.Changes,
            ChangeLogStore.Encode(new(1, new(start, start, [new(10, true, [])]))));
        var gap = new CollectorFrame(CollectorFrameKind.Changes,
            ChangeLogStore.Encode(new(3, new(start, new(1, 6), []))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CollectorWire.ReadChangeAsync(first, _ => ValueTask.FromResult(gap), start, 0, default).AsTask());
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            CollectorWire.ReadChangeAsync(first, new CollectorFrameReader(Stream.Null).ReadAsync, start, 0, default).AsTask());
    }

    [Fact]
    public async Task ScanRoundTripRetainsNtfsNamesAndHardLinkIdentitiesAcrossFrames()
    {
        using var pipe = new MemoryStream();
        var sender = new MemoryScanWriter(pipe, CancellationToken.None);
        sender.Start(4);
        const string rawName = "raw\ud800.txt";
        sender.Add(@"E:\one\", rawName, 42, 7, false, 13, 11, 5);
        sender.Add(@"E:\one\", "other.txt", null, null, false, 14, 11);
        sender.Finish();
        sender.Add(@"E:\two\", rawName, 42, 7, false, 13, 12, 5);
        sender.Add(@"E:\one\", "replacement.txt", null, null, false, 15, 21);
        sender.Finish();
        pipe.Position = 0;

        var reader = new CollectorFrameReader(pipe);
        using var start = (await reader.ReadAsync()).Open();
        var records = new MemoryScanReader(start.ReadInt32());
        var first = await reader.ReadAsync();
        var second = await reader.ReadAsync();
        Assert.Equal(CollectorFrameKind.ScanRows, first.Kind);
        Assert.Equal(CollectorFrameKind.ScanRows, second.Kind);
        records.ReadRows(first, CancellationToken.None);
        records.ReadRows(second, CancellationToken.None);
        var index = records.Build(CancellationToken.None);

        Assert.Equal(4, index.Count);
        Assert.Contains(21UL, index.DirectoryReferences!);
        Assert.Equal(new[] { @"E:\one\" + rawName, @"E:\two\" + rawName },
            index.FindFileRows(13).Select(id => index.GetRow(id).FullPath).Order().ToArray());
        Assert.All(index.FindFileRows(13), id =>
        {
            var row = index.GetRow(id);
            Assert.Equal(42, row.Size);
            Assert.Equal(5, row.CreatedUtcTicks);
        });
        Assert.Null(index.GetRow(Assert.Single(index.FindFileRows(14))).CreatedUtcTicks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CollectorRequestPreservesMetadataForInitialAndResumedCollection(bool scan)
    {
        using var pipe = new MemoryStream();
        var request = new MemoryCollectorRequest(new("volume-id", @"E:\", 0, ""), "Data", "journal",
            scan ? "scan" : null, scan ? null : new(19, 240), scan ? 3 : 0, IndexMetadata.ModifiedTime);
        await new CollectorFrameWriter(pipe).WriteAsync(CollectorFrameKind.OpenVolume, request.Write, CancellationToken.None);
        pipe.Position = 0;

        var decoded = MemoryCollectorRequest.Read(await new CollectorFrameReader(pipe).ReadAsync());
        Assert.Equal(request, decoded);
    }

    [Theory]
    [InlineData((int)IndexMetadata.None)]
    [InlineData((int)IndexMetadata.FileSize)]
    [InlineData((int)IndexMetadata.ModifiedTime)]
    [InlineData((int)IndexMetadata.CreationTime)]
    public async Task ScanSendsOnlyRequestedMetadata(int fields)
    {
        var metadata = (IndexMetadata)fields;
        using var pipe = new MemoryStream();
        var sender = new MemoryScanWriter(pipe, CancellationToken.None, metadata);
        sender.Add(@"E:\one\", "name.txt", 42, 7, false, 13, 11, 5);
        sender.Finish();
        pipe.Position = 0;

        // 让接收方保留所有已收到的列，才能验证发出的数据确实没有禁用字段。
        var receiver = new MemoryScanReader(1);
        receiver.ReadRows(await new CollectorFrameReader(pipe).ReadAsync(), CancellationToken.None);
        var index = receiver.Build(CancellationToken.None);
        var row = index.GetRow(Assert.Single(index.FindFileRows(13)));
        Assert.Equal(@"E:\one\name.txt", row.FullPath);
        Assert.Equal(11UL, Assert.Single(index.DirectoryReferences!));
        Assert.Equal(metadata.HasFlag(IndexMetadata.FileSize) ? 42L : (long?)null, row.Size);
        Assert.Equal(metadata.HasFlag(IndexMetadata.ModifiedTime) ? 7L : (long?)null, row.ModifiedUtcTicks);
        Assert.Equal(metadata.HasFlag(IndexMetadata.CreationTime) ? 5L : (long?)null, row.CreatedUtcTicks);
    }

    [Theory]
    [InlineData((int)IndexMetadata.None)]
    [InlineData((int)IndexMetadata.FileSize)]
    [InlineData((int)IndexMetadata.ModifiedTime)]
    [InlineData((int)IndexMetadata.CreationTime)]
    [InlineData((int)IndexMetadata.All)]
    public void JournalEncodingOmitsDisabledValuesAndPreservesUsnAndHardLinks(int fields)
    {
        var metadata = (IndexMetadata)fields;
        IndexedLink[] links = [new(11, @"E:\one\", "raw\ud800.txt"), new(12, @"E:\two\", "link.txt")];
        var start = new JournalPosition(19, 120);
        var end = new JournalPosition(19, 240);
        var change = new CommittedChange(4, new(start, end, [new(13, false, links, 42, 7, 5)]));

        var decoded = ChangeLogStore.Decode(ChangeLogStore.Encode(change, metadata));
        Assert.Equal(change.Sequence, decoded.Sequence);
        Assert.Equal(start, decoded.Transaction.From);
        Assert.Equal(end, decoded.Transaction.To);
        var file = Assert.Single(decoded.Transaction.Files);
        Assert.Equal(13UL, file.FileReference);
        Assert.False(file.IsDirectory);
        Assert.Equal(links, file.Links);
        Assert.Equal(metadata.HasFlag(IndexMetadata.FileSize) ? 42L : (long?)null, file.Size);
        Assert.Equal(metadata.HasFlag(IndexMetadata.ModifiedTime) ? 7L : (long?)null, file.ModifiedUtcTicks);
        Assert.Equal(metadata.HasFlag(IndexMetadata.CreationTime) ? 5L : (long?)null, file.CreatedUtcTicks);
    }

    [Fact]
    public async Task IncompleteFrameCannotAdvanceJournal()
    {
        using var pipe = new MemoryStream([(byte)CollectorFrameKind.Changes, 8, 0, 0, 0, 7]);
        var reader = new CollectorFrameReader(pipe);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await reader.ReadAsync());
    }
}
