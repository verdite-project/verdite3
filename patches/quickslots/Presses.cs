using Kf3.SaveStates;

namespace Kf3.QuickSlots;

/// <summary>Something the player can ask of the quick slots.</summary>
public enum Press { Use, SwapWeapon, SwapMagic, Next, Previous, Slot1, Slot2, Slot3, Slot4, Slot5 }

/// <summary>What has been asked for since the game last looked. Added to on any thread, taken
/// on the game's.</summary>
static class Presses
{
    [Remembered] static readonly int[] _count = new int[Enum.GetValues<Press>().Length];

    public static void Add(Press press) => Interlocked.Increment(ref _count[(int)press]);

    public static int Take(Press press) => Interlocked.Exchange(ref _count[(int)press], 0);

    /// <summary>What was pressed in a menu or a scene was not meant for the slots.</summary>
    public static void Forget()
    {
        for (int i = 0; i < _count.Length; i++) Interlocked.Exchange(ref _count[i], 0);
    }
}
