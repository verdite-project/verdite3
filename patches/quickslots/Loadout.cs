using RecompOne.Runtime.Memory;

namespace Kf3.QuickSlots;

/// <summary>What one quick slot holds: a spell, an item, or nothing.</summary>
readonly record struct Held(byte Spell, byte Item)
{
    public const byte None = 0xFF;
    public static readonly Held Nothing = new(None, None);
    public bool IsEmpty => Spell == None && Item == None;
}

/// <summary>A hand's two slots. One is out, and what it holds is the game's to say (the
/// equipped weapon, the attack spell); this keeps which one that is and what the other holds.</summary>
readonly record struct Hand(int Out, byte Away)
{
    public static readonly Hand Empty = new(0, Held.None);

    public byte InSlot(int slot, byte outId) => slot == Out ? outId : Away;

    /// <summary>The hand once <paramref name="id"/> is put in <paramref name="slot"/>, and whether the
    /// game has to take it up (the slot is the one out).</summary>
    public (Hand Hand, bool TakeUp) Put(int slot, byte id, byte outId)
    {
        if (slot == Out) return (id != Held.None && id == Away ? this with { Away = outId } : this, true);
        if (id != Held.None && id == outId) return (this with { Out = slot }, false);   // what is out moves over
        return (this with { Away = id }, false);
    }

    /// <summary>The hand with its other slot out; <paramref name="outId"/> is put away.</summary>
    public Hand Swapped(byte outId) => new(1 - Out, outId);
}

/// <summary>
/// What the quick slots hold beyond the game's own memory: each hand's slot that is put away,
/// the five slots' contents, and which is current. The current slot's contents are always the
/// game's own Select slot, which is read back into here (<see cref="Current"/> holds a copy),
/// so the game's own screens and its card save go on working with it.
///
/// The game's thread. Kept in save states and beside the card saves as the same bytes.
/// </summary>
sealed class Loadout
{
    public const int Slots = 5;
    const int Spells = 31, Items = 150;          // the game's name tables
    const int Bytes = 5 + Slots * 2;

    public Hand Weapon = Hand.Empty, Magic = Hand.Empty;
    readonly Held[] _slots = Enumerable.Repeat(Held.Nothing, Slots).ToArray();

    public int Index { get; private set; }
    public Held Current => _slots[Index];

    public Held this[int slot]
    {
        get => _slots[slot];
        set => _slots[slot] = value;
    }

    public void Choose(int slot) => Index = Math.Clamp(slot, 0, Slots - 1);

    public void Clear()
    {
        (Weapon, Magic, Index) = (Hand.Empty, Hand.Empty, 0);
        Array.Fill(_slots, Held.Nothing);
    }

    /// <summary>Nothing here that the game's own memory does not say.</summary>
    public bool IsPlain => Weapon == Hand.Empty && Magic == Hand.Empty && Index == 0 && _slots.Skip(1).All(s => s.IsEmpty);

    /// <summary>The next slot that holds something, <paramref name="steps"/> along, or the
    /// current one when no other does.</summary>
    public int Step(int steps)
    {
        int at = Index;
        for (int n = Math.Abs(steps); n > 0; n--)
            for (int k = 1; k <= Slots; k++)
            {
                int next = ((at + Math.Sign(steps) * k) % Slots + Slots) % Slots;
                if (_slots[next].IsEmpty) continue;
                at = next;
                break;
            }
        return at;
    }

    public byte[] ToBytes()
    {
        var b = new List<byte>(Bytes) { (byte)Weapon.Out, Weapon.Away, (byte)Magic.Out, Magic.Away, (byte)Index };
        foreach (var s in _slots) { b.Add(s.Spell); b.Add(s.Item); }
        return [.. b];
    }

    /// <summary>False, and nothing changed, when the bytes are not a loadout's. An id no spell
    /// or item has is taken as nothing.</summary>
    public bool FromBytes(ReadOnlySpan<byte> b)
    {
        if (b.Length != Bytes || b[4] >= Slots) return false;
        Weapon = new Hand(b[0] & 1, Known(b[1], Items));
        Magic = new Hand(b[2] & 1, Known(b[3], Spells));
        Index = b[4];
        for (int i = 0; i < Slots; i++)
        {
            byte spell = Known(b[5 + i * 2], Spells);
            _slots[i] = new Held(spell, spell == Held.None ? Known(b[6 + i * 2], Items) : Held.None);
        }
        return true;
    }

    static byte Known(byte id, int count) => id < count ? id : Held.None;
}
