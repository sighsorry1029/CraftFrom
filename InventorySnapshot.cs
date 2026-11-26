using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace CraftFrom;

// Vanilla may have already merged the output into an existing stack or removed
// the item being upgraded when it reaches payment. Keep original object identity,
// grid positions and provenance so a failed payment can undo either operation.
internal sealed class InventorySnapshot
{
    private static readonly Action<Inventory, bool, bool> Changed =
        AccessTools.MethodDelegate<Action<Inventory, bool, bool>>(AccessTools.DeclaredMethod(typeof(Inventory), "Changed", new[] { typeof(bool), typeof(bool) }));
    private readonly Inventory inventory;
    private readonly Entry[] entries;

    private readonly struct Entry
    {
        internal readonly ItemDrop.ItemData Item;
        internal readonly int Stack;
        internal readonly Vector2i Position;
        internal readonly bool Cheated;
        internal readonly ItemDrop.ItemData Values;
        internal readonly Dictionary<string, string> CustomData;

        internal Entry(ItemDrop.ItemData item)
        {
            Item = item;
            Stack = item.m_stack;
            Position = item.m_gridPos;
            Cheated = item.m_cheated;
            CustomData = item.m_customData;
            Values = new ItemDrop.ItemData
            {
                m_durability = item.m_durability, m_quality = item.m_quality, m_variant = item.m_variant,
                m_worldLevel = item.m_worldLevel, m_pickedUp = item.m_pickedUp, m_shared = item.m_shared,
                m_crafterID = item.m_crafterID, m_crafterName = item.m_crafterName, m_equipped = item.m_equipped,
                m_dropPrefab = item.m_dropPrefab, m_lastAttackTime = item.m_lastAttackTime, m_lastProjectile = item.m_lastProjectile,
                m_customData = item.m_customData == null ? null : new Dictionary<string, string>(item.m_customData)
            };
        }

        internal bool Matches() => Item.m_durability == Values.m_durability && Item.m_quality == Values.m_quality &&
            Item.m_variant == Values.m_variant && Item.m_worldLevel == Values.m_worldLevel && Item.m_pickedUp == Values.m_pickedUp &&
            ReferenceEquals(Item.m_shared, Values.m_shared) && Item.m_crafterID == Values.m_crafterID &&
            Item.m_crafterName == Values.m_crafterName && Item.m_equipped == Values.m_equipped &&
            Item.m_dropPrefab == Values.m_dropPrefab && Item.m_lastAttackTime == Values.m_lastAttackTime &&
            Item.m_lastProjectile == Values.m_lastProjectile && ReferenceEquals(Item.m_customData, CustomData) &&
            CustomMatches(CustomData, Values.m_customData);

        private static bool CustomMatches(Dictionary<string, string> current, Dictionary<string, string> saved) =>
            current == null ? saved == null : current.Count == saved.Count &&
                saved.All(p => current.TryGetValue(p.Key, out var value) && value == p.Value);

        internal void Restore(bool keepParentData)
        {
            Item.m_stack = Stack;
            Item.m_gridPos = Position;
            Item.m_cheated = Cheated;
            Item.m_durability = Values.m_durability; Item.m_quality = Values.m_quality; Item.m_variant = Values.m_variant;
            Item.m_worldLevel = Values.m_worldLevel; Item.m_pickedUp = Values.m_pickedUp; Item.m_shared = Values.m_shared;
            Item.m_crafterID = Values.m_crafterID; Item.m_crafterName = Values.m_crafterName; Item.m_equipped = Values.m_equipped;
            Item.m_dropPrefab = Values.m_dropPrefab; Item.m_lastAttackTime = Values.m_lastAttackTime; Item.m_lastProjectile = Values.m_lastProjectile;
            if (keepParentData) return;
            Item.m_customData = CustomData;
            if (CustomData == null) return;
            CustomData.Clear();
            foreach (var pair in Values.m_customData) CustomData.Add(pair.Key, pair.Value);
        }
    }

    internal InventorySnapshot(Inventory inventory)
    {
        this.inventory = inventory;
        var items = inventory.GetAllItems();
        entries = new Entry[items.Count];
        for (int i = 0; i < items.Count; i++) entries[i] = new Entry(items[i]);
    }

    private bool Matches(List<ItemDrop.ItemData> items)
    {
        if (items.Count != entries.Length) return false;
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Item != items[i] || entry.Item.m_stack != entry.Stack ||
                entry.Item.m_gridPos != entry.Position || entry.Item.m_cheated != entry.Cheated || !entry.Matches()) return false;
        }
        return true;
    }

    internal static void RestoreAll(InventorySnapshot[] snapshots)
    {
        // A registered provider validates and writes its own serialized carrier.
        // Restoring the backpack's older dictionary first would bypass that validation.
        HashSet<ItemDrop.ItemData> carriers = null;
        foreach (var snapshot in snapshots)
            if (MaterialSources.Find(snapshot.inventory) is { PersistsParentData: true } source)
                (carriers ??= new HashSet<ItemDrop.ItemData>()).Add(source.Parent);
        var dirty = new List<Inventory>();
        foreach (var snapshot in snapshots)
        {
            var items = snapshot.inventory.GetAllItems();
            if (snapshot.Matches(items)) continue;
            items.Clear();
            foreach (var entry in snapshot.entries)
            {
                entry.Restore(carriers?.Contains(entry.Item) == true);
                items.Add(entry.Item);
            }
            dirty.Add(snapshot.inventory);
        }
        // Restore all inventories before a change callback can inspect another one.
        Exception persistenceFailure = null;
        var external = dirty.Select(MaterialSources.Find).Where(s => s != null).Distinct().ToArray();
        foreach (var source in external) source.Mutating = true;
        try
        {
            foreach (var inventory in dirty)
            {
                try { Changed(inventory, false, false); }
                catch (Exception ex) { Plugin.Log.LogError($"Inventory rollback notification failed. {ex}"); }
                try { MaterialSources.Restored(inventory); }
                catch (Exception ex) { persistenceFailure ??= ex; }
            }
        }
        finally { foreach (var source in external) source.Mutating = false; }
        if (persistenceFailure != null) throw new InvalidOperationException("An external inventory could not persist its restored contents.", persistenceFailure);
    }
}
