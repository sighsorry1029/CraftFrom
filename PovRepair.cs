using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using BepInEx.Bootstrap;

namespace CraftFrom;

internal static class PovRepair
{
    private const string Unique = "Loot.UniqueRepair";
    private const string Dust = "PT_AzuriteDust";
    private static Func<Container, ItemDrop.ItemData> atAnvil;
    private static Func<ItemDrop.ItemData, bool> worn;
    private static Func<bool> world;
    private static Func<int> price;
    private static Func<int, string> shortage;
    private static FieldInfo auto;
    private static readonly Func<InventoryGui, ItemDrop.ItemData, bool> CanRepair = AccessTools.MethodDelegate<Func<InventoryGui, ItemDrop.ItemData, bool>>(AccessTools.DeclaredMethod(typeof(InventoryGui), "CanRepair"));
    private static MethodInfo stationRepair, anvilRepair, repairItem;
    private static Func<Container, ItemDrop.ItemData> onAnvil;
    private static Func<Player, bool> repairButtonOwner;
    private static object pending;
    private static Receipt active;
    private sealed class Receipt
    {
        internal Player Player;
        internal Container Anvil;
        internal int Amount;
        internal bool Enter, Used;
        internal ItemDrop.ItemData Target;
    }

    internal static void Install(Harmony h)
    {
        if (Chainloader.PluginInfos.TryGetValue("sighsorry.RepairRequiresMaterials", out var repair))
        {
            var provider = repair.Instance.GetType().Assembly.GetType("RepairRequiresMaterials.CraftFromRepairIntegration");
            var handler = provider?.GetMethod("HandlesRepairButton", new[] { typeof(Player) });
            if (handler?.IsStatic == true && handler.ReturnType == typeof(bool))
                repairButtonOwner = (Func<Player, bool>)handler.CreateDelegate(typeof(Func<Player, bool>));
        }
        atAnvil = PathOfValheiman.Bind<Func<Container, ItemDrop.ItemData>>(Unique, "AtAnvil");
        worn = PathOfValheiman.Bind<Func<ItemDrop.ItemData, bool>>(Unique, "Worn");
        world = PathOfValheiman.Bind<Func<bool>>("CraftAttributes", "get_ChestsForRepair");
        price = PathOfValheiman.Bind<Func<int>>(Unique, "get_Cost");
        shortage = PathOfValheiman.Bind<Func<int, string>>(Unique, "Short");
        auto = AccessTools.DeclaredField(PathOfValheiman.Type(Unique), "Auto");
        if (auto?.FieldType != typeof(bool)) throw new MissingFieldException(Unique, "Auto");
        stationRepair = AccessTools.DeclaredMethod(typeof(InventoryGui), "RepairOneItem");
        PathOfValheiman.RequireLive(stationRepair, AccessTools.DeclaredMethod(PathOfValheiman.Type(Unique + "+One"), "Postfix"));
        anvilRepair = PathOfValheiman.Method("UI.RunicAnvilWindow", "RepairNow", typeof(Container));
        void Hook(MethodInfo target, string name) =>
            h.Patch(target, prefix: new HarmonyMethod(typeof(PovRepair), name) { priority = Priority.First });
        Hook(stationRepair, nameof(Station));
        Hook(anvilRepair, nameof(Anvil));
        onAnvil = PathOfValheiman.Bind<Func<Container, ItemDrop.ItemData>>("RunicCraft.Anvil", "Target");
        repairItem = PathOfValheiman.Method(Unique, "RepairAtAnvil", typeof(Container), typeof(ItemDrop.ItemData), typeof(string).MakeByRefType());
        Hook(repairItem, nameof(Direct));
        Hook(PathOfValheiman.Method(Unique, "Stock", typeof(Player), typeof(Container)), nameof(Stock));
        Hook(PathOfValheiman.Method(Unique, "Pay", typeof(Player), typeof(Container), typeof(string).MakeByRefType()), nameof(Pay));
    }
    private static CraftPlan Plan(Player p, Container at, int cost, out int total)
    {
        var sources = ChestCatalog.Nearby(p, at ? (UnityEngine.Component)at : p.GetCurrentCraftingStation());
        var plan = new CraftPlan { Player = p };
        long count = 0;
        int left = cost;
        var station = p.GetCurrentCraftingStation();
        var origin = at ? at.transform.position : station ? station.transform.position : p.transform.position;
        var materials = MaterialSources.Read(p, sources, origin, allowWorld: !Plugin.PoVChestNodesRequired || world())
            .Concat(PovRunes.Nearby(p, at).Select(s => (s.Inventory, (Container)null)));
        foreach (var (inventory, chest) in materials)
            foreach (var item in inventory.GetAllItemsInGridOrder())
            {
                if (!item.m_dropPrefab || item.m_dropPrefab.name != Dust || item.m_stack <= 0 || !MaterialSources.Allows(inventory, item)) continue;
                count += item.m_stack;
                if (left <= 0) continue;
                int take = Math.Min(left, item.m_stack);
                plan.Debits.Add(new Debit(inventory, chest, item, take));
                left -= take;
            }
        total = (int)Math.Min(count, int.MaxValue);
        return left == 0 ? plan : null;
    }
    private static bool Stock(Player __0, Container __1, ref int __result)
    {
        if (!PathOfValheiman.Active || !__0 || __0 != Player.m_localPlayer) return true;
        using (ChestAuthority.ReadOnlyQuery()) Plan(__0, __1, 0, out __result);
        if (active?.Player == __0 && !active.Used && active.Anvil == __1)
            __result = (int)Math.Min(int.MaxValue, (long)__result + active.Amount);
        return false;
    }
    private static bool Pay(Player __0, Container __1, ref string __2, ref bool __result)
    {
        if (!PathOfValheiman.Active || __0 != Player.m_localPlayer || !__0 || __0.NoCostCheat() || price() == 0) return true;
        var r = active;
        __result = r != null && !r.Used && r.Player == __0 && r.Anvil == __1 && r.Amount == price();
        if (__result) r.Used = true;
        __2 = __result ? null : shortage(price());
        return false;
    }
    private static ItemDrop.ItemData First(InventoryGui gui, Player p)
    {
        var list = new List<ItemDrop.ItemData>();
        p.GetInventory().GetWornItems(list);
        return list.FirstOrDefault(item => CanRepair(gui, item));
    }
    private static bool Station(InventoryGui __instance) =>
        active == null && repairButtonOwner?.Invoke(Player.m_localPlayer) == true || Begin(__instance, null);

    internal static bool Selected(Player player, ItemDrop.ItemData item, Func<bool> validate, Action<bool> completed)
    {
        if (!PovRunes.Installed || !PathOfValheiman.Active || item == null || !worn(item)) return false;
        if (completed == null) throw new ArgumentNullException(nameof(completed));
        bool reported = false;
        void Finish(bool success)
        {
            if (reported) return;
            reported = true;
            try { completed(success); }
            catch (Exception error) { Plugin.Log.LogWarning($"Selected repair observer failed. {error.GetBaseException().Message}"); }
        }
        var station = player ? player.GetCurrentCraftingStation() : null;
        bool Valid() => MaterialOperations.Usable(player) && station && station == player.GetCurrentCraftingStation() &&
            PovRunes.AtTable(player) && station.CheckUsable(player, false) && InventoryGui.IsVisible() &&
            player.GetInventory().ContainsItem(item) && worn(item) && !(bool)auto.GetValue(null) && validate?.Invoke() == true;
        float before = item.m_durability;
        try
        {
            if (!Valid() || pending != null || active != null || ChestAuthority.IsBusy) Finish(false);
            else if (player.NoCostCheat() || price() == 0)
            {
                repairItem.Invoke(null, new object[] { null, item, null });
                Finish(item.m_durability > before);
            }
            else Begin(null, null, item, Valid, Finish);
        }
        catch (Exception error)
        {
            Plugin.Log.LogWarning($"Selected runic repair failed. {error.GetBaseException().Message}");
            Finish(item.m_durability > before);
        }
        return true;
    }
    private static bool Anvil(Container __0) => Begin(null, __0);
    private static bool Direct(Container __0, ItemDrop.ItemData __1, ref string __2, ref bool __result)
    {
        var p = Player.m_localPlayer;
        if (!PathOfValheiman.Active || !p || p.NoCostCheat() || price() == 0 || !worn(__1)) return true;
        if (active != null && !active.Used && active.Anvil == __0 && active.Target == __1) return true;
        __result = false;
        __2 = shortage(price());
        if (active != null || !__0 || !p.GetInventory().ContainsItem(__1) && onAnvil(__0) != __1) return false;
        float before = __1.m_durability;
        Begin(null, __0, __1);
        __result = __1.m_durability > before;
        if (__result) __2 = null;
        return false;
    }
    private static bool Begin(InventoryGui gui, Container at, ItemDrop.ItemData direct = null,
        Func<bool> selectedValid = null, Action<bool> completed = null)
    {
        var p = Player.m_localPlayer;
        if (!PathOfValheiman.Active || !p || p.NoCostCheat() || price() == 0 || (bool)auto.GetValue(null))
        { completed?.Invoke(false); return true; }
        if (active != null)
        {
            if (completed != null) { completed(false); return false; }
            if (!active.Enter || active.Anvil != at || active.Player != p) return false;
            active.Enter = false;
            return true;
        }
        if (direct == null && (at ? !PovRunes.Open(at) : !gui || !PovRunes.AtTable(p))) return true;
        var target = direct ?? (at ? atAnvil(at) : First(gui, p));
        if (target == null || !worn(target)) { completed?.Invoke(false); return true; }
        if (pending != null || ChestAuthority.IsBusy) { completed?.Invoke(false); return false; }
        var station = p.GetCurrentCraftingStation();
        var cost = price();
        var plan = Plan(p, at, cost, out _);
        if (plan == null) { completed?.Invoke(false); p.Message(MessageHud.MessageType.Center, shortage(cost)); return false; }
        var choices = plan.CaptureChoices();
        var chests = plan.Debits.Where(d => d.Chest).Select(d => d.Chest).Distinct().ToList();
        if (at && !chests.Contains(at)) chests.Add(at);
        var ticket = pending = new object();
        float before = target.m_durability;
        bool inCall = true, repairedHere = false;
        try
        {
            ChestAuthority.Acquire(p, chests, granted =>
            {
                try { Apply(granted); }
                catch (Exception error) when (completed != null)
                { Plugin.Log.LogWarning($"Selected runic repair interrupted. {error.GetBaseException().Message}"); }
                finally { completed?.Invoke(target.m_durability > before && repairedHere); }
            }, inventories: plan.Debits.Select(d => d.Inventory), repairAnvil: at);

            void Apply(bool granted)
            {
                if (pending != ticket) return;
                pending = null;
                if (direct != null && selectedValid == null && !inCall) return; // synchronous public caller has already observed failure
                if (!granted || !p || p != Player.m_localPlayer || p.IsDead() || p.IsTeleporting() ||
                    direct == null && !InventoryGui.IsVisible() || cost != price() || p.NoCostCheat() || target.m_durability != before ||
                    chests.Any(c => !ChestAuthority.Ready(c)) || selectedValid != null && !selectedValid() ||
                    (direct != null ? !p.GetInventory().ContainsItem(target) && onAnvil(at) != target : at ? !PovRunes.Open(at) || atAnvil(at) != target :
                    !gui || !station || p.GetCurrentCraftingStation() != station || !station.CheckUsable(p, false) || First(gui, p) != target)) return;
                var current = Plan(p, at, cost, out _);
                if (current == null || !current.MatchesChoices(choices)) return;
                var snapshots = MaterialSources.Snapshots(current.Debits.Select(d => d.Inventory), p);
                var receipt = new Receipt { Player = p, Anvil = at, Amount = cost, Target = target, Enter = direct == null };
                bool paid = false;
                try
                {
                    CraftExecution.CommitPayment(current, ref paid);
                    foreach (var chest in current.Debits.Where(d => d.Chest).Select(d => d.Chest).Distinct()) ChestAuthority.Persist(chest);
                    active = receipt;
                    if (direct != null) { repairedHere = true; repairItem.Invoke(null, new object[] { at, direct, null }); }
                    else if (at) anvilRepair.Invoke(null, new object[] { at });
                    else stationRepair.Invoke(gui, null);
                }
                finally
                {
                    active = null;
                    if (target.m_durability <= before)
                    {
                        InventorySnapshot.RestoreAll(snapshots);
                        foreach (var chest in current.Debits.Where(d => d.Chest).Select(d => d.Chest).Distinct()) ChestAuthority.Persist(chest);
                    }
                }
            }
        }
        catch { if (pending == ticket) pending = null; throw; }
        finally { inCall = false; }
        return false;
    }
    internal static void Reset() { pending = null; active = null; }
}

public static partial class API
{
    /// <summary>Whether integrations must check the applicable PoV chest node. Defaults to true while waiting for the server.</summary>
    public static bool RequirePoVChestNodes => Plugin.PoVChestNodesRequired;

    /// <summary>Handles an explicitly selected worn PoV unique. Invoke after the vanilla button dispatch.
    /// When handled, completion runs exactly once after the native repair or its rejection.</summary>
    public static bool TryRequestPovUniqueRepair(Player player, ItemDrop.ItemData item, Func<bool> validate, Action<bool> completed) =>
        PovRepair.Selected(player, item, validate, completed);
}
