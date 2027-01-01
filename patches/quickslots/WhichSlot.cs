using RecompOne.Runtime.Context;
using RecompOne.Runtime.Memory;
using Game = Recompiled.KingsField3_game;

namespace Kf3.QuickSlots;

/// <summary>
/// "Which slot?", asked with a list of the game's own, inside one of its equipment pages: the
/// thing being put away is the title, and each row is a slot and what it holds now. The loop is
/// the equipment page's (func_8001C7A8), stepped by func_800222FC and drawn by func_80025468, so
/// the pad, the keys, the mouse and the sounds work as they do there. Game thread.
/// </summary>
static class WhichSlot
{
    public const int Back = -1;

    // The list's descriptor (func_80027688 fills it in).
    const uint TitleText = 0x04, Y = 0x1D, Count = 0x1E, Shown = 0x1F, Cursor = 0x21, Labels = 0x24, Holding = 0x28;
    const int TitleRoom = 16;                      // what the title's box fits
    const int TwoColumns = 3;
    const byte FewRowsY = 0x93, ManyRowsY = 0x70;  // the game's place for three rows, and room for five

    // The scratch frame, below the page's stack.
    const uint Frame = 0x300, FifthArgument = 0x10;
    const uint List = 0x40, LabelRows = 0x80, NameRows = 0x180, Confirmed = 0x280, Result = 0x284;

    const uint Unanswered = 0xFFFFFF9D, CancelResult = 0xFFFFFFFF;   // the game's -99 and -1
    const uint ConfirmSound = 0xD;
    const uint NowhereRa = 0x8001FFF4;

    /// <summary>The row chosen, or <see cref="Back"/>.</summary>
    public static int Ask(CpuContext c, IMemory m, byte[] title, string label, byte[][] holding, int cursor)
    {
        var before = c.Snapshot();
        try
        {
            c.SP = (c.SP - Frame) & ~7u;
            uint sp = c.SP, list = sp + List;
            Lay(c, m, list, title, label, holding, cursor);
            m.WriteU32(sp + Confirmed, 0);
            m.WriteU32(sp + Result, Unanswered);

            Draw(c, m, list);
            Call(c, m, Game.func_80027A40);                     // let go of the button that got here
            while (true)
            {
                m.WriteU32(sp + FifthArgument, 0);
                Call(c, m, Game.func_800222FC, list, 0, sp + Confirmed, sp + Result);
                bool back = m.ReadU32(sp + Result) == CancelResult;
                if (!back && m.ReadU32(sp + Confirmed) == 0) { Draw(c, m, list); continue; }

                if (!back) Call(c, m, Game.func_8002792C, ConfirmSound);
                Call(c, m, Game.func_80027A40);
                return back ? Back : m.ReadU8(list + Cursor);
            }
        }
        finally { c.Restore(before); }
    }

    static void Lay(CpuContext c, IMemory m, uint list, byte[] title, string label, byte[][] holding, int cursor)
    {
        Call(c, m, Game.func_80027688, list, 0, 2);
        Write(m, list + TitleText, title, TitleRoom);
        m.WriteU8(list + Y, holding.Length > 3 ? ManyRowsY : FewRowsY);
        m.WriteU8(list + Count, (byte)holding.Length);
        m.WriteU8(list + Shown, (byte)holding.Length);
        m.WriteU32(list + Labels, c.SP + LabelRows);
        m.WriteU32(list + Holding, c.SP + NameRows);
        for (int i = 0; i < holding.Length; i++)
        {
            uint row = (uint)(i * Arsenal.NameBytes);
            Write(m, c.SP + LabelRows + row, MenuFont.Encode($"{label} {i + 1}"), Arsenal.NameBytes - 1);
            Write(m, c.SP + NameRows + row, holding[i], Arsenal.NameBytes - 1);
        }
        Call(c, m, Game.func_80027728, list, (uint)Math.Clamp(cursor, 0, holding.Length - 1));
    }

    static void Write(IMemory m, uint at, byte[] glyphs, int room)
    {
        uint n = 0;
        for (; n < room && n < glyphs.Length && glyphs[n] != MenuFont.End; n++) m.WriteU8(at + n, glyphs[n]);
        m.WriteU8(at + n, MenuFont.End);
    }

    /// <summary>Both of the frame's buffers, as the game's pages draw.</summary>
    static void Draw(CpuContext c, IMemory m, uint list)
    {
        for (int i = 0; i < 2; i++)
        {
            Call(c, m, Game.func_80026FE4);
            Call(c, m, Game.func_80025468, list, TwoColumns);
            Call(c, m, Game.func_800270F8);
        }
    }

    static void Call(CpuContext c, IMemory m, Action<CpuContext, IMemory> routine, uint a0 = 0, uint a1 = 0, uint a2 = 0, uint a3 = 0)
    {
        (c.A0, c.A1, c.A2, c.A3, c.RA) = (a0, a1, a2, a3, NowhereRa);
        routine(c, m);
    }
}
