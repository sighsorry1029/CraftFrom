using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class ProductionWorkflow
{
    private static CookingStation receiptStation;
    private static int receiptSpawnSlot = -1;
    private static bool interruptSecondSlot;
    private static readonly List<(int Slot, ZDOID Id, bool WasLiveOwner)> receiptOutputs = new();

    private static void InterruptedCookingDropReceipt(Fixture f)
    {
        var station = f.Cooking(fuel: true);
        var state = State(station);
        var conversion = station.m_conversion.First(c => c?.m_from && c.m_to);
        var burnt = station.m_overCookedItem;
        Check(station.m_slots.Length >= 3 && burnt && state.IsOwner(), "Cooking drop test needs three locally owned oven slots");
        station.m_canGiveBonusYield = false;
        station.m_requireFire = false;
        SetCookingSlot(station, 0, conversion.m_to, 1);
        SetCookingSlot(station, 1, burnt, 2, true);
        SetCookingSlot(station, 2, conversion.m_from, 0);
        var held = f.Add(f.Bag, conversion.m_from, 2);
        var stored = f.Add(f.Box, conversion.m_from, 3);

        var patches = new Harmony("sighsorry.CraftFrom.Tests.InterruptedCookingDrop");
        var hovering = AccessTools.DeclaredField(typeof(Player), "m_hovering");
        var previousHover = hovering.GetValue(f.Player);
        receiptStation = station;
        receiptOutputs.Clear();
        interruptSecondSlot = true;
        try
        {
            hovering.SetValue(f.Player, station.m_addFoodSwitch.gameObject);
            patches.Patch(AccessTools.DeclaredMethod(typeof(CookingStation), "SpawnItem"),
                prefix: new HarmonyMethod(typeof(ProductionWorkflow), nameof(EnterReceiptSpawn)),
                finalizer: new HarmonyMethod(typeof(ProductionWorkflow), nameof(LeaveReceiptSpawn)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(ItemDrop), nameof(ItemDrop.OnCreateNew), new[] { typeof(ItemDrop), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(ProductionWorkflow), nameof(ObserveReceiptOutput)));
            WithNativeDrops(drops => FillForCollection(keys =>
            {
                keys.Set(KeyCode.LeftShift, KeyCode.E);
                PressFood(station, f.Player);
                Check(!interruptSecondSlot && receiptOutputs.Select(d => d.Slot).SequenceEqual(new[] { 0, 1 }) &&
                    receiptOutputs.All(d => d.WasLiveOwner), "Expected failure after native Instantiate on the second locally owned output");
                var first = receiptOutputs[0].Id;
                var failed = receiptOutputs[1].Id;
                var remaining = drops().Where(IsRegisteredReceiptOutput).ToArray();
                Check(remaining.Length == 1 && remaining[0].m_itemData.m_dropPrefab == conversion.m_to.gameObject &&
                    ZNetScene.instance.FindInstance(first) == remaining[0].gameObject && !ZNetScene.instance.FindInstance(failed),
                    "An interrupted slot duplicated its world drop or removed an earlier completed output");
                Check(state.GetString("slot0") == "" && state.GetString("slot1") == burnt.name &&
                    state.GetInt("slotstatus1") == 2 && state.GetBool(ZDOVars.s_cheatedQueued + 1) &&
                    state.GetString("slot2") == conversion.m_from.name && Filled(station) == 2 && held.m_stack == 2 && stored.m_stack == 3,
                    "Failure did not preserve the second slot, raw food and unspent input stocks");

                keys.Set(KeyCode.E);
                PressFood(station, f.Player);
                var committed = drops().Where(IsRegisteredReceiptOutput).ToArray();
                Check(receiptOutputs.Count == 3 && receiptOutputs[2].Slot == 1 && receiptOutputs[2].WasLiveOwner &&
                    receiptOutputs.Select(d => d.Id).Distinct().Count() == 3 && committed.Length == 2 &&
                    ZNetScene.instance.FindInstance(first) && !ZNetScene.instance.FindInstance(failed) &&
                    committed.Any(d => d.gameObject == ZNetScene.instance.FindInstance(receiptOutputs[2].Id) &&
                        d.m_itemData.m_dropPrefab == burnt.gameObject && d.m_itemData.m_cheated),
                    "Explicit retry did not create exactly one replacement for the failed native drop");
                Check(state.GetString("slot1") == "" && state.GetString("slot2") == conversion.m_from.name &&
                    Filled(station) == 1 && held.m_stack == 2 && stored.m_stack == 3 && f.Bag.ContainsItem(held) && f.Box.ContainsItem(stored),
                    "Retry collected from another slot or inserted materials");
            }, new KeyboardShortcut(KeyCode.LeftShift)));
        }
        finally
        {
            patches.UnpatchSelf();
            hovering.SetValue(f.Player, previousHover);
            receiptStation = null;
            receiptSpawnSlot = -1;
            interruptSecondSlot = false;
            receiptOutputs.Clear();
        }
    }

    private static bool IsRegisteredReceiptOutput(ItemDrop drop)
    {
        var view = drop ? drop.GetComponent<ZNetView>() : null;
        return view && view.IsValid() && ZNetScene.instance.FindInstance(view.GetZDO().m_uid) == drop.gameObject;
    }

    private static void EnterReceiptSpawn(CookingStation __instance, int slot, out int __state)
    {
        __state = receiptSpawnSlot;
        receiptSpawnSlot = __instance == receiptStation ? slot : -1;
    }

    private static void LeaveReceiptSpawn(int __state) => receiptSpawnSlot = __state;

    private static void ObserveReceiptOutput(ItemDrop item)
    {
        if (receiptSpawnSlot < 0) return;
        var view = item.GetComponent<ZNetView>();
        var state = view ? view.GetZDO() : null;
        receiptOutputs.Add((receiptSpawnSlot, state?.m_uid ?? ZDOID.None,
            state != null && state.IsOwner() && IsRegisteredReceiptOutput(item)));
        if (receiptSpawnSlot != 1 || !interruptSecondSlot) return;
        interruptSecondSlot = false;
        throw new InvalidOperationException("EXPECTED: interrupted oven drop after native Instantiate");
    }
}
