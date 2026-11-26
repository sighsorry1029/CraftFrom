using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace CraftFrom;

// Each foreign inventory keeps its owning item or network object. Debits always
// recheck that owner before changing the inventory and before persisting it.
internal abstract class ExtraInventory
{
    internal Inventory Inventory;
    internal bool Mutating;
    internal virtual Component Target => null;
    internal virtual ItemDrop.ItemData Parent => null;
    internal virtual bool PersistsParentData => false;
    internal abstract bool Ready();
    internal virtual bool Allows(ItemDrop.ItemData item) => true;
    internal virtual bool BeforeRemove(ItemDrop.ItemData item) => Allows(item);
    internal abstract void Save();
    internal virtual void SaveRestored() => Save();
}

internal static class MaterialSources
{
    private static ConditionalWeakTable<Inventory, ExtraInventory> Extra = new();
    internal static void Register(ExtraInventory source)
    {
        Extra.Remove(source.Inventory);
        Extra.Add(source.Inventory, source);
    }
    internal static void Forget(ExtraInventory source)
    {
        if (Extra.TryGetValue(source.Inventory, out var current) && ReferenceEquals(current, source))
            Extra.Remove(source.Inventory);
    }
    internal static ExtraInventory Find(Inventory inventory) =>
        inventory != null && Extra.TryGetValue(inventory, out var source) ? source : null;
    internal static bool IsWorld(Inventory inventory, Container chest) => chest || Find(inventory)?.Target != null;
    internal static bool Allows(Inventory inventory, ItemDrop.ItemData item) => !PathOfValheiman.Locked(item) && (Find(inventory)?.Allows(item) ?? true);

    internal static IEnumerable<(Inventory Inventory, Container Chest)> Read(Player player, IReadOnlyList<Container> chests, Vector3 origin, bool byDistance = true, bool allowWorld = true)
    {
        var visited = new HashSet<Inventory>();
        var backpack = player.GetInventory();
        if (backpack != null && visited.Add(backpack)) yield return (backpack, null);
        if (!(ChestCatalog.Range > 0f)) yield break;
        foreach (var carried in CarriedContainers.Read(player))
            if (visited.Add(carried.Inventory)) yield return (carried.Inventory, null);
        foreach (var inventory in CarriedMaterialProviders.Read(player))
            if (visited.Add(inventory)) yield return (inventory, null);
        if (!allowWorld) yield break;
        var drawers = DrawerStorage.RefreshNearby(player, collectSources: true);
        if (drawers.Count == 0)
        {
            // Ordinary callers already supply the catalog's cached distance order.
            foreach (var chest in chests)
                if (chest && MaterialPolicies.SourceAllowed(chest) && visited.Add(chest.GetInventory()))
                    yield return (chest.GetInventory(), chest);
            yield break;
        }
        var world = new List<(Inventory Inventory, Container Chest, Component Target)>();
        foreach (var chest in chests)
            if (chest && MaterialPolicies.SourceAllowed(chest))
                world.Add((chest.GetInventory(), chest, chest));
        foreach (var drawer in drawers)
            world.Add((drawer.Inventory, null, drawer.Target));
        foreach (var source in world.OrderBy(s => byDistance ? (s.Target.transform.position - origin).sqrMagnitude : 0f)
                     .ThenBy(s => s.Target.GetComponent<ZNetView>()?.GetZDO()?.m_uid.UserID ?? 0)
                     .ThenBy(s => s.Target.GetComponent<ZNetView>()?.GetZDO()?.m_uid.ID ?? 0))
            if (source.Inventory != null && visited.Add(source.Inventory)) yield return (source.Inventory, source.Chest);
    }

    internal static bool Ready(Inventory inventory, Container chest)
    {
        if (chest) return ChestAuthority.Ready(chest);
        var source = Find(inventory);
        return source == null || (ChestCatalog.Range > 0f && source.Ready());
    }

    internal static bool Remove(Inventory inventory, ItemDrop.ItemData item, int amount)
    {
        var source = Find(inventory);
        if (PathOfValheiman.Locked(item)) return false;
        if (source != null && (!(ChestCatalog.Range > 0f) || !source.Ready() || !source.BeforeRemove(item))) return false;
        if (source != null) source.Mutating = true;
        try
        {
            int before = item.m_stack;
            if (amount <= 0 || before < amount || !inventory.ContainsItem(item) || !inventory.RemoveItem(item, amount)) return false;
            if (inventory.ContainsItem(item) != (before > amount) || before > amount && item.m_stack != before - amount)
                throw new InvalidOperationException("Material source did not remove the exact selected stack.");
            source?.Save();
            return true;
        }
        finally { if (source != null) source.Mutating = false; }
    }

    internal static void Persist(Inventory inventory, Container chest)
    {
        if (chest) ChestAuthority.Persist(chest);
        else Find(inventory)?.Save();
    }

    internal static Component[] Targets(IEnumerable<Inventory> inventories) =>
        inventories.Select(i => Find(i)?.Target).Where(t => t).Distinct().ToArray();

    internal static InventorySnapshot[] Snapshots(IEnumerable<Inventory> inventories, Player player)
    {
        // Native crafting mods can route an output into an equipped carrier.
        // Capture those inventories even when the input used a different source.
        return inventories.Concat(CarriedContainers.Read(player).Select(s => s.Inventory))
            .Append(player.GetInventory()).Distinct().Select(i => new InventorySnapshot(i)).ToArray();
    }

    internal static void Restored(Inventory inventory) => Find(inventory)?.SaveRestored();

    internal static void Reset()
    {
        CarriedContainers.Reset();
        CarriedMaterialProviders.Reset();
        DrawerStorage.Reset();
        Extra = new ConditionalWeakTable<Inventory, ExtraInventory>();
    }
}
