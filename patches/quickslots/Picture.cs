namespace Kf3.QuickSlots;

/// <summary>An image of the port's own, made on the game's thread and never changed after; the
/// host's thread gives it a texture the first time it is drawn.</summary>
sealed class Picture(int width, int height, byte[] rgba)
{
    public readonly int Width = width, Height = height;
    public readonly byte[] Rgba = rgba;

    /// <summary>The host's texture, 0 until it has one.</summary>
    public uint Texture;
}

/// <summary>A copy of the GPU's memory to read texels from.</summary>
sealed class Texels(ushort[] vram)
{
    const int Stride = RecompOne.Runtime.Gpu.VramWidth;

    /// <summary>The 4-bit texel at (u, v) of a page through a palette, 0 where there is none.</summary>
    public ushort At(int page, int palette, int u, int v)
    {
        int x = (page & 15) * 64 + (u & 255) / 4, y = (page >> 4 & 1) * 256 + (v & 255);
        int index = vram[y * Stride + x] >> (u & 3) * 4 & 15;
        return vram[(palette >> 6 & 511) * Stride + (palette & 63) * 16 + index];
    }

    public static (float R, float G, float B) Colour(ushort texel) =>
        ((texel & 31) / 31f, (texel >> 5 & 31) / 31f, (texel >> 10 & 31) / 31f);
}
