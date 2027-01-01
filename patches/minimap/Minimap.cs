using System.Numerics;
using ImGuiNET;
using Kf3.SaveStates;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Host.Window;
using RecompOne.Runtime.Memory;
using Silk.NET.Input;
using Rt = RecompOne.Runtime.Runtime;

namespace Kf3;

/// <summary>
/// A map of the area in a corner of the picture, north up, with the player in the middle.
/// Off until chosen:
///
///     KF3_MINIMAP=0..4         off, top left, top right, bottom left, bottom right
///     KF3_MINIMAP_WHOLE=1      the whole area, not only the rooms entered
///     KF3_MINIMAP_PROBE=1|2    a line a second: what it shows; 2, the plan too, in text
///
/// N hides and shows it while playing. The game's thread reads the game at the end of a
/// world frame and hands the host's thread an unchanging <see cref="View"/> to draw; no
/// world frame, as in a menu or a load, and it goes away. See docs/MINIMAP.md.
/// </summary>
static class Minimap
{
    public const string CornerKey = "kf3.minimap", WholeKey = "kf3.minimap.whole";
    public const int Off = 0, TopLeft = 1, TopRight = 2, BottomLeft = 3, BottomRight = 4;

    const uint MaxHp = 0x801B24FA;          // u16, 0 with no character
    const uint AreaLoading = 0x8018FAD4;    // s16, non-zero while an area loads
    const uint Area = 0x8018FADD;           // u8
    const uint PosX = 0x801B25F0, PosZ = 0x801B25F8, Yaw = 0x801B260A;
    const uint Objects = 0x80191A5C, ObjectBytes = 0x44, ObjectCount = 396;
    const uint Definitions = 0x8018FB3C, DefinitionBytes = 24;
    const byte SavePoint = 0x0E;            // a definition's kind

    /// <summary>Tiles shown each way from the player's, and the more read so that the map
    /// can move under them between readings.</summary>
    public const int Reach = 11, Margin = 2;
    const int Size = (Reach + Margin) * 2 + 1;

    const long ReadEveryMs = 250;           // doors and rooms change no faster than this matters
    const long StaleMs = 250;               // no world frame for this long: nothing to draw over

    sealed record Plan(int X0, int Z0, FloorPlan.Wall[]?[] Tiles, (int X, int Z)[] Saves);
    sealed record View(Plan Plan, float X, float Z, int Yaw, long AtMs);

    static volatile int _corner;
    static volatile bool _whole, _hidden;
    static bool _cornerFromEnv, _wholeFromEnv;
    static int _probe;

    // The game's thread.
    [Remembered] static Plan? _plan;
    [Remembered] static long _readAt;
    [Remembered] static int _planArea = -1;
    static bool _planWhole, _planned;
    static long _probedAt;
    static int _onFloor, _inWall, _offPlan;

    // Handed to the host's thread whole.
    [Remembered] static volatile View? _view;

    public static int Corner => _corner;
    public static bool Whole => _whole;

    public static void SetCorner(int corner) => _corner = Math.Clamp(corner, Off, BottomRight);
    public static void SetWhole(bool whole) => _whole = whole;

    public static void Configure(string? corner, string? whole, string? probe)
    {
        if (int.TryParse(corner, out int c)) { SetCorner(c); _cornerFromEnv = true; }
        if (!string.IsNullOrWhiteSpace(whole)) { _whole = whole.Trim() is not ("0" or "off"); _wholeFromEnv = true; }
        int.TryParse(probe, out _probe);
    }

    public static void Install()
    {
        Event.AddListener<RuntimeReadyEvent>(_ =>
        {
            if (!_cornerFromEnv) SetCorner(Rt.View.GetInt(CornerKey, Off));
            if (!_wholeFromEnv) _whole = Rt.View.GetInt(WholeKey, 0) != 0;
            PanelManager.Register(Panel.Instance);
        });
        Event.AddListener<OverlayLoadedEvent>(_ => { _plan = null; _view = null; });
        Event.AddListener<KeyboardEvent>(e =>
        {
            if (e.Key != (int)Key.N || !e.Pressed || e.Repeat || _corner == Off) return;
            if (!PopupManager.AnyOpen && !MouseLook.Game.TextEditing()) _hidden = !_hidden;
        });
    }

    // ---- the game's thread ----------------------------------------------------------

    /// <summary>A world frame has been drawn (the end of stage 15, never a menu's pass).</summary>
    public static void WorldDrawn(IMemory m)
    {
        if (_corner == Off || _hidden) return;
        if (m.ReadU16(MaxHp) == 0 || m.ReadU16(AreaLoading) != 0) { _view = null; return; }

        long now = Environment.TickCount64;
        int x = (int)m.ReadU32(PosX), z = (int)m.ReadU32(PosZ);
        if (Due(m, now, x / FloorPlan.TileUnits, z / FloorPlan.TileUnits))
            ReadPlan(m, now, x / FloorPlan.TileUnits, z / FloorPlan.TileUnits);

        _view = _plan == null ? null
            : new View(_plan, x / (float)FloorPlan.TileUnits, z / (float)FloorPlan.TileUnits, (short)m.ReadU16(Yaw), now);
        if (_probe > 0) Tally();
        if (_probe > 0 && now - _probedAt >= 1000) Probe(now);
    }

    static bool Due(IMemory m, long now, int tileX, int tileZ)
    {
        if (m.ReadU8(Area) != _planArea || _whole != _planWhole || now - _readAt >= ReadEveryMs) return true;
        return _plan is { } p && (Math.Abs(tileX - p.X0 - Size / 2) >= Margin || Math.Abs(tileZ - p.Z0 - Size / 2) >= Margin);
    }

    static void ReadPlan(IMemory m, long now, int tileX, int tileZ)
    {
        int area = m.ReadU8(Area);
        if (area != _planArea || !_planned) _planned = FloorPlan.Exists(m);
        (_planArea, _planWhole, _readAt) = (area, _whole, now);
        if (!_planned) { _plan = null; return; }

        int x0 = tileX - Size / 2, z0 = tileZ - Size / 2;
        var tiles = FloorPlan.Read(m, area, x0, z0, Size, _whole);
        _plan = new Plan(x0, z0, tiles, SavePoints(m, x0, z0, tiles));
    }

    /// <summary>The save points on the tiles shown.</summary>
    static (int X, int Z)[] SavePoints(IMemory m, int x0, int z0, FloorPlan.Wall[]?[] tiles)
    {
        var found = new List<(int, int)>();
        for (uint i = 0; i < ObjectCount; i++)
        {
            uint record = Objects + i * ObjectBytes;
            uint definition = m.ReadU16(record + 6);
            if (definition == 0xFF || m.ReadU8(Definitions + definition * DefinitionBytes) != SavePoint) continue;
            int x = (int)m.ReadU32(record + 0x14) / FloorPlan.TileUnits, z = (int)m.ReadU32(record + 0x1C) / FloorPlan.TileUnits;
            if ((uint)(x - x0) < Size && (uint)(z - z0) < Size && tiles[(z - z0) * Size + x - x0] != null) found.Add((x, z));
        }
        return [.. found];
    }

    static void Probe(long now)
    {
        _probedAt = now;
        Console.WriteLine(_plan is not { } p ? $"[KF3] minimap: area {_planArea} has no plan"
            : $"[KF3] minimap: area {_planArea}, {p.Tiles.Count(t => t != null)} tiles known of {p.Tiles.Length}, " +
              $"{p.Tiles.Sum(t => t?.Length ?? 0)} walls, {p.Saves.Length} save points, " +
              $"{_onFloor} frames on floor, {_inWall} in a wall, {_offPlan} off the plan");
        _onFloor = _inWall = _offPlan = 0;
        if (_probe > 1 && _plan is { } plan)
            for (int line = Size * 4 - 1; line >= 0; line--)
                Console.WriteLine("[KF3] minimap: " + string.Concat(Enumerable.Range(0, Size * 4).Select(c => Glyph(plan, c, line))));
    }

    /// <summary>What is drawn under the player: anything but floor means the plan is wrong.</summary>
    static void Tally()
    {
        if (_view is not { } v) return;
        char under = Glyph(v.Plan, (int)((v.X - v.Plan.X0) * 4), (int)((v.Z - v.Plan.Z0) * 4));
        if (under == '.') _onFloor++;
        else if (under == '#') _inWall++;
        else _offPlan++;
    }

    /// <summary>A quarter of a tile in text: blank unknown, '.' floor, '#' wall.</summary>
    static char Glyph(Plan plan, int column, int line)
    {
        if (plan.Tiles[line / 4 * Size + column / 4] is not { } walls) return ' ';
        int x = column % 4 * 2, z = line % 4 * 2;
        return walls.Any(w => x >= w.X0 && x < w.X1 && z >= w.Z0 && z < w.Z1) ? '#' : '.';
    }

    // ---- the host's thread ------------------------------------------------------------

    sealed class Panel : IFloatingPanel
    {
        public static readonly Panel Instance = new();

        const float ShareOfHeight = 0.26f, MarginShare = 0.02f;
        const float Opacity = 0.85f;

        // The slate board, ink and brass of the game's own map.
        static readonly uint _board = Colour(0.10f, 0.14f, 0.10f, 0.55f), _floor = Colour(0.30f, 0.41f, 0.30f, 1f),
            _ink = Colour(0.055f, 0.10f, 0.055f, 1f), _frame = Colour(0.48f, 0.55f, 0.50f, 1f),
            _player = Colour(0.97f, 0.62f, 0.50f, 1f), _save = Colour(1f, 1f, 1f, 1f);

        public string Name => "kf3minimap";

        public bool IsOpen
        {
            get => _corner != Off && !_hidden && _view is { } v && Environment.TickCount64 - v.AtMs < StaleMs;
            set { }
        }

        public void Draw()
        {
            if (_view is not { } view) return;
            var screen = ImGui.GetMainViewport();
            float side = MathF.Round(screen.WorkSize.Y * ShareOfHeight), gap = screen.WorkSize.Y * MarginShare;
            int corner = _corner;
            var at = screen.WorkPos + new Vector2(
                corner is TopLeft or BottomLeft ? gap : screen.WorkSize.X - side - gap,
                corner is TopLeft or TopRight ? gap : screen.WorkSize.Y - side - gap);

            ImGui.SetNextWindowPos(at);
            ImGui.SetNextWindowSize(new Vector2(side, side));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            if (ImGui.Begin("##kf3minimap", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav |
                                           ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoSavedSettings |
                                           ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoBackground))
                DrawMap(ImGui.GetWindowDrawList(), at, side, view);
            ImGui.End();
            ImGui.PopStyleVar();
        }

        static void DrawMap(ImDrawListPtr list, Vector2 at, float side, View view)
        {
            var end = at + new Vector2(side, side);
            float tile = side / (Reach * 2 + 1);
            var middle = at + new Vector2(side, side) * 0.5f;
            // North is up: the world's Z grows away from a player at yaw 0.
            Vector2 Place(float x, float z) => middle + new Vector2(x - view.X, view.Z - z) * tile;

            list.AddRectFilled(at, end, _board);
            list.PushClipRect(at, end, true);
            var plan = view.Plan;
            for (int row = 0; row < Size; row++)
                for (int column = 0; column < Size; column++)
                {
                    if (plan.Tiles[row * Size + column] is not { } walls) continue;
                    int x = plan.X0 + column, z = plan.Z0 + row;
                    list.AddRectFilled(Place(x, z + 1), Place(x + 1, z), _floor);
                    foreach (var w in walls)
                        list.AddRectFilled(Place(x + w.X0 / (float)FloorPlan.Samples, z + w.Z1 / (float)FloorPlan.Samples),
                                           Place(x + w.X1 / (float)FloorPlan.Samples, z + w.Z0 / (float)FloorPlan.Samples), _ink);
                }
            foreach (var (x, z) in plan.Saves) DrawSave(list, Place(x + 0.5f, z + 0.5f), tile);
            DrawPlayer(list, middle, tile, view.Yaw);
            list.PopClipRect();
            list.AddRect(at, end, _frame, 0f, ImDrawFlags.None, MathF.Max(1f, side / 110f));
        }

        static void DrawSave(ImDrawListPtr list, Vector2 p, float tile)
        {
            float r = MathF.Max(3f, tile * 0.45f);
            Diamond(r * 1.5f, _ink);
            Diamond(r, _save);

            void Diamond(float s, uint colour) => list.AddQuadFilled(p + new Vector2(0, -s), p + new Vector2(s, 0),
                                                                     p + new Vector2(0, s), p + new Vector2(-s, 0), colour);
        }

        /// <summary>An arrow in the nearest eighth of a turn, as the game's own map points.</summary>
        static void DrawPlayer(ImDrawListPtr list, Vector2 p, float tile, int yaw)
        {
            float turn = ((yaw & 0xFFF) + 256 >> 9) * MathF.PI / 4f;   // yaw grows to the left
            var ahead = new Vector2(-MathF.Sin(turn), -MathF.Cos(turn));
            var right = new Vector2(-ahead.Y, ahead.X);
            Arrow(MathF.Max(7f, tile * 1.05f), _ink);
            Arrow(MathF.Max(5f, tile * 0.8f), _player);

            void Arrow(float s, uint colour)
            {
                var back = p - ahead * s * 0.35f;
                list.AddTriangleFilled(p + ahead * s, back, p - ahead * s * 0.8f + right * s * 0.7f, colour);
                list.AddTriangleFilled(p + ahead * s, p - ahead * s * 0.8f - right * s * 0.7f, back, colour);
            }
        }

        static uint Colour(float r, float g, float b, float a) =>
            ImGui.ColorConvertFloat4ToU32(new Vector4(r, g, b, a * Opacity));
    }
}
