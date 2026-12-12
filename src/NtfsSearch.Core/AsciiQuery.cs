using System.Text;
namespace NtfsSearch.Core;

internal static class AsciiQuery
{
    private static readonly string Alphabet = string.Create(128, 0, static (span, _) =>
    {
        for (int i = 0; i < span.Length; i++) span[i] = (char)i;
    });

    // 用搜索本身的比较规则排除纯 ASCII 候选，避免自行维护 Unicode 大小写映射表。
    internal static bool RequiresUnicode(string text)
    {
        for (int i = 0; i < text.Length; i++)
            if (!char.IsAscii(text[i]) && !Alphabet.AsSpan().Contains(text.AsSpan(i, 1), StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static byte[]? Encode(string text)
    {
        if (text.AsSpan().ContainsAnyInRange((char)128, char.MaxValue)) return null;
        var result = new byte[text.Length];
        Ascii.ToLower(text, result, out int written);
        if (written != text.Length) throw new InvalidOperationException("ASCII查询编码失败。");
        return result;
    }
}
