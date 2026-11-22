using HarmonyLib;
using System.Linq;

namespace CraftFrom;

// Slot number and prefab alone cannot distinguish a second batch of the same food.
// Stamp a fresh native insertion once. Subsequent cooking ticks keep that identity.
[HarmonyPatch(typeof(CookingStation), "SetSlot")]
internal static class CookingSlotIdentity
{
    private static readonly int Key = (Plugin.Id + ".cookingBatch").GetStableHashCode();
    internal static long Read(ZDO state, int slot) => state.GetLong(Key + slot);
    internal static bool Installed()
    {
        var patches = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(CookingStation), "SetSlot"));
        const string owner = Plugin.Id + ".Collection";
        return patches?.Prefixes.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == typeof(CookingSlotIdentity)) == true &&
            patches.Postfixes.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == typeof(CookingSlotIdentity));
    }

    [HarmonyPrefix]
    private static void Before(CookingStation __instance, int slot, string itemName, float cookedTime, out ZDO __state)
    {
        __state = null;
        if (cookedTime != 0f || string.IsNullOrEmpty(itemName) || !Plugin.CollectionPatchesReady ||
            !Plugin.BuildingAndProductionEnabled.Value) return;
        var view = ProductionFacilities.View(__instance);
        var state = view && view.IsValid() ? view.GetZDO() : null;
        if (state != null && state.IsOwner() && string.IsNullOrEmpty(state.GetString("slot" + slot))) __state = state;
    }

    [HarmonyPostfix]
    private static void After(int slot, string itemName, ZDO __state, bool __runOriginal)
    {
        if (__state == null || !__runOriginal || !__state.IsOwner() || __state.GetString("slot" + slot) != itemName) return;
        long previous = Read(__state, slot);
        __state.Set(Key + slot, previous == long.MaxValue ? 1L : previous + 1L);
    }
}
