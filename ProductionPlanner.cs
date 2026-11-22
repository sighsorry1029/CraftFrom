using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

internal static class ProductionAccess
{
    internal static bool CanUse(Component station, Vector3 position, long playerId)
    {
        if (!ProductionPlanner.Supported(station) || !station ||
            !(station is Behaviour behaviour) || !behaviour.isActiveAndEnabled || playerId == 0) return false;
        var view = ProductionFacilities.View(station);
        return view && view.IsValid() && (station.transform.position - position).sqrMagnitude <= 25f &&
            ChestCatalog.HasWardAccess(station.transform.position, playerId, station);
    }
}

internal sealed class ProductionDebit
{
    internal Inventory Inventory;
    internal Container Chest;
    internal ItemDrop.ItemData Item;
    internal ItemDrop Input;
    internal int Amount;
}

internal static class ProductionPlanner
{
    internal static bool Supported(Component station) => station is CookingStation || station is Smelter || station is Fireplace ||
        station is Fermenter || station is ShieldGenerator || station is Turret;
    internal static bool Supports(Component station, bool fuel) => station && (station switch
    {
        Fireplace fire => fuel && fire.m_canRefill && !fire.m_infiniteFuel && fire.m_fuelItem &&
            fire.m_maxFuel > 0f && !float.IsInfinity(fire.m_maxFuel),
        CookingStation cooking => !fuel || cooking.m_useFuel && cooking.m_fuelItem && cooking.m_maxFuel > 0,
        Smelter smelter => !fuel || smelter.m_fuelItem && smelter.m_maxFuel > 0,
        Fermenter fermenter => !fuel && fermenter.m_conversion != null && fermenter.m_conversion.Any(c => c?.m_from),
        ShieldGenerator shield => fuel && shield.m_maxFuel > 0 && shield.m_fuelItems != null && shield.m_fuelItems.Any(x => x),
        Turret turret => !fuel && turret.m_maxAmmo > 0 && turret.m_allowedAmmo != null && turret.m_allowedAmmo.Any(x => x.m_ammo),
        _ => false
    });

    internal static readonly Func<CookingStation, bool> FireLit = AccessTools.MethodDelegate<Func<CookingStation, bool>>(
        AccessTools.DeclaredMethod(typeof(CookingStation), "IsFireLit"));
    internal static readonly Func<CookingStation, bool> HaveDone = AccessTools.MethodDelegate<Func<CookingStation, bool>>(
        AccessTools.DeclaredMethod(typeof(CookingStation), "HaveDoneItem"));
    internal static readonly Func<CookingStation, int> FreeSlot = AccessTools.MethodDelegate<Func<CookingStation, int>>(
        AccessTools.DeclaredMethod(typeof(CookingStation), "GetFreeSlot"));

    internal static ItemDrop[] Inputs(Component station, bool fuel)
    {
        if (!Supports(station, fuel)) return Array.Empty<ItemDrop>();
        if (station is Fireplace fire) return new[] { fire.m_fuelItem };
        if (station is Fermenter fermenter) return fermenter.m_conversion.Where(c => c?.m_from).Select(c => c.m_from).ToArray();
        if (station is ShieldGenerator shield) return shield.m_fuelItems.Where(x => x).ToArray();
        if (station is Turret turret) return turret.m_allowedAmmo.Select(x => x.m_ammo).Where(x => x &&
            !ProductionFacilities.TurretTrophy(turret, x.m_itemData) &&
            (turret.GetAmmo() <= 0 || turret.GetAmmoType() == x.gameObject.name)).ToArray();
        if (station is Smelter smelter)
            return fuel ? new[] { smelter.m_fuelItem }.Where(x => x).ToArray() :
                smelter.m_conversion.Where(x => x?.m_from).Select(x => x.m_from).ToArray();
        if (station is CookingStation cooking)
            return fuel ? new[] { cooking.m_fuelItem }.Where(x => x).ToArray() :
                cooking.m_conversion.Where(x => x?.m_from).Select(x => x.m_from).ToArray();
        return Array.Empty<ItemDrop>();
    }

    internal static int Capacity(Component station, bool fuel)
    {
        if (!Supports(station, fuel)) return 0;
        var view = ProductionFacilities.View(station);
        if (!view || !view.IsValid()) return 0;
        var zdo = view.GetZDO();
        if (fuel)
        {
            float current = ProductionFacilities.Fuel(station);
            if (float.IsNaN(current) || float.IsInfinity(current) || !(FuelAfterOne(station, current) > current)) return 0;
            if (station is Fireplace fire)
            {
                // Fireplace accepts another whole item only while ceil(fuel) is
                // below its float maximum; its receiver clamps the final unit.
                double remaining = Math.Ceiling(fire.m_maxFuel) - Math.Ceiling(Math.Max(0f, current));
                return (int)Math.Min(int.MaxValue, Math.Max(0d, remaining));
            }
            int max = station is Smelter s ? s.m_maxFuel : station is ShieldGenerator shield ? shield.m_maxFuel : ((CookingStation)station).m_maxFuel;
            float available = max - current;
            return float.IsNaN(available) || float.IsInfinity(available) ? 0 : Math.Max(0, Mathf.FloorToInt(available));
        }
        if (station is Smelter smelter) return Math.Max(0, smelter.m_maxOre - zdo.GetInt(ZDOVars.s_queued));
        if (station is Fermenter fermenter) return PovStations.PromotionPending(fermenter) ? 0 : ProductionFacilities.FermenterEmpty(fermenter) ? (PovStations.Double(fermenter) ? 2 : 1) : PovStations.Second(fermenter,true) ? 1 : 0;
        if (station is Turret turret) return turret.GetAmmo() < 0 ? 0 : Math.Max(0, turret.m_maxAmmo - turret.GetAmmo());
        var cooking = (CookingStation)station;
        if (cooking.m_requireFire && !FireLit(cooking)) return 0;
        int free = 0;
        for (int i = 0; i < cooking.m_slots.Length; ++i)
            if (zdo.GetString("slot" + i) == "") ++free;
        return free;
    }

    internal static float FuelAfterOne(Component station, float current) => station is Fireplace fire ?
        Mathf.Clamp(Mathf.Clamp(current, 0f, fire.m_maxFuel) + 1f, 0f, fire.m_maxFuel) : current + 1f;

    internal static int Limit(Component station, bool fuel, bool fillAll)
    {
        int capacity = Capacity(station, fuel);
        return fillAll ? capacity : Math.Min(capacity, 1);
    }

    private static bool AutomaticAmmo(Turret turret, ItemDrop.ItemData item) => item?.m_shared != null &&
        (item.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Ammo || item.m_shared.m_itemType == ItemDrop.ItemData.ItemType.AmmoNonEquipable ||
            item.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Consumable) && item.m_shared.m_ammoType == turret.m_ammoType;

    internal static bool Accepts(Component station, bool fuel, ItemDrop.ItemData item, bool automatic = false)
    {
        // Also used after debit, when a successfully removed final stack is zero.
        // Stock availability is checked separately before payment.
        if (!Supports(station, fuel) || item?.m_shared == null || !item.m_dropPrefab || item.m_worldLevel < Game.m_worldLevel) return false;
        if (station is Turret turret)
            return (!automatic || AutomaticAmmo(turret, item)) && !ProductionFacilities.TurretTrophy(turret, item) && ProductionFacilities.TurretAmmoAllowed(turret, item) &&
                (turret.GetAmmo() <= 0 || turret.GetAmmoType() == item.m_dropPrefab.name);
        return Inputs(station, fuel).Any(input => Matches(item, input));
    }

    // Turrets cannot mix ammunition within one fill. Choose once using the same
    // backpack-grid/list/chest ordering, then plan only that prefab for this batch.
    internal static List<ProductionDebit> PlanStation(Player player, Component station, bool fuel,
        IReadOnlyList<Container> chests, int limit, ItemDrop.ItemData selected = null, bool batchCook = false)
    {
        if (batchCook && selected != null && !fuel && station is CookingStation)
        {
            var inputs = Inputs(station, false);
            var origin = station.transform.position;
            var order = Plan(player, inputs, chests, limit, selected, origin: origin);
            if (order.Count == 0) return order;
            limit -= order[0].Amount;
            if (limit <= 0) return order;
            var first = order[0].Input;
            var same = Plan(player, new[] { first }, chests, limit, filter: i => i != selected, origin: origin);
            order.AddRange(same);
            limit -= same.Sum(d => d.Amount);
            if (limit > 0) order.AddRange(Plan(player, inputs, chests, limit, filter: i => !Matches(i, first), origin: origin));
            return order;
        }
        if (!(station is Turret turret)) return Plan(player, Inputs(station, fuel), chests, limit, selected, origin: station.transform.position);
        if (!Supports(station, fuel) || limit <= 0) return new List<ProductionDebit>();
        ItemDrop chosen;
        if (selected != null)
        {
            if (!Accepts(station, fuel, selected)) return new List<ProductionDebit>();
            chosen = turret.m_allowedAmmo.Select(a => a.m_ammo).FirstOrDefault(a => Matches(selected, a));
        }
        else chosen = Plan(player, Inputs(station, fuel), chests, 1, filter: item => AutomaticAmmo(turret, item),
            origin: station.transform.position).FirstOrDefault()?.Input;
        if (!chosen) return new List<ProductionDebit>();
        // Native GetAmmoType can be fixed by m_defaultAmmo. Another allowed item
        // is accepted once while empty, but cannot continue after that first unit.
        if (turret.GetAmmo() <= 0 && turret.m_defaultAmmo && turret.m_defaultAmmo.name != chosen.name) limit = Math.Min(limit, 1);
        return Plan(player, new[] { chosen }, chests, limit, selected, selected == null ? item => AutomaticAmmo(turret, item) : null,
            station.transform.position);
    }

    // One ordering shared by preview and payment: backpack grid first. Chest-only
    // inputs retain conversion order, then station-distance source order and grid order.
    internal static List<ProductionDebit> Plan(Player player, ItemDrop[] inputs, IReadOnlyList<Container> chests,
        int limit, ItemDrop.ItemData selected = null, Func<ItemDrop.ItemData, bool> filter = null, Vector3? origin = null)
    {
        var result = new List<ProductionDebit>();
        if (!player || limit <= 0) return result;
        var hand = player.GetInventory();
        if (selected != null)
        {
            var input = inputs.FirstOrDefault(x => Matches(selected, x));
            if (input && hand.ContainsItem(selected) && Eligible(selected))
                result.Add(new ProductionDebit { Inventory = hand, Item = selected, Input = input, Amount = Math.Min(limit, selected.m_stack) });
            return result;
        }
        var seen = new HashSet<ItemDrop.ItemData>();
        var grids = new Dictionary<Inventory, List<ItemDrop.ItemData>>();
        Take(hand, null, inputs, null, grids, seen, result, ref limit, filter);
        var sources = MaterialSources.Read(player, chests, origin ?? player.transform.position)
            .Where(s => s.Inventory != hand).ToArray();
        foreach (var source in sources)
            if (!MaterialSources.IsWorld(source.Inventory, source.Chest))
                Take(source.Inventory, source.Chest, inputs, null, grids, seen, result, ref limit, filter);
        foreach (var input in inputs)
        {
            if (limit <= 0) break;
            if (!input) continue;
            foreach (var source in sources)
            {
                if (limit <= 0) break;
                if (MaterialSources.IsWorld(source.Inventory, source.Chest) && player.IsKnownMaterial(input.m_itemData.m_shared.m_name))
                    Take(source.Inventory, source.Chest, inputs, input, grids, seen, result, ref limit, filter);
            }
        }
        return result;
    }

    internal static bool Eligible(ItemDrop.ItemData item) => item != null && item.m_stack > 0 && item.m_worldLevel >= Game.m_worldLevel;
    internal static bool Matches(ItemDrop.ItemData item, ItemDrop input) => item?.m_dropPrefab && input &&
        item.m_dropPrefab.name == input.gameObject.name && item.m_shared.m_name == input.m_itemData.m_shared.m_name;

    internal static bool HasInventoryChoice(Inventory hand, Component station, ItemDrop[] inputs, IReadOnlyList<ProductionDebit> plan)
    {
        if (inputs.Length < 2 || plan.Count == 0 || plan[0].Inventory != hand) return false;
        var first = plan[0].Input;
        // A turret's plan is already restricted to a single ammo type. Moving a different
        // eligible stack to the first slot can still change the choice for an empty turret.
        if (station is Turret turret)
        {
            foreach (var item in hand.GetAllItems())
            {
                if (!Eligible(item) || Matches(item, first) || !AutomaticAmmo(turret, item) || !MaterialSources.Allows(hand, item)) continue;
                foreach (var input in inputs)
                    if (Matches(item, input)) return true;
            }
            return false;
        }
        for (int i = 1; i < plan.Count && plan[i].Inventory == hand; ++i)
            if (plan[i].Input != first) return true;
        return false;
    }

    private static void Take(Inventory inventory, Container chest, ItemDrop[] inputs, ItemDrop onlyInput,
        Dictionary<Inventory, List<ItemDrop.ItemData>> grids, HashSet<ItemDrop.ItemData> seen,
        List<ProductionDebit> result, ref int remaining, Func<ItemDrop.ItemData, bool> filter)
    {
        if (inventory == null) return;
        if (!grids.TryGetValue(inventory, out var items))
        {
            items = inventory.GetAllItemsInGridOrder();
            grids.Add(inventory, items);
        }
        foreach (var item in items)
        {
            if (remaining <= 0) break;
            if (!Eligible(item) || seen.Contains(item) || !MaterialSources.Allows(inventory, item) || filter != null && !filter(item)) continue;
            var input = onlyInput ? (Matches(item, onlyInput) ? onlyInput : null) : inputs.FirstOrDefault(candidate => Matches(item, candidate));
            if (!input) continue;
            seen.Add(item);
            int amount = Math.Min(remaining, item.m_stack);
            result.Add(new ProductionDebit { Inventory = inventory, Chest = chest, Item = item, Input = input, Amount = amount });
            remaining -= amount;
        }
    }
}

// This read-only contract is consumed by optional station hint integrations.
public static partial class API
{
    public static int ContractVersion => 1;

    public static ItemDrop[] GetStationInputs(Component station)
    {
        using var query = ChestAuthority.ReadOnlyQuery();
        if (!ProductionPlanner.Supports(station, false) || !Player.m_localPlayer ||
            !ProductionExecution.Available(station) || !ChestAuthority.CanQuery(station)) return null;
        return ProductionPlanner.PlanStation(Player.m_localPlayer, station, false,
            ChestCatalog.Nearby(Player.m_localPlayer, station), int.MaxValue).Select(d => d.Input).Distinct().ToArray();
    }

    public static int CountStationFuel(Component station)
    {
        using var query = ChestAuthority.ReadOnlyQuery();
        if (!ProductionPlanner.Supports(station, true) || !Player.m_localPlayer ||
            !ProductionExecution.Available(station) || !ChestAuthority.CanQuery(station)) return -1;
        return ProductionPlanner.PlanStation(Player.m_localPlayer, station, true,
            ChestCatalog.Nearby(Player.m_localPlayer, station), int.MaxValue).Sum(d => d.Amount);
    }
}
