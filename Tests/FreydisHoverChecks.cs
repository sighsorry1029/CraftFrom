using System;
using System.Linq;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class StationHoverChecks
{
    private static void FreydisTimer(Fixture f)
    {
        var cuisine = Chainloader.PluginInfos["XutzBR.ValheimCuisine"].Instance;
        var type = cuisine.GetType().GetNestedType("FreydisCollector");
        Check(type != null, "ValheimCuisine has no Freydis collector");
        var prefab = ZNetScene.instance.m_prefabs.FirstOrDefault(p => p && p.GetComponent(type));
        Check(prefab, "ValheimCuisine did not register its Freydis prefab");
        var station = UnityEngine.Object.Instantiate(prefab, f.Player.transform.position + Vector3.right, Quaternion.identity);
        try
        {
            var collector = station.GetComponent(type);
            var method = AccessTools.DeclaredMethod(type, "GetHoverText", Type.EmptyTypes);
            bool handled = Harmony.GetPatchInfo(method)?.Postfixes.Any(p => p.owner == Plugin.Id + ".Hover") == true;
            bool combined = Chainloader.PluginInfos.ContainsKey("sighsorry.FineDining");
            Check(handled != combined, "Incorrect timer owner for the Freydis collector");

            string ReadHover()
            {
                f.Hover(collector, false);
                AccessTools.DeclaredMethod(typeof(Hud), "UpdateCrosshair").Invoke(Hud.instance, new object[] { f.Player, 0f });
                return Hud.instance.m_hoverName.text;
            }

            var state = station.GetComponent<ZNetView>().GetZDO();
            type.GetField("m_secPerUnit").SetValue(collector, 60f);
            type.GetField("m_maxLevel").SetValue(collector, 5);
            state.Set(ZDOVars.s_level, 2);
            state.Set(ZDOVars.s_product, 10f);
            state.Set(ZDOVars.s_lastTime, ZNet.instance.GetTime().AddSeconds(-20).Ticks);
            uint revision = state.DataRevision;
            string text = ReadHover();
            int timer = text.IndexOf("00:30", StringComparison.Ordinal);
            Check(text.Contains("2/5") && timer >= 0 && text.LastIndexOf("00:30", StringComparison.Ordinal) == timer &&
                state.DataRevision == revision,
                "Freydis next collection countdown or read-only access was incorrect: " + text);
            state.Set(ZDOVars.s_level, 5);
            text = ReadHover();
            Check(text.Contains("5/5") && !text.Contains("00:30"), "A full Freydis collector kept its countdown");
            Plugin.ShowStationIconsAndTimers.Value = false;
            Check(ReadHover().Contains("5/5") == combined, "The standalone display setting overrode Freydis timer ownership");
        }
        finally { ZNetScene.instance.Destroy(station); }
    }
}
