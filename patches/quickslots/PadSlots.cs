using RecompOne.Runtime.Events;
using RecompOne.Runtime.Hardware;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Memory;

namespace Kf3.QuickSlots;

/// <summary>Which of the pad's buttons act in the world with the quick slots on.</summary>
public enum PadScheme
{
    /// <summary>The game's own, but for the d-pad.</summary>
    Original,
    /// <summary>R1 attacks, L1 casts, Square uses the current slot.</summary>
    Shoulders,
    /// <summary>R2 attacks, L2 casts, R1 examines (so does Cross), L1 uses the current slot.</summary>
    Triggers,
}

/// <summary>
/// The physical pad with the quick slots on. The d-pad swaps hands and steps the slots, and in
/// the other two schemes the shoulders take the game's verbs, as Verdite2's do. Only while the
/// player is in the world: the pad word is changed in the game's own copy, in its player tick,
/// so the menus, the keyboard and the mouse keep every button. A left stick pushed is not the
/// d-pad, though the default bindings put it on the same bits.
///
/// <see cref="Observe"/> runs wherever the runtime polls the pad; the rest on the game's thread.
/// </summary>
static class PadSlots
{
    // The game's masks, u16 an action, in its own byte order: it follows the in-game button page.
    const uint Masks = 0x80081868, PadNow = 0x801B265C;
    const uint Attack = 4, Cast = 6, Examine = 7;

    sealed record Layout((ushort Button, Press Press)[] Presses, ushort Taken, (ushort Button, uint Action)[] Given);

    const ushort Dpad = Controller.Up | Controller.Down | Controller.Left | Controller.Right;
    const ushort Shoulders = Controller.L1 | Controller.R1 | Controller.L2 | Controller.R2;

    static readonly (ushort, Press)[] DpadPresses =
    [
        (Controller.Right, Press.SwapWeapon), (Controller.Left, Press.SwapMagic),
        (Controller.Down, Press.Next), (Controller.Up, Press.Previous),
    ];

    static readonly Dictionary<PadScheme, Layout> Layouts = new()
    {
        [PadScheme.Original] = new(DpadPresses, Dpad, []),
        [PadScheme.Shoulders] = new([.. DpadPresses, (Controller.Square, Press.Use)],
            Dpad | Shoulders | Controller.Square, [(Controller.R1, Attack), (Controller.L1, Cast)]),
        [PadScheme.Triggers] = new([.. DpadPresses, (Controller.L1, Press.Use)],
            Dpad | Shoulders | Controller.Square | Controller.Triangle,
            [(Controller.R2, Attack), (Controller.L2, Cast), (Controller.R1, Examine)]),
    };

    static Func<int, ushort, ushort>? _next;
    static volatile int _held;                                           // port 0's real buttons, active high
    static long _polledMs;
    const long UnpluggedMs = 250;                    // no poll for this long, and the pad is gone

    public static volatile PadScheme Scheme = PadScheme.Original;

    public static void Install()
    {
        _next = HostWindow.PadButtons;
        HostWindow.PadButtons = Observe;
    }

    static volatile int _pretended = -1;             // buttons on a pad that is not there, -1 no such pad

    /// <summary>Holds buttons on a pad that is not there, from here to the game's own read of
    /// it: for the shell's <c>quick pad=</c>, where there is no controller.</summary>
    public static void Pretend(int buttons)
    {
        if (_pretended < 0)
            Event.AddListener<PadReadEvent>(e =>
            {
                if (e.Port == 0) e.Buttons &= GameWord(Observe(0, (ushort)~_pretended));
            });
        _pretended = buttons;
    }

    /// <summary>Counts each new press that is the slots'; returns the buttons as they were.</summary>
    static ushort Observe(int port, ushort buttons)
    {
        if (_next != null) buttons = _next(port, buttons);
        if (port != 0) return buttons;
        int held = ~buttons & 0xFFFF & ~HostWindow.PadStickButtons(port);
        int fresh = held & ~_held;
        _held = held;
        Volatile.Write(ref _polledMs, Environment.TickCount64);
        foreach (var (button, press) in Layouts[Scheme].Presses)
            if ((fresh & button) != 0) Presses.Add(press);
        return buttons;
    }

    /// <summary>This tick's pad word, with the scheme's buttons taken out and put in.</summary>
    public static void Rewrite(IMemory m)
    {
        int held = _held;
        if (held == 0 || Environment.TickCount64 - Volatile.Read(ref _polledMs) > UnpluggedMs) return;
        var layout = Layouts[Scheme];
        ushort was = m.ReadU16(PadNow), now = (ushort)(was & ~GameWord(held & layout.Taken));
        foreach (var (button, action) in layout.Given)
            if ((held & button) != 0) now |= m.ReadU16(Masks + action * 2);
        if (now != was) m.WriteU16(PadNow, now);
    }

    /// <summary>The runtime's button word in the game's byte order.</summary>
    static ushort GameWord(int buttons) => (ushort)(buttons >> 8 | buttons << 8);
}
