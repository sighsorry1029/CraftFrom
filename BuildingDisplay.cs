using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace CraftFrom;

internal static class BuildingDisplay
{
    [ThreadStatic] private static int hudDepth;
    [ThreadStatic] private static Piece selected;
    [ThreadStatic] private static int requirementsDepth;
    [ThreadStatic] private static int nativeOnlyDepth;
    [ThreadStatic] private static Query query;
    private readonly struct Query
    {
        internal readonly Player Player;
        internal readonly Piece Piece;
        internal readonly int Depth;
        internal Query(Player player, Piece piece, int depth) { Player = player; Piece = piece; Depth = depth; }
    }
    private readonly struct RequirementScope
    {
        internal readonly int Previous;
        internal readonly bool Entered;
        internal RequirementScope(int previous) { Previous = previous; Entered = true; }
    }
    private static long listedRevision = -1;
    private static float nextRefresh;
    private static bool loggedFailure;
    private static BuildUi buttonUi;
    private static Player buttonPlayer;
    private static bool buttonsEnabled;
    private static long buttonRevision = -1;
    private static float nextButtonRefresh;
    private static readonly AccessTools.FieldRef<BuildUi, List<BuildUiPieceButton>> PieceButtons =
        AccessTools.FieldRefAccess<BuildUi, List<BuildUiPieceButton>>("m_pieceButtons");
    private static readonly ConditionalWeakTable<Transform, TMP_Text> Labels = new();
    private static readonly ConditionalWeakTable<Transform, TMP_Text>.CreateValueCallback FindLabel =
        root => root.Find("res_amount").GetComponent<TMP_Text>();

    internal static void Reset()
    {
        hudDepth = 0;
        selected = null;
        requirementsDepth = nativeOnlyDepth = 0;
        query = default;
        listedRevision = -1;
        nextRefresh = 0f;
        loggedFailure = false;
        buttonUi = null;
        buttonPlayer = null;
        buttonsEnabled = false;
        buttonRevision = -1;
        nextButtonRefresh = 0f;
        BuildingPlanner.Reset();
    }

    private static void Failed(Exception error)
    {
        if (loggedFailure) return;
        loggedFailure = true;
        Plugin.Log?.LogWarning($"Building material display could not be updated: {error.GetBaseException().Message}");
    }

    [HarmonyPatch]
    private static class HudScope
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Hud), "UpdatePieceBuildStatus");
            yield return AccessTools.DeclaredMethod(typeof(Hud), "UpdatePieceBuildStatusAll");
            yield return AccessTools.DeclaredMethod(typeof(BuildUiPieceButton), nameof(BuildUiPieceButton.UpdateRequirements));
        }

        private static void Prefix(out int __state) { __state = hudDepth; ++hudDepth; }
        private static void Finalizer(int __state) => hudDepth = __state;
    }

    [HarmonyPatch(typeof(BuildUi), "Update")]
    private static class RefreshButtons
    {
        private static void Postfix(BuildUi __instance)
        {
            var player = Player.m_localPlayer;
            if (!player || !__instance.isActiveAndEnabled || !player.InPlaceMode()) return;
            try
            {
                bool enabled = Plugin.BuildingReady && Plugin.BuildingAndProductionEnabled.Value;
                bool changed = !ReferenceEquals(buttonUi, __instance) || !ReferenceEquals(buttonPlayer, player) || buttonsEnabled != enabled;
                if (!enabled && !buttonsEnabled) return;
                if (enabled)
                    using (ChestAuthority.ReadOnlyQuery()) ChestCatalog.Nearby(player, player);
                if (!changed && (buttonRevision == ChestCatalog.Revision || Time.unscaledTime < nextButtonRefresh)) return;
                buttonUi = __instance;
                buttonPlayer = player;
                buttonsEnabled = enabled;
                buttonRevision = ChestCatalog.Revision;
                nextButtonRefresh = Time.unscaledTime + 0.25f;
                // Refresh the existing modern search/tag buttons. Rebuilding the
                // whole menu would reset focus/selection and allocate its pool.
                foreach (var button in PieceButtons(__instance))
                    if (button && button.gameObject.activeInHierarchy) button.UpdateRequirements();
            }
            catch (Exception error) { Failed(error); }
        }
    }

    [HarmonyPatch(typeof(Hud), "SetupPieceInfo")]
    private static class SelectionScope
    {
        private static void Prefix(Piece piece, out Piece __state) { __state = selected; selected = piece; }
        private static void Finalizer(Piece __state) => selected = __state;
    }

    [HarmonyPatch(typeof(Hud), "UpdatePieceList")]
    private static class RefreshList
    {
        private static void Prefix(Player player, ref bool updateAllBuildStatuses)
        {
            if (!Plugin.BuildingReady || player != Player.m_localPlayer || !player) return;
            try
            {
                if (!Plugin.BuildingAndProductionEnabled.Value)
                {
                    if (listedRevision != -1) updateAllBuildStatuses = true;
                    listedRevision = -1;
                    return;
                }
                using (ChestAuthority.ReadOnlyQuery()) ChestCatalog.Nearby(player, player);
                if (listedRevision == ChestCatalog.Revision || Time.unscaledTime < nextRefresh) return;
                listedRevision = ChestCatalog.Revision;
                nextRefresh = Time.unscaledTime + 0.25f;
                updateAllBuildStatuses = true;
            }
            catch (Exception error) { Failed(error); }
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.HaveRequirements), typeof(Piece), typeof(Player.RequirementMode))]
    private static class Requirements
    {
        // The actual sorted position is checked before arming a runtime query.
        // A nested requirements call never inherits the outer call's materials.
        [HarmonyPrefix, HarmonyPriority(int.MaxValue)]
        private static void Prefix(out RequirementScope __state)
        { __state = new RequirementScope(requirementsDepth); ++requirementsDepth; }

        [HarmonyFinalizer, HarmonyPriority(int.MinValue)]
        private static void Finalizer(RequirementScope __state)
        {
            if (!__state.Entered) return;
            // Retire this call's authorization before restoring its depth. A
            // foreign finalizer may run after us and query the same piece again;
            // it must not inherit the completed call's shared/paid material scope.
            if (query.Depth == __state.Previous + 1) query = default;
            requirementsDepth = __state.Previous;
        }

        // Preserve the original call. Groundwork can subsequently wrap it for its
        // own planting scope without CraftFrom counting the same material a second time.
        [HarmonyBefore("sighsorry.Groundwork")]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var count = AccessTools.DeclaredMethod(typeof(Inventory), nameof(Inventory.CountItems),
                new[] { typeof(string), typeof(int), typeof(bool) });
            if (code.Count(i => i.Calls(count)) != 1)
                throw new NotSupportedException("Vanilla building material-count call changed.");
            foreach (var instruction in code)
            {
                yield return instruction;
                if (!instruction.Calls(count)) continue;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BuildingDisplay), nameof(CountForBuilding)));
            }
        }
    }

    internal static bool OwnsRow(Player p, Piece.Requirement row) => selected && BuildingExecution.Handles(p, selected) && Array.IndexOf(selected.m_resources,row) >= 0;

    internal static bool TryQuote(Player player, Piece piece, int index, out int available, out int needed, out bool affordable)
    {
        available = needed = 0;
        affordable = false;
        if (!BuildingExecution.Handles(player, piece) || (uint)index >= piece.m_resources.Length) return false;
        // PoV applies its discounted bill temporarily in SetupPieceInfo. An external
        // HUD drawing outside that scope needs the same effective bill exactly once.
        var bill = selected == piece ? piece.m_resources : PathOfValheiman.BuildCosts(player, piece);
        if (bill == null || (uint)index >= bill.Length || bill[index]?.m_resItem == null) return false;
        needed = bill[index].GetAmount(0);
        available = BuildingPlanner.Count(player, bill[index], piece);
        affordable = available >= BuildingPlanner.Required(piece, bill[index], bill);
        return needed > 0;
    }

    internal static bool UsesShared(Player player, Piece piece, Player.RequirementMode mode) =>
        mode == Player.RequirementMode.CanBuild && nativeOnlyDepth == 0 &&
        (hudDepth > 0 || query.Player == player && query.Piece == piece && query.Depth == requirementsDepth && query.Depth > 0) &&
        BuildingExecution.Handles(player, piece);

    internal static int CountForBuilding(int original, Player player, Piece piece, Player.RequirementMode mode)
    {
        bool forPlacement = query.Player == player && query.Piece == piece && query.Depth == requirementsDepth && query.Depth > 0;
        if (nativeOnlyDepth != 0 || mode != Player.RequirementMode.CanBuild || hudDepth == 0 && !forPlacement ||
            !BuildingExecution.Handles(player, piece)) return original;
        try { return forPlacement && BuildingExecution.HasPaidRequirements(player, piece) || BuildingPlanner.CanBuild(player, piece) ? int.MaxValue : 0; }
        catch (Exception error) { Failed(error); return 0; }
    }

    // Used only at the native UpdatePlacement call site and at CraftFrom's own
    // post-debit validation. The entire placement frame is never a count scope.
    internal static bool CheckForPlacement(Player player, Piece piece, Player.RequirementMode mode)
    {
        if (mode != Player.RequirementMode.CanBuild || !BuildingExecution.Handles(player, piece, true))
            return CheckNative(player, piece, mode);
        var previous = query;
        query = new Query(player, piece, requirementsDepth + 1);
        try { return player.HaveRequirements(piece, mode); }
        finally { query = previous; }
    }

    internal static bool CheckNative(Player player, Piece piece, Player.RequirementMode mode)
    {
        ++nativeOnlyDepth;
        try { return player.HaveRequirements(piece, mode); }
        finally { --nativeOnlyDepth; }
    }

    [HarmonyPatch(typeof(InventoryGui), nameof(InventoryGui.SetupRequirement))]
    private static class RequirementRow
    {
        private static void Postfix(bool __result, Transform elementRoot, Piece.Requirement req, Player player,
            int quality, int craftMultiplier)
        {
            if (!__result || !selected || quality != 0 || req == null || !req.m_resItem ||
                !BuildingExecution.Handles(player, selected) || Array.IndexOf(selected.m_resources, req) < 0) return;
            try
            {
                int needed = req.GetAmount(quality) * craftMultiplier;
                if (needed <= 0) return;
                int available = BuildingPlanner.Count(player, req, selected);
                var label = Labels.GetValue(elementRoot, FindLabel);
                label.SetText("{0}/{1}", available, needed);
                // Each row still shows its own price. Repeated rows share the
                // same stock, so their combined cost determines affordability.
                long totalRequired = BuildingPlanner.Required(selected, req) * craftMultiplier;
                label.color = available < totalRequired && Mathf.Sin(Time.time * 10f) > 0f ? Color.red : Color.white;
            }
            catch (Exception error) { Failed(error); }
        }
    }
}

public static partial class API
{
    public static bool TryGetBuildingRequirement(Player player, Piece piece, int requirementIndex, out int available, out int needed, out bool affordable) =>
        BuildingDisplay.TryQuote(player, piece, requirementIndex, out available, out needed, out affordable);
}
