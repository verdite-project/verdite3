using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using Kf3.SaveStates;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Host.Window;
using RecompOne.Runtime.Memory;
using Silk.NET.OpenGL;
using Rt = RecompOne.Runtime.Runtime;

namespace Kf3.QuickSlots;

enum Card { Magic, Slot, Weapon }

/// <summary>
/// The quick slots on the picture: three cards in a cross at the bottom left, or the bottom
/// right when the minimap has that corner. Left the attack spell, right the weapon, between
/// them and lower the current slot, with its number and how many of the item are left. An item
/// is its own model (<see cref="ItemPicture"/>), a spell its name in the menu's font. A card
/// that changes grows for a moment and its name stands over the cross; one with nothing to
/// give turns red; left alone for a while, all three fade.
///
/// Made from the game's memory on the game's thread, handed over whole and unchanging, and
/// drawn by the host's: nothing of it is in the game's memory or its picture. No world frame,
/// as in a menu or a load, and the cards go away.
/// </summary>
static class Cards
{
    const uint VitalsShown = 0x801B25DD;             // u8, the game's own HP and MP display, 0 off
    const uint AreaLoading = 0x8018FAD4;             // s16

    const int CardWidth = 28, CardHeight = 42, Gap = 1, Drop = 14, Inset = 2;   // in the game's pixels, 240 down
    const int PixelsPerUnit = 6;                     // an item's picture, sharp to 1440 lines
    const int CardLetters = 9;                       // a spell's name on a card, the longest word there is

    const long StaleMs = 250, IdleMs = 4000, FadeMs = 800, AwayMs = 1000;
    const long PulseMs = 150, RefusedMs = 300, NameMs = 2000;
    const float IdleOpacity = 0.25f;

    /// <summary>What a card shows, and when it last changed.</summary>
    sealed record Face(Held What, Picture? Art, Picture? Name, int Count, long ChangedMs)
    {
        public static readonly Face Blank = new(Held.Nothing, null, null, -1, long.MinValue / 2);
    }

    sealed record View(Face Magic, Face Slot, Face Weapon, int SlotNumber, long AtMs);

    // The game's thread.
    [Remembered] static Face _magic = Face.Blank, _slot = Face.Blank, _weapon = Face.Blank;
    [Remembered] static int _slotNumber = -1;
    [Remembered] static bool _seen;                  // what is shown is news only after the first look
    static readonly Dictionary<int, Picture?> _items = [];   // by item id, off the disc

    // Handed to the host's thread.
    [Remembered] static volatile View? _view;
    [Remembered] static long _activeMs;
    [Remembered] static readonly long[] _refusedMs = new long[Enum.GetValues<Card>().Length];

    static long _pictures, _pictureMs;
    static volatile int _textures;

    public static string Json => $"{{\"shown\":{(_view != null ? "true" : "false")},\"pictures\":{_pictures},\"pictureMs\":{_pictureMs},\"textures\":{_textures}}}";

    static long Now => Environment.TickCount64;

    public static void Install() => PanelManager.Register(Panel.Instance);

    /// <summary>The player is using the slots, so they should be seen.</summary>
    public static void Wake() => Volatile.Write(ref _activeMs, Now);

    public static void Refused(Card card)
    {
        Volatile.Write(ref _refusedMs[(int)card], Now);
        Wake();
    }

    /// <summary>Another character's slots: what the cards showed before is no news.</summary>
    public static void Forget()
    {
        (_magic, _slot, _weapon, _slotNumber, _seen) = (Face.Blank, Face.Blank, Face.Blank, -1, false);
        _view = null;
    }

    /// <summary>A world frame has been drawn. Game thread.</summary>
    public static void Show(IMemory m, Loadout loadout)
    {
        if (m.ReadU8(VitalsShown) == 0 || m.ReadU16(AreaLoading) != 0) { _view = null; return; }
        var current = Arsenal.Slot(m);
        _magic = Look(m, _magic, new Held(Arsenal.MagicId(m), Held.None), false);
        _weapon = Look(m, _weapon, new Held(Held.None, Arsenal.WeaponId(m)), false);
        _slot = Look(m, _slot, current, _slotNumber != loadout.Index);
        _slotNumber = loadout.Index;
        _seen = true;
        _view = new View(_magic, _slot, _weapon, loadout.Index + 1, Now);
    }

    static Face Look(IMemory m, Face was, Held what, bool moved)
    {
        bool same = was.What == what && _seen;
        int count = what.Item != Held.None ? Arsenal.Carried(m, what.Item) : -1;
        if (same && count == was.Count && !moved) return was;
        if (_seen) Wake();
        long changed = _seen ? Now : was.ChangedMs;
        if (same) return was with { Count = count, ChangedMs = changed };
        if (what.IsEmpty) return new Face(what, null, null, -1, changed);

        var gpu = Rt.Gpu;
        if (gpu == null) return Face.Blank with { What = what };
        var texels = new Texels((ushort[])gpu.Vram.Clone());
        byte[] name = Arsenal.Name(m, what);
        var art = what.Spell != Held.None ? NamePicture.Draw(m, texels, name, CardLetters) : ItemArt(what.Item, texels);
        return new Face(what, art, NamePicture.Draw(m, texels, name, int.MaxValue / 2), count, changed);
    }

    static Picture? ItemArt(int item, Texels texels)
    {
        if (_items.TryGetValue(item, out var known)) return known;
        long from = Stopwatch.GetTimestamp();
        var model = Rt.Cd is { } cd ? ItemModel.Read(cd.Fs, item) : null;
        var art = model == null ? null
            : ItemPicture.Draw(model, item, texels, (CardWidth - 2 * Inset) * PixelsPerUnit, (CardHeight - 2 * Inset) * PixelsPerUnit);
        _items[item] = art;
        _pictures++;
        _pictureMs += (long)Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        return art;
    }

    // ---- the host's thread ------------------------------------------------------------------------

    sealed class Panel : IFloatingPanel
    {
        public static readonly Panel Instance = new();

        const float MarginShare = 0.02f, BoardOpacity = 0.6f, LetterUnits = 8;

        long _shownMs = long.MinValue / 2;

        public string Name => "kf3quickslots";

        public bool IsOpen
        {
            get => QuickSlots.Mode != QuickSlots.Off && _view is { } v && Now - v.AtMs < StaleMs;
            set { }
        }

        public void Draw()
        {
            if (_view is not { } view) return;
            if (Now - _shownMs > AwayMs) Wake();                  // back from a menu or a load
            _shownMs = Now;

            var screen = ImGui.GetMainViewport();
            float unit = screen.WorkSize.Y / 240f, gap = screen.WorkSize.Y * MarginShare;
            // The cross, and a line over it for a name, which may be wider than the cross.
            var size = new Vector2(3 * CardWidth + 2 * Gap, CardHeight + Drop + 2 * LetterUnits) * unit;
            bool right = Minimap.Corner == Minimap.BottomLeft;
            var at = screen.WorkPos + new Vector2(right ? screen.WorkSize.X - size.X - gap : gap, screen.WorkSize.Y - size.Y - gap);

            ImGui.SetNextWindowPos(at);
            ImGui.SetNextWindowSize(size);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            if (ImGui.Begin("##kf3quickslots", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav |
                                               ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoSavedSettings |
                                               ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoBackground))
            {
                var list = ImGui.GetWindowDrawList();
                float top = at.Y + 2 * LetterUnits * unit, step = (CardWidth + Gap) * unit;
                float opacity = Opacity();
                DrawCard(list, view.Magic, Card.Magic, new Vector2(at.X, top), unit, opacity, "");
                DrawCard(list, view.Weapon, Card.Weapon, new Vector2(at.X + 2 * step, top), unit, opacity, "");
                DrawCard(list, view.Slot, Card.Slot, new Vector2(at.X + step, top + Drop * unit), unit, opacity, $"{view.SlotNumber}");
                DrawName(list, view, at, size.X, unit, right);
            }
            ImGui.End();
            ImGui.PopStyleVar();
        }

        static float Opacity()
        {
            long idle = Now - Volatile.Read(ref _activeMs) - IdleMs;
            if (!QuickSlots.Fades || idle <= 0) return 1;
            float f = Math.Min(1, idle / (float)FadeMs);
            return 1 + (IdleOpacity - 1) * (f * f * (3 - 2 * f));
        }

        static void DrawCard(ImDrawListPtr list, Face face, Card card, Vector2 at, float unit, float opacity, string number)
        {
            float grow = Remaining(face.ChangedMs, PulseMs) * unit, red = Remaining(Volatile.Read(ref _refusedMs[(int)card]), RefusedMs);
            var low = at - new Vector2(grow);
            var high = at + new Vector2(CardWidth, CardHeight) * unit + new Vector2(grow);
            var inset = new Vector2(Inset * unit);
            list.AddRectFilled(low, high, Colour(0.10f + 0.5f * red, 0.12f * (1 - red), 0.11f * (1 - red), BoardOpacity * opacity), unit);
            list.AddRect(low, high, Colour(0.48f + 0.5f * red, 0.55f * (1 - red), 0.50f * (1 - red), opacity), unit, ImDrawFlags.None, MathF.Max(1, unit / 2));

            if (face.Art is { } art) DrawPicture(list, art, low + inset, high - inset, opacity * (face.Count == 0 ? 0.35f : 1));
            float letters = LetterUnits * unit;
            if (number != "") Text(list, low + inset, letters, number, 0, opacity);
            if (face.Count >= 0) Text(list, high - inset - new Vector2(0, letters), letters, $"{face.Count}", 1, opacity);
        }

        /// <summary>The picture as large as fits, in the middle.</summary>
        static void DrawPicture(ImDrawListPtr list, Picture picture, Vector2 low, Vector2 high, float opacity)
        {
            if (Texture(picture) is not (> 0 and var texture)) return;
            var room = high - low;
            float scale = Math.Min(room.X / picture.Width, room.Y / picture.Height);
            var half = new Vector2(picture.Width, picture.Height) * scale / 2;
            var middle = (low + high) / 2;
            list.AddImage((nint)texture, middle - half, middle + half, Vector2.Zero, Vector2.One, Colour(1, 1, 1, opacity));
        }

        /// <summary>The name of whatever changed last, over the cross for a while. It reads away
        /// from the edge of the picture, out of the window, which is no wider than the cross.</summary>
        static void DrawName(ImDrawListPtr list, View view, Vector2 at, float width, float unit, bool right)
        {
            var newest = new[] { view.Magic, view.Weapon, view.Slot }.MaxBy(f => f.ChangedMs)!;
            float left = Remaining(newest.ChangedMs, NameMs);
            if (left <= 0 || newest.Name is not { } name || Texture(name) is not (> 0 and var texture)) return;
            float high = 1.5f * LetterUnits * unit, wide = high * name.Width / name.Height;
            float x = right ? at.X + width - wide : at.X;
            list.PushClipRectFullScreen();
            list.AddImage((nint)texture, new Vector2(x, at.Y), new Vector2(x + wide, at.Y + high), Vector2.Zero, Vector2.One,
                          Colour(1, 1, 1, Math.Min(1, left * 4)));
            list.PopClipRect();
        }

        static void Text(ImDrawListPtr list, Vector2 at, float size, string text, float align, float opacity)
        {
            var font = ImGui.GetFont();
            float wide = ImGui.CalcTextSize(text).X * size / ImGui.GetFontSize();
            var place = new Vector2(at.X - wide * align, at.Y);
            list.AddText(font, size, place + new Vector2(size / 12), Colour(0, 0, 0, opacity), text);
            list.AddText(font, size, place, Colour(1, 1, 1, opacity), text);
        }

        /// <summary>How much of <paramref name="length"/> is left since <paramref name="from"/>, 1 to 0.</summary>
        static float Remaining(long from, long length) => Math.Clamp(1 - (Now - from) / (float)length, 0, 1);

        static uint Colour(float r, float g, float b, float a) => ImGui.ColorConvertFloat4ToU32(new Vector4(r, g, b, a));

        static uint Texture(Picture p)
        {
            if (p.Texture != 0 || GpuGlAccess.Gl is not { } gl) return p.Texture;
            gl.GetInteger(GetPName.TextureBinding2D, out int bound);
            p.Texture = gl.GenTexture();
            gl.BindTexture(TextureTarget.Texture2D, p.Texture);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.LinearMipmapLinear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
            gl.TexImage2D<byte>(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)p.Width, (uint)p.Height, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, p.Rgba);
            gl.GenerateMipmap(TextureTarget.Texture2D);
            gl.BindTexture(TextureTarget.Texture2D, (uint)bound);
            _textures++;
            return p.Texture;
        }
    }
}
