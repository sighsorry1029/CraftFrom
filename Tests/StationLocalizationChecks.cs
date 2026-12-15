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

    private static void StationTranslations(Fixture f, bool screenshots)
    {
        var localization = Localization.instance;
        string previous = localization.GetSelectedLanguage();
        var prefs = new Harmony("CraftFrom.Tests.IsolatedLanguage");
        string modDirectory = Path.Combine(Paths.ConfigPath, Plugin.Id);
        string dir = Path.Combine(modDirectory, "translations");
        string english = Path.Combine(dir, "English.yml");
        string korean = Path.Combine(dir, "Korean.yml");
        string turkish = Path.Combine(Paths.ConfigPath, "CraftFrom.Turkish.yml");
        string root = Path.Combine(Paths.BepInExRootPath, "craftfrom.turkish.YML");
        string bundled = Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location), "CraftFrom.Turkish.yml");
        string pack = Path.Combine(Paths.PluginPath, "A-Translations", "tr", "CraftFrom.tUrKiSh.yml");
        string later = Path.Combine(Paths.PluginPath, "Z-Translations", "CraftFrom.Turkish.yml");
        var paths = new[] { english, korean, turkish, root, bundled, pack, later };
        Check(IsClientSandbox && !paths.Any(File.Exists), "Expected a fresh translation sandbox");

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
            if (language == "English" || language == "Korean")
                Snapshot(screenshots, "input-order-" + language);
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
            const string chestOrder = "Chests prioritize the last item added via the hotbar (1–8)";
            Inspect("English", "Inventory items are used from the top left\n" + chestOrder, "Fill all at once", "Paused", "SearchRange", "[Synced with Server]");
            Check(!Directory.Exists(modDirectory), "CraftFrom created a translation folder on a fresh install");
            // Simulate an existing installation with unprefixed translation files.
            Directory.CreateDirectory(dir);
            File.WriteAllText(english, "fill_all: English fallback\n");
            Directory.CreateDirectory(Path.GetDirectoryName(pack));
            Directory.CreateDirectory(Path.GetDirectoryName(later));
            File.WriteAllText(root, "collect_all: '{count} tane al'\n");
            File.WriteAllText(bundled, "input_order: bundled default\nburnt: Yandı\n");
            File.WriteAllText(later, "paused: Duraklatıldı\n");
            File.WriteAllText(pack, "input_order: Sol üstten başlar\npaused: earlier pack\nSearchRange_name: Paket\n");
            File.WriteAllText(turkish, "SearchRange_name: Arama yarıçapı\n");
            Inspect("Turkish", "Sol üstten başlar\n" + chestOrder, "English fallback", "Duraklatıldı", "Arama yarıçapı", "[Synced with Server]");
            Check(ModText.Get("burnt") == "Yandı", "Missing untranslated key from the DLL-adjacent file");
            Check(StationFillHint.FormatLine(Plugin.FillAllKey.Value, "E", 3).EndsWith("3 tane al"), "Translation in BepInEx root");
            File.WriteAllText(korean, "collect_all: '완료된 음식 {count}개 수거'\n");
            Inspect("Korean", "인벤토리는 왼쪽 위 칸부터 투입\n상자는 핫바(1~8)로 마지막에 투입한 재료 우선", "한 번에 채우기", "일시 정지", "상자 탐색 반경", "[서버와 동기화]");
            Check(StationFillHint.FormatLine(Plugin.FillAllKey.Value, "E", 3).EndsWith("완료된 음식 3개 수거"), "Korean user override");
            File.WriteAllText(turkish, "input_order: broken partial override\nfill_all: duplicate\nfill_all: key\n");
            Inspect("Turkish", "Sol üstten başlar\n" + chestOrder, "English fallback", "Duraklatıldı", "Paket", "[Synced with Server]");
        }
        finally
        {
            try
            {
                foreach (string path in paths)
                    if (File.Exists(path)) File.Delete(path);
                localization.SetLanguage(previous);
            }
            finally { prefs.UnpatchSelf(); }
        }
    }
}
