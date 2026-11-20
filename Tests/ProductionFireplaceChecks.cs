using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class ProductionWorkflow
{
    private static readonly System.Reflection.MethodInfo FireReceiver = AccessTools.DeclaredMethod(typeof(Fireplace), "RPC_AddFuel");

    private static void FireplaceFractionalFuelAndCap(Fixture f)
    {
        var fire = f.Fire();
        fire.m_maxFuel = 10f;
        var stored = f.Add(f.Box, fire.m_fuelItem, 8);
        State(fire).Set(ZDOVars.s_fuel, 8.25f);
        Check(ProductionPlanner.Capacity(fire, true) == 1 && API.CountStationFuel(fire) == 8,
            "Fireplace fractional capacity did not follow native ceiling semantics");
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 9.25f && stored.m_stack == 7,
            "Fractional fireplace insertion lost its exact fuel increment or payment");
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 9.25f && stored.m_stack == 7 && ProductionPlanner.Capacity(fire, true) == 0,
            "Native ceiling-full fireplace accepted another fuel item");
        fire.m_maxFuel = 2.5f;
        WithFillAll(() => fire.Interact(f.Player, false, false));
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 9.25f && stored.m_stack == 7,
            "Lowering the live maximum spent material or removed stored overflow on E or fill-all");
        State(fire).Set(ZDOVars.s_fuel, 1.8f);
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 2.5f && stored.m_stack == 6,
            "Nonintegral fireplace maximum failed to clamp the final paid increment");
        fire.m_maxFuel = 3f;
        State(fire).Set(ZDOVars.s_fuel, -1f);
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 1f && stored.m_stack == 5,
            "Native clamp-before-add semantics were not preserved for negative initial fuel");
        fire.m_maxFuel = 33554432f;
        State(fire).Set(ZDOVars.s_fuel, 16777216f);
        Check(ProductionPlanner.Capacity(fire, true) == 0, "Unrepresentable one-unit float increment advertised usable capacity");
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 16777216f && stored.m_stack == 5,
            "A one-unit float increment that rounded away still consumed fuel");
    }

    private static void FireplaceSourceOrderAndSelection(Fixture f)
    {
        var fire = f.Fire();
        fire.m_maxFuel = 10f;
        var near = f.ExtraChest(fire.transform.position + Vector3.right * 0.5f).GetInventory();
        var later = f.AddAt(f.Bag, fire.m_fuelItem, 1, 0, 1);
        var earlier = f.AddAt(f.Bag, fire.m_fuelItem, 1, 3, 0, cheated: true);
        var close = f.Add(near, fire.m_fuelItem, 2);
        var far = f.Add(f.Box, fire.m_fuelItem, 3);
        fire.Interact(f.Player, false, false);
        Check(!f.Bag.ContainsItem(earlier) && f.Bag.ContainsItem(later) && close.m_stack == 2 && far.m_stack == 3,
            "Fireplace did not prefer backpack grid order");
        fire.Interact(f.Player, false, false);
        fire.Interact(f.Player, false, false);
        Check(!f.Bag.ContainsItem(later) && close.m_stack == 1 && far.m_stack == 3,
            "Fireplace did not prefer the nearest eligible chest after the backpack");
        fire.Interact(f.Player, false, false);
        fire.Interact(f.Player, false, false);
        Check(!near.ContainsItem(close) && far.m_stack == 2 && State(fire).GetFloat(ZDOVars.s_fuel) == 5f,
            "Fireplace did not continue to the next chest with exact per-unit payment");
        var other = f.AddAt(f.Bag, fire.m_fuelItem, 2, 0, 0);
        var selected = f.AddAt(f.Bag, fire.m_fuelItem, 2, 1, 0, cheated: true);
        WithFillAll(() => fire.UseItem(f.Player, selected));
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 7f && !f.Bag.ContainsItem(selected) && other.m_stack == 2 && far.m_stack == 2,
            "Explicit fireplace bulk input escaped the selected stack");
    }

    private static Fireplace faultFire;
    private static string fireFault;
    private static bool fireReceiverReached, fireReceiverSawPayment;
    private static Func<bool> fireWasPaid;

    private static bool FireplaceReceiverPrefix(Fireplace __instance)
    {
        if (__instance != faultFire) return true;
        fireReceiverReached = true;
        fireReceiverSawPayment = fireWasPaid();
        if (fireFault == "veto" || fireFault == "before")
        {
            State(__instance).Set("CFC_fire_failure", 99);
            if (fireFault == "before") throw new InvalidOperationException("CFC_FIRE_EXPECTED receiver before-write failure");
            return false;
        }
        return true;
    }

    private static void FireplaceReceiverPostfix(Fireplace __instance)
    {
        if (__instance == faultFire && fireFault == "after")
            throw new InvalidOperationException("CFC_FIRE_EXPECTED receiver after-write failure");
    }

    private static void FireplaceReceiverFailures(Fixture f)
    {
        var fire = f.Fire();
        fire.m_maxFuel = 5f;
        var stored = f.Add(f.Box, fire.m_fuelItem, 5);
        State(fire).Set("CFC_fire_failure", 17);
        var owner = new Harmony("CFC.Tests.Fireplace.ReceiverFailure");
        faultFire = fire;
        try
        {
            owner.Patch(FireReceiver,
                prefix: new HarmonyMethod(typeof(ProductionWorkflow), nameof(FireplaceReceiverPrefix)),
                postfix: new HarmonyMethod(typeof(ProductionWorkflow), nameof(FireplaceReceiverPostfix)));
            Check(ProductionExecution.Available(fire, true), "An external Fireplace receiver hook disabled fuel production");
            foreach (string mode in new[] { "veto", "before" })
            {
                fireFault = mode; fireReceiverReached = fireReceiverSawPayment = false;
                fireWasPaid = () => stored.m_stack == 4;
                fire.Interact(f.Player, false, false);
                Check(fireReceiverReached && fireReceiverSawPayment && stored.m_stack == 5 && f.Box.ContainsItem(stored) &&
                    State(fire).GetFloat(ZDOVars.s_fuel) == 0f && State(fire).GetInt("CFC_fire_failure") == 17,
                    "Rejected Fireplace fuel failed to restore the exact source and target snapshot: " + mode);
            }
            fireFault = "after"; fireReceiverReached = fireReceiverSawPayment = false;
            fire.Interact(f.Player, false, false);
            Check(fireReceiverReached && fireReceiverSawPayment && stored.m_stack == 4 && State(fire).GetFloat(ZDOVars.s_fuel) == 1f,
                "A Fireplace effect failure after durable acceptance refunded completed fuel");
        }
        finally { owner.UnpatchSelf(); faultFire = null; fireFault = null; fireWasPaid = null; }
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 2f && stored.m_stack == 3,
            "Fireplace receiver failure blocked or duplicated the next fuel action");
    }

    private static void FireplaceNativeModes(Fixture f)
    {
        var fire = f.Fire();
        var stored = f.Add(f.Box, fire.m_fuelItem, 4);
        fire.m_canTurnOff = true;
        State(fire).Set(ZDOVars.s_fuel, 1f);
        State(fire).Set(ZDOVars.s_state, 1);
        fire.Interact(f.Player, false, false);
        Check(State(fire).GetInt(ZDOVars.s_state) == 2 && State(fire).GetFloat(ZDOVars.s_fuel) == 1f && stored.m_stack == 4,
            "Ordinary E no longer toggled a native toggleable Fireplace");
        fire.Interact(f.Player, false, true);
        Check(State(fire).GetFloat(ZDOVars.s_fuel) == 2f && stored.m_stack == 3,
            "Native alternate Fireplace interaction did not refill");
        fire.m_canTurnOff = false;
        fire.m_infiniteFuel = true;
        fire.Interact(f.Player, false, false);
        fire.m_infiniteFuel = false;
        fire.m_canRefill = false;
        fire.Interact(f.Player, false, false);
        Check(stored.m_stack == 3 && State(fire).GetFloat(ZDOVars.s_fuel) == 2f,
            "Infinite or nonrefillable Fireplace consumed shared stock");
        fire.m_canRefill = true;
        State(fire).Set(ZDOVars.s_state, 1);
        var offering = ObjectDB.instance.GetItemPrefab("Stone").GetComponent<ItemDrop>();
        var hand = f.Add(f.Bag, offering, 3);
        var boxed = f.Add(f.Box, offering, 4);
        fire.m_fireworkItemList = new[] { new Fireplace.FireworkItem
            { m_fireworkItem = offering, m_fireworkItemCount = 2, m_fireworksEffects = new EffectList() } };
        Check(fire.IsBurning(), "Firework fixture did not retain native burning state");
        WithFillAll(() => fire.UseItem(f.Player, hand));
        Check(hand.m_stack == 1 && boxed.m_stack == 4 && stored.m_stack == 3 && State(fire).GetFloat(ZDOVars.s_fuel) == 2f,
            "A nonfuel firework offering was replaced with shared or bulk fuel handling");
    }

    private static void FireplaceExternalPatches(Fixture f)
    {
        var fire = f.Fire();
        var stored = f.Add(f.Box, fire.m_fuelItem, 3);
        var targets = new[] { AccessTools.DeclaredMethod(typeof(Fireplace), nameof(Fireplace.UseItem)), FireReceiver };
        var owner = new Harmony("CFC.Tests.Fireplace.UnknownExtensions");
        try
        {
            InstallExternal(owner, targets);
            Check(ProductionExecution.Available(fire, true), "Harmless external Fireplace patches were rejected");
            fire.Interact(f.Player, false, false);
            Check(stored.m_stack == 2 && State(fire).GetFloat(ZDOVars.s_fuel) == 1f,
                "External Fireplace patches duplicated or blocked payment");
            foreach (var target in targets)
            {
                string key = MethodKey(target);
                Check(ExternalPrefixes.Contains(key) && ExternalBodies.Contains(key) && ExternalPostfixes.Contains(key) && ExternalFinalizers.Contains(key),
                    "Admitted external Fireplace hooks did not execute: " + key);
            }
        }
        finally { RemoveExternal(owner, targets); }
    }

    private static void FillShortcutAndOneClickInput(Fixture f)
    {
        var current = AccessTools.DeclaredField(typeof(UnityInput), "_current");
        var blockedKeys = AccessTools.DeclaredField(typeof(KeyboardShortcut), "_modifierBlockKeyCodes");
        var originalInput = UnityInput.Current;
        object originalBlock = blockedKeys.GetValue(null);
        var oldShortcut = Plugin.FillAllKey.Value;
        var keys = new FixtureInput();
        try
        {
            current.SetValue(null, keys);
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
            keys.Set(KeyCode.LeftShift, KeyCode.E, KeyCode.W);
            Check(!Plugin.FillAllKey.Value.IsPressed() && ProductionExecution.FillAllRequested(),
                "Actual Shift+Use/movement still suffers KeyboardShortcut's extra-key exclusion");
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.B, KeyCode.LeftControl);
            keys.Set(KeyCode.B, KeyCode.LeftControl, KeyCode.E, KeyCode.W);
            Check(ProductionExecution.FillAllRequested(), "Custom fill shortcut rejected an unrelated Use key");
            keys.Set(KeyCode.B, KeyCode.E);
            Check(!ProductionExecution.FillAllRequested(), "A custom fill shortcut ignored its required modifier");
            Plugin.FillAllKey.Value = KeyboardShortcut.Empty;
            Check(!ProductionExecution.FillAllRequested(), "An empty fill shortcut became active");
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
            keys.Set(KeyCode.LeftShift, KeyCode.E, KeyCode.W);

            var smelter = f.Smelter();
            smelter.m_maxFuel = 300;
            Check(smelter.m_fuelItem.m_itemData.m_shared.m_maxStackSize >= 50, "Native fuel stack fixture needs at least fifty items");
            for (int i = 0; i < 4; ++i) f.Add(f.Bag, smelter.m_fuelItem, 50);
            for (int i = 0; i < 4; ++i) f.Add(f.Box, smelter.m_fuelItem, 50);
            string name = smelter.m_fuelItem.m_itemData.m_shared.m_name;
            var input = smelter.m_addWoodSwitch;
            Check(input, "Native smelter fuel Switch is unavailable");
            input.Interact(f.Player, false, false);
            Check(State(smelter).GetFloat(ZDOVars.s_fuel) == 300f && f.Bag.CountItems(name) == 0 && f.Box.CountItems(name) == 100,
                "One actual Shift+Use Switch click did not fill beyond the former 256 limit");
            State(smelter).Set(ZDOVars.s_fuel, 299f);
            input.m_holdRepeatInterval = 0.1f;
            AccessTools.DeclaredField(typeof(Switch), "m_lastUseTime").SetValue(input, Time.time - 1f);
            input.Interact(f.Player, true, false);
            Check(State(smelter).GetFloat(ZDOVars.s_fuel) == 299f && f.Box.CountItems(name) == 100,
                "Shift+Use hold replayed a completed fill batch");
            keys.Set(KeyCode.E);
            input.Interact(f.Player, true, false);
            Check(State(smelter).GetFloat(ZDOVars.s_fuel) == 300f && f.Box.CountItems(name) == 99,
                "Ordinary Use hold lost the native Switch repeat behavior");

            f.Bag.RemoveAll(); f.Box.RemoveAll();
            var fire = f.Fire();
            fire.m_maxFuel = 3f;
            var fuel = f.Add(f.Box, fire.m_fuelItem, 5);
            keys.Set(KeyCode.LeftShift, KeyCode.E);
            fire.Interact(f.Player, false, false);
            Check(State(fire).GetFloat(ZDOVars.s_fuel) == 3f && fuel.m_stack == 2,
                "One actual Shift+Use Fireplace click did not fill its remaining fuel");
            State(fire).Set(ZDOVars.s_fuel, 2f);
            AccessTools.DeclaredField(typeof(Fireplace), "m_lastUseTime").SetValue(fire, Time.time - 1f);
            fire.Interact(f.Player, true, false);
            Check(State(fire).GetFloat(ZDOVars.s_fuel) == 2f && fuel.m_stack == 2,
                "Shift+Use Fireplace hold replayed a completed batch");
            keys.Set(KeyCode.E);
            fire.Interact(f.Player, true, false);
            Check(State(fire).GetFloat(ZDOVars.s_fuel) == 3f && fuel.m_stack == 1,
                "Ordinary Fireplace hold stopped following native refill behavior");
        }
        finally
        {
            current.SetValue(null, originalInput);
            blockedKeys.SetValue(null, originalBlock);
            Plugin.FillAllKey.Value = oldShortcut;
        }
    }

    // Swapped only inside one synchronous fixture action; no Unity/BepInEx input
    // method or background frame is patched, and the original instance is restored.
    private sealed class FixtureInput : IInputSystem
    {
        private readonly HashSet<KeyCode> held = new();
        internal void Set(params KeyCode[] keys) { held.Clear(); foreach (var key in keys) held.Add(key); }
        public Vector3 mousePosition => Vector3.zero;
        public Vector2 mouseScrollDelta => Vector2.zero;
        public bool mousePresent => false;
        public bool anyKey => held.Count > 0;
        public bool anyKeyDown => anyKey;
        public IEnumerable<KeyCode> SupportedKeyCodes => Enum.GetValues(typeof(KeyCode)).Cast<KeyCode>();
        public bool GetKey(KeyCode key) => held.Contains(key);
        public bool GetKey(string name) => Enum.TryParse<KeyCode>(name, true, out var key) && GetKey(key);
        public bool GetKeyDown(KeyCode key) => GetKey(key);
        public bool GetKeyDown(string name) => GetKey(name);
        public bool GetKeyUp(KeyCode key) => false;
        public bool GetKeyUp(string name) => false;
        public bool GetMouseButton(int button) => false;
        public bool GetMouseButtonDown(int button) => false;
        public bool GetMouseButtonUp(int button) => false;
        public void ResetInputAxes() { }
    }
}
