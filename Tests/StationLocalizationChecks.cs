using System;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class StationHoverChecks
{
    // SetLanguage rebuilds the real game tables and notifies HUD subscribers. Only its
    // preference is redirected so these disposable clients never save a user language.
    private static string fixtureLanguage;

    private static bool ReadLanguage(string name, ref string __result)
    {
        if (name != "language") return true;
        __result = fixtureLanguage;
        return false;
    }

    private static bool WriteLanguage(string name, string value)
    {
        if (name != "language") return true;
        fixtureLanguage = value;
        return false;
    }

    private static void StationTranslations(Fixture f)
    {
        var localization = Localization.instance;
        string previous = localization.GetSelectedLanguage();
        var prefs = new Harmony("CraftFrom.Tests.IsolatedLanguage");
        string dir = Path.Combine(Paths.ConfigPath, Plugin.Id, "translations");
        string german = Path.Combine(dir, "German.yml"), english = Path.Combine(dir, "English.yml");
        string korean = Path.Combine(dir, "Korean.yml");
        Check(IsClientSandbox && !File.Exists(german) && !File.Exists(english) && !File.Exists(korean), "Expected a fresh translation sandbox");
        Check(File.ReadAllText(Path.Combine(dir, "English.example.yml")).Contains("collector_progress:"), "Missing translation example");

        var station = f.Cooking();
        station.m_requireFire = false;
        var food = station.m_conversion.First(c => c?.m_from && c.m_to);
        f.Add(f.Bag, food.m_from, 3, 0, 0);
        State(station).Set("slot0", food.m_from.name);
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        f.Hover(station, false);
        void Inspect(string language, string order, string fill, string paused, string option, string scope)
        {
            localization.SetLanguage(language);
            RunCrosshair(f, station, false);
            string hud = Hud.instance.m_hoverName.text;
            Check(hud.Contains(order + "</color></size>") && hud.Contains(fill), language + " hover: " + hud);
            if (!WithFineDining)
            {
                Check(Labels(SlotCards().Single()).Any(s => s.Contains(paused)), language + " stale cooking-slot text");
                Check(Labels(InputCards().Single()).Contains(localization.Localize(food.m_from.m_itemData.m_shared.m_name)),
                    language + " stale native ingredient name");
            }
            // ServerSync adds a second tag with the same simple type name. When the
            // actual settings UI is installed, verify the row it builds from both.
            object row = Chainloader.PluginInfos.TryGetValue("sighsorry.ConfigManager", out var manager)
                ? Activator.CreateInstance(manager.Instance.GetType().Assembly.GetType("ConfigurationManager.ConfigSettingEntry", true),
                    Plugin.SearchRange, Chainloader.PluginInfos[Plugin.Id].Instance)
                : Plugin.SearchRange.Description.Tags.Single(t => t.GetType().DeclaringType == typeof(Plugin));
            Check((string)AccessTools.Property(row.GetType(), "DispName").GetValue(row) == option &&
                ((string)AccessTools.Property(row.GetType(), "Description").GetValue(row)).EndsWith(scope, StringComparison.Ordinal) &&
                (string)AccessTools.Property(row.GetType(), "Category").GetValue(row) == (language == "Korean" ? "1 - 일반" : "1 - General") &&
                Plugin.SearchRange.Definition.Key == "SearchRange" && Plugin.SearchRange.Definition.Section == "1 - General",
                language + " config metadata");
        }

        fixtureLanguage = previous;
        try
        {
            prefs.Patch(AccessTools.DeclaredMethod(typeof(PlatformPrefs), nameof(PlatformPrefs.GetString)),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(ReadLanguage)));
            prefs.Patch(AccessTools.DeclaredMethod(typeof(PlatformPrefs), nameof(PlatformPrefs.SetString)),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(WriteLanguage)));
            Inspect("English", "Uses inventory slots from the top left", "Fill all at once", "Paused", "SearchRange", "[Synced with Server]");
            File.WriteAllText(english, "fill_all: English fallback\n");
            File.WriteAllText(german, "input_order: Oben links zuerst\npaused: Angehalten\nSearchRange_name: Suchradius\ncollect_all: '{count} abholen'\n");
            Inspect("German", "Oben links zuerst", "English fallback", "Angehalten", "Suchradius", "[Synced with Server]");
            Check(StationFillHint.FormatLine(Plugin.FillAllKey.Value, "E", 3).EndsWith("3 abholen"), "Translated count placeholder order");
            File.WriteAllText(korean, "collect_all: '완료된 음식 {count}개 수거'\n");
            Inspect("Korean", "인벤토리 왼쪽 위 칸부터 투입", "한 번에 채우기", "일시 정지", "상자 탐색 반경", "[서버와 동기화]");
            Check(StationFillHint.FormatLine(Plugin.FillAllKey.Value, "E", 3).EndsWith("완료된 음식 3개 수거"), "Korean user override");
            File.WriteAllText(german, "input_order: broken partial override\nfill_all: duplicate\nfill_all: key\n");
            Inspect("German", "Uses inventory slots from the top left", "English fallback", "Paused", "SearchRange", "[Synced with Server]");
        }
        finally
        {
            try
            {
                File.Delete(german);
                File.Delete(english);
                File.Delete(korean);
                localization.SetLanguage(previous);
            }
            finally { prefs.UnpatchSelf(); }
        }
    }
}
