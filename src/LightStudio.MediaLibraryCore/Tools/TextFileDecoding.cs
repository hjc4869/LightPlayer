using System;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace LightStudio.MediaLibraryCore.Tools;

public static class TextFileDecoding
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf32LeBom = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];

    /// <summary>Decodes text by its byte order mark, as UTF-8 when valid, and otherwise in the legacy code page of the current culture.</summary>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf8Bom))
            return Encoding.UTF8.GetString(bytes.Slice(Utf8Bom.Length));
        if (bytes.StartsWith(Utf32LeBom))
            return Encoding.UTF32.GetString(bytes.Slice(Utf32LeBom.Length));
        if (bytes.StartsWith(Utf16LeBom))
            return Encoding.Unicode.GetString(bytes.Slice(Utf16LeBom.Length));
        if (bytes.StartsWith(Utf16BeBom))
            return Encoding.BigEndianUnicode.GetString(bytes.Slice(Utf16BeBom.Length));
        if (Utf8.IsValid(bytes))
            return Encoding.UTF8.GetString(bytes);

        // Files that are not UTF-8 are usually in the legacy code page of the writing system's locale.
        var legacy = CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
        return (legacy ?? Encoding.Latin1).GetString(bytes);
    }
}
