using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace CraftFrom;

internal readonly struct CookingProgress
{
    internal readonly int Slot;
    internal readonly ItemDrop Item;
    internal readonly string Text;
    internal readonly bool CollectNext;

    internal CookingProgress(int slot, ItemDrop item, string text, bool collectNext)
    {
        Slot = slot;
        Item = item;
        Text = text;
        CollectNext = collectNext;
    }
}

internal static class StationHoverTime
{
    private const string TimerColor = "#FFD138";
    private static CookingStation cachedCooking;
    private static ZDO cachedState;
    private static uint cachedRevision;
    private static bool cachedKorean;
    private static float nextSlotCheck;
    private static IReadOnlyList<CookingProgress> cachedSlots = Array.Empty<CookingProgress>();
    private static int lastSeconds = -1, lastQueued, lastCapacity;
    private static bool lastSmelter, lastKorean, warned;
    private static string lastOriginal, lastDecorated;

    private static ZDO VisibleState(Component station)
    {
        if (!station || !Plugin.HoverPatchesReady || Plugin.BuildingAndProductionEnabled?.Value != true ||
            Plugin.HoverStandaloneEnabled?.Value != true || !StationHoverRouting.AllowStandaloneTime()) return null;
        var player = Player.m_localPlayer;
        if (!player || player.IsDead() || player.IsTeleporting()) return null;
        using (ChestAuthority.ReadOnlyQuery())
        {
            // Leave a pending ownership proof for the normal authority lifecycle.
            if (!ChestAuthority.CanQuery(station)) return null;
            var view = ProductionFacilities.View(station);
            return view && view.IsValid() ? view.GetZDO() : null;
        }
    }

    // Called from the actual smelter input switch and Fermenter.GetHoverText.
    // Rows control icon space; a countdown is part of the native hover text.
    internal static string Append(Component station, bool fuel, string original)
    {
        if (fuel || string.IsNullOrEmpty(original) || !(station is Smelter || station is Fermenter)) return original;
        try
        {
            var state = VisibleState(station);
            if (state == null) return original;
            double remaining;
            bool smelting = station is Smelter;
            int queued = 0, capacity = 0;
            if (station is Smelter smelter)
            {
                // Native UpdateSmelter advances work only while active and scales it by wind power.
                queued = state.GetInt(ZDOVars.s_queued);
                capacity = smelter.m_maxOre;
                if (queued <= 0 || string.IsNullOrEmpty(state.GetString(ZDOVars.s_item0)) ||
                    !(smelter.m_secPerProduct > 0f) || !smelter.IsActive()) return original;
                float power = smelter.m_windmill ? smelter.m_windmill.GetPowerOutput() : 1f;
                if (!(power > 0f) || float.IsInfinity(power)) return original;
                remaining = (smelter.m_secPerProduct - state.GetFloat(ZDOVars.s_bakeTimer)) / (double)power;
            }
            else
            {
                var fermenter = (Fermenter)station;
                if (state.GetInt(ZDOVars.s_content) == 0 || !ZNet.instance ||
                    !ProductionFacilities.FermenterHasRoof(fermenter) || ProductionFacilities.FermenterExposed(fermenter))
                    return original;
                // Reading elapsed time never calls UpdateCover, which can reset the batch.
                double elapsed = ProductionFacilities.FermentationTime(fermenter);
                if (elapsed < 0d || elapsed > fermenter.m_fermentationDuration) return original;
                remaining = fermenter.m_fermentationDuration - elapsed;
            }
            if (!TrySeconds(remaining, out int seconds)) return original;
            bool korean = IsKorean();
            if (seconds == lastSeconds && queued == lastQueued && capacity == lastCapacity &&
                smelting == lastSmelter && korean == lastKorean && original == lastOriginal)
                return lastDecorated;
            int lineEnd = original.IndexOf('\n');
            int insertion = lineEnd < 0 ? original.Length : lineEnd;
            string timer = "<color=" + TimerColor + ">" + (smelting ? Seconds(seconds, korean) : Clock(seconds)) + "</color>";
            if (smelting)
            {
                string marker = $"({queued}/{capacity})";
                int index = original.IndexOf(marker, StringComparison.Ordinal);
                if (index >= 0 && index < insertion) insertion = index + marker.Length;
            }
            string annotation = (smelting ? " " : "\n") + timer;
            lastDecorated = string.CompareOrdinal(original, insertion, annotation, 0, annotation.Length) == 0
                ? original : original.Insert(insertion, annotation);
            lastOriginal = original;
            lastSeconds = seconds;
            lastQueued = queued;
            lastCapacity = capacity;
            lastSmelter = smelting;
            lastKorean = korean;
            return lastDecorated;
        }
        catch (Exception error) { Warn(error); return original; }
    }

    internal static IReadOnlyList<CookingProgress> CookingSlots(CookingStation station)
    {
        try
        {
            var state = VisibleState(station);
            if (state == null || station.m_slots == null) return Array.Empty<CookingProgress>();
            bool korean = IsKorean();
            if (ReferenceEquals(station, cachedCooking) && ReferenceEquals(state, cachedState) &&
                state.DataRevision == cachedRevision && korean == cachedKorean && Time.unscaledTime < nextSlotCheck)
                return cachedSlots;

            var slots = ReadSlots(station, state, korean);
            if (!SameSlots(slots, cachedSlots)) cachedSlots = slots.AsReadOnly();
            cachedCooking = station;
            cachedState = state;
            cachedRevision = state.DataRevision;
            cachedKorean = korean;
            // Heat and recipe settings can change independently of the replicated slot record.
            nextSlotCheck = Time.unscaledTime + 0.5f;
            return cachedSlots;
        }
        catch (Exception error) { Warn(error); return Array.Empty<CookingProgress>(); }
    }

    private static List<CookingProgress> ReadSlots(CookingStation station, ZDO state, bool korean)
    {
        var slots = new List<CookingProgress>();
        bool fueled = station.m_useFuel && state.GetFloat(ZDOVars.s_fuel) > 0f;
        bool active = (station.m_requireFire && ProductionPlanner.FireLit(station)) || (fueled && station.m_useFueldWhileEmpty);
        // Ovens configured to save fuel stop cooking once every occupied slot is collectable.
        if (fueled && !active)
        {
            for (int slot = 0; slot < station.m_slots.Length; slot++)
            {
                string prefab = state.GetString("slot" + slot);
                if (string.IsNullOrEmpty(prefab)) continue;
                FindItem(station, prefab, out _, out bool done);
                if (!done) { active = true; break; }
            }
        }
        bool foundCollectable = false;
        for (int slot = 0; slot < station.m_slots.Length; slot++)
        {
            string key = "slot" + slot;
            string name = state.GetString(key);
            if (string.IsNullOrEmpty(name)) continue;
            var conversion = FindItem(station, name, out var item, out bool collectable);
            bool collectNext = collectable && !foundCollectable;
            foundCollectable |= collectable;
            if (!item || item.m_itemData?.m_shared == null) continue;

            int phase = state.GetInt("slotstatus" + slot);
            float cooked = state.GetFloat(key);
            string text;
            if (phase == 0)
            {
                text = conversion != null && TrySeconds(conversion.m_cookTime - cooked, out int seconds)
                    ? Seconds(seconds, korean) : "";
                if (!active) text = (korean ? "일시 정지" : "Paused") + (text.Length > 0 ? "\n" + text : "");
            }
            else if (phase == 1)
            {
                text = korean ? "익음" : "Ready";
                if (active && station.m_canOvercookItems && station.m_overCookedItem && conversion != null &&
                    TrySeconds(2d * conversion.m_cookTime - cooked, out int seconds))
                    text += "\n" + (korean ? "타기까지 " : "Burns in ") + Seconds(seconds, korean);
            }
            else if (phase == 2) text = korean ? "탐" : "Burnt";
            else text = "";
            slots.Add(new CookingProgress(slot, item, text, collectNext));
        }
        return slots;
    }

    // Match the same first conversion and item prefab names as GetItemConversion / IsItemDone.
    private static CookingStation.ItemConversion FindItem(CookingStation station, string name, out ItemDrop item, out bool done)
    {
        item = station.m_overCookedItem;
        done = item && item.name == name;
        if (done) return null;
        if (station.m_conversion != null)
            foreach (var conversion in station.m_conversion)
            {
                if (conversion == null) continue;
                done = conversion.m_to && conversion.m_to.name == name;
                if (done || (conversion.m_from && conversion.m_from.name == name))
                {
                    item = done ? conversion.m_to : conversion.m_from;
                    return conversion;
                }
            }
        var prefab = ObjectDB.instance ? ObjectDB.instance.GetItemPrefab(name) : null;
        item = prefab ? prefab.GetComponent<ItemDrop>() : null;
        return null;
    }

    private static bool SameSlots(List<CookingProgress> current, IReadOnlyList<CookingProgress> previous)
    {
        if (current.Count != previous.Count) return false;
        for (int i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = previous[i];
            if (a.Slot != b.Slot || !ReferenceEquals(a.Item, b.Item) || a.Text != b.Text || a.CollectNext != b.CollectNext)
                return false;
        }
        return true;
    }

    private static bool IsKorean()
    {
        string language = Localization.instance?.GetSelectedLanguage();
        return string.Equals(language, "Korean", StringComparison.OrdinalIgnoreCase) || language == "한국어";
    }

    private static bool TrySeconds(double remaining, out int seconds)
    {
        seconds = 0;
        if (double.IsNaN(remaining) || double.IsInfinity(remaining)) return false;
        seconds = (int)Math.Min(int.MaxValue, Math.Max(1d, Math.Ceiling(remaining)));
        return true;
    }

    private static string Seconds(int seconds, bool korean) =>
        seconds.ToString(CultureInfo.InvariantCulture) + (korean ? "초" : "s");

    internal static string Clock(int seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return seconds >= 3600
            ? (seconds / 3600).ToString(CultureInfo.InvariantCulture) + time.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
            : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    private static void Warn(Exception error)
    {
        if (warned) return;
        warned = true;
        Plugin.Log?.LogWarning("Could not display station processing time: " + error.GetBaseException().Message);
    }

    internal static void Reset()
    {
        cachedCooking = null;
        cachedState = null;
        cachedSlots = Array.Empty<CookingProgress>();
        nextSlotCheck = 0f;
        lastSeconds = -1;
        lastOriginal = lastDecorated = null;
        warned = false;
    }
}
