using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

internal static class WardAccess
{
    private static FieldInfo wards, permissions;
    private static MethodInfo enabled, inside, permitted, mode;
    private static readonly Dictionary<string, MethodInfo> Options = new();
    private static bool failed;
    private static Harmony patches;

    internal static void Install()
    {
        if (!Chainloader.PluginInfos.TryGetValue("Azumatt.WardIsLove", out var plugin)) return;
        try
        {
            var assembly = plugin.Instance.GetType().Assembly;
            var type = assembly.GetType("WardIsLove.Util.WardMonoscript", true);
            wards = AccessTools.Field(type, "m_wardInstances");
            permissions = AccessTools.Field(type, "permissionsManager");
            enabled = CarriedContainers.Required(type, "IsEnabled");
            inside = CarriedContainers.Required(type, "IsInside", typeof(Vector3), typeof(float));
            permitted = CarriedContainers.Required(permissions.FieldType, "IsPermitted", typeof(long));
            patches = new Harmony(Plugin.Id + ".WardIsLove");
            patches.Patch(permitted, transpiler: new HarmonyMethod(typeof(ChestCatalog), nameof(ChestCatalog.ScopedCreatorCalls)));
            var ext = assembly.GetType("WardIsLove.Extensions.WardMonoscriptExt", true);
            mode = CarriedContainers.Required(ext, "GetAccessMode", type);
            foreach (string option in new[] { "Chest", "CraftingStation", "Smelter", "Fireplace", "Turret" })
                Options[option] = CarriedContainers.Required(ext, "Get" + option + "InteractOn", type);
        }
        catch (Exception error) { failed = true; Plugin.Log.LogWarning($"WardIsLove access binding failed. {error.GetBaseException().Message}"); }
    }
    internal static void Uninstall() => patches?.UnpatchSelf();

    internal static bool? Check(Vector3 point, long actor, Component target)
    {
        if (failed) return false;
        if (wards == null) return null;
        try
        {
            foreach (Component ward in (IEnumerable)wards.GetValue(null))
            {
                if (!ward || !(bool)enabled.Invoke(ward, Array.Empty<object>()) ||
                    !(bool)inside.Invoke(ward, new object[] { point, 0f })) continue;
                var view = ward.GetComponent<ZNetView>();
                if (!view || !view.IsValid()) return false;
                var state = view.GetZDO();
                if (actor == state.GetLong(ZDOVars.s_creator)) return true;
                if (Player.m_localPlayer && Player.m_localPlayer.GetPlayerID() == actor)
                {
                    if ((bool)permitted.Invoke(permissions.GetValue(ward), new object[] { actor })) return true;
                }
                else
                {
                    int access = Convert.ToInt32(mode.Invoke(null, new object[] { ward }));
                    if (access == 2) return true;
                    if (access != 1)
                        for (int i = 0; i < state.GetInt(ZDOVars.s_permitted); ++i)
                            if (state.GetLong("pu_id" + i) == actor) return true;
                }
                string option = target is Container || DrawerStorage.IsDrawer(target) ? "Chest" :
                    target is CookingStation || target is CraftingStation ? "CraftingStation" :
                    target is Smelter ? "Smelter" : target is Fireplace ? "Fireplace" : target is Turret ? "Turret" : null;
                return option != null && (bool)Options[option].Invoke(null, new object[] { ward });
            }
            return null;
        }
        catch (Exception error)
        {
            failed = true;
            Plugin.Log.LogWarning($"WardIsLove access check failed. {error.GetBaseException().Message}");
            return false;
        }
    }
}
