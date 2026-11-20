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
    private delegate bool ContainerDecision(Container chest, long actor, out bool allowed);
    private static ContainerDecision containerDecision;
    private static Func<PrivateArea, bool> managedArea;
    private static Func<Vector3, bool> checkLocalContainer;
    private static Func<Vector3, bool> insideManaged;
    private static Func<Vector3, long, bool> drawerAccess;
    private static bool managedFailed, managedWarning;

    internal static bool? ManagedStorage(Component target, Vector3 point, long actor)
    {
        var chest = target as Container;
        if (!chest && !DrawerStorage.IsDrawer(target)) return null;
        if (managedFailed) return false;
        if (containerDecision == null) return null;
        try
        {
            if (chest) return containerDecision(chest, actor, out bool allowed) ? allowed : (bool?)null;
            if (drawerAccess == null) return false;
            return insideManaged(point) ? drawerAccess(point, actor) : (bool?)null;
        }
        catch (Exception error) { FailManaged(error); return false; }
    }

    internal static bool ManagedArea(PrivateArea area) => managedArea(area);

    // STUWard's general CheckAccess hook uses a different restriction unless
    // called inside the same Containers scope as an ordinary container interaction.
    private static Func<Vector3, bool> ScopedCheck<TOption, TScope>(MethodInfo enter) where TScope : struct, IDisposable
    {
        var scope = (Func<TOption, TScope>)enter.CreateDelegate(typeof(Func<TOption, TScope>));
        var containers = (TOption)Enum.Parse(typeof(TOption), "Containers");
        return point => { using (scope(containers)) return PrivateArea.CheckAccess(point, 0f, flash: false); };
    }

    private static Func<Vector3, long, bool> DrawerCheck<TOption>(MethodInfo check)
    {
        var evaluate = (Func<TOption, Vector3, float, long, bool, bool, bool>)check.CreateDelegate(
            typeof(Func<TOption, Vector3, float, long, bool, bool, bool>));
        var containers = (TOption)Enum.Parse(typeof(TOption), "Containers");
        return (point, actor) => evaluate(containers, point, 0f, actor, false, false);
    }

    internal static bool LocalContainer(Vector3 point) => checkLocalContainer(point);

    internal static void FailManaged(Exception error)
    {
        if (!managedWarning) Plugin.Log.LogWarning($"STUWard storage policy unavailable. {error.GetBaseException().Message}");
        managedWarning = true;
    }

    internal static void Install()
    {
        if (Chainloader.PluginInfos.TryGetValue("sighsorry.STUWard", out var stu))
            try
            {
                var api = stu.Instance.GetType().Assembly.GetType("STUWard.WardAccessApi", true);
                containerDecision = (ContainerDecision)Delegate.CreateDelegate(typeof(ContainerDecision), api, "TryCheckContainerAccess");
                managedArea = (Func<PrivateArea, bool>)Delegate.CreateDelegate(typeof(Func<PrivateArea, bool>), api, "IsManagedWard");
                var accessType = api.Assembly.GetType("STUWard.WardAccess", true);
                try
                {
                    var enter = AccessTools.DeclaredMethod(accessType, "EnterRestrictionScope");
                    checkLocalContainer = (Func<Vector3, bool>)AccessTools.DeclaredMethod(typeof(WardAccess), nameof(ScopedCheck))
                        .MakeGenericMethod(enter.GetParameters()[0].ParameterType, enter.ReturnType).Invoke(null, new object[] { enter });
                }
                catch (Exception error)
                {
                    checkLocalContainer = point => PrivateArea.CheckAccess(point, 0f, flash: false);
                    FailManaged(error);
                }
                try
                {
                    insideManaged = (Func<Vector3, bool>)Delegate.CreateDelegate(typeof(Func<Vector3, bool>), api, "IsInsideActiveWard");
                    var check = AccessTools.DeclaredMethod(accessType, "CheckRestrictionAccess");
                    drawerAccess = (Func<Vector3, long, bool>)AccessTools.DeclaredMethod(typeof(WardAccess), nameof(DrawerCheck))
                        .MakeGenericMethod(check.GetParameters()[0].ParameterType).Invoke(null, new object[] { check });
                }
                catch (Exception error) { FailManaged(error); }
            }
            catch (Exception error) { managedFailed = true; FailManaged(error); }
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
    internal static void Uninstall()
    {
        patches?.UnpatchSelf();
        containerDecision = null;
        managedArea = null;
        checkLocalContainer = null;
        insideManaged = null;
        drawerAccess = null;
        managedFailed = managedWarning = false;
    }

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
