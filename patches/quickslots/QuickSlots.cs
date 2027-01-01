using System.Globalization;
using System.Reflection;
using Kf3.SaveStates;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Memory;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.State;
using Rt = RecompOne.Runtime.Runtime;

namespace Kf3.QuickSlots;

/// <summary>
/// Two weapons, two attack spells and five slots for a spell or an item, all at hand without
/// the menu. Verdite2's Shortcuts on this game. Off until chosen:
///
///     KF3_QUICKSLOTS=0..3      off; on with the game's buttons; R1 and L1 attack and cast;
///                              R2 and L2 do
///     KF3_QUICKSLOTS_FADE=0|1  the cards fade when nothing has changed for a while
///     KF3_QUICKSLOTS_PROBE=1   a line for each swap, step, use and assignment
///
/// The game has one such slot, the equipment menu's last row, used with Select. The current
/// quick slot <i>is</i> that one: stepping to another puts its contents there through the game's
/// own routines, so Select, the cast, the item's use and their rules are all the game's. What
/// is put away is in <see cref="Loadout"/>, which save states and the card saves keep.
///
/// Everything here runs on the game's thread, in the player's tick (<see cref="BeforeActions"/>)
/// or in a menu page's own setters. See docs/QUICK_SLOTS.md.
/// </summary>
static class QuickSlots
{
    public const string ModeKey = "kf3.quickslots", FadeKey = "kf3.quickslots.fade";
    public const int Off = 0, OriginalPad = 1, ShoulderPad = 2, TriggerPad = 3;

    // ---- the game's routines hooked, and the callers told apart by their return addresses ----
    const uint PlayerActions = 0x8002FE1C;
    const uint NewCharacter = 0x8002B468, CardLoad = 0x8002860C, CardSave = 0x80028750;
    const uint WeaponPage = 0x8001CFE8, MagicPage = 0x8001D378, SlotPageSpell = 0x8001D73C, SlotPageItem = 0x8001D754;

    const uint SelectMask = 0x80081880;            // u16, the button that uses the slot
    const uint PadNow = 0x801B265C, PadBefore = 0x801B265E;
    const uint MaxHp = 0x801B24FA;                 // u16, 0 with no character
    const uint CursorSound = 0xC, CancelSound = 0xE;

    /// <summary>Longer than this between two player ticks, and a menu or a scene was between them.</summary>
    const long AwayMs = 250;
    /// <summary>Ticks a use waits for its spell's sounds before it is dropped.</summary>
    const int UseWaits = 30;

    static readonly Loadout _loadout = new();      // in save states (InStates)

    static volatile int _mode;
    static bool _modeFromEnv, _fadeFromEnv, _probe;
    static volatile bool _fade = true;

    /// <summary>Asked for and not yet possible: a swing has to end, or a read.</summary>
    /// <param name="ToSlot">The slot to step to, or <see cref="NoSlot"/>.</param>
    /// <param name="UseIn">Ticks left to start a use in, 0 when none is wanted.</param>
    readonly record struct Wanted(bool Weapon, bool Magic, int ToSlot, int UseIn)
    {
        public const int NoSlot = 0xFF;
        public static readonly Wanted Nothing = new(false, false, NoSlot, 0);

        public byte[] ToBytes() => [(byte)(Weapon ? 1 : 0), (byte)(Magic ? 1 : 0), (byte)ToSlot, (byte)UseIn];

        public static Wanted FromBytes(ReadOnlySpan<byte> b) =>
            new(b[0] != 0, b[1] != 0, b[2] < Loadout.Slots ? b[2] : NoSlot, Math.Min((int)b[3], UseWaits));

        public static int Size => 4;
    }

    static Wanted _wanted = Wanted.Nothing;        // in save states (InStates)
    [Remembered] static long _lastTickMs;

    // Select pressed on the player's behalf, for the length of one call.
    [Remembered] static bool _pressing;
    [Remembered] static ushort _padNow, _padBefore;

    [Remembered] static bool _spellGiven;          // the slot page's spell setter has done the item setter's work
    static readonly int[] _lastAsked = new int[3]; // the row each question opens on

    public static int Mode => _mode;
    public static bool Fades => _fade;
    static bool Live => _mode != Off;

    public static void SetFade(bool on) => _fade = on;

    public static void SetMode(int mode)
    {
        _mode = Math.Clamp(mode, Off, TriggerPad);
        PadSlots.Scheme = _mode switch
        {
            ShoulderPad => PadScheme.Shoulders,
            TriggerPad => PadScheme.Triggers,
            _ => PadScheme.Original,
        };
    }

    public static void Configure(string? mode, string? fade, string? probe)
    {
        if (int.TryParse(mode, CultureInfo.InvariantCulture, out int m)) { SetMode(m); _modeFromEnv = true; }
        if (fade is "0" or "1") { _fade = fade == "1"; _fadeFromEnv = true; }
        _probe = probe == "1";
    }

    public static void Install()
    {
        Event.AddListener<RuntimeReadyEvent>(_ =>
        {
            if (!_modeFromEnv) SetMode(Rt.View.GetInt(ModeKey, Off));
            if (!_fadeFromEnv) _fade = Rt.View.GetInt(FadeKey, 1) != 0;
            SlotKeys.Read(Rt.View);
        });
        PadSlots.Install();
        SlotKeys.Install();
        Cards.Install();
        SaveStates.SaveStates.Register(new InStates());
        AgentServer.FastVerbs["quick"] = Ask;
        HookAttach.OnOverlayLoad("quick slots", Attach, "The quick slots will do nothing. See docs/QUICK_SLOTS.md.");
    }

    // ---- hooks ----------------------------------------------------------------------------

    static readonly ModInfo _self = new()
    {
        Id = "kf3.quickslots", Name = "Quick slots", Version = "1.0",
        Description = "Two weapons, two attack spells and five slots for spells and items.",
    };

    static readonly (uint At, string? Before, string? After)[] Hooks =
    [
        (PlayerActions, nameof(BeforeActions), nameof(AfterActions)),
        (Arsenal.EquipWeapon, nameof(BeforeEquipWeapon), null),
        (Arsenal.SetMagic, nameof(BeforeSetMagic), null),
        (Arsenal.SetSlotSpell, nameof(BeforeSetSlotSpell), null),
        (Arsenal.SetSlotItem, nameof(BeforeSetSlotItem), null),
        (NewCharacter, nameof(BeforeNewCharacter), null),
        (CardLoad, nameof(BeforeCardLoad), nameof(AfterCardLoad)),
        (CardSave, null, nameof(AfterCardSave)),
    ];

    static bool Attach()
    {
        SymbolRegistry.Build();
        var routines = Hooks.Select(h => SymbolRegistry.Resolve("game", null, h.At)).ToArray();
        if (routines.Any(r => r == null)) return false;
        for (int i = 0; i < Hooks.Length; i++)
        {
            bool ok = (Hooks[i].Before is not { } before || HookManager.AddPre(_self, routines[i]!, Own(before)))
                      && (Hooks[i].After is not { } after || HookManager.AddPost(_self, routines[i]!, Own(after)));
            if (ok) continue;
            HookManager.RemoveMod(_self);          // all or none: half of them would lose what is put away
            return false;
        }
        HookManager.Commit();
        bool all = routines.All(r => HookAttach.Installed(r!));
        if (all) Console.WriteLine($"[KF3] quick slots: {(Live ? $"on, {PadSlots.Scheme} pad" : "off")}, {Hooks.Length} routines hooked");
        return all;
    }

    static MethodInfo Own(string name) => typeof(QuickSlots).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;

    // ---- the player's tick ------------------------------------------------------------------

    public static void BeforeActions(CpuContext c, IMemory m)
    {
        if (!Live || m.ReadU16(MaxHp) == 0) { Presses.Forget(); return; }

        long now = (long)GuestClock.NowMs;
        if (now - _lastTickMs > AwayMs) { Presses.Forget(); _wanted = _wanted with { UseIn = 0 }; }
        _lastTickMs = now;

        PadSlots.Rewrite(m);
        Reconcile(m);
        TakePresses(c, m);
        SwapHands(c, m);
        StepSlot(c, m);
        Use(m);
    }

    /// <summary>The current slot is whatever the game has in its own, and a hand does not keep
    /// a weapon that was sold or stored, nor the same thing twice.</summary>
    static void Reconcile(IMemory m)
    {
        _loadout[_loadout.Index] = Arsenal.Slot(m);
        byte weapon = _loadout.Weapon.Away, magic = _loadout.Magic.Away;
        if (weapon != Held.None && (Arsenal.Carried(m, weapon) == 0 || weapon == Arsenal.WeaponId(m)))
            _loadout.Weapon = _loadout.Weapon with { Away = Held.None };
        if (magic != Held.None && magic == Arsenal.MagicId(m))
            _loadout.Magic = _loadout.Magic with { Away = Held.None };
    }

    static void TakePresses(CpuContext c, IMemory m)
    {
        if (Presses.Take(Press.SwapWeapon) > 0)
        {
            if (_loadout.Weapon.Away == Arsenal.WeaponId(m)) Refuse(c, m, Card.Weapon);   // nothing in either
            else _wanted = _wanted with { Weapon = true };
        }
        if (Presses.Take(Press.SwapMagic) > 0)
        {
            if (_loadout.Magic.Away == Arsenal.MagicId(m)) Refuse(c, m, Card.Magic);
            else _wanted = _wanted with { Magic = true };
        }

        int steps = Presses.Take(Press.Next) - Presses.Take(Press.Previous);
        if (steps != 0)
        {
            int to = _loadout.Step(steps);
            if (to == _loadout.Index) Refuse(c, m, Card.Slot);
            else _wanted = _wanted with { ToSlot = to };
        }

        if (Presses.Take(Press.Use) > 0 || SelectPressed(m)) AskUse(c, m, _wanted.ToSlot != Wanted.NoSlot ? _wanted.ToSlot : _loadout.Index);
        for (int i = 0; i < Loadout.Slots; i++)
            if (Presses.Take(Press.Slot1 + i) > 0) AskUse(c, m, i);
    }

    static void AskUse(CpuContext c, IMemory m, int slot)
    {
        if (_loadout[slot].IsEmpty) { Refuse(c, m, Card.Slot); return; }
        _wanted = _wanted with { ToSlot = slot != _loadout.Index ? slot : Wanted.NoSlot, UseIn = UseWaits };
    }

    static void SwapHands(CpuContext c, IMemory m)
    {
        if (_wanted.Weapon && Arsenal.CanSwapWeapon(m))
        {
            _wanted = _wanted with { Weapon = false };
            byte was = Arsenal.WeaponId(m), to = _loadout.Weapon.Away;
            Arsenal.TakeUpWeapon(c, m, to);
            _loadout.Weapon = _loadout.Weapon.Swapped(was);
            Changed(c, m, $"weapon {was:X2} -> {to:X2}, slot {_loadout.Weapon.Out + 1} out");
        }
        if (_wanted.Magic && Arsenal.CanSetMagic(m))
        {
            _wanted = _wanted with { Magic = false };
            byte was = Arsenal.MagicId(m), to = _loadout.Magic.Away;
            Arsenal.TakeUpMagic(c, m, to);
            _loadout.Magic = _loadout.Magic.Swapped(was);
            Changed(c, m, $"magic {was:X2} -> {to:X2}, slot {_loadout.Magic.Out + 1} out");
        }
    }

    static void StepSlot(CpuContext c, IMemory m)
    {
        if (_wanted.ToSlot == Wanted.NoSlot || !Arsenal.CanSetSlot(m)) return;
        _loadout.Choose(_wanted.ToSlot);
        _wanted = _wanted with { ToSlot = Wanted.NoSlot };
        Arsenal.SetSlot(c, m, _loadout.Current);
        Changed(c, m, $"slot {_loadout.Index + 1} current, {Describe(_loadout.Current)}");
    }

    /// <summary>Select newly pressed, by the game's own test, for the call about to run. Held
    /// back while the slot is changing, a real press too, or it would use the one before.</summary>
    static void Use(IMemory m)
    {
        if (_wanted.UseIn == 0) return;
        bool start = _wanted.ToSlot == Wanted.NoSlot && Arsenal.SlotReady(m);
        _wanted = _wanted with { UseIn = start ? 0 : _wanted.UseIn - 1 };
        if (start) Say($"slot {_loadout.Index + 1} used, {Describe(_loadout.Current)}");
        Cards.Wake();

        ushort select = m.ReadU16(SelectMask);
        (_padNow, _padBefore) = (m.ReadU16(PadNow), m.ReadU16(PadBefore));
        m.WriteU16(PadNow, (ushort)(start ? _padNow | select : _padNow & ~select));
        m.WriteU16(PadBefore, (ushort)(_padBefore & ~select));
        _pressing = true;
    }

    public static void AfterActions(CpuContext c, IMemory m)
    {
        if (!_pressing) return;
        _pressing = false;
        ushort select = m.ReadU16(SelectMask);
        m.WriteU16(PadNow, (ushort)(m.ReadU16(PadNow) & ~select | _padNow & select));
        m.WriteU16(PadBefore, (ushort)(m.ReadU16(PadBefore) & ~select | _padBefore & select));
    }

    static bool SelectPressed(IMemory m)
    {
        ushort select = m.ReadU16(SelectMask);
        return (m.ReadU16(PadNow) & select) != 0 && (m.ReadU16(PadBefore) & select) == 0;
    }

    static void Changed(CpuContext c, IMemory m, string what)
    {
        Arsenal.Sound(c, m, CursorSound);
        Cards.Wake();
        Say(what);
    }

    static void Refuse(CpuContext c, IMemory m, Card card)
    {
        Arsenal.Sound(c, m, CancelSound);
        Cards.Refused(card);
        Say($"{card}: nothing there");
    }

    // ---- a world frame is drawn (the end of stage 15, never a menu's pass) --------------------

    public static void WorldDrawn(IMemory m)
    {
        if (!Live || m.ReadU16(MaxHp) == 0) return;
        Cards.Show(m, _loadout);
    }

    // ---- the equipment menu: which slot is it for? ----------------------------------------------

    /// <summary>False skips the game's own equip: the weapon is put away, or the player backed out.</summary>
    public static bool BeforeEquipWeapon(CpuContext c, IMemory m)
    {
        if (!Live || c.RA != WeaponPage) return true;
        byte id = (byte)c.A0, worn = Arsenal.WeaponId(m);
        int slot = Question(c, m, 0, new Held(Held.None, id), "WEAPON",
            [.. Enumerable.Range(0, 2).Select(i => new Held(Held.None, _loadout.Weapon.InSlot(i, worn)))], _loadout.Weapon.Out);
        if (slot < 0) return false;
        (_loadout.Weapon, bool takeUp) = _loadout.Weapon.Put(slot, id, worn);
        return takeUp;
    }

    /// <summary>As <see cref="BeforeEquipWeapon"/>, for the attack spell.</summary>
    public static bool BeforeSetMagic(CpuContext c, IMemory m)
    {
        if (!Live || c.RA != MagicPage) return true;
        byte id = (byte)c.A0, readied = Arsenal.MagicId(m);
        int slot = Question(c, m, 1, new Held(id, Held.None), "MAGIC",
            [.. Enumerable.Range(0, 2).Select(i => new Held(_loadout.Magic.InSlot(i, readied), Held.None))], _loadout.Magic.Out);
        if (slot < 0) return false;
        (_loadout.Magic, bool takeUp) = _loadout.Magic.Put(slot, id, readied);
        return takeUp;
    }

    /// <summary>The page calls the spell's setter and then the item's, one of them with nothing.
    /// Whichever has something asks, and the slot is set from here.</summary>
    public static bool BeforeSetSlotSpell(CpuContext c, IMemory m)
    {
        if (!Live || c.RA != SlotPageSpell) return true;
        _spellGiven = (byte)c.A0 != Held.None;
        if (_spellGiven) Assign(c, m, new Held((byte)c.A0, Held.None));
        return false;
    }

    public static bool BeforeSetSlotItem(CpuContext c, IMemory m)
    {
        if (!Live || c.RA != SlotPageItem) return true;
        if (!_spellGiven) Assign(c, m, new Held(Held.None, (byte)c.A0));
        _spellGiven = false;
        return false;
    }

    static void Assign(CpuContext c, IMemory m, Held what)
    {
        Reconcile(m);
        int slot = Question(c, m, 2, what, "SLOT", [.. Enumerable.Range(0, Loadout.Slots).Select(i => _loadout[i])], _loadout.Index);
        if (slot < 0) return;
        _loadout[slot] = what;
        if (slot == _loadout.Index) Arsenal.SetSlot(c, m, what);
    }

    /// <summary>The slot chosen, or -1. Should asking fail, <paramref name="asBefore"/>: what
    /// the page would have done without this.</summary>
    static int Question(CpuContext c, IMemory m, int which, Held what, string label, Held[] holding, int asBefore)
    {
        try
        {
            int slot = WhichSlot.Ask(c, m, Arsenal.Name(m, what), label,
                [.. holding.Select(h => h.IsEmpty ? MenuFont.Encode("-") : Arsenal.Name(m, h))], _lastAsked[which]);
            if (slot >= 0) _lastAsked[which] = slot;
            Say($"{label} for {Describe(what)}: {(slot < 0 ? "backed out" : $"slot {slot + 1}")}");
            return slot;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            Console.Error.WriteLine($"[KF3] quick slots: could not ask which slot: {e}");
            return asBefore;
        }
    }

    // ---- a character made, saved and loaded ------------------------------------------------------

    public static void BeforeNewCharacter(CpuContext c, IMemory m) => Replace(() => _loadout.Clear());

    [Remembered] static int _cardSlot;

    public static void BeforeCardLoad(CpuContext c, IMemory m) => _cardSlot = (int)c.A0;

    public static void AfterCardLoad(CpuContext c, IMemory m)
    {
        if (c.V0 != 0) return;                     // nothing was loaded
        Replace(() => CardFile.Read(_cardSlot, _loadout));
        Say($"card slot {_cardSlot}: {Describe()}");
    }

    public static void AfterCardSave(CpuContext c, IMemory m)
    {
        if (c.V0 == 0) CardFile.Write(CardFile.LastSaved(m), _loadout);
    }

    static void Replace(Action change)
    {
        change();
        _wanted = Wanted.Nothing;
        Cards.Forget();
    }

    sealed class InStates : IStateCompanion
    {
        public string Name => "quickslots";
        public int Version => 1;
        public byte[] Capture() => [.. _wanted.ToBytes(), .. _loadout.ToBytes()];

        public void Restore(byte[]? data)
        {
            bool known = data is { } d && d.Length > Wanted.Size && _loadout.FromBytes(d.AsSpan(Wanted.Size));
            if (!known) _loadout.Clear();
            _wanted = known ? Wanted.FromBytes(data) : Wanted.Nothing;
            _lastTickMs = (long)GuestClock.NowMs;        // or what is wanted would look left over from a menu
            Cards.Forget();
        }
    }

    // ---- the shell's "quick" verb, and the scripted runs' step ------------------------------------

    static string Describe(Held h) => h.Spell != Held.None ? $"spell {h.Spell}" : h.Item != Held.None ? $"item {h.Item}" : "nothing";

    static string Describe() =>
        $"weapon {_loadout.Weapon.Out + 1} out, {_loadout.Weapon.Away:X2} away; magic {_loadout.Magic.Out + 1} out, {_loadout.Magic.Away:X2} away; " +
        $"slot {_loadout.Index + 1} of {string.Join(", ", Enumerable.Range(0, Loadout.Slots).Select(i => Describe(_loadout[i])))}";

    static void Say(string what)
    {
        if (_probe) Console.WriteLine($"[KF3] quick slots: {what}");
    }

    /// <summary><c>quick</c> the state; <c>quick swapweapon|swapmagic|next|previous|use|slot1..slot5</c>
    /// a press; <c>quick weapon=ID|magic=ID|slotN=spell:ID|slotN=item:ID</c> fills what is put away;
    /// <c>quick pad=Left,R1</c> holds buttons on a pad that is not there, <c>pad=</c> none.</summary>
    public static string Ask(string arg)
    {
        arg = arg.Trim();
        if (arg.Length > 0 && !(arg.Contains('=') ? Fill(arg) : Push(arg)))
            return "{\"ok\":false,\"error\":\"quick [swapweapon|swapmagic|next|previous|use|slot1..slot5|weapon=ID|magic=ID|slotN=spell:ID|slotN=item:ID|pad=Left,R1]\"}";
        return $"{{\"ok\":true,\"mode\":{_mode},\"state\":\"{Describe()}\",\"cards\":{Cards.Json}}}";
    }

    static bool Push(string name)
    {
        if (!Enum.TryParse<Press>(name, true, out var press) || !Enum.IsDefined(press)) return false;
        Presses.Add(press);
        return true;
    }

    static bool Fill(string arg)
    {
        var (name, value) = (arg[..arg.IndexOf('=')].ToLowerInvariant(), arg[(arg.IndexOf('=') + 1)..]);
        if (name == "pad") { PadSlots.Pretend(value.Split(',').Sum(b => AgentServer.ButtonBit(b))); return true; }
        if (!byte.TryParse(value[(value.IndexOf(':') + 1)..], CultureInfo.InvariantCulture, out byte id)) return false;
        if (name == "weapon") _loadout.Weapon = _loadout.Weapon with { Away = id };
        else if (name == "magic") _loadout.Magic = _loadout.Magic with { Away = id };
        else if (name.StartsWith("slot") && int.TryParse(name[4..], out int slot) && slot is >= 1 and <= Loadout.Slots)
            _loadout[slot - 1] = value.StartsWith("spell:") ? new Held(id, Held.None) : new Held(Held.None, id);
        else return false;
        return true;
    }
}
