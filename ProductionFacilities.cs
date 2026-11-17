using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// Original 1.0.21 accessors. Queries do not update cover, invoke an RPC, or
// refresh presentation; the action-only cover refresh is explicitly separate.
internal static class ProductionFacilities
{
    private static readonly AccessTools.FieldRef<Fermenter, ZNetView> FermenterView =
        AccessTools.FieldRefAccess<Fermenter, ZNetView>("m_nview");
    private static readonly AccessTools.FieldRef<ShieldGenerator, ZNetView> ShieldView =
        AccessTools.FieldRefAccess<ShieldGenerator, ZNetView>("m_nview");
    private static readonly AccessTools.FieldRef<Turret, ZNetView> TurretView =
        AccessTools.FieldRefAccess<Turret, ZNetView>("m_nview");
    private static readonly AccessTools.FieldRef<Fermenter, bool> HasRoof =
        AccessTools.FieldRefAccess<Fermenter, bool>("m_hasRoof");
    private static readonly AccessTools.FieldRef<Fermenter, bool> Exposed =
        AccessTools.FieldRefAccess<Fermenter, bool>("m_exposed");
    internal static readonly Func<Fermenter, double> FermentationTime =
        AccessTools.MethodDelegate<Func<Fermenter, double>>(
            AccessTools.DeclaredMethod(typeof(Fermenter), "GetFermentationTime"));
    private static readonly Action<Fermenter, float, bool> UpdateCover =
        AccessTools.MethodDelegate<Action<Fermenter, float, bool>>(
            AccessTools.DeclaredMethod(typeof(Fermenter), "UpdateCover", new[] { typeof(float), typeof(bool) }));
    private static readonly Func<Turret, string, bool> IsAmmoAllowed =
        AccessTools.MethodDelegate<Func<Turret, string, bool>>(
            AccessTools.DeclaredMethod(typeof(Turret), "IsItemAllowed", new[] { typeof(string) }));
    private static readonly AccessTools.FieldRef<Turret, ItemDrop.ItemData> LastAmmo =
        AccessTools.FieldRefAccess<Turret, ItemDrop.ItemData>("m_lastAmmo");
    private static readonly Action NoRuntimeChanges = () => { };

    internal static ZNetView View(Component station)
    {
        if (!station) return null;
        var initialized = station switch
        {
            Fermenter fermenter => FermenterView(fermenter),
            ShieldGenerator shield => ShieldView(shield),
            Turret turret => TurretView(turret),
            _ => null
        };
        if (initialized) return initialized;
        var direct = station.GetComponent<ZNetView>();
        return direct || !(station is ShieldGenerator) ? direct : station.GetComponentInParent<ZNetView>();
    }

    internal static bool FermenterEmpty(Fermenter station)
    {
        var view = View(station);
        return view && view.IsValid() && view.GetZDO().GetInt(ZDOVars.s_content) == 0;
    }

    internal static bool FermenterReady(Fermenter station)
    {
        var view = View(station);
        return view && view.IsValid() && view.GetZDO().GetInt(ZDOVars.s_content) != 0 &&
            FermentationTime(station) > station.m_fermentationDuration;
    }

    internal static bool FermenterHasRoof(Fermenter station) => station && HasRoof(station);
    internal static bool FermenterExposed(Fermenter station) => !station || Exposed(station);

    // Native Interact refreshes cover before examining its empty/ready state.
    // UpdateCover can reset a running fermentation timer, so never call from hover.
    internal static void RefreshFermenterCover(Fermenter station)
    {
        if (station) UpdateCover(station, 0f, true);
    }

    internal static float ShieldFuel(ShieldGenerator station) => Fuel(station);

    internal static float Fuel(Component station)
    {
        var view = View(station);
        return view && view.IsValid() ? view.GetZDO().GetFloat(ZDOVars.s_fuel,
            station is ShieldGenerator shield ? shield.m_defaultFuel : 0f) : 0f;
    }

    // This branch precedes ammunition handling in native UseItem and must remain
    // a native target-selection action, including for a configured ammo trophy.
    internal static bool TurretTrophy(Turret station, ItemDrop.ItemData item)
    {
        if (!station || item?.m_shared == null || station.m_configTargets == null) return false;
        foreach (var target in station.m_configTargets)
            if (target.m_item && target.m_item.m_itemData?.m_shared != null &&
                item.m_shared.m_name == target.m_item.m_itemData.m_shared.m_name) return true;
        return false;
    }

    // Only the native allowed-prefab check. Loaded type, capacity, and the stricter
    // automatic Inventory.GetAmmoItem category rules belong to the caller's plan.
    internal static bool TurretAmmoAllowed(Turret station, ItemDrop.ItemData item) =>
        station && item?.m_dropPrefab && IsAmmoAllowed(station, item.m_dropPrefab.name);

    // StationSnapshot restores durable values. AddAmmo also updates bolt visuals;
    // retain those and the runtime ammo cache when a synchronous insertion fails.
    // Fermenter/Shield add RPCs do not synchronously change their private caches.
    internal static Action CaptureRuntime(Component station)
    {
        if (!(station is Turret turret)) return NoRuntimeChanges;
        var ammo = LastAmmo(turret);
        var visuals = new List<KeyValuePair<GameObject, bool>>();
        if (turret.m_allowedAmmo != null)
            foreach (var allowed in turret.m_allowedAmmo)
                if (allowed.m_visual)
                    visuals.Add(new KeyValuePair<GameObject, bool>(allowed.m_visual, allowed.m_visual.activeSelf));
        return () =>
        {
            if (turret) LastAmmo(turret) = ammo;
            Exception failure = null;
            foreach (var visual in visuals)
            {
                if (!visual.Key) continue;
                try { visual.Key.SetActive(visual.Value); }
                catch (Exception error) { failure ??= error; }
            }
            if (failure != null) throw failure;
        };
    }
}
