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
    private static bool cachedKorean, warned;

    internal static string Append(Component station, bool fuel, string original)
    {
        if (string.IsNullOrEmpty(original) || !Plugin.HoverPatchesReady || !Plugin.BuildingAndProductionEnabled.Value || Plugin.FillAllKey == null ||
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
            string language = localization.GetSelectedLanguage();
            bool korean = string.Equals(language, "Korean", StringComparison.OrdinalIgnoreCase) || language == "한국어";
            // Resolve the actual game binding every time; language/input settings
            // can change while the same station remains under the crosshair.
            string line = FormatLine(Plugin.FillAllKey.Value, localization.Localize("$KEY_Use"), korean, completedSlots);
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

    internal static string FormatLine(KeyboardShortcut shortcut, string useBinding, bool korean, int completedSlots = 0)
    {
        if (shortcut.MainKey == KeyCode.None || string.IsNullOrEmpty(useBinding) || useBinding == "$KEY_Use") return "";
        if (cachedLine != null && cachedShortcut.Equals(shortcut) && cachedUse == useBinding &&
            cachedKorean == korean && cachedCompletedSlots == completedSlots) return cachedLine;
        var keys = new List<string>();
        foreach (var modifier in shortcut.Modifiers)
            if (modifier != KeyCode.None && !keys.Contains(KeyName(modifier))) keys.Add(KeyName(modifier));
        if (!keys.Contains(KeyName(shortcut.MainKey))) keys.Add(KeyName(shortcut.MainKey));
        // Use can be rebound and can contain the game's gamepad sprite markup.
        // Do not replace it with a hard-coded E or strip native rich-text markup.
        if (!keys.Contains(useBinding)) keys.Add(useBinding);
        cachedShortcut = shortcut;
        cachedUse = useBinding;
        cachedKorean = korean;
        cachedCompletedSlots = completedSlots;
        string action = completedSlots > 0 ? (korean ? $"모두 꺼내기 ({completedSlots})" : $"Collect all ({completedSlots})")
            : (korean ? "한 번에 채우기" : "Fill all at once");
        return cachedLine = "[<color=yellow><b>" + string.Join(" + ", keys) + "</b></color>] " + action;
    }

    private static string KeyName(KeyCode key) => key switch
    {
        KeyCode.LeftShift => "Shift", KeyCode.RightShift => "Right Shift",
        KeyCode.LeftControl => "Ctrl", KeyCode.RightControl => "Right Ctrl",
        KeyCode.LeftAlt => "Alt", KeyCode.RightAlt => "Right Alt",
        KeyCode.LeftCommand => "Command", KeyCode.RightCommand => "Right Command",
        KeyCode.LeftWindows => "Windows", KeyCode.RightWindows => "Right Windows",
        _ => key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9 ? ((int)key - (int)KeyCode.Alpha0).ToString() : key.ToString()
    };

    internal static void Reset()
    {
        cachedUse = cachedLine = null;
        warned = false;
    }
}
