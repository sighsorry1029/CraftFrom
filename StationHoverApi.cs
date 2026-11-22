using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CraftFrom;

// Values belong to this preview, never to a live source inventory. Items are
// prefab descriptors, not the mutable ItemData stacks that would be debited.
public sealed class StationHoverPreview
{
    public string Status { get; }
    public IReadOnlyList<ItemDrop> Items { get; }
    public IReadOnlyList<int> Available { get; }
    public IReadOnlyList<int> Planned { get; }
    public IReadOnlyList<int> Backpack { get; }
    public int NextIndex { get; }
    public bool FillAll { get; }
    internal int CompletedSlots { get; }
    internal bool HasInventoryChoice { get; }

    internal StationHoverPreview(string status, ItemDrop[] items, int[] available, int[] planned,
        int[] backpack, int nextIndex, bool fillAll, int completedSlots = 0, bool hasInventoryChoice = false)
    {
        Status = status;
        Items = Array.AsReadOnly(items);
        Available = Array.AsReadOnly(available);
        Planned = Array.AsReadOnly(planned);
        Backpack = Array.AsReadOnly(backpack);
        NextIndex = nextIndex;
        FillAll = fillAll;
        CompletedSlots = completedSlots;
        HasInventoryChoice = hasInventoryChoice;
    }
}

public static partial class API
{
    // Separate from the existing station/material contracts; callers can keep
    // using those APIs unchanged when this optional display contract is absent.
    public static int HoverContractVersion => 1;
    public static bool IsStationFillAllRequested() => ProductionExecution.FillAllRequested();
    public static StationHoverPreview GetStationHoverPreview(Component station, bool fuel, bool fillAll)
        => StationHoverQueries.Get(station, fuel, fillAll);
}

internal static class StationHoverQueries
{
    private const float CacheSeconds = 0.2f;
    private static Player cachedPlayer;
    private static Component cachedStation;
    private static Inventory cachedInventory;
    private static ZDO cachedState;
    private static uint cachedDataRevision;
    private static long cachedOwner, cachedRevision, cachedOrdering;
    private static int cachedWorld;
    private static bool cachedFuel, cachedFillAll, cachedBusy;
    private static string cachedStatus;
    private static Vector3 cachedPlayerPosition, cachedStationPosition;
    private static float expiresAt;
    private static StationHoverPreview cached;

    internal static void Reset()
    {
        cached = null;
        cachedPlayer = null;
        cachedStation = null;
        cachedInventory = null;
        cachedState = null;
        expiresAt = 0;
    }

    private static StationHoverPreview Empty(string status, bool fillAll) => new(status,
        Array.Empty<ItemDrop>(), Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(), -1, fillAll);

    internal static StationHoverPreview Get(Component station, bool fuel, bool fillAll)
    {
        if (!station || !ProductionPlanner.Supports(station, fuel)) return Empty("unsupported", fillAll);
        var player = Player.m_localPlayer;
        if (!player || player.IsDead() || player.IsTeleporting() || !ProductionExecution.Available(station))
            return Empty("unavailable", fillAll);

        // A hover must not complete a pending ownership proof by loading an
        // inventory. Transactions and the existing authority lifecycle do that.
        using (ChestAuthority.ReadOnlyQuery())
        {
            if (!ChestAuthority.CanQuery(station)) return Empty("unavailable", fillAll);
            var view = ProductionFacilities.View(station);
            var state = view && view.IsValid() ? view.GetZDO() : null;
            if (state == null) return Empty("unavailable", fillAll);
            var chests = ChestCatalog.Nearby(player, station);
            bool busy = ProductionExecution.IsBusy || ChestAuthority.IsBusy;
            // Fermentation time and cached shelter flags can change without a
            // ZDO revision. Other stations retain the normal short query cache.
            string status = station is Fermenter ? Status(station, fuel, busy) : null;
            var point = player.transform.position;
            var stationPoint = station.transform.position;
            if (cached != null && ReferenceEquals(cachedPlayer, player) && ReferenceEquals(cachedStation, station) &&
                ReferenceEquals(cachedInventory, player.GetInventory()) && ReferenceEquals(cachedState, state) &&
                cachedDataRevision == state.DataRevision && cachedOwner == state.GetOwner() &&
                cachedRevision == ChestCatalog.Revision && cachedOrdering == ChestCatalog.OrderingRevision &&
                cachedWorld == Game.m_worldLevel && cachedFuel == fuel && cachedFillAll == fillAll && cachedBusy == busy &&
                (status == null || cachedStatus == status) &&
                cachedPlayerPosition.Equals(point) && cachedStationPosition.Equals(stationPoint) && Time.unscaledTime < expiresAt)
                return cached;

            int completedSlots = !busy && !fuel && station is CookingStation cooking
                ? CookingCollection.ReadyCount(cooking) : 0;
            var inputs = ProductionPlanner.Inputs(station, fuel);
            if (inputs.Length == 0 && completedSlots == 0) return Empty("unsupported", fillAll);
            // A cached membership list may predate a ward/open-state change.
            // Recheck eligibility without acquiring, loading, saving or debiting.
            var sources = chests.Where(c => c && ChestCatalog.CanUse(c, point, player.GetPlayerID(), ChestCatalog.Range) &&
                ChestAuthority.CanQuery(c)).ToArray();
            var plan = ProductionPlanner.PlanStation(player, station, fuel, sources, int.MaxValue);
            status ??= Status(station, fuel, busy, completedSlots);
            int limit = status == "ready" ? ProductionPlanner.Limit(station, fuel, fillAll || PovStations.BatchCook(station,fuel)) : 0;

            bool choice = limit > 0 && ProductionPlanner.HasInventoryChoice(player.GetInventory(), station, inputs, plan);
            cached = Summarize(plan, status, limit, fillAll, completedSlots, choice);
            cachedPlayer = player;
            cachedStation = station;
            cachedInventory = player.GetInventory();
            cachedState = state;
            cachedDataRevision = state.DataRevision;
            cachedOwner = state.GetOwner();
            cachedRevision = ChestCatalog.Revision;
            cachedOrdering = ChestCatalog.OrderingRevision;
            cachedWorld = Game.m_worldLevel;
            cachedFuel = fuel;
            cachedFillAll = fillAll;
            cachedBusy = busy;
            cachedStatus = status;
            cachedPlayerPosition = point;
            cachedStationPosition = stationPoint;
            expiresAt = Time.unscaledTime + CacheSeconds;
            return cached;
        }
    }

    private static string Status(Component station, bool fuel, bool busy, int completedSlots = 0)
    {
        if (busy) return "busy";
        if (station is Fermenter fermenter)
        {
            if (PovStations.Ready(fermenter)) return "collect";
            // Match the native tooltip's cached shelter state. Refreshing cover
            // here can reset the fermentation timer and would make hover mutate.
            if (!PovStations.Second(fermenter) && !ProductionFacilities.FermenterHasRoof(fermenter)) return "need-roof";
            if (!PovStations.Second(fermenter) && ProductionFacilities.FermenterExposed(fermenter)) return "exposed";
            if (!ProductionFacilities.FermenterEmpty(fermenter) && !PovStations.Second(fermenter)) return "fermenting";
        }
        if (!fuel && station is CookingStation cooking)
        {
            if (completedSlots > 0) return "collect";
            if (cooking.m_requireFire && !ProductionPlanner.FireLit(cooking)) return "need-fire";
        }
        return ProductionPlanner.Capacity(station, fuel) <= 0 ? "full" : "ready";
    }

    // These are candidate-type totals, not a flattened bulk queue. For B,A,B
    // the display is B,A while planned totals and the first paid input remain
    // derived from the unchanged, ordered debit sequence.
    internal static StationHoverPreview Summarize(IReadOnlyList<ProductionDebit> plan, string status, int limit, bool fillAll,
        int completedSlots = 0, bool hasInventoryChoice = false)
    {
        var items = new List<ItemDrop>();
        var byItem = new Dictionary<ItemDrop, int>();
        foreach (var debit in plan)
            if (!byItem.ContainsKey(debit.Input)) { byItem.Add(debit.Input, items.Count); items.Add(debit.Input); }
        var available = new int[items.Count];
        var planned = new int[items.Count];
        var backpack = new int[items.Count];
        int next = -1;
        foreach (var debit in plan)
        {
            int index = byItem[debit.Input];
            available[index] = AddClamped(available[index], debit.Amount);
            if (!MaterialSources.IsWorld(debit.Inventory, debit.Chest)) backpack[index] = AddClamped(backpack[index], debit.Amount);
            int take = Math.Min(limit, debit.Amount);
            if (take <= 0) continue;
            if (next < 0) next = index;
            planned[index] = AddClamped(planned[index], take);
            limit -= take;
        }
        return new StationHoverPreview(status, items.ToArray(), available, planned, backpack, next, fillAll, completedSlots, hasInventoryChoice);
    }

    private static int AddClamped(int left, int right) => (int)Math.Min(int.MaxValue, (long)left + right);
}
