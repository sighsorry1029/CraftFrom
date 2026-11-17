using System;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// Groundwork already owns material payment for mass/grid planting. This only
// routes the native UpdatePlacement call site; it does not intercept its direct
// PlacePiece calls or change Groundwork's planting/terrain patches.
internal static class BuildingRouting
{
    private const string GroundworkId = "sighsorry.Groundwork";
    private const float PatchCacheSeconds = 1f;
    private delegate bool TryPlanting(Piece piece, out float spacing);
    private static object provider;
    private static Assembly assembly;
    private static Func<Player, Piece, bool> shared, povOwns;
    private static Func<bool> validate;
    private static Func<Piece, bool> blocked;
    private static TryPlanting planting;
    private static FieldInfo pending, pendingPlayer, placing;
    private static MethodInfo requirementsPatch, creationPatch, interceptPatch;
    private static bool bound, patchesReady, warned;
    private static float patchExpires;
    private static readonly MethodInfo Requirements = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.HaveRequirements),
        new[] { typeof(Piece), typeof(Player.RequirementMode) });
    private static readonly MethodInfo Place = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.PlacePiece));
    private static readonly MethodInfo TryPlace = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.TryPlacePiece));

    internal static bool Delegated(Player player, Piece piece, bool recheck = false)
    {
        if (!player || !piece || player != Player.m_localPlayer) return false;
        if (!Chainloader.PluginInfos.TryGetValue(GroundworkId, out var info))
        {
            Reset();
            return false;
        }
        var instance = info.Instance;
        if (!ReferenceEquals(provider, instance))
        {
            Reset();
            provider = instance;
            if (instance)
            {
                try { Bind(instance.GetType().Assembly); }
                catch (Exception error) { Warn(error.GetBaseException().Message); }
            }
        }

        bool risky = piece.GetComponentInChildren<Plant>(true) || piece.GetComponentInChildren<Pickable>(true);
        if (!instance || !bound) return risky;
        try
        {
            // Groundwork denies any second click by this actor while its batch
            // awaits authority/completion, even if the selected piece changed.
            object batch = pending.GetValue(null);
            if (batch != null && ReferenceEquals(pendingPlayer.GetValue(batch), player)) return true;
            risky |= planting(piece, out _);
            if (blocked(piece) || povOwns(player, piece)) return true;
            if (risky && (bool)placing.GetValue(null)) return true;
            if (!risky) return false;

            if (recheck || Time.unscaledTime >= patchExpires)
            {
                patchesReady = HasPatch(Requirements, requirementsPatch, true) &&
                    HasPatch(Place, creationPatch, true) && HasPatch(TryPlace, interceptPatch, false);
                patchExpires = Time.unscaledTime + PatchCacheSeconds;
            }
            if (!validate() || !patchesReady)
            {
                Warn("the material adapter or its required planting patches are unavailable");
                return true;
            }

            // Normal single Plant placement (no grid/mass mode) remains available
            // to generic building. GW cultivated Pickables/grid/batches delegate.
            return shared(player, piece);
        }
        catch (Exception error)
        {
            Warn(error.GetBaseException().Message);
            // An unknown planting contract must not promise chest materials and
            // then hand a potentially multi-output placement to generic payment.
            return risky;
        }
    }

    private static void Bind(Assembly source)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        MethodInfo Method(string type, string name, Type result, params Type[] arguments)
        {
            var method = source.GetType(type, true).GetMethod(name, flags, null, arguments, null);
            if (method == null || method.IsGenericMethod || method.ReturnType != result)
                throw new MissingMethodException(type, name);
            return method;
        }
        var mass = source.GetType("Groundwork.MassPlantingSystem", true);
        shared = (Func<Player, Piece, bool>)Method(mass.FullName, "UsesSharedMaterials", typeof(bool), typeof(Player), typeof(Piece))
            .CreateDelegate(typeof(Func<Player, Piece, bool>));
        validate = (Func<bool>)Method("Groundwork.CraftFromCompatSystem", "ValidateContract", typeof(bool))
            .CreateDelegate(typeof(Func<bool>));
        planting = (TryPlanting)Method("Groundwork.CultivationSystem", "TryGetPlanting", typeof(bool), typeof(Piece), typeof(float).MakeByRefType())
            .CreateDelegate(typeof(TryPlanting));
        blocked = (Func<Piece, bool>)Method("Groundwork.CultivationSystem", "BlocksPlacement", typeof(bool), typeof(Piece))
            .CreateDelegate(typeof(Func<Piece, bool>));
        povOwns = (Func<Player, Piece, bool>)Method("Groundwork.PathOfValheimanCompatSystem", "OwnsPlanting", typeof(bool), typeof(Player), typeof(Piece))
            .CreateDelegate(typeof(Func<Player, Piece, bool>));
        pending = mass.GetField("_sharedPlantingBatch", flags);
        placing = mass.GetField("_placingBatch", flags);
        pendingPlayer = pending?.FieldType.GetField("Player", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (pending == null || placing?.FieldType != typeof(bool) || pendingPlayer?.FieldType != typeof(Player))
            throw new MissingFieldException("Groundwork planting operation context changed.");
        var adapter = source.GetType("Groundwork.CraftFromCompatSystem", true);
        requirementsPatch = adapter.GetMethod("RequirementsTranspiler", flags);
        creationPatch = adapter.GetMethod("PlacePieceTranspiler", flags);
        interceptPatch = Method("Groundwork.PlayerTryPlacePieceGroundworkPatch", "Prefix", typeof(bool),
            typeof(Player), typeof(Piece), typeof(bool).MakeByRefType());
        if (requirementsPatch == null || creationPatch == null)
            throw new MissingMethodException("Groundwork planting payment hooks changed.");
        assembly = source;
        patchExpires = float.NegativeInfinity;
        bound = true;
    }

    private static bool HasPatch(MethodInfo target, MethodInfo expected, bool transpiler)
    {
        var patches = Harmony.GetPatchInfo(target);
        var selected = transpiler ? patches?.Transpilers : patches?.Prefixes;
        return selected != null && selected.Any(p => p.owner == GroundworkId && p.PatchMethod == expected &&
            p.PatchMethod.DeclaringType?.Assembly == assembly);
    }

    private static void Warn(string reason)
    {
        if (warned) return;
        warned = true;
        Plugin.Log?.LogWarning($"Generic chest-funded planting deferred to Groundwork: {reason}. Ordinary building remains available.");
    }

    internal static void Reset()
    {
        provider = null;
        assembly = null;
        shared = null;
        povOwns = null;
        validate = null;
        blocked = null;
        planting = null;
        pending = pendingPlayer = placing = null;
        requirementsPatch = creationPatch = interceptPatch = null;
        bound = patchesReady = warned = false;
        patchExpires = float.NegativeInfinity;
    }
}
