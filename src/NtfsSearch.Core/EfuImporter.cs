using System.Globalization;
using Microsoft.VisualBasic.FileIO;

namespace NtfsSearch.Core;

public static class EfuImporter
{
    public static SearchIndex Read(TextReader reader, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null, IProgress<string>? stages = null)
    {
        // 复用框架 CSV 解析器，处理双引号、逗号和跨行字段。
        using var csv = new TextFieldParser(reader) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        csv.SetDelimiters(",");
        string[] header = ReadFields(csv) ?? throw new InvalidDataException("缺少 EFU 表头。");
        int Find(string column) => Array.FindIndex(header, h => h.TrimStart('\ufeff').Equals(column, StringComparison.OrdinalIgnoreCase));
        int filename = Find("Filename"), size = Find("Size"), modified = Find("Date Modified"), attributes = Find("Attributes");
        if (filename < 0) throw new InvalidDataException("EFU 缺少 Filename 列。");
        var builder = new IndexBuilder();
        long count = 0;
        while (!csv.EndOfData)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 引号内允许换行，读完后 LineNumber 已指向下一条记录或文件末尾。
            long line = csv.LineNumber;
            if (ReadFields(csv) is not { } fields) break;
            InvalidDataException InvalidField(int column) => new($"EFU 第 {line} 行的 {header[column]} 字段无效。");
            string Value(int column) => column < 0 ? "" : column < fields.Length ? fields[column]
                : throw InvalidField(column);
            long? Number(int column, long maximum)
            {
                string text = Value(column);
                if (text.Length == 0) return null;
                if (!long.TryParse(text, CultureInfo.InvariantCulture, out long value) || value < 0 || value > maximum)
                    throw InvalidField(column);
                return value;
            }
            string full = Value(filename).Replace('/', '\\').TrimEnd('\\');
            if (full.Length == 2 && full[1] == ':') continue;
            if (full.Length < 4 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
                throw new InvalidDataException("EFU 必须包含本地 Windows 绝对路径。");
            int slash = full.LastIndexOf('\\');
            bool isDirectory = (Number(attributes, uint.MaxValue).GetValueOrDefault() & 16) != 0;
            long? bytes = Number(size, long.MaxValue);
            long? ticks = null;
            if (Value(modified) is { Length: > 0 } time)
            {
                if (long.TryParse(time, CultureInfo.InvariantCulture, out long fileTime))
                {
                    try { ticks = DateTime.FromFileTimeUtc(fileTime).Ticks; }
                    catch (ArgumentOutOfRangeException) { throw InvalidField(modified); }
                }
                else if (DateTime.TryParse(time, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) ticks = date.Ticks;
                else throw InvalidField(modified);
            }
            builder.Add(full[..(slash + 1)], full.AsSpan(slash + 1), bytes, ticks, isDirectory);
            if ((++count & 65535) == 0) progress?.Report(count);
        }
        progress?.Report(count);
        return builder.Build(cancellationToken, stages);
    }

    private static string[]? ReadFields(TextFieldParser csv)
    {
        try { return csv.ReadFields(); }
        catch (MalformedLineException e) { throw new InvalidDataException($"EFU 第 {e.LineNumber} 行格式错误。", e); }
    }
}
