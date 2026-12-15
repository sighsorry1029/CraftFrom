using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

[HarmonyPatch]
internal static class ProductionExecution
{
    internal static readonly MethodInfo Cook = AccessTools.DeclaredMethod(typeof(CookingStation), "CookItem");
    internal static readonly MethodInfo Ore = AccessTools.DeclaredMethod(typeof(Smelter), "OnAddOre");
    internal static readonly MethodInfo SmelterFuel = AccessTools.DeclaredMethod(typeof(Smelter), "OnAddFuel");
    internal static readonly MethodInfo CookingFuel = AccessTools.DeclaredMethod(typeof(CookingStation), "OnAddFuelSwitch");
    internal static readonly MethodInfo FireplaceUse = AccessTools.DeclaredMethod(typeof(Fireplace), nameof(Fireplace.UseItem));
    internal static readonly MethodInfo FermenterAdd = AccessTools.DeclaredMethod(typeof(Fermenter), "AddItem");
    internal static readonly MethodInfo ShieldFuel = AccessTools.DeclaredMethod(typeof(ShieldGenerator), "OnAddFuel");
    internal static readonly MethodInfo TurretUse = AccessTools.DeclaredMethod(typeof(Turret), nameof(Turret.UseItem));
    private static readonly AccessTools.FieldRef<Fireplace, float> FireplaceLastUse =
        AccessTools.FieldRefAccess<Fireplace, float>("m_lastUseTime");
    private static object pending;
    private static ActiveInsertion active;
    private static bool entering;
    private static readonly HashSet<Type> warned = new();
    private static readonly Dictionary<Type, (float Until, bool Allowed)> contracts = new();
    private static readonly Dictionary<MethodInfo, string> verifiedPayments = new();

    private sealed class ActiveInsertion
    {
        internal Component Station;
        internal Player Player;
        internal ProductionDebit Debit;
        internal bool Paid;
        internal bool Fuel;
        internal bool Automatic;
        internal Game StatGame;
        internal float StatAmount;
        internal bool StatRequested, StatCheated;
    }

    internal static void Cancel()
    {
        pending = null;
        CookingCollection.Cancel();
    }
    internal static bool IsBusy => pending != null || active != null || CookingCollection.IsBusy;
    internal static bool FillAllRequested() => ProductionInput.FillAllRequested();

    // Other mods may extend insertion and receiver methods. Validate our own
    // entry/payment hooks, not their owner names or implementation shapes.
    // A missing payment boundary disables shared production for this facility;
    // the ordinary inventory path and other mods retain their own behavior.
    internal static bool Available(Component station, bool recheck = false)
    {
        if (!station || !ProductionPlanner.Supported(station) ||
            !Plugin.PatchesReady) return false;
        var type = station.GetType();
        if (!recheck && contracts.TryGetValue(type, out var cached) && cached.Until > Time.unscaledTime) return cached.Allowed;
        try
        {
            if (station is Smelter)
            {
                OwnHook(Ore, nameof(OrePrefix), true);
                OwnHook(SmelterFuel, nameof(SmelterFuelPrefix), true);
                PaymentBoundary(Ore, nameof(OrePayment));
                PaymentBoundary(SmelterFuel, nameof(SmelterFuelPayment));
            }
            else if (station is Fireplace)
            {
                OwnHook(AccessTools.DeclaredMethod(typeof(Fireplace), nameof(Fireplace.Interact)), nameof(FireplaceInteractPrefix), true);
                OwnHook(FireplaceUse, nameof(FireplaceUsePrefix), true);
                PaymentBoundary(FireplaceUse, nameof(FireplacePayment));
            }
            else if (station is Fermenter)
            {
                OwnHook(AccessTools.DeclaredMethod(typeof(Fermenter), nameof(Fermenter.Interact)), nameof(FermenterInteractPrefix), true);
                OwnHook(AccessTools.DeclaredMethod(typeof(Fermenter), nameof(Fermenter.UseItem)), nameof(FermenterUsePrefix), true);
                PaymentBoundary(FermenterAdd, nameof(FermenterPayment));
            }
            else if (station is ShieldGenerator)
            {
                OwnHook(ShieldFuel, nameof(ShieldFuelPrefix), true);
                PaymentBoundary(ShieldFuel, nameof(ShieldPayment));
            }
            else if (station is Turret)
            {
                OwnHook(TurretUse, nameof(TurretUsePrefix), true);
                PaymentBoundary(TurretUse, nameof(TurretPayment));
            }
            else
            {
                if (Chainloader.PluginInfos.ContainsKey("sighsorry.FineDining") && !FineDiningContract())
                    throw new NotSupportedException("FineDining's required planned-add/experience adapter is unavailable");
                OwnHook(CookingFuel, nameof(CookingFuelPrefix), true);
                OwnHook(AccessTools.DeclaredMethod(typeof(CookingStation), "OnUseItem"), nameof(CookingUsePrefix), true);
                OwnHook(AccessTools.DeclaredMethod(typeof(CookingStation), "OnInteract"), nameof(CookingInteractPrefix), true);
                OwnHook(AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_AddItem"), nameof(CookingAddProof), true);
                OwnHook(AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_RemoveDoneItem"), nameof(CookingRemoveProof), true);
                PaymentBoundary(Cook, nameof(CookingPayment));
                PaymentBoundary(CookingFuel, nameof(CookingFuelPayment));
            }
            warned.Remove(type);
            contracts[type] = (Time.unscaledTime + 1f, true);
            return true;
        }
        catch (Exception error)
        {
            if (warned.Add(type)) Plugin.Log.LogWarning($"Shared production disabled for {type.Name}: {error.GetBaseException().Message}. Inventory interaction remains available.");
            contracts[type] = (Time.unscaledTime + 1f, false);
            return false;
        }
    }

    private static Patches OwnHook(MethodInfo target, string name, bool prefix)
    {
        var method = AccessTools.DeclaredMethod(typeof(ProductionExecution), name);
        var patches = target == null ? null : Harmony.GetPatchInfo(target);
        var hooks = prefix ? patches?.Prefixes : patches?.Transpilers;
        if (method == null || hooks == null || hooks.Count(p => p.owner == Plugin.Id && p.PatchMethod == method) != 1)
            throw new NotSupportedException("Required CraftFrom production hook is missing: " + name);
        return patches;
    }

    private static (MethodInfo Native, MethodInfo Wrapper) InventoryCall(string native, string wrapper, params Type[] parameters) =>
        (AccessTools.DeclaredMethod(typeof(Inventory), native, parameters), AccessTools.DeclaredMethod(typeof(ProductionExecution), wrapper));

    private static readonly (MethodInfo Native, MethodInfo Wrapper)[] RemoveStack =
        { InventoryCall(nameof(Inventory.RemoveItem), nameof(Pay), typeof(ItemDrop.ItemData), typeof(int)) };
    private static readonly (MethodInfo Native, MethodInfo Wrapper)[] RemoveOne =
        { InventoryCall(nameof(Inventory.RemoveOneItem), nameof(PayOne), typeof(ItemDrop.ItemData)) };
    private static readonly (MethodInfo Native, MethodInfo Wrapper) FuelDebit =
        InventoryCall(nameof(Inventory.RemoveItem), nameof(PayFuel), typeof(string), typeof(int), typeof(int), typeof(bool));
    private static readonly (MethodInfo Native, MethodInfo Wrapper)[] RemoveFuel = { FuelDebit };
    private static readonly (MethodInfo Native, MethodInfo Wrapper)[] CheckAndRemoveFuel =
        { InventoryCall(nameof(Inventory.HaveItem), nameof(HaveFuel), typeof(string), typeof(bool)), FuelDebit };

    // Installation and verification must agree on the exact Inventory overloads for each original method.
    private static (MethodInfo Native, MethodInfo Wrapper)[] PaymentCalls(MethodInfo target)
    {
        if (target == Ore || target == FireplaceUse || target == TurretUse) return RemoveStack;
        if (target == Cook || target == FermenterAdd) return RemoveOne;
        if (target == CookingFuel || target == SmelterFuel) return CheckAndRemoveFuel;
        if (target == ShieldFuel) return RemoveFuel;
        throw new NotSupportedException("Unknown production payment target: " + target);
    }

    // MVID/tokens identify a changed installed graph, never an allowed version.
    internal static string PatchGraph(Patches patches) =>
        string.Join(";", patches.Prefixes.Concat(patches.Postfixes).Concat(patches.Transpilers).Concat(patches.Finalizers).Concat(patches.ILManipulators)
            .Select(p => p.owner + ":" + p.index + ":" + p.priority + ":" + p.PatchMethod.Module.ModuleVersionId + ":" + p.PatchMethod.MetadataToken +
                ":" + string.Join(",", p.before ?? Array.Empty<string>()) + ":" + string.Join(",", p.after ?? Array.Empty<string>())));

    private static void PaymentBoundary(MethodInfo target, string name)
    {
        var patches = OwnHook(target, name, false);
        string graph = PatchGraph(patches);
        if (verifiedPayments.TryGetValue(target, out var previous) && previous == graph) return;
        var instructions = PatchProcessor.GetCurrentInstructions(target);
        foreach (var call in PaymentCalls(target))
        {
            if (call.Native == null || call.Wrapper == null || instructions.Count(i => i.Calls(call.Wrapper)) != 1 ||
                instructions.Any(i => i.Calls(call.Native)))
                throw new NotSupportedException("The active CraftFrom production payment boundary changed: " + target.Name + "/" + call.Wrapper?.Name);
        }
        verifiedPayments[target] = graph;
    }

    private static Func<bool> fineDiningExperience;
    private static Assembly fineDiningAssembly;
    private static bool FineDiningContract()
    {
        if (!FineDiningExperience()) return false;
        bool Has(string target, string type, string method, bool transpiler, Type result, params Type[] arguments)
        {
            var patches = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(CookingStation), target));
            var list = transpiler ? patches?.Transpilers : patches?.Prefixes;
            return list != null && list.Any(p => p.owner == "sighsorry.FineDining" && p.PatchMethod.Name == method &&
                p.PatchMethod.DeclaringType?.FullName == "FineDining." + type && p.PatchMethod.DeclaringType.Assembly == fineDiningAssembly &&
                p.PatchMethod.IsStatic && !p.PatchMethod.IsGenericMethod && p.PatchMethod.ReturnType == result &&
                p.PatchMethod.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(arguments));
        }
        return Has("CookItem", "CookingStationPlannedAddPatch", "Transpiler", true, typeof(IEnumerable<CodeInstruction>), typeof(IEnumerable<CodeInstruction>)) &&
            Has("RPC_AddItem", "CookingStationSlotPlanPatch", "Prefix", false, typeof(void), typeof(CookingStation), typeof(long), typeof(string)) &&
            Has("OnInteract", "CookingStationPlannedExperiencePatch", "Transpiler", true, typeof(IEnumerable<CodeInstruction>), typeof(IEnumerable<CodeInstruction>));
    }
    private static bool FineDiningExperience()
    {
        if (!Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var info)) return false;
        var assembly = info.Instance?.GetType().Assembly;
        if (assembly == null) return false;
        if (assembly != fineDiningAssembly)
        {
            fineDiningAssembly = assembly;
            var getter = assembly.GetType("FineDining.ProductionIntegration")?.GetProperty("HandlesCookingExperience", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
            fineDiningExperience = getter != null && getter.IsStatic && !getter.IsGenericMethod && getter.ReturnType == typeof(bool) &&
                getter.GetParameters().Length == 0 ? (Func<bool>)getter.CreateDelegate(typeof(Func<bool>)) : null;
        }
        return fineDiningExperience?.Invoke() == true;
    }

    private static bool Start(Component station, Humanoid user, ItemDrop.ItemData selected, bool fuel, bool automatic, ref bool result)
    {
        if (active != null)
        {
            bool allow = entering && station == active.Station && user == active.Player;
            entering = false;
            return allow;
        }
        if (!(user is Player player) || player != Player.m_localPlayer) return true;
        if (CookingCollection.IsBusy)
        {
            result = false;
            return false;
        }
        // A replica acquired by CraftFrom but not verified is different from an owner
        // without protocol support. Falling back here would spend backpack items
        // against a facility whose authoritative queue/fuel is still unknown.
        if (ChestAuthority.RequiresProof(station))
        {
            result = false;
            Message(player, "$msg_missingrequirement");
            return false;
        }
        if (!ProductionPlanner.Supports(station, fuel) || !Available(station, true)) return true;
        // A non-participating owner cannot acknowledge a transaction. Preserve the
        // game's inventory-only path; never spend a remote container in this case.
        if (!ChestAuthority.CanQuery(station)) return true;
        result = false;
        if (pending != null || player.IsDead() || player.IsTeleporting()) return false;
        if (!fuel && station is CookingStation cooking && cooking.m_requireFire && !ProductionPlanner.FireLit(cooking))
        {
            Message(player, "$msg_needfire");
            return false;
        }
        bool modifier = FillAllRequested();
        bool autoBatch = PovStations.BatchCook(station,fuel);
        bool all = modifier || autoBatch;
        int limit = ProductionPlanner.Limit(station, fuel, all);
        if (limit == 0)
        {
            Message(player, station is CookingStation && !fuel ? "$msg_nocookroom" : "$msg_itsfull");
            return false;
        }
        var candidates = ChestCatalog.Nearby(player, station).ToArray();
        var plan = ProductionPlanner.PlanStation(player, station, fuel, candidates, limit, selected, autoBatch);
        if (plan.Count == 0)
        {
            Message(player, selected == null ? "$msg_noprocessableitems" : "$msg_wontwork");
            return false;
        }
        var used = new HashSet<Container>(plan.Where(d => d.Chest).Select(d => d.Chest));
        var chests = candidates.Where(used.Contains).ToArray();
        var choice = CaptureChoice(plan);
        var batchState = station is Fermenter ? ProductionFacilities.View(station).GetZDO() : null;
        int previousContent = batchState?.GetInt(ZDOVars.s_content) ?? 0;
        long previousStart = batchState?.GetLong(ZDOVars.s_startTime) ?? 0;
        var ticket = new object();
        pending = ticket;
        try
        {
            ChestAuthority.Acquire(player, chests, granted =>
            {
                if (pending != ticket) return;
                pending = null;
                if (!granted || !station || !player || player != Player.m_localPlayer || player.IsDead() ||
                    player.IsTeleporting() || !Available(station, true) || !ChestAuthority.Ready(station) ||
                    chests.Any(c => !c || !ChestAuthority.Ready(c)))
                {
                    if (player) Message(player, "$msg_missingrequirement");
                    return;
                }
                // Preserve the choice shown before waiting. A changed recipe/order or
                // consumed stack cancels instead of silently using a different resource.
                if (automatic && station is Fermenter fermenter) ProductionFacilities.RefreshFermenterCover(fermenter);
                if (batchState != null && (batchState.GetInt(ZDOVars.s_content) != previousContent ||
                    previousContent != 0 && batchState.GetLong(ZDOVars.s_startTime) != previousStart)) return;
                if (!ContextValid(station, automatic)) return;
                var current = ProductionPlanner.PlanStation(player, station, fuel, chests, limit, selected, autoBatch);
                if (!SameChoice(choice, current) || ProductionPlanner.Capacity(station, fuel) < current.Sum(d => d.Amount) ||
                    (automatic && !fuel && station is CookingStation cs && ProductionPlanner.HaveDone(cs)))
                {
                    Message(player, "$msg_missingrequirement");
                    return;
                }
                int inserted = 0;
                foreach (var debit in current)
                {
                    for (int i = 0; i < debit.Amount; ++i)
                    {
                        if (inserted > 0 && autoBatch && (!modifier || selected != null && debit.Item != selected) && !PovStations.BatchCook(station, fuel)) return;
                        if (!RunOne(station, player, debit, fuel, automatic)) return;
                        // Only the first confirmed manual insertion teaches a preference.
                        // A PoV batch can continue with unrelated automatic top-ups.
                        if (inserted == 0 && !automatic && selected != null && ReferenceEquals(debit.Item, selected) &&
                            ReferenceEquals(debit.Inventory, player.GetInventory()))
                            StationPreference.Remember(station, fuel, debit.Input);
                        ++inserted;
                    }
                }
            }, station, inventories: plan.Select(d => d.Inventory));
        }
        catch (Exception error)
        {
            if (pending == ticket)
            {
                pending = null;
                ChestAuthority.Cancel();
            }
            Plugin.Log.LogWarning($"Could not start production: {error.GetBaseException().Message}");
        }
        return false;
    }

    internal static SourceChoice[] CaptureChoice(IReadOnlyList<ProductionDebit> plan) => plan.Select(d =>
        SourceChoice.Capture(d.Inventory, d.Chest, d.Item, d.Amount, d.Input.gameObject.name)).ToArray();

    internal static bool SameChoice(IReadOnlyList<SourceChoice> before, IReadOnlyList<ProductionDebit> after)
    {
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; ++i)
        {
            var right = after[i];
            if (!before[i].Matches(SourceChoice.Capture(right.Inventory, right.Chest, right.Item,
                right.Amount, right.Input.gameObject.name))) return false;
        }
        return true;
    }

    internal static bool Inserting(Component c) => active != null && active.Station == c;
    internal static bool Queuing(Fermenter f) => active?.Station == f && f;

    private static bool RunOne(Component station, Player player, ProductionDebit debit, bool fuel, bool automatic)
    {
        if (!ChestAuthority.Ready(station) || !MaterialSources.Ready(debit.Inventory, debit.Chest) ||
            ProductionPlanner.Capacity(station, fuel) < 1 || !ProductionPlanner.Eligible(debit.Item) ||
            !debit.Inventory.ContainsItem(debit.Item) || !ProductionPlanner.Accepts(station, fuel, debit.Item, automatic) || !ContextValid(station, automatic)) return false;
        var state = ProductionFacilities.View(station).GetZDO();
        var inventories = MaterialSources.Snapshots(new[] { debit.Inventory }, player);
        var snapshot = new StationSnapshot(state);
        var restoreRuntime = ProductionFacilities.CaptureRuntime(station);
        float oldFuel = ProductionFacilities.Fuel(station);
        int slot = fuel ? -1 : station is Smelter ? state.GetInt(ZDOVars.s_queued) :
            station is CookingStation cookingStation ? ProductionPlanner.FreeSlot(cookingStation) : station is Turret ? state.GetInt(ZDOVars.s_ammo) : -1;
        var attempt = new ActiveInsertion { Station = station, Player = player, Debit = debit, Fuel = fuel, Automatic = automatic };
        active = attempt;
        entering = fuel || station is Smelter || station is Turret;
        bool second = station is Fermenter f && PovStations.Second(f,!automatic);
        bool accepted = false;
        try
        {
            var method = station is Fermenter ? FermenterAdd : station is ShieldGenerator ? ShieldFuel : station is Turret ? TurretUse :
                station is Fireplace ? FireplaceUse : fuel ? (station is Smelter ? SmelterFuel : CookingFuel) : station is Smelter ? Ore : Cook;
            var args = method == Cook || method == FireplaceUse || method == FermenterAdd || method == TurretUse ?
                new object[] { player, debit.Item } : new object[] { null, player, debit.Item };
            if (second) PovStations.Queue((Fermenter)station, player, debit.Item);
            else method.Invoke(station, args);
        }
        catch (Exception error) { Plugin.Log.LogWarning($"Production insertion interrupted: {error.GetBaseException().Message}"); }
        finally
        {
            // Effects may throw after the item was accepted. Inspect durable state,
            // never refund a completed insertion merely because an effect failed.
            try
            {
                float expectedFuel = ProductionPlanner.FuelAfterOne(station, oldFuel);
                accepted = attempt.Paid && (fuel ? expectedFuel > oldFuel && ProductionFacilities.Fuel(station) == expectedFuel :
                    second ? PovStations.Queued(state,player,debit.Item) :
                    station is Fermenter ? state.GetInt(ZDOVars.s_content) == debit.Item.m_dropPrefab.name.GetStableHashCode() &&
                        state.GetLong(ZDOVars.s_startTime) > 0 && state.GetBool(ZDOVars.s_cheatedQueued) == debit.Item.m_cheated :
                    station is Turret ? state.GetInt(ZDOVars.s_ammo) == slot + 1 && state.GetString(ZDOVars.s_ammoType) == debit.Item.m_dropPrefab.name :
                    station is Smelter ? state.GetInt(ZDOVars.s_queued) == slot + 1 && state.GetString("item" + slot) == debit.Item.m_dropPrefab.name :
                    state.GetString("slot" + slot) == debit.Item.m_dropPrefab.name);
                if (accepted && second) PovStations.TagQueue(state,debit.Item);
                if (!accepted)
                {
                    try { snapshot.Restore(); }
                    finally
                    {
                        try { restoreRuntime(); }
                        finally { InventorySnapshot.RestoreAll(inventories); }
                    }
                }
            }
            finally { active = null; entering = false; }
        }
        if (accepted && attempt.StatRequested && attempt.StatGame)
        {
            try { attempt.StatGame.IncrementPlayerStat(PlayerStatType.TurretAmmoAdded, attempt.StatAmount, attempt.StatCheated); }
            catch (Exception error) { Plugin.Log.LogWarning("Accepted turret ammunition stat callback failed: " + error.GetBaseException().Message); }
        }
        if (accepted && automatic && !fuel && station is CookingStation cooking && cooking.m_skill != Skills.SkillType.None && !FineDiningExperience())
            player.RaiseSkill(cooking.m_skill, 0.4f);
        if (!accepted) Message(player, "$msg_missingrequirement");
        return accepted;
    }

    private static void Message(Player player, string message) => player.Message(MessageHud.MessageType.Center, message);

    private static bool ContextValid(Component station, bool automatic) => !automatic || !(station is Fermenter fermenter) ||
        PovStations.Second(fermenter) || ProductionFacilities.FermenterHasRoof(fermenter) && !ProductionFacilities.FermenterExposed(fermenter);

    private static void TurretStat(Game game, PlayerStatType stat, float amount, bool cheated)
    {
        if (active?.Station is Turret && stat == PlayerStatType.TurretAmmoAdded)
        {
            active.StatRequested = true;
            active.StatGame = game;
            active.StatAmount += amount;
            active.StatCheated |= cheated;
        }
        else game.IncrementPlayerStat(stat, amount, cheated);
    }

    private static bool Pay(Inventory inventory, ItemDrop.ItemData item, int amount)
    {
        if (active == null) return inventory.RemoveItem(item, amount);
        var debit = active.Debit;
        if (active.Paid || amount != 1 || item != debit.Item || !ChestAuthority.Ready(active.Station) ||
            !MaterialSources.Ready(debit.Inventory, debit.Chest) || !debit.Inventory.ContainsItem(item) || item.m_stack < 1)
            throw new InvalidOperationException("Production payment changed before commit.");
        bool removed = MaterialSources.Remove(debit.Inventory, item, 1);
        // RemoveItem callbacks are allowed to throw; RunOne's snapshot restores both sides.
        if (!removed) throw new InvalidOperationException("Production ingredient disappeared.");
        if (debit.Chest) MaterialSources.Persist(debit.Inventory, debit.Chest);
        if (!ChestAuthority.Ready(active.Station) || !MaterialSources.Ready(debit.Inventory, debit.Chest) ||
            ProductionPlanner.Capacity(active.Station, active.Fuel) < 1 ||
            !ProductionPlanner.Accepts(active.Station, active.Fuel, item, active.Automatic) || !ContextValid(active.Station, active.Automatic))
            throw new InvalidOperationException("Production authority or capacity changed during payment notification.");
        active.Paid = true;
        return true;
    }
    private static bool PayOne(Inventory inventory, ItemDrop.ItemData item) => active == null ? inventory.RemoveOneItem(item) : Pay(inventory, item, 1);
    private static void PayFuel(Inventory inventory, string name, int amount, int quality, bool worldLevel)
    {
        if (active == null) inventory.RemoveItem(name, amount, quality, worldLevel);
        else if (name == active.Debit.Item.m_shared.m_name) Pay(inventory, active.Debit.Item, amount);
        else throw new InvalidOperationException("Unexpected production fuel.");
    }
    private static bool HaveFuel(Inventory inventory, string name, bool worldLevel) => active == null ? inventory.HaveItem(name, worldLevel) :
        name == active.Debit.Item.m_shared.m_name && ProductionPlanner.Eligible(active.Debit.Item) && active.Debit.Inventory.ContainsItem(active.Debit.Item);

    [HarmonyPatch(typeof(Smelter), "OnAddOre"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool OrePrefix(Smelter __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result) => Start(__instance, user, item, false, item == null, ref __result);
    [HarmonyPatch(typeof(Smelter), "OnAddFuel"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool SmelterFuelPrefix(Smelter __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result) => Start(__instance, user, item, true, item == null, ref __result);
    [HarmonyPatch(typeof(CookingStation), "OnAddFuelSwitch"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool CookingFuelPrefix(CookingStation __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result) => Start(__instance, user, item, true, item == null, ref __result);
    [HarmonyPatch(typeof(CookingStation), "OnUseItem"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool CookingUsePrefix(CookingStation __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result)
    {
        if (CookingCollection.BlocksInsertion(__instance))
        {
            __result = false;
            return false;
        }
        return Start(__instance, user, item, false, false, ref __result);
    }
    [HarmonyPatch(typeof(CookingStation), "OnInteract"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool CookingInteractPrefix(CookingStation __instance, Humanoid user, ref bool __result)
    {
        if (CookingCollection.Route(__instance, user, ref __result, out bool original)) return original;
        if (user == Player.m_localPlayer && ChestAuthority.RequiresProof(__instance))
        {
            __result = false;
            Message(Player.m_localPlayer, "$msg_missingrequirement");
            return false;
        }
        return ProductionPlanner.HaveDone(__instance) || Start(__instance, user, null, false, true, ref __result);
    }

    [HarmonyPatch(typeof(Fireplace), nameof(Fireplace.Interact)), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool FireplaceInteractPrefix(Fireplace __instance, Humanoid user, bool hold, bool alt, ref bool __result)
    {
        if (user != Player.m_localPlayer || !ProductionPlanner.Supports(__instance, true)) return true;
        if (ChestAuthority.RequiresProof(__instance)) { __result = false; return false; }
        if (!Available(__instance, true) || !ChestAuthority.CanQuery(__instance)) return true;
        bool all = FillAllRequested();
        if (hold && (all || __instance.m_holdRepeatInterval <= 0f || Time.time - FireplaceLastUse(__instance) < __instance.m_holdRepeatInterval))
        { __result = false; return false; }
        var state = __instance.GetComponent<ZNetView>().GetZDO();
        // Native E still toggles eligible lights. Modifier+Use explicitly fills,
        // while alt/ordinary hold keep the native refill behavior.
        if (__instance.m_canTurnOff && !hold && !alt && !all && state.GetFloat(ZDOVars.s_fuel) > 0f) return true;
        return Start(__instance, user, null, true, true, ref __result);
    }

    [HarmonyPatch(typeof(Fireplace), nameof(Fireplace.UseItem)), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool FireplaceUsePrefix(Fireplace __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result)
    {
        // Firework offerings and other native item actions are not fuel batches.
        if (!ProductionPlanner.Supports(__instance, true) || !ProductionPlanner.Matches(item, __instance.m_fuelItem)) return true;
        return Start(__instance, user, item, true, false, ref __result);
    }

    [HarmonyPatch(typeof(Fermenter), nameof(Fermenter.Interact)), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool FermenterInteractPrefix(Fermenter __instance, Humanoid user, bool hold, ref bool __result)
    {
        if (user != Player.m_localPlayer || hold) return true;
        if (ChestAuthority.RequiresProof(__instance)) { __result = false; return false; }
        if (!Available(__instance, true) || !ChestAuthority.CanQuery(__instance)) return true;
        ProductionFacilities.RefreshFermenterCover(__instance);
        // Let native interaction handle completed batches and shelter feedback.
        if ((!ProductionFacilities.FermenterEmpty(__instance) && !PovStations.Second(__instance)) || !ContextValid(__instance, true)) return true;
        return Start(__instance, user, null, false, true, ref __result);
    }

    [HarmonyPatch(typeof(Fermenter), nameof(Fermenter.UseItem)), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool FermenterUsePrefix(Fermenter __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result)
    {
        if (user == Player.m_localPlayer && ChestAuthority.RequiresProof(__instance)) { __result = false; return false; }
        // Native explicit item use does not impose Interact's shelter checks.
        if (!ProductionPlanner.Accepts(__instance, false, item)) return true;
        return Start(__instance, user, item, false, false, ref __result);
    }

    [HarmonyPatch(typeof(ShieldGenerator), "OnAddFuel"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool ShieldFuelPrefix(ShieldGenerator __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result)
        => Start(__instance, user, item, true, item == null, ref __result);

    [HarmonyPatch(typeof(Turret), nameof(Turret.UseItem)), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool TurretUsePrefix(Turret __instance, Humanoid user, ItemDrop.ItemData item, ref bool __result)
    {
        if (user == Player.m_localPlayer && ChestAuthority.RequiresProof(__instance)) { __result = false; return false; }
        // Target trophies and non-refillable/default-ammo turrets keep native behavior.
        if (ProductionFacilities.TurretTrophy(__instance, item) || !ProductionPlanner.Supports(__instance, false) ||
            item != null && !ProductionFacilities.TurretAmmoAllowed(__instance, item)) return true;
        return Start(__instance, user, item, false, item == null, ref __result);
    }

    // These two native receivers do not check IsOwner themselves. Keep direct
    // receiver calls from bypassing the same narrow, per-station quarantine.
    [HarmonyPatch(typeof(CookingStation), "RPC_AddItem"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool CookingAddProof(CookingStation __instance) => !ChestAuthority.RequiresProof(__instance);

    [HarmonyPatch(typeof(CookingStation), "RPC_RemoveDoneItem"), HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool CookingRemoveProof(CookingStation __instance, long sender) =>
        !ChestAuthority.RequiresProof(__instance) && CookingCollection.AllowRemove(__instance, sender);

    [HarmonyPatch(typeof(CookingStation), "CookItem"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> CookingPayment(IEnumerable<CodeInstruction> source) => Replace(source, Cook);
    [HarmonyPatch(typeof(Smelter), "OnAddOre"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> OrePayment(IEnumerable<CodeInstruction> source) => Replace(source, Ore);
    [HarmonyPatch(typeof(Smelter), "OnAddFuel"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> SmelterFuelPayment(IEnumerable<CodeInstruction> source) => Replace(source, SmelterFuel);
    [HarmonyPatch(typeof(CookingStation), "OnAddFuelSwitch"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> CookingFuelPayment(IEnumerable<CodeInstruction> source) => Replace(source, CookingFuel);
    [HarmonyPatch(typeof(Fireplace), nameof(Fireplace.UseItem)), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> FireplacePayment(IEnumerable<CodeInstruction> source) => Replace(source, FireplaceUse);
    [HarmonyPatch(typeof(Fermenter), "AddItem"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> FermenterPayment(IEnumerable<CodeInstruction> source) => Replace(source, FermenterAdd);
    [HarmonyPatch(typeof(ShieldGenerator), "OnAddFuel"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> ShieldPayment(IEnumerable<CodeInstruction> source) => Replace(source, ShieldFuel);
    [HarmonyPatch(typeof(Turret), nameof(Turret.UseItem)), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> TurretPayment(IEnumerable<CodeInstruction> source)
    {
        var stat = AccessTools.DeclaredMethod(typeof(Game), nameof(Game.IncrementPlayerStat),
            new[] { typeof(PlayerStatType), typeof(float), typeof(bool) });
        foreach (var instruction in Replace(source, TurretUse))
        {
            if (instruction.Calls(stat))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(ProductionExecution), nameof(TurretStat));
            }
            yield return instruction;
        }
    }
    private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> source, MethodInfo target)
    {
        var replacements = PaymentCalls(target);
        var counts = new int[replacements.Length];
        foreach (var instruction in source)
        {
            for (int i = 0; i < replacements.Length; i++)
                if (instruction.Calls(replacements[i].Native))
                {
                    ++counts[i];
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacements[i].Wrapper;
                    break;
                }
            yield return instruction;
        }
        if (counts.Any(n => n != 1)) throw new InvalidOperationException("Production payment call contract changed.");
    }
}
