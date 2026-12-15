using System;
using System.Collections.Generic;
using UnityEngine;

namespace CraftFrom;

// Session-local, keyed by the registered network prefab, never the individual
// instance, the localized display name or a mutable inventory stack.
internal static class StationPreference
{
    private static readonly Dictionary<(int, Type, bool), string> Choices = new();

    private static bool Supports(Component station, bool fuel) =>
        fuel ? station is ShieldGenerator : station is Smelter or CookingStation or Fermenter;

    private static bool TryKey(Component station, bool fuel, out (int, Type, bool) key)
    {
        key = default;
        if (!station || !Supports(station, fuel)) return false;
        var view = ProductionFacilities.View(station);
        if (!view || !view.IsValid()) return false;
        int id = view.GetZDO().GetPrefab();
        if (id == 0) return false;
        key = (id, station.GetType(), fuel);
        return true;
    }

    internal static string For(Component station, bool fuel) =>
        Choices.Count != 0 && TryKey(station, fuel, out var key) && Choices.TryGetValue(key, out string name)
            ? name : null;

    internal static void Remember(Component station, bool fuel, ItemDrop input)
    {
        if (!input || !TryKey(station, fuel, out var key)) return;
        Choices[key] = input.gameObject.name;
        StationHoverQueries.Reset();
    }

    internal static void Reset()
    {
        Choices.Clear();
        StationHoverQueries.Reset();
    }
}
