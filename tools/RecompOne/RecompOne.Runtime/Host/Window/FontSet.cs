using System.Reflection;
using System.Runtime.InteropServices;
using ImGuiNET;

namespace RecompOne.Runtime.Host.Window;

/// <summary>
/// The interface's fonts: a scalable sans for the text, Font Awesome merged over
/// it for the icons, and the system's own Japanese and Chinese faces merged under
/// both (<see cref="SystemFonts"/>).
///
/// 0117. **Upstream's CJK resource is not embedded**: NotoSansCJK-Regular.otf is
/// 16.5 MB in the assembly and in every release artifact, and every system set to
/// Japanese or Chinese has a face already. Without one, a language is not offered
/// and never chosen automatically (<see cref="Draws"/>).
///
/// The atlas holds the common characters of the language in use, the names of the
/// others, and whatever else was asked for with <see cref="Need"/>: a file name can
/// hold any of the 21,000 kanji and only the few in it are added, by a rebuild
/// between two frames (<see cref="Refresh"/>). Cyrillic, Greek and Vietnamese are
/// always in, being Noto Sans's own coverage and only atlas space.
/// </summary>
public static class FontSet
{
    private const string IconResource = "RecompOne.Runtime.Host.Window.Assets.fa-solid-900.ttf";
    private const string BaseFontResource = "RecompOne.Runtime.Host.Window.Assets.NotoSans-Regular.ttf";
    private const ushort RangeMin = 0xE005;
    private const ushort RangeMax = 0xF8FF;

    //Noto Sans covers what is below this. Private-use codes are the icons'.
    private const char CjkMin = '\u2000';

    //A kanji is denser than a Latin letter, so its em is a little larger than the
    //11.75 pixels Noto Sans has at 16.
    private const float CjkEm = 14f / 16f;

    public const string Gear = "";
    public const string Ellipsis = "";
    public const string Folder = "";
    public const string FolderOpen = "";
    public const string Rotate = "";
    public const string Trash = "";
    public const string Check = "";
    public const string Xmark = "";
    public const string Play = "";
    public const string Pause = "";
    public const string Warning = "";
    public const string Circle = "";
    public const string Puzzle = "";
    public const string Download = "";
    public const string Info = ""; //need to pull the rest later?

    private static readonly List<GCHandle> _ranges = [];
    private static readonly Dictionary<string, (IntPtr Data, int Length)> _resources = [];

    private static readonly SortedSet<char> _extra = [];
    private static readonly System.Collections.BitArray _asked = new(0x10000);

    private static float _size;
    private static string _language = "";
    private static int _textVersion = -1;
    private static bool _stale;
    private static bool _announce = true;

    public static bool Loaded { get; private set; }

    public static void Load(float sizePixels)
    {
        _size = sizePixels;
        _language = Localization.Wanted;
        foreach (var text in Localization.Texts) Ask(text);
        foreach (var name in Localization.Names) Ask(name);
        _stale = false;
        Build();
    }

    /// <summary>
    /// Have these characters in the atlas from the next frame on. For text that is
    /// not the interface's own: a path, a mod's name. Costs a scan of the string, so
    /// it can be called every frame beside the widget that draws it.
    /// </summary>
    public static void Need(string? text)
    {
        if (Loaded && text != null) Ask(text);
    }

    /// <summary>Whether every character of this text has a glyph.</summary>
    public static unsafe bool Draws(string text)
    {
        foreach (var c in text)
        {
            if (!IsCjk(c)) continue;
            if (!Loaded || ImGui.GetIO().Fonts.Fonts[0].FindGlyphNoFallback(c).NativePtr == null) return false;
        }

        return true;
    }

    /// <summary>
    /// Between two frames: rebuild the atlas if the language changed or a character
    /// it lacks was asked for. True when it was rebuilt, and its texture is out of date.
    /// </summary>
    public static bool Refresh()
    {
        if (!Loaded || ImGui.GetIO().Fonts.Locked) return false;

        if (_language != Localization.CurrentCode)
        {
            _language = Localization.CurrentCode;
            _stale = _announce = true;
        }

        //The common ranges are not all a translation uses, and a port merges its
        //own strings after the first build.
        if (_textVersion != Localization.Version)
        {
            _textVersion = Localization.Version;
            foreach (var text in Localization.Texts) Ask(text);
        }

        if (!_stale) return false;
        _stale = false;
        Build();
        return true;
    }

    private static bool IsCjk(char c)
    {
        return c >= CjkMin && !char.IsSurrogate(c) && c is < '\uE000' or > '\uF8FF';
    }

    private static void Ask(string text)
    {
        foreach (var c in text)
        {
            if (!IsCjk(c) || _asked[c]) continue;
            _asked[c] = true;
            if (Loaded && Draws(c.ToString())) continue;
            _extra.Add(c);
            _stale = true;
        }
    }

    private static void Build()
    {
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            //A system font ImGui cannot read must not take the interface with it.
            Loaded = Build(true) || Build(false);
            if (!_announce) return;
            _announce = false;
            var atlas = ImGui.GetIO().Fonts;
            Console.WriteLine($"[fonts] {_language}: {atlas.TexWidth}x{atlas.TexHeight} in {clock.ElapsedMilliseconds} ms");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[fonts] failed to load fonts: {e.Message}");
        }
    }

    private static unsafe bool Build(bool cjk)
    {
        var atlas = ImGui.GetIO().Fonts;
        var texture = atlas.TexID; //building forgets it
        atlas.Clear();
        foreach (var range in _ranges) range.Free();
        _ranges.Clear();

        var baseRange = Pin(Ranges(atlas.GetGlyphRangesDefault(), atlas.GetGlyphRangesCyrillic(),
            atlas.GetGlyphRangesGreek(), atlas.GetGlyphRangesVietnamese()));
        if (LoadResource(BaseFontResource) is { } baseData)
            Add(atlas, baseData.Data, baseData.Length, _size, baseRange);
        else
            atlas.AddFontDefault();

        if (LoadResource(IconResource) is { } iconData)
            Add(atlas, iconData.Data, iconData.Length, _size, Pin([RangeMin, RangeMax]), cfg =>
            {
                cfg.MergeMode = true;
                cfg.PixelSnapH = true;
                cfg.GlyphMinAdvanceX = _size;
                cfg.GlyphOffset = new System.Numerics.Vector2(0f, 1f);
            });

        if (cjk) AddCjk(atlas);

        var built = atlas.Build();
        atlas.SetTexID(texture);
        if (built) return true;
        Console.Error.WriteLine($"[fonts] the atlas did not build{(cjk ? " with the system's fonts" : "")}");
        return false;
    }

    private static void AddCjk(ImFontAtlasPtr atlas)
    {
        var chinese = _language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var japanese = _language.StartsWith("ja", StringComparison.OrdinalIgnoreCase);

        var wanted = Ranges(chinese ? atlas.GetGlyphRangesChineseSimplifiedCommon() :
            japanese ? atlas.GetGlyphRangesJapanese() : IntPtr.Zero);
        foreach (var c in _extra)
        {
            wanted.Add(c);
            wanted.Add(c);
        }

        if (wanted.Count == 0) return;

        //In a language that is neither, the system's own decides whose forms a file
        //name is drawn in.
        var chineseFirst = chinese || (!japanese &&
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh");
        var range = Pin(wanted);
        foreach (var face in SystemFonts.InOrder(chineseFirst, _extra.Any(c => !Localization.InNames(c))))
            Add(atlas, face.Data, face.Length, _size * CjkEm * face.PixelsPerEm, range, cfg =>
            {
                cfg.MergeMode = true;
                cfg.PixelSnapH = true;
                cfg.OversampleH = 1;
                cfg.FontNo = face.Index;
            });
    }

    private static unsafe void Add(ImFontAtlasPtr atlas, IntPtr data, int length, float size, IntPtr range,
        Action<ImFontConfigPtr>? configure = null)
    {
        var cfg = new ImFontConfigPtr(ImGuiNative.ImFontConfig_ImFontConfig());
        configure?.Invoke(cfg);
        atlas.AddFontFromMemoryTTF(data, length, size, cfg, range);
        cfg.Destroy();

        //Added as the atlas's own, or it would copy the whole file, and taken back at
        //once: the data is a mapping or a resource kept here, and not ImGui's to free.
        var configs = atlas.NativePtr->ConfigData;
        ((ImFontConfig*)configs.Data)[configs.Size - 1].FontDataOwnedByAtlas = 0;
    }

    //Kept for the rebuilds, in memory that does not move.
    private static (IntPtr Data, int Length)? LoadResource(string name)
    {
        if (_resources.TryGetValue(name, out var known)) return known;

        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (s == null)
        {
            Console.Error.WriteLine($"[fonts] {name} not found");
            return null;
        }

        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        var data = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, data, bytes.Length);
        return _resources[name] = (data, bytes.Length);
    }

    private static unsafe List<ushort> Ranges(params IntPtr[] ranges)
    {
        var merged = new List<ushort>();
        foreach (var range in ranges)
        {
            if (range == IntPtr.Zero) continue;
            for (var cursor = (ushort*)range; cursor[0] != 0; cursor += 2)
            {
                merged.Add(cursor[0]);
                merged.Add(cursor[1]);
            }
        }

        return merged;
    }

    private static IntPtr Pin(List<ushort> ranges)
    {
        var handle = GCHandle.Alloc(ranges.Append((ushort)0).ToArray(), GCHandleType.Pinned);
        _ranges.Add(handle);
        return handle.AddrOfPinnedObject();
    }

    public static string With(string icon, string label)
    {
        return Loaded ? $"{icon}  {label}" : label;
    }

    public static string Or(string icon, string fallback)
    {
        return Loaded ? icon : fallback;
    }
}
