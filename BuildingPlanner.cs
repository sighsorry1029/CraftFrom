using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CraftFrom;

internal static class BuildingPlanner
{
    private readonly struct Stock
    {
        internal readonly long Backpack, Chests;
        internal Stock(long backpack, long chests) { Backpack = backpack; Chests = chests; }
    }

    private sealed class Costs
    {
        internal readonly (string Name, int Amount)[] Rows;
        internal readonly Dictionary<string, int> Totals = new(StringComparer.Ordinal);
        internal bool Valid = true;
        internal Costs(int rows) { Rows = new (string, int)[rows]; }
    }

    private static readonly Dictionary<Piece, Costs> Quotes = new();
    private static readonly Dictionary<string, Stock> DisplayStock = new(StringComparer.Ordinal);
    private static Player displayPlayer;
    private static Inventory displayInventory;
    private static long displayRevision = -1;
    private static int displayWorld;
    private static float refreshAt;

    internal static Container[] Sources(Player player) => player ?
        ChestCatalog.Nearby(player, player).Where(c => c && MaterialPolicies.SourceAllowed(c)).ToArray() : Array.Empty<Container>();

    // Requirement names follow vanilla building semantics. The same shared-name
    // key can be supplied by more than one prefab; quality is unrestricted.
    private static (string Name, int Amount) Row(Piece.Requirement requirement)
    {
        if (requirement == null || !requirement.m_resItem || requirement.m_amount <= 0) return default;
        return (requirement.m_resItem.m_itemData?.m_shared?.m_name, requirement.m_amount);
    }

    private static Costs GetCosts(Piece piece, Piece.Requirement[] effective = null)
    {
        if (!piece || piece.m_resources == null) return null;
        var rows = effective ?? piece.m_resources;
        bool changed = !Quotes.TryGetValue(piece, out var costs) || costs.Rows.Length != rows.Length;
        for (int i = 0; !changed && i < rows.Length; ++i) changed = costs.Rows[i] != Row(rows[i]);
        if (!changed) return costs;
        costs = new Costs(rows.Length);
        for (int i = 0; i < rows.Length; ++i)
        {
            var row = costs.Rows[i] = Row(rows[i]);
            if (row.Amount <= 0) continue;
            if (row.Name == null) { costs.Valid = false; continue; }
            costs.Totals.TryGetValue(row.Name, out int before);
            long total = (long)before + row.Amount;
            if (total > int.MaxValue) { costs.Valid = false; continue; }
            costs.Totals[row.Name] = (int)total;
        }
        Quotes[piece] = costs;
        return costs;
    }

    internal static CraftPlan Plan(Player player, Piece piece, IReadOnlyList<Container> chests, Piece.Requirement[] bill = null)
    {
        var costs = GetCosts(piece, bill ?? PathOfValheiman.BuildCosts(player, piece));
        if (!player || player.GetInventory() == null || chests == null || costs == null || !costs.Valid) return null;
        var remaining = new Dictionary<string, int>(costs.Totals, StringComparer.Ordinal);
        var result = new CraftPlan { Player = player, Quality = 0, Multiplier = 1 };
        var visitedInventories = new HashSet<Inventory>();
        var visitedItems = new HashSet<ItemDrop.ItemData>();

        void Take(Inventory inventory, Container chest)
        {
            if (inventory == null || !visitedInventories.Add(inventory)) return;
            foreach (var item in inventory.GetAllItemsInGridOrder())
            {
                string name = item?.m_shared?.m_name;
                if (name == null || item.m_stack <= 0 || item.m_worldLevel < Game.m_worldLevel ||
                    !remaining.TryGetValue(name, out int needed) || needed <= 0 || !visitedItems.Add(item) ||
                    !MaterialSources.Allows(inventory, item) || MaterialSources.IsWorld(inventory, chest) && !player.IsKnownMaterial(name)) continue;
                int take = Math.Min(needed, item.m_stack);
                result.Debits.Add(new Debit(inventory, chest, item, take));
                remaining[name] = needed - take;
            }
        }

        foreach (var source in MaterialSources.Read(player, chests, player.transform.position, allowWorld: PathOfValheiman.ChestsFor(piece)))
            Take(source.Inventory, source.Chest);
        return remaining.Values.Any(amount => amount > 0) ? null : result;
    }

    // HUD queries share a count index. They never sort/serialize every item for
    // every icon or complete a pending ownership proof as a side effect of drawing.
    private static void RefreshDisplay(Player player)
    {
        var chests = ChestCatalog.Nearby(player, player);
        var inventory = player.GetInventory();
        if (ReferenceEquals(displayPlayer, player) && ReferenceEquals(displayInventory, inventory) &&
            displayRevision == ChestCatalog.Revision && displayWorld == Game.m_worldLevel &&
            Time.unscaledTime < refreshAt) return;
        DisplayStock.Clear();
        var visitedInventories = new HashSet<Inventory>();
        var visitedItems = new HashSet<ItemDrop.ItemData>();
        void Add(Inventory contents, bool chest)
        {
            if (contents == null || !visitedInventories.Add(contents)) return;
            foreach (var item in contents.GetAllItems())
            {
                string name = item?.m_shared?.m_name;
                if (name == null || item.m_stack <= 0 || item.m_worldLevel < Game.m_worldLevel || !visitedItems.Add(item) ||
                    !MaterialSources.Allows(contents, item)) continue;
                DisplayStock.TryGetValue(name, out var stock);
                DisplayStock[name] = chest ? new Stock(stock.Backpack, stock.Chests + item.m_stack) :
                    new Stock(stock.Backpack + item.m_stack, stock.Chests);
            }
        }
        foreach (var source in MaterialSources.Read(player, chests, player.transform.position))
            Add(source.Inventory, MaterialSources.IsWorld(source.Inventory, source.Chest));
        displayPlayer = player;
        displayInventory = inventory;
        displayRevision = ChestCatalog.Revision;
        displayWorld = Game.m_worldLevel;
        refreshAt = Time.unscaledTime + 0.2f;
    }

    private static long Available(Player player, string name, bool world)
    {
        if (name == null || !DisplayStock.TryGetValue(name, out var stock)) return 0;
        return stock.Backpack + (world && player.IsKnownMaterial(name) ? stock.Chests : 0);
    }

    internal static bool CanBuild(Player player, Piece piece)
    {
        if (!player) return false;
        var costs = GetCosts(piece);
        if (costs == null || !costs.Valid) return false;
        using (ChestAuthority.ReadOnlyQuery())
        {
            RefreshDisplay(player);
            bool world = PathOfValheiman.ChestsFor(piece);
            foreach (var cost in costs.Totals)
                if (Available(player, cost.Key, world) < cost.Value) return false;
            return true;
        }
    }

    internal static int Count(Player player, Piece.Requirement requirement, Piece piece = null)
    {
        if (!player) return 0;
        string name = Row(requirement).Name;
        if (name == null) return 0;
        using (ChestAuthority.ReadOnlyQuery())
        {
            RefreshDisplay(player);
            return (int)Math.Min(int.MaxValue, Available(player, name, PathOfValheiman.ChestsFor(piece ?? player.GetSelectedPiece())));
        }
    }

    internal static long Required(Piece piece, Piece.Requirement requirement, Piece.Requirement[] effective = null)
    {
        var costs = GetCosts(piece, effective);
        if (costs == null || !costs.Valid) return (long)int.MaxValue + 1;
        string name = Row(requirement).Name;
        return name != null && costs.Totals.TryGetValue(name, out int amount) ? amount : 0;
    }

    internal static void Reset()
    {
        Quotes.Clear();
        DisplayStock.Clear();
        displayPlayer = null;
        displayInventory = null;
        displayRevision = -1;
        refreshAt = 0f;
    }
}
