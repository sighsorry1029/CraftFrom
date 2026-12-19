using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace CraftFrom;

internal static class PathOfValheiman
{
    internal const string Guid = "treextr.pathofvalheiman";
    private static Assembly assembly;
    private static Harmony patches;
    private static readonly HashSet<MethodBase> Parents = new();
    internal static bool Present => assembly != null;
    internal static bool Active { get; private set; }
    internal static bool CanManage => assembly == null || Active;
    private static Func<Recipe, bool> recipeRights;
    private static Func<bool> generalChests, equipmentChests, supplyChests, buildingChests;
    private static float nextRightsCheck, lastReduction;
    private static int lastRights;
    private static Func<bool> salvaging, doublePot;
    private static Func<Recipe, ItemDrop.ItemData, bool> pairs;
    private static Func<ItemDrop.ItemData, bool> locked;
    private static Func<Player, Piece, bool> packed;
    private static Func<Piece, bool> pieceRights;
    private static Dictionary<(string, int), UnityEngine.GameObject> soilVariants;
    private static Func<Player, float> reduction;
    private static Func<Piece.Requirement[], float, Piece.Requirement[]> requirements;
    private static Func<Inventory, bool> spendSingle;
    private delegate void StartCost(Player player, out bool saved);
    private delegate void EndCost(Player player, Piece.Requirement[] costs, int quality, int multiplier, bool saved);
    private static StartCost craftStart, buildStart, placementStart;
    private static EndCost craftEnd, buildEnd, placementEnd;
    private static Action<Player> craftPaid;
    private static readonly MethodInfo DoCraft = AccessTools.DeclaredMethod(typeof(InventoryGui), "DoCrafting");
    private static readonly Action<InventoryGui, Player> NativeCraft =
        (Action<InventoryGui, Player>)DoCraft.CreateDelegate(typeof(Action<InventoryGui, Player>));

    internal static Type Type(string name) => assembly.GetType("PassiveTree." + name, true);
    internal static MethodInfo Method(string type, string name, params Type[] args) =>
        AccessTools.DeclaredMethod(Type(type), name, args) ?? throw new MissingMethodException(type, name);
    internal static T Bind<T>(string type, string name) where T : Delegate
    {
        var parameters = typeof(T).GetMethod("Invoke").GetParameters().Select(p => p.ParameterType).ToArray();
        return (T)Method(type, name, parameters).CreateDelegate(typeof(T));
    }

    internal static void Install()
    {
        if (!Chainloader.PluginInfos.TryGetValue(Guid, out var plugin)) return;
        assembly = plugin.Instance.GetType().Assembly;
        patches = new Harmony(Plugin.Id + ".PathOfValheiman");
        try
        {
            recipeRights = Bind<Func<Recipe, bool>>("CraftAttributes", "ChestsFor");
            pieceRights = Bind<Func<Piece, bool>>("CraftAttributes", "ChestsFor");
            salvaging = Bind<Func<bool>>("CraftSalvage", "get_Salvaging");
            pairs = Bind<Func<Recipe, ItemDrop.ItemData, bool>>("Loot.ItemAscension", "Pairs");
            packed = Bind<Func<Player, Piece, bool>>("ShipCrate", "Packed");
            locked = Bind<Func<ItemDrop.ItemData, bool>>("ThrownSlots", "Locked");
            doublePot = CookNode("DoublePot");
            generalChests = StatNode("CraftAttributes", "CraftFromChests");
            buildingChests = StatNode("CraftAttributes", "ChestsBuilding");
            equipmentChests = Bind<Func<bool>>("CraftAttributes", "get_EquipmentChests");
            supplyChests = Bind<Func<bool>>("CraftAttributes", "get_SupplyChests");
            reduction = Bind<Func<Player, float>>("BuildingEconomy", "Reduction");
            requirements = Bind<Func<Piece.Requirement[], float, Piece.Requirement[]>>("BuildingEconomy", "Requirements");
            spendSingle = Bind<Func<Inventory, bool>>("Crafting+Inventory_RemoveItem_Crafting", "Prefix");
            craftStart = Bind<StartCost>("Crafting+Player_ConsumeResources", "Prefix");
            craftEnd = Bind<EndCost>("Crafting+Player_ConsumeResources", "Finalizer");
            craftPaid = Bind<Action<Player>>("CraftWorkCrafting+Player_ConsumeResources_Craft", "Postfix");
            buildStart = Bind<StartCost>("CraftAttributes+Player_ConsumeResources_Place", "Prefix");
            buildEnd = Bind<EndCost>("CraftAttributes+Player_ConsumeResources_Place", "Finalizer");
            placementStart = Bind<StartCost>("Effects+Player_ConsumeResources", "Prefix");
            placementEnd = Bind<EndCost>("Effects+Player_ConsumeResources", "Finalizer");
            var consume = AccessTools.DeclaredMethod(typeof(Player), "ConsumeResources");
            foreach (Delegate callback in new Delegate[] { craftStart, craftEnd, craftPaid, buildStart, buildEnd, placementStart, placementEnd })
                RequireLive(consume, callback.Method);
            RequireLive(AccessTools.DeclaredMethod(typeof(Inventory), "RemoveItem",
                new[] { typeof(string), typeof(int), typeof(int), typeof(bool) }), spendSingle.Method);

            var havePiece = AccessTools.DeclaredMethod(typeof(Player), "HaveRequirements", new[] { typeof(Piece), typeof(Player.RequirementMode) });
            Gate(havePiece, "Conveniences+Player_HaveRequirements_Piece", "Prefix", nameof(BuildQuery));
            Gate(havePiece, "BuildingEconomy+Have", "Postfix", nameof(BuildFallback));
            var haveRecipe = AccessTools.DeclaredMethod(typeof(Player), "HaveRequirementItems");
            Gate(haveRecipe, "Conveniences+Player_HaveRequirementItems", "Prefix", nameof(RecipeQuery));
            Gate(haveRecipe, "Conveniences+Player_HaveRequirementItems_Anvil", "Postfix", nameof(RecipeFallback));
            Gate(DoCraft, "Conveniences+InventoryGui_DoCrafting_OneIngredient", "Prefix", nameof(AllowTransfer));
            Gate(AccessTools.DeclaredMethod(typeof(Recipe), "GetAmount"), "Conveniences+Recipe_GetAmount_OneIngredient", "Prefix", nameof(RecipeAmount));
            Gate(AccessTools.DeclaredMethod(typeof(InventoryGui), "SetupRequirement"), "Conveniences+InventoryGui_SetupRequirement_Chests", "Postfix", nameof(RequirementRow));
            ObserveSoilPlacement();
            foreach (var parent in Parents) Recompose(patches, parent);
            PovRunes.Install();
            patches.Patch(AccessTools.DeclaredMethod(typeof(InventoryGui), "UpdateRecipe"), transpiler: new HarmonyMethod(typeof(PathOfValheiman), nameof(DispatchCraft)));
            Active = true;
            Plugin.Log.LogInfo("PathOfValheiman crafting and construction active. Runic ledger support: " + PovRunes.Installed);
        }
        catch (Exception error)
        {
            patches.UnpatchSelf();
            Plugin.Log.LogWarning("Deferring crafting and construction to PathOfValheiman: " + error.GetBaseException().Message);
        }
        PovStations.Install();
        PovStations.InstallBatchCook();
    }

    internal static void RequireLive(MethodBase original, MethodInfo hook)
    {
        var info = Harmony.GetPatchInfo(original);
        var all = info == null ? Enumerable.Empty<Patch>() : hook.Name switch
        {
            "Prefix" => info.Prefixes,
            "Postfix" => info.Postfixes,
            "Finalizer" => info.Finalizers,
            _ => Enumerable.Empty<Patch>()
        };
        if (all.Count(p => p.owner == Guid && p.PatchMethod == hook) != 1)
            throw new NotSupportedException("Expected active PoV hook " + hook.DeclaringType.FullName + "." + hook.Name);
    }

    // Mono can inline a previously registered hook into the game wrapper before Start.
    internal static void Recompose(Harmony h, MethodBase caller) => h.Patch(caller,
        postfix: new HarmonyMethod(typeof(PathOfValheiman), nameof(RefreshWrapper)));
    private static void RefreshWrapper() { }

    private static bool RequirementRow(Piece.Requirement __1, Player __2, bool __3) => !Active ||
        (__3 ? !CraftingDisplay.SharedPanel : !BuildingDisplay.OwnsRow(__2, __1));

    private static void Gate(MethodBase original, string type, string name, string guard)
    {
        var hook = AccessTools.DeclaredMethod(Type(type), name);
        RequireLive(original, hook);
        Parents.Add(original);
        patches.Patch(hook, prefix: new HarmonyMethod(typeof(PathOfValheiman), guard));
    }

    // Observe PoV's own choice, without repeating its tool tags, stat rules or rounding.
    // Older PoV versions without this hook keep the ordinary exact-piece guard.
    private static void ObserveSoilPlacement()
    {
        if (assembly.GetType("PassiveTree.PickaxeDigArea+PlaceSoil") == null) return;
        try
        {
            var place = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.PlacePiece));
            var hook = Method("PickaxeDigArea+PlaceSoil", "Prefix", typeof(Player), typeof(Piece).MakeByRefType());
            RequireLive(place, hook);
            if (AccessTools.DeclaredField(Type("PickaxeDigArea"), "variants")?.GetValue(null)
                is not Dictionary<(string, int), UnityEngine.GameObject> variants)
                throw new MissingFieldException("PickaxeDigArea.variants");
            patches.Patch(hook, prefix: new HarmonyMethod(typeof(PathOfValheiman), nameof(BeforeSoil)),
                postfix: new HarmonyMethod(typeof(PathOfValheiman), nameof(AfterSoil)));
            soilVariants = variants;
            Parents.Add(place);
        }
        catch (Exception error)
        {
            Plugin.Log.LogWarning("PoV soil variants unavailable: " + error.GetBaseException().Message);
        }
    }

    private static void BeforeSoil(Piece __1, out Piece __state) => __state = __1;
    private static void AfterSoil(Player __0, Piece __1, Piece __state)
    {
        if (!Active || !__state || !__1 || __state == __1 || !__state.GetComponent<TerrainOp>() ||
            !ObjectDB.instance || !ObjectDB.instance.TryGetTerrainOp(__1.name, out var registered) ||
            !registered || registered.gameObject != __1.gameObject) return;
        var original = Utils.GetPrefabName(__state.gameObject);
        for (int pct = 10; pct <= 40; pct += 10)
        {
            if (!soilVariants.TryGetValue((original, pct), out var prefab) || prefab != __1.gameObject) continue;
            BuildingExecution.AcceptSoilVariant(__0, __state, __1);
            return;
        }
    }

    private static bool BuildQuery(Player __0, Piece __1, Player.RequirementMode __2, ref bool __result)
    {
        if (!Active || !BuildingDisplay.UsesShared(__0, __1, __2)) return true;
        __result = true; // run the original game's station, DLC and material checks
        return false;
    }
    private static bool BuildFallback(Player __0, Piece __1, Player.RequirementMode __2) =>
        !Active || !BuildingDisplay.UsesShared(__0, __1, __2);
    private static bool RecipeQuery(Player __0, Recipe __1, bool __2, ref bool __result)
    {
        if (__2 || !__1 || __0 != Player.m_localPlayer || !CraftingDisplay.OwnsRecipe(__1)) return true;
        __result = true;
        return false;
    }
    private static bool RecipeFallback(Player __0, Recipe __1, bool __2) =>
        __2 || !__1 || __0 != Player.m_localPlayer || !CraftingDisplay.OwnsRecipe(__1);
    private static bool RecipeAmount(Recipe __0, ref bool __result)
    {
        if (!CraftingDisplay.OwnsRecipe(__0)) return true;
        __result = true;
        return false;
    }
    private static bool AllowTransfer() => !Active || !CraftExecution.InCraft;
    private static IEnumerable<CodeInstruction> DispatchCraft(IEnumerable<CodeInstruction> instructions)
    {
        int found = 0;
        foreach (var code in instructions)
        {
            if (code.Calls(DoCraft))
            {
                ++found;
                code.opcode = OpCodes.Call;
                code.operand = AccessTools.DeclaredMethod(typeof(PathOfValheiman), nameof(Begin));
            }
            yield return code;
        }
        if (found != 1) throw new NotSupportedException("Recipe completion call changed.");
    }
    private static void Begin(InventoryGui gui, Player player)
    {
        if (!Active || CraftExecution.Begin(gui, player)) NativeCraft(gui, player);
    }
    internal static Func<bool> CookNode(string name) => StatNode("CraftCook", name);
    private static Func<bool> StatNode(string provider, string name)
    {
        var stat = Type("Stat");
        var has = Method(provider, "Has", stat);
        var value = System.Linq.Expressions.Expression.Constant(Enum.Parse(stat, name), stat);
        return System.Linq.Expressions.Expression.Lambda<Func<bool>>(System.Linq.Expressions.Expression.Call(has, value)).Compile();
    }
    internal static void RefreshRights()
    {
        var player = Player.m_localPlayer;
        if (!Active || !player || UnityEngine.Time.unscaledTime < nextRightsCheck) return;
        nextRightsCheck = UnityEngine.Time.unscaledTime + 0.25f;
        if (!InventoryGui.IsVisible() && !player.InPlaceMode()) return;
        int chestRights = Plugin.PoVChestNodesRequired
            ? (generalChests() ? 1 : 0) | (buildingChests() ? 2 : 0) | (equipmentChests() ? 4 : 0) | (supplyChests() ? 8 : 0)
            : 15;
        int rights = chestRights | (doublePot() ? 16 : 0);
        float discount = reduction(player);
        if (rights == lastRights && discount == lastReduction) return;
        lastRights = rights;
        lastReduction = discount;
        ChestCatalog.Invalidate();
    }
    internal static bool DoublePot(Player player, ItemDrop.ItemData upgrade) => Active && upgrade == null &&
        player.GetCurrentCraftingStation()?.m_name == "$piece_cauldron" && doublePot();
    internal static bool NormalCraft(Recipe r, ItemDrop.ItemData item) => !Active || !PovRunes.DeferredTable(Player.m_localPlayer) && !salvaging() && (item == null || pairs(r, item));
    internal static bool Packed(Player p, Piece piece) => Active && packed(p, piece);
    internal static bool Locked(ItemDrop.ItemData item) => Active && locked(item);
    internal static bool ChestsFor(Recipe recipe) => !Active || !Plugin.PoVChestNodesRequired || recipeRights(recipe);
    internal static bool ChestsFor(Piece piece) => !Active || !Plugin.PoVChestNodesRequired || pieceRights(piece);
    internal static Piece.Requirement[] BuildCosts(Player player, Piece piece) =>
        Active && piece ? requirements(piece.m_resources, reduction(player)) : piece?.m_resources;
    internal static bool SpendSingle(Inventory inventory) => !Active || spendSingle(inventory);
    internal static void AfterCraft(Player player, Piece.Requirement[] costs, int quality, int multiplier)
    {
        if (!Active) return;
        bool saved = false;
        try { craftStart(player, out saved); craftPaid(player); }
        finally { craftEnd(player, costs, quality, multiplier, saved); }
    }
    internal static void AfterBuild(Player player, Piece.Requirement[] costs, int quality, int multiplier)
    {
        if (!Active) return;
        buildStart(player, out bool saved);
        placementStart(player, out bool refunded);
        buildEnd(player, costs, quality, multiplier, saved);
        placementEnd(player, costs, quality, multiplier, refunded);
    }
    internal static void Uninstall()
    {
        Active = false;
        patches?.UnpatchSelf();
        PovStations.Uninstall();
        PovRunes.Uninstall();
        Parents.Clear();
        soilVariants = null;
        assembly = null;
    }
}
