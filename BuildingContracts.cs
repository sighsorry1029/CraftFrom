using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// Validate CraftFrom's scoped material query, payment and output boundaries.
// Foreign patches are allowed by default. Their names, versions and helper
// bodies are not an admission contract; only CraftFrom's composed path is checked.
// Metadata is checked again at an action boundary; transformed IL is inspected
// only when the actual patch graph changes. No mod version/MVID/hash lock is used.
internal static class BuildingContracts
{
    private const string Owner = Plugin.Id + ".Building";
    private const string FineDining = "sighsorry.FineDining";
    private enum Kind { Prefix, Postfix, Transpiler, Finalizer, ILManipulator }
    private static readonly MethodInfo Update = AccessTools.DeclaredMethod(typeof(Player), "UpdatePlacement");
    private static readonly MethodInfo TryPlace = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.TryPlacePiece));
    private static readonly MethodInfo Place = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.PlacePiece));
    private static readonly MethodInfo AvailablePieces = AccessTools.DeclaredMethod(typeof(Player), "UpdateAvailablePiecesList");
    private static readonly MethodInfo Requirements = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.HaveRequirements),
        new[] { typeof(Piece), typeof(Player.RequirementMode) });
    private static readonly MethodInfo[] Targets = { Update, TryPlace, Place, Requirements, AvailablePieces };
    private static readonly Required[] RequiredPatches =
    {
        new(Update, typeof(BuildingExecution), "EnterPlacement", Kind.Prefix),
        new(Update, typeof(BuildingExecution), "LeavePlacement", Kind.Finalizer),
        new(Update, typeof(BuildingExecution), "PlacementCalls", Kind.Transpiler),
        new(TryPlace, typeof(BuildingExecution), "Provenance", Kind.Transpiler),
        new(Place, typeof(BuildingExecution), "GuardPlacement", Kind.Prefix),
        new(Place, typeof(BuildingExecution), "Receipt", Kind.Transpiler),
        new(Place, typeof(BuildingExecution), "InfinitySelectionGuard", Kind.Transpiler),
        new(AvailablePieces, typeof(BuildingExecution), "InventoryPreview", Kind.Transpiler),
        new(Requirements, typeof(BuildingDisplay).GetNestedType("Requirements", BindingFlags.NonPublic), "Prefix", Kind.Prefix),
        new(Requirements, typeof(BuildingDisplay).GetNestedType("Requirements", BindingFlags.NonPublic), "Finalizer", Kind.Finalizer),
        new(Requirements, typeof(BuildingDisplay).GetNestedType("Requirements", BindingFlags.NonPublic), "Transpiler", Kind.Transpiler)
    };
    private static List<Entry> verifiedGraph;
    private static bool result;
    private static float expires = float.NegativeInfinity;
    private static string warned;
    internal static string Failure { get; private set; }

    private readonly struct Required
    {
        internal readonly MethodInfo Target, Method;
        internal readonly Kind Kind;
        internal Required(MethodInfo target, Type type, string name, Kind kind)
        { Target = target; Method = type == null ? null : AccessTools.DeclaredMethod(type, name); Kind = kind; }
    }

    private readonly struct Entry
    {
        internal readonly MethodInfo Target, Method;
        internal readonly string Owner, Before, After;
        internal readonly int Priority, Index;
        internal readonly Kind Kind;
        internal Entry(MethodInfo target, Patch patch, Kind kind)
        {
            Target = target; Method = patch.PatchMethod; Owner = patch.owner; Kind = kind;
            Priority = patch.priority; Index = patch.index;
            Before = string.Join("|", patch.before ?? Array.Empty<string>());
            After = string.Join("|", patch.after ?? Array.Empty<string>());
        }
        internal bool Same(Entry other) => Target == other.Target && Method == other.Method && Owner == other.Owner &&
            Kind == other.Kind && Priority == other.Priority && Index == other.Index && Before == other.Before && After == other.After;
    }

    internal static bool Verify(bool recheck = false)
    {
        if (!recheck && Time.unscaledTime < expires) return result;
        expires = Time.unscaledTime + 1f;
        try
        {
            var graph = Collect();
            foreach (var required in RequiredPatches)
                if (required.Target == null || required.Method == null || graph.Count(p => p.Target == required.Target &&
                    p.Method == required.Method && p.Kind == required.Kind && p.Owner == Owner) != 1)
                    throw new NotSupportedException($"Required building hook is missing: {required.Method?.Name ?? "unknown"}.");

            if (verifiedGraph == null || graph.Count != verifiedGraph.Count ||
                graph.Where((entry, index) => !entry.Same(verifiedGraph[index])).Any())
            {
                CheckInstructions();
                var scope = RequiredPatches.Single(p => p.Target == Requirements && p.Kind == Kind.Prefix).Method;
                var order = PatchProcessor.GetSortedPatchMethods(Requirements, Harmony.GetPatchInfo(Requirements).Prefixes.ToArray());
                if (order.FirstOrDefault() != scope)
                    throw new NotSupportedException("The material-query depth guard must run before other requirements prefixes.");
                verifiedGraph = graph;
            }
            Failure = null;
            warned = null;
            return result = true;
        }
        catch (Exception error)
        {
            Failure = error.GetBaseException().Message;
            if (warned != Failure)
            {
                warned = Failure;
                Plugin.Log?.LogWarning("Nearby-chest building suspended: " + Failure + " Existing crafting and native building remain available.");
            }
            return result = false;
        }
    }

    private static List<Entry> Collect()
    {
        var result = new List<Entry>();
        foreach (var target in Targets)
        {
            if (target == null) throw new MissingMethodException("A native building method is unavailable.");
            var patches = Harmony.GetPatchInfo(target);
            if (patches == null) continue;
            result.AddRange(patches.Prefixes.Select(p => new Entry(target, p, Kind.Prefix)));
            result.AddRange(patches.Postfixes.Select(p => new Entry(target, p, Kind.Postfix)));
            result.AddRange(patches.Transpilers.Select(p => new Entry(target, p, Kind.Transpiler)));
            result.AddRange(patches.Finalizers.Select(p => new Entry(target, p, Kind.Finalizer)));
            result.AddRange(patches.ILManipulators.Select(p => new Entry(target, p, Kind.ILManipulator)));
        }
        return result;
    }

    private static void CheckInstructions()
    {
        MethodInfo Helper(Type type, string name) => AccessTools.DeclaredMethod(type, name);
        void Exactly(List<CodeInstruction> code, MethodInfo method, int count)
        {
            if (method == null || code.Count(i => i.Calls(method)) != count)
                throw new NotSupportedException("Active building call shape changed: " + method?.Name + ".");
        }
        var update = PatchProcessor.GetCurrentInstructions(Update);
        var query = Helper(typeof(BuildingDisplay), "CheckForPlacement");
        var build = Helper(typeof(BuildingExecution), "TryBuild");
        var consume = Helper(typeof(BuildingExecution), "Consume");
        Exactly(update, query, 1);
        Exactly(update, build, 1);
        Exactly(update, consume, 1);
        Exactly(update, TryPlace, 0);
        Exactly(update, Helper(typeof(Player), nameof(Player.ConsumeResources)), 0);
        int queryIndex = update.FindIndex(i => i.Calls(query));
        if (!BuildingExecution.IsPlacementQuery(update, queryIndex, build) ||
            update.FindIndex(i => i.Calls(consume)) <= update.FindIndex(i => i.Calls(build)))
            throw new NotSupportedException("The scoped material query no longer directly guards its paid placement.");

        var available = PatchProcessor.GetCurrentInstructions(AvailablePieces);
        Exactly(available, Helper(typeof(BuildingExecution), "RefreshAfterInventoryChange"), 1);
        Exactly(available, Helper(typeof(Player), "SetupPlacementGhost"), 0);

        var placement = PatchProcessor.GetCurrentInstructions(Place);
        if (BuildingInfinityHammer.HasUnwrappedPrefabCallback(placement))
            throw new NotSupportedException("The active Infinity Hammer prefab callback is unavailable to CraftFrom's initialization cleanup adapter.");
        var receipt = Helper(typeof(BuildingExecution), "RecordCreation");
        Exactly(placement, receipt, 1);
        var creations = placement.Select((instruction, index) => (instruction, index)).Where(pair =>
            pair.instruction.operand is MethodInfo method && method.DeclaringType == typeof(UnityEngine.Object) &&
            method.Name == nameof(UnityEngine.Object.Instantiate) && method.IsGenericMethod &&
            method.GetGenericArguments().SequenceEqual(new[] { typeof(GameObject) }) &&
            method.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion) })).ToArray();
        int recorded = placement.FindIndex(i => i.Calls(receipt));
        int creator = placement.FindIndex(i => i.operand is MethodInfo m && m.DeclaringType == typeof(Piece) && m.Name == nameof(Piece.SetCreator));
        if (creations.Length != 1 || recorded <= creations[0].index || creator <= recorded)
            throw new NotSupportedException("The creation receipt no longer precedes native creator/effect callbacks.");

        var tryPlace = PatchProcessor.GetCurrentInstructions(TryPlace);
        Exactly(tryPlace, Helper(typeof(BuildingExecution), "IncludeCheated"), 1);
        Exactly(tryPlace, Place, 1);
        var requirements = PatchProcessor.GetCurrentInstructions(Requirements);
        var count = Helper(typeof(BuildingDisplay), "CountForBuilding");
        Exactly(requirements, count, 1);
        // Other mods may wrap the input count. The required CraftFrom adapter still
        // supplies its own scoped plan, so their helper identity is irrelevant.
    }

    // Vanilla PlacePiece invokes MakePiece only on the cloned root ItemDrop.
    // FineDining captures that item's ingredient timers from the backpack before
    // vanilla payment. CraftFrom's earlier exact-source debit would invalidate that
    // capture, so keep just these placed-item pieces on the native bag path.
    internal static bool AllowsPiece(Piece piece) => !piece || !piece.GetComponent<ItemDrop>() ||
        !Chainloader.PluginInfos.ContainsKey(FineDining);

    internal static void Reset()
    {
        verifiedGraph = null;
        result = false;
        expires = float.NegativeInfinity;
        warned = Failure = null;
        BuildingInfinityHammer.Reset();
    }
}
