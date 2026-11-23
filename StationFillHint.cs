using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace CraftFrom;

// Native tooltip text only. Icon routing remains separate and this code never
// acquires a station/chest or mutates an inventory while resolving its preview.
internal static class StationFillHint
{
    private static KeyboardShortcut cachedShortcut;
    private static string cachedUse, cachedLine;
    private static int cachedCompletedSlots;
    private static int cachedLanguage;
    private static bool warned;

    internal static string Append(Component station, bool fuel, string original)
    {
        if (string.IsNullOrEmpty(original) || !Plugin.HoverPatchesReady || Plugin.FillAllKey == null ||
            Plugin.FillAllKey.Value.MainKey == KeyCode.None) return original;
        try
        {
            var preview = API.GetStationHoverPreview(station, fuel, API.IsStationFillAllRequested());
            int completedSlots = preview.CompletedSlots;
            if (preview.Status == "collect")
            {
                if (fuel || !(station is CookingStation cooking) || completedSlots == 0) return original;
                using (ChestAuthority.ReadOnlyQuery())
                    if (!CookingCollection.CanBatch(cooking)) return original;
            }
            else if (preview.Status != "ready") return original;
            var localization = Localization.instance;
            if (localization == null) return original;
            // Resolve the actual game binding every time; language/input settings
            // can change while the same station remains under the crosshair.
            string line = FormatLine(Plugin.FillAllKey.Value, localization.Localize("$KEY_Use"), completedSlots);
            if (line.Length == 0 || original.IndexOf(line, StringComparison.Ordinal) >= 0) return original;
            return original + (original.EndsWith("\n", StringComparison.Ordinal) ? "" : "\n") + line;
        }
        catch (Exception error)
        {
            if (!warned)
            {
                warned = true;
                Plugin.Log?.LogWarning("Station shortcut hint could not be displayed: " + error.GetBaseException().Message);
            }
            return original;
        }
    }

    internal static string FormatLine(KeyboardShortcut shortcut, string useBinding, int completedSlots = 0)
    {
        if (shortcut.MainKey == KeyCode.None || string.IsNullOrEmpty(useBinding) || useBinding == "$KEY_Use") return "";
        int language = ModText.Revision;
        if (cachedLine != null && cachedShortcut.Equals(shortcut) && cachedUse == useBinding &&
            cachedLanguage == language && cachedCompletedSlots == completedSlots) return cachedLine;
        var keys = new List<string>();
        foreach (var modifier in shortcut.Modifiers)
        {
            if (modifier == KeyCode.None) continue;
            string name = KeyName(modifier);
            if (!keys.Contains(name)) keys.Add(name);
        }
        string main = KeyName(shortcut.MainKey);
        if (!keys.Contains(main)) keys.Add(main);
        // Use can be rebound and can contain the game's gamepad sprite markup.
        // Do not replace it with a hard-coded E or strip native rich-text markup.
        if (!keys.Contains(useBinding)) keys.Add(useBinding);
        cachedShortcut = shortcut;
        cachedUse = useBinding;
        cachedLanguage = language;
        cachedCompletedSlots = completedSlots;
        string action = completedSlots > 0 ? ModText.Get("collect_all").Replace("{count}", completedSlots.ToString())
            : ModText.Get("fill_all");
        return cachedLine = "[<color=yellow><b>" + string.Join(" + ", keys) + "</b></color>] " + action;
    }

    private static string KeyName(KeyCode key) => key switch
    {
        KeyCode.LeftShift => "Shift", KeyCode.RightShift => RightKey("Shift"),
        KeyCode.LeftControl => "Ctrl", KeyCode.RightControl => RightKey("Ctrl"),
        KeyCode.LeftAlt => "Alt", KeyCode.RightAlt => RightKey("Alt"),
        KeyCode.LeftCommand => "Command", KeyCode.RightCommand => RightKey("Command"),
        KeyCode.LeftWindows => "Windows", KeyCode.RightWindows => RightKey("Windows"),
        _ => key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9 ? ((int)key - (int)KeyCode.Alpha0).ToString() : key.ToString()
    };

    private static string RightKey(string name) => ModText.Get("right_key").Replace("{key}", name);

    internal static void Reset()
    {
        cachedUse = cachedLine = null;
        warned = false;
    }
}
