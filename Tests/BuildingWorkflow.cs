using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using HarmonyLib;
using Splatform;
using UnityEngine;
using UnityEngine.UI;

namespace CraftFrom.Tests;

// Original UpdatePlacement -> TryPlacePiece -> PlacePiece runs in the disposable
// server. Only the fixture's ray-derived ghost and deferred ownership callback
// are controlled. No input, placement, or inventory hook affects other players.
internal static partial class BuildingWorkflow
{
    private const string ServerFolder = "cfc-native-1811a1283c5f4280bbf426b5f45694b2";
    private static readonly MethodInfo Update = AccessTools.DeclaredMethod(typeof(Player), "UpdatePlacement");
    private static readonly MethodInfo UpdateGhost = AccessTools.DeclaredMethod(typeof(Player), "UpdatePlacementGhost");
    private static readonly MethodInfo Place = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.PlacePiece));
    private static readonly Func<Humanoid, ItemDrop.ItemData> RightItem = AccessTools.MethodDelegate<Func<Humanoid, ItemDrop.ItemData>>(
        AccessTools.DeclaredMethod(typeof(Humanoid), "GetRightItem"));
    private static readonly FieldInfo Ghost = AccessTools.DeclaredField(typeof(Player), "m_placementGhost");
    private static readonly FieldInfo Placement = AccessTools.DeclaredField(typeof(Player), "m_placementStatus");
    private static readonly FieldInfo Pressed = AccessTools.DeclaredField(typeof(Player), "m_placePressedTime");
    private static readonly FieldInfo LastTool = AccessTools.DeclaredField(typeof(Player), "m_lastToolUseTime");
    private static readonly FieldInfo Known = AccessTools.DeclaredField(typeof(Player), "m_knownMaterial");
    private static readonly FieldInfo Recipes = AccessTools.DeclaredField(typeof(Player), "m_knownRecipes");
    private static readonly MethodInfo Save = AccessTools.DeclaredMethod(typeof(Container), "Save");
    private static readonly MethodInfo PositionalAdd = AccessTools.DeclaredMethod(typeof(Inventory), "AddItem",
        new[] { typeof(ItemDrop.ItemData), typeof(int), typeof(int), typeof(int), typeof(bool) });
    private static readonly MethodInfo ShallowClone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Func<ZDO, bool> IsCheated = AccessTools.MethodDelegate<Func<ZDO, bool>>(
        AccessTools.DeclaredMethod(typeof(Player).Assembly.GetType("CheatUtils", true), "IsCheated", new[] { typeof(ZDO) }));
    private static readonly IDistributionPlatform HeadlessIdentity = new FixturePlatform();
    private static Fixture active;

    internal static IEnumerator Run(Action<string> log)
    {
        var args = Environment.GetCommandLineArgs();
        var root = new DirectoryInfo(Paths.GameRootPath);
        int save = Array.IndexOf(args, "-savedir");
        bool isolated = root.Name == "Server" && root.Parent?.Name == "runtime" && root.Parent.Parent?.Name == "GameTest" &&
            args.Contains("-cfc-building-only") && save >= 0 && save + 1 < args.Length &&
            new DirectoryInfo(args[save + 1]).Parent?.Parent?.FullName == Path.Combine(root.Parent.Parent.FullName, "saves") &&
            ZNet.instance && ZNet.instance.IsDedicated() && ZNet.instance.IsServer() && !Player.m_localPlayer;
        if (isolated && args.Contains("-cfc-pov-terrain"))
        {
            var terrain = TestTerrain(log);
            using (terrain as IDisposable)
                while (true)
                {
                    try { if (!terrain.MoveNext()) break; }
                    catch (Exception e) { log("CFC_TERRAIN_FAIL " + e); yield break; }
                    yield return terrain.Current;
                }
            log("CFC_TERRAIN_PASS");
            yield break;
        }
        if (!isolated && root.Name != ServerFolder)
        { log("CFC_BUILDING_SKIPPED requires the named isolated server"); yield break; }
        if (!Game.instance || !ZNet.instance || !ZNet.instance.IsServer() || !ZNetScene.instance || !ObjectDB.instance ||
            !Hud.instance || !GameCamera.instance || Game.instance.GetPlayerProfile() == null)
        { log("CFC_BUILDING_FAIL original world/HUD/camera is not ready"); yield break; }
        foreach (var target in new[] { Update, AccessTools.DeclaredMethod(typeof(Player), "UpdateAvailablePiecesList"),
            AccessTools.DeclaredMethod(typeof(Player), nameof(Player.TryPlacePiece)), Place,
            AccessTools.DeclaredMethod(typeof(Player), nameof(Player.HaveRequirements), new[] { typeof(Piece), typeof(Player.RequirementMode) }) })
        {
            var graph = Harmony.GetPatchInfo(target);
            if (graph == null) continue;
            void List(string kind, IEnumerable<Patch> patches) => log("CFC_BUILDING_PATCHES " + target.Name + "/" + kind + " " +
                string.Join("; ", patches.Select(p => p.owner + ":" + p.PatchMethod.DeclaringType.FullName + "." + p.PatchMethod.Name)));
            List("prefix", graph.Prefixes); List("postfix", graph.Postfixes);
            List("transpiler", graph.Transpilers); List("finalizer", graph.Finalizers);
        }
        var tests = new List<(string Name, Action<Fixture> Test)>
        {
            (nameof(NativeBoundaryAndSplitPayment), NativeBoundaryAndSplitPayment),
            (nameof(ModernButtonScopeAndResourceSemantics), ModernButtonScopeAndResourceSemantics),
            (nameof(PlacementQueriesStayAtTheirCallSite), PlacementQueriesStayAtTheirCallSite),
            (nameof(InvalidPlacementAndShortageDoNotSpend), InvalidPlacementAndShortageDoNotSpend),
            (nameof(InterruptedDebitRestoresSources), InterruptedDebitRestoresSources),
            (nameof(ExceptionAfterCreationKeepsPayment), ExceptionAfterCreationKeepsPayment),
            (nameof(DeferredGrantResumesNativeTailOnce), DeferredGrantResumesNativeTailOnce),
            (nameof(ChangedContextCancelsLateGrant), ChangedContextCancelsLateGrant),
            (nameof(DeferredInputAndVisibilityAreRechecked), DeferredInputAndVisibilityAreRechecked),
            (nameof(ChangedSourceCancelsAfterGrant), ChangedSourceCancelsAfterGrant),
            (nameof(NoCostAndDirectPlacementRemainNative), NoCostAndDirectPlacementRemainNative),
            (nameof(MissingOrReplacedReceiptFailsBeforeSpend), MissingOrReplacedReceiptFailsBeforeSpend),
            (nameof(ExternalPlacementHooksPreserveTransactions), ExternalPlacementHooksPreserveTransactions),
            (nameof(ReceiptRemovedDuringDebitRollsBack), ReceiptRemovedDuringDebitRollsBack),
            (nameof(ReinstallBuildingAfterOptionalPlugins), ReinstallBuildingAfterOptionalPlugins)
        };
        if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("server_devcommands"))
        {
            tests.Insert(tests.Count - 1, (nameof(ServerDevcommandsWheelRotation), ServerDevcommandsWheelRotation));
            tests.Insert(tests.Count - 1, (nameof(ServerDevcommandsRotationPatchesAreIndependent), ServerDevcommandsRotationPatchesAreIndependent));
        }
        if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("infinity_hammer"))
        {
            tests.Insert(tests.Count - 1, (nameof(InfinityHammerSelectionAndNoCost), InfinityHammerSelectionAndNoCost));
            tests.Insert(tests.Count - 1, (nameof(InfinityHammerPreparedObjectRollsBack), InfinityHammerPreparedObjectRollsBack));
            tests.Insert(tests.Count - 1, (nameof(InfinityHammerPartialHooks), InfinityHammerPartialHooks));
        }
        if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("sighsorry.ZoneSavior"))
            tests.Insert(tests.Count - 1, (nameof(ZoneSaviorBlockedPieceRetainsMaterials), ZoneSaviorBlockedPieceRetainsMaterials));
        int passed = 0;
        foreach (var test in tests)
        {
            Fixture fixture = null;
            Exception failure = null;
            try { fixture = new Fixture(log); fixture.SpawnBuildStation(); }
            catch (Exception error) { failure = error; }
            if (failure == null)
            {
                yield return null;
                try { fixture.InitializePlayer(); test.Test(fixture); }
                catch (Exception error) { failure = error; }
            }
            try { fixture?.Dispose(); } catch (Exception error) { failure ??= error; }
            if (failure != null) { log($"CFC_BUILDING_FAIL {test.Name} after {passed}: {failure}"); yield break; }
            log("CFC_BUILDING_PASS " + test.Name);
            ++passed;
            yield return null;
        }
        log($"CFC_BUILDING_SUITE_PASS {passed} native placement groups; original UpdatePlacement/payment/tail and network pieces; controlled ghost geometry and deferred callback, no real input/login simulation");
    }

    internal static IEnumerator PovDiscountedPlacement(Action<string> log)
    {
        using var f = new Fixture(log);
        f.SpawnBuildStation();
        yield return null;
        f.InitializePlayer();
        PovChecks.AddStat("ChestsBuilding", 1);
        PovChecks.AddStat("BuildCostReductionPct", 0.5f);
        var bill = PathOfValheiman.BuildCosts(f.Player, f.Piece);
        int price = bill.Single(r => r.m_resItem && r.m_amount > 0).m_amount;
        Check(price > 0 && price < f.Required, "PoV building reduction did not apply");
        var stock = f.Add(f.Near.GetInventory(), price + 3, 0, 0);
        int row = Array.FindIndex(bill, r => r?.m_resItem && r.m_amount > 0);
        Check(API.TryGetBuildingRequirement(f.Player, f.Piece, row, out int available, out int needed, out bool affordable) &&
            needed == price && available == price + 3 && affordable, "External building HUD did not quote the discounted placement bill");
        f.Click();
        Check(f.NativePlacements == 1 && f.Outputs.Count == 1 && stock.m_stack == 3 &&
            State(f.Outputs[0]).GetLong(ZDOVars.s_creator) == f.Player.GetPlayerID(),
            $"Discounted placed wall or payment mismatch: price={price}, left={stock.m_stack}, placed={f.NativePlacements}");
        f.Update(false);
        Check(stock.m_stack == 3 && f.Outputs.Count == 1, "Placement charged twice");
    }

    private static void NativeBoundaryAndSplitPayment(Fixture f)
    {
        Check(Harmony.GetPatchInfo(Update)?.Transpilers.Any(p => p.owner == Plugin.Id + ".Building") == true,
            "The separate building UpdatePlacement hook is absent");
        Check(Harmony.GetPatchInfo(Place)?.Transpilers.Any(p => p.owner == Plugin.Id + ".Building") == true,
            "Native output receipt hook is absent");
        int required = f.Required;
        var bag = f.Add(f.Bag, 1, 6, 0);
        var nearFirst = f.Add(f.Near.GetInventory(), required - 1, 0, 0);
        var nearLater = f.Add(f.Near.GetInventory(), 4, 4, 0);
        var far = f.Add(f.Far.GetInventory(), 9, 0, 0);
        Check(!f.Player.HaveRequirements(f.Piece, Player.RequirementMode.CanBuild),
            "Building count expansion escaped the placement/display context");
        float durability = f.Hammer.m_durability;
        float stamina = f.Player.GetStamina();
        f.Click();
        Check(f.Outputs.Count == 1 && !f.Bag.ContainsItem(bag) && !f.Near.GetInventory().ContainsItem(nearFirst) &&
            nearLater.m_stack == 4 && far.m_stack == 9, $"Bag/grid/nearby priority or exactly-once construction payment failed: output={f.Outputs.Count}, bag={bag.m_stack}/{f.Bag.ContainsItem(bag)}, near={nearFirst.m_stack}/{f.Near.GetInventory().ContainsItem(nearFirst)}, later={nearLater.m_stack}, far={far.m_stack}, acquires={f.Acquires}, native={f.NativePlacements}");
        Check(f.NativePlacements == 1 && State(f.Outputs[0]).m_uid != ZDOID.None &&
            f.Outputs[0].GetComponent<Piece>().GetCreator() == f.Player.GetPlayerID(), "No matching original network piece/creator exists");
        Check(f.Hammer.m_durability < durability && f.Player.GetStamina() < stamina,
            "The original successful construction tail did not consume tool durability and stamina");
        f.Update(false);
        Check(f.NativePlacements == 1 && nearLater.m_stack == 4, "An already completed construction ran twice");
    }

    private static void PlacementQueriesStayAtTheirCallSite(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required * 3 + 3, 0, 0);
        var trace = new QueryTrace();
        var unknown = new Harmony("CFC.Tests.IndependentRotationAndQueries");
        var afterScope = new Harmony("CFC.Tests.RequirementsAfterOwnFinalizer");
        var rotation = AccessTools.DeclaredField(typeof(Player), "m_placeRotation");
        object previousRotation = rotation.GetValue(f.Player);
        try
        {
            f.Queries = trace;
            unknown.Patch(Update,
                prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(OutsideUpdatePrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(OutsideUpdatePostfix)) { priority = Priority.Last },
                transpiler: new HarmonyMethod(typeof(BuildingWorkflow), nameof(OutsideUpdateTranspiler)));
            unknown.Patch(AccessTools.DeclaredMethod(typeof(Player), "UpdateAvailablePiecesList"),
                prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(OutsideAvailablePrefix)));
            unknown.Patch(AccessTools.DeclaredMethod(typeof(Inventory), nameof(Inventory.CountItems),
                    new[] { typeof(string), typeof(int), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ReenterRequirementsFromInventory)));
            var requirements = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.HaveRequirements),
                new[] { typeof(Piece), typeof(Player.RequirementMode) });
            unknown.Patch(requirements,
                prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ReenterRequirementsPrefix)),
                finalizer: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ReenterRequirementsFinalizer)));
            afterScope.Patch(requirements,
                finalizer: new HarmonyMethod(typeof(BuildingWorkflow), nameof(RequirementsAfterScopeFinalizer))
                    { priority = int.MinValue, after = new[] { Plugin.Id + ".Building" } });
            unknown.Patch(AccessTools.DeclaredMethod(typeof(BuildingDisplay), nameof(BuildingDisplay.CountForBuilding)),
                postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ObserveBuildingCount)));
            f.OnNativePlaced = () =>
            {
                ++trace.Placed;
                ObserveOutsideRequirements(f.Player);
            };
            Check(BuildingContracts.Verify(true), "Independent rotation/query patches disabled native chest building");
            f.Click();
            Check(f.Outputs.Count == 1 && source.m_stack == f.Required * 2 + 3 &&
                trace.Prefix > 0 && trace.Body > 0 && trace.Postfix > 0 && trace.Placed == 1 && trace.Expanded > 0 &&
                trace.OutsideResults.Count >= 4 && trace.OutsideResults.All(result => !result) &&
                trace.Finalizer > 0 && trace.AfterFinalizer > 0 && trace.NestedResults.Count > 0 &&
                trace.NestedResults.All(result => !result) && !trace.LeakedCount,
                $"Material-query scope escaped its native call: prefix/body/postfix/available/placed={trace.Prefix}/{trace.Body}/{trace.Postfix}/{trace.Available}/{trace.Placed}, expanded={trace.Expanded}, outsideTrue={trace.OutsideResults.Count(result => result)}, nestedTrue={trace.NestedResults.Count(result => result)}, countLeak={trace.LeakedCount}, outputs={f.Outputs.Count}");

            int beforeStock = source.m_stack;
            trace.ThrowNextNativeCount = true;
            try { f.Click(); }
            catch (Exception error) when (error.GetBaseException().Message == "CFC_BUILDING_EXPECTED material-query fault") { }
            Check(trace.FaultThrown && f.Outputs.Count == 1 && source.m_stack == beforeStock &&
                !f.Player.HaveRequirements(f.Piece, Player.RequirementMode.CanBuild),
                "A failed native material query leaked its scope or spent resources");
            f.Click();
            Check(f.Outputs.Count == 2 && source.m_stack == f.Required + 3 && !trace.LeakedCount &&
                trace.OutsideResults.All(result => !result) && trace.NestedResults.All(result => !result),
                "The native query did not recover cleanly after a callback exception");
            var preceding = new Harmony("CFC.Tests.QueryBeforeDepthGuard");
            try
            {
                preceding.Patch(requirements, prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(RequirementsBeforeScopePrefix))
                    { priority = int.MaxValue, before = new[] { Plugin.Id + ".Building" } });
                Check(!BuildingContracts.Verify(true), "A query prefix preceding the CFC depth guard was admitted");
                f.Click();
                Check(f.Outputs.Count == 2 && source.m_stack == f.Required + 3 && !trace.LeakedCount &&
                    trace.OutsideResults.All(result => !result) && trace.NestedResults.All(result => !result),
                    "An unsafe query-prefix order leaked materials or created an unpaid output");
            }
            finally { preceding.UnpatchSelf(); BuildingContracts.Reset(); }
            Check(BuildingContracts.Verify(true), "Removing the preceding query prefix did not restore the narrow scope");
            f.Click();
            Check(f.Outputs.Count == 3 && source.m_stack == 3 && !trace.LeakedCount,
                "Restoring depth-guard priority did not recover exact construction payment");
        }
        finally
        {
            f.OnNativePlaced = null;
            f.Queries = null;
            afterScope.UnpatchSelf();
            unknown.UnpatchSelf();
            rotation.SetValue(f.Player, previousRotation);
            BuildingContracts.Reset();
        }
        Check(BuildingContracts.Verify(true), "Removing independent query probes changed the building contract");
    }

    private sealed class QueryTrace
    {
        internal int Prefix, Body, Postfix, Available, Placed, Expanded, OutsideDepth, Finalizer, AfterFinalizer;
        internal bool Nested, LeakedCount, ThrowNextNativeCount, FaultThrown;
        internal readonly List<bool> OutsideResults = new();
        internal readonly List<bool> NestedResults = new();
    }

    private static void ObserveOutsideRequirements(Player player)
    {
        var f = active;
        var trace = f?.Queries;
        if (trace == null || !f.NativeCall || player != f.Player) return;
        ++trace.OutsideDepth;
        try { trace.OutsideResults.Add(player.HaveRequirements(f.Piece, Player.RequirementMode.CanBuild)); }
        finally { --trace.OutsideDepth; }
    }

    private static void OutsideUpdatePrefix(Player __instance)
    {
        if (active?.Queries == null || !active.NativeCall || __instance != active.Player) return;
        ++active.Queries.Prefix;
        ObserveOutsideRequirements(__instance);
        var rotation = AccessTools.DeclaredField(typeof(Player), "m_placeRotation");
        rotation.SetValue(__instance, (int)rotation.GetValue(__instance) + 1);
    }

    private static void OutsideUpdatePostfix(Player __instance)
    {
        if (active?.Queries == null || !active.NativeCall || __instance != active.Player) return;
        ++active.Queries.Postfix;
        ObserveOutsideRequirements(__instance);
    }

    private static void OutsideAvailablePrefix(Player __instance)
    {
        if (active?.Queries == null || !active.NativeCall || __instance != active.Player) return;
        ++active.Queries.Available;
        ObserveOutsideRequirements(__instance);
    }

    private static void OutsideUpdateBody(Player player)
    {
        if (active?.Queries == null || !active.NativeCall || player != active.Player) return;
        ++active.Queries.Body;
        ObserveOutsideRequirements(player);
    }

    private static IEnumerable<CodeInstruction> OutsideUpdateTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BuildingWorkflow), nameof(OutsideUpdateBody)));
        foreach (var instruction in instructions) yield return instruction;
    }

    private static void ReenterRequirementsFromInventory(Inventory __instance, string __0)
    {
        var f = active;
        var trace = f?.Queries;
        if (trace == null || !f.NativeCall || trace.Nested || __instance != f.Bag ||
            __0 != f.Piece.m_resources.First(r => r.m_resItem).m_resItem.m_itemData.m_shared.m_name) return;
        if (trace.ThrowNextNativeCount && trace.OutsideDepth == 0)
        {
            trace.ThrowNextNativeCount = false;
            trace.FaultThrown = true;
            throw new InvalidOperationException("CFC_BUILDING_EXPECTED material-query fault");
        }
        trace.Nested = true;
        try { trace.NestedResults.Add(f.Player.HaveRequirements(f.Piece, Player.RequirementMode.CanBuild)); }
        finally { trace.Nested = false; }
    }

    private static void ReenterRequirementsPrefix(Player __instance, Piece __0, Player.RequirementMode __1)
    {
        var f = active;
        var trace = f?.Queries;
        if (trace == null || !f.NativeCall || trace.Nested || __instance != f.Player || __0 != f.Piece ||
            __1 != Player.RequirementMode.CanBuild) return;
        trace.Nested = true;
        try { trace.NestedResults.Add(f.Player.HaveRequirements(f.Piece, Player.RequirementMode.CanBuild)); }
        finally { trace.Nested = false; }
    }

    private static void RequirementsBeforeScopePrefix(Player __instance, Piece __0, Player.RequirementMode __1) =>
        ReenterRequirementsPrefix(__instance, __0, __1);

    private static void ReenterRequirementsFinalizer(Player __instance, Piece __0, Player.RequirementMode __1)
    {
        if (active?.Queries != null && active.NativeCall && !active.Queries.Nested) ++active.Queries.Finalizer;
        ReenterRequirementsPrefix(__instance, __0, __1);
    }

    private static void RequirementsAfterScopeFinalizer(Player __instance, Piece __0, Player.RequirementMode __1)
    {
        if (active?.Queries != null && active.NativeCall && !active.Queries.Nested) ++active.Queries.AfterFinalizer;
        ReenterRequirementsPrefix(__instance, __0, __1);
    }

    private static void ObserveBuildingCount(int __result, Player player, Piece piece, Player.RequirementMode mode)
    {
        var f = active;
        var trace = f?.Queries;
        if (trace == null || !f.NativeCall || player != f.Player || piece != f.Piece || mode != Player.RequirementMode.CanBuild) return;
        if (trace.Nested || trace.OutsideDepth > 0) trace.LeakedCount |= __result != 0;
        else if (__result == int.MaxValue) ++trace.Expanded;
    }

    private static void InvalidPlacementAndShortageDoNotSpend(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 2, 0, 0);
        var before = Saved(f.Near);
        float durability = f.Hammer.m_durability;
        f.Status = Player.PlacementStatus.PrivateZone;
        f.Click();
        Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 2 && before.SequenceEqual(Saved(f.Near)) &&
            f.Hammer.m_durability == durability, "A rejected native placement spent resources or tool durability");
        f.Status = Player.PlacementStatus.Valid;
        f.Near.GetInventory().RemoveItem(source, source.m_stack - (f.Required - 1));
        f.Click();
        Check(f.Outputs.Count == 0 && source.m_stack == f.Required - 1 && f.NativePlacements == 0,
            "Insufficient stock created a piece");
    }

    private static void ModernButtonScopeAndResourceSemantics(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required, 0, 0);
        var ui = new GameObject("CFC building button fixture", typeof(RectTransform));
        ui.SetActive(false);
        try
        {
            var icon = ui.AddComponent<Image>();
            var button = ui.AddComponent<BuildUiPieceButton>();
            AccessTools.DeclaredField(typeof(BuildUiPieceButton), "m_icon").SetValue(button, icon);
            AccessTools.DeclaredField(typeof(BuildUiPieceButton), "<Piece>k__BackingField").SetValue(button, f.Piece);
            Check(!f.Player.HaveRequirements(f.Piece, Player.RequirementMode.CanBuild), "Unscoped material query was expanded");
            button.UpdateRequirements();
            Check(icon.color == Color.white && source.m_stack == f.Required && f.Acquires == 0,
                "The original modern build button did not use a read-only chest-backed count");
            f.Near.GetInventory().RemoveItem(source, 1);
            button.UpdateRequirements();
            Check(icon.color != Color.white, "Modern build button retained a stale affordable state");
            Check(f.Player.HaveRequirements(f.Piece, Player.RequirementMode.IsKnown), "Known-resource mode was replaced");
            ((HashSet<string>)Known.GetValue(f.Player)).Remove(source.m_shared.m_name);
            Check(!f.Player.HaveRequirements(f.Piece, Player.RequirementMode.IsKnown), "Nearby stock unlocked an unknown material");
            ((HashSet<string>)Known.GetValue(f.Player)).Add(source.m_shared.m_name);
        }
        finally { UnityEngine.Object.Destroy(ui); }
        // Vanilla construction accepts mixed qualities and repeated shared-name
        // requirements must reserve one total rather than reuse a stack per row.
        f.Near.GetInventory().RemoveAll();
        f.Add(f.Bag, 1, 2, 0);
        var secondQuality = f.Add(f.Near.GetInventory(), 4, 0, 0);
        secondQuality.m_quality = 2;
        Save.Invoke(f.Near, null);
        var data = new GameObject("CFC duplicate building requirements");
        data.SetActive(false);
        try
        {
            var piece = data.AddComponent<Piece>();
            var input = f.Piece.m_resources.First(r => r.m_resItem).m_resItem;
            piece.m_resources = new[] { new Piece.Requirement { m_resItem = input, m_amount = 2 },
                new Piece.Requirement { m_resItem = input, m_amount = 3 } };
            var plan = BuildingPlanner.Plan(f.Player, piece, new[] { f.Near });
            Check(plan != null && plan.Debits.Sum(d => d.Amount) == 5 && plan.Debits.Count == 2,
                "Building rejected valid mixed-quality stock or double-booked a repeated requirement");
            piece.m_resources[1].m_amount = 4;
            Check(BuildingPlanner.Plan(f.Player, piece, new[] { f.Near }) == null,
                "An in-place cost change left a stale payable building plan");
        }
        finally { UnityEngine.Object.Destroy(data); }
    }

    private static void InterruptedDebitRestoresSources(Fixture f)
    {
        var hand = f.Add(f.Bag, 1, 2, 0);
        var source = f.Add(f.Near.GetInventory(), f.Required + 2, 0, 0);
        var before = Saved(f.Near);
        bool failed = false;
        Action failOnce = () => { if (!failed) { failed = true; throw new InvalidOperationException("CFC_BUILDING_EXPECTED debit notification failure"); } };
        f.Near.GetInventory().m_onChanged += failOnce;
        try { f.Click(); }
        finally { f.Near.GetInventory().m_onChanged -= failOnce; }
        Check(failed && f.Outputs.Count == 0 && f.Bag.ContainsItem(hand) && hand.m_stack == 1 &&
            f.Near.GetInventory().ContainsItem(source) && source.m_stack == f.Required + 2 && before.SequenceEqual(Saved(f.Near)),
            "Failed partial payment did not restore exact native stack identities and persistent chest stock");
        f.Click();
        Check(f.Outputs.Count == 1, "A failed debit left construction stuck busy");
    }

    private static void ExceptionAfterCreationKeepsPayment(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0, cheated: true);
        f.ThrowAfterCreation = true;
        f.Click();
        Check(f.Outputs.Count == 1 && source.m_stack == 3 && f.NativePlacements == 1,
            "An exception after a real output refunded its material or lost the output");
        Check(PlayerProfile.s_bypassCheatChecks || IsCheated(State(f.Outputs[0])),
            "Chest cheated provenance was not attached to the created network piece");
        f.ThrowAfterCreation = false;
        f.Update(false);
        Check(f.Outputs.Count == 1 && source.m_stack == 3, "A post-receipt failure replayed a committed build");
    }

    private static void DeferredGrantResumesNativeTailOnce(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        float durability = f.Hammer.m_durability;
        float stamina = f.Player.GetStamina();
        f.DeferOwnership = true;
        f.Click();
        Check(f.Granted != null && f.Outputs.Count == 0 && source.m_stack == f.Required + 3 &&
            f.Hammer.m_durability == durability && f.Player.GetStamina() == stamina, "Pending ownership performed placement or native tail early");
        Check(((GameObject)Ghost.GetValue(f.Player)).activeSelf,
            "The patched native return entered its unrelated hide-ghost branch after a deferred request");
        // A temporary rendering hide cannot authorize placement, but also must
        // not discard the reply before the next native geometry refresh.
        ((GameObject)Ghost.GetValue(f.Player)).SetActive(false);
        f.ReleaseGrant(true);
        Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 3, "Ownership callback directly bypassed native UpdatePlacement");
        f.Update(true);
        Check(f.Outputs.Count == 1 && source.m_stack == 3 && f.Hammer.m_durability < durability && f.Player.GetStamina() < stamina,
            "A deferred grant did not reenter the native placement/tail exactly once");
        float finalDurability = f.Hammer.m_durability;
        float finalStamina = f.Player.GetStamina();
        f.Update(true);
        Check(f.NativePlacements == 1 && source.m_stack == 3 && f.Hammer.m_durability == finalDurability &&
            f.Player.GetStamina() == finalStamina, "Deferred completion duplicated placement/stamina/durability");
    }

    private static void ChangedContextCancelsLateGrant(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        f.DeferOwnership = true;
        f.Click();
        Check(f.Granted != null, "No deferred construction request was captured");
        f.Position += Vector3.right;
        f.SynchronizeGhost();
        f.Update(true);
        f.ReleaseGrant(true);
        f.Update(true);
        Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 3 && f.NativePlacements == 0,
            "A moved placement ghost resumed the old build after a late grant");
        f.Click();
        Check(f.Outputs.Count == 1, "Cancellation left the next explicit construction blocked");
    }

    private static void ChangedSourceCancelsAfterGrant(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 2, 0, 0);
        f.DeferOwnership = true;
        f.Click();
        Check(f.Granted != null, "No deferred construction request was captured");
        // Keep the apparent count and prefab, but change the selected immutable
        // source slot while ownership is outstanding.
        source.m_gridPos = new Vector2i(3, 1);
        Save.Invoke(f.Near, null);
        ChestCatalog.Invalidate();
        f.ReleaseGrant(true);
        f.Update(true);
        Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 2,
            "A changed source choice was silently substituted after acquisition");
    }

    private static void DeferredInputAndVisibilityAreRechecked(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        float durability = f.Hammer.m_durability;
        float stamina = f.Player.GetStamina();
        f.DeferOwnership = true;
        f.Click();
        f.Update(false);
        f.ReleaseGrant(true);
        f.Update(true);
        Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 3 && !BuildingExecution.IsBusy,
            "Input-disabled placement resumed after a late ownership reply");

        f.DeferOwnership = true;
        f.Click();
        f.ReleaseGrant(true);
        // Model the native ghost refresh finding no surface after the reply.
        // This differs from the temporary native hide while a reply is pending.
        f.GhostVisible = false;
        f.Update(true);
        Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 3 && !BuildingExecution.IsBusy &&
            f.Hammer.m_durability == durability && f.Player.GetStamina() == stamina,
            "A refreshed invisible placement ghost spent materials or ran the native success tail");
        f.GhostVisible = true;
        f.Click();
        Check(f.Outputs.Count == 1 && source.m_stack == 3,
            "Input/visibility cancellation blocked a later explicit valid build");
    }

    private static void NoCostAndDirectPlacementRemainNative(Fixture f)
    {
        if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("sighsorry.FineDining"))
        {
            var itemPiece = ZNetScene.instance.m_prefabs.Where(p => p && p.GetComponent<ItemDrop>() && p.GetComponent<Piece>())
                .Select(p => p.GetComponent<Piece>()).FirstOrDefault();
            Check(itemPiece && !BuildingContracts.AllowsPiece(itemPiece) && !BuildingExecution.Handles(f.Player, itemPiece, true),
                "FineDining's source-spoilage item placement was incorrectly admitted to chest prepayment");
        }
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        AccessTools.DeclaredField(typeof(Player), "m_noPlacementCost").SetValue(f.Player, true);
        f.Click();
        Check(f.Outputs.Count == 1 && source.m_stack == f.Required + 3 && f.Acquires == 0,
            "No-cost native placement requested or spent chest materials");
        AccessTools.DeclaredField(typeof(Player), "m_noPlacementCost").SetValue(f.Player, false);
        f.NativeCall = true;
        try { f.Player.PlacePiece(f.Piece, f.Position + Vector3.right * 2f, Quaternion.identity, false); }
        finally { f.NativeCall = false; f.RecordOutputs(); TerrainModifier.SetTriggerOnPlaced(false); }
        Check(f.Outputs.Count == 2 && source.m_stack == f.Required + 3 && f.Acquires == 0,
            "A direct external PlacePiece call acquired or charged chest materials");
    }

    private static void MissingOrReplacedReceiptFailsBeforeSpend(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        var own = new Harmony(Plugin.Id + ".Building");
        var receipt = Harmony.GetPatchInfo(Place).Transpilers.Single(p => p.owner == Plugin.Id + ".Building" && p.PatchMethod.Name == "Receipt");
        var contracts = typeof(Plugin).Assembly.GetType("CraftFrom.BuildingContracts", true);
        var verify = AccessTools.DeclaredMethod(contracts, "Verify");
        Check((bool)verify.Invoke(null, new object[] { true }), "Original building contract was not available");
        try
        {
            own.Unpatch(Place, receipt.PatchMethod);
            Check(!(bool)verify.Invoke(null, new object[] { true }), "A missing creation receipt was considered compatible");
            f.Click();
            Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 3, "Missing receipt allowed an unpaid building");
            var onHand = f.Add(f.Bag, f.Required, 2, 0);
            f.Click();
            Check(f.Outputs.Count == 1 && !f.Bag.ContainsItem(onHand) && source.m_stack == f.Required + 3,
                "Missing receipt blocked or double-charged ordinary backpack-funded native building");
        }
        finally
        {
            own.Patch(Place, transpiler: new HarmonyMethod(receipt.PatchMethod)
                { priority = receipt.priority, before = receipt.before, after = receipt.after });
        }
        Check((bool)verify.Invoke(null, new object[] { true }), "Exact receipt restoration did not recover building");
        var unknown = new Harmony("CFC.Tests.ReplacedCreationReceipt");
        try
        {
            unknown.Patch(Place, transpiler: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ReplaceCreationReceipt))
                { after = new[] { Plugin.Id + ".Building", "sighsorry.Groundwork" }, priority = Priority.Last });
            Check(!(bool)verify.Invoke(null, new object[] { true }), "A replaced CFC creation receipt was considered compatible");
            f.Click();
            Check(f.Outputs.Count == 1 && source.m_stack == f.Required + 3, "A replaced receipt spent chest materials");
            var onHand = f.Add(f.Bag, f.Required, 2, 0);
            f.Click();
            Check(f.Outputs.Count == 2 && !f.Bag.ContainsItem(onHand) && source.m_stack == f.Required + 3,
                "Receipt replacement blocked or double-charged ordinary backpack-funded native building");
        }
        finally { unknown.UnpatchSelf(); }
        Check((bool)verify.Invoke(null, new object[] { true }), "Restoring the actual receipt call did not recover building");
        f.Click();
        Check(f.Outputs.Count == 3 && source.m_stack == 3 && Plugin.PatchesReady && Plugin.BuildingReady,
            "Compatibility refusal disabled unrelated CFC functionality or failed to recover");
    }

    private static IEnumerable<CodeInstruction> ReplaceCreationReceipt(IEnumerable<CodeInstruction> instructions)
    {
        var original = AccessTools.DeclaredMethod(typeof(BuildingExecution), "RecordCreation");
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(original)) instruction.operand = AccessTools.DeclaredMethod(typeof(BuildingWorkflow), nameof(UntrackedCreation));
            yield return instruction;
        }
    }

    private static GameObject UntrackedCreation(GameObject created, Player player, Piece piece) => created;

    private static void ExternalPlacementHooksPreserveTransactions(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required * 4 + 3, 0, 0);
        var unknown = new Harmony("CFC.Tests.UnknownPlacementProvider");
        // A familiar owner name must not turn an unrelated callback into an
        // audited provider-private contract. Remove only this exact test method.
        var known = new Harmony("sighsorry.Homestead");
        var extra = AccessTools.DeclaredMethod(typeof(BuildingWorkflow), nameof(KnownOwnerExtraPlacementPrefix));
        var targets = new[] { AccessTools.DeclaredMethod(typeof(Player), nameof(Player.TryPlacePiece)), Place };
        var trace = new PlacementPatchTrace();
        try
        {
            f.ExternalHooks = trace;
            foreach (var target in targets)
            {
                unknown.Patch(target,
                    prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ExternalPlacementPrefix)),
                    postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ExternalPlacementPostfix)),
                    transpiler: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ExternalPlacementTranspiler)),
                    finalizer: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ExternalPlacementFinalizer)), ilmanipulator: null);
                known.Patch(target, prefix: new HarmonyMethod(extra));
            }
            Check(BuildingContracts.Verify(true), "Harmless external placement hooks disabled CFC's intact payment and receipt");
            f.Click();
            Check(f.Outputs.Count == 1 && source.m_stack == f.Required * 3 + 3 &&
                targets.All(target => trace.Seen.Contains(target.Name + ":prefix") && trace.Seen.Contains(target.Name + ":body") &&
                    trace.Seen.Contains(target.Name + ":postfix") && trace.Seen.Contains(target.Name + ":finalizer") &&
                    trace.Seen.Contains(target.Name + ":known")),
                "Unknown or familiar-owner hooks did not all coexist with exactly one paid native output");

            int beforeStock = source.m_stack;
            byte[] before = Saved(f.Near);
            foreach (var target in targets)
            foreach (string stage in new[] { "veto", "prefix", "body" })
            {
                trace.Target = target.Name; trace.Failure = stage; trace.Triggered = false;
                Check(BuildingContracts.Verify(true), "An external provider's runtime failure mode was rejected before execution");
                f.Click();
                Check(trace.Triggered && f.Outputs.Count == 1 && f.Near.GetInventory().ContainsItem(source) &&
                    source.m_stack == beforeStock && before.SequenceEqual(Saved(f.Near)),
                    "An external pre-output " + target.Name + "/" + stage + " failed to restore payment/persistent stock");
            }
            trace.Target = nameof(Player.PlacePiece); trace.Failure = "postfix"; trace.Triggered = false;
            f.Click();
            Check(trace.Triggered && f.Outputs.Count == 2 && source.m_stack == f.Required * 2 + 3,
                "An external PlacePiece postfix exception refunded a recorded output");
            trace.Target = nameof(Player.TryPlacePiece); trace.Failure = "finalizer"; trace.Triggered = false;
            f.Click();
            Check(trace.Triggered && f.Outputs.Count == 3 && source.m_stack == f.Required + 3,
                "An external TryPlacePiece finalizer exception refunded a recorded output");
        }
        finally
        {
            f.ExternalHooks = null;
            unknown.UnpatchSelf();
            foreach (var target in targets) known.Unpatch(target, extra);
            BuildingContracts.Reset();
        }
        Check(BuildingContracts.Verify(true), "External hook cleanup damaged CFC or a companion's real patches");
        f.Click();
        Check(f.Outputs.Count == 4 && source.m_stack == 3,
            "External failures left the next explicit construction blocked or double charged");
    }

    private sealed class PlacementPatchTrace
    {
        internal string Target, Failure;
        internal bool Triggered;
        internal readonly HashSet<string> Seen = new();
    }

    private static PlacementPatchTrace ExternalTrace(Player player) =>
        active != null && active.NativeCall && player == active.Player ? active.ExternalHooks : null;

    private static bool ExternalPlacementPrefix(Player __instance, MethodBase __originalMethod)
    {
        var trace = ExternalTrace(__instance);
        if (trace == null) return true;
        trace.Seen.Add(__originalMethod.Name + ":prefix");
        if (trace.Target != __originalMethod.Name) return true;
        if (trace.Failure == "veto") { trace.Triggered = true; return false; }
        FailExternal(trace, __originalMethod.Name, "prefix");
        return true;
    }

    private static void KnownOwnerExtraPlacementPrefix(Player __instance, MethodBase __originalMethod) =>
        ExternalTrace(__instance)?.Seen.Add(__originalMethod.Name + ":known");

    private static void ExternalPlacementPostfix(Player __instance, MethodBase __originalMethod)
    {
        var trace = ExternalTrace(__instance);
        if (trace == null) return;
        trace.Seen.Add(__originalMethod.Name + ":postfix");
        FailExternal(trace, __originalMethod.Name, "postfix");
    }

    private static Exception ExternalPlacementFinalizer(Player __instance, MethodBase __originalMethod, Exception __exception)
    {
        var trace = ExternalTrace(__instance);
        if (trace == null) return __exception;
        trace.Seen.Add(__originalMethod.Name + ":finalizer");
        if (trace.Target == __originalMethod.Name && trace.Failure == "finalizer")
        { trace.Triggered = true; return new InvalidOperationException("CFC_BUILDING_EXPECTED external finalizer failure"); }
        return __exception;
    }

    private static IEnumerable<CodeInstruction> ExternalPlacementTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldstr, __originalMethod.Name);
        yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BuildingWorkflow), nameof(ExternalPlacementBody)));
        foreach (var instruction in instructions) yield return instruction;
    }

    private static void ExternalPlacementBody(Player player, string target)
    {
        var trace = ExternalTrace(player);
        if (trace == null) return;
        trace.Seen.Add(target + ":body");
        FailExternal(trace, target, "body");
    }

    private static void FailExternal(PlacementPatchTrace trace, string target, string stage)
    {
        if (trace.Target != target || trace.Failure != stage) return;
        trace.Triggered = true;
        throw new InvalidOperationException("CFC_BUILDING_EXPECTED external " + target + "/" + stage + " failure");
    }

    private static void ReceiptRemovedDuringDebitRollsBack(Fixture f)
    {
        var hand = f.Add(f.Bag, 1, 2, 0);
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        byte[] before = Saved(f.Near);
        var own = new Harmony(Plugin.Id + ".Building");
        var receipt = Harmony.GetPatchInfo(Place).Transpilers.Single(p => p.owner == Plugin.Id + ".Building" && p.PatchMethod.Name == "Receipt");
        bool removed = false;
        Action removeReceipt = () =>
        {
            if (removed) return;
            removed = true;
            own.Unpatch(Place, receipt.PatchMethod);
        };
        f.Near.GetInventory().m_onChanged += removeReceipt;
        try
        {
            f.Click();
            Check(removed && f.Outputs.Count == 0 && f.Bag.ContainsItem(hand) && hand.m_stack == 1 &&
                f.Near.GetInventory().ContainsItem(source) && source.m_stack == f.Required + 3 && before.SequenceEqual(Saved(f.Near)),
                "A contract lost after partial debit either created an unpaid output or failed to restore source identity/payload");
        }
        finally
        {
            f.Near.GetInventory().m_onChanged -= removeReceipt;
            if (removed) own.Patch(Place, transpiler: new HarmonyMethod(receipt.PatchMethod)
                { priority = receipt.priority, before = receipt.before, after = receipt.after });
        }
        Check(BuildingContracts.Verify(true), "Restoring a receipt lost during debit did not recover the contract");
        f.Click();
        Check(f.Outputs.Count == 1 && !f.Bag.ContainsItem(hand) && source.m_stack == 4,
            "Post-debit contract failure left the next explicit build blocked or mischarged");
    }

    private static void UnknownPlacementPrefix() { }

    private static void ServerDevcommandsWheelRotation(Fixture f)
    {
        var assembly = BepInEx.Bootstrap.Chainloader.PluginInfos["server_devcommands"].Instance.GetType().Assembly;
        var manager = assembly.GetType("ServerDevcommands.BindManager", true);
        var bindings = (IList)AccessTools.DeclaredField(manager, "WheelBinds").GetValue(null);
        var oldBindings = bindings.Cast<object>().ToArray();
        var mode = AccessTools.DeclaredField(manager, "Mode");
        object oldMode = mode.GetValue(null);
        var rotation = AccessTools.DeclaredField(typeof(Player), "m_placeRotation");
        int oldRotation = (int)rotation.GetValue(f.Player);
        var couldExecute = AccessTools.MethodDelegate<Func<bool>>(AccessTools.DeclaredMethod(
            assembly.GetType("ServerDevcommands.MouseWheelBinding", true), "CouldExecute"));
        bool CouldExecute()
        {
            f.NativeCall = true;
            try { return couldExecute(); }
            finally { f.NativeCall = false; }
        }
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        try
        {
            bindings.Clear();
            mode.SetValue(null, "");
            f.WheelDelta = 1f;
            Check(!CouldExecute(), "An empty SDC wheel binding set claimed the wheel");
            Pressed.SetValue(f.Player, -9999f);
            rotation.SetValue(f.Player, 7);
            f.SynchronizeGhost();
            f.Update(true);
            Check((int)rotation.GetValue(f.Player) == 8 && f.Outputs.Count == 0,
                "Unbound wheel input did not preserve native rotation");

            var bindingType = assembly.GetType("ServerDevcommands.CommandBind", true);
            object binding = Activator.CreateInstance(bindingType);
            AccessTools.DeclaredField(bindingType, "MouseWheel").SetValue(binding, true);
            AccessTools.DeclaredField(bindingType, "Command").SetValue(binding, "help");
            var validity = AccessTools.DeclaredField(bindingType, "Validity");
            validity.SetValue(binding, Enum.Parse(validity.FieldType, "Valid"));
            bindings.Add(binding);
            Check(CouldExecute(), "The real SDC wheel predicate did not recognize its temporary valid binding");
            rotation.SetValue(f.Player, 11);
            f.SynchronizeGhost();
            f.Update(true);
            Check((int)rotation.GetValue(f.Player) == 11 && f.Outputs.Count == 0,
                "SDC's actual Prefix/Postfix pair did not restore the prior rotation");
            f.Click();
            Check(f.Outputs.Count == 1 && f.NativePlacements == 1 && source.m_stack == 3 &&
                (int)rotation.GetValue(f.Player) == 11,
                "An active SDC wheel binding blocked, duplicated or mischarged ordinary construction");
        }
        finally
        {
            f.WheelDelta = null;
            bindings.Clear();
            foreach (var binding in oldBindings) bindings.Add(binding);
            mode.SetValue(null, oldMode);
            rotation.SetValue(f.Player, oldRotation);
        }
    }

    private static void ServerDevcommandsRotationPatchesAreIndependent(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required * 3 + 3, 0, 0);
        var patch = Harmony.GetPatchInfo(Update).Postfixes.Single(p => p.owner == "server_devcommands" &&
            p.PatchMethod.DeclaringType?.FullName == "ServerDevcommands.PreventRotation");
        var owner = new Harmony(patch.owner);
        try
        {
            owner.Unpatch(Update, patch.PatchMethod);
            Check(BuildingContracts.Verify(true), "An unrelated missing SDC rotation Postfix disabled chest building");
            f.Click();
            Check(f.Outputs.Count == 1 && source.m_stack == f.Required * 2 + 3,
                "An unrelated SDC rotation change blocked or mischarged ordinary construction");
        }
        finally
        {
            owner.Patch(Update, postfix: new HarmonyMethod(patch.PatchMethod)
                { priority = patch.priority, before = patch.before, after = patch.after });
            BuildingContracts.Reset();
        }
        Check(BuildingContracts.Verify(true), "Restoring the SDC rotation Postfix changed the building contract");
        f.Click();
        Check(f.Outputs.Count == 2 && source.m_stack == f.Required + 3,
            "Restored SDC rotation handling changed ordinary construction payment");
        var assembly = BepInEx.Bootstrap.Chainloader.PluginInfos["server_devcommands"].Instance.GetType().Assembly;
        var couldExecute = AccessTools.DeclaredMethod(assembly.GetType("ServerDevcommands.MouseWheelBinding", true), "CouldExecute");
        var unknown = new Harmony("CFC.Tests.ModifiedSdcWheelHelper");
        try
        {
            unknown.Patch(couldExecute, prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(UnknownPlacementPrefix)));
            Check(BuildingContracts.Verify(true), "An unrelated SDC wheel-helper patch disabled chest building");
            f.Click();
            Check(f.Outputs.Count == 3 && source.m_stack == 3, "An unrelated SDC helper patch blocked or mischarged construction");
        }
        finally { unknown.UnpatchSelf(); BuildingContracts.Reset(); }
        Check(BuildingContracts.Verify(true), "Removing the additional SDC helper patch did not recover the contract");
    }

    private static void InfinityHammerSelectionAndNoCost(Fixture f)
    {
        var assembly = BepInEx.Bootstrap.Chainloader.PluginInfos["infinity_hammer"].Instance.GetType().Assembly;
        var selection = assembly.GetType("InfinityHammer.Selection", true);
        var selectionType = assembly.GetType("InfinityHammer.BaseSelection", true);
        var selected = (IDictionary)AccessTools.DeclaredField(selection, "Selections").GetValue(null);
        string key = (string)AccessTools.DeclaredMethod(assembly.GetType("InfinityHammer.HammerHelper", true), "GetTool").Invoke(null, null);
        bool hadSelection = selected.Contains(key);
        object previousSelection = selected[key];
        var config = assembly.GetType("InfinityHammer.Configuration", true);
        var noCost = (BepInEx.Configuration.ConfigEntry<bool>)AccessTools.DeclaredField(config, "configNoResourceCost").GetValue(null);
        bool previousNoCost = noCost.Value;
        var effectiveNoCost = AccessTools.MethodDelegate<Func<bool>>(AccessTools.DeclaredPropertyGetter(config, "NoResourceCost"));
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        try
        {
            // Use the same native menu selection as every other building case.
            // Current IH creates ObjectSelection even for an ordinary woodwall.
            object ordinary = AccessTools.DeclaredMethod(selection, "Get").Invoke(null, null);
            Check(ordinary != null && ordinary.GetType().Assembly == assembly,
                "The fixture has no actual Infinity Hammer menu selection");
            noCost.Value = false;
            Check(!effectiveNoCost() && BuildingExecution.Handles(f.Player, f.Piece, true),
                "Infinity Hammer's ordinary material-paying selection was not admitted");
            AccessTools.DeclaredField(selectionType, "SingleUse").SetValue(ordinary, true);
            Check(!BuildingExecution.Handles(f.Player, f.Piece, true), "An IH single-use selection entered generic CFC payment");
            AccessTools.DeclaredField(selectionType, "SingleUse").SetValue(ordinary, false);

            // The policy excludes all derived selection behavior. A harmless
            // in-memory subtype tests that boundary without spawning IH copies.
            var dynamicAssembly = AppDomain.CurrentDomain.DefineDynamicAssembly(
                new AssemblyName("CfcBuildingSelectionFixture" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
            var dynamicType = dynamicAssembly.DefineDynamicModule("Fixture").DefineType("DerivedSelection", TypeAttributes.Public, selectionType);
            dynamicType.DefineDefaultConstructor(MethodAttributes.Public);
            var afterPlaceCalls = dynamicType.DefineField("AfterPlaceCalls", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
            var afterPlace = dynamicType.DefineMethod("AfterPlace", MethodAttributes.Public | MethodAttributes.Virtual,
                typeof(void), new[] { typeof(GameObject) });
            var il = afterPlace.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, afterPlaceCalls); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stsfld, afterPlaceCalls); il.Emit(OpCodes.Ret);
            dynamicType.DefineMethodOverride(afterPlace, AccessTools.DeclaredMethod(selectionType, "AfterPlace"));
            var derivedType = dynamicType.CreateType();
            object derivedSelection = Activator.CreateInstance(derivedType);
            selected[key] = derivedSelection;
            Check(!BuildingExecution.Handles(f.Player, f.Piece, true), "A derived IH selection entered generic CFC payment");
            selected[key] = ordinary;

            noCost.Value = true;
            Check(effectiveNoCost() && !BuildingExecution.Handles(f.Player, f.Piece, true),
                "IH's effective no-resource setting did not delegate to its native path");
            f.Click();
            Check(f.Outputs.Count == 1 && source.m_stack == f.Required + 3 && f.Acquires == 0,
                "IH no-resource construction spent chest materials or requested ownership");
            noCost.Value = false;
            f.Click();
            Check(f.Outputs.Count == 2 && source.m_stack == 3 && f.Acquires > 0,
                "Returning to ordinary IH selection did not recover exact CFC material payment");
            var hand = f.Add(f.Bag, 1, 2, 0);
            var singleUse = AccessTools.DeclaredField(selectionType, "SingleUse");
            byte[] before = Saved(f.Near);
            Action changeSelection = () => singleUse.SetValue(ordinary, true);
            f.Near.GetInventory().m_onChanged += changeSelection;
            try
            {
                f.Click();
                Check(f.Outputs.Count == 2 && f.Bag.ContainsItem(hand) && hand.m_stack == 1 && source.m_stack == 3 &&
                    before.SequenceEqual(Saved(f.Near)),
                    "Changing IH selection during partial debit created an output or failed to restore materials");
            }
            finally
            {
                f.Near.GetInventory().m_onChanged -= changeSelection;
                singleUse.SetValue(ordinary, false);
            }
            f.Click();
            Check(f.Outputs.Count == 3 && !f.Bag.ContainsItem(hand) && source.m_stack == 4 - f.Required,
                "A cancelled IH selection change left the next explicit ordinary build blocked or mischarged");
            f.Add(f.Near.GetInventory(), f.Required * 2, 4, 0);
            string sharedName = f.Piece.m_resources.First(r => r.m_resItem).m_resItem.m_itemData.m_shared.m_name;
            int Stock() => f.Near.GetInventory().GetAllItems().Where(item => item.m_shared.m_name == sharedName).Sum(item => item.m_stack);
            int priorStock = Stock();
            f.OnNativePlaced = () => selected[key] = derivedSelection;
            try
            {
                f.Click();
                Check(f.Outputs.Count == 4 && Stock() == priorStock - f.Required &&
                    (int)derivedType.GetField("AfterPlaceCalls").GetValue(null) == 0,
                    "A post-creation IH selection change ran derived AfterPlace or refunded a real paid output");
            }
            finally { f.OnNativePlaced = null; selected[key] = ordinary; }
        }
        finally
        {
            if (hadSelection) selected[key] = previousSelection; else selected.Remove(key);
            noCost.Value = previousNoCost;
        }
    }

    private static void InfinityHammerPartialHooks(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required * 3 + 3, 0, 0);
        var cleanup = Harmony.GetPatchInfo(Place).Finalizers.Single(p => p.owner == "infinity_hammer" &&
            p.PatchMethod.DeclaringType?.FullName == "InfinityHammer.Placing" && p.PatchMethod.Name == "PlacePieceFinalizer");
        var owner = new Harmony(cleanup.owner);
        try
        {
            owner.Unpatch(Place, cleanup.PatchMethod);
            Check(BuildingContracts.Verify(true), "Optional IH cleanup absence disabled CFC's own transaction cleanup");
            f.Click();
            Check(f.Outputs.Count == 1 && source.m_stack == f.Required * 2 + 3,
                "Optional IH cleanup absence blocked or mischarged ordinary construction");
        }
        finally
        {
            owner.Patch(Place, finalizer: new HarmonyMethod(cleanup.PatchMethod)
                { priority = cleanup.priority, before = cleanup.before, after = cleanup.after });
            // The test removed IH's visual/data cleanup, not CFC's payment
            // cleanup. Restore that provider's ordinary post-action state too.
            cleanup.PatchMethod.Invoke(null, null);
            BuildingContracts.Reset();
        }
        var patch = Harmony.GetPatchInfo(Place).Transpilers.Single(p => p.owner == "infinity_hammer" &&
            p.PatchMethod.DeclaringType?.FullName == "InfinityHammer.Placing" && p.PatchMethod.Name == "PlacePieceTranspiler");
        var assembly = BepInEx.Bootstrap.Chainloader.PluginInfos["infinity_hammer"].Instance.GetType().Assembly;
        var config = assembly.GetType("InfinityHammer.Configuration", true);
        var noCost = (BepInEx.Configuration.ConfigEntry<bool>)AccessTools.DeclaredField(config, "configNoResourceCost").GetValue(null);
        bool previousNoCost = noCost.Value;
        try
        {
            owner.Unpatch(Place, patch.PatchMethod);
            Check(BuildingContracts.Verify(true), "An absent external prefab transform disabled intact native creation and CFC receipt");
            f.Click();
            Check(f.Outputs.Count == 2 && source.m_stack == f.Required + 3,
                "An absent IH transform blocked or mischarged native single-output construction");
            noCost.Value = true;
            Check((bool)AccessTools.DeclaredPropertyGetter(config, "NoResourceCost").Invoke(null, null),
                "The fixture could not enable actual IH free-building policy");
            f.Click();
            Check(f.Outputs.Count == 3 && source.m_stack == f.Required + 3,
                "An absent IH prefab transform disabled native IH free building or charged its materials");
        }
        finally
        {
            noCost.Value = previousNoCost;
            owner.Patch(Place, transpiler: new HarmonyMethod(patch.PatchMethod)
                { priority = patch.priority, before = patch.before, after = patch.after });
            BuildingContracts.Reset();
        }
        Check(BuildingContracts.Verify(true), "Restoring the exact IH output transform did not recover the contract");
        var helperPatch = new Harmony("CFC.Tests.UnknownInfinityHelper");
        try
        {
            helperPatch.Patch(AccessTools.DeclaredMethod(assembly.GetType("InfinityHammer.Placing", true), "GetPrefab"),
                postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(HarmlessInfinityPrefabPostfix)));
            Check(BuildingContracts.Verify(true), "An external IH helper postfix disabled ordinary construction");
            f.Click();
            Check(f.Outputs.Count == 4 && source.m_stack == 3 && f.InfinityHelperCalls > 0,
                "Restored IH transform plus a harmless helper postfix did not preserve exact chest-funded construction");
        }
        finally { helperPatch.UnpatchSelf(); BuildingContracts.Reset(); }
    }

    private static void HarmlessInfinityPrefabPostfix()
    {
        if (active != null && active.NativeCall) ++active.InfinityHelperCalls;
    }

    private static void InfinityHammerPreparedObjectRollsBack(Fixture f)
    {
        var objectContract = typeof(Plugin).Assembly.GetType("CraftFrom.BuildingInfinityHammerObject", true);
        var undoDepth = AccessTools.DeclaredPropertyGetter(objectContract, "UndoDepth");
        int beforeDepth = (int)undoDepth.Invoke(null, null);
        var hand = f.Add(f.Bag, 1, 2, 0);
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        byte[] before = Saved(f.Near);
        f.ThrowAfterInfinityPrepare = true;
        try
        {
            f.Click();
            Check(f.PreparedId != ZDOID.None && ZDOMan.instance.GetZDO(f.PreparedId) == null && f.Outputs.Count == 0 &&
                f.NativePlacements == 0 && f.Bag.ContainsItem(hand) && hand.m_stack == 1 && source.m_stack == f.Required + 3 &&
                before.SequenceEqual(Saved(f.Near)) && (int)undoDepth.Invoke(null, null) == beforeDepth &&
                AccessTools.DeclaredField(typeof(ZNetView), "m_initZDO").GetValue(null) == null,
                "An IH-prepared ZDO survived failed Instantiate or resources/undo/initialization state were not restored");
        }
        finally { f.ThrowAfterInfinityPrepare = false; }
        f.Click();
        Check(f.Outputs.Count == 1 && !f.Bag.ContainsItem(hand) && source.m_stack == 4 &&
            (int)undoDepth.Invoke(null, null) == beforeDepth,
            "A failed IH prefab preparation blocked or mischarged the next ordinary construction");
    }

    private static void ZoneSaviorBlockedPieceRetainsMaterials(Fixture f)
    {
        var assembly = BepInEx.Bootstrap.Chainloader.PluginInfos["sighsorry.ZoneSavior"].Instance.GetType().Assembly;
        var config = assembly.GetType("ZoneSavior.ZoneLimitConfiguration", true);
        var rules = (IList)AccessTools.DeclaredField(config, "Rules").GetValue(null);
        var oldRules = rules.Cast<object>().ToArray();
        var hasBlocked = AccessTools.DeclaredField(config, "<HasBlockedPieces>k__BackingField");
        object oldBlocked = hasBlocked.GetValue(null);
        object rule = Activator.CreateInstance(assembly.GetType("ZoneSavior.ZoneLimitRule", true),
            new object[] { -32768, 32767, -32768, 32767, 9999, true, "cfc-native-fixture",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { f.Piece.gameObject.name } });
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        var hand = f.Add(f.Bag, 1, 2, 0);
        void Block()
        {
            rules.Clear(); rules.Add(rule); hasBlocked.SetValue(null, true);
        }
        void Clear()
        {
            rules.Clear(); hasBlocked.SetValue(null, false);
        }
        try
        {
            Block();
            Check(BuildingContracts.Verify(true), "An active legitimate ZoneSavior restriction broke the integration contract");
            f.Click();
            Check(f.Outputs.Count == 0 && source.m_stack == f.Required + 3 && f.Bag.ContainsItem(hand),
                "A ZoneSavior blocked piece spent resources or created an output");
            Clear();
            byte[] before = Saved(f.Near);
            int priorAcquires = f.Acquires;
            f.Near.GetInventory().m_onChanged += Block;
            try
            {
                f.Click();
                Check(f.Acquires > priorAcquires && f.Outputs.Count == 0 && f.Bag.ContainsItem(hand) && hand.m_stack == 1 &&
                    source.m_stack == f.Required + 3 && before.SequenceEqual(Saved(f.Near)),
                    "A ZoneSavior restriction activated during debit failed to cancel and restore the pending build");
            }
            finally { f.Near.GetInventory().m_onChanged -= Block; Clear(); }
            f.Click();
            Check(f.Outputs.Count == 1 && !f.Bag.ContainsItem(hand) && source.m_stack == 4,
                "Removing the fixture's ZoneSavior restriction did not recover normal exact payment");
        }
        finally
        {
            rules.Clear(); foreach (var previous in oldRules) rules.Add(previous);
            hasBlocked.SetValue(null, oldBlocked);
        }
    }

    private static void ReinstallBuildingAfterOptionalPlugins(Fixture f)
    {
        var source = f.Add(f.Near.GetInventory(), f.Required + 3, 0, 0);
        var own = new Harmony(Plugin.Id + ".Building");
        var isBuilding = AccessTools.DeclaredMethod(typeof(Plugin), "IsBuildingPatch");
        var types = typeof(Plugin).Assembly.GetTypes().Where(type => (bool)isBuilding.Invoke(null, new object[] { type })).ToArray();
        bool installed = false;
        try
        {
            own.UnpatchSelf();
            foreach (var type in types) own.CreateClassProcessor(type).Patch();
            installed = true;
            BuildingContracts.Reset();
            Check(BuildingContracts.Verify(true), "Building installed after optional plugin hooks failed its live contract: " + BuildingContracts.Failure);
            f.Click();
            Check(f.Outputs.Count == 1 && source.m_stack == 3,
                "Later building registration lost shared-count/receipt ordering or changed payment");
        }
        finally
        {
            if (!installed)
            {
                own.UnpatchSelf();
                foreach (var type in types) own.CreateClassProcessor(type).Patch();
                BuildingContracts.Reset();
            }
        }
    }

    private static bool FixedGhost(Player __instance)
    {
        if (active == null || __instance != active.Player) return true;
        active.SynchronizeGhost();
        return false;
    }

    private static bool DeferredAcquire(Player player, Action<bool> finished)
    {
        if (active == null || player != active.Player) return true;
        ++active.Acquires;
        if (!active.DeferOwnership) return true;
        Check(active.Granted == null, "Duplicate ownership request while one building operation is pending");
        active.Granted = finished;
        return false;
    }

    private static void AfterNativePlaced(Piece __instance)
    {
        if (active == null || !active.NativeCall || Utils.GetPrefabName(__instance.gameObject) != active.Piece.gameObject.name) return;
        ++active.NativePlacements;
        active.OnNativePlaced?.Invoke();
        if (active.ThrowAfterCreation)
            throw new InvalidOperationException("CFC_BUILDING_EXPECTED exception after native output");
    }

    private static void SupplyIdentity(ref IDistributionPlatform __result)
    {
        if (active != null && active.NativeCall && __result == null) __result = HeadlessIdentity;
    }

    private static bool SupplyWheel(ref float __result)
    {
        if (active == null || !active.NativeCall || !active.WheelDelta.HasValue) return true;
        __result = active.WheelDelta.Value;
        return false;
    }

    private static void FailAfterInfinityPrepare()
    {
        if (active == null || !active.NativeCall || !active.ThrowAfterInfinityPrepare) return;
        var state = (ZDO)AccessTools.DeclaredField(typeof(ZNetView), "m_initZDO").GetValue(null);
        active.PreparedId = state?.m_uid ?? ZDOID.None;
        throw new InvalidOperationException("CFC_BUILDING_EXPECTED exception after IH prefab preparation before native Instantiate");
    }

    private sealed class Fixture : IDisposable
    {
        private Vector3 PlayerSpawn = new(745f, 155f, 741f);
        private CraftingStation buildStation;
        private readonly Action<string> log;
        private readonly Harmony patches = new("CFC.Tests.BuildingFixture");
        private readonly List<GameObject> spawned = new();
        private readonly HashSet<int> before = new();
        private readonly Player oldPlayer = Player.m_localPlayer;
        private readonly bool oldLocal = Player.m_localPlayerExists;
        private readonly bool oldScene = ZNetScene.instance.enabled;
        private readonly bool oldHud = MessageHud.instance && MessageHud.instance.enabled;
        private readonly Vector3 oldReference = ZNet.instance.GetReferencePosition();
        internal readonly List<GameObject> Outputs = new();
        internal Player Player;
        internal Piece Piece;
        internal Container Near, Far;
        internal ItemDrop.ItemData Hammer;
        internal Inventory Bag => Player.GetInventory();
        internal Vector3 Position;
        internal Player.PlacementStatus Status = Player.PlacementStatus.Valid;
        internal bool GhostVisible = true;
        internal bool NativeCall, ThrowAfterCreation, DeferOwnership;
        internal float? WheelDelta;
        internal int NativePlacements, Acquires;
        internal int InfinityHelperCalls;
        internal Action<bool> Granted;
        internal Action OnNativePlaced;
        internal QueryTrace Queries;
        internal PlacementPatchTrace ExternalHooks;
        internal bool ThrowAfterInfinityPrepare;
        internal ZDOID PreparedId;
        internal int Required => Piece.m_resources.Single(r => r.m_resItem && r.m_amount > 0).m_amount;
        private ItemDrop Input => Piece.m_resources.Single(r => r.m_resItem && r.m_amount > 0).m_resItem;

        internal Fixture(Action<string> log) => this.log = log;

        // Let the station register its radius in Start before creating a local player.
        // A dedicated server has no client platform for the player's automatic input update.
        internal void SpawnBuildStation(TerrainOp terrain = null)
        {
            ZNetScene.instance.enabled = false;
            ZNet.instance.SetReferencePosition(PlayerSpawn);
            if (terrain)
            {
                var point = PlayerSpawn + Vector3.forward * 2f;
                var map = Heightmap.FindHeightmap(point);
                if (!map)
                    map = Spawn(ZoneSystem.instance.m_zonePrefab, ZoneSystem.GetZonePos(ZoneSystem.GetZone(point)))
                        .GetComponentInChildren<Heightmap>();
                map.Poke();
                Check(map.GetWorldHeight(point, out PlayerSpawn.y), "No terrain under the Hoe fixture");
                if (!TerrainComp.FindTerrainCompiler(map.transform.position))
                    spawned.Add(map.GetAndCreateTerrainCompiler().gameObject);
            }
            Piece = terrain ? terrain.GetComponent<Piece>() : ZNetScene.instance.GetPrefab("woodwall").GetComponent<Piece>();
            Check(Piece && Piece.m_resources.Count(r => r.m_resItem && r.m_amount > 0) == 1 && Required > 1,
                "Original construction resource contract unavailable");
            if (Piece.m_craftingStation)
                buildStation = Spawn(ZNetScene.instance.GetPrefab(Piece.m_craftingStation.gameObject.name), PlayerSpawn + Vector3.back * 3f)
                    .GetComponent<CraftingStation>();
        }

        internal void InitializePlayer(string toolName = "Hammer")
        {
            var point = PlayerSpawn;
            Check(!Piece.m_craftingStation || CraftingStation.HaveBuildStationInRange(Piece.m_craftingStation.m_name, point),
                "The native workbench Start did not register the fixture build radius");
            Position = point + Vector3.forward * 2f;
            Player = Spawn(Game.instance.m_playerPrefab, point).GetComponent<Player>();
            Player.SetPlayerID(Game.instance.GetPlayerProfile().GetPlayerID(), "CFC native construction fixture");
            Player.SetLocalPlayer();
            // Server Devcommands intentionally removes stamina cost in god mode.
            // Use an ordinary actor so native success-tail checks stay meaningful.
            Player.SetGodMode(false);
            Player.GetComponent<Rigidbody>().isKinematic = true;
            AccessTools.DeclaredField(typeof(Character), "m_swimTimer").SetValue(Player, 1f);
            Bag.RemoveAll();
            if (MessageHud.instance) MessageHud.instance.enabled = false;
            Near = Chest(point + Vector3.right);
            Far = Chest(point + Vector3.left * 8f);
            if (buildStation) Player.AddKnownStation(buildStation);
            ((HashSet<string>)Known.GetValue(Player)).Add(Input.m_itemData.m_shared.m_name);
            ((HashSet<string>)Recipes.GetValue(Player)).Add(Piece.m_name);
            patches.Patch(UpdateGhost, prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(FixedGhost)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(ChestAuthority), "Acquire"), prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(DeferredAcquire)));
            // Keep the actual TryPlacePiece/PlacePiece output boundaries intact.
            // IPlaced is a later native callback, after the real receipt; the
            // dedicated scope case separately exercises harmless frame hooks.
            patches.Patch(AccessTools.DeclaredMethod(typeof(Piece), nameof(Piece.OnPlaced)),
                postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(AfterNativePlaced)));
            patches.Patch(AccessTools.DeclaredPropertyGetter(typeof(PlatformManager), nameof(PlatformManager.DistributionPlatform)),
                postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(SupplyIdentity)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(ZInput), nameof(ZInput.GetMouseScrollWheel)),
                prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(SupplyWheel)));
            var infinityPrefab = AccessTools.DeclaredMethod(typeof(BuildingExecution), "InfinityPrefab");
            if (infinityPrefab != null)
                patches.Patch(infinityPrefab, postfix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(FailAfterInfinityPrepare)));
            active = this;
            var tableObject = new GameObject("CFC isolated hammer table");
            tableObject.SetActive(false);
            spawned.Add(tableObject);
            var table = tableObject.AddComponent<PieceTable>();
            table.m_pieces = new List<GameObject> { Piece.gameObject };
            table.m_categories = new List<Piece.PieceCategory> { Piece.m_category };
            table.m_categoryLabels = new List<string> { "CFC fixture" };
            table.m_skill = Skills.SkillType.Crafting;
            var hammerPrefab = ObjectDB.instance.GetItemPrefab(toolName);
            Hammer = hammerPrefab.GetComponent<ItemDrop>().m_itemData.Clone();
            Hammer.m_dropPrefab = hammerPrefab;
            Hammer.m_shared = (ItemDrop.ItemData.SharedData)ShallowClone.Invoke(Hammer.m_shared, null);
            Hammer.m_shared.m_buildPieces = table;
            Hammer.m_durability = Hammer.GetMaxDurability();
            Check(Bag.AddItem(Hammer), "Could not add " + toolName);
            Hammer = Bag.GetAllItems().Single();
            Check(Player.EquipItem(Hammer) && Player.SetSelectedPiece(Piece), "Could not select " + Piece.name + " with " + toolName);
            // Menu providers can already select the first cell while equipping;
            // native SetSelectedPiece then returns without rebuilding its ghost.
            AccessTools.DeclaredMethod(typeof(Player), "SetupPlacementGhost").Invoke(Player, null);
            Hud.CloseBuildUi();
            SynchronizeGhost();
            var nativeSelection = Player.GetSelectedPiece();
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("infinity_hammer", out var ih))
            {
                var assembly = ih.Instance.GetType().Assembly;
                object selection = AccessTools.DeclaredMethod(assembly.GetType("InfinityHammer.Selection", true), "Get").Invoke(null, null);
                bool free = (bool)AccessTools.DeclaredPropertyGetter(assembly.GetType("InfinityHammer.Configuration", true), "NoResourceCost").Invoke(null, null);
                object singleUse = selection == null ? null : AccessTools.Field(selection.GetType(), "SingleUse").GetValue(selection);
                object objects = selection == null ? null : AccessTools.Field(selection.GetType(), "Objects")?.GetValue(selection);
                log($"CFC_BUILDING_IH_CONTEXT type={selection?.GetType().FullName} singleUse={singleUse} noCost={free} objects={(objects as IList)?.Count} selectedId={nativeSelection?.GetInstanceID()} originalId={Piece.GetInstanceID()} itemDrop={(nativeSelection ? (bool)nativeSelection.GetComponent<ItemDrop>() : false)}");
            }
            string[] ResourceKeys(Piece piece) => piece.m_resources.Select(resource => resource?.m_resItem
                ? resource.m_resItem.gameObject.name + ":" + resource.m_resItem.m_itemData.m_shared.m_name + ":" + resource.m_amount + ":" + resource.m_upgraderResource
                : "none").ToArray();
            Check(nativeSelection && nativeSelection.gameObject.name == Piece.gameObject.name &&
                ResourceKeys(nativeSelection).SequenceEqual(ResourceKeys(Piece)) &&
                nativeSelection.m_craftingStation?.m_name == Piece.m_craftingStation?.m_name,
                "The actual menu selection no longer matches the native costs/station");
            // Menu providers may expose their own equivalent prefab instance.
            // Follow the exact selected object that the native click will use.
            Piece = nativeSelection;
            Check(Player.GetSelectedPiece() == Piece && Ghost.GetValue(Player) is GameObject && RightItem(Player) == Hammer,
                $"Native build tool/selection/ghost is incomplete: selected={Player.GetSelectedPiece()?.name}, expected={Piece.name}, ghost={(Ghost.GetValue(Player) as GameObject)?.name}, right={RightItem(Player)?.m_shared.m_name}, sameTool={ReferenceEquals(RightItem(Player), Hammer)}");
            AccessTools.DeclaredField(typeof(Player), "m_maxStamina").SetValue(Player, 100f);
            AccessTools.DeclaredField(typeof(Player), "m_stamina").SetValue(Player, 100f);
            LastTool.SetValue(Player, -9999f);
            Pressed.SetValue(Player, -9999f);
            ChestCatalog.Invalidate();
            Check(ChestAuthority.Ready(Near) && ChestAuthority.Ready(Far), "Native source chests are not ready");
            Check(Plugin.BuildingReady && BuildingContracts.Verify(true), "Building contract is unavailable: " + BuildingContracts.Failure);
            log($"CFC_BUILDING_CONTEXT handles={BuildingExecution.Handles(Player, Piece, true)} place={Player.InPlaceMode()} dead={Player.IsDead()} stamina={Player.GetStamina()} menu={Hud.IsPieceSelectionVisible()} radial={Hud.InRadial()} ghost={((GameObject)Ghost.GetValue(Player)).activeSelf} selected={Player.GetSelectedPiece()?.name} tool={RightItem(Player)?.m_shared.m_name}");
            foreach (var value in UnityEngine.Object.FindObjectsByType<Piece>(FindObjectsSortMode.None)) before.Add(value.GetInstanceID());
        }

        private GameObject Spawn(GameObject prefab, Vector3 position)
        {
            Check(prefab, "Missing native construction prefab");
            var instance = UnityEngine.Object.Instantiate(prefab, position, Quaternion.identity);
            spawned.Add(instance);
            return instance;
        }

        private Container Chest(Vector3 position)
        {
            var chest = Spawn(ZNetScene.instance.GetPrefab("piece_chest_wood"), position).GetComponent<Container>();
            State(chest.gameObject).Set(ZDOVars.s_creator, Player.GetPlayerID());
            chest.m_checkGuardStone = false;
            chest.m_privacy = Container.PrivacySetting.Public;
            chest.GetInventory().RemoveAll();
            return chest;
        }

        internal ItemDrop.ItemData Add(Inventory inventory, int amount, int x, int y, bool cheated = false)
        {
            var item = Input.m_itemData.Clone();
            item.m_dropPrefab = Input.gameObject;
            item.m_stack = amount;
            item.m_worldLevel = (byte)Game.m_worldLevel;
            item.m_cheated = cheated;
            Check((bool)PositionalAdd.Invoke(inventory, new object[] { item, amount, x, y, false }), "Could not seed exact native building stack");
            return inventory.GetItemAt(x, y);
        }

        internal void SynchronizeGhost()
        {
            var ghost = Ghost.GetValue(Player) as GameObject;
            if (ghost)
            {
                ghost.SetActive(GhostVisible); ghost.transform.SetPositionAndRotation(Position, Quaternion.identity);
            }
            Placement.SetValue(Player, Status);
        }

        internal void Click()
        {
            LastTool.SetValue(Player, -9999f);
            Pressed.SetValue(Player, Time.time);
            Update(true);
        }

        internal void Update(bool takeInput)
        {
            NativeCall = true;
            try { BuildingWorkflow.Update.Invoke(Player, new object[] { takeInput, 0.016f }); }
            finally
            {
                NativeCall = false; RecordOutputs(); TerrainModifier.SetTriggerOnPlaced(false);
            }
        }

        internal void ReleaseGrant(bool granted)
        {
            Check(Granted != null, "No callback to release");
            var callback = Granted;
            Granted = null;
            DeferOwnership = false;
            callback(granted);
        }

        internal void Trace(string value) => log(value);

        internal void RecordOutputs()
        {
            foreach (var piece in UnityEngine.Object.FindObjectsByType<Piece>(FindObjectsSortMode.None))
            {
                var view = piece.GetComponent<ZNetView>();
                if (before.Contains(piece.GetInstanceID()) || Outputs.Contains(piece.gameObject) ||
                    Utils.GetPrefabName(piece.gameObject) != Piece.gameObject.name || !view || !view.IsValid()) continue;
                Outputs.Add(piece.gameObject);
                spawned.Add(piece.gameObject);
                var wear = piece.GetComponent<WearNTear>();
                if (wear) wear.enabled = false;
            }
        }

        public void Dispose()
        {
            // This reset addresses only CFC's current building operation. The
            // fixture callback is detached; it cannot recreate a disposed world.
            var execution = typeof(Plugin).Assembly.GetType("CraftFrom.BuildingExecution");
            var reset = execution == null ? null : AccessTools.DeclaredMethod(execution, "Cancel") ?? AccessTools.DeclaredMethod(execution, "Reset");
            reset?.Invoke(null, null);
            Granted = null;
            active = null;
            patches.UnpatchSelf();
            TerrainModifier.SetTriggerOnPlaced(false);
            var ghost = Player ? Ghost.GetValue(Player) as GameObject : null;
            if (ghost) UnityEngine.Object.Destroy(ghost);
            for (int i = spawned.Count - 1; i >= 0; --i)
            {
                var instance = spawned[i];
                if (!instance) continue;
                var view = instance.GetComponent<ZNetView>();
                if (view && view.IsValid()) { view.GetZDO().SetOwner(ZNet.GetUID()); ZNetScene.instance.Destroy(instance); }
                else UnityEngine.Object.Destroy(instance);
            }
            Player.m_localPlayer = oldPlayer;
            Player.m_localPlayerExists = oldLocal;
            ZNet.instance.SetReferencePosition(oldPlayer ? oldPlayer.transform.position : oldReference);
            ZNetScene.instance.enabled = oldScene;
            if (MessageHud.instance) MessageHud.instance.enabled = oldHud;
            ChestCatalog.Invalidate();
        }
    }

    private sealed class FixturePlatform : IDistributionPlatform
    {
        public Platform Platform => new("CFCBuildingTest");
        public ILocalUser LocalUser { get; } = new FixtureUser();
        public IUIProvider UIProvider => null;
        public IPrivilegeProvider PrivilegeProvider => null;
        public IHardwareInfoProvider HardwareInfoProvider => null;
        public IPerformanceCharacteristicsProvider PerformanceCharacteristicsProvider => null;
        public IPLMProvider PLMProvider => null;
        public ISaveDataProvider SaveDataProvider => null;
        public IRelationsProvider RelationsProvider => null;
        public IAchievementManager AchievementManager => null;
        public IMatchmakingProvider MatchmakingProvider => null;
        public IAuthenticationProvider AuthenticationProvider => null;
        public IInputDeviceManager InputDeviceManager => null;
        public IPreferencesProvider PreferencesProvider => null;
        public IActivityProvider ActivityProvider => null;
        public void Update() { }
        public void Dispose() { }
        public void InitializeAsync(PlatformConfiguration configuration, AsyncOperationCompletedHandler completed) => completed?.Invoke(true);
    }

    private sealed class FixtureUser : ILocalUser
    {
        public string DisplayName => "CFC isolated construction fixture";
        public PlatformUserID PlatformUserID => new(new Platform("CFCBuildingTest"), "isolated");
        public bool IsSignedIn => true;
        public string Locale => "en";
        public event SignedInHandler SignedIn { add { } remove { } }
    }

    private static ZDO State(GameObject value) => value.GetComponent<ZNetView>().GetZDO();
    private static byte[] Saved(Container value) => State(value.gameObject).GetByteArray(ZDOVars.s_items).ToArray();
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
