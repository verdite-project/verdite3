using RecompOne.Runtime.Memory;

namespace Kf3.QuickSlots;

/// <summary>A name in the menu's own font, read out of video memory, so whatever lettering or
/// language the menu has is what is shown.</summary>
static class NamePicture
{
    const uint TextFont = 0x8007E570;      // a sprite template: page, palette, u, v, width, height, each s16
    const int Advance = 7, Zoom = 4;       // whole game pixels, so they stay sharp at any size
    const float ShadowShade = 0f;

    /// <param name="wrap">Letters a line; words longer than it get a line of their own.</param>
    public static Picture Draw(IMemory m, Texels texels, byte[] glyphs, int wrap)
    {
        int page = m.ReadU16(TextFont), palette = m.ReadU16(TextFont + 2);
        int cellW = m.ReadU16(TextFont + 8), cellH = m.ReadU16(TextFont + 10);
        var lines = Wrap(glyphs, wrap);
        int width = lines.Max(l => l.Length) * Advance + 2, height = lines.Count * cellH + 1;
        var small = new byte[width * height * 4];
        foreach (bool shadow in new[] { true, false })
            for (int line = 0; line < lines.Count; line++)
                for (int i = 0; i < lines[line].Length; i++)
                    Glyph(lines[line][i], (width - 1 - lines[line].Length * Advance) / 2 + i * Advance, line * cellH, shadow);
        return Enlarge(small, width, height);

        void Glyph(byte glyph, int x, int y, bool shadow)
        {
            for (int v = 0; v < cellH; v++)
                for (int u = 0; u < cellW; u++)
                {
                    ushort t = texels.At(page, palette, (glyph & 15) * 8 + u, (glyph >> 4) * 15 + v);
                    int px = x + u + (shadow ? 1 : 0), py = y + v + (shadow ? 1 : 0);
                    if (t == 0 || px < 0 || px >= width || py >= height) continue;
                    var (r, g, b) = Texels.Colour(t);
                    float k = shadow ? ShadowShade : 255f;
                    int at = (py * width + px) * 4;
                    (small[at], small[at + 1], small[at + 2], small[at + 3]) = ((byte)(r * k), (byte)(g * k), (byte)(b * k), 255);
                }
        }
    }

    static List<byte[]> Wrap(byte[] glyphs, int most)
    {
        var lines = new List<byte[]>();
        var line = new List<byte>();
        foreach (var word in Words(glyphs))
        {
            if (line.Count > 0 && line.Count + 1 + word.Length > most) { lines.Add([.. line]); line.Clear(); }
            if (line.Count > 0) line.Add(MenuFont.Space);
            line.AddRange(word);
        }
        lines.Add([.. line]);
        return lines;
    }

    static IEnumerable<byte[]> Words(byte[] glyphs)
    {
        int from = 0;
        for (int i = 0; i <= glyphs.Length; i++)
            if (i == glyphs.Length || glyphs[i] == MenuFont.Space)
            {
                if (i > from) yield return glyphs[from..i];
                from = i + 1;
            }
    }

    static Picture Enlarge(byte[] small, int width, int height)
    {
        var large = new byte[width * height * 4 * Zoom * Zoom];
        for (int y = 0; y < height * Zoom; y++)
            for (int x = 0; x < width * Zoom; x++)
                small.AsSpan((y / Zoom * width + x / Zoom) * 4, 4).CopyTo(large.AsSpan((y * width * Zoom + x) * 4));
        return new Picture(width * Zoom, height * Zoom, large);
    }
}
