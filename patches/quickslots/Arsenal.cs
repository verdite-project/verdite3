using RecompOne.Runtime.Context;
using RecompOne.Runtime.Memory;
using Game = Recompiled.KingsField3_game;

namespace Kf3.QuickSlots;

/// <summary>
/// The game's side of the quick slots: what is equipped, what is carried, and its own
/// routines for changing either. Every change goes through those routines, since they load
/// what goes with it: a weapon's model and sounds, a spell's sounds.
///
/// A change is asked for only when <see cref="CanSwapWeapon"/> or <see cref="CanSetSlot"/>
/// says the disc is free: the routines read it or queue a read, and wait for one under way.
/// The game's thread. Addresses are in "Quick slots" in docs/QUICK_SLOTS.md.
/// </summary>
static class Arsenal
{
    public const uint EquipWeapon = 0x8002BDC0, SetMagic = 0x8002B928;     // (id)
    public const uint SetSlotSpell = 0x8002BA38, SetSlotItem = 0x8002BB5C; // (id); each clears the other's

    const uint Weapon = 0x801B25AF, Magic = 0x801B25AB, SlotSpell = 0x801B25AC, SlotItem = 0x801B25AD;
    const uint Inventory = 0x800C85E8;          // u8 a count an item id
    const uint ItemNames = 0x8007F620, SpellNames = 0x80080430, TakeOff = 0x8007F230 + 11 * NameBytes;
    public const int NameBytes = 24;

    const uint SwingClock = 0x801B25A4;         // s16, -1 idle
    const uint AreaLoading = 0x8018FAD4;        // s16
    const uint NextRequest = 0x801C1724, ThisRequest = 0x801C1728;   // into the disc queue; a request's first byte is its kind
    const uint SoundSlots = 0x801B248C, SoundSlotBytes = 8, SoundState = 4;
    const uint SlotSpellSounds = 1, WeaponSounds = 8, MagicSounds = 0;
    const ushort Loading = 3;
    const uint NowhereRa = 0x8001FFF4;

    public static byte WeaponId(IMemory m) => m.ReadU8(Weapon);
    public static byte MagicId(IMemory m) => m.ReadU8(Magic);
    public static Held Slot(IMemory m) => new(m.ReadU8(SlotSpell), m.ReadU8(SlotSpell) == Held.None ? m.ReadU8(SlotItem) : Held.None);
    public static int Carried(IMemory m, byte item) => m.ReadU8(Inventory + item);

    /// <summary>A name's glyphs, as the menu font has them, without the end mark.</summary>
    public static byte[] Name(IMemory m, Held what)
    {
        uint at = what.Spell != Held.None ? SpellNames + what.Spell * (uint)NameBytes
                : what.Item != Held.None ? ItemNames + what.Item * (uint)NameBytes : TakeOff;
        var b = new List<byte>(NameBytes);
        for (uint i = 0; i < NameBytes - 1 && m.ReadU8(at + i) is var g && g != MenuFont.End; i++) b.Add(g);
        return [.. b];
    }

    static bool DiscIdle(IMemory m) =>
        m.ReadU32(NextRequest) == m.ReadU32(ThisRequest) && m.ReadU8(m.ReadU32(ThisRequest)) == 0 && m.ReadU16(AreaLoading) == 0;

    static bool SoundsSettled(IMemory m, uint slot) => m.ReadU16(SoundSlots + slot * SoundSlotBytes + SoundState) != Loading;

    /// <summary>Not in a swing, and nothing is being read.</summary>
    public static bool CanSwapWeapon(IMemory m) =>
        (short)m.ReadU16(SwingClock) == -1 && DiscIdle(m) && SoundsSettled(m, WeaponSounds);

    public static bool CanSetMagic(IMemory m) => DiscIdle(m) && SoundsSettled(m, MagicSounds);
    public static bool CanSetSlot(IMemory m) => DiscIdle(m) && SoundsSettled(m, SlotSpellSounds);

    /// <summary>The slot's spell has its sounds, so it can be cast and heard.</summary>
    public static bool SlotReady(IMemory m) => SoundsSettled(m, SlotSpellSounds);

    public static void TakeUpWeapon(CpuContext c, IMemory m, byte id) => Call(c, m, Game.func_8002BDC0, id);
    public static void TakeUpMagic(CpuContext c, IMemory m, byte id) => Call(c, m, Game.func_8002B928, id);

    public static void SetSlot(CpuContext c, IMemory m, Held what)
    {
        Call(c, m, Game.func_8002BA38, what.Spell);
        Call(c, m, Game.func_8002BB5C, what.Item);
    }

    /// <summary>One of the menu's sounds: 0xC its cursor, 0xE its cancel.</summary>
    public static void Sound(CpuContext c, IMemory m, uint id) => Call(c, m, Game.func_8002792C, id);

    static void Call(CpuContext c, IMemory m, Action<CpuContext, IMemory> routine, uint a0)
    {
        var before = c.Snapshot();
        try
        {
            c.SP -= 0x80;
            c.A0 = a0;
            c.RA = NowhereRa;
            routine(c, m);
        }
        finally { c.Restore(before); }
    }
}
