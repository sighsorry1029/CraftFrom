using System;
using System.Collections.Generic;

namespace CraftFrom;

internal sealed class Debit
{
    internal readonly Inventory Inventory;
    internal readonly Container Chest;
    internal readonly ItemDrop.ItemData Item;
    internal readonly int Amount;

    internal Debit(Inventory inventory, Container chest, ItemDrop.ItemData item, int amount)
    {
        Inventory = inventory;
        Chest = chest;
        Item = item;
        Amount = amount;
    }

    internal SourceChoice CaptureChoice() =>
        SourceChoice.Capture(Inventory, Chest, Item, Amount, Item.m_shared.m_name);
}

internal sealed class CraftPlan
{
    internal readonly List<Debit> Debits = new List<Debit>();
    internal Player Player;
    internal Recipe Recipe;
    internal int Quality, Multiplier;
    internal ItemDrop.ItemData Selected;
    internal int SelectedAmount, ExtraAmount;

    internal SourceChoice[] CaptureChoices()
    {
        var choices = new SourceChoice[Debits.Count];
        for (int i = 0; i < choices.Length; ++i) choices[i] = Debits[i].CaptureChoice();
        return choices;
    }

    internal bool MatchesChoices(SourceChoice[] expected)
    {
        if (expected.Length != Debits.Count) return false;
        for (int i = 0; i < expected.Length; ++i)
            if (!expected[i].Matches(Debits[i].CaptureChoice())) return false;
        return true;
    }
}

internal static class RecipePlanner
{
    internal readonly struct RowAvailability
    {
        internal readonly int Available;
        internal readonly bool UnselectedAlternative;
        internal RowAvailability(long available, bool unselected)
        {
            Available = (int)Math.Min(int.MaxValue, available);
            UnselectedAlternative = unselected;
        }
    }

    private sealed class Quote
    {
        internal CraftPlan Plan;
        internal bool Alternatives;
        internal (string Name, int Needed, int MaxQuality, int Extra, bool Known)[] Costs;
        internal int[] Qualities;
        internal RowAvailability[] Rows;
    }

    private sealed class Stock
    {
        internal readonly List<Debit> Stacks = new List<Debit>();
        internal long Total, OnHand;
    }

    private sealed class Supply
    {
        internal readonly Dictionary<string, SortedDictionary<int, Stock>> ByName = new Dictionary<string, SortedDictionary<int, Stock>>();
        internal readonly Dictionary<ItemDrop.ItemData, Stock> PlayerStacks = new Dictionary<ItemDrop.ItemData, Stock>();

        internal void Add(Inventory inventory, Container chest)
        {
            foreach (var item in inventory.GetAllItemsInGridOrder())
            {
                var name = item?.m_shared?.m_name;
                if (name == null || item.m_stack <= 0 || item.m_worldLevel < Game.m_worldLevel || !MaterialSources.Allows(inventory, item)) continue;
                if (!ByName.TryGetValue(name, out var qualities))
                    ByName.Add(name, qualities = new SortedDictionary<int, Stock>());
                if (!qualities.TryGetValue(item.m_quality, out var stock))
                    qualities.Add(item.m_quality, stock = new Stock());
                stock.Stacks.Add(new Debit(inventory, chest, item, item.m_stack));
                stock.Total += item.m_stack;
                if (!MaterialSources.IsWorld(inventory, chest))
                {
                    stock.OnHand += item.m_stack;
                    PlayerStacks[item] = stock;
                }
            }
        }
    }

    private sealed class Demand
    {
        internal int Index, Amount, MaxQuality, Quality;
        internal Stock Chosen;
    }

    private static Supply display, personal;
    private static float refreshRunes;
    private static CraftingStation displayStation;
    private static Player displayPlayer;
    private static ItemDrop.ItemData displayExcluded;
    private static long displayRevision;
    private static long displayOrderingRevision;
    private static int displayWorld;
    private static readonly Dictionary<(Recipe, int, int, bool, ItemDrop.ItemData, bool), Quote> DisplayPlans = new();

    internal static void Reset()
    {
        display = personal = null;
        displayPlayer = null;
        displayExcluded = null;
        DisplayPlans.Clear();
    }

    private static Supply Read(Player player, IReadOnlyList<Container> chests, ItemDrop.ItemData excluded, bool world)
    {
        var result = new Supply();
        var station = player.GetCurrentCraftingStation();
        foreach (var source in MaterialSources.Read(player, chests, station ? station.transform.position : player.transform.position, allowWorld: world))
            if (excluded == null || !ReferenceEquals(MaterialSources.Find(source.Inventory)?.Parent, excluded))
                result.Add(source.Inventory, source.Chest);
        foreach (var source in PovRunes.Nearby(player)) result.Add(source.Inventory, null);
        return result;
    }

    private static Supply DisplaySupply(Player player, ItemDrop.ItemData excluded, bool world)
    {
        using var query = ChestAuthority.ReadOnlyQuery();
        var chests = ChestCatalog.Nearby(player, player.GetCurrentCraftingStation());
        if (display == null || !ReferenceEquals(displayPlayer, player) || !ReferenceEquals(displayExcluded, excluded) ||
            displayRevision != ChestCatalog.Revision || displayOrderingRevision != ChestCatalog.OrderingRevision ||
            displayWorld != Game.m_worldLevel || player.GetCurrentCraftingStation() != displayStation || PovRunes.AtTable(player) && UnityEngine.Time.unscaledTime >= refreshRunes)
        {
            display = Read(player, chests, excluded, true);
            personal = null;
            refreshRunes = UnityEngine.Time.unscaledTime + 0.2f;
            displayStation = player.GetCurrentCraftingStation();
            displayRevision = ChestCatalog.Revision;
            displayOrderingRevision = ChestCatalog.OrderingRevision;
            displayWorld = Game.m_worldLevel;
            displayPlayer = player;
            displayExcluded = excluded;
            DisplayPlans.Clear();
        }
        return world ? display : personal ??= Read(player, chests, excluded, false);
    }

    private static Quote GetQuote(Player player, Recipe recipe, int quality, int multiplier, ItemDrop.ItemData excluded)
    {
        bool world = PathOfValheiman.ChestsFor(recipe);
        var supply = DisplaySupply(player, excluded, world);
        var station = player.GetCurrentCraftingStation();
        bool upgrader = station && station.m_upgrader;
        var key = (recipe, quality, multiplier, upgrader, excluded, world);
        bool rebuild = !DisplayPlans.TryGetValue(key, out var quote) ||
            quote.Costs.Length != recipe.m_resources.Length || quote.Alternatives != recipe.m_requireOnlyOneIngredient;
        if (rebuild)
        {
            quote = new Quote
            {
                Alternatives = recipe.m_requireOnlyOneIngredient,
                Costs = new (string, int, int, int, bool)[recipe.m_resources.Length]
            };
            DisplayPlans[key] = quote;
        }
        // Mods can edit a requirement in place without touching any inventory.
        // Compare just this recipe's active row semantics, without hashing or allocating.
        for (int i = 0; i < quote.Costs.Length; ++i)
        {
            var row = recipe.m_resources[i];
            (string Name, int Needed, int MaxQuality, int Extra, bool Known) cost = default;
            if (row != null && row.m_resItem && row.m_upgraderResource == upgrader)
            {
                int needed = row.GetAmount(quality);
                if (needed > 0)
                {
                    var shared = row.m_resItem.m_itemData.m_shared;
                    cost = (shared.m_name, needed, shared.m_maxQuality,
                        quote.Alternatives ? row.m_extraAmountOnlyOneIngredient : 0,
                        quote.Alternatives && player.IsKnownMaterial(shared.m_name));
                }
            }
            if (quote.Costs[i] == cost) continue;
            quote.Costs[i] = cost;
            rebuild = true;
        }
        if (rebuild)
        {
            quote.Rows = null;
            quote.Qualities = new int[recipe.m_resources.Length];
            quote.Plan = Build(player, recipe, quality, multiplier, excluded, supply, upgrader, quote.Qualities);
        }
        return quote;
    }

    internal static CraftPlan Preview(Player player, Recipe recipe, int quality, int multiplier, ItemDrop.ItemData excluded) =>
        GetQuote(player, recipe, quality, multiplier, excluded).Plan;

    internal static RowAvailability[] Rows(Player player, Recipe recipe, int quality, int multiplier, ItemDrop.ItemData excluded)
    {
        var quote = GetQuote(player, recipe, quality, multiplier, excluded);
        if (quote.Rows != null) return quote.Rows;
        var rows = new RowAvailability[recipe.m_resources.Length];
        var used = new Dictionary<Stock, long>();
        var supply = PathOfValheiman.ChestsFor(recipe) ? display : personal;
        if (excluded != null && supply.PlayerStacks.TryGetValue(excluded, out var excludedStock)) used[excludedStock] = excluded.m_stack;
        var station = player.GetCurrentCraftingStation();
        bool upgrader = station && station.m_upgrader;
        for (int i = 0; i < rows.Length; ++i)
        {
            var row = recipe.m_resources[i];
            if (row == null || !row.m_resItem || row.m_upgraderResource != upgrader) continue;
            long need = (long)row.GetAmount(quality) * multiplier;
            if (need <= 0) continue;
            var shared = row.m_resItem.m_itemData.m_shared;
            int chosen = quote.Qualities[i];
            bool unselected = recipe.m_requireOnlyOneIngredient && quote.Plan != null && chosen == 0;
            long available = 0;
            if (supply.ByName.TryGetValue(shared.m_name, out var qualities))
            {
                Stock stock = chosen > 0 ? qualities[chosen] : BestRemaining(qualities, used, shared.m_maxQuality, need);
                if (stock != null)
                {
                    used.TryGetValue(stock, out long taken);
                    available = stock.Total - taken;
                    if (!recipe.m_requireOnlyOneIngredient) used[stock] = taken + Math.Min(available, need);
                }
            }
            rows[i] = new RowAvailability(available, unselected);
        }
        return quote.Rows = rows;
    }

    // An insolvent group has no complete assignment. Show the most useful remaining
    // quality for this row and reserve its share before reporting the following row.
    private static Stock BestRemaining(SortedDictionary<int, Stock> qualities, Dictionary<Stock, long> used, int maxQuality, long needed)
    {
        Stock best = null;
        long bestAmount = -1;
        bool canFill = false;
        foreach (var pair in qualities)
        {
            if (pair.Key < 1 || pair.Key > maxQuality) continue;
            var stock = pair.Value;
            used.TryGetValue(stock, out long assigned);
            if (stock.OnHand - assigned >= needed) return stock;
            long available = stock.Total - assigned;
            if (!canFill && available > bestAmount)
            {
                best = stock;
                bestAmount = available;
                canFill = available >= needed;
            }
        }
        return best;
    }

    // An execution plan always rereads the inventories selected by the ownership protocol.
    internal static CraftPlan Plan(Player player, Recipe recipe, int quality, int multiplier,
        IReadOnlyList<Container> chests, ItemDrop.ItemData excluded = null)
    {
        var station = player.GetCurrentCraftingStation();
        return Build(player, recipe, quality, multiplier, excluded, Read(player, chests, excluded, PathOfValheiman.ChestsFor(recipe)), station && station.m_upgrader, null);
    }

    private static CraftPlan Build(Player player, Recipe recipe, int quality, int multiplier, ItemDrop.ItemData excluded, Supply supply,
        bool upgrader, int[] chosenQualities)
    {
        if (quality < 1 || multiplier < 1) return null;
        var plan = new CraftPlan { Player = player, Recipe = recipe, Quality = quality, Multiplier = multiplier };
        Stock excludedStock = null;
        if (excluded != null) supply.PlayerStacks.TryGetValue(excluded, out excludedStock);
        var reservations = new Dictionary<Stock, long>();
        if (excludedStock != null) reservations[excludedStock] = excluded.m_stack;

        var rows = new List<Demand>();
        var byName = new Dictionary<string, List<Demand>>();
        bool complete = true;
        // When any one ingredient is acceptable, preserve the player's vanilla choice
        // whenever their own inventory can satisfy an alternative in recipe/quality order.
        for (int pass = recipe.m_requireOnlyOneIngredient ? 0 : 1; pass <= 1; ++pass)
        {
            for (int index = 0; index < recipe.m_resources.Length; ++index)
            {
                var requirement = recipe.m_resources[index];
                if (requirement == null || !requirement.m_resItem || requirement.m_upgraderResource != upgrader) continue;
                long needed = (long)requirement.GetAmount(quality) * multiplier;
                if (needed <= 0) continue;
                var shared = requirement.m_resItem.m_itemData.m_shared;
                if (needed > int.MaxValue || !supply.ByName.TryGetValue(shared.m_name, out var qualities))
                {
                    if (recipe.m_requireOnlyOneIngredient) continue;
                    if (chosenQualities == null) return null;
                    complete = false;
                    continue;
                }
                var row = new Demand { Index = index, Amount = (int)needed, MaxQuality = shared.m_maxQuality };
                if (recipe.m_requireOnlyOneIngredient)
                {
                    // Vanilla's UI hides unknown alternatives. Keep its selection for a
                    // self-sufficient inventory; never silently debit a hidden chest ingredient.
                    if (pass == 1 && !player.IsKnownMaterial(shared.m_name)) continue;
                    foreach (var pair in qualities)
                    {
                        if (pair.Key < 1 || pair.Key > row.MaxQuality) continue;
                        var stock = pair.Value;
                        reservations.TryGetValue(stock, out long reserved);
                        if ((pass == 0 ? stock.OnHand : stock.Total) - reserved < needed) continue;
                        AddDebits(plan, stock, needed, excluded);
                        plan.Selected = plan.Debits[0].Item;
                        plan.SelectedAmount = (int)needed;
                        plan.ExtraAmount = requirement.m_extraAmountOnlyOneIngredient;
                        if (chosenQualities != null) chosenQualities[index] = pair.Key;
                        return plan;
                    }
                }
                else
                {
                    rows.Add(row);
                    if (!byName.TryGetValue(shared.m_name, out var group))
                        byName.Add(shared.m_name, group = new List<Demand>());
                    group.Add(row);
                }
            }
        }
        if (recipe.m_requireOnlyOneIngredient) return null;
        foreach (var group in byName)
        {
            if (!Assign(group.Value, 0, supply.ByName[group.Key], reservations))
            {
                if (chosenQualities == null) return null;
                complete = false;
            }
            else if (chosenQualities != null)
            {
                foreach (var row in group.Value) chosenQualities[row.Index] = row.Quality;
            }
        }
        if (!complete) return null;

        // Sum repeated rows of the same quality before selecting individual stacks.
        var amounts = new Dictionary<Stock, long>();
        foreach (var row in rows)
        {
            amounts.TryGetValue(row.Chosen, out long previous);
            amounts[row.Chosen] = previous + row.Amount;
        }
        foreach (var row in rows)
        {
            if (!amounts.TryGetValue(row.Chosen, out long amount)) continue;
            AddDebits(plan, row.Chosen, amount, excluded);
            amounts.Remove(row.Chosen);
        }
        return plan;
    }

    // Rows sharing an item name compete for the same quality pools. Backtrack only
    // within that name so an early row cannot starve a later row that needs more.
    private static bool Assign(List<Demand> rows, int index, SortedDictionary<int, Stock> qualities,
        Dictionary<Stock, long> reserved)
    {
        if (index == rows.Count) return true;
        var row = rows[index];
        for (int pass = 0; pass < 2; ++pass)
        {
            foreach (var pair in qualities)
            {
                if (pair.Key < 1 || pair.Key > row.MaxQuality) continue;
                var stock = pair.Value;
                reserved.TryGetValue(stock, out long used);
                bool fromPlayer = stock.OnHand - used >= row.Amount;
                if ((pass == 0) != fromPlayer || stock.Total - used < row.Amount) continue;
                reserved[stock] = used + row.Amount;
                row.Chosen = stock;
                row.Quality = pair.Key;
                if (Assign(rows, index + 1, qualities, reserved)) return true;
                reserved[stock] = used;
            }
        }
        return false;
    }

    private static void AddDebits(CraftPlan plan, Stock stock, long remaining, ItemDrop.ItemData excluded)
    {
        foreach (var stack in stock.Stacks)
        {
            if (ReferenceEquals(stack.Item, excluded)) continue;
            int take = (int)Math.Min(remaining, stack.Amount);
            plan.Debits.Add(new Debit(stack.Inventory, stack.Chest, stack.Item, take));
            remaining -= take;
            if (remaining == 0) return;
        }
    }
}
