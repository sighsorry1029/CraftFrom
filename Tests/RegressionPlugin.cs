using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// Load only in an isolated BepInEx profile. GameObjects stay inactive so their
// vanilla Awake methods do not register peers, pieces or players in the world.
[BepInPlugin("sighsorry.CraftFrom.Tests", "CraftFrom Tests", "0.1.0")]
[BepInDependency("sighsorry.CraftFrom")]
public sealed class RegressionPlugin : BaseUnityPlugin
{
    private readonly List<UnityEngine.Object> fixtures = new();
    private int passed;

    private void Awake()
    {
        StationHoverChecks.PrepareClient();
        if (ServerRangeSession.Requested) Utils.SetSaveDataPath(System.IO.Path.Combine(Paths.GameRootPath, "savedata"));
    }

    private IEnumerator Start()
    {
        if (ServerRangeSession.Requested)
        {
            yield return ServerRangeSession.Run(message => Logger.LogInfo(message));
            yield break;
        }
        if (StationHoverChecks.ClientRequested)
        {
            yield return StationHoverChecks.RunClient(message => Logger.LogInfo(message));
            yield break;
        }
        for (int i = 0; i < 240 && (!ZNet.instance || ZDOMan.instance == null || !ZNetScene.instance || !Game.instance); ++i)
            yield return new WaitForSecondsRealtime(0.5f);
        if (!ZNet.instance || ZDOMan.instance == null || !ZNetScene.instance || !Game.instance)
        {
            Logger.LogError("CFC_REGRESSION_FAIL runtime did not initialize");
            yield break;
        }
        if (Environment.GetCommandLineArgs().Contains("-cfc-pov-only"))
        {
            try
            {
                PovChecks.Run(message => Logger.LogInfo(message));
                ProductionOwnershipWorkflow.Exercise(message => Logger.LogInfo(message), true);
            }
            catch (Exception e) { Logger.LogError("CFC_POV_FAIL " + e); yield break; }
            var build = BuildingWorkflow.PovDiscountedPlacement(message => Logger.LogInfo(message));
            for (;;)
            {
                try { if (!build.MoveNext()) break; }
                catch (Exception e) { Logger.LogError("CFC_POV_FAIL " + e); yield break; }
                yield return build.Current;
            }
            Logger.LogInfo("CFC_POV_PASS");
            yield break;
        }
        if (Environment.GetCommandLineArgs().Contains("-cfc-building-only"))
        {
            yield return BuildingWorkflow.Run(message => Logger.LogInfo(message));
            yield break;
        }
        if (Environment.GetCommandLineArgs().Contains("-cfc-groundwork-only"))
        {
            yield return RunGroundwork();
            yield break;
        }
        try
        {
            Run(nameof(SplitAlternative), SplitAlternative);
            Run(nameof(PreferOnHandAlternative), PreferOnHandAlternative);
            Run(nameof(RejectMixedQualityAndShortage), RejectMixedQualityAndShortage);
            Run(nameof(RepeatedRequirements), RepeatedRequirements);
            Run(nameof(ExcludeUpgradeAndLowerWorldLevel), ExcludeUpgradeAndLowerWorldLevel);
            Run(nameof(LastStackReplan), LastStackReplan);
            Run(nameof(RollbackRestoresIdentityAndNotifications), RollbackRestoresIdentityAndNotifications);
            Run(nameof(OwnershipChecks), OwnershipChecks.Run);
            Run(nameof(CommitSplitPaymentOnce), CommitSplitPaymentOnce);
            Run(nameof(RollBackInterruptedPayment), RollBackInterruptedPayment);
            Run(nameof(VisibleRowAvailability), VisibleRowAvailability);
            Run(nameof(InstalledPaymentCalls), InstalledPaymentCalls);
            Run(nameof(OnlyKnownChestAlternatives), OnlyKnownChestAlternatives);
            Run(nameof(ProductionChecks), ProductionChecks.Run);
            Logger.LogInfo($"CFC_REGRESSION_PASS {passed}");
        }
        catch (Exception error) { Logger.LogError($"CFC_REGRESSION_FAIL after {passed}: {error}"); }
        finally
        {
            foreach (var obj in fixtures) UnityEngine.Object.Destroy(obj);
            fixtures.Clear();
        }
        yield return ProductionWorkflow.Run(message => Logger.LogInfo(message));
        yield return StationOrderingChecks.Run(message => Logger.LogInfo(message));
        yield return BuildingWorkflow.Run(message => Logger.LogInfo(message));
        yield return StationHoverChecks.Run(message => Logger.LogInfo(message));
        yield return ProductionOwnershipWorkflow.Run(message => Logger.LogInfo(message));
        yield return MaterialApiChecks.Run(message => Logger.LogInfo(message));
        yield return RunGroundwork();
    }

    private IEnumerator RunGroundwork()
    {
        string groundworkTests = System.IO.Path.Combine(Paths.PluginPath, "Groundwork.NativeTests.dll");
        if (System.IO.File.Exists(groundworkTests))
        {
            var probe = Assembly.LoadFrom(groundworkTests).GetType("Groundwork.Tests.NativePlantingProbe", true);
            yield return (System.Collections.IEnumerator)probe.GetMethod("Run").Invoke(null, new object[] { (Action<string>)(message => Logger.LogInfo(message)) });
        }
    }

    private void Run(string name, Action test)
    {
        test();
        ++passed;
        Logger.LogInfo($"PASS {name}");
    }

    private T Inactive<T>() where T : Component
    {
        var go = new GameObject("CFC regression " + typeof(T).Name);
        go.SetActive(false);
        fixtures.Add(go);
        return go.AddComponent<T>();
    }

    private Container Chest(params ItemDrop.ItemData[] items)
    {
        var chest = Inactive<Container>();
        var inventory = new Inventory("CFC test chest", null, 8, 4);
        AccessTools.DeclaredField(typeof(Container), "m_inventory").SetValue(chest, inventory);
        foreach (var item in items) Place(inventory, item);
        return chest;
    }

    private Player Crafter(params ItemDrop.ItemData[] items)
    {
        var player = Inactive<Player>();
        foreach (var item in items) Place(player.GetInventory(), item);
        return player;
    }

    private static void Know(Player player, string name) =>
        ((HashSet<string>)AccessTools.DeclaredField(typeof(Player), "m_knownMaterial").GetValue(player)).Add(name);

    private static ItemDrop.ItemData Stack(string name, int quantity, int quality = 1) => new()
    {
        m_shared = new ItemDrop.ItemData.SharedData { m_name = name, m_maxStackSize = 50, m_maxQuality = 4 },
        m_stack = quantity, m_quality = quality, m_worldLevel = Game.m_worldLevel
    };

    private static void Place(Inventory inventory, ItemDrop.ItemData stack)
    {
        stack.m_gridPos = new Vector2i(inventory.GetAllItems().Count, 0);
        inventory.GetAllItems().Add(stack);
    }

    private Piece.Requirement Row(string name, int amount)
    {
        var prefab = Inactive<ItemDrop>();
        prefab.m_itemData = Stack(name, 1);
        return new Piece.Requirement { m_resItem = prefab, m_amount = amount };
    }

    private Recipe RecipeWith(bool one, params Piece.Requirement[] rows)
    {
        var recipe = ScriptableObject.CreateInstance<Recipe>();
        fixtures.Add(recipe);
        recipe.m_resources = rows;
        recipe.m_requireOnlyOneIngredient = one;
        return recipe;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private void SplitAlternative()
    {
        var hand = Stack("fish", 2, 2);
        var left = Stack("fish", 2, 2);
        var right = Stack("fish", 2, 2);
        var row = Row("fish", 3);
        row.m_extraAmountOnlyOneIngredient = 2;
        var chest = Chest(left);
        var player = Crafter(hand);
        Know(player, "fish");
        var plan = RecipePlanner.Plan(player, RecipeWith(true, row), 1, 2, new[] { chest, chest, Chest(right) });
        Check(plan != null && plan.Selected == hand && plan.SelectedAmount == 6 && plan.ExtraAmount == 2, "Wrong choice or multiplier");
        Check(plan.Debits.Select(d => d.Item).SequenceEqual(new[] { hand, left, right }) && plan.Debits.All(d => d.Amount == 2), "Split stacks or duplicate container mishandled");
        Check(hand.m_stack == 2 && left.m_stack == 2 && right.m_stack == 2, "Planning mutated a stack");
    }

    private void PreferOnHandAlternative()
    {
        var hand = Stack("later", 3, 2);
        var recipe = RecipeWith(true, Row("first", 3), Row("later", 3));
        var plan = RecipePlanner.Plan(Crafter(hand), recipe, 1, 1, new[] { Chest(Stack("first", 5)) });
        Check(plan?.Selected == hand && plan.Debits.Count == 1 && plan.Debits[0].Chest == null, "Chest displaced a viable vanilla choice");
    }

    private void RejectMixedQualityAndShortage()
    {
        var player = Crafter(Stack("fiber", 2));
        Know(player, "fiber");
        var chest = Chest(Stack("fiber", 2, 2));
        foreach (bool any in new[] { false, true })
            Check(RecipePlanner.Plan(player, RecipeWith(any, Row("fiber", 3)), 1, 1, new[] { chest }) == null, "Mixed item qualities paid one requirement");
        Check(RecipePlanner.Plan(player, RecipeWith(false, Row("fiber", 2), Row("stone", 1)), 1, 1, new[] { chest }) == null, "Missing row was accepted");
        Check(player.GetInventory().CountItems("fiber") == 2 && chest.GetInventory().CountItems("fiber") == 2, "Failed plan consumed items");
    }

    private void RepeatedRequirements()
    {
        var one = Stack("ore", 5);
        var two = Stack("ore", 3, 2);
        var recipe = RecipeWith(false, Row("ore", 3), Row("ore", 5));
        var player = Crafter(one);
        Check(RecipePlanner.Plan(player, recipe, 1, 1, Array.Empty<Container>()) == null, "Repeated requirements double-counted one stack");
        var plan = RecipePlanner.Plan(player, recipe, 1, 1, new[] { Chest(two) });
        Check(plan != null && plan.Debits.Count == 2 && plan.Debits.Single(d => d.Item == one).Amount == 5 && plan.Debits.Single(d => d.Item == two).Amount == 3, "Planner could not reassign a smaller row to Q2");
    }

    private void ExcludeUpgradeAndLowerWorldLevel()
    {
        var target = Stack("blade", 1);
        var stale = Stack("blade", 1);
        stale.m_worldLevel = Game.m_worldLevel - 1;
        var player = Crafter(target);
        var recipe = RecipeWith(false, Row("blade", 1));
        Check(RecipePlanner.Plan(player, recipe, 1, 1, new[] { Chest(stale) }, target) == null, "Consumed upgrade target or an ineligible world level");
        var replacement = Stack("blade", 1);
        var plan = RecipePlanner.Plan(player, recipe, 1, 1, new[] { Chest(replacement) }, target);
        Check(plan?.Debits.Single().Item == replacement, "A valid replacement was skipped");
    }

    private void LastStackReplan()
    {
        var last = Stack("resin", 2);
        var chest = Chest(last);
        var sources = new[] { chest };
        var recipe = RecipeWith(false, Row("resin", 2));
        var first = Crafter();
        var second = Crafter();
        Check(RecipePlanner.Plan(first, recipe, 1, 1, sources) != null && RecipePlanner.Plan(second, recipe, 1, 1, sources) != null, "Preflight must see the same last stack");
        // Model grants arriving serially, without simulating RPCs or authority transfer.
        var grantOne = RecipePlanner.Plan(first, recipe, 1, 1, sources);
        var debit = grantOne.Debits.Single();
        Check(debit.Inventory.RemoveItem(debit.Item, debit.Amount), "Vanilla debit failed");
        Check(RecipePlanner.Plan(second, recipe, 1, 1, sources) == null && chest.GetInventory().NrOfItems() == 0, "Second plan spent a stale stack");
    }

    private void RollbackRestoresIdentityAndNotifications()
    {
        var inventory = new Inventory("player", null, 8, 4);
        var upgrade = Stack("upgrade", 1);
        var merged = Stack("output", 3);
        Place(inventory, upgrade);
        Place(inventory, merged);
        var material = Stack("mat", 5);
        var chest = Chest(material).GetInventory();
        var snapshots = new[] { new InventorySnapshot(inventory), new InventorySnapshot(chest) };
        Check(inventory.RemoveItem(upgrade) && chest.RemoveItem(material, 2), "Partial vanilla mutation setup failed");
        merged.m_stack += 4;
        merged.m_cheated = true;
        merged.m_gridPos = new Vector2i(3, 1);
        Place(inventory, Stack("new output", 1));
        int notifications = 0;
        bool completeAtNotification = true;
        inventory.m_onChanged += delegate { notifications++; completeAtNotification &= material.m_stack == 5; };
        chest.m_onChanged += delegate { notifications++; completeAtNotification &= inventory.ContainsItem(upgrade); };
        InventorySnapshot.RestoreAll(snapshots);
        Check(inventory.GetAllItems().SequenceEqual(new[] { upgrade, merged }) && chest.GetAllItems().Single() == material, "Rollback changed identity, order or membership");
        Check(material.m_stack == 5 && merged.m_stack == 3 && !merged.m_cheated && merged.m_gridPos == new Vector2i(1, 0), "Rollback lost state");
        Check(completeAtNotification && notifications == 2, "Other inventory still dirty at notification");
        InventorySnapshot.RestoreAll(snapshots);
        Check(notifications == 2, "Repeated rollback notified unchanged inventories");
    }

    private void CommitSplitPaymentOnce()
    {
        var hand = Stack("fuel", 1);
        var partial = Stack("fuel", 4);
        var last = Stack("fuel", 2);
        var player = Crafter(hand);
        Know(player, "fuel");
        var first = Chest(last);
        var second = Chest(partial);
        var plan = RecipePlanner.Plan(player, RecipeWith(true, Row("fuel", 5)), 1, 1, new[] { first, second });
        bool paid = false;
        CraftExecution.CommitPayment(plan, ref paid);
        Check(paid && !player.GetInventory().ContainsItem(hand) && !first.GetInventory().ContainsItem(last) &&
            second.GetInventory().ContainsItem(partial) && partial.m_stack == 2, "Distributed payment failed");
        // Replenish the identical source objects so stock validation alone would permit another debit.
        Place(player.GetInventory(), hand);
        Place(first.GetInventory(), last);
        bool duplicateRejected = false;
        try { CraftExecution.CommitPayment(plan, ref paid); }
        catch (InvalidOperationException) { duplicateRejected = true; }
        Check(duplicateRejected && partial.m_stack == 2 && player.GetInventory().ContainsItem(hand) && first.GetInventory().ContainsItem(last), "Allowed repeat payment");
    }

    private void RollBackInterruptedPayment()
    {
        var hand = Stack("wood", 2);
        var partial = Stack("wood", 5);
        var player = Crafter(hand);
        var chest = Chest(partial);
        var plan = RecipePlanner.Plan(player, RecipeWith(false, Row("wood", 4)), 1, 1, new[] { chest });
        var snapshots = new[] { new InventorySnapshot(player.GetInventory()), new InventorySnapshot(chest.GetInventory()) };
        var failure = new InvalidOperationException("Injected failure after the second removal");
        Action interrupt = () => throw failure;
        bool paid = false, interrupted = false;
        chest.GetInventory().m_onChanged += interrupt;
        try { CraftExecution.CommitPayment(plan, ref paid); }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure)) { interrupted = true; }
        finally { chest.GetInventory().m_onChanged -= interrupt; }
        Check(interrupted && !paid && !player.GetInventory().ContainsItem(hand) && partial.m_stack == 3,
            "Expected failure after partial payment");
        InventorySnapshot.RestoreAll(snapshots);
        Check(player.GetInventory().GetAllItems().Single() == hand && hand.m_stack == 2 &&
            chest.GetInventory().GetAllItems().Single() == partial && partial.m_stack == 5, "Interrupted payment did not roll back");
    }

    private void VisibleRowAvailability()
    {
        var q1 = Stack("fiber", 5);
        var q2 = Stack("fiber", 3, 2);
        var player = Crafter(q1, q2);
        // No network identity or container access is granted to this UI fixture.
        AccessTools.DeclaredField(typeof(Character), "m_nview").SetValue(player, player.gameObject.AddComponent<ZNetView>());
        var recipe = RecipeWith(false, Row("fiber", 3), Row("fiber", 5));
        var rows = RecipePlanner.Rows(player, recipe, 1, 1, null);
        Check(rows[0].Available == 3 && rows[1].Available == 5, "UI combined qualities or ignored the planner's backtracking");
        var twice = Row("fiber", 3);
        var repeated = RecipeWith(false, twice, twice);
        RecipePlanner.Rows(player, repeated, 1, 1, null);
        player.GetInventory().RemoveItem(q2);
        rows = RecipePlanner.Rows(player, repeated, 1, 1, null);
        Check(rows[0].Available == 5 && rows[1].Available == 2 && RecipePlanner.Preview(player, repeated, 1, 1, null) == null,
            "Duplicate rows reused a reservation or inventory invalidation failed");
        twice.m_amount = 2;
        rows = RecipePlanner.Rows(player, repeated, 1, 1, null);
        Check(rows[1].Available == 3 && RecipePlanner.Preview(player, repeated, 1, 1, null)?.Debits.Single().Amount == 4,
            "An in-place recipe edit left the displayed or payable amount stale");
    }

    private static void InstalledPaymentCalls()
    {
        var method = AccessTools.DeclaredMethod(typeof(InventoryGui), "DoCrafting");
        var patches = Harmony.GetPatchInfo(method);
        Check(patches != null && patches.Prefixes.Any(p => p.owner == Plugin.Id) &&
            patches.Transpilers.Any(p => p.owner == Plugin.Id), "DoCrafting patches were not installed");
        var calls = PatchProcessor.GetCurrentInstructions(method).Select(i => i.operand).OfType<MethodInfo>()
            .Where(m => m.DeclaringType == typeof(CraftExecution)).ToList();
        foreach (string name in new[] { "PaySingle", "PayRecipe", "ItemCheated" })
            Check(calls.Count(m => m.Name == name) == 1, "Incorrect number of transformed calls to " + name);
    }

    private void OnlyKnownChestAlternatives()
    {
        var unknown = Stack("unseen", 3);
        var known = Stack("seen", 3);
        var recipe = RecipeWith(true, Row("unseen", 2), Row("seen", 2));
        var player = Crafter();
        Know(player, "seen");
        var choice = RecipePlanner.Plan(player, recipe, 1, 1, new[] { Chest(unknown, known) });
        Check(choice?.Selected == known, "A chest supplied an undiscovered alternative");
        var onHand = Crafter(unknown);
        Check(RecipePlanner.Plan(onHand, recipe, 1, 1, Array.Empty<Container>())?.Selected == unknown,
            "Vanilla's available on-hand ingredient was lost");
    }
}
