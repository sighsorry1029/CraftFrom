using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CraftFrom;

// Native SpawnItem creates the network object before it applies metadata, effects and stats.
// If a later callback throws, that slot may still be on the rack. Track only objects
// created for that particular manual removal, including a partially spawned bonus.
[HarmonyPatch(typeof(CookingStation), "SpawnItem")]
internal static class CookingDropReceipt
{
    internal static readonly MethodInfo Spawn = AccessTools.DeclaredMethod(typeof(CookingStation), "SpawnItem");
    private static readonly MethodInfo Recorder = AccessTools.DeclaredMethod(typeof(CookingDropReceipt), nameof(RecordCreation));
    private static readonly MethodInfo Observe = AccessTools.DeclaredMethod(typeof(CookingDropReceipt), nameof(ObserveDrop));
    private static readonly List<(GameObject Object, ZDO State, ItemDrop.ItemData Item, int Stack)> drops = new();
    private static CookingStation source;
    private static int sourceSlot;
    private static bool receiving;
    // Null means Harmony has not run this registration's transpiler yet.
    private static bool? foundCreation;
    private static bool Registered =>
        Harmony.GetPatchInfo(Spawn)?.Transpilers.Any(p => p.owner == Plugin.Id + ".Collection" && p.PatchMethod == Recorder) == true;
    internal static bool Available => foundCreation == true && Registered;
    internal static bool RecordsOutputs() => PatchProcessor.GetCurrentInstructions(Spawn).Count(i => i.Calls(Observe)) == 1;

    internal static void Install(Harmony harmony)
    {
        foundCreation = null;
        harmony.CreateClassProcessor(typeof(CookingDropReceipt)).Patch();
    }

    internal static bool AwaitingStartupAccelerator()
    {
        if (foundCreation.HasValue || !Registered) return false;
        var wrapper = AccessTools.DeclaredMethod(typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions"), "UpdateWrapper");
        return wrapper != null && Harmony.GetPatchInfo(wrapper)?.Prefixes.Any(p =>
            p.owner == "org.bepinex.patchers.startupaccelerator.delayed_patcher" &&
            p.PatchMethod.Name == "SkipUpdates" &&
            p.PatchMethod.DeclaringType?.FullName == "StartupAccelerator.StartupAccelerator+InterceptChainloader") == true;
    }

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> RecordCreation(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.ToList();
        var indices = Enumerable.Range(0, codes.Count).Where(i => IsItemInstantiation(codes[i])).ToArray();
        foundCreation = indices.Length == 1;
        if (foundCreation.Value)
        {
            codes.InsertRange(indices[0] + 1, new[] {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, Observe)
            });
        }
        return codes;
    }

    private static bool IsItemInstantiation(CodeInstruction code)
    {
        if (code.opcode != OpCodes.Call || code.operand is not MethodInfo method || method.DeclaringType != typeof(Object) ||
            method.Name != nameof(Object.Instantiate) || method.ReturnType != typeof(GameObject)) return false;
        var parameters = method.GetParameters();
        return parameters.Length == 3 && parameters[0].ParameterType == typeof(GameObject) &&
            parameters[1].ParameterType == typeof(Vector3) && parameters[2].ParameterType == typeof(Quaternion);
    }

    internal static void Begin(CookingStation station, int slot)
    {
        drops.Clear();
        source = station;
        sourceSlot = slot;
        receiving = false;
    }

    internal static void Receiving(CookingStation station, int slot) =>
        receiving = ReferenceEquals(source, station) && sourceSlot == slot;

    private static GameObject ObserveDrop(GameObject created, CookingStation station, int slot)
    {
        if (receiving && ReferenceEquals(station, source) && slot == sourceSlot && created)
        {
            var view = created.GetComponent<ZNetView>();
            var item = created.GetComponent<ItemDrop>()?.m_itemData;
            drops.Add((created, view ? view.GetZDO() : null, item, item?.m_stack ?? 0));
        }
        return created;
    }

    internal static void Finish(bool restoreDrops, CookingStation station, int slot)
    {
        try
        {
            if (!restoreDrops || !ReferenceEquals(station, source) || slot != sourceSlot || drops.Count == 0) return;
            // Roll back only if every output is still the very same live, locally owned
            // world stack. Ownership transfers, merges and pickups belong to their own path.
            var scene = ZNetScene.instance;
            foreach (var drop in drops)
            {
                var view = drop.Object ? drop.Object.GetComponent<ZNetView>() : null;
                if (!scene || !view || drop.State == null || !ReferenceEquals(view.GetZDO(), drop.State) ||
                    !drop.State.IsOwner() || scene.FindInstance(drop.State.m_uid) != drop.Object ||
                    drop.Item == null || !ReferenceEquals(drop.Object.GetComponent<ItemDrop>()?.m_itemData, drop.Item) ||
                    drop.Item.m_stack != drop.Stack)
                {
                    Plugin.Log?.LogWarning("Interrupted cooking collection: an output already changed; stopping recovery.");
                    return;
                }
            }
            foreach (var drop in drops) scene.Destroy(drop.Object);
        }
        finally
        {
            receiving = false;
            source = null;
            drops.Clear();
        }
    }
}
