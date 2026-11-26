using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// IH owns permissions, free construction, input and special selections. CraftFrom
// reads that live policy and binds only the APIs its own payment cleanup uses.
// Foreign patch lists and helper bodies are deliberately not audited.
internal static class BuildingInfinityHammer
{
    private const string Id = "infinity_hammer";
    private static Assembly routed;
    private static Type baseSelection;
    private static Func<object> selection;
    private static Func<bool> noCost;
    private static FieldInfo singleUse;

    // Installed native IL also uses this callback when CraftFrom is not executing.
    // Clearing a CraftFrom cache must never remove the original IH passthrough.
    private static MethodInfo prefabCallback;
    private static Func<GameObject, Vector3, Quaternion, GameObject> transformPrefab;
    private static bool prefabAdapterPresent, prefabAdapterUnavailable;

    private static Assembly Source() => Chainloader.PluginInfos.TryGetValue(Id, out var info) && info.Instance
        ? info.Instance.GetType().Assembly : null;

    private static bool Signature(MethodInfo method, Type result, params Type[] arguments) => method != null &&
        method.IsStatic && !method.IsGenericMethod && method.ReturnType == result &&
        method.GetParameters().Select(p => p.ParameterType).SequenceEqual(arguments);

    private static void BindRouting(Assembly source)
    {
        if (routed == source) return;
        routed = null;
        baseSelection = source.GetType("InfinityHammer.BaseSelection", true);
        var get = AccessTools.DeclaredMethod(source.GetType("InfinityHammer.Selection", true), "Get");
        var cost = AccessTools.DeclaredMethod(source.GetType("InfinityHammer.Configuration", true), "get_NoResourceCost");
        if (!Signature(get, baseSelection) || !Signature(cost, typeof(bool))) throw Changed("selection/cost query is unavailable");
        singleUse = AccessTools.DeclaredField(baseSelection, "SingleUse");
        if (singleUse == null || singleUse.IsStatic || singleUse.FieldType != typeof(bool)) throw Changed("selection state is unavailable");
        selection = AccessTools.MethodDelegate<Func<object>>(get);
        noCost = AccessTools.MethodDelegate<Func<bool>>(cost);
        routed = source;
    }

    internal static bool Delegated(bool recheck = false)
    {
        var source = Source();
        if (source == null) return false;
        try
        {
            BindRouting(source);
            // Effective IH policy is read on every query, including after payment.
            if (noCost()) return true;
            object current = selection();
            if (current == null || (bool)singleUse.GetValue(current)) return true;
            if (current.GetType() != baseSelection)
            {
                BuildingInfinityHammerObject.Bind(source);
                if (!BuildingInfinityHammerObject.IsOrdinary(current)) return true;
            }
            if (prefabAdapterUnavailable) return true;
            // No callback means IH did not prepare a ZDO/undo scope on this path;
            // the presence or absence of a named IH transpiler is irrelevant.
            if (prefabAdapterPresent) BuildingInfinityHammerObject.BindCleanup();
            return false;
        }
        catch
        {
            // Missing direct APIs affect only shared construction in this IH mode.
            // Native/admin placement continues through the unchanged IH callbacks.
            return true;
        }
    }

    internal static bool IsPrefabCallback(MethodInfo method) =>
        method?.DeclaringType?.FullName == "InfinityHammer.Placing" && method.Name == "GetPrefab" &&
        Signature(method, typeof(GameObject), typeof(GameObject), typeof(Vector3), typeof(Quaternion));

    internal static bool TryBindPrefabCallback(MethodInfo method)
    {
        if (!IsPrefabCallback(method)) return false;
        if (prefabCallback == method && transformPrefab != null) return true;
        try
        {
            var callback = AccessTools.MethodDelegate<Func<GameObject, Vector3, Quaternion, GameObject>>(method);
            prefabCallback = method;
            transformPrefab = callback;
            return true;
        }
        catch { return false; }
    }

    // Commit the completed adapter pass, not each yielded instruction. A repeated
    // inspection of already-wrapped IL must not erase a known failed binding.
    internal static void ObservePrefabAdapter(bool rawSeen, bool wrappedSeen, bool failed)
    {
        if (rawSeen)
        {
            prefabAdapterPresent = true;
            prefabAdapterUnavailable = failed;
        }
        else if (wrappedSeen)
        {
            prefabAdapterPresent = true;
            prefabAdapterUnavailable |= transformPrefab == null;
        }
        else
        {
            prefabAdapterPresent = false;
            prefabAdapterUnavailable = false;
        }
    }

    // A later transpiler can reintroduce the actual callback after CraftFrom's adapter.
    // This checks the direct call CraftFrom must wrap, not foreign patch names/bodies.
    internal static bool HasUnwrappedPrefabCallback(IEnumerable<CodeInstruction> code)
    {
        var source = Source();
        return source != null && code.Any(instruction => instruction.operand is MethodInfo method &&
            method.DeclaringType?.Assembly == source && method.DeclaringType.FullName == "InfinityHammer.Placing" &&
            method.Name == "GetPrefab" && instruction.Calls(method));
    }

    internal static GameObject TransformPrefab(GameObject prefab, Vector3 position, Quaternion rotation)
    {
        if (transformPrefab == null && !TryBindPrefabCallback(AccessTools.DeclaredMethod(Source()?.GetType("InfinityHammer.Placing"), "GetPrefab")))
            throw Changed("original prefab callback is unavailable");
        return transformPrefab(prefab, position, rotation);
    }

    private static NotSupportedException Changed(string reason) => new("Infinity Hammer " + reason + ".");

    internal static void Reset()
    {
        routed = null;
        baseSelection = null;
        selection = null;
        noCost = null;
        singleUse = null;
        BuildingInfinityHammerObject.Reset();
        // Preserve callback and adapter availability while their native IL remains
        // installed. A completed transpiler pass updates availability explicitly.
    }
}
