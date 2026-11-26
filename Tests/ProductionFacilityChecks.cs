using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class ProductionWorkflow
{
    private static readonly MethodInfo ShieldAdd = AccessTools.DeclaredMethod(typeof(ShieldGenerator), "OnAddFuel");
    private static readonly MethodInfo FermenterAdd = AccessTools.DeclaredMethod(typeof(Fermenter), "RPC_AddItem");
    private static readonly MethodInfo ShieldSet = AccessTools.DeclaredMethod(typeof(ShieldGenerator), "RPC_SetFuel");
    private static readonly MethodInfo TurretAdd = AccessTools.DeclaredMethod(typeof(Turret), "RPC_AddAmmo");
    private static readonly FieldInfo AmmoCache = AccessTools.DeclaredField(typeof(Turret), "m_lastAmmo");
    private static Fermenter coveredFermenter;
    private static bool fixtureRoof, fixtureShelter;

    private static bool CoverForFixture(Vector3 startPos, ref float coverPercentage, ref bool underRoof)
    {
        if (!coveredFermenter || (startPos - coveredFermenter.m_roofCheckPoint.position).sqrMagnitude > 0.0001f) return true;
        coverPercentage = fixtureShelter ? 1f : 0f;
        underRoof = fixtureRoof;
        return false;
    }

    private static void WithCover(Fermenter station, Action action)
    {
        var owner = new Harmony("CFC.Tests.Facility.CoverGeometry");
        var original = AccessTools.DeclaredMethod(typeof(Cover), "GetCoverForPoint");
        var prefix = AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(CoverForFixture));
        coveredFermenter = station;
        fixtureRoof = fixtureShelter = true;
        owner.Patch(original, prefix: new HarmonyMethod(prefix));
        try { action(); }
        finally { owner.Unpatch(original, prefix); coveredFermenter = null; }
    }

    private static void FermenterCoverAndSourceOrder(Fixture f)
    {
        var station = f.Fermenter();
        var inputs = f.Inputs(station);
        var late = f.AddAt(f.Bag, inputs[0], 1, 0, 1);
        var early = f.AddAt(f.Bag, inputs[1], 1, 2, 0, cheated: true);
        var near = f.ExtraChest(station.transform.position + Vector3.right * 0.5f).GetInventory();
        var closer = f.Add(near, inputs[0], 2);
        var farther = f.Add(f.Box, inputs[0], 2);
        WithCover(station, () =>
        {
            fixtureRoof = false;
            station.Interact(f.Player, false, false);
            Check(State(station).GetInt(ZDOVars.s_content) == 0 && early.m_stack == 1 && closer.m_stack == 2,
                "Roofless automatic fermentation consumed a recipe");
            fixtureRoof = true; fixtureShelter = false;
            station.Interact(f.Player, false, false);
            Check(State(station).GetInt(ZDOVars.s_content) == 0 && late.m_stack == 1,
                "Exposed automatic fermentation ignored native cover requirements");
            fixtureShelter = true;
            station.Interact(f.Player, false, false);
            Check(State(station).GetInt(ZDOVars.s_content) == inputs[1].name.GetStableHashCode() &&
                State(station).GetBool(ZDOVars.s_cheatedQueued) && State(station).GetLong(ZDOVars.s_startTime) > 0 &&
                !f.Bag.ContainsItem(early) && f.Bag.ContainsItem(late) && closer.m_stack == 2,
                "Fermenter failed backpack grid order, one-item payment or cheated provenance");
            station.Interact(f.Player, false, false);
            Check(late.m_stack == 1 && closer.m_stack == 2, "Fermenting barrel consumed a second recipe");
            State(station).Set(ZDOVars.s_content, 0);
            station.Interact(f.Player, false, false);
            State(station).Set(ZDOVars.s_content, 0);
            station.Interact(f.Player, false, false);
            Check(!f.Bag.ContainsItem(late) && closer.m_stack == 1 && farther.m_stack == 2,
                "Fermenter did not use the nearest eligible chest after the backpack");
        });
    }

    private static void FermenterExplicitInputAndTap(Fixture f)
    {
        var station = f.Fermenter();
        var inputs = f.Inputs(station);
        var other = f.Add(f.Bag, inputs[0], 1);
        var selected = f.Add(f.Bag, inputs[1], 2, cheated: true);
        var stored = f.Add(f.Box, inputs[0], 2);
        WithCover(station, () =>
        {
            fixtureRoof = fixtureShelter = false;
            WithFillAll(() => station.UseItem(f.Player, selected));
            Check(State(station).GetInt(ZDOVars.s_content) == inputs[1].name.GetStableHashCode() &&
                selected.m_stack == 1 && other.m_stack == 1 && stored.m_stack == 2,
                "Explicit native fermentation lost its no-roof allowance or selected one-recipe limit");
            fixtureRoof = fixtureShelter = true;
            station.m_fermentationDuration = 0f;
            State(station).Set(ZDOVars.s_startTime, Math.Max(1L, ZNet.instance.GetTime().Ticks - TimeSpan.TicksPerSecond));
            Check(ProductionFacilities.FermenterReady(station), "Native ready fermentation fixture is not ready");
            station.Interact(f.Player, true, false);
            Check(State(station).GetInt(ZDOVars.s_content) != 0, "Native hold unexpectedly tapped the barrel");
            var instances = AccessTools.DeclaredField(typeof(ItemDrop), "s_instances");
            var before = new HashSet<ItemDrop>((List<ItemDrop>)instances.GetValue(null));
            WithFillAll(() => station.Interact(f.Player, false, false));
            Check(State(station).GetInt(ZDOVars.s_content) == 0 && selected.m_stack == 1 && stored.m_stack == 2,
                "Ready barrel was refilled instead of performing native tap without payment");
            station.CancelInvoke("DelayedTap");
            Call(AccessTools.DeclaredMethod(typeof(Fermenter), "DelayedTap"), station);
            var created = ((List<ItemDrop>)instances.GetValue(null)).Where(item => item && !before.Contains(item)).ToArray();
            foreach (var item in created) f.Track(item.gameObject);
            var conversion = station.m_conversion.First(value => value.m_from == inputs[1]);
            Check(created.Length == conversion.m_producedItems && created.All(item =>
                item.m_itemData.m_shared.m_name == conversion.m_to.m_itemData.m_shared.m_name),
                "Native tap did not create the configured completed recipe output");
        });
    }

    private static void ShieldDefaultAndFractionalCapacity(Fixture f)
    {
        var station = f.Shield();
        station.m_maxFuel = 10; station.m_defaultFuel = 3;
        var stored = f.Add(f.Box, station.m_fuelItems.First(), 8);
        Check(ProductionFacilities.ShieldFuel(station) == 3f && ProductionPlanner.Capacity(station, true) == 7,
            "Missing Shield fuel key did not honor native default fuel");
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 4f && stored.m_stack == 7,
            "Shield default fuel was overwritten instead of incremented");
        State(station).Set(ZDOVars.s_fuel, 8.25f);
        Check(ProductionPlanner.Capacity(station, true) == 1, "Shield fractional capacity did not follow max minus one guard");
        WithFillAll(() => station.m_addFuelSwitch.Interact(f.Player, false, false));
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 9.25f && stored.m_stack == 6 && ProductionPlanner.Capacity(station, true) == 0,
            "Shield last fractional gap was overfilled or charged more than once");
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        Check(stored.m_stack == 6, "Fractionally full Shield consumed another fuel item");
        State(station).Set(ZDOVars.s_fuel, 9f);
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 10f && stored.m_stack == 5,
            "Exact final Shield fuel slot was not filled");
    }

    private static void ShieldSourceOrderAndSelection(Fixture f)
    {
        var station = f.Shield();
        station.m_maxFuel = 20;
        State(station).Set(ZDOVars.s_fuel, 0f);
        var inputs = station.m_fuelItems.Where(value => value).Distinct().Take(2).ToArray();
        Check(inputs.Length == 2, "Shield fixture needs two native fuel types");
        var later = f.AddAt(f.Bag, inputs[0], 1, 0, 1);
        var earlier = f.AddAt(f.Bag, inputs[1], 1, 2, 0);
        var near = f.ExtraChest(station.transform.position + Vector3.right * 0.5f).GetInventory();
        var closeFirst = f.Add(near, inputs[0], 1);
        var closeSecond = f.Add(near, inputs[1], 2);
        var farFirst = f.Add(f.Box, inputs[0], 2);
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        Check(!f.Bag.ContainsItem(earlier) && later.m_stack == 1, "Shield ignored backpack grid order");
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        Check(!f.Bag.ContainsItem(later) && !near.ContainsItem(closeFirst) && farFirst.m_stack == 1 && closeSecond.m_stack == 2 &&
            State(station).GetFloat(ZDOVars.s_fuel) == 4f,
            "Shield did not retain fuel-list then facility-distance order or one-unit values");
        var untouched = f.AddAt(f.Bag, inputs[0], 2, 0, 0);
        var selected = f.AddAt(f.Bag, inputs[1], 2, 1, 0);
        WithFillAll(() => station.m_addFuelSwitch.UseItem(f.Player, selected));
        Check(!f.Bag.ContainsItem(selected) && untouched.m_stack == 2 && farFirst.m_stack == 1 && closeSecond.m_stack == 2 &&
            State(station).GetFloat(ZDOVars.s_fuel) == 6f, "Selected Shield bulk fuel escaped its exact stack");
    }

    private static void TurretSourceOrderAndTypeLock(Fixture f)
    {
        var station = f.Turret();
        var inputs = f.Inputs(station);
        var later = f.AddAt(f.Bag, inputs[0], 2, 0, 1);
        var earlier = f.AddAt(f.Bag, inputs[1], 1, 2, 0);
        var near = f.ExtraChest(station.transform.position + Vector3.right * 0.5f).GetInventory();
        var close = f.Add(near, inputs[1], 2);
        var far = f.Add(f.Box, inputs[1], 3);
        station.m_maxAmmo = 4;
        WithFillAll(() => station.Interact(f.Player, false, false));
        Check(station.GetAmmo() == 4 && station.GetAmmoType() == inputs[1].name && !f.Bag.ContainsItem(earlier) &&
            later.m_stack == 2 && !near.ContainsItem(close) && far.m_stack == 2,
            "Turret bulk failed to lock first backpack ammo type across nearest chest sources");
        station.UseItem(f.Player, later);
        Check(later.m_stack == 2 && far.m_stack == 2, "Turret accepted mismatched explicit ammo or charged a full magazine");
        f.Bag.RemoveAll(); near.RemoveAll(); f.Box.RemoveAll();
        State(station).Set(ZDOVars.s_ammo, 0); State(station).Set(ZDOVars.s_ammoType, "");
        var closeLaterType = f.Add(near, inputs[1], 2);
        var farFirstType = f.Add(f.Box, inputs[0], 2);
        station.Interact(f.Player, false, false);
        Check(station.GetAmmoType() == inputs[0].name && farFirstType.m_stack == 1 && closeLaterType.m_stack == 2,
            "Empty chest-only turret lost configured ammo-list priority to chest distance");
        State(station).Set(ZDOVars.s_ammo, 0); State(station).Set(ZDOVars.s_ammoType, "");
        var untouched = f.AddAt(f.Bag, inputs[0], 2, 0, 0);
        var selected = f.AddAt(f.Bag, inputs[1], 2, 1, 0);
        WithFillAll(() => station.UseItem(f.Player, selected));
        Check(station.GetAmmo() == 2 && station.GetAmmoType() == inputs[1].name && !f.Bag.ContainsItem(selected) && untouched.m_stack == 2,
            "Explicit turret bulk did not retain the chosen stack and ammo type");
        f.Bag.RemoveAll();
        State(station).Set(ZDOVars.s_ammo, 0); State(station).Set(ZDOVars.s_ammoType, "");
        var wrongCategory = f.AddAt(f.Bag, inputs[0], 1, 0, 0);
        var wrongAmmoType = f.AddAt(f.Bag, inputs[0], 1, 1, 0);
        var actualAmmo = f.AddAt(f.Bag, inputs[1], 1, 2, 0);
        var cloneShared = AccessTools.DeclaredMethod(typeof(object), "MemberwiseClone");
        wrongCategory.m_shared = (ItemDrop.ItemData.SharedData)cloneShared.Invoke(wrongCategory.m_shared, null);
        wrongAmmoType.m_shared = (ItemDrop.ItemData.SharedData)cloneShared.Invoke(wrongAmmoType.m_shared, null);
        wrongCategory.m_shared.m_itemType = ItemDrop.ItemData.ItemType.Material;
        wrongAmmoType.m_shared.m_ammoType = "CFC.Tests.incompatible-ammo";
        station.Interact(f.Player, false, false);
        Check(!f.Bag.ContainsItem(actualAmmo) && f.Bag.ContainsItem(wrongCategory) && f.Bag.ContainsItem(wrongAmmoType) &&
            station.GetAmmoType() == inputs[1].name, "Automatic turret input used prefab metadata instead of the actual stack category/ammo type");
        State(station).Set(ZDOVars.s_ammo, 0); State(station).Set(ZDOVars.s_ammoType, "");
        station.UseItem(f.Player, wrongCategory);
        Check(!f.Bag.ContainsItem(wrongCategory) && wrongAmmoType.m_stack == 1 && station.GetAmmoType() == inputs[0].name,
            "Explicit native allowed-prefab input was incorrectly subjected to automatic ammo category filtering");
        f.Bag.RemoveAll();
        State(station).Set(ZDOVars.s_ammo, 0); State(station).Set(ZDOVars.s_ammoType, "");
        var validConverted = f.AddAt(f.Bag, inputs[0], 1, 0, 0);
        var originalDescriptor = inputs[0].m_itemData.m_shared;
        try
        {
            inputs[0].m_itemData.m_shared = (ItemDrop.ItemData.SharedData)cloneShared.Invoke(originalDescriptor, null);
            inputs[0].m_itemData.m_shared.m_itemType = ItemDrop.ItemData.ItemType.Material;
            inputs[0].m_itemData.m_shared.m_ammoType = "CFC.Tests.incompatible-prefab-default";
            station.Interact(f.Player, false, false);
            Check(!f.Bag.ContainsItem(validConverted) && station.GetAmmoType() == inputs[0].name,
                "Valid live ammunition was rejected because its prefab default descriptor differed");
        }
        finally { inputs[0].m_itemData.m_shared = originalDescriptor; }
    }

    private static void TurretNativeModes(Fixture f)
    {
        var station = f.Turret();
        var inputs = f.Inputs(station);
        var stored = f.Add(f.Box, inputs[0], 4);
        station.m_maxAmmo = 0;
        station.Interact(f.Player, false, false);
        Check(station.HasAmmo() && station.GetAmmo() == 0 && stored.m_stack == 4, "No-ammo turret mode consumed resources");
        station.m_maxAmmo = 4;
        station.m_defaultAmmo = inputs[0];
        var other = f.Add(f.Bag, inputs[1], 2);
        WithFillAll(() => station.Interact(f.Player, false, false));
        Check(station.GetAmmo() == 1 && station.GetAmmoType() == inputs[0].name && other.m_stack == 1 && stored.m_stack == 4 &&
            State(station).GetString(ZDOVars.s_ammoType) == inputs[1].name,
            "Default-ammo turret did not preserve native grid-first single acceptance before effective-type mismatch");
        State(station).Set(ZDOVars.s_ammo, 0);
        WithFillAll(() => station.UseItem(f.Player, other));
        Check(station.GetAmmo() == 1 && State(station).GetString(ZDOVars.s_ammoType) == inputs[1].name && !f.Bag.ContainsItem(other) && stored.m_stack == 4,
            "Explicit empty default-ammo turret did not preserve native single-accept then type-mismatch behavior");
        station.m_defaultAmmo = null;
        var trophy = station.m_configTargets.FirstOrDefault(value => value.m_item).m_item;
        Check(trophy, "Native turret has no trophy targeting fixture");
        var offering = f.Add(f.Bag, trophy, 1);
        var targets = (List<ItemDrop>)AccessTools.DeclaredField(typeof(Turret), "m_targetItems").GetValue(station);
        Check(targets.Count == 0, "Turret target fixture began configured");
        WithFillAll(() => station.UseItem(f.Player, offering));
        Check(targets.Contains(trophy) && f.Bag.ContainsItem(offering) && station.GetAmmo() == 1,
            "Trophy target selection became an ammunition payment");
        station.UseItem(f.Player, offering);
        Check(!targets.Contains(trophy) && offering.m_stack == 1 && station.GetAmmo() == 1,
            "Native trophy target toggle was not preserved");
    }

    private static Component faultFacility;
    private static string facilityFault;
    private static bool facilitySawPayment;
    private static Func<bool> facilityPaid;
    private static bool FacilityReceiverPrefix(Component __instance)
    {
        if (__instance != faultFacility) return true;
        facilitySawPayment |= facilityPaid();
        if (facilityFault == "veto" || facilityFault == "before")
        {
            State(__instance).Set("CFC.Tests.failed-facility", 123);
            if (__instance is Turret turret)
            {
                AmmoCache.SetValue(turret, null);
                foreach (var value in turret.m_allowedAmmo) value.m_visual.SetActive(!value.m_visual.activeSelf);
            }
            if (facilityFault == "before") throw new InvalidOperationException("Injected pre-commit facility receiver fault");
            return false;
        }
        return true;
    }
    private static void FacilityReceiverPostfix(Component __instance)
    {
        if (__instance == faultFacility && facilityFault == "after")
            throw new InvalidOperationException("Injected post-commit facility receiver fault");
    }

    private static void FacilityReceiverFailuresAndExternalPatches(Fixture f)
    {
        foreach (Component station in new Component[] { f.Fermenter(), f.Shield(), f.Turret() })
        {
            f.Bag.RemoveAll(); f.Box.RemoveAll();
            if (station is ShieldGenerator) State(station).Set(ZDOVars.s_fuel, 0f);
            var input = ProductionPlanner.Inputs(station, station is ShieldGenerator).First();
            var stored = f.Add(f.Box, input, 3);
            if (station is Turret cached) AmmoCache.SetValue(cached, input.m_itemData);
            var receiver = station is Fermenter ? FermenterAdd : station is ShieldGenerator ? ShieldSet : TurretAdd;
            var action = station is Fermenter ? AccessTools.DeclaredMethod(typeof(Fermenter), "AddItem") :
                station is ShieldGenerator ? ShieldAdd : AccessTools.DeclaredMethod(typeof(Turret), "UseItem");
            var owner = new Harmony("CFC.Tests.Facility.External");
            InstallExternal(owner, new[] { action, receiver });
            var prefix = AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(FacilityReceiverPrefix));
            var postfix = AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(FacilityReceiverPostfix));
            faultFacility = station; facilityPaid = () => f.Box.CountItems(input.m_itemData.m_shared.m_name) == 2;
            owner.Patch(receiver, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
            try
            {
                Check(ProductionExecution.Available(station, true), "Unknown facility hooks caused a broad compatibility rejection");
                var before = new ZPackage(); State(station).Serialize(before);
                var visuals = station is Turret t ? t.m_allowedAmmo.Select(value => value.m_visual.activeSelf).ToArray() : null;
                foreach (var mode in new[] { "veto", "before" })
                {
                    facilityFault = mode; facilitySawPayment = false;
                    FacilityInsert(f, station);
                    var after = new ZPackage(); State(station).Serialize(after);
                    Check(facilitySawPayment && f.Box.CountItems(input.m_itemData.m_shared.m_name) == 3 &&
                        before.GetArray().SequenceEqual(after.GetArray()), "Rejected facility RPC failed atomic source and ZDO rollback: " + station.GetType().Name);
                    if (station is Turret turret)
                        Check(ReferenceEquals(AmmoCache.GetValue(turret), input.m_itemData) &&
                            turret.m_allowedAmmo.Select(value => value.m_visual.activeSelf).SequenceEqual(visuals),
                            "Rejected turret RPC did not restore native runtime cache and bolt visuals");
                }
                facilityFault = "after"; facilitySawPayment = false;
                FacilityInsert(f, station);
                Check(facilitySawPayment && f.Box.CountItems(input.m_itemData.m_shared.m_name) == 2 && FacilityAmount(station) == 1,
                    "Accepted facility output followed by exception refunded payment or lost output");
                Check(ExternalPrefixes.Contains(MethodKey(action)) && ExternalPostfixes.Contains(MethodKey(action)) &&
                    ExternalFinalizers.Contains(MethodKey(receiver)), "Native additional facility hooks were skipped");
            }
            finally
            {
                owner.Unpatch(receiver, prefix); owner.Unpatch(receiver, postfix);
                RemoveExternal(owner, new[] { action, receiver });
                faultFacility = null; facilityPaid = null; facilityFault = null;
            }
        }
    }

    private static int FacilityAmount(Component station) => station switch
    {
        Fermenter fermenter => State(fermenter).GetInt(ZDOVars.s_content) == 0 ? 0 : 1,
        ShieldGenerator shield => (int)ProductionFacilities.ShieldFuel(shield),
        Turret turret => turret.GetAmmo(),
        _ => -1
    };
    private static void FacilityInsert(Fixture f, Component station)
    {
        if (station is Fermenter fermenter) WithCover(fermenter, () => fermenter.Interact(f.Player, false, false));
        else if (station is ShieldGenerator shield) shield.m_addFuelSwitch.Interact(f.Player, false, false);
        else ((Turret)station).Interact(f.Player, false, false);
    }

    private static void FacilityShiftUseAndRepeat(Fixture f)
    {
        var current = AccessTools.DeclaredField(typeof(UnityInput), "_current");
        var originalInput = UnityInput.Current;
        var shortcut = Plugin.FillAllKey.Value;
        var input = new FixtureInput();
        try
        {
            current.SetValue(null, input);
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
            foreach (Component station in new Component[] { f.Fermenter(), f.Shield(), f.Turret() })
            {
                f.Bag.RemoveAll(); f.Box.RemoveAll();
                if (station is ShieldGenerator shield) { shield.m_maxFuel = 3; State(shield).Set(ZDOVars.s_fuel, 0f); }
                if (station is Turret turret) turret.m_maxAmmo = 3;
                var item = ProductionPlanner.Inputs(station, station is ShieldGenerator).First();
                f.Add(f.Box, item, 5);
                input.Set(KeyCode.LeftShift, KeyCode.E, KeyCode.W);
                FacilityInsert(f, station);
                int expected = station is Fermenter ? 1 : 3;
                Check(FacilityAmount(station) == expected && f.Box.CountItems(item.m_itemData.m_shared.m_name) == 5 - expected,
                    "One genuine Shift+Use click did not fill the new facility capacity");
                if (station is Fermenter barrel)
                {
                    State(barrel).Set(ZDOVars.s_content, 0);
                    WithCover(barrel, () => barrel.Interact(f.Player, true, false));
                    Check(FacilityAmount(barrel) == 0, "Fermenter hold unexpectedly started another recipe");
                    input.Set(KeyCode.E);
                    FacilityInsert(f, barrel);
                    Check(FacilityAmount(barrel) == 1 && f.Box.CountItems(item.m_itemData.m_shared.m_name) == 3,
                        "Ordinary Fermenter Use did not consume exactly one recipe");
                    continue;
                }
                if (station is ShieldGenerator shield2)
                {
                    State(shield2).Set(ZDOVars.s_fuel, 1f);
                    shield2.m_addFuelSwitch.m_holdRepeatInterval = 0.1f;
                    AccessTools.DeclaredField(typeof(Switch), "m_lastUseTime").SetValue(shield2.m_addFuelSwitch, Time.time - 1f);
                    shield2.m_addFuelSwitch.Interact(f.Player, true, false);
                }
                else
                {
                    var turret2 = (Turret)station;
                    State(turret2).Set(ZDOVars.s_ammo, 1);
                    turret2.m_holdRepeatInterval = 0.1f;
                    AccessTools.DeclaredField(typeof(Turret), "m_lastUseTime").SetValue(turret2, Time.time - 1f);
                    turret2.Interact(f.Player, true, false);
                }
                Check(FacilityAmount(station) == 1 && f.Box.CountItems(item.m_itemData.m_shared.m_name) == 2,
                    "Shift+Use repeat replayed an already completed facility batch");
                input.Set(KeyCode.E);
                if (station is ShieldGenerator shield3) shield3.m_addFuelSwitch.Interact(f.Player, true, false);
                else ((Turret)station).Interact(f.Player, true, false);
                Check(FacilityAmount(station) == 2 && f.Box.CountItems(item.m_itemData.m_shared.m_name) == 1,
                    "Ordinary Use repeat stopped being one native insertion");
            }
        }
        finally { current.SetValue(null, originalInput); Plugin.FillAllKey.Value = shortcut; }
    }

    private sealed partial class Fixture
    {
        internal void Track(GameObject value) => spawned.Add(value);
        internal Fermenter Fermenter()
        {
            var station = Station<Fermenter>("fermenter", value => value.m_conversion.Count(row => row?.m_from && row.m_to) >= 2);
            station.CancelInvoke();
            State(station).Set(ZDOVars.s_content, 0);
            return station;
        }
        internal ShieldGenerator Shield() => Station<ShieldGenerator>("piece_shieldgenerator", value =>
            value.m_addFuelSwitch && value.m_fuelItems.Count(item => item) >= 2);
        internal Turret Turret()
        {
            var station = Station<Turret>("piece_turret", value => value.m_allowedAmmo.Count(item => item.m_ammo) >= 2);
            station.m_defaultAmmo = null;
            station.m_maxAmmo = 4;
            State(station).Set(ZDOVars.s_ammo, 0); State(station).Set(ZDOVars.s_ammoType, "");
            return station;
        }
    }
}
