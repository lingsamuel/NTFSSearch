using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ZstdSharp;

namespace NtfsSearch.Core;

/// <summary>按本地日期追加独立的压缩块。外层串行调度读写，无需为查询或追加复制旧文件。</summary>
internal sealed class SpaceHistoryArchive(string directory)
{
    private const string Prefix = "space-";
    private const string Suffix = ".ntgrowth";
    private static ReadOnlySpan<byte> Magic => "NTGROW01"u8;
    private const int HeaderBytes = sizeof(long) * 3 + SHA256.HashSizeInBytes;

    internal static bool IsArchiveName(ReadOnlySpan<char> name) => TryDay(name, out _);

    private static bool TryDay(ReadOnlySpan<char> name, out DateOnly day)
    {
        day = default;
        return name.Length == Prefix.Length + 8 + Suffix.Length && name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            && DateOnly.TryParseExact(name.Slice(Prefix.Length, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    internal static bool IsStorageError(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ZstdException or CryptographicException;

    private IEnumerable<(DateOnly Day, FileInfo File)> Files()
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var path in Directory.EnumerateFiles(directory, Prefix + "*" + Suffix))
            if (TryDay(Path.GetFileName(path), out var day))
                yield return (day, new FileInfo(path));
    }

    internal void Prune(DateOnly today, GrowthSettings settings)
    {
        long remaining = (long)settings.DiskMiB << 20;
        foreach (var (day, file) in Files().OrderByDescending(item => item.Day))
        {
            // 清理前检查归属，不能仅凭扩展名删除用户的同名文件。
            using (var reader = new BinaryReader(file.OpenRead()))
                if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic)) continue;
            remaining -= file.Length;
            if (today.DayNumber - day.DayNumber >= settings.Days || remaining < 0) file.Delete();
        }
    }

    internal void Append(SpaceBucket[] pending, Action<int> committed)
    {
        if (pending.Length == 0) return;
        Directory.CreateDirectory(directory);
        int i = 0;
        while (i < pending.Length)
        {
            DateOnly day = pending[i].Day;
            string path = Path.Combine(directory, Prefix + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + Suffix);
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
            using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
            if (file.Length == 0) writer.Write(Magic);
            else
            {
                if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
                    throw new InvalidDataException("空间历史存档格式无法识别。");
                // 只识别已提交的前缀。崩溃留下的零长度块在下次正常写入时截去。
                long tail = file.Position;
                while (file.Length - tail >= HeaderBytes)
                {
                    long length = reader.ReadInt64();
                    if (length <= 0 || length > file.Length - tail - HeaderBytes) break;
                    tail += length + HeaderBytes;
                    file.Position = tail;
                }
                if (tail != file.Length) file.SetLength(tail);
                file.Position = tail;
            }
            do
            {
                // 同卷同日共用压缩帧，减少长时间范围查询时创建解码器的次数。
                int first = i++;
                while (i < pending.Length && pending[i].Day == day && pending[i].Volume == pending[first].Volume) i++;
                WriteBlock(file, writer, pending.AsSpan(first, i - first));
                committed(i - first);
            } while (i < pending.Length && pending[i].Day == day);
        }
    }

    private static void WriteBlock(FileStream file, BinaryWriter writer, ReadOnlySpan<SpaceBucket> buckets)
    {
        long header = file.Position;
        file.Position += HeaderBytes;
        using var hash = SHA256.Create();
        using (var crypto = new CryptoStream(file, hash, CryptoStreamMode.Write, leaveOpen: true))
        using (var compressed = new CompressionStream(crypto, level: 3, leaveOpen: true))
        using (var payload = new BinaryWriter(new BufferedStream(compressed, 65536)))
        {
            SnapshotStore.WriteUtf16(payload, buckets[0].Volume);
            payload.Write(buckets.Length);
            string previous = "";
            foreach (var bucket in buckets)
            {
                payload.Write(bucket.StartMs);
                payload.Write(bucket.EndMs);
                payload.Write(bucket.Coarse);
                payload.Write(bucket.Incomplete);
                payload.Write(bucket.Samples.Count);
                foreach (var sample in bucket.Samples)
                {
                    payload.Write(sample.TimeMs);
                    payload.Write(sample.FreeBytes);
                }
                payload.Write(bucket.Deltas.Count);
                foreach (var (parent, delta) in bucket.Deltas)
                {
                    // 相邻路径共享前缀，保留原始 UTF-16，删除、改名后仍可查看历史归属。
                    payload.Write(parent.Id);
                    int prefix = previous.AsSpan().CommonPrefixLength(parent.Path);
                    payload.Write7BitEncodedInt(prefix);
                    SnapshotStore.WriteUtf16(payload, parent.Path.AsSpan(prefix));
                    previous = parent.Path;
                    payload.Write7BitEncodedInt64(delta.Added);
                    payload.Write7BitEncodedInt64(delta.Released);
                    payload.Write7BitEncodedInt64(delta.MovedIn);
                    payload.Write7BitEncodedInt64(delta.MovedOut);
                }
            }
        }
        long end = file.Position;
        file.Position = header + sizeof(long);
        writer.Write(buckets[0].StartMs);
        writer.Write(buckets[^1].EndMs);
        writer.Write(hash.Hash!);
        file.Position = header;
        writer.Write(end - header - HeaderBytes);
        writer.Flush();
        file.Position = end;
    }

    internal void Read(string volume, DateOnly from, DateOnly to, SpaceHistoryQuery query, CancellationToken token)
    {
        foreach (var (day, info) in Files())
        {
            if (day < from || day > to) continue;
            token.ThrowIfCancellationRequested();
            using var file = info.OpenRead();
            using var reader = new BinaryReader(file);
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic)) continue;
            while (file.Position < file.Length)
            {
                token.ThrowIfCancellationRequested();
                if (file.Length - file.Position < HeaderBytes) { query.Partial = true; break; }
                long length = reader.ReadInt64(), start = reader.ReadInt64(), end = reader.ReadInt64();
                var digest = reader.ReadBytes(SHA256.HashSizeInBytes);
                if (length <= 0 || length > file.Length - file.Position) { query.Partial = true; break; }
                if (query.Overlaps(start, end))
                {
                    using var source = new BufferedStream(new ExitSnapshotStore.VolumeStream(file.SafeFileHandle, file.Position, length), 65536);
                    if (!ExitSnapshotStore.ChecksumMatches(source, length, digest, token)) query.Partial = true;
                    else
                    {
                        source.Position = 0;
                        using var unpacked = new DecompressionStream(source, leaveOpen: true);
                        using var payload = new BinaryReader(new BufferedStream(unpacked, 65536));
                        if (ReadText(payload) == volume) ReadBlock(payload, query, token);
                    }
                }
                file.Position += length;
            }
        }
    }

    private static string ReadText(BinaryReader reader, string previous = "", int prefix = 0)
    {
        int length = reader.ReadInt32();
        if ((uint)prefix > previous.Length || length < 0 || length > 65536 - prefix)
            throw new InvalidDataException("空间历史路径长度无效。");
        if (length == 0 && prefix == previous.Length) return previous;
        return string.Create(prefix + length, (reader.BaseStream, previous, prefix), static (text, data) =>
        {
            data.previous.AsSpan(0, data.prefix).CopyTo(text);
            SnapshotStore.ReadUtf16(data.BaseStream, text[data.prefix..]);
        });
    }

    private static void ReadBlock(BinaryReader reader, SpaceHistoryQuery query, CancellationToken token)
    {
        int periods = reader.ReadInt32();
        string previous = "";
        for (int period = 0; period < periods; period++)
        {
            long start = reader.ReadInt64(), end = reader.ReadInt64();
            bool coarse = reader.ReadBoolean(), incomplete = reader.ReadBoolean();
            bool include = query.Overlaps(start, end);
            if (include) query.Include(start, end, coarse, incomplete);
            int samples = reader.ReadInt32();
            for (int i = 0; i < samples; i++) query.Sample(new(reader.ReadInt64(), reader.ReadInt64()));
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                reader.ReadUInt64();
                previous = ReadText(reader, previous, reader.Read7BitEncodedInt());
                var delta = new SpaceDelta(reader.Read7BitEncodedInt64(), reader.Read7BitEncodedInt64(),
                    reader.Read7BitEncodedInt64(), reader.Read7BitEncodedInt64());
                if (include) query.Accumulate(previous, delta);
            }
        }
    }
}
