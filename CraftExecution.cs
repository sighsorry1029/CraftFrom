using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace CraftFrom;

// Ownership requests move authority, never materials. Only the synchronous second
// invocation of DoCrafting can produce an item or touch the reserved inventories.
[HarmonyPatch(typeof(InventoryGui), "DoCrafting")]
internal static class CraftExecution
{
    private static readonly MethodInfo DoCraft = AccessTools.DeclaredMethod(typeof(InventoryGui), "DoCrafting");
    private static readonly AccessTools.FieldRef<InventoryGui, Recipe> RecipeField = AccessTools.FieldRefAccess<InventoryGui, Recipe>("m_craftRecipe");
    private static readonly AccessTools.FieldRef<InventoryGui, ItemDrop.ItemData> Upgrade = AccessTools.FieldRefAccess<InventoryGui, ItemDrop.ItemData>("m_craftUpgradeItem");
    private static readonly AccessTools.FieldRef<InventoryGui, bool> Multi = AccessTools.FieldRefAccess<InventoryGui, bool>("m_multiCrafting");
    private static readonly AccessTools.FieldRef<InventoryGui, int> Variant = AccessTools.FieldRefAccess<InventoryGui, int>("m_craftVariant");

    private static object pending;
    private static CraftPlan executing;
    private static bool enterOriginal;
    private static bool paid;
    internal static bool InCraft => executing != null;
    internal static bool AwaitingCraft => pending != null || InCraft;
    internal static CraftPlan Active => paid ? null : executing;

    internal static void Cancel()
    {
        pending = null;
        ChestAuthority.Cancel();
    }

    private static bool Prefix(InventoryGui __instance, Player player)
    {
        if (!PathOfValheiman.CanManage || PathOfValheiman.Active && executing == null) return true;
        return Begin(__instance, player);
    }

    internal static bool Begin(InventoryGui __instance, Player player)
    {
        if (executing != null)
        {
            bool allowed = enterOriginal;
            enterOriginal = false;
            return allowed;
        }
        if (!player || player != Player.m_localPlayer || !RecipeField(__instance) || Free(player))
            return true;
        if (pending != null) return false;

        var gui = __instance;
        var recipe = RecipeField(gui);
        var upgrade = Upgrade(gui);
        if (!PathOfValheiman.NormalCraft(recipe,upgrade)) return true;
        int quality = upgrade == null ? 1 : upgrade.m_quality + 1;
        int count = Multiplier(gui);
        int variant = Variant(gui);
        var station = player.GetCurrentCraftingStation();
        var nearby = ChestCatalog.Nearby(player, station).ToArray();
        var plan = PlanOrder(player, recipe, quality, count, nearby, upgrade);
        if (plan == null)
        {
            Missing(player);
            return false;
        }

        // Requirements can first mention a farther chest. Keep the original
        // facility-distance order when selecting the subset to acquire/replan.
        var used = new HashSet<Container>(plan.Debits.Where(d => d.Chest != null).Select(d => d.Chest));
        var chests = nearby.Where(used.Contains).ToArray();
        var choices = plan.CaptureChoices();
        var ticket = new object();
        pending = ticket;
        try
        {
            ChestAuthority.Acquire(player, chests, granted =>
            {
                if (pending != ticket) return;
                pending = null;
                if (!gui || !player || player != Player.m_localPlayer || !InventoryGui.IsVisible() ||
                    player.IsDead() || player.IsTeleporting() || station != player.GetCurrentCraftingStation() ||
                    RecipeField(gui) != recipe || Upgrade(gui) != upgrade || Multiplier(gui) != count ||
                    Variant(gui) != variant || (upgrade != null && (upgrade.m_quality + 1 != quality ||
                    !player.GetInventory().ContainsItem(upgrade))) || Free(player)) return;
                if (!granted || chests.Any(c => !ChestAuthority.Ready(c)) ||
                    (station && !station.CheckUsable(player, showMessage: false)))
                {
                    Missing(player);
                    return;
                }

                // Read the owner's current stack objects after synchronization. If the
                // displayed ingredient or quality disappeared, require a new craft.
                var current = PlanOrder(player, recipe, quality, count, chests, upgrade);
                if (!PathOfValheiman.NormalCraft(recipe,upgrade) || current == null || current.Multiplier != plan.Multiplier || !current.MatchesChoices(choices))
                {
                    Missing(player);
                    return;
                }
                Run(gui, player, current, upgrade);
            }, inventories: plan.Debits.Select(d => d.Inventory));
        }
        catch
        {
            if (pending == ticket) pending = null;
            throw;
        }
        return false;
    }

    private static CraftPlan PlanOrder(Player p, Recipe recipe, int quality, int count, Container[] chests, ItemDrop.ItemData upgrade)
    {
        if (PathOfValheiman.DoublePot(p,upgrade) && count > 0 && count <= int.MaxValue/2)
        {
            var doubled = RecipePlanner.Plan(p,recipe,quality,count*2,chests,upgrade);
            if (doubled != null) return doubled;
        }
        return RecipePlanner.Plan(p,recipe,quality,count,chests,upgrade);
    }

    private static int Multiplier(InventoryGui gui) => Multi(gui) ? gui.m_multiCraftAmount : 1;
    private static bool Free(Player p) => p.NoCostCheat() || ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoCraftCost);
    private static void Missing(Player player) => player.Message(MessageHud.MessageType.Center, "$msg_missingrequirement");

    private static void Run(InventoryGui gui, Player player, CraftPlan plan, ItemDrop.ItemData upgrade)
    {
        var snapshots = MaterialSources.Snapshots(plan.Debits.Select(d => d.Inventory), player);
        bool equipped = upgrade != null && player.IsItemEquiped(upgrade);
        paid = false;
        executing = plan;
        enterOriginal = true;
        try
        {
            DoCraft.Invoke(gui, new object[] { player });
        }
        catch (Exception error)
        {
            Plugin.Log.LogError($"Craft failed (materials committed: {paid}). {error.GetBaseException()}");
            if (!paid) Missing(player);
        }
        finally
        {
            try
            {
                if (!paid)
                {
                    InventorySnapshot.RestoreAll(snapshots);
                    if (equipped && !player.IsItemEquiped(upgrade)) player.EquipItem(upgrade, false);
                }
            }
            finally
            {
                executing = null;
                enterOriginal = false;
                paid = false;
            }
        }
    }

    // Replace only the two payment calls and the provenance lookup inside vanilla
    // DoCrafting. Other consumers of Inventory.RemoveItem/ConsumeResources are untouched.
    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var remove = AccessTools.DeclaredMethod(typeof(Inventory), "RemoveItem", new[] { typeof(string), typeof(int), typeof(int), typeof(bool) });
        var consume = AccessTools.DeclaredMethod(typeof(Player), "ConsumeResources");
        var cheated = AccessTools.DeclaredMethod(typeof(Inventory), "ItemCheated", new[] { typeof(Piece.Requirement[]), typeof(int), typeof(bool) });
        var replacements = new Dictionary<MethodInfo, MethodInfo>
        {
            [remove] = AccessTools.DeclaredMethod(typeof(CraftExecution), nameof(PaySingle)),
            [consume] = AccessTools.DeclaredMethod(typeof(CraftExecution), nameof(PayRecipe)),
            [cheated] = AccessTools.DeclaredMethod(typeof(CraftExecution), nameof(ItemCheated))
        };
        var found = new HashSet<MethodInfo>();
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo call && replacements.TryGetValue(call, out var replacement))
            {
                if (!found.Add(call)) throw new InvalidOperationException($"Ambiguous vanilla crafting call: {call}");
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
            }
            yield return instruction;
        }
        if (found.Count != replacements.Count) throw new InvalidOperationException("Vanilla crafting payment calls changed.");
    }

    private static bool ItemCheated(Inventory inventory, Piece.Requirement[] costs, int quality, bool worldLevel)
        => inventory.ItemCheated(costs, quality, worldLevel) || (Active?.Debits.Any(d => d.Item.m_cheated) ?? false);

    private static void PaySingle(Inventory inventory, string name, int count, int quality, bool worldLevel)
    {
        if (executing == null) inventory.RemoveItem(name, count, quality, worldLevel);
        else if (executing.Selected?.m_shared.m_name != name || executing.Selected.m_quality != quality || executing.SelectedAmount != count)
            throw new InvalidOperationException("Selected crafting ingredient changed.");
        else if (PathOfValheiman.SpendSingle(inventory)) Pay();
        else if (!paid && executing.Debits.All(d => MaterialSources.Ready(d.Inventory, d.Chest) && d.Inventory.ContainsItem(d.Item) && d.Item.m_stack >= d.Amount)) paid = true;
        else throw new InvalidOperationException("Saved ingredient changed before crafting.");
    }

    private static void PayRecipe(Player player, Piece.Requirement[] requirements, int quality, int itemQuality, int multiplier)
    {
        if (executing == null) player.ConsumeResources(requirements, quality, itemQuality, multiplier);
        else
        {
            if (!ReferenceEquals(requirements,executing.Recipe.m_resources) || quality != executing.Quality || multiplier != executing.Multiplier)
                throw new InvalidOperationException("The recipe or quantity changed during crafting.");
            Pay();
            PathOfValheiman.AfterCraft(player, requirements, quality, multiplier);
        }
    }

    private static void Pay()
    {
        foreach (var chest in executing.Debits.Select(d => d.Chest).Where(c => !ReferenceEquals(c, null)).Distinct())
            if (!chest || !ChestAuthority.Ready(chest))
                throw new InvalidOperationException("Chest ownership or access changed during crafting.");

        CommitPayment(executing, ref paid);
    }

    internal static void CommitPayment(CraftPlan plan, ref bool committed)
    {
        if (committed) throw new InvalidOperationException("Craft payment was invoked twice.");
        foreach (var debit in plan.Debits)
        {
            if (MaterialSources.Find(debit.Inventory)?.Ready() == false || debit.Amount <= 0 ||
                debit.Item.m_stack < debit.Amount || !debit.Inventory.ContainsItem(debit.Item) ||
                !MaterialSources.Remove(debit.Inventory, debit.Item, debit.Amount))
                throw new InvalidOperationException("The reserved ingredient is no longer available.");
        }
        committed = true;
    }
}

[HarmonyPatch(typeof(InventoryGui), "Hide")]
internal static class CloseCraftingPatch
{
    private static void Prefix() => CraftExecution.Cancel();
}

[HarmonyPatch(typeof(InventoryGui), "OnCraftPressed")]
internal static class NewCraftPatch
{
    private static void Prefix() => CraftExecution.Cancel();
}
