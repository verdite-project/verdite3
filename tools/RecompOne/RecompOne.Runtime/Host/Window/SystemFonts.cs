using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;

namespace RecompOne.Runtime.Host.Window;

/// <summary>
/// 0117. The CJK faces the system already has, which is where the interface takes
/// Japanese and Chinese from: a face of its own would be 16.5 MB in every release,
/// and the ones Windows ships may not be redistributed. The first file present is
/// taken for each script. A file is mapped, not read, so only the pages of the
/// glyphs actually drawn are ever touched, and it stays mapped: ImGui keeps
/// pointers into it.
/// </summary>
internal static unsafe class SystemFonts
{
    /// <summary>A mapped font file. <see cref="PixelsPerEm"/> is how tall ImGui must be
    /// asked to draw the face for its em to be one pixel.</summary>
    internal sealed record Face(string Path, int Index, IntPtr Data, int Length, float PixelsPerEm);

    private readonly record struct Candidate(string File, int Index);

    //Yu Gothic is on every Windows 10 and 11, whatever its language; Meiryo comes
    //with the Japanese one and older versions. In a Noto CJK collection face 0 is
    //Japanese, 1 Korean, 2 Simplified and 3 Traditional Chinese.
    private static readonly Candidate[] Japanese =
    [
        new("YuGothM.ttc", 0), new("YuGothR.ttc", 0), new("meiryo.ttc", 0), new("msgothic.ttc", 0),
        new("NotoSansCJK-Regular.ttc", 0), new("NotoSansCJKjp-Regular.otf", 0), new("NotoSansJP-Regular.otf", 0),
        new("ipagp.ttf", 0), new("ipag.ttf", 0), new("TakaoPGothic.ttf", 0), new("VL-Gothic-Regular.ttf", 0)
    ];

    private static readonly Candidate[] Simplified =
    [
        new("msyh.ttc", 0), new("msyh.ttf", 0), new("simsun.ttc", 0), new("simhei.ttf", 0),
        new("NotoSansCJK-Regular.ttc", 2), new("NotoSansCJKsc-Regular.otf", 0), new("NotoSansSC-Regular.otf", 0),
        new("wqy-microhei.ttc", 0), new("wqy-zenhei.ttc", 0), new("DroidSansFallbackFull.ttf", 0)
    ];

    private static readonly Candidate[] Traditional =
    [
        new("msjh.ttc", 0), new("msjh.ttf", 0), new("mingliu.ttc", 0), new("NotoSansCJK-Regular.ttc", 3)
    ];

    private static readonly Candidate[] Korean =
    [
        new("malgun.ttf", 0), new("NotoSansCJK-Regular.ttc", 1), new("NanumGothic.ttf", 0)
    ];

    private static readonly Dictionary<Candidate[], Face?> _faces = [];
    private static readonly Dictionary<string, (IntPtr Data, int Length)> _mapped = [];
    private static readonly List<MemoryMappedViewAccessor> _views = []; //held, so that nothing unmaps them
    private static Dictionary<string, string>? _installed;

    /// <summary>
    /// The faces in the order glyphs are looked for. One code point is drawn
    /// differently in Japan and in China (han unification), so the language's own
    /// face comes first and the other fills in what it lacks. The last two are only
    /// for text the interface did not write: a file name.
    /// </summary>
    public static IEnumerable<Face> InOrder(bool chineseFirst, bool everyScript)
    {
        Candidate[][] scripts = chineseFirst
            ? [Simplified, Japanese, Traditional, Korean]
            : [Japanese, Simplified, Traditional, Korean];
        foreach (var script in everyScript ? scripts : scripts[..2])
            if (Find(script) is { } face)
                yield return face;
    }

    private static Face? Find(Candidate[] script)
    {
        if (_faces.TryGetValue(script, out var known)) return known;

        Face? found = null;
        foreach (var candidate in script)
        {
            if (Locate(candidate.File) is not { } path) continue;
            try
            {
                found = Open(path, candidate.Index);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[fonts] {path} not used: {e.Message}");
            }

            if (found != null) break;
        }

        return _faces[script] = found;
    }

    private static string? Locate(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
            return File.Exists(path) ? path : null;
        }

        return (_installed ??= Installed()).GetValueOrDefault(file);
    }

    //Every distribution has its own folders under these, so they are listed once.
    private static Dictionary<string, string> Installed()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] roots =
        [
            "/usr/share/fonts", "/usr/local/share/fonts", Path.Combine(home, ".local/share/fonts"),
            Path.Combine(home, ".fonts")
        ];
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
            if (Directory.Exists(root))
                foreach (var path in Directory.EnumerateFiles(root, "*", options))
                    files.TryAdd(Path.GetFileName(path), path);
        return files;
    }

    private static Face Open(string path, int index)
    {
        var (data, length) = Map(path);
        var font = new ReadOnlySpan<byte>((void*)data, length);

        uint U32(ReadOnlySpan<byte> at, int offset) => BinaryPrimitives.ReadUInt32BigEndian(at[offset..]);

        var start = 0;
        if (U32(font, 0) == 0x74746366) //"ttcf", a collection
        {
            if (index >= U32(font, 8)) throw new InvalidDataException($"no face {index}");
            start = (int)U32(font, 12 + index * 4);
        }

        int head = 0, hhea = 0;
        var tables = BinaryPrimitives.ReadUInt16BigEndian(font[(start + 4)..]);
        for (var i = 0; i < tables; i++)
        {
            var entry = start + 12 + i * 16;
            var tag = U32(font, entry);
            if (tag == 0x68656164) head = (int)U32(font, entry + 8);
            else if (tag == 0x68686561) hhea = (int)U32(font, entry + 8);
        }

        if (head == 0 || hhea == 0) throw new InvalidDataException("no head or hhea table");

        //ImGui scales a face so that ascent to descent is the size asked for, and
        //the CJK faces differ there by half (Meiryo's is 1.5 em, MS Gothic's 1).
        var em = BinaryPrimitives.ReadUInt16BigEndian(font[(head + 18)..]);
        var ascent = BinaryPrimitives.ReadInt16BigEndian(font[(hhea + 4)..]);
        var descent = BinaryPrimitives.ReadInt16BigEndian(font[(hhea + 6)..]);
        if (em == 0 || ascent <= descent) throw new InvalidDataException("no usable metrics");
        return new Face(path, index, data, length, (ascent - descent) / (float)em);
    }

    private static (IntPtr Data, int Length) Map(string path)
    {
        if (_mapped.TryGetValue(path, out var known)) return known;

        var length = checked((int)new FileInfo(path).Length);
        using var file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        var view = file.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        _views.Add(view);
        byte* data = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
        return _mapped[path] = ((IntPtr)(data + view.PointerOffset), length);
    }
}
