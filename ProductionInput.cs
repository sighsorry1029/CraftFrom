using System;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// FillAllKey is a modifier for the game's Use binding, not an exclusive shortcut.
// E (or a rebound Use key), movement and controller input must not cancel it.
[HarmonyPatch]
internal static class ProductionInput
{
    internal static bool IsFillShortcutHeld(KeyboardShortcut shortcut, Func<KeyCode, bool> held) =>
        shortcut.MainKey != KeyCode.None && held(shortcut.MainKey) && shortcut.Modifiers.All(held);

    internal static bool FillAllRequested() => Plugin.FillAllKey != null &&
        IsFillShortcutHeld(Plugin.FillAllKey.Value, UnityInput.Current.GetKey);

    internal static bool TryResolve(Switch selected, out Component station, out bool fuel)
    {
        station = null;
        fuel = false;
        if (!selected) return false;
        var target = selected.m_onUse?.Target as Component;
        if (target is not CookingStation && target is not Smelter && target is not ShieldGenerator)
        {
            target = selected.GetComponentInParent<CookingStation>();
            if (!target) target = selected.GetComponentInParent<Smelter>();
            if (!target) target = selected.GetComponentInParent<ShieldGenerator>();
        }
        if (target is CookingStation cooking)
        {
            if (selected == cooking.m_addFuelSwitch) fuel = true;
            else if (selected != cooking.m_addFoodSwitch) return false;
        }
        else if (target is Smelter smelter)
        {
            if (selected == smelter.m_addWoodSwitch) fuel = true;
            else if (selected != smelter.m_addOreSwitch) return false;
        }
        else if (target is ShieldGenerator shield)
        {
            if (selected != shield.m_addFuelSwitch) return false;
            fuel = true;
        }
        else return false;
        station = target;
        return true;
    }

    // The first modifier+Use performs the entire planned fill. A held Use event
    // must not start a second batch; unmodified held Use keeps the native repeat.
    [HarmonyPatch(typeof(Switch), nameof(Switch.Interact)), HarmonyPrefix]
    private static bool SwitchRepeat(Switch __instance, bool hold, ref bool __result)
    {
        if (!hold || !ProductionExecution.FillAllRequested() || !TryResolve(__instance, out var station, out bool fuel) ||
            !ProductionPlanner.Supports(station, fuel) || !ProductionExecution.Available(station) || !ChestAuthority.CanQuery(station)) return true;
        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(Turret), nameof(Turret.Interact)), HarmonyPrefix]
    private static bool TurretRepeat(Turret __instance, bool hold, ref bool __result)
    {
        if (!hold || !ProductionExecution.FillAllRequested() || !ProductionPlanner.Supports(__instance, false) ||
            !ProductionExecution.Available(__instance) || !ChestAuthority.CanQuery(__instance)) return true;
        __result = false;
        return false;
    }
}
