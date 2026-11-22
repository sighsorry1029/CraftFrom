using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class ProductionWorkflow
{
    private static readonly MethodInfo SetCollectionSlot = AccessTools.DeclaredMethod(typeof(CookingStation), "SetSlot");
    private static readonly FieldInfo WorldDrops = AccessTools.DeclaredField(typeof(ItemDrop), "s_instances");
    private static readonly AccessTools.FieldRef<Player, GameObject> CollectionHover =
        AccessTools.FieldRefAccess<Player, GameObject>("m_hovering");
    private static Component deferredCollectionStation;
    private static Action<bool> deferredCollectionResult;

    internal static void RunClientCollection(Action<string> log)
    {
        if (!StationHoverChecks.IsClientSandbox) return;
        using var f = new Fixture(log);
        try
        {
            f.Initialize();
            CollectionCases(f);
            log("CFC_COLLECTION_CLIENT_PASS " + f.Passed + " native collection groups; FineDining=" + f.FineDining);
        }
        catch (Exception error) { log("CFC_COLLECTION_CLIENT_FAIL " + error); }
    }

    private static void CollectionCases(Fixture f)
    {
        f.Case(nameof(NativeSinglePickup), () => NativeSinglePickup(f));
        f.Case(nameof(ModifierCollectsFinishedOnly), () =>
        {
            float previous = Plugin.SearchRange.Value;
            try { ModifierCollectsFinishedOnly(f); }
            finally { Plugin.SearchRange.Value = previous; }
        });
        f.Case(nameof(DeferredCollectionUsesOriginalSlots), () => DeferredCollectionUsesOriginalSlots(f));
        f.Case(nameof(InterruptedCookingDropReceipt), () => InterruptedCookingDropReceipt(f));
        if (f.FineDining) f.Case(nameof(FineDiningManualAndAutoPickup), () => FineDiningManualAndAutoPickup(f));
    }

    private static void FillForCollection(Action<FixtureInput> body, KeyboardShortcut shortcut)
    {
        var current = AccessTools.DeclaredField(typeof(UnityInput), "_current");
        var original = UnityInput.Current;
        var oldShortcut = Plugin.FillAllKey.Value;
        var keys = new FixtureInput();
        try
        {
            current.SetValue(null, keys);
            Plugin.FillAllKey.Value = shortcut;
            body(keys);
        }
        finally { current.SetValue(null, original); Plugin.FillAllKey.Value = oldShortcut; }
    }

    internal static void SetCookingSlot(CookingStation station, int slot, ItemDrop item, int status, bool cheated = false)
    {
        var phase = Enum.ToObject(SetCollectionSlot.GetParameters()[3].ParameterType, status);
        SetCollectionSlot.Invoke(station, new object[] { slot, item ? item.name : "", 0f, phase, cheated, 0L });
    }

    internal static bool PressFood(CookingStation station, Player player, bool hold = false)
    {
        CollectionHover(player) = station.m_addFoodSwitch ? station.m_addFoodSwitch.gameObject : station.gameObject;
        return station.m_addFoodSwitch ? station.m_addFoodSwitch.Interact(player, hold, false) : station.Interact(player, hold, false);
    }

    private static string WorldPrefab(ItemDrop item) => Utils.GetPrefabName(item.gameObject);

    internal static void PressBulkFood(CookingStation station, Player player) =>
        FillForCollection(keys =>
        {
            keys.Set(KeyCode.LeftShift, KeyCode.E);
            PressFood(station, player);
        }, new KeyboardShortcut(KeyCode.LeftShift));

    private static void WithNativeDrops(Action<Func<ItemDrop[]>> body)
    {
        var instances = (List<ItemDrop>)WorldDrops.GetValue(null);
        var original = new HashSet<ItemDrop>(instances);
        ItemDrop[] Added() => instances.Where(item => item && !original.Contains(item)).ToArray();
        try { body(Added); }
        finally { foreach (var item in Added()) if (item) ZNetScene.instance.Destroy(item.gameObject); }
    }

    private static byte[] CollectionStock(Inventory inventory)
    {
        var package = new ZPackage();
        inventory.Save(package);
        return package.GetArray();
    }

    private static void NativeSinglePickup(Fixture f)
    {
        var station = f.Cooking();
        var recipe = station.m_conversion.First(c => c?.m_from && c.m_to);
        station.m_canGiveBonusYield = false;
        SetCookingSlot(station, 0, recipe.m_to, 1);
        SetCookingSlot(station, 1, station.m_overCookedItem, 2);
        f.Add(f.Box, recipe.m_from, 2);
        var stock = CollectionStock(f.Box);
        FillForCollection(keys => WithNativeDrops(drops =>
        {
            keys.Set(KeyCode.E);
            Check(PressFood(station, f.Player), "Ordinary Use did not collect a cooked slot");
            Check(drops().Length == 1 && WorldPrefab(drops()[0]) == recipe.m_to.name &&
                State(station).GetString("slot0") == "" && State(station).GetString("slot1") == station.m_overCookedItem.name &&
                stock.SequenceEqual(CollectionStock(f.Box)), "Ordinary Use removed more than the first finished slot or spent stock");
        }), new KeyboardShortcut(KeyCode.LeftShift));
    }

    private static void ModifierCollectsFinishedOnly(Fixture f)
    {
        var station = f.Cooking(fuel: true);
        Check(station.m_slots.Length >= 4 && station.m_addFoodSwitch && station.m_addFuelSwitch,
            "Real oven must have distinct switches and space for cooked, burnt, raw and free slots");
        var recipe = station.m_conversion.First(c => c?.m_from && c.m_to);
        station.m_canGiveBonusYield = false;
        station.m_recordCrafter = true;
        station.m_spawnFullDurability = true;
        SetCookingSlot(station, 0, recipe.m_to, 1, cheated: true);
        SetCookingSlot(station, 1, station.m_overCookedItem, 2);
        SetCookingSlot(station, 2, recipe.m_from, 0);
        f.Add(f.Bag, recipe.m_from, 2); f.Add(f.Box, recipe.m_from, 3); f.Add(f.Box, station.m_fuelItem, 1);
        State(station).Set(ZDOVars.s_fuel, 0f);
        FillForCollection(keys => WithNativeDrops(drops =>
        {
            keys.Set(KeyCode.B, KeyCode.LeftControl, KeyCode.E);
            Check(ProductionExecution.FillAllRequested(), "Custom modifier is not active with Use held");
            CollectionHover(f.Player) = station.m_addFuelSwitch.gameObject;
            station.m_addFuelSwitch.Interact(f.Player, false, false);
            Check(drops().Length == 0 && State(station).GetFloat(ZDOVars.s_fuel) == 1f && Filled(station) == 3,
                "Fuel switch consumed a cooking output or failed to accept its fuel");
            var bag = CollectionStock(f.Bag); var box = CollectionStock(f.Box);
            Plugin.SearchRange.Value = 0;
            var text = station.m_addFoodSwitch.GetHoverText();
            Check(text.Contains("(2)") && !station.m_addFuelSwitch.GetHoverText().Contains("(2)"),
                "Food and fuel switches advertised the same collection action: " + text);
            PressFood(station, f.Player);
            var items = drops();
            Check(items.Length == 2 && items.Count(i => WorldPrefab(i) == recipe.m_to.name) == 1 &&
                items.Count(i => WorldPrefab(i) == station.m_overCookedItem.name) == 1 &&
                items.Single(i => WorldPrefab(i) == recipe.m_to.name).m_itemData.m_cheated &&
                !items.Single(i => WorldPrefab(i) == station.m_overCookedItem.name).m_itemData.m_cheated &&
                items.All(i => i.m_itemData.m_crafterID == f.Player.GetPlayerID() &&
                    i.m_itemData.m_crafterName == f.Player.GetPlayerName() &&
                    i.m_itemData.m_durability == i.m_itemData.m_shared.m_maxDurability && i.GetComponent<ZNetView>().IsValid()),
                "Cooked/burnt world drops lost their native provenance or amount: " +
                string.Join(", ", items.Select(i => WorldPrefab(i) + "/" + i.m_itemData.m_cheated + "/" + i.m_itemData.m_crafterID)));
            Check(State(station).GetString("slot2") == recipe.m_from.name && Filled(station) == 1,
                "Collection refilled free space or removed an unfinished item");
            station.m_addFoodSwitch.m_holdRepeatInterval = .01f;
            AccessTools.DeclaredField(typeof(Switch), "m_lastUseTime").SetValue(station.m_addFoodSwitch, -100f);
            PressFood(station, f.Player, hold: true);
            Check(Filled(station) == 1 && drops().Length == 2 && bag.SequenceEqual(CollectionStock(f.Bag)) &&
                box.SequenceEqual(CollectionStock(f.Box)), "Held collection replayed outputs or paid ingredients for an insertion");
        }), new KeyboardShortcut(KeyCode.B, KeyCode.LeftControl));
    }

    private static bool DeferCookingGrant(Component station, Action<bool> finished)
    {
        if (!station || station != deferredCollectionStation) return true;
        Check(deferredCollectionResult == null, "A second pending request replaced the original collection");
        deferredCollectionResult = finished;
        return false;
    }

    private static void DeferredCollectionUsesOriginalSlots(Fixture f)
    {
        var station = f.Cooking(fuel: true);
        var recipe = station.m_conversion.First(c => c?.m_from && c.m_to);
        station.m_canGiveBonusYield = false;
        var state = State(station);
        for (int i = 0; i < 2; ++i)
        {
            SetCookingSlot(station, i, recipe.m_from, 0);
            SetCookingSlot(station, i, recipe.m_to, 1);
        }
        f.Add(f.Box, recipe.m_from, 3);
        var stock = CollectionStock(f.Box);
        var gate = new Harmony("CraftFrom.Tests.DeferCookingGrant");
        deferredCollectionStation = station;
        try
        {
            gate.Patch(AccessTools.DeclaredMethod(typeof(ChestAuthority), "Acquire"),
                prefix: new HarmonyMethod(typeof(ProductionWorkflow), nameof(DeferCookingGrant)));
            FillForCollection(keys => WithNativeDrops(drops =>
            {
                keys.Set(KeyCode.LeftShift, KeyCode.E);
                PressFood(station, f.Player);
                Check(deferredCollectionResult != null && drops().Length == 0, "Collection did not wait for ownership");
                var callback = deferredCollectionResult;
                // Replace only the second slot with a fresh input of identical prefab and completed output.
                SetCookingSlot(station, 1, null, 0);
                SetCookingSlot(station, 1, recipe.m_from, 0);
                SetCookingSlot(station, 1, recipe.m_to, 1);
                gate.UnpatchSelf();
                callback(true);
                Check(state.GetString("slot0") == "" && state.GetString("slot1") == recipe.m_to.name && drops().Length == 1,
                    "Delayed grant failed to collect the unchanged first slot or collected a replacement output");
                callback(true);
                Check(drops().Length == 1 && state.GetString("slot1") == recipe.m_to.name &&
                    stock.SequenceEqual(CollectionStock(f.Box)), "Replayed completion collected a fresh slot or spent ingredients");
            }), new KeyboardShortcut(KeyCode.LeftShift));
        }
        finally { gate.UnpatchSelf(); deferredCollectionStation = null; deferredCollectionResult = null; }
    }

    private static void FineDiningManualAndAutoPickup(Fixture f)
    {
        var station = f.Cooking();
        var conversion = station.m_conversion.First(c => c?.m_from && c.m_to);
        var fd = Chainloader.PluginInfos["sighsorry.FineDining"].Instance.GetType().Assembly;
        var system = fd.GetType("FineDining.CookingStationAutoPopSystem", true);
        var planType = fd.GetType("FineDining.CookingStationSlotPlan", true);
        var ctor = AccessTools.GetDeclaredConstructors(planType).Single(c => c.GetParameters().Length == 5);
        var write = AccessTools.DeclaredMethod(system, "WritePlan");
        for (int slot = 0; slot < 2; ++slot)
        {
            SetCookingSlot(station, slot, conversion.m_from, 0);
            var plan = ctor.Invoke(new object[] { slot == 1, true, 1, conversion.m_from.name, conversion.m_to.name });
            Check(Equals(write.Invoke(null, new[] { station, (object)slot, plan }), true), "FineDining did not record native slot metadata");
            SetCookingSlot(station, slot, conversion.m_to, 1);
        }
        var skill = f.ResetCookingSkill();
        f.Add(f.Box, conversion.m_from, 2);
        var stock = CollectionStock(f.Box);
        FillForCollection(keys => WithNativeDrops(drops =>
        {
            // FineDining's own normal UpdateCooking postfix invokes this exact method.
            var process = AccessTools.DeclaredMethod(system, "ProcessCompletedSlots");
            process.Invoke(null, new object[] { station });
            Check(State(station).GetString("slot0") == conversion.m_to.name && State(station).GetString("slot1") == "" &&
                drops().Length == 2, "FineDining auto-ejection did not pay the bonus of exactly one selected slot");
            keys.Set(KeyCode.LeftShift, KeyCode.E);
            PressFood(station, f.Player);
            process.Invoke(null, new object[] { station });
            Check(Filled(station) == 0 && drops().Length == 4 && drops().All(d => WorldPrefab(d) == conversion.m_to.name) &&
                skill.m_accumulator == 0f && stock.SequenceEqual(CollectionStock(f.Box)),
                $"FineDining pickup: remaining slots={Filled(station)}, native drops={drops().Length}, prepaid XP delta={skill.m_accumulator}");
            var read = AccessTools.DeclaredMethod(system, "TryReadPlan");
            for (int i = 0; i < 2; ++i)
                Check(Equals(read.Invoke(null, new object[] { station, i, null }), false), "Consumed FineDining slot plan survived pickup");
        }), new KeyboardShortcut(KeyCode.LeftShift));
    }
}
