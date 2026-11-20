using System;
using System.Collections.Generic;
using System.Linq;

namespace CraftFrom;

public static partial class API
{
    /// <summary>Registers a main-thread material source bound to an item directly in the local player's inventory.
    /// select returns the active, closed carrier. read returns its detached visible inventory. isCurrent
    /// validates the saved contents and capacity. save persists using the carrier's own serializer and
    /// updates its expected state before notifying observers. A provider may return null to omit the source.
    /// Dispose on plugin teardown. Registrations survive world changes, their inventory views do not.</summary>
    public static IDisposable RegisterCarriedMaterialSource(string providerId, Func<Player, ItemDrop.ItemData> select,
        Func<Player, ItemDrop.ItemData, Inventory> read, Func<Player, ItemDrop.ItemData, Inventory, bool> isCurrent,
        Action<Player, ItemDrop.ItemData, Inventory> save) =>
        CarriedMaterialProviders.Register(providerId, select, read, isCurrent, save);
}

internal static class CarriedMaterialProviders
{
    private static Registration[] registered = Array.Empty<Registration>();

    private sealed class View : ExtraInventory
    {
        internal Registration Owner;
        internal Player Player;
        internal ItemDrop.ItemData Item;
        internal override ItemDrop.ItemData Parent => Item;
        internal override bool PersistsParentData => true;
        internal override bool Ready() => Owner.Current == this && Owner.Select(Player) == Item &&
            Owner.IsCurrent(Player, Item, Inventory);
        internal override void Save()
        {
            if (!Ready()) throw new InvalidOperationException("Carried material source changed before saving.");
            Owner.Save(Player, Item, Inventory);
            ChestCatalog.Invalidate();
        }
        internal override void SaveRestored()
        {
            // The parent snapshot leaves serialization to this provider. If an
            // independent writer changed it, preserve that newer state and report the conflict.
            if (Ready()) { Save(); return; }
            Owner.Retire(this);
            throw new InvalidOperationException("The carried inventory changed externally during rollback.");
        }
    }

    private sealed class Registration : IDisposable
    {
        internal string Id;
        internal Func<Player, ItemDrop.ItemData> SelectItem;
        internal Func<Player, ItemDrop.ItemData, Inventory> Read;
        internal Func<Player, ItemDrop.ItemData, Inventory, bool> IsCurrent;
        internal Action<Player, ItemDrop.ItemData, Inventory> Save;
        internal View Current;
        private bool reading, warned;

        internal ItemDrop.ItemData Select(Player player)
        {
            if (!player || player != Player.m_localPlayer || player.IsDead() || player.IsTeleporting()) return null;
            var item = SelectItem(player);
            return item != null && player.GetInventory().ContainsItem(item) ? item : null;
        }

        internal View Refresh(Player player)
        {
            if (reading || Current?.Mutating == true) return null;
            reading = true;
            try
            {
                var item = Select(player);
                if (Current != null && Current.Player == player && Current.Item == item && IsCurrent(player, item, Current.Inventory))
                    return Current;
                Retire(Current);
                if (item == null) return null;
                var inventory = Read(player, item);
                if (inventory == null || inventory == player.GetInventory() || MaterialSources.Find(inventory) != null ||
                    !IsCurrent(player, item, inventory)) return null;
                Current = new View { Owner = this, Player = player, Item = item, Inventory = inventory };
                MaterialSources.Register(Current);
                ChestCatalog.Invalidate();
                return Current;
            }
            catch (Exception error)
            {
                Retire(Current);
                if (!warned) Plugin.Log.LogWarning($"Carried material source {Id} unavailable. {error.GetBaseException().Message}");
                warned = true;
                return null;
            }
            finally { reading = false; }
        }

        internal void Retire(View view)
        {
            if (view == null || Current != view) return;
            Current = null;
            ChestCatalog.Invalidate();
        }

        public void Dispose()
        {
            Retire(Current);
            registered = registered.Where(r => r != this).ToArray();
        }
    }

    internal static IDisposable Register(string id, Func<Player, ItemDrop.ItemData> select,
        Func<Player, ItemDrop.ItemData, Inventory> read, Func<Player, ItemDrop.ItemData, Inventory, bool> isCurrent,
        Action<Player, ItemDrop.ItemData, Inventory> save)
    {
        if (string.IsNullOrWhiteSpace(id) || select == null || read == null || isCurrent == null || save == null)
            throw new ArgumentException("A carried material source needs an identifier and all four callbacks.");
        if (registered.Any(r => r.Id == id)) throw new InvalidOperationException("Duplicate carried material provider: " + id);
        var entry = new Registration { Id = id, SelectItem = select, Read = read, IsCurrent = isCurrent, Save = save };
        registered = registered.Append(entry).ToArray();
        ChestCatalog.Invalidate();
        return entry;
    }

    internal static void Refresh(Player player)
    {
        foreach (var entry in registered) entry.Refresh(player);
    }
    internal static IEnumerable<Inventory> Read(Player player)
    {
        foreach (var entry in registered)
            if (entry.Refresh(player) is View view) yield return view.Inventory;
    }
    internal static void Reset()
    {
        foreach (var entry in registered) entry.Retire(entry.Current);
    }
}
