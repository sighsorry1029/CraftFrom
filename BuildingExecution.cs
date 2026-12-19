using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// Only the native UpdatePlacement payment path is extended. Public PlacePiece
// calls made by other integrations retain their own payment/receipt contract.
[HarmonyPatch]
internal static class BuildingExecution
{
    private sealed class Request
    {
        internal Player Player;
        internal ZDOID Character;
        internal Piece Piece;
        internal ItemDrop.ItemData Tool;
        internal GameObject Ghost;
        internal Vector3 Position;
        internal Quaternion Rotation;
        internal string[] Costs;
        internal Container[] Sources;
        internal SourceChoice[] Choices;
        internal Inventory[] Inventories;
        internal float Deadline;
        internal bool Waiting, Ready;
    }

    private sealed class Execution
    {
        internal Request Request;
        internal Piece PlacementTarget;
        internal bool Created, Cheated, PlacementEntered, Paid, MutatingSources, RefreshGhost;
        internal ZDO PreparedZdo;
        internal ZDOID PreparedId;
        internal int? UndoDepth;
    }

    private static readonly AccessTools.FieldRef<Player, GameObject> Ghost = AccessTools.FieldRefAccess<Player, GameObject>("m_placementGhost");
    private static readonly AccessTools.FieldRef<Player, float> Pressed = AccessTools.FieldRefAccess<Player, float>("m_placePressedTime");
    private static readonly Action<Player, bool> UpdateGhost = AccessTools.MethodDelegate<Action<Player, bool>>(
        AccessTools.DeclaredMethod(typeof(Player), "UpdatePlacementGhost"));
    private static readonly Action<Player> SetupGhost = AccessTools.MethodDelegate<Action<Player>>(
        AccessTools.DeclaredMethod(typeof(Player), "SetupPlacementGhost"));
    private static readonly Func<Humanoid, ItemDrop.ItemData> RightItem = AccessTools.MethodDelegate<Func<Humanoid, ItemDrop.ItemData>>(
        AccessTools.DeclaredMethod(typeof(Humanoid), "GetRightItem"));
    private static readonly Action<ZDO, bool> SetCheated = AccessTools.MethodDelegate<Action<ZDO, bool>>(
        AccessTools.DeclaredMethod(typeof(Player).Assembly.GetType("CheatUtils", true), "SetCheated", new[] { typeof(ZDO), typeof(bool) }));
    private static readonly FieldInfo InitZdo = AccessTools.DeclaredField(typeof(ZNetView), "m_initZDO");
    private static readonly Action<ZDOMan, ZDOID> DestroyLocalZdo = AccessTools.MethodDelegate<Action<ZDOMan, ZDOID>>(
        AccessTools.DeclaredMethod(typeof(ZDOMan), "HandleDestroyedZDO", new[] { typeof(ZDOID) }));
    private static Request pending;
    private static Execution executing;
    [ThreadStatic] private static Player context;
    [ThreadStatic] private static Piece paidPiece;
    [ThreadStatic] private static Piece.Requirement[] paidCosts;
    internal static bool IsBusy => pending != null || executing != null;
    internal static bool HasPaidRequirements(Player player, Piece piece) => executing?.Paid == true &&
        executing.Request.Player == player && executing.Request.Piece == piece;

    internal static bool Handles(Player player, Piece piece, bool recheck = false) =>
        PathOfValheiman.CanManage && Plugin.BuildingReady && Plugin.PatchesReady && ZNet.instance &&
        player && player == Player.m_localPlayer && piece && !piece.m_repairPiece && !piece.m_removePiece &&
        !player.NoCostCheat() && ZoneSystem.instance && !ZoneSystem.instance.GetGlobalKey(piece.FreeBuildKey()) &&
        !PathOfValheiman.Packed(player,piece) && BuildingContracts.AllowsPiece(piece) && !BuildingRouting.Delegated(player, piece, recheck) &&
        !BuildingInfinityHammer.Delegated(recheck) && BuildingContracts.Verify(recheck) &&
        piece.m_resources != null && piece.m_resources.Any(r => r?.m_resItem && r.m_amount > 0);

    private static string[] Costs(Piece piece) => piece.m_resources.Select(r => r == null ? "null" :
        (r.m_resItem ? r.m_resItem.GetInstanceID() + ":" + r.m_resItem.m_itemData.m_shared.m_name : "none") +
        ":" + r.m_amount + ":" + r.m_upgraderResource).ToArray();

    private static bool Valid(Request request, bool requireVisible = true) => request.Player && request.Player == Player.m_localPlayer &&
        request.Character == request.Player.GetZDOID() && !request.Player.IsDead() && !request.Player.IsTeleporting() &&
        request.Player.InPlaceMode() && Handles(request.Player, request.Piece) &&
        request.Player.GetSelectedPiece() == request.Piece && ReferenceEquals(RightItem(request.Player), request.Tool) &&
        request.Tool != null && request.Player.GetInventory().ContainsItem(request.Tool) &&
        Ghost(request.Player) == request.Ghost && request.Ghost && (!requireVisible || request.Ghost.activeSelf) &&
        (request.Ghost.transform.position - request.Position).sqrMagnitude < 0.0001f &&
        Quaternion.Angle(request.Ghost.transform.rotation, request.Rotation) < 0.1f &&
        Time.realtimeSinceStartup <= request.Deadline && Costs(request.Piece).SequenceEqual(request.Costs);

    internal static void Cancel()
    {
        var request = pending;
        pending = null;
        if (request?.Waiting == true) ChestAuthority.Cancel();
    }

    internal static void Reset()
    {
        Cancel();
        context = null;
        paidPiece = null;
        paidCosts = null;
        // A synchronous placement cannot be cancelled halfway through its receipt.
        // Its finally block owns cleanup of the execution and inventory snapshots.
    }

    [HarmonyPatch(typeof(Player), "UpdatePlacement"), HarmonyPrefix]
    internal static bool EnterPlacement(Player __instance, bool takeInput, out Player __state)
    {
        __state = context;
        if (context == __instance) return false;
        context = __instance == Player.m_localPlayer ? __instance : null;
        if (__state == null) paidPiece = null;
        var request = pending;
        if (request == null || request.Player != __instance) return true;
        // Cancelling input/UI changes never spends the eventual late grant.
        if (!takeInput || Hud.IsPieceSelectionVisible() || !Valid(request, false)) { Cancel(); return true; }
        if (!request.Ready) return true;
        UpdateGhost(__instance, false);
        if (!Valid(request)) { Cancel(); return true; }
        // Replay just the accepted click through the native stamina/tool/placement
        // checks and success bookkeeping. We never call UpdatePlacement recursively.
        Pressed(__instance) = Time.time;
        return true;
    }

    [HarmonyPatch(typeof(Player), "UpdatePlacement"), HarmonyFinalizer]
    private static void LeavePlacement(Player __state)
    {
        context = __state;
        if (__state == null) paidPiece = null;
    }

    [HarmonyPatch(typeof(Player), "UpdatePlacement"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> PlacementCalls(IEnumerable<CodeInstruction> instructions)
    {
        var tryPlace = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.TryPlacePiece));
        var consume = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.ConsumeResources));
        var requirements = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.HaveRequirements),
            new[] { typeof(Piece), typeof(Player.RequirementMode) });
        var code = instructions.ToList();
        var exitLabels = new HashSet<Label>(code.Where(i => i.opcode == OpCodes.Ret).SelectMany(i => i.labels));
        int queries = 0, placements = 0, payments = 0, exits = 0;
        for (int i = 0; i < code.Count; ++i)
        {
            var instruction = code[i];
            if (instruction.Calls(requirements) && IsPlacementQuery(code, i, tryPlace))
            {
                ++queries;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(BuildingDisplay), nameof(BuildingDisplay.CheckForPlacement));
            }
            else if (instruction.Calls(tryPlace))
            {
                ++placements;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(TryBuild));
            }
            else if (instruction.Calls(consume))
            {
                ++payments;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(Consume));
            }
            yield return instruction;
            if ((instruction.opcode == OpCodes.Leave || instruction.opcode == OpCodes.Leave_S) &&
                instruction.operand is Label target && exitLabels.Contains(target) && i + 1 < code.Count &&
                code[i + 1].blocks.Any(b => b.blockType == ExceptionBlockType.BeginFinallyBlock))
            {
                // This Harmony/MonoMod emitter otherwise replaces a leave just
                // before finally with its own handler-end jump. In UpdatePlacement
                // that falls into the separate "not in build mode" ghost-hide
                // block instead of the original ret. Keep the native leave target.
                ++exits;
                yield return new CodeInstruction(OpCodes.Nop);
            }
        }
        if (queries != 1 || placements != 1 || payments != 1 || exits != 1) throw new NotSupportedException("Native building query/payment/exit calls changed.");
    }

    internal static bool IsPlacementQuery(IReadOnlyList<CodeInstruction> code, int index, MethodInfo placement)
    {
        // Couple the query to the native placement of the same local Piece.
        // Other queries inserted into UpdatePlacement remain inventory-only.
        return index >= 3 && index + 4 < code.Count &&
            code[index - 3].opcode == OpCodes.Ldarg_0 && code[index - 1].opcode == OpCodes.Ldc_I4_0 &&
            (code[index + 1].opcode == OpCodes.Brfalse || code[index + 1].opcode == OpCodes.Brfalse_S) &&
            code[index + 2].opcode == OpCodes.Ldarg_0 && code[index + 4].Calls(placement) &&
            code[index - 2].opcode == code[index + 3].opcode && Equals(code[index - 2].operand, code[index + 3].operand);
    }

    internal static bool TryBuild(Player player, Piece piece)
    {
        if (context != player) return player.TryPlacePiece(piece);
        if (executing != null) return false;
        if (!Handles(player, piece, true))
        {
            bool wasPending = pending != null;
            Cancel();
            // A previous shared click cannot be resumed under a changed mode.
            // For a fresh native/admin action, re-read requirements with CraftFrom's
            // shared counts suspended; preserve its own free/special policy.
            if (wasPending) return false;
            return (player.NoCostCheat() || BuildingDisplay.CheckNative(player, piece, Player.RequirementMode.CanBuild)) && player.TryPlacePiece(piece);
        }
        var request = pending;
        if (request != null && (request.Player != player || request.Piece != piece || !Valid(request)))
        { Cancel(); return false; }
        if (request?.Waiting == true || ChestAuthority.IsBusy) return false;
        if (request == null)
        {
            UpdateGhost(player, false);
            var ghost = Ghost(player);
            if (!ghost) return false;
            var sources = BuildingPlanner.Sources(player);
            var plan = BuildingPlanner.Plan(player, piece, sources);
            if (plan == null) { Missing(player); return false; }
            request = new Request
            {
                Player = player, Character = player.GetZDOID(), Piece = piece, Tool = RightItem(player),
                Ghost = ghost, Position = ghost.transform.position, Rotation = ghost.transform.rotation,
                Costs = Costs(piece), Choices = plan.CaptureChoices(),
                Inventories = plan.Debits.Select(d => d.Inventory).Distinct().ToArray(),
                Sources = sources.Where(c => plan.Debits.Any(d => d.Chest == c)).ToArray(),
                Deadline = Time.realtimeSinceStartup + 8f
            };
            pending = request;
        }
        bool inCall = true, result = false;
        request.Waiting = true;
        request.Ready = false;
        try
        {
            ChestAuthority.Acquire(player, request.Sources, granted =>
            {
                request.Waiting = false;
                if (pending != request) return;
                // Native placement can hide its preview when this click returns
                // false while waiting. Visibility alone is not a changed target.
                // The resumed UpdatePlacement refreshes and strictly validates it
                // before rearming input; no materials/output exist in this callback.
                if (!granted || !Valid(request, inCall)) { pending = null; return; }
                if (!inCall) { request.Ready = true; return; }
                pending = null;
                result = Run(request);
            }, inventories: request.Inventories);
        }
        catch (Exception error)
        {
            if (pending == request) Cancel();
            Plugin.Log.LogWarning("Building request failed: " + error.GetBaseException().Message);
        }
        finally { inCall = false; }
        return result;
    }

    private static bool Run(Request request)
    {
        if (!BuildingContracts.Verify(true) || !Valid(request) || request.Sources.Any(c => !ChestAuthority.Ready(c))) return false;
        var costs = PathOfValheiman.BuildCosts(request.Player, request.Piece);
        var plan = BuildingPlanner.Plan(request.Player, request.Piece, request.Sources, costs);
        if (plan == null || !plan.MatchesChoices(request.Choices)) { Missing(request.Player); return false; }
        var snapshots = MaterialSources.Snapshots(plan.Debits.Select(d => d.Inventory), request.Player);
        var execution = new Execution { Request = request, PlacementTarget = request.Piece, Cheated = plan.Debits.Any(d => d.Item.m_cheated) };
        executing = execution;
        try
        {
            execution.MutatingSources = true;
            foreach (var debit in plan.Debits)
            {
                int remaining = debit.Item.m_stack - debit.Amount;
                if (request.Sources.Any(c => !ChestAuthority.Ready(c)) || debit.Amount <= 0 ||
                    debit.Item.m_stack < debit.Amount || !debit.Inventory.ContainsItem(debit.Item) ||
                    !MaterialSources.Ready(debit.Inventory, debit.Chest) ||
                    !MaterialSources.Remove(debit.Inventory, debit.Item, debit.Amount))
                    throw new InvalidOperationException("Building ingredients changed before payment.");
                if (remaining == 0 ? debit.Inventory.ContainsItem(debit.Item) :
                    !debit.Inventory.ContainsItem(debit.Item) || debit.Item.m_stack != remaining)
                    throw new InvalidOperationException("Building payment did not preserve the expected stack delta.");
                // Persist before any subsequent Ready/Inventory.Load can see an
                // older serialized payload after a non-owner mod's prior write.
                if (debit.Chest) ChestAuthority.Persist(debit.Chest);
            }
            execution.MutatingSources = false;
            execution.Paid = true;
            if (!BuildingContracts.Verify(true) || !Valid(request) || request.Sources.Any(c => !ChestAuthority.Ready(c)) ||
                !BuildingDisplay.CheckForPlacement(request.Player, request.Piece, Player.RequirementMode.CanBuild))
                throw new InvalidOperationException("Building context changed during payment.");
            bool placed = request.Player.TryPlacePiece(request.Piece);
            if (placed && !execution.Created)
                throw new InvalidOperationException("Building returned success without a native creation receipt.");
        }
        catch (Exception error)
        {
            Plugin.Log.LogWarning($"Building interrupted (output created: {execution.Created}). {error.GetBaseException().Message}");
        }
        finally
        {
            try
            {
                if (!execution.Created)
                {
                    try { RemovePreparedObject(execution); }
                    finally { CloseInfinityUndo(execution); }
                    if (request.Sources.Any(c => !ChestAuthority.HasTransactionAuthority(c)))
                        throw new InvalidOperationException("Building rollback lost material authority; refusing an unsafe refund.");
                    execution.MutatingSources = true;
                    InventorySnapshot.RestoreAll(snapshots);
                    foreach (var chest in request.Sources) ChestAuthority.Persist(chest);
                }
                else
                {
                    paidPiece = request.Piece;
                    paidCosts = costs;
                    CloseInfinityUndo(execution);
                }
            }
            finally
            {
                TerrainModifier.SetTriggerOnPlaced(false);
                executing = null;
                // Native inventory notifications already refreshed recipes and
                // piece availability. Recreate the preview once, after placement
                // or refund, instead of destroying its target during our debit.
                if (execution.RefreshGhost && request.Player)
                {
                    FlushGhost(request.Player);
                }
            }
        }
        return execution.Created;
    }

    private static void Consume(Player player, Piece.Requirement[] requirements, int quality, int itemQuality, int multiplier)
    {
        if (context == player && paidPiece && ReferenceEquals(requirements, paidPiece.m_resources))
        {
            paidPiece = null;
            var charged = paidCosts;
            paidCosts = null;
            PathOfValheiman.AfterBuild(player, charged, quality, multiplier);
            return;
        }
        player.ConsumeResources(requirements, quality, itemQuality, multiplier);
    }

    [HarmonyPatch(typeof(Player), nameof(Player.PlacePiece)), HarmonyTranspiler, HarmonyAfter("infinity_hammer")]
    private static IEnumerable<CodeInstruction> InfinitySelectionGuard(IEnumerable<CodeInstruction> instructions)
    {
        bool rawSeen = false, wrappedSeen = false, failed = false;
        var wrapper = AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(InfinityPrefab));
        foreach (var instruction in instructions)
        {
            bool adapt = false, prefab = false;
            if (instruction.operand is MethodInfo method && instruction.Calls(method))
            {
                wrappedSeen |= method == wrapper;
                if (method.DeclaringType?.FullName == "InfinityHammer.Placing" && method.Name == "GetPrefab")
                {
                    rawSeen = true;
                    prefab = true;
                    adapt = BuildingInfinityHammer.IsPrefabCallback(method) && BuildingInfinityHammer.TryBindPrefabCallback(method);
                    failed |= !adapt;
                }
                else if (method.DeclaringType?.FullName == "InfinityHammer.Placing" && method.Name == "Postprocess" && method.IsStatic &&
                    method.ReturnType == typeof(void) && method.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(GameObject) }))
                    adapt = true;
            }
            if (adapt)
            {
                var guard = new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(RequireOrdinarySelection)));
                guard.MoveLabelsFrom(instruction);
                guard.MoveBlocksFrom(instruction);
                yield return guard;
                if (prefab) instruction.operand = wrapper;
            }
            yield return instruction;
        }
        BuildingInfinityHammer.ObservePrefabAdapter(rawSeen, wrappedSeen, failed);
    }

    private static void RequireOrdinarySelection()
    {
        // Awake/IPlaced callbacks may change the active Infinity Hammer selection
        // after the first placement guard. Never run a new selection's output
        // handler against an already paid ordinary piece.
        if (executing != null && BuildingInfinityHammer.Delegated(true))
            throw new InvalidOperationException("Infinity Hammer selection changed during placement.");
    }

    private static GameObject InfinityPrefab(GameObject prefab, Vector3 position, Quaternion rotation)
    {
        var execution = executing;
        if (execution == null) return BuildingInfinityHammer.TransformPrefab(prefab, position, rotation);
        RequireOrdinarySelection();
        if (execution.UndoDepth.HasValue || InitZdo.GetValue(null) != null)
            throw new InvalidOperationException("Another placement already owns initialization state.");
        execution.UndoDepth = BuildingInfinityHammerObject.UndoDepth;
        try { return BuildingInfinityHammer.TransformPrefab(prefab, position, rotation); }
        finally
        {
            // ObjectSelection prepares a real ZDO before native Instantiate.
            // Capture it even if the remaining prefab transform throws; IH's
            // outer finalizer clears the global pointer, but does not delete it.
            execution.PreparedZdo = (ZDO)InitZdo.GetValue(null);
            if (execution.PreparedZdo != null) execution.PreparedId = execution.PreparedZdo.m_uid;
        }
    }

    private static void RemovePreparedObject(Execution execution)
    {
        var prepared = execution.PreparedZdo;
        if (prepared == null) return;
        var id = execution.PreparedId;
        var current = ZDOMan.instance.GetZDO(id);
        if (current == null) { execution.PreparedZdo = null; return; }
        if (!ReferenceEquals(current, prepared) || prepared.m_uid != id || !prepared.IsOwner())
            throw new InvalidOperationException("Uncommitted placement lost its network-object identity or ownership; refusing an unsafe refund.");
        if (ReferenceEquals(InitZdo.GetValue(null), prepared)) InitZdo.SetValue(null, null);
        // Queue the normal remote notification, and use the game's same removal
        // handler now so an uncommitted ZDO cannot respawn before the refund.
        // The handler removes any corresponding scene instance and pool entry.
        ZDOMan.instance.DestroyZDO(prepared);
        DestroyLocalZdo(ZDOMan.instance, id);
        if (ZDOMan.instance.GetZDO(id) != null)
            throw new InvalidOperationException("Uncommitted placement cleanup did not complete; refusing an unsafe refund.");
        execution.PreparedZdo = null;
    }

    private static void CloseInfinityUndo(Execution execution)
    {
        if (!execution.UndoDepth.HasValue) return;
        int before = execution.UndoDepth.Value, current = BuildingInfinityHammerObject.UndoDepth;
        if (current == before + 1) BuildingInfinityHammerObject.EndUndo();
        else if (current != before) throw new InvalidOperationException("Infinity Hammer undo scope changed during placement.");
        execution.UndoDepth = null;
    }

    [HarmonyPatch(typeof(Player), "UpdateAvailablePiecesList"), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> InventoryPreview(IEnumerable<CodeInstruction> instructions)
    {
        var setup = AccessTools.DeclaredMethod(typeof(Player), "SetupPlacementGhost");
        int found = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(setup))
            {
                ++found;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(RefreshAfterInventoryChange));
            }
            yield return instruction;
        }
        if (found != 1) throw new NotSupportedException("Native inventory placement-preview refresh changed.");
    }

    private static void RefreshAfterInventoryChange(Player player)
    {
        var execution = executing;
        if (execution?.MutatingSources == true && execution.Request.Player == player &&
            player.GetSelectedPiece() == execution.Request.Piece && ReferenceEquals(RightItem(player), execution.Request.Tool) &&
            Ghost(player) == execution.Request.Ghost && execution.Request.Ghost)
        {
            execution.RefreshGhost = true;
            return;
        }
        SetupGhost(player);
    }

    private static void FlushGhost(Player player)
    {
        bool networkDisabled = ZNetView.m_forceDisableInit;
        bool terrainDisabled = TerrainOp.m_forceDisableTerrainOps;
        var piece = player.GetSelectedPiece();
        var modifier = piece ? piece.GetComponentInChildren<TerrainModifier>() : null;
        bool modifierEnabled = modifier && modifier.enabled;
        try { SetupGhost(player); }
        catch (Exception error)
        {
            // Native SetupPlacementGhost has no finally around prefab cloning.
            // A failed clone must not disable network/terrain initialization for
            // subsequent objects or leave an unusable partial placement preview.
            if (Ghost(player)) UnityEngine.Object.Destroy(Ghost(player));
            Ghost(player) = null;
            Plugin.Log.LogWarning("Building preview refresh failed: " + error.GetBaseException().Message);
        }
        finally
        {
            ZNetView.m_forceDisableInit = networkDisabled;
            TerrainOp.m_forceDisableTerrainOps = terrainDisabled;
            if (modifier) modifier.enabled = modifierEnabled;
        }
    }

    // Only the object being instantiated changes. Costs, selection, rights and
    // vanilla payment suppression stay tied to the original (possibly repriced) piece.
    internal static void AcceptSoilVariant(Player player, Piece original, Piece variant)
    {
        if (executing is { Paid: true, PlacementEntered: false } execution &&
            execution.Request.Player == player && execution.Request.Piece == original && execution.PlacementTarget == original)
            execution.PlacementTarget = variant;
    }

    private static void GuardPlacement(Player player, Piece piece, Vector3 pos, Quaternion rot)
    {
        var request = executing?.Request;
        if (request == null || request.Player != player) return;
        if (executing.PlacementEntered || !piece || executing.PlacementTarget != piece || !Valid(request) || (pos - request.Position).sqrMagnitude >= 0.0001f ||
            Quaternion.Angle(rot, request.Rotation) >= 0.1f)
            throw new InvalidOperationException("The pending construction target changed before creation.");
        executing.PlacementEntered = true;
    }

    internal static bool IsPieceInstantiation(CodeInstruction instruction) =>
        instruction.operand is MethodInfo method && method.DeclaringType == typeof(UnityEngine.Object) &&
        method.Name == nameof(UnityEngine.Object.Instantiate) && method.IsGenericMethod &&
        method.GetGenericArguments().SequenceEqual(new[] { typeof(GameObject) }) &&
        method.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion) });

    // Preserve Instantiate itself so other receipt adapters can compose with it.
    [HarmonyPatch(typeof(Player), nameof(Player.PlacePiece)), HarmonyTranspiler]
    [HarmonyBefore("sighsorry.Groundwork")]
    private static IEnumerable<CodeInstruction> Receipt(IEnumerable<CodeInstruction> instructions)
    {
        // Check the final arguments after ALL ref prefixes (including PoV), before
        // vanilla enables terrain effects or reads the prefab for Instantiate.
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldarg_1);
        yield return new CodeInstruction(OpCodes.Ldarg_2);
        yield return new CodeInstruction(OpCodes.Ldarg_3);
        yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(GuardPlacement)));
        int found = 0;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (!IsPieceInstantiation(instruction)) continue;
            ++found;
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(RecordCreation)));
        }
        if (found != 1) throw new NotSupportedException("Native building creation contract changed.");
    }

    private static GameObject RecordCreation(GameObject created, Player player, Piece piece)
    {
        if (created && executing is { PlacementEntered: true } execution && execution.Request.Player == player && execution.PlacementTarget == piece)
        {
            // Commit before creator/effects/IPlaced callbacks can fail. A real
            // building must never coexist with refunded construction materials.
            execution.Created = true;
            var state = created.GetComponent<ZNetView>()?.GetZDO();
            if (state != null && execution.Cheated && !PlayerProfile.s_bypassCheatChecks) SetCheated(state, true);
        }
        return created;
    }

    [HarmonyPatch(typeof(Player), nameof(Player.TryPlacePiece)), HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Provenance(IEnumerable<CodeInstruction> instructions)
    {
        var lookup = AccessTools.DeclaredMethod(typeof(Inventory), nameof(Inventory.ItemCheated),
            new[] { typeof(Piece.Requirement[]), typeof(int), typeof(bool) });
        int found = 0;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (!instruction.Calls(lookup)) continue;
            ++found;
            yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BuildingExecution), nameof(IncludeCheated)));
        }
        if (found != 1) throw new NotSupportedException("Native building provenance contract changed.");
    }

    private static bool IncludeCheated(bool original) => original || (executing?.Cheated ?? false);
    private static void Missing(Player player) => player.Message(MessageHud.MessageType.Center, "$msg_missingrequirement");
}
