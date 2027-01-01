using RecompOne.Runtime.Memory;

namespace Kf3;

/// <summary>
/// The area's map as the game holds it, for drawing: which tiles have a floor, the walls
/// its collision test would stop the player at, and the rooms its own record says were
/// entered. Reads only, on the game's thread. See docs/MINIMAP.md.
/// </summary>
static class FloorPlan
{
    public const int Span = 80;              // tiles a side
    public const int TileUnits = 2048;
    public const int Samples = 8;            // wall samples a tile's side

    const uint Map = 0x801D4464;             // 80x80 of two five-byte layers, [z][x]
    const int TileBytes = 10;
    const uint Shapes = Map + 0x10000;       // u16 offsets by shape id, then their records
    const int ShapeBytes = 0x2000;
    const uint PlayerLayer = 0x801B2644;     // u16, 0 or 5: the layer the player is on

    const uint Rooms = 0x801BA6FC;           // 160 of {x, y, w, h} in half tiles, the area's
    const uint Entered = 0x801B56CC;         // 20 bytes an area: a bit a room, saved on the card
    const uint Walked = 0x801B594C;          // [x][z / 8]: tiles stepped on since the area loaded
    const int RoomCount = 160;

    const int UndrawnModel = 240;

    /// <summary>A wall lower than this over the floor is a step, and one that starts higher
    /// than this is over the player's head.</summary>
    const int StepHeight = 512, HeadHeight = 1700;

    /// <summary>How near a walked tile one outside every room is shown: no record of it is kept.</summary>
    const int WalkedReach = 2;

    /// <summary>A wall's share of a tile, in samples: [X0, X1) by [Z0, Z1), Z growing north.</summary>
    public readonly record struct Wall(byte X0, byte Z0, byte X1, byte Z1);

    static readonly Dictionary<int, Wall[]> _walls = [];   // by shape and quarter turns
    static int _wallsArea = -1;
    static readonly bool[] _known = new bool[Span * Span];

    /// <summary>Whether the loaded area has a plan: the two "Seath's Space" areas are open
    /// ground with no rooms, and the game's own map puts the player in their middle.</summary>
    public static bool Exists(IMemory m)
    {
        for (uint i = 0; i < RoomCount; i++)
            if (m.ReadU32(Rooms + i * 4) >> 16 != 0) return true;
        return false;
    }

    /// <summary>The square of <paramref name="size"/> tiles from (x0, z0): null where
    /// nothing is known or nothing is there, else the tile's walls.</summary>
    public static Wall[]?[] Read(IMemory m, int area, int x0, int z0, int size, bool everything)
    {
        if (area != _wallsArea) { _walls.Clear(); _wallsArea = area; }
        uint layer = m.ReadU16(PlayerLayer) == 0 ? 0u : 5u;
        if (!everything) ReadKnown(m, area);

        var tiles = new Wall[]?[size * size];
        for (int z = Math.Max(z0, 0); z < Math.Min(z0 + size, Span); z++)
            for (int x = Math.Max(x0, 0); x < Math.Min(x0 + size, Span); x++)
            {
                if (!everything && !_known[z * Span + x]) continue;
                uint tile = Map + (uint)((z * Span + x) * TileBytes) + layer;
                if (m.ReadU8(tile) >= UndrawnModel) continue;
                tiles[(z - z0) * size + x - x0] = WallsOf(m, m.ReadU8(tile + 3), m.ReadU8(tile + 2) & 3);
            }
        return tiles;
    }

    // ---- what has been explored ---------------------------------------------------

    /// <summary>The rooms entered, as PIXY'S MAP shows them, and the one being walked,
    /// which the game adds to its record only when the area is left or the map opened.</summary>
    static void ReadKnown(IMemory m, int area)
    {
        Array.Clear(_known);
        Span<bool> inRoom = stackalloc bool[Span * Span];
        for (int i = 0; i < RoomCount; i++)
        {
            uint room = m.ReadU32(Rooms + (uint)(i * 4));
            int x0 = (int)(room & 0xFF) / 2, z0 = (int)(room >> 8 & 0xFF) / 2;
            int x1 = Math.Min(x0 + (int)(room >> 16 & 0xFF) / 2, Span), z1 = Math.Min(z0 + (int)(room >> 24) / 2, Span);
            bool entered = (m.ReadU8(Entered + (uint)(area * 20 + i / 8)) >> (7 - i % 8) & 1) != 0
                           || AnyWalked(m, x0, z0, x1, z1);
            for (int z = z0; z < z1; z++)
                for (int x = x0; x < x1; x++)
                {
                    inRoom[z * Span + x] = true;
                    if (entered) _known[z * Span + x] = true;
                }
        }

        for (int z = 0; z < Span; z++)
            for (int x = 0; x < Span; x++)
                if (!inRoom[z * Span + x])
                    _known[z * Span + x] = AnyWalked(m, Math.Max(x - WalkedReach, 0), Math.Max(z - WalkedReach, 0),
                                                     Math.Min(x + WalkedReach + 1, Span), Math.Min(z + WalkedReach + 1, Span));
    }

    static bool AnyWalked(IMemory m, int x0, int z0, int x1, int z1)
    {
        for (int x = x0; x < x1; x++)
            for (int z = z0; z < z1; z++)
                if ((m.ReadU8(Walked + (uint)(x * (Span / 8) + z / 8)) >> (7 - z % 8) & 1) != 0) return true;
        return false;
    }

    // ---- walls, from the collision shapes ------------------------------------------

    static Wall[] WallsOf(IMemory m, int shape, int turns)
    {
        int key = shape * 4 + turns;
        if (!_walls.TryGetValue(key, out var walls)) _walls[key] = walls = Merge(Blocked(m, shape, turns));
        return walls;
    }

    /// <summary>How many halfwords follow each record's type, as the game's collision test steps them;
    /// -1 ends the reading (0x31 is stepped only when a wall was hit, 0x40 goes to the other layer).</summary>
    static int Operands(int type) => type switch
    {
        0x10 or 0x17 or 0x18 or 0x19 => 1,
        0x11 => 2,
        0x20 or 0x21 or 0x22 or 0x23 or 0x33 or 0x34 => 4,
        0x24 => 5,
        0x30 or 0x32 or 0x35 => 6,
        0x25 => 7,
        _ => -1,
    };

    /// <summary>A bit a sample, row by row from the south-west, set where a wall stands.</summary>
    static ulong Blocked(IMemory m, int shape, int turns)
    {
        ulong blocked = 0;
        int at = m.ReadU16(Shapes + (uint)(shape * 2));
        short Word(int halfword) => at + halfword * 2 + 1 < ShapeBytes ? (short)m.ReadU16(Shapes + (uint)(at + halfword * 2)) : (short)0;

        int count = Math.Clamp((int)Word(1), 0, 32), p = 2, ground = 0;
        for (; count > 0; count--)
        {
            int type = Word(p++), operands = Operands(type);
            if (operands < 0) break;
            if (type == 0x10) ground = Math.Min(ground, Word(p));
            if (type is >= 0x20 and <= 0x25)
            {
                var (d0, d1, d2, d3) = (Word(p), Word(p + 1), Word(p + 2), Word(p + 3));
                // The last three operands: where the wall starts, its top, and its own turn.
                int bottom = Word(p + operands - 3), top = Word(p + operands - 2), rot = turns + Word(p + operands - 1) & 3;
                if (top < ground - StepHeight && bottom > ground - HeadHeight)
                    for (int i = 0; i < Samples * Samples; i++)
                        if (Inside(type, rot, Centre(i % Samples), Centre(i / Samples), d0, d1, d2, d3)) blocked |= 1UL << i;
            }
            p += operands;
        }
        return blocked;
    }

    static int Centre(int sample) => (2 * sample + 1) * TileUnits / (2 * Samples);

    /// <summary>The game's own test of a point against each wall record, turned back to the
    /// record's first facing: one side, two sides, a corner, a diagonal, a band, a block.</summary>
    static bool Inside(int type, int rot, int x, int z, int a, int b, int c, int d)
    {
        (x, z) = rot switch
        {
            0 => (x, z),
            1 => (TileUnits - z, x),
            2 => (TileUnits - x, TileUnits - z),
            _ => (z, TileUnits - x),
        };
        return type switch
        {
            0x20 => x <= a,
            0x21 => x <= a || z >= TileUnits - a,
            0x22 => x <= a && z >= TileUnits - a,
            0x23 => x - z <= a - TileUnits,
            0x24 => x >= a && x <= b,
            _ => (x <= b || z >= c) && x >= a && z <= d,
        };
    }

    /// <summary>The samples as few rectangles: runs along a row, then equal rows joined.</summary>
    static Wall[] Merge(ulong blocked)
    {
        if (blocked == 0) return [];
        var walls = new List<Wall>();
        for (byte z = 0; z < Samples; z++)
            for (byte x = 0; x < Samples; x++)
            {
                if ((blocked >> (z * Samples + x) & 1) == 0) continue;
                byte x1 = x;
                while (x1 < Samples && (blocked >> (z * Samples + x1) & 1) != 0) x1++;
                ulong run = ((1UL << (x1 - x)) - 1) << x;
                byte z1 = z;
                while (z1 < Samples && (blocked >> (z1 * Samples) & run) == run) { blocked &= ~(run << (z1 * Samples)); z1++; }
                walls.Add(new Wall(x, z, x1, z1));
            }
        return [.. walls];
    }
}
