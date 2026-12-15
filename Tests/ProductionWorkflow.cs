using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// This suite deliberately requires a running, disposable server world. It uses
// real prefab Awake/RPC registration, native inventories and patched entrypoints;
// it does not simulate a remote peer or assert remote-network test coverage.
internal static partial class ProductionWorkflow
{
    private static readonly MethodInfo AddOre = AccessTools.DeclaredMethod(typeof(Smelter), "OnAddOre");
    private static readonly MethodInfo AddFuel = AccessTools.DeclaredMethod(typeof(Smelter), "OnAddFuel");
    private static readonly MethodInfo Cook = AccessTools.DeclaredMethod(typeof(CookingStation), "OnInteract");
    private static readonly MethodInfo UseFood = AccessTools.DeclaredMethod(typeof(CookingStation), "OnUseItem");
    private static readonly MethodInfo CookingFuel = AccessTools.DeclaredMethod(typeof(CookingStation), "OnAddFuelSwitch");
    private static readonly MethodInfo GetSkill = AccessTools.DeclaredMethod(typeof(Skills), "GetSkill");
    private const string PlanKey = "sighsorry.FineDining.CookingStation.plans";

    internal static IEnumerator Run(Action<string> log)
    {
        float deadline = Time.realtimeSinceStartup + 120f;
        while (!WorldReady() && Time.realtimeSinceStartup < deadline)
            yield return new WaitForSecondsRealtime(0.5f);
        if (!WorldReady())
        {
            log("CFC_PRODUCTION_WORKFLOW_FAIL world scene not ready");
            yield break;
        }

        Fixture fixture = null;
        try
        {
            fixture = new Fixture(log);
            fixture.Initialize();
            fixture.Case("SmelterOrderAndLastSlot", () => SmelterOrderAndLastSlot(fixture));
            fixture.Case("ExplicitOreSelection", () => ExplicitOreSelection(fixture));
            fixture.Case("SmelterFuelAndCap", () => SmelterFuelAndCap(fixture));
            fixture.Case("CookingFireOrderAndLastSlot", () => CookingFireOrderAndLastSlot(fixture));
            fixture.Case("ExplicitFoodSelection", () => ExplicitFoodSelection(fixture));
            fixture.Case("CookingGridOrder", () => CookingGridOrder(fixture));
            fixture.Case("NativeReloadPreservesChoice", () => NativeReloadPreservesChoice(fixture));
            fixture.Case("CookingFuelAndCap", () => CookingFuelAndCap(fixture));
            fixture.Case("SmelterRollback", () => SmelterRollback(fixture));
            fixture.Case("CookingRollbackAndMetadata", () => CookingRollbackAndMetadata(fixture));
            fixture.Case("BulkSmelterOrder", () => WithFillAll(() => BulkSmelterOrder(fixture)));
            fixture.Case("BulkSelectedStack", () => WithFillAll(() => BulkSelectedStack(fixture)));
            fixture.Case("BulkCookingOrder", () => WithFillAll(() => BulkCookingOrder(fixture)));
            StationPreferenceCases(fixture);
            CollectionCases(fixture);
            fixture.Case("BulkFuelCaps", () => WithFillAll(() => BulkFuelCaps(fixture)));
            fixture.Case("FireplaceFractionalFuelAndCap", () => FireplaceFractionalFuelAndCap(fixture));
            fixture.Case("FireplaceSourceOrderAndSelection", () => FireplaceSourceOrderAndSelection(fixture));
            fixture.Case("FireplaceReceiverFailures", () => FireplaceReceiverFailures(fixture));
            fixture.Case("FireplaceNativeModes", () => FireplaceNativeModes(fixture));
            fixture.Case("FireplaceExternalPatches", () => FireplaceExternalPatches(fixture));
            fixture.Case("FillShortcutAndOneClickInput", () => FillShortcutAndOneClickInput(fixture));
            fixture.Case("FermenterCoverAndSourceOrder", () => FermenterCoverAndSourceOrder(fixture));
            fixture.Case("FermenterExplicitInputAndTap", () => FermenterExplicitInputAndTap(fixture));
            fixture.Case("ShieldDefaultAndFractionalCapacity", () => ShieldDefaultAndFractionalCapacity(fixture));
            fixture.Case("ShieldSourceOrderAndSelection", () => ShieldSourceOrderAndSelection(fixture));
            fixture.Case("TurretSourceOrderAndTypeLock", () => TurretSourceOrderAndTypeLock(fixture));
            fixture.Case("TurretNativeModes", () => TurretNativeModes(fixture));
            fixture.Case("FacilityReceiverFailuresAndExternalPatches", () => FacilityReceiverFailuresAndExternalPatches(fixture));
            fixture.Case("FacilityShiftUseAndRepeat", () => FacilityShiftUseAndRepeat(fixture));
            fixture.Case("ExternalProductionPatchesRemainComposable", () => ExternalProductionPatchesRemainComposable(fixture));
            fixture.Case("ReceiverVetoRefundsPaidSource", () => ReceiverVetoRefundsPaidSource(fixture));
            fixture.Case("MissingOwnProductionHooksUseNativeInventory", () => MissingOwnProductionHooksUseNativeInventory(fixture));
            fixture.Case("LaterPaymentRewriteIsDetected", () => LaterPaymentRewriteIsDetected(fixture));
            if (fixture.FineDining)
            {
                fixture.Case("FineDiningPartialPatchFallback", () => FineDiningPartialPatchFallback(fixture));
                fixture.Case("FineDiningAdditionalPatchesRemainComposable", () => FineDiningAdditionalPatchesRemainComposable(fixture));
            }
            log($"CFC_PRODUCTION_WORKFLOW_PASS {fixture.Passed} native world groups; FineDining={fixture.FineDining}");
        }
        catch (Exception error)
        {
            log($"CFC_PRODUCTION_WORKFLOW_FAIL after {fixture?.Passed ?? 0}: {error}");
        }
        finally { fixture?.Dispose(); }
    }

    private static bool WorldReady() => Game.instance && ZNetScene.instance && ObjectDB.instance &&
        ZoneSystem.instance && EnvMan.instance && ZNet.instance && ZNet.instance.IsServer() &&
        Game.instance.GetPlayerProfile() != null && Game.instance.m_playerPrefab &&
        ZNetScene.instance.GetPrefab("piece_chest_wood");

    private static void SmelterOrderAndLastSlot(Fixture f)
    {
        var station = f.Smelter();
        station.m_maxOre = 2;
        var inputs = f.Inputs(station);
        var hand = f.Add(f.Bag, inputs[1], 1);
        var stored = f.Add(f.Box, inputs[0], 2, cheated: true);
        f.ExpectInputs(station, inputs[1], inputs[0]);
        Call(AddOre, station, null, f.Player, null);
        var state = State(station);
        Check(state.GetInt(ZDOVars.s_queued) == 1 && state.GetString("item0") == inputs[1].name,
            "Automatic ore did not follow the displayed backpack-first choice");
        Check(!f.Bag.ContainsItem(hand) && stored.m_stack == 2, "First ore payment used the wrong source");
        f.ExpectInputs(station, inputs[0]);
        Call(AddOre, station, null, f.Player, null);
        Check(state.GetInt(ZDOVars.s_queued) == 2 && state.GetString("item1") == inputs[0].name &&
              state.GetBool(ZDOVars.s_cheatedQueued) && stored.m_stack == 1,
            "Last ore slot lost the chest payment, prefab or cheated flag");
        Call(AddOre, station, null, f.Player, null);
        Check(state.GetInt(ZDOVars.s_queued) == 2 && f.Box.ContainsItem(stored) && stored.m_stack == 1,
            "A full ore queue consumed another resource");
    }

    private static void ExplicitOreSelection(Fixture f)
    {
        var station = f.Smelter();
        station.m_maxOre = 1;
        var inputs = f.Inputs(station);
        var earlier = f.Add(f.Bag, inputs[0], 1);
        var selected = f.Add(f.Bag, inputs[1], 1, cheated: true);
        var stored = f.Add(f.Box, inputs[0], 1);
        Call(AddOre, station, null, f.Player, selected);
        Check(State(station).GetString("item0") == inputs[1].name && State(station).GetBool(ZDOVars.s_cheatedQueued) &&
              !f.Bag.ContainsItem(selected) && f.Bag.ContainsItem(earlier) && stored.m_stack == 1,
            "Explicit ore choice was replaced or charged twice");
        Call(AddOre, station, null, f.Player, earlier);
        Check(f.Bag.ContainsItem(earlier) && stored.m_stack == 1, "Full explicit ore input consumed a resource");
    }

    private static void SmelterFuelAndCap(Fixture f)
    {
        var station = f.Smelter();
        station.m_maxFuel = 2;
        var fuel = station.m_fuelItem;
        Check(fuel, "Smelter prefab has no fuel");
        var hand = f.Add(f.Bag, fuel, 1);
        var stored = f.Add(f.Box, fuel, 2);
        Check(API.CountStationFuel(station) == 3, "Fuel display omitted a source");
        Call(AddFuel, station, null, f.Player, null);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 1f && !f.Bag.ContainsItem(hand) && stored.m_stack == 2,
            "First fuel did not prefer the backpack");
        Call(AddFuel, station, null, f.Player, null);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 2f && stored.m_stack == 1 && API.CountStationFuel(station) == 1,
            "Chest fuel or fuel count incorrect");
        Call(AddFuel, station, null, f.Player, null);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 2f && stored.m_stack == 1,
            "Full fuel reservoir consumed another resource");
    }

    private static void CookingFireOrderAndLastSlot(Fixture f)
    {
        var station = f.Cooking();
        var inputs = f.Inputs(station);
        var hand = f.Add(f.Bag, inputs[1], 1);
        var stored = f.Add(f.Box, inputs[0], 2, cheated: true);
        f.ExpectInputs(station, inputs[1], inputs[0]);
        station.m_requireFire = true;
        Check(!ProductionPlanner.FireLit(station), "The isolated fixture unexpectedly has a lit fire");
        Call(Cook, station, f.Player);
        Check(f.Bag.ContainsItem(hand) && stored.m_stack == 2 && Filled(station) == 0,
            "Unlit cooking station consumed an input");
        station.m_requireFire = false; // Isolate insertion from fireplace physics.
        var skill = f.ResetCookingSkill();
        Call(Cook, station, f.Player);
        Check(State(station).GetString("slot0") == inputs[1].name && !f.Bag.ContainsItem(hand) && stored.m_stack == 2,
            "Cooking did not use the displayed backpack-first choice");
        f.CheckOneCookingExperience(skill);
        f.CheckPlan(station, 0, inputs[1]);
        // Fill all but the final native slot so the next real call exercises the boundary.
        for (int i = 1; i < station.m_slots.Length - 1; ++i) SetRawSlot(station, i, inputs[1]);
        Check(ProductionPlanner.Capacity(station, false) == 1, "Cooking boundary fixture has more than one free slot");
        Call(Cook, station, f.Player);
        int last = station.m_slots.Length - 1;
        Check(State(station).GetString("slot" + last) == inputs[0].name && stored.m_stack == 1 &&
              State(station).GetBool(ZDOVars.s_cheatedQueued + last) &&
              State(station).GetLong(ZDOVars.s_playerID + last) == ZNet.GetUID(),
            "Cooking chest input lost its slot, cheated provenance or RPC sender");
        f.CheckPlan(station, last, inputs[0]);
        float previousXp = skill.m_accumulator;
        float previousLevel = skill.m_level;
        Call(Cook, station, f.Player);
        Check(Filled(station) == station.m_slots.Length && stored.m_stack == 1 &&
              skill.m_accumulator == previousXp && skill.m_level == previousLevel,
            "Full cooking station consumed an input or awarded duplicate experience");
    }

    private static void ExplicitFoodSelection(Fixture f)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var inputs = f.Inputs(station);
        var earlier = f.Add(f.Bag, inputs[0], 1);
        var selected = f.Add(f.Bag, inputs[1], 1, cheated: true);
        var stored = f.Add(f.Box, inputs[0], 1);
        Call(UseFood, station, f.Player, selected);
        Check(State(station).GetString("slot0") == inputs[1].name && !f.Bag.ContainsItem(selected) &&
              f.Bag.ContainsItem(earlier) && stored.m_stack == 1 && State(station).GetBool(ZDOVars.s_cheatedQueued),
            "Explicit cooking item was replaced or charged from the wrong source");
        f.CheckPlan(station, 0, inputs[1]);
    }

    private static void CookingFuelAndCap(Fixture f)
    {
        var station = f.Cooking(fuel: true);
        station.m_maxFuel = 1;
        var stored = f.Add(f.Box, station.m_fuelItem, 2);
        Check(API.CountStationFuel(station) == 2, "Cooking fuel display omitted the chest");
        Call(CookingFuel, station, null, f.Player, null);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 1f && stored.m_stack == 1,
            "Native cooking fuel entrypoint did not consume the chest input");
        Call(CookingFuel, station, null, f.Player, null);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 1f && stored.m_stack == 1,
            "Full cooking fuel reservoir consumed another resource");
    }

    private static void CookingGridOrder(Fixture f)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var inputs = f.Inputs(station);
        var lower = f.Add(f.Bag, inputs[0], 1);
        var upper = f.Add(f.Bag, inputs[1], 1);
        lower.m_gridPos = new Vector2i(0, 1);
        upper.m_gridPos = new Vector2i(7, 0);
        f.ExpectInputs(station, inputs[1], inputs[0]);
        Call(Cook, station, f.Player);
        Check(State(station).GetString("slot0") == inputs[1].name && !f.Bag.ContainsItem(upper) && f.Bag.ContainsItem(lower),
            "Native automatic cooking did not use the upper-row stack ahead of conversion order");
        Call(Cook, station, f.Player);
        Check(State(station).GetString("slot1") == inputs[0].name && !f.Bag.ContainsItem(lower),
            "Native automatic cooking did not proceed to the next grid-ordered input");
        f.CheckPlan(station, 0, inputs[1]);
        f.CheckPlan(station, 1, inputs[0]);
    }

    private static void NativeReloadPreservesChoice(Fixture f)
    {
        var station = f.Smelter();
        var input = f.Inputs(station)[0];
        var original = f.Add(f.Box, input, 2, cheated: true);
        original.m_customData["z"] = "last";
        original.m_customData["a"] = "first";
        var selected = ProductionExecution.CaptureChoice(ProductionPlanner.Plan(f.Player, new[] { input }, new[] { f.Chest }, 1));
        var saved = new ZPackage();
        f.Box.Save(saved);
        f.Box.Load(new ZPackage(saved.GetArray()));
        var restored = f.Box.GetAllItems().Single();
        Check(!ReferenceEquals(original, restored) && ProductionExecution.SameChoice(selected,
            ProductionPlanner.Plan(f.Player, new[] { input }, new[] { f.Chest }, 1)),
            "Native Inventory.Load recreated the same selected source/slot but invalidated its value proof");
        Call(AddOre, station, null, f.Player, null);
        Check(restored.m_stack == 1 && State(station).GetString("item0") == input.name &&
            State(station).GetBool(ZDOVars.s_cheatedQueued),
            "Reloaded selected stack failed actual native payment or lost its cheated provenance");
    }

    private static void SmelterRollback(Fixture f)
    {
        var station = f.Smelter();
        var input = f.Inputs(station)[0];
        var stored = f.Add(f.Box, input, 2, cheated: true);
        var state = State(station);
        state.Set("CFC_test_existing", 17);
        bool interrupted = false;
        Action interrupt = () =>
        {
            if (interrupted) return;
            interrupted = true;
            state.Set("CFC_test_existing", 99);
            state.Set("CFC_test_added", "must disappear");
            state.Set(ZDOVars.s_fuel, 37f);
            throw new InvalidOperationException("CFC_PRODUCTION_EXPECTED payment callback interruption");
        };
        f.Box.m_onChanged += interrupt;
        try { Call(AddOre, station, null, f.Player, null); }
        finally { f.Box.m_onChanged -= interrupt; }
        Check(interrupted && f.Box.ContainsItem(stored) && stored.m_stack == 2 && stored.m_cheated &&
              state.GetInt(ZDOVars.s_queued) == 0 && state.GetString("item0") == "" &&
              state.GetInt("CFC_test_existing") == 17 && state.GetString("CFC_test_added") == "" &&
              state.GetFloat(ZDOVars.s_fuel) == 0f,
            "Interrupted payment did not restore the same stack and complete station payload");
        Call(AddOre, station, null, f.Player, null);
        Check(stored.m_stack == 1 && state.GetInt(ZDOVars.s_queued) == 1 && state.GetString("item0") == input.name,
            "Rollback left payment or ownership locked for the next interaction");
    }

    private static void CookingRollbackAndMetadata(Fixture f)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var input = f.Inputs(station)[0];
        var stored = f.Add(f.Box, input, 3, cheated: true);
        var skill = f.ResetCookingSkill();
        Call(Cook, station, f.Player);
        Check(stored.m_stack == 2 && State(station).GetString("slot0") == input.name,
            "Pre-existing native cooking slot was not inserted");
        f.CheckOneCookingExperience(skill);
        f.CheckPlan(station, 0, input);
        var state = State(station);
        var plan = state.GetByteArray(PlanKey)?.ToArray();
        float previousXp = skill.m_accumulator;
        float previousLevel = skill.m_level;
        bool interrupted = false;
        Action interrupt = () =>
        {
            if (interrupted) return;
            interrupted = true;
            state.Set("slot0", "CFC_invalid_slot");
            state.Set(PlanKey, new byte[] { 255, 0, 255 });
            throw new InvalidOperationException("CFC_PRODUCTION_EXPECTED cooking payment interruption");
        };
        f.Box.m_onChanged += interrupt;
        try { Call(Cook, station, f.Player); }
        finally { f.Box.m_onChanged -= interrupt; }
        Check(interrupted && f.Box.ContainsItem(stored) && stored.m_stack == 2 && stored.m_cheated &&
              state.GetString("slot0") == input.name && state.GetString("slot1") == "" &&
              SameBytes(plan, state.GetByteArray(PlanKey)) && skill.m_accumulator == previousXp && skill.m_level == previousLevel,
            "Cooking rollback lost a previous slot/plan or granted experience for a rejected input");
        f.CheckPlan(station, 0, input);
        Call(Cook, station, f.Player);
        Check(stored.m_stack == 1 && state.GetString("slot1") == input.name,
            "Cooking did not recover after the interrupted payment");
        f.CheckPlan(station, 1, input);
    }

    private static void FineDiningPartialPatchFallback(Fixture f)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var input = f.Inputs(station)[0];
        var hand = f.Add(f.Bag, input, 1);
        var stored = f.Add(f.Box, input, 2);
        var receiver = AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_AddItem");
        var patch = Harmony.GetPatchInfo(receiver).Prefixes.Single(p =>
            p.PatchMethod.DeclaringType?.FullName == "FineDining.CookingStationSlotPlanPatch" &&
            p.PatchMethod.Name == "Prefix");
        var owner = new Harmony(patch.owner);
        var restore = new HarmonyMethod(patch.PatchMethod)
        {
            priority = patch.priority, before = patch.before, after = patch.after
        };
        // Remove only this optional integration hook, keeping all normal game
        // methods and the other plugin's unrelated Harmony patches intact.
        owner.Unpatch(receiver, patch.PatchMethod);
        try
        {
            Check(!ProductionExecution.Available(station, true) && API.GetStationInputs(station) == null,
                "Partial FineDining cooking patches still authorized shared production");
            Call(Cook, station, f.Player);
            Check(State(station).GetString("slot0") == input.name && !f.Bag.ContainsItem(hand) && stored.m_stack == 2,
                "Rejecting the partial integration disabled native inventory cooking or consumed a chest");
        }
        finally { owner.Patch(receiver, prefix: restore); }
        Check(ProductionExecution.Available(station, true) && API.GetStationInputs(station)?.Single() == input,
            "Restoring the exact FineDining prefix did not restore the integration");
        Call(Cook, station, f.Player);
        Check(State(station).GetString("slot1") == input.name && stored.m_stack == 1,
            "Restored integration did not resume chest cooking");
        f.CheckPlan(station, 1, input);
    }

    private static readonly HashSet<string> ExternalPrefixes = new(), ExternalBodies = new(), ExternalPostfixes = new(), ExternalFinalizers = new();
    private static readonly MethodInfo[] ExternalHooks =
    {
        AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(ExternalPrefix)),
        AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(ExternalPostfix)),
        AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(ExternalTranspiler)),
        AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(ExternalFinalizer))
    };

    private static string MethodKey(MethodBase method) => method.DeclaringType.Name + "." + method.Name;
    private static void ExternalPrefix(MethodBase __originalMethod) => ExternalPrefixes.Add(MethodKey(__originalMethod));
    private static void ExternalPostfix(MethodBase __originalMethod) => ExternalPostfixes.Add(MethodKey(__originalMethod));
    private static void ExternalFinalizer(MethodBase __originalMethod) => ExternalFinalizers.Add(MethodKey(__originalMethod));
    private static void ExternalBody(string method) => ExternalBodies.Add(method);
    private static IEnumerable<CodeInstruction> ExternalTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        yield return new CodeInstruction(OpCodes.Ldstr, MethodKey(__originalMethod));
        yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(ExternalBody)));
        foreach (var instruction in instructions) yield return instruction;
    }

    private static void InstallExternal(Harmony owner, IEnumerable<MethodInfo> targets)
    {
        ExternalPrefixes.Clear(); ExternalBodies.Clear(); ExternalPostfixes.Clear(); ExternalFinalizers.Clear();
        foreach (var target in targets)
            owner.Patch(target, prefix: new HarmonyMethod(ExternalHooks[0]), postfix: new HarmonyMethod(ExternalHooks[1]),
                transpiler: new HarmonyMethod(ExternalHooks[2]), finalizer: new HarmonyMethod(ExternalHooks[3]), ilmanipulator: null);
    }

    private static void RemoveExternal(Harmony owner, IEnumerable<MethodInfo> targets)
    {
        // Also used with the genuine FineDining owner. Remove only this fixture's
        // methods; UnpatchSelf would remove the real plugin's installed adapters.
        foreach (var target in targets)
            foreach (var hook in ExternalHooks) owner.Unpatch(target, hook);
    }

    private static void ExternalProductionPatchesRemainComposable(Fixture f)
    {
        var smelter = f.Smelter();
        smelter.m_maxOre = 4; smelter.m_maxFuel = 4;
        var cooking = f.Cooking();
        cooking.m_requireFire = false;
        var oven = f.Cooking(fuel: true);
        oven.m_maxFuel = 4;
        var targets = new[]
        {
            AddOre, AddFuel, AccessTools.DeclaredMethod(typeof(Smelter), "RPC_AddOre"),
            AccessTools.DeclaredMethod(typeof(Smelter), "RPC_AddFuel"), ProductionExecution.Cook, CookingFuel,
            AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_AddItem"),
            AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_AddFuel")
        };
        var owner = new Harmony("CFC.Tests.Production.ExternalExtensions");
        try
        {
            InstallExternal(owner, targets);
            Check(ProductionExecution.Available(smelter, true) && ProductionExecution.Available(cooking, true),
                "Independent prefix/postfix/transpiler/finalizer patches disabled production");
            void Twice(Component station, ItemDrop input, MethodInfo action, Func<int> inserted)
            {
                f.Bag.RemoveAll(); f.Box.RemoveAll();
                var hand = f.Add(f.Bag, input, 1);
                var stored = f.Add(f.Box, input, 3);
                void Insert()
                {
                    if (action == Cook) Call(action, station, f.Player);
                    else Call(action, station, null, f.Player, null);
                }
                Insert();
                Check(inserted() == 1 && !f.Bag.ContainsItem(hand) && stored.m_stack == 3,
                    "An external patch duplicated the first backpack payment: " + action.Name);
                Insert();
                Check(inserted() == 2 && stored.m_stack == 2,
                    "An external patch disabled or duplicated the chest payment: " + action.Name);
            }
            Twice(smelter, f.Inputs(smelter)[0], AddOre, () => State(smelter).GetInt(ZDOVars.s_queued));
            Twice(smelter, smelter.m_fuelItem, AddFuel, () => (int)State(smelter).GetFloat(ZDOVars.s_fuel));
            Twice(cooking, f.Inputs(cooking)[0], Cook, () => Filled(cooking));
            Twice(oven, oven.m_fuelItem, CookingFuel, () => (int)State(oven).GetFloat(ZDOVars.s_fuel));
            foreach (var target in targets)
            {
                // FineDining's planned cooking RPC owns insertion directly, so its
                // original RPC_AddItem need not run during a planned transaction.
                if (f.FineDining && target.DeclaringType == typeof(CookingStation) && target.Name == "RPC_AddItem") continue;
                string key = MethodKey(target);
                Check(ExternalPrefixes.Contains(key) && ExternalBodies.Contains(key) &&
                    ExternalPostfixes.Contains(key) && ExternalFinalizers.Contains(key),
                    "The admitted external hooks did not execute on " + key);
            }
        }
        finally { RemoveExternal(owner, targets); }
        Check(ProductionExecution.Available(smelter, true) && ProductionExecution.Available(cooking, true),
            "Removing independent production patches did not restore the original graph");
    }

    private static void FineDiningAdditionalPatchesRemainComposable(Fixture f)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var input = f.Inputs(station)[0];
        var stored = f.Add(f.Box, input, 2);
        var targets = new[] { ProductionExecution.Cook, AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_AddItem") };
        var owner = new Harmony("sighsorry.FineDining");
        try
        {
            InstallExternal(owner, targets);
            Check(ProductionExecution.Available(station, true), "An additional hook under a known owner disabled its required adapter");
            var skill = f.ResetCookingSkill();
            Call(Cook, station, f.Player);
            Check(Filled(station) == 1 && stored.m_stack == 1, "Additional FineDining-owner patches duplicated cooking or payment");
            f.CheckOneCookingExperience(skill);
            f.CheckPlan(station, 0, input);
        }
        finally { RemoveExternal(owner, targets); }
        Check(ProductionExecution.Available(station, true), "Fixture cleanup removed a genuine FineDining adapter");
    }

    private static Smelter rejectedStation;
    private static Func<bool> rejectedPayment;
    private static bool receiverRejected, receiverSawPayment;
    private static bool RejectOreReceiver(Smelter __instance)
    {
        if (__instance != rejectedStation) return true;
        receiverRejected = true;
        receiverSawPayment = rejectedPayment();
        State(__instance).Set("CFC_external_veto", 99);
        return false;
    }

    private static void ReceiverVetoRefundsPaidSource(Fixture f)
    {
        var station = f.Smelter();
        var input = f.Inputs(station)[0];
        var stored = f.Add(f.Box, input, 2);
        State(station).Set("CFC_external_veto", 17);
        var receiver = AccessTools.DeclaredMethod(typeof(Smelter), "RPC_AddOre");
        var hook = AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(RejectOreReceiver));
        var owner = new Harmony("CFC.Tests.Production.ReceiverVeto");
        rejectedStation = station;
        rejectedPayment = () => stored.m_stack == 1;
        receiverRejected = receiverSawPayment = false;
        try
        {
            owner.Patch(receiver, prefix: new HarmonyMethod(hook));
            Check(ProductionExecution.Available(station, true), "An independent receiver veto was rejected by owner name");
            Call(AddOre, station, null, f.Player, null);
            Check(receiverRejected && receiverSawPayment && stored.m_stack == 2 && f.Box.ContainsItem(stored) &&
                State(station).GetInt(ZDOVars.s_queued) == 0 && State(station).GetInt("CFC_external_veto") == 17,
                "A receiver rejection after payment did not restore the same source and station snapshot");
        }
        finally
        {
            owner.Unpatch(receiver, hook);
            rejectedStation = null; rejectedPayment = null;
        }
        Call(AddOre, station, null, f.Player, null);
        Check(State(station).GetInt(ZDOVars.s_queued) == 1 && stored.m_stack == 1,
            "Receiver rejection left a duplicate charge or blocked the next insertion");
    }

    private static void MissingOwnProductionHooksUseNativeInventory(Fixture f)
    {
        var station = f.Smelter();
        var unaffected = f.Cooking();
        var input = f.Inputs(station)[0];
        var stored = f.Add(f.Box, input, 3);
        int inserted = 0;
        foreach (string name in new[] { "OrePayment", "OrePrefix" })
        {
            bool prefix = name == "OrePrefix";
            var patches = Harmony.GetPatchInfo(AddOre);
            var patch = (prefix ? patches.Prefixes : patches.Transpilers).Single(p =>
                p.owner == Plugin.Id && p.PatchMethod.DeclaringType == typeof(ProductionExecution) && p.PatchMethod.Name == name);
            var owner = new Harmony(patch.owner);
            var restore = new HarmonyMethod(patch.PatchMethod) { priority = patch.priority, before = patch.before, after = patch.after };
            var hand = f.Add(f.Bag, input, 1);
            owner.Unpatch(AddOre, patch.PatchMethod);
            try
            {
                Check(!ProductionExecution.Available(station, true) && ProductionExecution.Available(unaffected, true),
                    "Missing own hook did not suspend just the affected facility type: " + name);
                Call(AddOre, station, null, f.Player, null);
                Check(State(station).GetInt(ZDOVars.s_queued) == ++inserted && !f.Bag.ContainsItem(hand) && stored.m_stack == 3,
                    "Missing own hook spent a chest or broke the native backpack path: " + name);
            }
            finally
            {
                if (prefix) owner.Patch(AddOre, prefix: restore);
                else owner.Patch(AddOre, transpiler: restore);
            }
            Check(ProductionExecution.Available(station, true), "Restoring an own production hook did not recover: " + name);
        }
        Call(AddOre, station, null, f.Player, null);
        Check(State(station).GetInt(ZDOVars.s_queued) == inserted + 1 && stored.m_stack == 2,
            "Recovered own hooks did not resume exact chest payment");
    }

    private static IEnumerable<CodeInstruction> RemoveOwnPaymentCall(IEnumerable<CodeInstruction> instructions)
    {
        var pay = AccessTools.DeclaredMethod(typeof(ProductionExecution), "Pay");
        var native = AccessTools.DeclaredMethod(typeof(Inventory), nameof(Inventory.RemoveItem), new[] { typeof(ItemDrop.ItemData), typeof(int) });
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(pay)) { instruction.opcode = OpCodes.Callvirt; instruction.operand = native; }
            yield return instruction;
        }
    }

    private static IEnumerable<CodeInstruction> DuplicateOwnPaymentCall(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var pay = AccessTools.DeclaredMethod(typeof(ProductionExecution), "Pay");
        var inventory = generator.DeclareLocal(typeof(Inventory));
        var item = generator.DeclareLocal(typeof(ItemDrop.ItemData));
        var amount = generator.DeclareLocal(typeof(int));
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(pay))
            {
                var save = new CodeInstruction(OpCodes.Stloc, amount);
                save.MoveLabelsFrom(instruction); save.MoveBlocksFrom(instruction);
                yield return save;
                yield return new CodeInstruction(OpCodes.Stloc, item);
                yield return new CodeInstruction(OpCodes.Stloc, inventory);
                yield return new CodeInstruction(OpCodes.Ldloc, inventory);
                yield return new CodeInstruction(OpCodes.Ldloc, item);
                yield return new CodeInstruction(OpCodes.Ldloc, amount);
                yield return new CodeInstruction(OpCodes.Call, pay);
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ldloc, inventory);
                yield return new CodeInstruction(OpCodes.Ldloc, item);
                yield return new CodeInstruction(OpCodes.Ldloc, amount);
            }
            yield return instruction;
        }
    }

    private static void LaterPaymentRewriteIsDetected(Fixture f)
    {
        var station = f.Smelter();
        var input = f.Inputs(station)[0];
        var stored = f.Add(f.Box, input, 3);
        var hand = f.Add(f.Bag, input, 1);
        var hook = AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(RemoveOwnPaymentCall));
        var owner = new Harmony("CFC.Tests.Production.LatePaymentRewrite");
        try
        {
            owner.Patch(AddOre, transpiler: new HarmonyMethod(hook) { priority = Priority.Last, after = new[] { Plugin.Id } });
            Check(Harmony.GetPatchInfo(AddOre).Transpilers.Any(p => p.owner == Plugin.Id && p.PatchMethod.Name == "OrePayment"),
                "The late rewrite fixture accidentally removed the own patch metadata");
            Check(!ProductionExecution.Available(station, true), "Installed metadata hid a removed final-IL payment wrapper");
            Call(AddOre, station, null, f.Player, null);
            Check(State(station).GetInt(ZDOVars.s_queued) == 1 && !f.Bag.ContainsItem(hand) && stored.m_stack == 3,
                "Late payment rewrite authorized shared inventory or duplicated native payment");
        }
        finally { owner.Unpatch(AddOre, hook); }
        Check(ProductionExecution.Available(station, true), "Removing the late rewrite did not revalidate the restored IL");
        var duplicate = AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(DuplicateOwnPaymentCall));
        try
        {
            owner.Patch(AddOre, transpiler: new HarmonyMethod(duplicate) { priority = Priority.Last, after = new[] { Plugin.Id } });
            Check(!ProductionExecution.Available(station, true) && State(station).GetInt(ZDOVars.s_queued) == 1 && stored.m_stack == 3,
                "Duplicated own payment was accepted, or read-only verification changed stock");
            // Do not invoke a deliberately corrupted native path: with shared
            // production disabled, its independent duplicate debit is not CFC's.
        }
        finally { owner.Unpatch(AddOre, duplicate); }
        Check(ProductionExecution.Available(station, true), "Removing a duplicate payment did not restore the boundary");
        Call(AddOre, station, null, f.Player, null);
        Check(State(station).GetInt(ZDOVars.s_queued) == 2 && stored.m_stack == 2,
            "Restored final-IL payment did not resume exactly once");
    }

    private static void WithFillAll(Action test)
    {
        var target = AccessTools.DeclaredMethod(typeof(ProductionExecution), nameof(ProductionExecution.FillAllRequested));
        var prefix = AccessTools.DeclaredMethod(typeof(ProductionWorkflow), nameof(RequestFillAll));
        var patcher = new Harmony("sighsorry.CraftFrom.Tests.ProductionBulk");
        Check(!ProductionExecution.FillAllRequested(), "Bulk fixture started with its input override already active");
        patcher.Patch(target, prefix: new HarmonyMethod(prefix));
        try
        {
            Check(ProductionExecution.FillAllRequested(), "Bulk request hook did not become active");
            test();
        }
        finally { patcher.Unpatch(target, prefix); }
        Check(!ProductionExecution.FillAllRequested(), "Bulk request hook remained after the fixture");
    }

    private static bool RequestFillAll(ref bool __result)
    {
        __result = true;
        return false;
    }

    private static void BulkSmelterOrder(Fixture f)
    {
        var station = f.Smelter();
        station.m_maxOre = 4;
        var inputs = f.Inputs(station);
        var first = f.Add(f.Bag, inputs[0], 1);
        var second = f.Add(f.Bag, inputs[1], 1);
        var storedFirst = f.Add(f.Box, inputs[0], 4);
        var storedSecond = f.Add(f.Box, inputs[1], 3);
        first.m_gridPos = storedFirst.m_gridPos = new Vector2i(0, 1);
        second.m_gridPos = storedSecond.m_gridPos = new Vector2i(4, 0);
        f.ExpectInputs(station, inputs[1], inputs[0]);
        Call(AddOre, station, null, f.Player, null);
        var state = State(station);
        string[] expected = { inputs[1].name, inputs[0].name, inputs[0].name, inputs[0].name };
        Check(state.GetInt(ZDOVars.s_queued) == expected.Length &&
              expected.Select((name, i) => state.GetString("item" + i) == name).All(matches => matches) &&
              !f.Bag.ContainsItem(first) && !f.Bag.ContainsItem(second) && storedFirst.m_stack == 2 && storedSecond.m_stack == 3,
            "Bulk ore did not consume backpack grid order before chest conversion order, or exceeded capacity");
        Call(AddOre, station, null, f.Player, null);
        Check(state.GetInt(ZDOVars.s_queued) == 4 && storedFirst.m_stack == 2 && storedSecond.m_stack == 3,
            "Repeating bulk ore at capacity consumed additional stock");
    }

    private static void BulkSelectedStack(Fixture f)
    {
        var station = f.Smelter();
        station.m_maxOre = 5;
        var inputs = f.Inputs(station);
        var earlier = f.Add(f.Bag, inputs[0], 3);
        var selected = f.Add(f.Bag, inputs[1], 2);
        var stored = f.Add(f.Box, inputs[1], 4);
        Call(AddOre, station, null, f.Player, selected);
        Check(State(station).GetInt(ZDOVars.s_queued) == 2 && State(station).GetString("item0") == inputs[1].name &&
              State(station).GetString("item1") == inputs[1].name && !f.Bag.ContainsItem(selected) &&
              earlier.m_stack == 3 && stored.m_stack == 4,
            "Explicit bulk ore escaped the selected stack to fill unused capacity");

        f.Bag.RemoveAll();
        f.Box.RemoveAll();
        var cooking = f.Cooking();
        cooking.m_requireFire = false;
        inputs = f.Inputs(cooking);
        earlier = f.Add(f.Bag, inputs[0], 3);
        selected = f.Add(f.Bag, inputs[1], 1);
        stored = f.Add(f.Box, inputs[1], 4);
        Call(UseFood, cooking, f.Player, selected);
        Check(Filled(cooking) == 1 && State(cooking).GetString("slot0") == inputs[1].name &&
              !f.Bag.ContainsItem(selected) && earlier.m_stack == 3 && stored.m_stack == 4,
            "Explicit bulk food escaped the selected stack to fill another slot");
        f.CheckPlan(cooking, 0, inputs[1]);
    }

    private static void BulkCookingOrder(Fixture f)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var inputs = f.Inputs(station);
        var hand = f.Add(f.Bag, inputs[1], 1);
        int stock = station.m_slots.Length + 2;
        var stored = f.Add(f.Box, inputs[0], stock, cheated: true);
        f.ExpectInputs(station, inputs[1], inputs[0]);
        Call(Cook, station, f.Player);
        Check(Filled(station) == station.m_slots.Length && !f.Bag.ContainsItem(hand) && stored.m_stack == 3 &&
              State(station).GetString("slot0") == inputs[1].name,
            "Bulk cooking failed to fill the actual native slots from backpack then chest");
        f.CheckPlan(station, 0, inputs[1]);
        for (int slot = 1; slot < station.m_slots.Length; ++slot)
        {
            Check(State(station).GetString("slot" + slot) == inputs[0].name &&
                  State(station).GetBool(ZDOVars.s_cheatedQueued + slot), "Bulk cooking lost a chest slot or its cheated flag");
            f.CheckPlan(station, slot, inputs[0]);
        }
        Call(Cook, station, f.Player);
        Check(stored.m_stack == 3 && Filled(station) == station.m_slots.Length,
            "Repeating bulk cooking at capacity consumed additional stock");
    }

    private static void BulkFuelCaps(Fixture f)
    {
        var smelter = f.Smelter();
        smelter.m_maxFuel = 3;
        var hand = f.Add(f.Bag, smelter.m_fuelItem, 1);
        var stored = f.Add(f.Box, smelter.m_fuelItem, 5);
        Call(AddFuel, smelter, null, f.Player, null);
        Check(State(smelter).GetFloat(ZDOVars.s_fuel) == 3f && !f.Bag.ContainsItem(hand) && stored.m_stack == 3,
            "Bulk smelter fuel did not stop at capacity after backpack then chest payment");
        Call(AddFuel, smelter, null, f.Player, null);
        Check(State(smelter).GetFloat(ZDOVars.s_fuel) == 3f && stored.m_stack == 3,
            "Full smelter consumed another bulk fuel payment");

        f.Bag.RemoveAll();
        f.Box.RemoveAll();
        var cooking = f.Cooking(fuel: true);
        cooking.m_maxFuel = 3;
        var finished = cooking.m_conversion.First(c => c?.m_from && c.m_to);
        State(cooking).Set("slot0", finished.m_to.name);
        State(cooking).Set("slotstatus0", 1);
        Check(ProductionPlanner.HaveDone(cooking), "Fuel fixture did not contain completed food");
        stored = f.Add(f.Box, cooking.m_fuelItem, 5);
        Call(CookingFuel, cooking, null, f.Player, null);
        Check(State(cooking).GetFloat(ZDOVars.s_fuel) == 3f && stored.m_stack == 2 && API.CountStationFuel(cooking) == 2 &&
              State(cooking).GetString("slot0") == finished.m_to.name && ProductionPlanner.HaveDone(cooking),
            "Completed food blocked bulk cooking fuel, or fuel filling changed that slot/capacity/display");
        Call(CookingFuel, cooking, null, f.Player, null);
        Check(State(cooking).GetFloat(ZDOVars.s_fuel) == 3f && stored.m_stack == 2,
            "Full cooking station consumed another bulk fuel payment");
    }

    private static bool SameBytes(byte[] left, byte[] right) => left == null ? right == null : right != null && left.SequenceEqual(right);
    private static void SetRawSlot(CookingStation station, int slot, ItemDrop input)
    {
        State(station).Set("slot" + slot, input.name);
        State(station).Set("slotstatus" + slot, 0);
    }
    private static int Filled(CookingStation station) => Enumerable.Range(0, station.m_slots.Length)
        .Count(i => State(station).GetString("slot" + i) != "");
    private static ZDO State(Component component) => ProductionFacilities.View(component).GetZDO();
    private static void Call(MethodInfo method, object target, params object[] args) => method.Invoke(target, args);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed partial class Fixture : IDisposable
    {
        private readonly Action<string> log;
        private readonly List<GameObject> spawned = new();
        private readonly List<Container> chests = new();
        private readonly Vector3 position;
        private readonly Player oldPlayer = Player.m_localPlayer;
        private readonly bool oldLocalExists = Player.m_localPlayerExists;
        private readonly KeyboardShortcut oldShortcut = Plugin.FillAllKey.Value;
        private readonly bool hudEnabled = MessageHud.instance && MessageHud.instance.enabled;
        private readonly FieldInfo knownMaterials = AccessTools.DeclaredField(typeof(Player), "m_knownMaterial");
        private MethodInfo readPlan;
        internal Player Player;
        internal Container Chest;
        internal Inventory Bag => Player.GetInventory();
        internal Inventory Box => Chest.GetInventory();
        internal int Passed;
        internal bool FineDining;

        internal Fixture(Action<string> log, Vector3? position = null)
        {
            this.log = log;
            this.position = position ?? new Vector3(500f, 150f, 500f);
        }

        internal void Initialize()
        {
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.None);
            Player = Spawn(Game.instance.m_playerPrefab, position).GetComponent<Player>();
            Player.SetPlayerID(Game.instance.GetPlayerProfile().GetPlayerID(), "CFC production fixture");
            Player.SetLocalPlayer();
            if (MessageHud.instance) MessageHud.instance.enabled = false;
            Check(Player.GetPlayerID() != 0 && !Player.IsDead() && Player.GetZDOID() != ZDOID.None,
                "Native player identity was not initialized");
            Chest = Spawn(ZNetScene.instance.GetPrefab("piece_chest_wood"), position + Vector3.forward).GetComponent<Container>();
            chests.Add(Chest);
            Check(Chest && Chest.GetComponent<Piece>().GetCreator() == 0, "Chest creator cache fixture was not initially empty");
            State(Chest).Set(ZDOVars.s_creator, Player.GetPlayerID());
            Check(Chest.GetComponent<Piece>().GetCreator() == 0, "Setting the ZDO creator unexpectedly changed the Piece cache");
            ChestCatalog.Invalidate();
            Check(ChestCatalog.Nearby(Player).Contains(Chest) && ChestAuthority.Ready(Chest),
                "Native placed chest failed the creator, access, ownership or refresh checks");
            if (Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var info))
            {
                var assembly = info.Instance.GetType().Assembly;
                var contract = assembly.GetType("FineDining.ProductionIntegration")?.GetProperty("HandlesCookingExperience");
                Check(contract != null && Equals(contract.GetValue(null), true), "FineDining cooking contract is not active");
                readPlan = AccessTools.DeclaredMethod(assembly.GetType("FineDining.CookingStationAutoPopSystem"), "TryReadPlan");
                Check(readPlan != null, "FineDining active contract has no readable slot-plan method");
                FineDining = true;
            }
            log($"CFC_PRODUCTION_WORLD player={Player.GetZDOID()} owner={ZNet.GetUID()} creatorCache=0 zdoCreator={State(Chest).GetLong(ZDOVars.s_creator)} FineDining={FineDining}");
        }

        internal void Case(string name, Action test)
        {
            StationPreference.Reset();
            Bag.RemoveAll();
            foreach (var chest in chests) if (chest) chest.GetInventory().RemoveAll();
            test();
            ++Passed;
            log("CFC_PRODUCTION_PASS " + name);
        }

        private GameObject Spawn(GameObject prefab, Vector3 point)
        {
            Check(prefab, "Required world prefab is unavailable");
            var instance = UnityEngine.Object.Instantiate(prefab, point, Quaternion.identity);
            spawned.Add(instance);
            return instance;
        }

        private T Station<T>(string preferred, Func<T, bool> accepts) where T : Component
        {
            var prefab = ZNetScene.instance.GetPrefab(preferred);
            if (!prefab || !prefab.GetComponentInChildren<T>() || !accepts(prefab.GetComponentInChildren<T>()))
                prefab = ZNetScene.instance.m_prefabs.FirstOrDefault(p => p && p.GetComponentInChildren<T>() && accepts(p.GetComponentInChildren<T>()));
            Check(prefab, "No compatible native " + typeof(T).Name + " prefab exists");
            var station = Spawn(prefab, position + Vector3.right * 2f).GetComponentInChildren<T>();
            // Shield registers its native callbacks in Start, not Awake. This
            // entire fixture is synchronous and destroyed before its first yield.
            if (station is ShieldGenerator shield)
            {
                AccessTools.DeclaredMethod(typeof(ShieldGenerator), "Start").Invoke(shield, null);
                shield.CancelInvoke();
            }
            Check(ProductionFacilities.View(station).GetZDO().IsOwner() && ChestAuthority.Ready(station) && ProductionExecution.Available(station, true),
                "Native " + prefab.name + " failed the production permission/patch contract");
            log("CFC_PRODUCTION_PREFAB " + prefab.name);
            return station;
        }

        internal Smelter Smelter() => Station<Smelter>("smelter", s => s.m_fuelItem && s.m_conversion.Count(c => c?.m_from) >= 2);
        internal CookingStation Cooking(bool fuel = false) => Station<CookingStation>(fuel ? "piece_oven" : "piece_cookingstation",
            s => s.m_slots?.Length >= 2 && (fuel ? s.m_useFuel && s.m_fuelItem : s.m_conversion.Count(c => c?.m_from) >= 2));

        internal Fireplace Fire()
        {
            var fire = Station<Fireplace>("fire_pit", value => value.m_canRefill && !value.m_infiniteFuel && value.m_fuelItem);
            fire.CancelInvoke();
            fire.m_canTurnOff = false;
            State(fire).Set(ZDOVars.s_fuel, 0f);
            return fire;
        }

        internal Container ExtraChest(Vector3 point)
        {
            var chest = Spawn(ZNetScene.instance.GetPrefab("piece_chest_wood"), point).GetComponent<Container>();
            chests.Add(chest);
            State(chest).Set(ZDOVars.s_creator, Player.GetPlayerID());
            ChestCatalog.Invalidate();
            Check(ChestCatalog.Nearby(Player).Contains(chest) && ChestAuthority.Ready(chest), "Extra native fuel chest is unavailable");
            return chest;
        }

        internal ItemDrop[] Inputs(Component station)
        {
            var inputs = ProductionPlanner.Inputs(station, false).Distinct().ToArray();
            Check(inputs.Length >= 2, "Native conversion fixture needs two different inputs");
            Check(inputs.All(i => ObjectDB.instance.GetItemPrefab(i.name)), "Input was not registered in the native ObjectDB");
            return inputs;
        }

        internal ItemDrop.ItemData Add(Inventory inventory, ItemDrop input, int amount, bool cheated = false)
        {
            Check(input, "Input fixture has no prefab");
            ((HashSet<string>)knownMaterials.GetValue(Player)).Add(input.m_itemData.m_shared.m_name);
            var item = input.m_itemData.Clone();
            item.m_dropPrefab = input.gameObject;
            item.m_stack = amount;
            item.m_worldLevel = (byte)Game.m_worldLevel;
            item.m_cheated = cheated;
            Check(inventory.AddItem(item) && inventory.ContainsItem(item), "Failed to create an exact native inventory stack");
            return item;
        }

        internal ItemDrop.ItemData AddAt(Inventory inventory, ItemDrop input, int amount, int x, int y, bool cheated = false)
        {
            ((HashSet<string>)knownMaterials.GetValue(Player)).Add(input.m_itemData.m_shared.m_name);
            var item = input.m_itemData.Clone();
            item.m_dropPrefab = input.gameObject;
            item.m_stack = amount;
            item.m_worldLevel = (byte)Game.m_worldLevel;
            item.m_cheated = cheated;
            var add = AccessTools.DeclaredMethod(typeof(Inventory), "AddItem",
                new[] { typeof(ItemDrop.ItemData), typeof(int), typeof(int), typeof(int), typeof(bool) });
            Check((bool)add.Invoke(inventory, new object[] { item, amount, x, y, false }), "Could not seed exact native production slot");
            return inventory.GetItemAt(x, y);
        }

        internal void ExpectInputs(Component station, params ItemDrop[] expected)
        {
            var actual = API.GetStationInputs(station);
            Check(actual != null && actual.SequenceEqual(expected), "Display API order does not match backpack then chest production order");
        }

        internal Skills.Skill ResetCookingSkill()
        {
            var skill = (Skills.Skill)GetSkill.Invoke(Player.GetSkills(), new object[] { Skills.SkillType.Cooking });
            skill.m_level = 0f;
            skill.m_accumulator = 0f;
            return skill;
        }

        internal void CheckOneCookingExperience(Skills.Skill skill)
        {
            float expected = skill.m_info.m_increseStep * 0.4f * Game.m_skillGainRate;
            Check(expected < 1f && skill.m_level == 0f && Mathf.Abs(skill.m_accumulator - expected) < 0.0001f,
                $"Cooking add experience was missing or duplicated: actual={skill.m_accumulator}, expected={expected}, level={skill.m_level}");
        }

        internal void CheckPlan(CookingStation station, int slot, ItemDrop input)
        {
            if (!FineDining) return;
            object[] args = { station, slot, null };
            Check(Equals(readPlan.Invoke(null, args), true), "FineDining lost the accepted cooking slot plan");
            var plan = args[2];
            var type = plan.GetType();
            string expectedInput = (string)AccessTools.Property(type, "ExpectedInput").GetValue(plan);
            string expectedOutput = (string)AccessTools.Property(type, "ExpectedOutput").GetValue(plan);
            Check(expectedInput == input.name && expectedOutput == station.m_conversion.First(c => c.m_from == input).m_to.name,
                "FineDining slot plan describes a different conversion");
        }

        public void Dispose()
        {
            StationPreference.Reset();
            ProductionExecution.Cancel();
            ChestAuthority.Cancel();
            for (int i = spawned.Count - 1; i >= 0; --i)
            {
                if (!spawned[i]) continue;
                try { ZNetScene.instance.Destroy(spawned[i]); }
                catch (Exception error) { log("CFC_PRODUCTION_CLEANUP_FAIL " + error.Message); }
            }
            Player.m_localPlayer = oldPlayer;
            Player.m_localPlayerExists = oldLocalExists;
            if (oldPlayer) ZNet.instance.SetReferencePosition(oldPlayer.transform.position);
            if (MessageHud.instance) MessageHud.instance.enabled = hudEnabled;
            Plugin.FillAllKey.Value = oldShortcut;
            ChestCatalog.Invalidate();
        }
    }
}
