using RecompOne.Runtime.Memory;

namespace Kf3.QuickSlots;

/// <summary>
/// The quick slots beside each card save, as quickslots_slotN.txt in the directory the cards
/// are in: the game's own save has room for the current slot alone. One line, the
/// <see cref="Loadout"/>'s bytes in hex. Game thread.
/// </summary>
static class CardFile
{
    const int LastNumber = 15;                     // the game's saves are numbered 1 to 15

    const uint LastUsed = 0x8009C2C0;              // u8, the save last written or read

    /// <summary>The number of the save just written: a new one takes the first that is free.</summary>
    public static int LastSaved(IMemory m) => m.ReadU8(LastUsed);

    static string PathOf(int number) => Path.GetFullPath($"quickslots_slot{number}.txt");

    /// <summary>Nothing put away when the save has no file, or one that cannot be read.</summary>
    public static void Read(int number, Loadout into)
    {
        into.Clear();
        string path = PathOf(number);
        try
        {
            if (File.Exists(path) && !into.FromBytes(Convert.FromHexString(File.ReadAllText(path).Trim())))
                Console.Error.WriteLine($"[KF3] quick slots: {path} is not one of ours; the slots start empty");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            Console.Error.WriteLine($"[KF3] quick slots: {path}: {e.Message}; the slots start empty");
        }
    }

    /// <summary>A save with nothing put away gets no file, and one that had one is written over,
    /// so an older character's slots never come back with a newer save.</summary>
    public static void Write(int number, Loadout from)
    {
        if (number is < 1 or > LastNumber) return;
        string path = PathOf(number);
        try
        {
            if (from.IsPlain && !File.Exists(path)) return;
            File.WriteAllText(path, Convert.ToHexString(from.ToBytes()) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[KF3] quick slots: {path}: {e.Message}; the slots are not kept with this save");
        }
    }
}
