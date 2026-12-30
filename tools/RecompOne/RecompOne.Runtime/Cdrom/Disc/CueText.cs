using System.Text;

namespace RecompOne.Runtime.Cdrom;

/// <summary>
/// 0118. A cue sheet's text. The format has no encoding of its own: most are ASCII
/// or UTF-8, but a ripper on a Japanese or Chinese Windows wrote the system's code
/// page (Shift-JIS, GBK), and read as UTF-8 such a cue names a .bin that is not there.
///
/// So a cue without a byte order mark is read as UTF-8, then in the system's code
/// page, then in the usual ones, and the first reading whose files all exist is the
/// one. A code page accepts another's bytes more often than not, and the files on
/// the disk are what tells them apart.
/// </summary>
internal static class CueText
{
    private const int Utf8 = 65001;

    //Shift-JIS, GBK, Big5, Korean, Western European.
    private static readonly int[] CodePages = [932, 936, 950, 949, 1252];

    public static string[] ReadLines(string cuePath)
    {
        var bytes = File.ReadAllBytes(cuePath);
        if (HasMark(bytes)) return File.ReadAllLines(cuePath);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var folder = Folder(cuePath);

        string[]? first = null;
        foreach (var page in new[] { Utf8, Encoding.GetEncoding(0).CodePage }.Concat(CodePages).Distinct())
        {
            string text;
            try
            {
                text = Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                    .GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                continue;
            }

            var lines = text.Split('\n');
            if (lines.All(line => FileName(line) is not { } name || File.Exists(Path.Combine(folder, name))))
            {
                if (page != Utf8) Console.WriteLine($"[DiscImage] {Path.GetFileName(cuePath)} read in code page {page}");
                return lines;
            }

            first ??= lines;
        }

        return first ?? File.ReadAllLines(cuePath);
    }

    public static string Folder(string cuePath)
    {
        return Path.GetDirectoryName(Path.GetFullPath(cuePath)) ?? "";
    }

    /// <summary>The name in a FILE line, null for any other line.</summary>
    public static string? FileName(string line)
    {
        if (!line.TrimStart().StartsWith("FILE ", StringComparison.OrdinalIgnoreCase)) return null;
        var a = line.IndexOf('"');
        var b = line.LastIndexOf('"');
        return a >= 0 && b > a ? line[(a + 1)..b] : null;
    }

    private static bool HasMark(byte[] bytes)
    {
        return bytes is [0xEF, 0xBB, 0xBF, ..] or [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..];
    }
}
