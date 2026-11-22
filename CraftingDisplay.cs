using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace CraftFrom;

// HaveRequirementItems is also callable by other mods. Expand its meaning only in
// the inventory crafting UI or when vanilla is completing our validated craft.
internal static class CraftingDisplay
{
    private enum Panel { None, List, Selected, Queue }
    private static Panel panel;
    private static Recipe selectedRecipe;
    private static ItemDrop.ItemData selectedUpgrade;
    private static long listedRevision = -1;
    private static float nextRefresh;
    private static readonly Action<InventoryGui, bool> RefreshPanel = (Action<InventoryGui, bool>)
        AccessTools.DeclaredMethod(typeof(InventoryGui), "UpdateCraftingPanel").CreateDelegate(typeof(Action<InventoryGui, bool>));

    private static ItemDrop.ItemData Excluded => panel == Panel.Selected ? selectedUpgrade : null;
    private static bool Free(Player player) => player.NoCostCheat() || ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoCraftCost);

    internal static void Reset()
    {
        panel = Panel.None;
        selectedRecipe = null;
        selectedUpgrade = null;
        listedRevision = -1;
        nextRefresh = 0;
        RecipePlanner.Reset();
    }

    [HarmonyPatch]
    private static class PanelScope
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(InventoryGui), "UpdateRecipeList");
            yield return AccessTools.DeclaredMethod(typeof(InventoryGui), "UpdateRecipe");
            yield return AccessTools.DeclaredMethod(typeof(InventoryGui), "OnCraftPressed");
        }

        private static void Prefix(InventoryGui __instance, MethodBase __originalMethod, out Panel __state)
        {
            __state = panel;
            bool listing = __originalMethod.Name == "UpdateRecipeList";
            panel = listing ? Panel.List : Panel.Selected;
            if (__originalMethod.Name == "OnCraftPressed" || !Player.m_localPlayer) return;
            using (ChestAuthority.ReadOnlyQuery()) ChestCatalog.Nearby(Player.m_localPlayer);
            if (listing) listedRevision = ChestCatalog.Revision;
            else if (listedRevision != ChestCatalog.Revision && Time.unscaledTime >= nextRefresh)
            {
                // Vanilla updates the list when opening the tab or finishing a craft,
                // but not when another player moves stock in a nearby chest.
                nextRefresh = Time.unscaledTime + 0.25f;
                RefreshPanel(__instance, false);
            }
        }

        private static void Finalizer(Panel __state) => panel = __state;
    }

    [HarmonyPatch(typeof(InventoryGui), "SetRecipe")]
    private static class Selection
    {
        private static readonly FieldInfo SelectedField = AccessTools.Field(typeof(InventoryGui), "m_selectedRecipe");
        private static readonly MethodInfo ItemGetter = AccessTools.PropertyGetter(SelectedField.FieldType, "ItemData");
        private static readonly MethodInfo RecipeGetter = AccessTools.PropertyGetter(SelectedField.FieldType, "Recipe");

        private static void Postfix(InventoryGui __instance)
        {
            // RecipeDataPair is a private struct. Read it once when the selection changes.
            var pair = SelectedField.GetValue(__instance);
            selectedRecipe = (Recipe)RecipeGetter.Invoke(pair, null);
            selectedUpgrade = (ItemDrop.ItemData)ItemGetter.Invoke(pair, null);
        }
    }

    internal static bool SharedPanel => OwnsRecipe(selectedRecipe);
    internal static bool OwnsRecipe(Recipe recipe) => PathOfValheiman.Active && recipe &&
        (panel != Panel.Queue || selectedRecipe == recipe) &&
        (CraftExecution.Active?.Recipe == recipe || panel != Panel.None && Player.m_localPlayer && !Free(Player.m_localPlayer)) &&
        PathOfValheiman.NormalCraft(recipe, recipe == selectedRecipe ? Excluded : null);

    private static bool TryPlan(Player player, Recipe recipe, int quality, int multiplier, out CraftPlan plan)
    {
        if (panel == Panel.Queue && (player != Player.m_localPlayer || recipe != selectedRecipe)) { plan = null; return false; }
        if (!PathOfValheiman.CanManage || !PathOfValheiman.NormalCraft(recipe,recipe == selectedRecipe ? Excluded : null)) { plan = null; return false; }
        plan = CraftExecution.Active;
        if (panel != Panel.List && plan != null && ReferenceEquals(plan.Player, player) &&
            ReferenceEquals(plan.Recipe, recipe) && plan.Quality == quality && plan.Multiplier == multiplier) return true;
        if (plan != null && plan.Player == player && plan.Recipe == recipe && panel != Panel.List) { plan = null; return true; }
        plan = null;
        if (panel == Panel.None || !player || player != Player.m_localPlayer || Free(player)) return false;
        plan = RecipePlanner.Preview(player, recipe, quality, multiplier, recipe == selectedRecipe ? Excluded : null);
        return true;
    }

    [HarmonyPatch(typeof(Player), "HaveRequirementItems")]
    private static class Requirements
    {
        private static bool Prefix(Player __instance, Recipe piece, bool discover, int qualityLevel, int amount, ref bool __result)
        {
            if (discover || !TryPlan(__instance, piece, qualityLevel, amount, out var plan)) return true;
            __result = plan != null;
            return false;
        }
    }

    [HarmonyPatch(typeof(InventoryGui), "AddRecipeToList")]
    private static class UpgradeListEntry
    {
        private static void Prefix(Player player, Recipe recipe, ItemDrop.ItemData item, ref bool canCraft)
        {
            if (!PathOfValheiman.CanManage || !PathOfValheiman.NormalCraft(recipe,item) || panel != Panel.List || item == null || !canCraft || Free(player)) return;
            canCraft = RecipePlanner.Preview(player, recipe, item.m_quality + 1, 1, item) != null;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetFirstRequiredItem))]
    private static class SelectedIngredient
    {
        private static bool Prefix(Player __instance, Inventory inventory, Recipe recipe, int qualityLevel,
            ref int amount, ref int extraAmount, int craftMultiplier, ref ItemDrop.ItemData __result)
        {
            if (!recipe.m_requireOnlyOneIngredient || !ReferenceEquals(inventory, __instance.GetInventory()) ||
                !TryPlan(__instance, recipe, qualityLevel, craftMultiplier, out var plan)) return true;
            __result = plan?.Selected;
            amount = plan?.SelectedAmount ?? 0;
            extraAmount = plan?.ExtraAmount ?? 0;
            return false;
        }
    }

    [HarmonyPatch(typeof(Recipe), nameof(Recipe.GetAmount))]
    private static class OutputQuantity
    {
        private static bool Prefix(Recipe __instance, int quality, ref int need, ref ItemDrop.ItemData singleReqItem,
            int craftMultiplier, ref int __result)
        {
            var player = Player.m_localPlayer;
            if (!PathOfValheiman.CanManage || panel == Panel.Queue && selectedRecipe != __instance ||
                PathOfValheiman.Active && !OwnsRecipe(__instance) || !__instance.m_requireOnlyOneIngredient || !player ||
                (panel == Panel.None && CraftExecution.Active == null)) return true;
            singleReqItem = player.GetFirstRequiredItem(player.GetInventory(), __instance, quality, out need, out int extra, craftMultiplier);
            if (singleReqItem == null)
            {
                // The ingredient can disappear between selecting the recipe and pressing Craft.
                // Vanilla checks this result in DoCrafting, but its GetAmount dereferences null first.
                __result = 0;
                return false;
            }
            int bonus = Mathf.CeilToInt((float)((singleReqItem.m_quality - 1) * __instance.m_amount) * __instance.m_qualityResultAmountMultiplier);
            __result = (__instance.m_amount + bonus + extra) * craftMultiplier;
            return false;
        }
    }

    private static int EffectiveMultiplier(Player player, Recipe recipe, ItemDrop.ItemData upgrade, int quality, int amount)
    {
        if (PathOfValheiman.DoublePot(player, upgrade) && amount > 0 && amount <= int.MaxValue / 2 &&
            RecipePlanner.Preview(player, recipe, quality, amount * 2, upgrade) != null) return amount * 2;
        return amount;
    }

    internal static RecipePlanner.RowAvailability[] DisplayRows(Player player, Recipe recipe, ItemDrop.ItemData upgrade, int quality, ref int amount)
    {
        amount = EffectiveMultiplier(player, recipe, upgrade, quality, amount);
        return RecipePlanner.Rows(player, recipe, quality, amount, upgrade);
    }

    internal static bool QueueOutput(Player player, Recipe recipe, out int output, out bool waiting)
    {
        output = 0;
        waiting = false;
        if (!MaterialOperations.Usable(player) || !recipe || !recipe.m_item || recipe.m_resources == null ||
            !ZoneSystem.instance || Free(player) || !PathOfValheiman.CanManage || !PathOfValheiman.NormalCraft(recipe, null)) return false;
        waiting = CraftExecution.AwaitingCraft;
        if (waiting) return true;
        var previous = (panel, selectedRecipe, selectedUpgrade);
        try
        {
            panel = Panel.Queue;
            selectedRecipe = recipe;
            selectedUpgrade = null;
            using (ChestAuthority.ReadOnlyQuery())
            {
                int count = EffectiveMultiplier(player, recipe, null, 1, 1);
                // HaveRequirements preserves the game's station, DLC and other mods' vetoes.
                if (player.HaveRequirements(recipe, false, 1, count))
                    output = recipe.GetAmount(1, out _, out _, count);
            }
            return true;
        }
        finally { (panel, selectedRecipe, selectedUpgrade) = previous; }
    }

    [HarmonyPatch(typeof(InventoryGui), "SetupRequirementList")]
    private static class RequirementRows
    {
        private static readonly ConditionalWeakTable<Transform, TMP_Text> AmountTexts = new ConditionalWeakTable<Transform, TMP_Text>();
        private static readonly ConditionalWeakTable<Transform, TMP_Text>.CreateValueCallback FindText =
            root => root.Find("res_amount").GetComponent<TMP_Text>();

        private static void Postfix(InventoryGui __instance, List<Piece.Requirement> ___m_reqList,
            Player player, bool allowedQuality, int quality, int amount)
        {
            if (!PathOfValheiman.CanManage || !PathOfValheiman.NormalCraft(selectedRecipe,Excluded) || !allowedQuality || !selectedRecipe || player != Player.m_localPlayer || Free(player)) return;
            var slots = __instance.m_recipeRequirementList;
            if (slots.Length == 0 || ___m_reqList.Count == 0) return;
            var resources = selectedRecipe.m_resources;
            var rows = DisplayRows(player, selectedRecipe, Excluded, quality, ref amount);
            // Use the filtered requirements vanilla just displayed, in the same paged
            // order. Matching occurrences also handles two slots using the same object.
            int pageStart = ___m_reqList.Count <= 4 ? 0 :
                (int)Time.fixedTime % ((___m_reqList.Count + slots.Length - 1) / slots.Length) * slots.Length;
            int resourceIndex = 0;
            for (int i = 0; i < ___m_reqList.Count && i < pageStart + slots.Length; ++i)
            {
                var requirement = ___m_reqList[i];
                while (resourceIndex < resources.Length && !ReferenceEquals(resources[resourceIndex], requirement)) ++resourceIndex;
                if (resourceIndex >= resources.Length) break;
                var row = rows[resourceIndex++];
                if (i < pageStart) continue;
                var label = AmountTexts.GetValue(slots[i - pageStart].transform, FindText);
                int needed = requirement.GetAmount(quality) * amount;
                label.SetText("{0}/{1}", row.Available, needed);
                if (row.UnselectedAlternative) label.color = Color.gray;
                else label.color = row.Available < needed && Mathf.Sin(Time.time * 10f) > 0f ? Color.red : Color.white;
            }
        }
    }
}

public static partial class API
{
    /// <summary>Quotes the next ordinary, quality-one queue step without reserving materials.
    /// A handled zero output stops the queue. While awaitingPayment, leave the prior craft's request intact.</summary>
    public static bool TryGetQueuedCraftOutput(Player player, Recipe recipe, out int outputAmount, out bool awaitingPayment) =>
        CraftingDisplay.QueueOutput(player, recipe, out outputAmount, out awaitingPayment);

    /// <summary>Quotes one original resource index with the same selection, upgrade exclusion and multiplier as the crafting panel.</summary>
    public static bool TryGetRecipeRequirement(Player player, Recipe recipe, ItemDrop.ItemData upgrade, int quality,
        int multiplier, int requirementIndex, out int available, out int needed, out bool unselectedAlternative)
    {
        available = needed = 0;
        unselectedAlternative = false;
        if (!MaterialOperations.Usable(player) || !ZoneSystem.instance || !recipe || recipe.m_resources == null ||
            quality < 1 || multiplier < 1 || (uint)requirementIndex >= recipe.m_resources.Length ||
            recipe.m_resources[requirementIndex]?.m_resItem == null || player.NoCostCheat() ||
            ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoCraftCost) || !PathOfValheiman.CanManage ||
            !PathOfValheiman.NormalCraft(recipe, upgrade)) return false;
        using (ChestAuthority.ReadOnlyQuery())
        {
            var row = CraftingDisplay.DisplayRows(player, recipe, upgrade, quality, ref multiplier)[requirementIndex];
            needed = (int)Math.Min(int.MaxValue, (long)recipe.m_resources[requirementIndex].GetAmount(quality) * multiplier);
            available = row.Available;
            unselectedAlternative = row.UnselectedAlternative;
            return true;
        }
    }
}
