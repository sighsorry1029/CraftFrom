using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;

namespace CraftFrom;

// All characters and worlds in this BepInEx profile share the same choices.
// Resolve the registered prefab name once per facility type and input channel.
internal static class StationPreference
{
    private static readonly Dictionary<(int, Type, bool), string> Keys = new();
    private static StationPreferenceStore store;

    private static StationPreferenceStore Store => store ??= new StationPreferenceStore(
        ZNet.instance.IsDedicated() ? null : Path.Combine(Paths.ConfigPath, Plugin.Id + ".StationPreferences.yml"));

    private static bool Supports(Component station, bool fuel) =>
        fuel ? station is ShieldGenerator : station is Smelter or CookingStation or Fermenter;

    private static bool TryKey(Component station, bool fuel, out string key)
    {
        key = null;
        if (!station || !Supports(station, fuel) || !ZNet.instance || !Player.m_localPlayer) return false;
        var view = ProductionFacilities.View(station);
        if (!view || !view.IsValid()) return false;
        int id = view.GetZDO().GetPrefab();
        if (id == 0) return false;
        var identity = (id, station.GetType(), fuel);
        if (Keys.TryGetValue(identity, out key)) return true;
        var prefab = ZNetScene.instance ? ZNetScene.instance.GetPrefab(id) : null;
        if (!prefab) return false;
        key = station.GetType().FullName + (fuel ? "/fuel/" : "/input/") + prefab.name;
        Keys.Add(identity, key);
        return true;
    }

    internal static string For(Component station, bool fuel) =>
        TryKey(station, fuel, out var key) ? Store.Get(key) : null;

    internal static void Remember(Component station, bool fuel, ItemDrop input)
    {
        if (input && TryKey(station, fuel, out var key) && Store.Remember(key, input.gameObject.name))
            StationHoverQueries.Reset();
    }

    internal static void Reset()
    {
        Keys.Clear();
        store = null;
        StationHoverQueries.Reset();
    }
}
