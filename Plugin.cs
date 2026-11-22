using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using ServerSync;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("CraftFrom.Tests")]

namespace CraftFrom;

[BepInPlugin(Id, "CraftFrom", PluginVersion)]
[BepInDependency(PathOfValheiman.Guid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInIncompatibility("Azumatt.AzuCraftyBoxes")]
[BepInIncompatibility("aedenthorn.CraftFromContainers")]
[BepInIncompatibility("toxo.craftfromchests")]
[HarmonyPatch]
internal sealed class Plugin : BaseUnityPlugin
{
    internal const string Id = "sighsorry.CraftFrom";
    private const string PluginVersion = "0.1.0";
    internal static ConfigEntry<float> SearchRange;
    private static readonly ConfigSync Sync = new(Id) { DisplayName = "CraftFrom", CurrentVersion = PluginVersion, IsLocked = true };
    private static SyncedConfigEntry<float> syncedRange;
    // ServerSync retains a local base value once this particular entry has been received.
    internal static float ActiveSearchRange => ZNet.instance && !ZNet.instance.IsServer() &&
        (!Sync.InitialSyncDone || syncedRange?.LocalBaseValue == null) ? 0f : SearchRange.Value;
    internal const float MaximumSearchRange = 100f;
    internal static ConfigEntry<KeyboardShortcut> FillAllKey;
    internal static ConfigEntry<bool> ShowInputOrderHint;
    internal static ConfigEntry<bool> ShowStationIconsAndTimers;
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

    // Optional presentation metadata read by Configuration Manager.
    private sealed class ConfigurationManagerAttributes
    {
        public int? CategoryOrder { get; set; }
        public int? Order { get; set; }
    }

    private static ConfigDescription ClientOption(string description, int order, AcceptableValueBase range = null) =>
        new(description + " [Client Only]", range, new ConfigurationManagerAttributes { CategoryOrder = 1, Order = order });

    private static bool IsBuildingPatch(Type type) => type == typeof(BuildingExecution) || type == typeof(BuildingDisplay) ||
        type.DeclaringType != null && IsBuildingPatch(type.DeclaringType);

    // The vendored ServerSync keeps the previous client admin exemption across worlds.
    // Start each server with a fresh exemption before accepting any peers.
    [HarmonyPatch(typeof(ZNet), "Awake"), HarmonyPostfix]
    private static void ResetServerExemption(ZNet __instance)
    {
        if (__instance.IsServer()) AccessTools.DeclaredField(typeof(ConfigSync), "lockExempt").SetValue(null, false);
    }

    // ServerSync lets remote admins edit the live setting. Their personal config file still belongs to them.
    [HarmonyPatch(typeof(ConfigEntryBase), nameof(ConfigEntryBase.GetSerializedValue)), HarmonyPostfix]
    private static void SerializeLocalRadius(ConfigEntryBase __instance, ref string __result)
    {
        if (ReferenceEquals(__instance, SearchRange) && syncedRange?.LocalBaseValue is float local && !Sync.IsLocked)
            __result = TomlTypeConverter.ConvertToString(local, typeof(float));
    }

    private void Awake()
    {
        Log = Logger;
        const string general = "1 - General";
        SearchRange = Config.Bind(general, "SearchRange", 40f,
            new ConfigDescription("Chest search radius around the player in metres. Zero uses only the player's inventory for crafting, building, facility inputs and material requests. [Synced with Server]",
                new AcceptableValueRange<float>(0f, MaximumSearchRange), new ConfigurationManagerAttributes { CategoryOrder = 2 }));
        syncedRange = Sync.AddConfigEntry(SearchRange);
        syncedRange.SynchronizedConfig = true;
        const string client = "2 - Client";
        FillAllKey = Config.Bind(client, "FillAllKey", new KeyboardShortcut(UnityEngine.KeyCode.LeftShift),
            ClientOption("Hold this modifier and press Use once to fill a facility or collect all finished items from a cooking station's food input.", 5));
        ShowInputOrderHint = Config.Bind(client, "ShowInputOrderHint", true,
            ClientOption("Show the inventory slot order when pointing at a facility input, even with an empty inventory or hidden input icons.", 4));
        ShowStationIconsAndTimers = Config.Bind(client, "ShowStationIconsAndTimers", true,
            ClientOption("Show CraftFrom's input icons, cooking progress and timers when pointing at a production facility.", 3));
        HoverRows = Config.Bind(client, "Rows", 2,
            ClientOption("Number of rows for CraftFrom's station icons, with five icons per row. Occupied cooking slots use the first rows. Zero hides the icons and keeps station timers.", 2, new AcceptableValueRange<int>(0, 4)));
        HoverScale = Config.Bind(client, "Scale", 1f,
            ClientOption("Scale of CraftFrom's station icons.", 1, new AcceptableValueRange<float>(0.5f, 2f)));
        patches = new Harmony(Id);
        try
        {
            foreach (var type in typeof(Plugin).Assembly.GetTypes())
                if (type.Namespace == typeof(Plugin).Namespace && type != typeof(StationHoverUi) && type != typeof(CookingCollection) &&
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
