using ImGuiNET;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Host.Window;
using Silk.NET.Input;
using Rt = RecompOne.Runtime.Runtime;

namespace Kf3.QuickSlots;

/// <summary>
/// The quick slots' keys, and their rows in Settings ▸ Gameplay. Verdite2's by default: 1 or R
/// swaps the weapon, 2 or T the spell, 3 and 4 step the slots, Backspace uses the current one.
/// Each slot can also be given a key that uses it at once; none has one until chosen. A key the
/// game's own controls are on stays the game's. Host thread.
/// </summary>
static class SlotKeys
{
    sealed record Row(string Name, string Label, Press Press, Key Default)
    {
        public string Stored => "kf3.quickslots.key." + Name;
    }

    static readonly Row[] Rows =
    [
        new("weapon", "Swap weapon", Press.SwapWeapon, Key.Number1), new("weapon2", "Swap weapon, second key", Press.SwapWeapon, Key.R),
        new("magic", "Swap attack spell", Press.SwapMagic, Key.Number2), new("magic2", "Swap attack spell, second key", Press.SwapMagic, Key.T),
        new("next", "Next slot", Press.Next, Key.Number3), new("previous", "Previous slot", Press.Previous, Key.Number4),
        new("use", "Use the current slot", Press.Use, Key.Backspace),
        new("slot1", "Use slot 1", Press.Slot1, Key.Unknown), new("slot2", "Use slot 2", Press.Slot2, Key.Unknown),
        new("slot3", "Use slot 3", Press.Slot3, Key.Unknown), new("slot4", "Use slot 4", Press.Slot4, Key.Unknown),
        new("slot5", "Use slot 5", Press.Slot5, Key.Unknown),
    ];

    static readonly Key[] _keys = [.. Rows.Select(r => r.Default)];
    static readonly Key[] _every = [.. Enum.GetValues<Key>().Where(k => k is not (Key.Unknown or Key.Menu))];
    static int _asking = -1;                        // the row waiting for a key

    public static void Install() => Event.AddListener<KeyboardEvent>(e =>
    {
        if (!e.Pressed || e.Repeat || _asking >= 0 || QuickSlots.Mode == QuickSlots.Off) return;
        if (PopupManager.AnyOpen || MouseLook.Game.TextEditing() || IsTheGames((Key)e.Key)) return;
        for (int i = 0; i < Rows.Length; i++)
            if (_keys[i] != Key.Unknown && (int)_keys[i] == e.Key) Presses.Add(Rows[i].Press);
    });

    public static void Read(ViewConfig view)
    {
        for (int i = 0; i < Rows.Length; i++)
            _keys[i] = !view.Has(Rows[i].Stored) ? Rows[i].Default
                     : Enum.TryParse<Key>(view.GetString(Rows[i].Stored), out var key) ? key : Key.Unknown;
    }

    static bool IsTheGames(Key key)
    {
        string name = key.ToString();
        return new[] { ConfigManager.Game.Keys, ConfigManager.Game.Keys2 }.Any(b => new[]
        {
            b.Up, b.Down, b.Left, b.Right, b.Cross, b.Circle, b.Square, b.Triangle,
            b.L1, b.R1, b.L2, b.R2, b.L3, b.R3, b.Start, b.Select,
        }.Contains(name));
    }

    /// <summary>The rows, folded away under the setting.</summary>
    public static void Draw()
    {
        if (!ImGui.TreeNode("Quick slot keys")) { _asking = -1; return; }
        for (int i = 0; i < Rows.Length; i++) DrawRow(i);
        ImGui.TreePop();
    }

    static void DrawRow(int i)
    {
        string now = _asking == i ? "Press a key" : _keys[i] == Key.Unknown ? "None" : _keys[i].ToString();
        if (ImGui.Button($"{now}##quickslot{i}", new System.Numerics.Vector2(140, 0))) _asking = _asking == i ? -1 : i;
        ImGui.SameLine();
        ImGui.BeginDisabled(_keys[i] == Key.Unknown);
        if (ImGui.SmallButton($"Clear##quickslot{i}")) Set(i, Key.Unknown);
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextUnformatted(Rows[i].Label + (_keys[i] != Key.Unknown && IsTheGames(_keys[i]) ? " (the game uses this key)" : ""));

        if (_asking != i) return;
        var pressed = Array.Find(_every, HostWindow.IsKeyDown);   // Unknown, the default, when none is
        if (pressed != Key.Unknown && pressed != default) Set(i, pressed);
    }

    static void Set(int row, Key key)
    {
        _asking = -1;
        for (int i = 0; i < Rows.Length; i++)
            if (i != row && key != Key.Unknown && _keys[i] == key) Keep(i, Key.Unknown);   // one key, one thing
        Keep(row, key);
        Rt.SaveView();
    }

    static void Keep(int row, Key key)
    {
        _keys[row] = key;
        Rt.View.SetString(Rows[row].Stored, key.ToString());
    }
}
