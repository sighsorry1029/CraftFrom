using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// Original Unity/Valheim components and inventories; inactive fixture objects do
// not register vanilla update loops or inject a player into the actual world.
internal static class ProductionChecks
{
    internal static void Run()
    {
        StationPreferenceStorageChecks.Run();
        SourceOrderAndSelection();
        SameTypeStackGridOrder();
        ChoiceTracksSourcesAndSlots();
        IdentityDiscoveryAndWorldLevel();
        CapacityReadsAuthoritativeState();
        MetadataRollback();
        InstalledPaymentCalls();
    }

    private static void SourceOrderAndSelection()
    {
        using var f = new Fixture();
        var a = f.Input("CFC_Production_A", "$cfc_test_a");
        var b = f.Input("CFC_Production_B", "$cfc_test_b");
        var player = f.Player();
        var chest = f.Chest();
        Know(player, a, b);
        var handB = Add(player.GetInventory(), b, 2);
        var chestA = Add(chest.GetInventory(), a, 4);
        var chestB = Add(chest.GetInventory(), b, 3);
        handB.m_gridPos = new Vector2i(7, 0);
        chestA.m_gridPos = new Vector2i(0, 1);
        chestB.m_gridPos = new Vector2i(5, 0);
        var inputs = new[] { a, b };
        var one = ProductionPlanner.Plan(player, inputs, new[] { chest }, 1);
        Check(one.Count == 1 && one[0].Item == handB && one[0].Chest == null && one[0].Amount == 1,
            "First chest conversion displaced the available backpack alternative");
        var split = ProductionPlanner.Plan(player, inputs, new[] { chest }, 3);
        Check(split.Count == 2 && split[0].Item == handB && split[0].Amount == 2 &&
            split[1].Item == chestA && split[1].Amount == 1, "Chest-only input types must retain conversion order even when another type occupies an earlier slot");
        var handA = Add(player.GetInventory(), a, 1);
        handA.m_gridPos = new Vector2i(0, 1);
        player.GetInventory().GetAllItems().Reverse();
        int notifications = 0;
        player.GetInventory().m_onChanged += () => ++notifications;
        chest.GetInventory().m_onChanged += () => ++notifications;
        var batch = ProductionPlanner.Plan(player, inputs, new[] { chest }, 7);
        Check(batch.Count == 3 && batch[0].Item == handB && batch[0].Amount == 2 &&
            batch[1].Item == handA && batch[1].Amount == 1 && batch[2].Item == chestA && batch[2].Amount == 4,
            "Batch must finish the backpack in y/x grid order, then retain chest input conversion order");
        var manual = ProductionPlanner.Plan(player, inputs, new[] { chest }, 99, handA);
        Check(manual.Count == 1 && manual[0].Item == handA && manual[0].Amount == 1,
            "Manual selection silently substituted or supplemented another stack");
        Check(ProductionPlanner.Plan(player, inputs, new[] { chest }, 1, chestA).Count == 0 &&
            ProductionPlanner.Plan(player, inputs, new[] { chest }, 1, handB.Clone()).Count == 0,
            "Manual selection accepted a chest item or an item outside the inventory");
        var duplicates = ProductionPlanner.Plan(player, new[] { a, b, a }, new[] { chest, chest }, 99);
        Check(duplicates.Sum(d => d.Amount) == 10 && duplicates.Select(d => d.Item).Distinct().Count() == 4,
            "Duplicate chest/conversion entries reserved a stack twice");
        var choice = ProductionExecution.CaptureChoice(batch);
        Check(ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, inputs, new[] { chest }, 7)) &&
            !ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, new[] { b, a }, new[] { chest }, 7)),
            "Chest input conversion order was lost during revalidation");
        var backpackChoice = ProductionExecution.CaptureChoice(ProductionPlanner.Plan(player, inputs, new[] { chest }, 3));
        Check(ProductionExecution.SameChoice(backpackChoice, ProductionPlanner.Plan(player, new[] { b, a }, new[] { chest }, 3)),
            "Conversion registration order displaced backpack grid priority");
        Check(notifications == 0 && handA.m_stack == 1 && handB.m_stack == 2 && chestA.m_stack == 4,
            "Read-only planning mutated inventory or raised change notifications");
    }

    private static void SameTypeStackGridOrder()
    {
        using var f = new Fixture();
        var input = f.Input("CFC_Production_Stacks", "$cfc_stack_order");
        var player = f.Player();
        var lowerRow = Add(player.GetInventory(), input, 8, quality: 1);
        var topRight = Add(player.GetInventory(), input, 1, quality: 2);
        var topLeft = Add(player.GetInventory(), input, 5, quality: 3);
        lowerRow.m_gridPos = new Vector2i(0, 1);
        topRight.m_gridPos = new Vector2i(6, 0);
        topLeft.m_gridPos = new Vector2i(2, 0);
        var plan = ProductionPlanner.Plan(player, new[] { input }, Array.Empty<Container>(), 7);
        Check(plan.Count == 3 && plan[0].Item == topLeft && plan[0].Amount == 5 &&
            plan[1].Item == topRight && plan[1].Amount == 1 && plan[2].Item == lowerRow && plan[2].Amount == 1,
            "Same-kind stacks followed insertion, quality or size instead of row then column");
    }

    private static void ChoiceTracksSourcesAndSlots()
    {
        using var f = new Fixture();
        var input = f.Input("CFC_Production_Choice", "$cfc_choice");
        var player = f.Player();
        var first = f.Chest();
        var second = f.Chest();
        Know(player, input);
        var item = Add(first.GetInventory(), input, 3);
        var alternate = Add(second.GetInventory(), input, 3);
        item.m_gridPos = alternate.m_gridPos = new Vector2i(1, 1);
        item.m_customData["z"] = "last";
        item.m_customData["a"] = "first";
        alternate.m_customData = new Dictionary<string, string>(item.m_customData);
        var plan = ProductionPlanner.Plan(player, new[] { input }, new[] { first, second }, 1);
        var choice = ProductionExecution.CaptureChoice(plan);
        Check(!ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, new[] { input }, new[] { second, first }, 1)),
            "A same-kind, same-quality replacement chest silently changed the chosen source");

        item.m_gridPos = new Vector2i(2, 1);
        Check(!ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 1)),
            "Moving the same item object to another slot changed the stored choice snapshot");
        item.m_gridPos = new Vector2i(1, 1);
        item.m_quality = 2;
        Check(!ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 1)),
            "Mutating an existing item object's quality changed the stored choice snapshot");
        item.m_quality = 1;
        item.m_customData["a"] = "changed";
        Check(!ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 1)),
            "Changed selected-stack metadata was accepted after an ownership wait");
        item.m_customData["a"] = "first";
        item.m_stack = 2;
        Check(ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 1)),
            "Corrected owner stock with enough items rejected the same selected source, slot and payment");
        item.m_stack = 0;
        Check(!ProductionExecution.SameChoice(choice, ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 1)),
            "An empty selected stack still satisfied the recorded payment");
        item.m_stack = 3;
        var fullChoice = ProductionExecution.CaptureChoice(ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 3));
        item.m_stack = 2;
        Check(!ProductionExecution.SameChoice(fullChoice, ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 3)),
            "Corrected stock below the planned payment silently reduced the transaction");
        item.m_stack = 3;
        var recreated = item.Clone();
        recreated.m_customData = new Dictionary<string, string> { ["a"] = "first", ["z"] = "last" };
        first.GetInventory().GetAllItems()[0] = recreated;
        Check(!ReferenceEquals(item, recreated) && ProductionExecution.SameChoice(choice,
            ProductionPlanner.Plan(player, new[] { input }, new[] { first }, 1)),
            "Equivalent recreated item values or dictionary insertion order were rejected");
    }

    private static void IdentityDiscoveryAndWorldLevel()
    {
        using var f = new Fixture();
        var wanted = f.Input("CFC_Production_Wanted", "$cfc_shared_alias");
        var alias = f.Input("CFC_Production_Other", "$cfc_shared_alias");
        var player = f.Player();
        var wrong = f.Chest();
        var right = f.Chest();
        Add(wrong.GetInventory(), alias, 6);
        var correct = Add(right.GetInventory(), wanted, 3);
        Check(ProductionPlanner.Plan(player, new[] { wanted }, new[] { wrong, right }, 99).Count == 0,
            "Undiscovered chest resource was usable");
        Know(player, wanted);
        var plan = ProductionPlanner.Plan(player, new[] { wanted }, new[] { wrong, right }, 99);
        Check(plan.Count == 1 && plan[0].Item == correct && plan[0].Amount == 3,
            "Identical display name matched a different prefab");
        var selectedWrong = Add(player.GetInventory(), alias, 1);
        Check(ProductionPlanner.Plan(player, new[] { wanted }, new[] { right }, 1, selectedWrong).Count == 0,
            "Manual selection bypassed prefab identity");

        int previousWorldLevel = Game.m_worldLevel;
        try
        {
            Game.m_worldLevel = 3;
            var worldPlayer = f.Player();
            var old = Add(worldPlayer.GetInventory(), wanted, 7, worldLevel: 2);
            var current = Add(worldPlayer.GetInventory(), wanted, 2, worldLevel: 3);
            var future = Add(worldPlayer.GetInventory(), wanted, 4, worldLevel: 4);
            var empty = Add(worldPlayer.GetInventory(), wanted, 1, quality: 2, worldLevel: 3);
            empty.m_stack = 0;
            var levels = ProductionPlanner.Plan(worldPlayer, new[] { wanted }, Array.Empty<Container>(), 99);
            Check(levels.Count == 2 && levels[0].Item == current && levels[1].Item == future && levels.Sum(d => d.Amount) == 6,
                "Production planning consumed lower world-level or empty stacks");
            Check(ProductionPlanner.Plan(worldPlayer, new[] { wanted }, Array.Empty<Container>(), 1, old).Count == 0 &&
                ProductionPlanner.Plan(worldPlayer, new[] { wanted }, Array.Empty<Container>(), 1, current).Count == 1,
                "Explicit on-hand selection lost world-level validation or required discovery");
        }
        finally { Game.m_worldLevel = previousWorldLevel; }
    }

    private static void CapacityReadsAuthoritativeState()
    {
        using var f = new Fixture();
        var smelter = f.Station<Smelter>(out var smelterState);
        smelter.m_fuelItem = f.Input("CFC_Test_Fuel", "$cfc_test_fuel");
        smelter.m_maxOre = 10;
        smelter.m_maxFuel = 5;
        Check(ProductionPlanner.Capacity(smelter, false) == 10, "Empty smelter lost capacity");
        smelterState.Set(ZDOVars.s_queued, 9);
        Check(ProductionPlanner.Capacity(smelter, false) == 1, "Queue count was stale");
        smelterState.Set(ZDOVars.s_queued, 11);
        Check(ProductionPlanner.Capacity(smelter, false) == 0, "Overfull queue admitted more ore");
        smelterState.Set(ZDOVars.s_fuel, 0.5f);
        Check(ProductionPlanner.Capacity(smelter, true) == 4, "Fractional fuel allowed an overflowing final item");
        smelterState.Set(ZDOVars.s_fuel, 5f);
        Check(ProductionPlanner.Capacity(smelter, true) == 0, "Full fuel accepted another item");
        smelterState.Set(ZDOVars.s_fuel, float.NaN);
        Check(ProductionPlanner.Capacity(smelter, true) == 0, "Invalid fuel admitted an insertion");

        var cooking = f.Station<CookingStation>(out var cookingState);
        cooking.m_useFuel = true;
        cooking.m_fuelItem = smelter.m_fuelItem;
        cooking.m_slots = new Transform[3];
        cooking.m_requireFire = false;
        cooking.m_maxFuel = 10;
        Check(ProductionPlanner.Capacity(cooking, false) == 3, "Empty cooking slots lost capacity");
        cookingState.Set("slot0", "CFC_Test_Raw");
        cookingState.Set("slot2", "CFC_Test_Done");
        Check(ProductionPlanner.Capacity(cooking, false) == 1, "Cooking slot contents were ignored");
        cookingState.Set("slot1", "CFC_Test_Burnt");
        Check(ProductionPlanner.Capacity(cooking, false) == 0, "Full cooking station accepted another input");
        cookingState.Set("slot1", "");
        Check(ProductionPlanner.Capacity(cooking, false) == 1, "An emptied cooking slot remained stale");
        cookingState.Set(ZDOVars.s_fuel, 8.25f);
        Check(ProductionPlanner.Capacity(cooking, true) == 1, "Cooking fuel capacity rounded up");
        AccessTools.DeclaredField(typeof(ZNetView), "m_zdo").SetValue(cooking.GetComponent<ZNetView>(), null);
        Check(ProductionPlanner.Capacity(cooking, false) == 0 && ProductionPlanner.Capacity(cooking, true) == 0,
            "Unloaded station remained eligible");
    }

    private static void MetadataRollback()
    {
        using var f = new Fixture();
        f.Station<Smelter>(out var state);
        state.Set("existing-float", 2.5f);
        state.Set("existing-vector", new Vector3(1, 2, 3));
        state.Set("existing-rotation", Quaternion.Euler(10, 20, 30));
        state.Set("existing-int", 7);
        state.Set("existing-long", 81122334455L);
        state.Set("existing-string", "before");
        state.Set("existing-bytes", new byte[] { 1, 2, 3 });
        var originalRotation = state.GetQuaternion("existing-rotation", Quaternion.identity);
        state.OwnerRevision = 17;
        AccessTools.DeclaredProperty(typeof(ZDO), "Owned").SetValue(state, true);
        ZDOExtraData.SetOwner(state.m_uid, ZDOID.AddUser(9133001));
        var snapshot = new StationSnapshot(state);
        state.Set("existing-float", 9f);
        state.Set("existing-vector", Vector3.zero);
        state.Set("existing-rotation", Quaternion.identity);
        state.Set("existing-int", 0);
        state.Set("existing-long", 0L);
        state.Set("existing-string", "after");
        // In-place changes catch snapshots retaining an alias to the byte array.
        state.GetByteArray("existing-bytes")[0] = 99;
        state.Set("new-float", 9f);
        state.Set("new-vector", Vector3.one);
        state.Set("new-rotation", Quaternion.identity);
        state.Set("new-int", 9);
        state.Set("new-long", 9L);
        state.Set("new-string", "new");
        state.Set("new-bytes", new byte[] { 9 });
        uint beforeRestore = state.DataRevision;
        state.OwnerRevision = 18;
        ZDOExtraData.SetOwner(state.m_uid, ZDOID.AddUser(9133002));
        snapshot.Restore();
        Check(state.GetFloat("existing-float") == 2.5f && state.GetVec3("existing-vector", Vector3.zero) == new Vector3(1, 2, 3) &&
            Quaternion.Angle(state.GetQuaternion("existing-rotation", Quaternion.identity), originalRotation) < 0.01f &&
            state.GetInt("existing-int") == 7 && state.GetLong("existing-long") == 81122334455L &&
            state.GetString("existing-string") == "before" && state.GetByteArray("existing-bytes").SequenceEqual(new byte[] { 1, 2, 3 }),
            "Rollback failed to restore existing typed metadata");
        Check(!state.GetFloat("new-float", out _) && !state.GetVec3("new-vector", out _) &&
            !state.GetQuaternion("new-rotation", out _) && !state.GetInt("new-int", out _) &&
            !ZDOExtraData.GetLong(state.m_uid, "new-long".GetStableHashCode(), out _) &&
            !state.GetString("new-string", out _) && !state.GetByteArray("new-bytes", out _),
            "Rollback retained metadata keys added by an interrupted insertion");
        Check(state.DataRevision > beforeRestore && state.OwnerRevision == 18 && state.GetOwner() == 9133002,
            "Rollback rewound data revision or ownership generation");
        snapshot.Restore();
        Check(state.GetByteArray("existing-bytes").SequenceEqual(new byte[] { 1, 2, 3 }), "Snapshot could not be restored twice");
    }

    private static void InstalledPaymentCalls()
    {
        foreach (var contract in new[] {
            (ProductionExecution.Cook, new[] { "PayOne" }),
            (ProductionExecution.Ore, new[] { "Pay" }),
            (ProductionExecution.SmelterFuel, new[] { "HaveFuel", "PayFuel" }),
            (ProductionExecution.CookingFuel, new[] { "HaveFuel", "PayFuel" }) })
        {
            var calls = PatchProcessor.GetCurrentInstructions(contract.Item1).Select(i => i.operand).OfType<MethodInfo>()
                .Where(m => m.DeclaringType == typeof(ProductionExecution)).ToArray();
            foreach (string name in contract.Item2)
                Check(calls.Count(m => m.Name == name) == 1, "Incorrect transformed production payment call: " + name);
        }
    }

    private static void Know(Player player, params ItemDrop[] inputs)
    {
        var known = (HashSet<string>)AccessTools.DeclaredField(typeof(Player), "m_knownMaterial").GetValue(player);
        foreach (var input in inputs) known.Add(input.m_itemData.m_shared.m_name);
    }

    private static ItemDrop.ItemData Add(Inventory inventory, ItemDrop input, int count, int quality = 1, int? worldLevel = null)
    {
        var item = input.m_itemData.Clone();
        item.m_dropPrefab = input.gameObject;
        item.m_stack = count;
        item.m_quality = quality;
        item.m_worldLevel = worldLevel ?? Game.m_worldLevel;
        Check(inventory.AddItem(item) && inventory.ContainsItem(item), "Could not seed original inventory fixture");
        return item;
    }

    private sealed class Fixture : IDisposable
    {
        private static uint nextId = 16000;
        private readonly List<GameObject> roots = new();
        private readonly List<ZDO> states = new();

        private T Inactive<T>() where T : Component
        {
            var root = new GameObject("CFC production fixture " + typeof(T).Name);
            root.SetActive(false);
            roots.Add(root);
            return root.AddComponent<T>();
        }

        internal Player Player() => Inactive<Player>();
        internal ItemDrop Input(string prefab, string name)
        {
            var item = Inactive<ItemDrop>();
            item.gameObject.name = prefab;
            item.m_itemData = new ItemDrop.ItemData
            {
                m_shared = new ItemDrop.ItemData.SharedData { m_name = name, m_maxStackSize = 50, m_maxQuality = 4 },
                m_dropPrefab = item.gameObject,
                m_stack = 1,
                m_quality = 1,
                m_worldLevel = Game.m_worldLevel
            };
            return item;
        }

        internal Container Chest()
        {
            var chest = Inactive<Container>();
            AccessTools.DeclaredField(typeof(Container), "m_inventory").SetValue(chest, new Inventory("CFC production chest", null, 8, 4));
            return chest;
        }

        internal T Station<T>(out ZDO state) where T : Component
        {
            var view = Inactive<ZNetView>();
            state = new ZDO { m_uid = new ZDOID(9133000, nextId++) };
            state.Init();
            states.Add(state);
            AccessTools.DeclaredField(typeof(ZNetView), "m_zdo").SetValue(view, state);
            var station = view.gameObject.AddComponent<T>();
            AccessTools.DeclaredField(typeof(T), "m_nview").SetValue(station, view);
            return station;
        }

        public void Dispose()
        {
            foreach (var root in roots) UnityEngine.Object.Destroy(root);
            foreach (var state in states) state.Reset();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
