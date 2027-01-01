using System.Reflection;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.State;

namespace Kf3.SaveStates;

/// <summary>
/// A load asked for where the main loop is not running: the title, the start menu, the
/// ending. The state needs that loop to come back to, so GAME.EXE is started the way the
/// disc's own stub starts it (the door <see cref="EndingHold"/> uses to leave the
/// ending), its start menu answers "new game" without being shown, and the state goes
/// over that at the loop's first pass.
/// </summary>
static class TitleLoad
{
    const uint StubMain = 0x80010038;
    const uint StubIndex = 0x80010260;   // u32, which program the stub loads; the stub's gp points at it
    const uint StubNext = 0x800102F0;    // u8, what a returning program asks for
    const uint GameIndex = 1;

    /// <summary>The start menu, called once from GAME.EXE's setup; -1 is a new game.</summary>
    const uint StartMenu = 0x8001FA60;
    const uint NewGame = 0xFFFFFFFF;

    /// <summary>The opening movie, which the setup plays after a new game is chosen.</summary>
    const uint OpeningMovie = 0x80061BC4;

    static bool _queued;

    /// <summary>GAME.EXE is being started for a load.</summary>
    static bool _starting;

    public static void Install() => HookAttach.OnOverlayLoad("load a state from the title", Attach);

    static bool Attach()
    {
        SymbolRegistry.Build();
        var menu = SymbolRegistry.Resolve("game", null, StartMenu);
        var movie = SymbolRegistry.Resolve("game", null, OpeningMovie);
        var vsyncs = FramePacing.VSyncThunk.Select(t => SymbolRegistry.Resolve(t.Overlay, null, t.Addr)).ToArray();
        if (menu == null || movie == null || vsyncs.Any(v => v == null)) return false;
        if (!_queued)
        {
            _queued = HookManager.AddPre(SafePoint.Self, menu, Method(nameof(BeforeStartMenu)))
                      && HookManager.AddPre(SafePoint.Self, movie, Method(nameof(BeforeOpeningMovie)));
            foreach (var v in vsyncs) _queued &= HookManager.AddPost(SafePoint.Self, v!, Method(nameof(AfterVSync)), int.MaxValue);
        }
        HookManager.Commit();
        return _queued && HookAttach.Installed(menu) && HookAttach.Installed(movie) && vsyncs.All(HookAttach.Installed);
    }

    static MethodInfo Method(string name) => typeof(TitleLoad).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;

    /// <summary>False, to stand in for the menu, when a load is on its way.</summary>
    public static bool BeforeStartMenu(CpuContext c, IMemory m)
    {
        if (!SaveStates.LoadWaiting) return true;
        c.V0 = NewGame;
        return false;
    }

    /// <summary>False, to play none of it: half a minute of movie in front of a load.</summary>
    public static bool BeforeOpeningMovie(CpuContext c, IMemory m) => !SaveStates.LoadWaiting;

    public static void AfterVSync(CpuContext c, IMemory m)
    {
        if (SafePoint.InGame) { _starting = false; return; }
        if (_starting || !SaveStates.LoadWaiting || RecompOne.Runtime.Interrupts.Servicing) return;

        _starting = true;
        Console.WriteLine("[KF3] states: starting the game for a load");
        MachineState.StopDrive();
        m.WriteU32(StubIndex, GameIndex);
        m.WriteU8(StubNext, (byte)GameIndex);
        c.GP = StubIndex;
        Dispatcher.Call(c, m, StubMain);
    }
}
