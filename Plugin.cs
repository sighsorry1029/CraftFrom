using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("CraftFrom.Tests")]

namespace CraftFrom;

[BepInPlugin(Id, "CraftFrom", "0.1.0")]
[BepInDependency(PathOfValheiman.Guid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInIncompatibility("Azumatt.AzuCraftyBoxes")]
[BepInIncompatibility("aedenthorn.CraftFromContainers")]
[BepInIncompatibility("toxo.craftfromchests")]
[HarmonyPatch]
internal sealed class Plugin : BaseUnityPlugin
{
    internal const string Id = "sighsorry.CraftFrom";
    internal static ConfigEntry<float> SearchRange;
    internal static ConfigEntry<bool> ProductionEnabled;
    internal static ConfigEntry<bool> BuildingEnabled;
    internal static ConfigEntry<KeyboardShortcut> FillAllKey;
    internal static ConfigEntry<bool> HoverStandaloneEnabled;
    internal static ConfigEntry<int> HoverRows;
    internal static ConfigEntry<float> HoverScale;
    internal static ManualLogSource Log;
    internal static bool PatchesReady;
    internal static bool HoverPatchesReady;
    internal static bool CollectionPatchesReady;
    internal static bool BuildingReady;
    private Harmony patches;
    private Harmony hoverPatches;
    private Harmony collectionPatches;
    private Harmony buildingPatches;

    private static bool IsBuildingPatch(Type type) => type == typeof(BuildingExecution) || type == typeof(BuildingDisplay) ||
        type.DeclaringType != null && IsBuildingPatch(type.DeclaringType);

    private void Awake()
    {
        Log = Logger;
        SearchRange = Config.Bind("Crafting", "SearchRange", 20f,
            new ConfigDescription("Maximum distance from the player to a chest in metres.", new AcceptableValueRange<float>(1f, 50f)));
        ProductionEnabled = Config.Bind("Production", "Enabled", true, "Use nearby chests for cooking station, smelter and fermenter inputs, fireplace and shield-generator fuel, and turret ammunition.");
        BuildingEnabled = Config.Bind("Building", "Enabled", true,
            "Use backpack materials first, then nearby chests for ordinary construction. Existing Groundwork shared planting keeps its own transaction.");
        FillAllKey = Config.Bind("Production", "FillAllKey", new KeyboardShortcut(UnityEngine.KeyCode.LeftShift),
            "Hold this modifier and press Use once to fill a facility or collect all finished items from a cooking station's food input. Filling uses backpack materials before nearby chests.");
        HoverStandaloneEnabled = Config.Bind("Hover", "StandaloneEnabled", true,
            "Show CraftFrom station input icons, cooking progress and production timers when CraftFrom renders these hints.");
        HoverRows = Config.Bind("Hover", "Rows", 2,
            new ConfigDescription("Standalone icon rows, with five icons per row. Occupied cooking slots use the first rows. Zero hides the icons and keeps station tooltip timers.", new AcceptableValueRange<int>(0, 4)));
        HoverScale = Config.Bind("Hover", "Scale", 1f,
            new ConfigDescription("Scale of CraftFrom's standalone station icons.", new AcceptableValueRange<float>(0.5f, 2f)));
        patches = new Harmony(Id);
        try
        {
            foreach (var type in typeof(Plugin).Assembly.GetTypes())
                if (type != typeof(StationHoverUi) && type != typeof(CookingCollection) &&
                    type != typeof(CookingDropReceipt) && type != typeof(CookingSlotIdentity) &&
                    !IsBuildingPatch(type)) patches.CreateClassProcessor(type).Patch();
            PatchesReady = true;
        }
        catch (Exception error)
        {
            patches.UnpatchSelf();
            enabled = false;
            Logger.LogError($"Could not install crafting patches. {error}");
            return;
        }
        collectionPatches = new Harmony(Id + ".Collection");
        try
        {
            collectionPatches.CreateClassProcessor(typeof(CookingSlotIdentity)).Patch();
            collectionPatches.CreateClassProcessor(typeof(CookingDropReceipt)).Patch();
            collectionPatches.CreateClassProcessor(typeof(CookingCollection)).Patch();
            if (!CookingDropReceipt.Available) throw new NotSupportedException("CookingStation.SpawnItem output creation changed.");
            CollectionPatchesReady = true;
        }
        catch (Exception error)
        {
            collectionPatches.UnpatchSelf();
            Logger.LogWarning($"Bulk cooking collection is unavailable. {error.GetBaseException().Message}");
        }
        buildingPatches = new Harmony(Id + ".Building");
        try
        {
            foreach (var type in typeof(Plugin).Assembly.GetTypes())
                if (IsBuildingPatch(type)) buildingPatches.CreateClassProcessor(type).Patch();
            BuildingReady = true;
        }
        catch (Exception error)
        {
            buildingPatches.UnpatchSelf();
            BuildingExecution.Reset();
            BuildingDisplay.Reset();
            Logger.LogWarning($"Nearby-chest construction is unavailable. Existing crafting remains active. {error.GetBaseException().Message}");
        }
        // HUD integration is optional. A changed UI target must never remove
        // otherwise valid crafting, ownership or production patches.
        hoverPatches = new Harmony(Id + ".Hover");
        try
        {
            hoverPatches.CreateClassProcessor(typeof(StationHoverUi)).Patch();
            HoverPatchesReady = true;
        }
        catch (Exception error)
        {
            HoverPatchesReady = false;
            hoverPatches.UnpatchSelf();
            StationHoverUi.Reset();
            Logger.LogWarning($"Standalone station hover icons are unavailable. Crafting remains active. {error.GetBaseException().Message}");
        }
    }

    private void Start()
    {
        PathOfValheiman.Install();
        CarriedContainers.Install();
        DrawerStorage.Install();
        WardAccess.Install();
        EpicLootMaterials.Install();
        if (HoverPatchesReady) StationFreydisTime.Install(hoverPatches);
    }

    private void Update()
    {
        PathOfValheiman.RefreshRights();
        MaterialOperations.Update();
        ChestAuthority.Tick();
    }

    [HarmonyPatch(typeof(ZNet), "StopAll"), HarmonyPrefix]
    internal static void EndSession()
    {
        BuildingExecution.Reset();
        BuildingDisplay.Reset();
        BuildingRouting.Reset();
        BuildingContracts.Reset();
        StationHoverUi.Reset();
        StationHoverRouting.Reset();
        StationHoverTime.Reset();
        StationHoverQueries.Reset();
        MaterialOperations.Reset();
        EpicLootMaterials.Reset();
        CraftExecution.Cancel();
        ProductionExecution.Cancel();
        ChestAuthority.Reset();
        ChestCatalog.Reset();
        CraftingDisplay.Reset();
        PovRunes.Reset();
        MaterialSources.Reset();
    }

    private void OnDestroy()
    {
        PatchesReady = false;
        HoverPatchesReady = false;
        CollectionPatchesReady = false;
        BuildingReady = false;
        EndSession();
        hoverPatches?.UnpatchSelf();
        collectionPatches?.UnpatchSelf();
        buildingPatches?.UnpatchSelf();
        patches?.UnpatchSelf();
        PathOfValheiman.Uninstall();
        DrawerStorage.Uninstall();
        EpicLootMaterials.Uninstall();
        WardAccess.Uninstall();
    }
}
