using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using ServerSync;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("CraftFrom.Tests")]

namespace CraftFrom;

[BepInPlugin(Id, ModName, PluginVersion)]
[BepInDependency(PathOfValheiman.Guid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInIncompatibility("Azumatt.AzuCraftyBoxes")]
[BepInIncompatibility("aedenthorn.CraftFromContainers")]
[BepInIncompatibility("toxo.craftfromchests")]
[HarmonyPatch]
internal sealed partial class Plugin : BaseUnityPlugin
{
    internal const string Id = "sighsorry.CraftFrom";
    internal const string ModName = "CraftFrom";
    private const string General = "1 - General";
    private const string Client = "2 - Client";
    private const string Compatibility = "99 - compatibility";
    internal static ConfigEntry<float> SearchRange;
    internal static ConfigEntry<bool> RequirePoVChestNodes;
    private static readonly ConfigSync Sync = new(Id) { DisplayName = "CraftFrom", CurrentVersion = PluginVersion, IsLocked = true };
    private static SyncedConfigEntry<float> syncedRange;
    private static SyncedConfigEntry<bool> syncedPoVNodes;
    // An older server may synchronize the radius without sending the PoV setting.
    private static bool AwaitingServer(OwnConfigEntryBase entry) => ZNet.instance && !ZNet.instance.IsServer() &&
        (!Sync.InitialSyncDone || entry?.LocalBaseValue == null);
    internal static float ActiveSearchRange => AwaitingServer(syncedRange) ? 0f : SearchRange.Value;
    internal static bool PoVChestNodesRequired => AwaitingServer(syncedPoVNodes) || RequirePoVChestNodes?.Value != false;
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
        private readonly string nameKey, descriptionKey, scopeKey, categoryKey;
        public int? CategoryOrder { get; }
        public int? Order { get; }
        public string Category => ModText.Get(categoryKey);
        public string DispName => ModText.Get(nameKey);
        public string Description => ModText.Get(descriptionKey) + " " + ModText.Get(scopeKey);

        internal ConfigurationManagerAttributes(string section, string key, bool synced, int? order)
        {
            nameKey = key + "_name";
            descriptionKey = key + "_description";
            scopeKey = synced ? "scope_server" : "scope_client";
            (categoryKey, CategoryOrder) = section switch
            {
                General => ("category_general", 2),
                Client => ("category_client", 1),
                Compatibility => ("category_compatibility", 0),
                _ => throw new ArgumentOutOfRangeException(nameof(section))
            };
            Order = order;
        }
    }

    private ConfigEntry<T> Bind<T>(string section, string key, T value, int? order = null,
        AcceptableValueBase range = null, bool synced = false) =>
        Config.Bind(section, key, value, new ConfigDescription(
            ModText.EnglishText(key + "_description") + " " + ModText.EnglishText(synced ? "scope_server" : "scope_client"),
            range, new ConfigurationManagerAttributes(section, key, synced, order)));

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
    private static void SerializeLocalSettings(ConfigEntryBase __instance, ref string __result)
    {
        var entry = ReferenceEquals(__instance, SearchRange) ? (OwnConfigEntryBase)syncedRange :
            ReferenceEquals(__instance, RequirePoVChestNodes) ? syncedPoVNodes : null;
        if (entry?.LocalBaseValue is object local && !Sync.IsLocked)
            __result = TomlTypeConverter.ConvertToString(local, __instance.SettingType);
    }

    private void Awake()
    {
        Log = Logger;
        ModText.Initialize(Info.Location);
        SearchRange = Bind(General, "SearchRange", 40f, range: new AcceptableValueRange<float>(0f, MaximumSearchRange), synced: true);
        syncedRange = Sync.AddConfigEntry(SearchRange);
        syncedRange.SynchronizedConfig = true;
        FillAllKey = Bind(Client, "FillAllKey", new KeyboardShortcut(UnityEngine.KeyCode.LeftShift), 5);
        ShowInputOrderHint = Bind(Client, "ShowInputOrderHint", true, 4);
        ShowStationIconsAndTimers = Bind(Client, "ShowStationIconsAndTimers", true, 3);
        HoverRows = Bind(Client, "Rows", 2, 2, new AcceptableValueRange<int>(0, 4));
        HoverScale = Bind(Client, "Scale", 1f, 1, new AcceptableValueRange<float>(0.5f, 2f));
        RequirePoVChestNodes = Bind(Compatibility, "RequirePoVChestNodes", true, synced: true);
        syncedPoVNodes = Sync.AddConfigEntry(RequirePoVChestNodes);
        syncedPoVNodes.SynchronizedConfig = true;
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
        SetUpCollectionPatches();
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

    private void SetUpCollectionPatches()
    {
        try
        {
            if (collectionPatches == null)
            {
                CollectionPatchesReady = false;
                collectionPatches = new Harmony(Id + ".Collection");
                collectionPatches.CreateClassProcessor(typeof(CookingSlotIdentity)).Patch();
                CookingDropReceipt.Install(collectionPatches);
                collectionPatches.CreateClassProcessor(typeof(CookingCollection)).Patch();
                // StartupAccelerator builds the wrappers after Chainloader.Start.
                // Leave collection disabled until Start verifies the original registration.
                if (CookingDropReceipt.AwaitingStartupAccelerator()) return;
            }
            if (!CookingDropReceipt.Available) throw new NotSupportedException("CookingStation.SpawnItem output creation changed.");
            CollectionPatchesReady = true;
        }
        catch (Exception error)
        {
            collectionPatches?.UnpatchSelf();
            collectionPatches = null;
            Logger.LogWarning($"Bulk cooking collection is unavailable. {error.GetBaseException().Message}");
        }
    }

    private void Start()
    {
        if (collectionPatches != null && !CollectionPatchesReady) SetUpCollectionPatches();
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
        StationPreference.Reset();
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
        ModText.Stop();
        PatchesReady = false;
        HoverPatchesReady = false;
        CollectionPatchesReady = false;
        BuildingReady = false;
        EndSession();
        hoverPatches?.UnpatchSelf();
        collectionPatches?.UnpatchSelf();
        collectionPatches = null;
        buildingPatches?.UnpatchSelf();
        patches?.UnpatchSelf();
        PathOfValheiman.Uninstall();
        DrawerStorage.Uninstall();
        EpicLootMaterials.Uninstall();
        WardAccess.Uninstall();
    }
}
