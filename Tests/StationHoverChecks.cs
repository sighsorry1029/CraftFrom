using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace CraftFrom.Tests;

internal static partial class StationHoverChecks
{
    private const string ServerFolder = "cfc-native-1811a1283c5f4280bbf426b5f45694b2";
    private static readonly FieldInfo Known = AccessTools.DeclaredField(typeof(Player), "m_knownMaterial");
    private static readonly AccessTools.FieldRef<Player, GameObject> Hovering = AccessTools.FieldRefAccess<Player, GameObject>("m_hovering");
    private static readonly Action<Inventory, bool, bool> Changed = AccessTools.MethodDelegate<Action<Inventory, bool, bool>>(
        AccessTools.DeclaredMethod(typeof(Inventory), "Changed"));
    private static readonly Action<Hud, bool> SetHudVisible = AccessTools.MethodDelegate<Action<Hud, bool>>(
        AccessTools.DeclaredMethod(typeof(Hud), "SetVisible"));
    private static readonly FieldInfo Unverified = AccessTools.DeclaredField(typeof(ChestAuthority), "Unverified");
    private static bool observing;
    private static int rpcCalls, loadCalls;
    private static string fermenterPreviewOverride;

    internal static bool ClientRequested => Environment.GetCommandLineArgs().Contains("-cfc-hover-client");
    internal static bool IsClientSandbox => new DirectoryInfo(Paths.GameRootPath).Name.StartsWith("cfc-hover-client-", StringComparison.Ordinal) &&
        File.Exists(Path.Combine(Paths.GameRootPath, "cfc-hover.enabled"));

    internal static void PrepareClient()
    {
        if (ClientRequested && IsClientSandbox) Utils.SetSaveDataPath(Path.Combine(Paths.GameRootPath, "savedata"));
    }

    internal static IEnumerator RunClient(Action<string> log)
    {
        if (!IsClientSandbox) { log("CFC_HOVER_FAIL isolated client marker is missing"); yield break; }
        bool restart = Environment.GetCommandLineArgs().Contains("-cfc-preference-restart");
        bool restore = Environment.GetCommandLineArgs().Contains("-cfc-restore");
        void Fail(string reason)
        {
            log("CFC_HOVER_FAIL " + reason);
            if (restart) Application.Quit();
        }
        float deadline = Time.realtimeSinceStartup + 90f;
        FejdStartup startup = null;
        while (!startup && Time.realtimeSinceStartup < deadline)
        {
            startup = UnityEngine.Object.FindFirstObjectByType<FejdStartup>();
            yield return null;
        }
        try
        {
            Check(startup, "Client menu did not initialize");
            string expected = Path.GetFullPath(Path.Combine(Paths.GameRootPath, "savedata"));
            Check(Path.GetFullPath(Utils.GetSaveDataPath(FileHelpers.FileSource.Local)).TrimEnd(Path.DirectorySeparatorChar) == expected,
                "Client probe is not using its disposable save directory");
            World world;
            if (restart) world = RestartWorld(restore);
            else
            {
                // Start this disposable profile on the ground. Skipping an active intro
                // respawns the player while the starting equipment's unlock notices are pending.
                var profile = new PlayerProfile("cfc_hover_probe", FileHelpers.FileSource.Local) { m_firstSpawn = false };
                profile.SetName("CFC Hover Probe");
                profile.Save();
                Game.SetProfile("cfc_hover_probe", FileHelpers.FileSource.Local);
                world = World.GetCreateWorld("CfcHover-" + Guid.NewGuid().ToString("N"), FileHelpers.FileSource.Local);
            }
            ZNet.SetServer(true, false, false, "CFC Hover Probe", "", world);
            AccessTools.DeclaredMethod(typeof(FejdStartup), "LoadMainScene").Invoke(startup, null);
        }
        catch (Exception error) { Fail("client bootstrap: " + error); yield break; }
        deadline = Time.realtimeSinceStartup + 180f;
        while ((!WorldReady() || !Player.m_localPlayer || !Hud.instance || !InventoryGui.instance) && Time.realtimeSinceStartup < deadline)
            yield return null;
        if (!WorldReady() || !Player.m_localPlayer || !Hud.instance || !InventoryGui.instance)
        { Fail("client world/HUD did not initialize"); yield break; }
        bool Loading() => !Player.m_localPlayer || Game.instance.WaitingForRespawn() || Player.m_localPlayer.InCutscene() ||
            (Hud.instance.m_loadingScreen.gameObject.activeInHierarchy && Hud.instance.m_loadingScreen.alpha > 0.01f);
        while (Loading() && Time.realtimeSinceStartup < deadline) yield return null;
        if (Loading()) { Fail("client spawn or loading screen did not finish"); yield break; }
        yield return new WaitForSecondsRealtime(1f);
        if (restart)
        {
            try { CheckPreferenceRestart(log, restore); }
            catch (Exception error) { log("CFC_PREFERENCE_RESTART_FAIL " + error); }
            foreach (var disk in BepInEx.Logging.Logger.Listeners.OfType<BepInEx.Logging.DiskLogListener>()) disk.LogWriter.Flush();
            Application.Quit();
            yield break;
        }
        yield return Run(log, screenshots: true);
        try { ProductionOwnershipWorkflow.Exercise(log, rangeOnly: true); }
        catch (Exception error) { log("CFC_RANGE_FAIL " + error); }
        ProductionWorkflow.RunClientCollection(log);
        log("CFC_HOVER_CLIENT_COMPLETE");
        Application.Quit();
    }

    internal static IEnumerator Run(Action<string> log, bool screenshots = false)
    {
        if (!IsClientSandbox && new DirectoryInfo(Paths.GameRootPath).Name != ServerFolder)
        { log("CFC_HOVER_SKIPPED requires a named isolated runtime"); yield break; }
        if (!WorldReady()) { log("CFC_HOVER_FAIL world is not ready"); yield break; }
        var cases = new (string Name, Action<Fixture> Test)[]
        {
            (nameof(InventoryOnlyRadius), InventoryOnlyRadius),
            (nameof(CountsAndCapacity), CountsAndCapacity),
            (nameof(HotbarChestOrder), f => HotbarChestOrder(f, screenshots)),
            (nameof(BlockedStatesHaveNoNext), BlockedStatesHaveNoNext),
            (nameof(ReadOnlyAndUnverifiedReplica), ReadOnlyAndUnverifiedReplica),
            (nameof(CraftingPanelProofAndPayment), CraftingPanelProofAndPayment),
            (nameof(FireplaceFuelPreviewIsReadOnly), FireplaceFuelPreviewIsReadOnly),
            (nameof(FermenterStatePreviewIsReadOnly), FermenterStatePreviewIsReadOnly),
            (nameof(ShieldFuelSwitchPreviewIsReadOnly), ShieldFuelSwitchPreviewIsReadOnly),
            (nameof(TurretAmmoPreviewIsReadOnly), TurretAmmoPreviewIsReadOnly),
            (nameof(ConfiguredFillShortcutHints), ConfiguredFillShortcutHints),
            (nameof(InventoryInputOrderHint), f => InventoryInputOrderHint(f, screenshots)),
            (nameof(FermenterProgressAndCards), f => FermenterProgressAndCards(f, screenshots)),
            (nameof(SmelterTimerAndQuantity), f => SmelterTimerAndQuantity(f, screenshots)),
            (nameof(CookingProgressAndInputRows), f => CookingProgressAndInputRows(f, screenshots)),
            (nameof(RendererAndRouting), f => RendererAndRouting(f, screenshots))
        };
        int passed = 0;
        if (IsClientSandbox)
            cases = cases.Append((nameof(StationTranslations), (Action<Fixture>)(f => StationTranslations(f, screenshots)))).ToArray();
        if (Chainloader.PluginInfos.ContainsKey("XutzBR.ValheimCuisine"))
            cases = cases.Prepend((nameof(FreydisTimer), (Action<Fixture>)FreydisTimer)).ToArray();
        foreach (var test in cases)
        {
            Fixture f = null;
            Exception failure = null;
            try { f = new Fixture(log); f.Initialize(); test.Test(f); }
            catch (Exception error) { failure = error; }
            finally { f?.Dispose(); }
            if (failure != null) { log($"CFC_HOVER_FAIL {test.Name} after {passed}: {failure}"); yield break; }
            log("CFC_HOVER_PASS " + test.Name);
            ++passed;
        }
        log($"CFC_HOVER_SUITE_PASS {passed} native API/UI groups; screenshots={screenshots}; FineDining={Chainloader.PluginInfos.ContainsKey("sighsorry.FineDining")}");
    }

    private static bool WorldReady() => Game.instance && ZNet.instance && ZNetScene.instance && ObjectDB.instance &&
        ZNetScene.instance.GetPrefab("piece_chest_wood") && Game.instance.GetPlayerProfile() != null;

    private static void InventoryOnlyRadius(Fixture f)
    {
        Plugin.SearchRange.Value = 100;
        var chest = f.Chest(f.Player.transform.position + Vector3.right * 75);
        var wood = ObjectDB.instance.GetItemPrefab("Wood").GetComponent<ItemDrop>();
        var hammer = ObjectDB.instance.GetItemPrefab("Hammer").GetComponent<ItemDrop>();
        var piece = ZNetScene.instance.GetPrefab("piece_workbench").GetComponent<Piece>();
        var row = piece.m_resources.First(r => r.m_resItem == wood);
        f.Add(f.Bag, wood, 2, 0, 0);
        f.Add(f.Bag, hammer, 1, 1, 0);
        f.Add(chest.GetInventory(), wood, 4, 0, 0);
        var carrier = f.Bag.GetAllItems().Single(i => i.m_dropPrefab == hammer.gameObject);
        var contents = new Inventory("test carrier", null, 1, 1);
        f.Add(contents, wood, 3, 0, 0);
        using var provider = API.RegisterCarriedMaterialSource("CFC.Tests.Radius", _ => carrier, (_, __) => contents,
            (_, __, inventory) => inventory == contents, (_, __, ___) => { });

        int Available() => API.GetAvailableMaterialCount(f.Player, wood.name, null);
        Check(Available() == 9 && BuildingPlanner.Count(f.Player, row, piece) == 9, "100m did not include the distant chest and carrier");
        Plugin.SearchRange.Value = 40;
        Check(Available() == 5, "40m included distant stock or lost the carried source");
        Plugin.SearchRange.Value = 0;
        Check(Available() == 2 && BuildingPlanner.Count(f.Player, row, piece) == 2 &&
            API.GetAvailableMaterialUnits(f.Player, new[] { wood.name }, new[] { 3 }, 1, null) == 0,
            "Zero range included external stock in building or API availability");
        var recipe = ScriptableObject.CreateInstance<Recipe>();
        try
        {
            recipe.m_item = hammer;
            recipe.m_resources = new[] { new Piece.Requirement { m_resItem = wood, m_amount = 3, m_amountPerLevel = 3 } };
            foreach (int quality in new[] { 1, 2 })
                Check(API.TryGetRecipeRequirement(f.Player, recipe, quality == 1 ? null : carrier, quality, 1, 0,
                    out int available, out int needed, out _) && available == 2 && needed == 3 &&
                    RecipePlanner.Preview(f.Player, recipe, quality, 1, quality == 1 ? null : carrier) == null,
                    "Craft or upgrade preview used external stock at zero range");
        }
        finally { UnityEngine.Object.Destroy(recipe); }
        int paid = 0;
        using (API.RequestMaterialUse(f.Player, new[] { wood.name }, new[] { 2 }, 1, null, () => true,
            (_, receipt) => receipt(), _ => { }, (count, status) => paid = status == "committed" ? count : -1))
            MaterialOperations.Update();
        Check(paid == 1 && Available() == 0 && BuildingPlanner.Count(f.Player, row, piece) == 0,
            "Inventory-only payment or display did not reflect the actual debit");

        var rack = f.Cooking();
        rack.m_requireFire = false;
        var food = rack.m_conversion.First(c => c?.m_from && c.m_to).m_from;
        f.Add(f.Bag, food, 1, 0, 0);
        f.Add(f.Near.GetInventory(), food, 2, 0, 0);
        ProductionWorkflow.PressBulkFood(rack, f.Player);
        Check(State(rack).GetString("slot0") == food.name && State(rack).GetString("slot1") == "" &&
            f.Near.GetInventory().CountItems(food.m_itemData.m_shared.m_name) == 2, "Bulk input at zero borrowed a second item");

        Plugin.SearchRange.Value = 100;
        Check(Available() == 7 && BuildingPlanner.Count(f.Player, row, piece) == 7 &&
            chest.GetInventory().CountItems(wood.m_itemData.m_shared.m_name) == 4 &&
            contents.CountItems(wood.m_itemData.m_shared.m_name) == 3, "External inventories changed at zero or failed to return at 100m");
    }

    private static void CountsAndCapacity(Fixture f)
    {
        var station = f.Smelter();
        var inputs = ProductionPlanner.Inputs(station, false).Distinct().Take(2).ToArray();
        Check(inputs.Length == 2, "Native smelter needs two conversions");
        var a = inputs[0]; var b = inputs[1];
        f.Add(f.Bag, a, 2, 4, 0); f.Add(f.Bag, b, 4, 0, 0);
        f.Add(f.Near.GetInventory(), a, 5, 0, 0); f.Add(f.Near.GetInventory(), b, 7, 1, 0);
        f.Add(f.Far.GetInventory(), a, 3, 0, 0);
        station.m_maxOre = 8;
        var one = API.GetStationHoverPreview(station, false, false);
        Check(API.HoverContractVersion == 1 && one.Status == "ready" && !one.FillAll && one.NextIndex == 0 &&
            one.Items.SequenceEqual(new[] { b, a }) && one.Available.SequenceEqual(new[] { 11, 10 }) &&
            one.Backpack.SequenceEqual(new[] { 4, 2 }) && one.Planned.SequenceEqual(new[] { 1, 0 }),
            "Hover rows lost inventory grid order, total counts, source counts or next item");
        var all = API.GetStationHoverPreview(station, false, true);
        Check(all.FillAll && all.Planned.SequenceEqual(new[] { 4, 4 }) && all.Planned.Sum() == 8,
            "Fill-all hover did not follow the actual capacity-limited plan");
        var keyPatch = new Harmony("CFC.Tests.HoverFillAllKey");
        try
        {
            keyPatch.Patch(AccessTools.DeclaredMethod(typeof(ProductionExecution), "FillAllRequested"),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(AlwaysFillAll)));
            Check(API.IsStationFillAllRequested(), "Public modifier query differs from the production interaction helper");
        }
        finally { keyPatch.UnpatchSelf(); }
        f.Bag.RemoveAll();
        var stored = API.GetStationHoverPreview(station, false, false);
        Check(stored.Items.SequenceEqual(new[] { a, b }) && stored.Available.SequenceEqual(new[] { 8, 7 }) &&
            stored.Backpack.All(count => count == 0), "Chest-only types lost facility conversion order");
        f.Near.GetInventory().RemoveAll(); f.Far.GetInventory().RemoveAll();
        station.m_maxOre = 300;
        f.Add(f.Near.GetInventory(), a, 400, 0, 0);
        var limited = API.GetStationHoverPreview(station, false, true);
        Check(limited.Available.Single() == 400 && limited.Planned.Single() == 300,
            "Fill-all hover did not fill the actual capacity above the former 256-item limit");
        station.m_maxFuel = 10;
        State(station).Set(ZDOVars.s_fuel, 8.5f);
        f.Add(f.Bag, station.m_fuelItem, 5, 0, 0);
        var fuel = API.GetStationHoverPreview(station, true, true);
        Check(fuel.Status == "ready" && fuel.Items.Single() == station.m_fuelItem && fuel.Planned.Single() == 1,
            "Fractional fuel capacity was rounded up by hover");
    }

    private static void HotbarChestOrder(Fixture f, bool screenshots)
    {
        var station = f.Smelter();
        var inputs = ProductionPlanner.Inputs(station, false).Distinct().Take(2).ToArray();
        var a = inputs[0];
        var b = inputs[1];
        f.Add(f.Near.GetInventory(), a, 3, 0, 0);
        f.Add(f.Near.GetInventory(), b, 2, 1, 0);
        StationPreference.Reset();
        try
        {
            f.Hover(station, false);
            Check(API.GetStationInputs(station).First() == a, "Initial chest order changed");
            f.Add(f.Bag, b, 1, 0, 0);
            f.Player.UseHotbarItem(1);
            Check(State(station).GetString("item0") == b.name && f.Bag.GetItemAt(0, 0) == null,
                "Hotbar use did not insert the carried item");
            RunCrosshair(f, station, false);
            CheckCardOwners(1);
            Check(Labels(InputCards().First()).Contains(Localization.instance.Localize(b.m_itemData.m_shared.m_name)) &&
                API.GetStationInputs(station).SequenceEqual(new[] { b, a }),
                "HUD or API missed the hotbar preference for chest stock");
            Snapshot(screenshots, "hotbar-chest-order");
            station.m_addOreSwitch.Interact(f.Player, false, false);
            Check(State(station).GetString("item1") == b.name &&
                f.Near.GetInventory().CountItems(b.m_itemData.m_shared.m_name) == 1,
                "Use did not spend the chest item shown on the HUD");
        }
        finally { StationPreference.Reset(); }
    }

    private static void BlockedStatesHaveNoNext(Fixture f)
    {
        var smelter = f.Smelter();
        f.Add(f.Bag, ProductionPlanner.Inputs(smelter, false).First(), 2, 0, 0);
        State(smelter).Set(ZDOVars.s_queued, smelter.m_maxOre);
        NoNext(API.GetStationHoverPreview(smelter, false, true), "full");
        var cooking = f.Cooking();
        Check(!cooking.m_useFuel, "Native basic cooking station unexpectedly uses fuel");
        NoNext(API.GetStationHoverPreview(cooking, true, false), "unsupported");
        var input = ProductionPlanner.Inputs(cooking, false).First();
        f.Add(f.Bag, input, 2, 1, 0);
        cooking.m_requireFire = true;
        Check(!ProductionPlanner.FireLit(cooking), "Isolated cooking fixture unexpectedly has a fire");
        NoNext(API.GetStationHoverPreview(cooking, false, false), "need-fire");
        cooking.m_requireFire = false;
        State(cooking).Set("slot0", cooking.m_conversion.First(c => c.m_from == input).m_to.name);
        NoNext(API.GetStationHoverPreview(cooking, false, false), "collect");
        State(cooking).Set("slot0", "");
        Plugin.SearchRange.Value = 0;
        Check(API.GetStationHoverPreview(cooking, false, false).Available.Single() == 2, "Zero range hid the backpack preview");
        Plugin.SearchRange.Value = 20;
        var pending = AccessTools.DeclaredField(typeof(ProductionExecution), "pending");
        object previous = pending.GetValue(null);
        try
        {
            pending.SetValue(null, new object());
            NoNext(API.GetStationHoverPreview(cooking, false, false), "busy");
        }
        finally { pending.SetValue(null, previous); }
    }

    private static void ReadOnlyAndUnverifiedReplica(Fixture f)
    {
        var station = f.Smelter();
        var input = ProductionPlanner.Inputs(station, false).First();
        f.Add(f.Near.GetInventory(), input, 2, 0, 0);
        var inventories = new[] { f.Bag, f.Near.GetInventory(), f.Far.GetInventory() };
        var states = new[] { State(station), State(f.Near), State(f.Far) };
        var data = states.Select(PayloadDigest.Of).ToArray();
        var owners = states.Select(z => (z.GetOwner(), z.OwnerRevision, z.DataRevision)).ToArray();
        var stock = inventories.Select(Save).ToArray();
        int notifications = 0;
        Action notification = () => ++notifications;
        var patches = new Harmony("CFC.Tests.HoverReadOnly");
        try
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(ZNetView)).Where(m => m.Name == "InvokeRPC"))
                patches.Patch(method, prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(ObserveRpc)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(Container), "Load", Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(ObserveLoad)));
            foreach (var inventory in inventories) inventory.m_onChanged += notification;
            rpcCalls = loadCalls = 0; observing = true;
            for (int i = 0; i < 30; ++i) API.GetStationHoverPreview(station, i % 2 != 0, i % 3 == 0);
            Check(rpcCalls == 0 && loadCalls == 0 && notifications == 0 && !ChestAuthority.IsBusy,
                "Hover query sent an RPC, loaded an inventory, notified a mutation or started ownership work");
            for (int i = 0; i < states.Length; ++i)
                Check(data[i].Equals(PayloadDigest.Of(states[i])) && owners[i] == (states[i].GetOwner(), states[i].OwnerRevision, states[i].DataRevision) &&
                    stock[i].SequenceEqual(Save(inventories[i])), "Hover query changed stock, ownership or replicated station data");

            // Detached completed grant plus stale managed inventory: outside a
            // read-only scope ReplicaTrusted can force Load here. Hover must not.
            var state = State(f.Near);
            var claim = HoldDetachedProof(f.Near);
            var unverified = Proofs;
            try
            {
                f.Near.GetInventory().GetAllItems().Single().m_stack = 9;
                void CheckPreview(Action query)
                {
                    ChestCatalog.Invalidate();
                    query();
                    Check(loadCalls == 0 && rpcCalls == 0 && notifications == 0 && !claim.PayloadVerified &&
                        unverified.ContainsKey(state.m_uid) && f.Near.GetInventory().GetAllItems().Single().m_stack == 9,
                        "Preview completed a detached ownership proof or force-loaded stale managed inventory");
                }
                CheckPreview(() => API.GetStationHoverPreview(station, false, false));
                CheckPreview(() => Check(API.GetStationInputs(station).Length == 0, "Station inputs exposed quarantined stock"));
                CheckPreview(() => Check(API.CountStationFuel(station) == 0, "Unexpected station fuel"));
                var costs = new[] { input.name };
                CheckPreview(() => Check(API.GetAvailableMaterialUnits(f.Player, costs, new[] { 1 }, 10, null) == 0,
                    "Material preview exposed quarantined stock"));

                // The container can become busy while the last preview is still cached.
                var inUse = AccessTools.FieldRefAccess<Container, bool>("m_inUse");
                inUse(f.Near) = true;
                try
                {
                    Check(!ChestCatalog.Nearby(f.Player).Contains(f.Near) && loadCalls == 0 && !claim.PayloadVerified,
                        "Cached proof recovery tried to reload a chest that is now in use");
                }
                finally { inUse(f.Near) = false; }

                // A new action in the same frame must recheck the authoritative two items.
                int committed = 0;
                int duringLoad = -1;
                void ObserveRecovery()
                {
                    if (!claim.PayloadVerified) duringLoad = API.GetAvailableMaterialUnits(f.Player, costs, new[] { 1 }, 10, null);
                }
                f.Near.GetInventory().m_onChanged += ObserveRecovery;
                try
                {
                    using (API.RequestMaterialUse(f.Player, costs, new[] { 1 }, 1, null, () => true,
                        (_, receipt) => receipt(), _ => { }, (count, _) => committed = count))
                        MaterialOperations.Update();
                }
                finally { f.Near.GetInventory().m_onChanged -= ObserveRecovery; }
                Check(committed == 1 && duringLoad == 0 && claim.PayloadVerified && !unverified.ContainsKey(state.m_uid) &&
                    f.Near.GetInventory().GetAllItems().Single().m_stack == 1, "Fresh action did not pay once from verified stock");
            }
            finally { unverified.Remove(state.m_uid); }
        }
        finally
        {
            observing = false;
            foreach (var inventory in inventories) inventory.m_onChanged -= notification;
            patches.UnpatchSelf();
        }
    }

    private static void ObserveRpc() { if (observing) ++rpcCalls; }
    private static Dictionary<ZDOID, List<ChestAuthority.Attempt>> Proofs =>
        (Dictionary<ZDOID, List<ChestAuthority.Attempt>>)Unverified.GetValue(null);

    private static ChestAuthority.Claim HoldDetachedProof(Container chest)
    {
        var state = State(chest);
        if (state.OwnerRevision == 0) state.OwnerRevision = 1;
        var claim = new ChestAuthority.Claim { Target = chest, Remote = true, Granted = true,
            Owner = ZNet.GetUID() + 101, Generation = (ushort)(state.OwnerRevision - 1),
            DataRevision = state.DataRevision, ExpectedPayload = PayloadDigest.Of(state) };
        var attempt = new ChestAuthority.Attempt();
        attempt.Claims.Add(state.m_uid, claim);
        Proofs.Add(state.m_uid, new List<ChestAuthority.Attempt> { attempt });
        ChestCatalog.Invalidate();
        return claim;
    }

    private static void CraftingPanelProofAndPayment(Fixture f)
    {
        var gui = InventoryGui.instance;
        var hiddenFrames = AccessTools.DeclaredField(typeof(InventoryGui), "m_hiddenFrames");
        var previousHiddenFrames = hiddenFrames.GetValue(gui);
        var recipe = ScriptableObject.CreateInstance<Recipe>();
        recipe.m_item = ObjectDB.instance.GetItemPrefab("Club").GetComponent<ItemDrop>();
        var wood = ObjectDB.instance.GetItemPrefab("Wood").GetComponent<ItemDrop>();
        const int needed = 2;
        recipe.m_amount = 1;
        recipe.m_resources = new[] { new Piece.Requirement { m_resItem = wood, m_amount = needed } };
        f.Add(f.Near.GetInventory(), wood, needed + 1, 0, 0);
        var list = AccessTools.DeclaredMethod(typeof(InventoryGui), "UpdateRecipeList");
        var select = AccessTools.DeclaredMethod(typeof(InventoryGui), "SetRecipe");
        var update = AccessTools.DeclaredMethod(typeof(InventoryGui), "UpdateRecipe");
        var poll = AccessTools.DeclaredMethod(typeof(Container), "CheckForChanges");
        var recipes = new List<Recipe> { recipe };
        void Display()
        {
            list.Invoke(gui, new object[] { recipes });
            select.Invoke(gui, new object[] { 0, false });
            update.Invoke(gui, new object[] { f.Player, 0f });
        }
        try
        {
            gui.Show(null);
            var claim = HoldDetachedProof(f.Near);
            f.Near.GetInventory().GetAllItems().Single().m_stack = needed + 9;
            Check(RecipePlanner.Preview(f.Player, recipe, 1, 1, null) == null &&
                RecipePlanner.Rows(f.Player, recipe, 1, 1, null)[0].Available == 0, "Recipe quote exposed pending stock");
            Display();
            var amount = gui.m_recipeRequirementList[0].transform.Find("res_amount").GetComponent<TMP_Text>();
            Check(!claim.PayloadVerified && !gui.m_craftButton.interactable && amount.text == $"0/{needed}",
                "Crafting panel resolved an ownership proof or showed quarantined stock");

            poll.Invoke(f.Near, null);
            Display();
            Check(claim.PayloadVerified && gui.m_craftButton.interactable && amount.text == $"{needed + 1}/{needed}",
                "Crafting panel did not recover after the chest's normal inventory update");
            gui.m_craftButton.onClick.Invoke();
            var lateClaim = HoldDetachedProof(f.Near);
            update.Invoke(gui, new object[] { f.Player, 100f });
            Check(lateClaim.PayloadVerified && f.Near.GetInventory().GetAllItems().Single().m_stack == 1 &&
                f.Bag.CountItems(recipe.m_item.m_itemData.m_shared.m_name) == 1,
                "Recipe timer did not complete exactly one paid craft after a late handoff");
        }
        finally
        {
            Proofs.Remove(State(f.Near).m_uid);
            gui.Hide();
            hiddenFrames.SetValue(gui, previousHiddenFrames);
            UnityEngine.Object.Destroy(recipe);
        }
    }

    private static void ObserveLoad() { if (observing) ++loadCalls; }
    private static byte[] Save(Inventory inventory) { var package = new ZPackage(); inventory.Save(package); return package.GetArray(); }
    private static void NoNext(StationHoverPreview value, string status) => Check(value != null && value.Status == status &&
        value.NextIndex == -1 && value.Planned.All(amount => amount == 0), "Incorrect blocked hover state: expected " + status + ", got " + value?.Status);

    private static void FireplaceFuelPreviewIsReadOnly(Fixture f)
    {
        var fire = f.Fireplace();
        fire.m_canRefill = true; fire.m_infiniteFuel = false; fire.m_canTurnOff = true; fire.m_maxFuel = 10f;
        State(fire).Set(ZDOVars.s_fuel, 2.5f);
        f.Add(f.Bag, fire.m_fuelItem, 2, 0, 0);
        f.Add(f.Near.GetInventory(), fire.m_fuelItem, 5, 0, 0);
        var inventories = new[] { f.Bag, f.Near.GetInventory(), f.Far.GetInventory() };
        var states = new[] { State(fire), State(f.Near), State(f.Far) };
        var stock = inventories.Select(Save).ToArray();
        var payload = states.Select(PayloadDigest.Of).ToArray();
        var revisions = states.Select(z => (z.GetOwner(), z.OwnerRevision, z.DataRevision)).ToArray();
        var patches = new Harmony("CFC.Tests.FireplaceHoverReadOnly");
        int changed = 0;
        Action onChanged = () => ++changed;
        try
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(ZNetView)).Where(m => m.Name == "InvokeRPC"))
                patches.Patch(method, prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(ObserveRpc)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(Container), "Load", Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(ObserveLoad)));
            foreach (var inventory in inventories) inventory.m_onChanged += onChanged;
            rpcCalls = loadCalls = 0; observing = true;
            var one = API.GetStationHoverPreview(fire, true, false);
            var all = API.GetStationHoverPreview(fire, true, true);
            Check(one.Status == "ready" && one.Items.Single() == fire.m_fuelItem && one.Available.Single() == 7 &&
                one.Backpack.Single() == 2 && one.Planned.Single() == 1 && one.NextIndex == 0 &&
                all.Status == "ready" && all.Planned.Single() == 7 && all.FillAll,
                "Fireplace hover lost backpack/chest stock, fractional capacity or single-click fill quantity");
            Check(StationHoverUi.TryResolve(fire.gameObject, out var actual, out bool fuel) && actual == fire && fuel,
                "A native Fireplace hover was not resolved as fuel-only");
            NoNext(API.GetStationHoverPreview(fire, false, true), "unsupported");
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
            for (int i = 0; i < 12; ++i) fire.GetHoverText();
            Check(changed == 0 && rpcCalls == 0 && loadCalls == 0 && !ChestAuthority.IsBusy && !ProductionExecution.IsBusy,
                "Fireplace preview/hint acquired ownership, loaded inventory or mutated production");
            for (int i = 0; i < states.Length; ++i)
                Check(payload[i].Equals(PayloadDigest.Of(states[i])) && revisions[i] == (states[i].GetOwner(), states[i].OwnerRevision, states[i].DataRevision) &&
                    stock[i].SequenceEqual(Save(inventories[i])), "Fireplace hover changed source stock or network state");
        }
        finally
        {
            observing = false;
            foreach (var inventory in inventories) inventory.m_onChanged -= onChanged;
            patches.UnpatchSelf();
        }
        State(fire).Set(ZDOVars.s_fuel, 9.5f);
        NoNext(API.GetStationHoverPreview(fire, true, true), "full");
        fire.m_infiniteFuel = true;
        NoNext(API.GetStationHoverPreview(fire, true, true), "unsupported");
        fire.m_infiniteFuel = false; fire.m_canRefill = false;
        NoNext(API.GetStationHoverPreview(fire, true, true), "unsupported");
        fire.m_canRefill = true;
        State(fire).Set(ZDOVars.s_fuel, 0f);
        fire.m_maxFuel = 300f;
        f.Bag.RemoveAll(); f.Near.GetInventory().RemoveAll();
        f.Add(f.Near.GetInventory(), fire.m_fuelItem, 400, 0, 0);
        Check(API.GetStationHoverPreview(fire, true, true).Planned.Single() == 300,
            "Fireplace fill-all preview still has the old 256-item ceiling");
    }

    private static void FermenterStatePreviewIsReadOnly(Fixture f)
    {
        var station = f.Fermenter();
        var input = ProductionPlanner.Inputs(station, false).First();
        var state = State(station);
        f.Add(f.Bag, input, 2, 0, 0); f.Add(f.Near.GetInventory(), input, 3, 0, 0);
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        string line = FillHintLine();
        SetShelter(station, true, false);
        AssertReadOnly(f, station, () =>
        {
            var preview = API.GetStationHoverPreview(station, false, true);
            Check(preview.Status == "ready" && preview.Items.Single() == input && preview.Available.Single() == 5 &&
                preview.Backpack.Single() == 2 && preview.Planned.Single() == 1 && preview.NextIndex == 0,
                "Empty fermenter preview did not retain one-input capacity and source stock");
            Check(station.GetHoverText().EndsWith(line, StringComparison.Ordinal) &&
                StationHoverUi.TryResolve(station.gameObject, out var actual, out bool fuel) && actual == station && !fuel,
                "Native fermenter add hover was not resolved or did not expose its fill shortcut");
            NoNext(API.GetStationHoverPreview(station, true, true), "unsupported");
            CheckFineDiningFermenterPreview(station, preview);
        });
        SetShelter(station, false, false);
        NoNext(API.GetStationHoverPreview(station, false, true), "need-roof");
        CheckFineDiningFermenterPreview(station, API.GetStationHoverPreview(station, false, true));
        Check(station.GetHoverText().Contains(Localization.instance.Localize("$piece_fermenter_needroof")) &&
            !station.GetHoverText().Contains(line), "Roof-blocked fermenter advertised an insertion");
        SetShelter(station, true, true);
        NoNext(API.GetStationHoverPreview(station, false, true), "exposed");
        CheckFineDiningFermenterPreview(station, API.GetStationHoverPreview(station, false, true));
        Check(!station.GetHoverText().Contains(line), "Exposed fermenter advertised an insertion");
        SetShelter(station, true, false);
        state.Set(ZDOVars.s_content, input.name.GetStableHashCode());
        f.SetFermenterRemaining(station, 70d);
        AssertReadOnly(f, station, () =>
        {
            for (int i = 0; i < 6; ++i)
            {
                NoNext(API.GetStationHoverPreview(station, false, true), "fermenting");
                CheckFineDiningFermenterPreview(station, API.GetStationHoverPreview(station, false, true));
                Check(!station.GetHoverText().Contains(line), "Fermenting hover advertised an insertion");
            }
        });
        // Cover refresh here would reset startTime. Read-only queries must keep
        // that precise timer even while the cached shelter state is obstructed.
        SetShelter(station, false, true);
        AssertReadOnly(f, station, () => NoNext(API.GetStationHoverPreview(station, false, true), "need-roof"));
        f.SetFermenterRemaining(station, -1d);
        AssertReadOnly(f, station, () =>
        {
            NoNext(API.GetStationHoverPreview(station, false, true), "collect");
            CheckFineDiningFermenterPreview(station, API.GetStationHoverPreview(station, false, true));
            string text = station.GetHoverText();
            Check(text.Contains(Localization.instance.Localize("$piece_fermenter_tap")) && !text.Contains(line),
                "Completed fermenter tap instruction was replaced by a fill action");
        });
        Check(StationHoverRouting.AllowStandalone(station, false) == !Chainloader.PluginInfos.ContainsKey("sighsorry.FineDining"),
            "Fermenter icon ownership did not match the active FineDining provider");
        CheckFineDiningFermenterOwnership(f, station);
    }

    private static void CheckFineDiningFermenterPreview(Fermenter station, StationHoverPreview expected)
    {
        if (!Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var plugin)) return;
        var assembly = plugin.Instance.GetType().Assembly;
        var adapter = assembly.GetType("FineDining.CraftFromCompatibility", true);
        // The consumer reads actual modifier state. Ask for the matching variant
        // here while retaining the same authoritative status and stock assertions.
        var actual = AccessTools.DeclaredMethod(adapter, "GetStationHoverPreview").Invoke(null, new object[] { station, false });
        Check(actual != null, "FineDining ignored the Fermenter preview contract");
        var type = actual.GetType();
        var current = API.GetStationHoverPreview(station, false, API.IsStationFillAllRequested());
        Check((string)AccessTools.Property(type, "Status").GetValue(actual) == expected.Status &&
            ((IReadOnlyList<ItemDrop>)AccessTools.Property(type, "Items").GetValue(actual)).SequenceEqual(current.Items) &&
            ((IReadOnlyList<int>)AccessTools.Property(type, "Available").GetValue(actual)).SequenceEqual(current.Available) &&
            ((IReadOnlyList<int>)AccessTools.Property(type, "Planned").GetValue(actual)).SequenceEqual(current.Planned) &&
            ((IReadOnlyList<int>)AccessTools.Property(type, "Backpack").GetValue(actual)).SequenceEqual(current.Backpack) &&
            (int)AccessTools.Property(type, "NextIndex").GetValue(actual) == current.NextIndex,
            "FineDining Fermenter preview lost blocked state, source counts or next input");
        var resolver = assembly.GetType("FineDining.StationInputResolver", true);
        AccessTools.DeclaredMethod(resolver, "ShowFermenter").Invoke(null, new object[] { station });
        var candidates = ((IEnumerable)AccessTools.DeclaredMethod(resolver, "BuildPreviewCandidates").Invoke(null, new[] { actual, (object)20 })).Cast<object>().ToArray();
        Check(candidates.Length == (current.Status == "ready" ? current.Items.Count : 0) && candidates.Select((candidate, index) =>
            (bool)AccessTools.Property(candidate.GetType(), "IsNext").GetValue(candidate) ==
            (current.Status == "ready" && current.NextIndex == index)).All(value => value),
            "FineDining Fermenter candidates did not preserve the API next-input decision");
    }

    private static void CheckFineDiningFermenterOwnership(Fixture f, Fermenter station)
    {
        if (!Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var plugin)) return;
        var assembly = plugin.Instance.GetType().Assembly;
        var api = assembly.GetType("FineDining.ProductionIntegration", true);
        var ownership = api.GetMethod("GetStationHoverOwnership");
        Check(Equals(api.GetProperty("SupportsFermenterHoverOwnership")?.GetValue(null), true) &&
            Equals(ownership.Invoke(null, new object[] { station, false }), 2),
            "FineDining Fermenter ownership capability is missing or state-dependent");
        var module = assembly.GetType("FineDining.StationModule", true);
        var rows = (ConfigEntry<int>)AccessTools.Property(module, "FermenterRows").GetValue(null);
        int previous = rows.Value;
        try
        {
            rows.Value = 0;
            Check(Equals(ownership.Invoke(null, new object[] { station, false }), 1) && !StationHoverRouting.AllowStandalone(station, false),
                "FineDining zero-row Fermenter hiding was overridden by CFC");
            Check(!FineDiningVisible(assembly), "FineDining zero-row Fermenter ownership retained its card");
        }
        finally { rows.Value = previous; }
        // Simulate an older provider with the existing general contract but no
        // Fermenter facet. Only that legacy target must be deferred to its UI.
        StationHoverRouting.Reset();
        Check(!StationHoverRouting.AllowStandalone(station, false), "Current Fermenter ownership binding failed");
        AccessTools.DeclaredField(typeof(StationHoverRouting), "fermenterOwnershipSupported").SetValue(null, false);
        try
        {
            Check(!StationHoverRouting.AllowStandalone(station, false) && StationHoverRouting.AllowStandalone(f.Smelter(), true) &&
                StationHoverRouting.AllowStandalone(f.Shield(), true) && StationHoverRouting.AllowStandalone(f.Turret(), false),
                "Missing Fermenter facet either duplicated its cards or suppressed unrelated fallback targets");
        }
        finally { StationHoverRouting.Reset(); }
        State(station).Set(ZDOVars.s_content, 0); State(station).Set(ZDOVars.s_startTime, 0L);
        SetShelter(station, true, false);
        var legacy = new Harmony("CFC.Tests.FermenterPartialProvider");
        try
        {
            legacy.Patch(AccessTools.DeclaredMethod(typeof(API), nameof(API.GetStationHoverPreview)),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(OverrideFermenterPreview)));
            var resolver = assembly.GetType("FineDining.StationInputResolver", true);
            fermenterPreviewOverride = "unsupported";
            AccessTools.DeclaredMethod(resolver, "ShowFermenter").Invoke(null, new object[] { station });
            Check(FineDiningVisible(assembly) && InputCards().All(card => !Labels(card).Any(text => text.StartsWith("×", StringComparison.Ordinal))),
                "Older CFC with an unsupported Fermenter API suppressed existing native/bag hints");
            foreach (string authoritativeEmpty in new[] { "ready", "unavailable" })
            {
                fermenterPreviewOverride = authoritativeEmpty;
                AccessTools.DeclaredMethod(resolver, "ShowFermenter").Invoke(null, new object[] { station });
                Check(!FineDiningVisible(assembly), "Authoritative empty Fermenter preview incorrectly fell back to bag hints");
            }
        }
        finally { fermenterPreviewOverride = null; legacy.UnpatchSelf(); }
    }

    private static bool OverrideFermenterPreview(Component station, bool fillAll, ref StationHoverPreview __result)
    {
        if (!(station is Fermenter) || fermenterPreviewOverride == null) return true;
        __result = new StationHoverPreview(fermenterPreviewOverride, Array.Empty<ItemDrop>(), Array.Empty<int>(),
            Array.Empty<int>(), Array.Empty<int>(), -1, fillAll);
        return false;
    }

    private static bool FineDiningVisible(Assembly assembly)
    {
        var type = assembly.GetType("FineDining.StationHintUi", true);
        var instance = AccessTools.Field(type, "_instance").GetValue(null);
        var root = instance == null ? null : (GameObject)AccessTools.Field(type, "_root").GetValue(instance);
        return root && root.activeInHierarchy;
    }

    private static void ShieldFuelSwitchPreviewIsReadOnly(Fixture f)
    {
        var station = f.Shield();
        var inputs = ProductionPlanner.Inputs(station, true).Distinct().Take(2).ToArray();
        Check(inputs.Length > 0 && station.m_addFuelSwitch, "Native shield has no fuel input/switch");
        var first = inputs[0]; var second = inputs.Length > 1 ? inputs[1] : first;
        station.m_maxFuel = 10; station.m_defaultFuel = 3;
        Check(State(station).GetFloat(ZDOVars.s_fuel, -9876f) == -9876f && ProductionFacilities.ShieldFuel(station) == 3f,
            "Native shield default fuel was not read from an absent replicated fuel key");
        f.Add(f.Bag, second, 2, 0, 0); f.Add(f.Near.GetInventory(), first, 9, 0, 0);
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        string line = FillHintLine();
        AssertReadOnly(f, station, () =>
        {
            var preview = API.GetStationHoverPreview(station, true, true);
            Check(preview.Status == "ready" && preview.Items[0] == second && preview.Available.Sum() == 11 &&
                preview.Planned.Sum() == 7 && preview.Backpack.Sum() == 2 && preview.NextIndex == 0,
                "Shield fuel preview ignored native default fuel, backpack priority or remaining capacity");
            NoNext(API.GetStationHoverPreview(station, false, false), "unsupported");
            Check(StationHoverUi.TryResolve(station.m_addFuelSwitch.gameObject, out var actual, out bool fuel) && actual == station && fuel,
                "Native shield fuel switch did not resolve independently from attack hover");
            Check(station.m_addFuelSwitch.GetHoverText().EndsWith(line, StringComparison.Ordinal),
                "Shield fuel switch did not expose the configured fill shortcut");
            Check(!StationHoverUi.TryResolve(station.gameObject, out _, out _) && !station.GetHoverText().Contains(line),
                "Shield attack hover incorrectly became a fuel input target");
        });
        State(station).Set(ZDOVars.s_fuel, 9.5f);
        NoNext(API.GetStationHoverPreview(station, true, true), "full");
        Check(StationHoverRouting.AllowStandalone(station, true), "FineDining suppressed its unsupported shield fuel hover");
    }

    private static void TurretAmmoPreviewIsReadOnly(Fixture f)
    {
        var station = f.Turret();
        var inputs = ProductionPlanner.Inputs(station, false).Distinct().Take(2).ToArray();
        Check(inputs.Length == 2, "Native turret fixture needs two allowed ammo types");
        var a = inputs[0]; var b = inputs[1];
        station.m_maxAmmo = 8;
        f.Add(f.Bag, b, 2, 0, 0); f.Add(f.Bag, a, 3, 1, 0);
        f.Add(f.Near.GetInventory(), a, 5, 0, 0); f.Add(f.Near.GetInventory(), b, 7, 1, 0);
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        string line = FillHintLine();
        AssertReadOnly(f, station, () =>
        {
            var preview = API.GetStationHoverPreview(station, false, true);
            Check(preview.Status == "ready" && preview.Items.SequenceEqual(new[] { b }) && preview.Available.Single() == 9 &&
                preview.Backpack.Single() == 2 && preview.Planned.Single() == 8 && preview.NextIndex == 0,
                "Empty turret bulk preview mixed ammo types or ignored the first bag slot");
            NoNext(API.GetStationHoverPreview(station, true, false), "unsupported");
            string text = station.GetHoverText();
            Check(text.EndsWith(line, StringComparison.Ordinal) && text.Contains(Localization.instance.Localize("$piece_turret_target_set")) &&
                StationHoverUi.TryResolve(station.gameObject, out var actual, out bool fuel) && actual == station && !fuel,
                "Turret hover lost its native trophy-target instruction or configured fill action");
        });
        State(station).Set(ZDOVars.s_ammo, 2); State(station).Set(ZDOVars.s_ammoType, a.name);
        var loaded = API.GetStationHoverPreview(station, false, true);
        Check(loaded.Items.SequenceEqual(new[] { a }) && loaded.Available.Single() == 8 && loaded.Planned.Single() == 6,
            "Loaded turret offered the incompatible earlier bag ammo type");
        station.m_defaultAmmo = b; StationHoverQueries.Reset();
        var configured = API.GetStationHoverPreview(station, false, true);
        Check(configured.Items.SequenceEqual(new[] { b }) && configured.Planned.Single() == 6,
            "Turret preview ignored the native default-ammo override");
        station.m_defaultAmmo = null;
        State(station).Set(ZDOVars.s_ammo, 0);
        f.Bag.RemoveAll();
        var stored = API.GetStationHoverPreview(station, false, true);
        Check(stored.Items.SequenceEqual(new[] { a }) && stored.Planned.Single() == 5,
            "Chest-only turret preview lost allowed-ammo order or mixed two types to fill capacity");
        var trophy = station.m_configTargets.FirstOrDefault(target => target.m_item).m_item;
        Check(trophy, "Native turret trophy fixture is missing");
        f.Add(f.Bag, trophy, 1, 0, 0);
        station.m_allowedAmmo.Add(new Turret.AmmoType { m_ammo = trophy });
        StationHoverQueries.Reset();
        Check(!API.GetStationHoverPreview(station, false, true).Items.Contains(trophy),
            "A target-selection trophy became an automatic ammo candidate");
        State(station).Set(ZDOVars.s_ammo, station.m_maxAmmo);
        NoNext(API.GetStationHoverPreview(station, false, true), "full");
        Check(StationHoverRouting.AllowStandalone(station, false), "FineDining suppressed its unsupported turret hover");
    }

    private static string FillHintLine()
    {
        return StationFillHint.FormatLine(Plugin.FillAllKey.Value, Localization.instance.Localize("$KEY_Use"));
    }

    private static void InventoryInputOrderHint(Fixture f, bool screenshots)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var foods = ProductionPlanner.Inputs(station, false).Distinct().Take(2).ToArray();
        string inventory = ModText.Get("input_order");
        string chest = ModText.Get("chest_input_order");
        string hint = inventory + "\n" + chest;
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        bool fineDining = Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var provider);
        if (fineDining) Plugin.ShowStationIconsAndTimers.Value = false;

        void AssertHint(bool expected)
        {
            f.Hover(station, false);
            RunCrosshair(f, station, false);
            string text = Hud.instance.m_hoverName.text;
            int offset = text.IndexOf(hint, StringComparison.Ordinal);
            Check((offset >= 0) == expected && text.Contains(inventory) == expected && text.Contains(chest) == expected &&
                offset == text.LastIndexOf(hint, StringComparison.Ordinal),
                $"Expected hint={expected} exactly once when shown. Hover: {text}");
            if (expected)
            {
                var label = Hud.instance.m_hoverName;
                label.ForceMeshUpdate();
                var letters = label.textInfo.characterInfo.Take(label.textInfo.characterCount)
                    .Where(c => c.index >= offset && c.index < offset + hint.Length && c.isVisible).ToArray();
                Check(letters.Length == hint.Count(c => !char.IsWhiteSpace(c)) &&
                    letters.All(c => c.color.r == 255 && c.color.g == 215 && c.color.b == 90),
                    "The inventory and chest hints were clipped or lost the next item's gold");
            }
        }

        AssertHint(true); // Even an empty facility and empty inventories explain input order.
        Plugin.SearchRange.Value = 0f;
        RunCrosshair(f, station, false);
        Check(Hud.instance.m_hoverName.text.Contains(inventory) && !Hud.instance.m_hoverName.text.Contains(chest),
            "Inventory-only mode advertised a chest preference");
        Plugin.SearchRange.Value = 20f;
        var smelter = f.Smelter();
        f.Hover(smelter, true);
        RunCrosshair(f, smelter, true);
        Check(Hud.instance.m_hoverName.text.Contains(inventory) && !Hud.instance.m_hoverName.text.Contains(chest),
            "Single-fuel input advertised a chest preference");
        f.Hover(smelter, false);
        RunCrosshair(f, smelter, false);
        Check(Hud.instance.m_hoverName.text.Contains(hint), "Switching from fuel to ore did not restore both lines");
        f.Add(f.Near.GetInventory(), foods[0], 3, 0, 0);
        f.Add(f.Near.GetInventory(), foods[1], 3, 1, 0);
        AssertHint(true);
        string text = Hud.instance.m_hoverName.text;
        Check(text.Contains(FillHintLine()) && text.IndexOf(FillHintLine(), StringComparison.Ordinal) < text.IndexOf(hint, StringComparison.Ordinal),
            "Chest-only order hint did not follow the fill shortcut");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "input-order.png");
        f.Add(f.Bag, foods[0], 2, 3, 1);
        AssertHint(true);
        f.Add(f.Bag, foods[1], 2, 0, 0);
        AssertHint(true);
        var preview = API.GetStationHoverPreview(station, false, false);
        Check(preview.Items[preview.NextIndex] == foods[1], "Top-left food was not the next input");
        Plugin.ShowInputOrderHint.Value = false;
        AssertHint(false);
        Plugin.ShowInputOrderHint.Value = true;
        AssertHint(true);

        var rows = fineDining ? (ConfigEntry<int>)AccessTools.Property(
            provider.Instance.GetType().Assembly.GetType("FineDining.StationModule", true), "CookingStationRows").GetValue(null)
            : Plugin.HoverRows;
        int saved = rows.Value;
        try
        {
            rows.Value = 0;
            AssertHint(true);
            rows.Value = 1;
            State(station).Set("slot0", foods[0].name);
            AssertHint(true); // The cooking progress row occupies the only row.
        }
        finally { rows.Value = saved; }
        State(station).Set("slot0", station.m_conversion.First(c => c.m_from == foods[0]).m_to.name);
        AssertHint(true); // Collection still takes precedence over insertion.
        Plugin.ShowStationIconsAndTimers.Value = false;
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.None);
        AssertHint(true);
        Hovering(f.Player) = f.Near.gameObject;
        AccessTools.DeclaredMethod(typeof(Hud), "UpdateCrosshair").Invoke(Hud.instance, new object[] { f.Player, 0f });
        Check(!Hud.instance.m_hoverName.text.Contains(hint), "Input hint remained after looking at a chest");
    }

    private static void SetShelter(Fermenter station, bool roof, bool exposed)
    {
        AccessTools.DeclaredField(typeof(Fermenter), "m_hasRoof").SetValue(station, roof);
        AccessTools.DeclaredField(typeof(Fermenter), "m_exposed").SetValue(station, exposed);
    }

    private static void AssertReadOnly(Fixture f, Component station, Action query)
    {
        var inventories = new[] { f.Bag, f.Near.GetInventory(), f.Far.GetInventory() };
        var states = new[] { State(station), State(f.Near), State(f.Far) };
        var stock = inventories.Select(Save).ToArray();
        var payload = states.Select(PayloadDigest.Of).ToArray();
        var revisions = states.Select(z => (z.GetOwner(), z.OwnerRevision, z.DataRevision)).ToArray();
        int notifications = 0; Action changed = () => ++notifications;
        var patches = new Harmony("CFC.Tests.FacilityHoverReadOnly");
        try
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(ZNetView)).Where(m => m.Name == "InvokeRPC"))
                patches.Patch(method, prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(ObserveRpc)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(Container), "Load", Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(ObserveLoad)));
            foreach (var inventory in inventories) inventory.m_onChanged += changed;
            observing = true; rpcCalls = loadCalls = 0;
            query();
            Check(rpcCalls == 0 && loadCalls == 0 && notifications == 0 && !ChestAuthority.IsBusy && !ProductionExecution.IsBusy,
                station.GetType().Name + " hover started a transaction, RPC or inventory load/mutation");
            for (int i = 0; i < states.Length; ++i)
                Check(payload[i].Equals(PayloadDigest.Of(states[i])) && revisions[i] == (states[i].GetOwner(), states[i].OwnerRevision, states[i].DataRevision) &&
                    stock[i].SequenceEqual(Save(inventories[i])), station.GetType().Name + " hover changed stock or replicated state");
        }
        finally
        {
            observing = false;
            foreach (var inventory in inventories) inventory.m_onChanged -= changed;
            patches.UnpatchSelf();
        }
    }

    private static void ConfiguredFillShortcutHints(Fixture f)
    {
        Check(Plugin.HoverPatchesReady && Localization.instance != null, "Native hover patches/localization are unavailable");
        var fire = f.Fireplace();
        fire.m_canRefill = true; fire.m_infiniteFuel = false;
        State(fire).Set(ZDOVars.s_fuel, 0f);
        var smelter = f.Smelter();
        var cooking = f.Cooking(); cooking.m_requireFire = false;
        string use = Localization.instance.Localize("$KEY_Use");
        Check(!string.IsNullOrEmpty(use) && use != "$KEY_Use", "Native Use binding did not localize");
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        string line = StationFillHint.FormatLine(Plugin.FillAllKey.Value, use);
        Check(line.Contains("Shift + " + use), "Default shortcut text hard-coded E instead of the native Use binding");
        var actual = fire.GetHoverText();
        Check(actual.EndsWith(line, StringComparison.Ordinal) && actual.Contains(Localization.instance.Localize(fire.m_name)),
            "Fireplace native hover text did not preserve its name and append the fill shortcut");
        Check(StationFillHint.Append(fire, true, actual) == actual, "An existing fill instruction was appended twice");
        Check(smelter.m_addOreSwitch.GetHoverText().EndsWith(line, StringComparison.Ordinal) &&
            smelter.m_addWoodSwitch.GetHoverText().EndsWith(line, StringComparison.Ordinal),
            "Smelter input/fuel switches did not expose the configured one-click action");
        var cookingHover = (Hoverable)cooking.m_addFoodSwitch ?? cooking;
        Check(cookingHover.GetHoverText().EndsWith(line, StringComparison.Ordinal),
            "Cooking input did not expose the configured one-click action");
        var food = cooking.m_conversion.First(c => c?.m_from && c.m_to);
        State(cooking).Set("slot0", food.m_to.name); State(cooking).Set("slotstatus0", 1);
        Check(!cookingHover.GetHoverText().Contains(line), "A collect interaction incorrectly advertised filling inputs");

        Plugin.HoverRows.Value = 0; Plugin.ShowStationIconsAndTimers.Value = false;
        Check(fire.GetHoverText().EndsWith(line, StringComparison.Ordinal),
            "Hiding standalone icons also hid the input instruction");
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.F, KeyCode.LeftControl);
        string configured = StationFillHint.FormatLine(Plugin.FillAllKey.Value, use);
        Check(configured.Contains("Ctrl + F") && fire.GetHoverText().EndsWith(configured, StringComparison.Ordinal) &&
            StationFillHint.FormatLine(Plugin.FillAllKey.Value, "Rebound Use").Contains("Ctrl + F + Rebound Use"),
            "Changed modifier configuration or resolved Use text was cached incorrectly");
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.None);
        Check(!fire.GetHoverText().Contains(configured), "An unbound fill shortcut still advertised the previous action");
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        Plugin.SearchRange.Value = 0;
        Check(fire.GetHoverText().Contains(line), "Inventory-only mode hid the fill action");
        Check(StationHoverRouting.AllowStandalone(fire, true), "FineDining's unsupported Fireplace target suppressed standalone fuel icons");
    }

    private static void RendererAndRouting(Fixture f, bool screenshots)
    {
        Check(Hud.instance && InventoryGui.instance && InventoryGui.instance.m_playerGrid, "Native HUD/template is missing");
        var station = f.Smelter();
        var inputs = ProductionPlanner.Inputs(station, false).Take(2).ToArray();
        f.Add(f.Bag, inputs[1], 3, 0, 0);
        f.Add(f.Near.GetInventory(), inputs[0], 5, 0, 0);
        f.Add(f.Bag, station.m_fuelItem, 4, 1, 0);
        f.Hover(station, false);
        var ready = API.GetStationHoverPreview(station, false, false);
        Check(StationHoverUi.Show(Hud.instance, ready) && StationHoverUi.Visible && StationHoverUi.VisibleCount == 2,
            "Standalone renderer did not create one cell per candidate");
        Check(StationHoverUi.Root.GetComponentsInChildren<Graphic>(true).All(g => !g.raycastTarget),
            "Hover hints intercept pointer input");
        var oldRoot = StationHoverUi.Root;
        string[] oldText = oldRoot.GetComponentsInChildren<TMP_Text>(true).Select(t => t.text).ToArray();
        StationHoverUi.Hide();
        Check(StationHoverUi.Show(Hud.instance, ready) && StationHoverUi.Root == oldRoot &&
            oldText.SequenceEqual(oldRoot.GetComponentsInChildren<TMP_Text>(true).Select(t => t.text)),
            "Hide/show of the same cached preview recreated its pool or lost row text");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "standalone-inputs.png");
        Check(StationHoverUi.Show(Hud.instance, API.GetStationHoverPreview(station, true, true)) && StationHoverUi.VisibleCount == 1,
            "Fuel preview did not render its own row");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "standalone-fuel.png");
        if (screenshots)
        {
            var cookingPreview = f.Cooking(); cookingPreview.m_requireFire = false;
            f.Add(f.Bag, ProductionPlanner.Inputs(cookingPreview, false).First(), 3, 2, 0);
            f.Hover(cookingPreview, false);
            Check(StationHoverUi.Show(Hud.instance, API.GetStationHoverPreview(cookingPreview, false, false)), "Standalone food row did not render");
            Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "standalone-food.png");
            f.Hover(station, false);
        }
        int rows = Plugin.HoverRows.Value;
        Plugin.HoverRows.Value = 0;
        StationHoverUi.Show(Hud.instance, ready);
        Check(!StationHoverUi.Visible, "Zero configured rows did not hide standalone hints");
        Plugin.HoverRows.Value = rows;
        StationHoverUi.Show(Hud.instance, ready);
        Plugin.ShowStationIconsAndTimers.Value = false;
        StationHoverUi.Refresh(Hud.instance, f.Player);
        Check(!StationHoverUi.Visible, "Unavailable API left stale standalone rows visible");
        Plugin.ShowStationIconsAndTimers.Value = true;
        Check(StationHoverUi.Show(Hud.instance, ready), "Renderer did not recover after a temporary unavailable state");
        StationHoverUi.Reset();
        Check(!StationHoverUi.Root && !StationHoverUi.Visible, "Renderer reset retained its root/state");
        Check(StationHoverUi.Show(Hud.instance, ready), "Renderer could not recreate after reset");
        var invalid = new StationHoverPreview("ready", ready.Items.ToArray(), Array.Empty<int>(), ready.Planned.ToArray(),
            ready.Backpack.ToArray(), ready.NextIndex, false);
        Check(!StationHoverUi.Show(Hud.instance, invalid) && !StationHoverUi.Visible && StationHoverUi.VisibleCount == 0,
            "Failed preview rendering left stale or partial rows visible");
        StationHoverUi.Reset();
        CheckFineDining(f, station, screenshots);
        var fire = f.Fireplace();
        fire.m_canRefill = true; fire.m_infiniteFuel = false; State(fire).Set(ZDOVars.s_fuel, 0f);
        f.Add(f.Bag, fire.m_fuelItem, 2, 3, 0);
        Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.LeftShift);
        f.Hover(fire, true);
        RunCrosshair(f, fire, true);
        Check(StationHoverUi.Visible && StationHoverUi.VisibleCount == 1,
            "Native Fireplace fuel hover did not render its one standalone icon");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "fireplace-fuel-shortcut.png");
        NewFacilityRenderers(f, screenshots);
    }

    private static void NewFacilityRenderers(Fixture f, bool screenshots)
    {
        f.Bag.RemoveAll(); f.Near.GetInventory().RemoveAll(); f.Far.GetInventory().RemoveAll();
        var fermenter = f.Fermenter(); SetShelter(fermenter, true, false);
        var fermentInput = ProductionPlanner.Inputs(fermenter, false).First();
        f.Add(f.Bag, fermentInput, 2, 0, 0); f.Add(f.Near.GetInventory(), fermentInput, 3, 0, 0);
        f.Hover(fermenter, false); RunCrosshair(f, fermenter, false);
        if (Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var fineDining))
        {
            Check(!StationHoverUi.Visible && FineDiningVisible(fineDining.Instance.GetType().Assembly),
                "Fermenter did not have exactly the FineDining renderer active");
            CheckFineDiningFermenterPreview(fermenter, API.GetStationHoverPreview(fermenter, false, false));
            LayoutFineDining();
        }
        else Check(StationHoverUi.Visible && StationHoverUi.VisibleCount == 1,
            "Native fermenter hover did not render its standalone input icon");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "fermenter-input-shortcut.png");

        var shield = f.Shield();
        State(shield).Set(ZDOVars.s_fuel, 0f);
        f.Add(f.Bag, shield.m_fuelItems.First(x => x), 2, 1, 0);
        f.Hover(shield, true); RunCrosshair(f, shield, true);
        Check(StationHoverUi.Visible && StationHoverUi.VisibleCount == 1,
            "Native shield fuel switch did not render its standalone fuel icon");
        Check(!fineDining?.Instance || !FineDiningVisible(fineDining.Instance.GetType().Assembly),
            "Shield fuel hover retained a duplicate FineDining card");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "shield-fuel-shortcut.png");
        f.Hover(shield, false); StationHoverUi.Refresh(Hud.instance, f.Player);
        Check(!StationHoverUi.Visible, "Shield attack hover retained stale fuel icons");

        var turret = f.Turret();
        var ammo = ProductionPlanner.Inputs(turret, false).First();
        f.Add(f.Bag, ammo, 2, 2, 0); f.Add(f.Near.GetInventory(), ammo, 3, 1, 0);
        f.Hover(turret, false); RunCrosshair(f, turret, false);
        Check(StationHoverUi.Visible && StationHoverUi.VisibleCount == 1,
            "Native turret hover did not render its standalone ammo icon");
        Check(!fineDining?.Instance || !FineDiningVisible(fineDining.Instance.GetType().Assembly),
            "Turret hover retained a duplicate FineDining card");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "turret-ammo-shortcut.png");
    }

    private static void CheckFineDining(Fixture f, Smelter station, bool screenshots)
    {
        StationHoverRouting.Reset();
        if (!Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var plugin))
        {
            Check(StationHoverRouting.AllowStandalone(station, false) && StationHoverRouting.AllowStandalone(station, true),
                "Absent FineDining suppressed standalone hints");
            if (screenshots)
            {
                f.Hover(station, false);
                RunCrosshair(f, station, false);
                Check(StationHoverUi.Visible && StationHoverUi.VisibleCount == 2, "Native HUD crosshair hook did not display standalone hints");
                Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "standalone-native-hover.png");
            }
            return;
        }
        var assembly = plugin.Instance.GetType().Assembly;
        var integration = assembly.GetType("FineDining.ProductionIntegration", true);
        var contract = integration.GetProperty("HoverContractVersion");
        var ownership = integration.GetMethod("GetStationHoverOwnership");
        Check(contract != null && Equals(contract.GetValue(null), 1) && ownership != null, "FineDining hover contract is unavailable");
        Check(!StationHoverRouting.AllowStandalone(station, false) && StationHoverRouting.AllowStandalone(station, true),
            "FineDining ore handling or unsupported fuel routing is incorrect");
        var module = assembly.GetType("FineDining.StationModule", true);
        var rowEntry = (ConfigEntry<int>)AccessTools.Property(module, "SmelterRows").GetValue(null);
        int previousRows = rowEntry.Value;
        try
        {
            rowEntry.Value = 0;
            Check(Equals(ownership.Invoke(null, new object[] { station, false }), 1) && !StationHoverRouting.AllowStandalone(station, false),
                "FineDining's intentional zero-row hiding was overridden");
        }
        finally { rowEntry.Value = previousRows; }
        var contractPatches = new Harmony("CFC.Tests.HoverProviderContract");
        try
        {
            contractPatches.Patch(contract.GetGetMethod(), prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(LegacyVersion)));
            StationHoverRouting.Reset();
            Check(!StationHoverRouting.AllowStandalone(station, false) && !StationHoverRouting.AllowStandalone(station, true),
                "Legacy FineDining without a recognized contract enabled overlapping fallback hints");
            contractPatches.UnpatchSelf(); StationHoverRouting.Reset();
            contractPatches.Patch(ownership, prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(FailedOwnership)));
            Check(!StationHoverRouting.AllowStandalone(station, true), "Failing provider permitted an overlapping fallback renderer");
            contractPatches.UnpatchSelf();
            Check(!StationHoverRouting.AllowStandalone(station, true), "Failing provider was retried before reset");
        }
        finally { contractPatches.UnpatchSelf(); StationHoverRouting.Reset(); }
        Check(StationHoverRouting.AllowStandalone(station, true), "Provider did not recover after contract reset");
        // Discovery must recover from the provider registering after the first query.
        Chainloader.PluginInfos.Remove("sighsorry.FineDining");
        try { StationHoverRouting.Reset(); Check(StationHoverRouting.AllowStandalone(station, false), "Absent-provider rebind fixture failed"); }
        finally { Chainloader.PluginInfos["sighsorry.FineDining"] = plugin; StationHoverRouting.Reset(); }
        Check(!StationHoverRouting.AllowStandalone(station, false), "Late provider registration did not restore renderer ownership");
        f.Hover(station, false);
        StationHoverUi.Refresh(Hud.instance, f.Player);
        Check(!StationHoverUi.Visible, "Handled FineDining ore hints duplicated CFC's root");
        var cooking = f.Cooking(); cooking.m_requireFire = false;
        var food = ProductionPlanner.Inputs(cooking, false).First();
        f.Add(f.Bag, food, 2, 2, 0);
        State(cooking).Set("slot0", food.name);
        State(cooking).Set("slot0", 5f);
        f.Hover(cooking, false);
        var resolver = assembly.GetType("FineDining.StationInputResolver", true);
        AccessTools.DeclaredMethod(resolver, "ShowCookingStation").Invoke(null, new object[] { cooking, cooking.m_addFoodSwitch });
        var hintUi = assembly.GetType("FineDining.StationHintUi", true);
        var hintInstance = AccessTools.Field(hintUi, "_instance").GetValue(null);
        Check(hintInstance != null && (int)AccessTools.Field(hintUi, "_visibleProgressCount").GetValue(hintInstance) > 0 &&
            (int)AccessTools.Field(hintUi, "_visibleInputCount").GetValue(hintInstance) > 0,
            "FineDining did not render both native cooking progress and CFC inputs");
        Hud.instance.m_hoverName.ForceMeshUpdate();
        AccessTools.DeclaredMethod(hintUi, "LateUpdate").Invoke(hintInstance, null);
        StationHoverUi.Refresh(Hud.instance, f.Player);
        Check(!StationHoverUi.Visible, "FineDining cooking progress/input renderer was duplicated");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "finedining-progress-inputs.png");
        AccessTools.DeclaredMethod(hintUi, "Hide").Invoke(null, null);
        f.Hover(station, true);
        if (screenshots) RunCrosshair(f, station, true);
        else StationHoverUi.Show(Hud.instance, API.GetStationHoverPreview(station, true, false));
        Check(StationHoverUi.Visible && StationHoverUi.VisibleCount == 1, "FineDining unsupported smelter fuel did not use CFC hints");
        if (screenshots) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), "finedining-fuel-fallback.png");
    }

    private static void RunCrosshair(Fixture f, Component station, bool fuel)
    {
        bool canShow = (bool)AccessTools.DeclaredMethod(typeof(StationHoverUi), "CanShow").Invoke(null, new object[] { Hud.instance, f.Player });
        bool resolved = StationHoverUi.TryResolve(f.Player.GetHoverObject(), out var actual, out bool actualFuel);
        f.Log($"CFC_HOVER_CONTEXT canShow={canShow} resolved={resolved}/{actual == station}/{actualFuel == fuel} dead={f.Player.IsDead()} " +
            $"teleport={f.Player.IsTeleporting()} cutscene={f.Player.InCutscene()} hud={Hud.instance.IsVisible()} crosshair={Hud.instance.m_crosshair.gameObject.activeInHierarchy} " +
            $"menu={Menu.IsVisible()} inventory={InventoryGui.IsVisible()} console={(global::Console.IsVisible())} store={StoreGui.IsVisible()} input={TextInput.IsVisible()} " +
            $"map={Minimap.IsOpen()} text={TextViewer.instance && TextViewer.instance.IsVisible()} chat={Chat.instance && Chat.instance.HasFocus()}");
        Check(canShow && resolved && actual == station && actualFuel == fuel, "Native hover fixture is not in an eligible HUD/target state");
        AccessTools.DeclaredMethod(typeof(Hud), "UpdateCrosshair").Invoke(Hud.instance, new object[] { f.Player, 0f });
        LayoutFineDining();
    }

    private static void LayoutFineDining()
    {
        if (!Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var plugin)) return;
        var ui = plugin.Instance.GetType().Assembly.GetType("FineDining.StationHintUi", true);
        var instance = AccessTools.Field(ui, "_instance").GetValue(null);
        if (instance != null) AccessTools.DeclaredMethod(ui, "LateUpdate").Invoke(instance, null);
    }

    private static bool LegacyVersion(ref int __result) { __result = 0; return false; }
    private static bool AlwaysFillAll(ref bool __result) { __result = true; return false; }
    private static void FailedOwnership() => throw new InvalidOperationException("CFC_HOVER_EXPECTED provider contract failure");

    private static void Capture(Canvas canvas, string name)
    {
        Check(SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null && canvas,
            "A graphical native canvas is required for screenshots");
        Check(Hud.instance.IsVisible(), "Native HUD is still moved offscreen by the intro");
        Check(!Hud.instance.m_loadingScreen.gameObject.activeInHierarchy || Hud.instance.m_loadingScreen.alpha <= 0.01f,
            "Native loading-screen fade still covers the HUD");
        canvas = canvas.rootCanvas;
        var mode = canvas.renderMode; var oldCamera = canvas.worldCamera; float distance = canvas.planeDistance;
        var oldTarget = RenderTexture.active;
        var owner = new GameObject("CFC hover screenshot camera", typeof(Camera));
        var camera = owner.GetComponent<Camera>();
        // Keep every actual native/FD/CFC Graphic layer without drawing unrelated
        // world meshes that can intersect this camera in a randomly seeded world.
        camera.enabled = false;
        camera.cullingMask = canvas.GetComponentsInChildren<Graphic>().Aggregate(0, (mask, graphic) => mask | (1 << graphic.gameObject.layer));
        Check(camera.cullingMask != 0, "Native HUD has no active graphic layers to capture");
        camera.transform.position = new Vector3(0, 0, -100);
        camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = new Color(.10f, .13f, .16f, 1f);
        camera.nearClipPlane = .01f; camera.farClipPlane = 5f;
        var target = RenderTexture.GetTemporary(Screen.width, Screen.height, 24);
        var texture = new Texture2D(Screen.width, Screen.height, TextureFormat.RGBA32, false);
        try
        {
            File.AppendAllText(Path.Combine(Paths.GameRootPath, "capture-details.txt"), name +
                " hudVisible=" + Hud.instance.IsVisible() + " canvas=" + canvas.name + " enabled=" + canvas.enabled +
                " active=" + canvas.gameObject.activeInHierarchy + " position=" + canvas.transform.position +
                " graphicLayers=" + string.Join(",", canvas.GetComponentsInChildren<Graphic>().Select(g => g.gameObject.layer).Distinct()) + "\n");
            camera.targetTexture = target; canvas.renderMode = RenderMode.ScreenSpaceCamera; canvas.worldCamera = camera; canvas.planeDistance = 1f;
            foreach (var text in canvas.GetComponentsInChildren<TMP_Text>()) text.ForceMeshUpdate();
            Canvas.ForceUpdateCanvases(); camera.Render(); RenderTexture.active = target;
            texture.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0); texture.Apply();
            string directory = Path.Combine(Paths.GameRootPath, "screenshots"); Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, name), texture.EncodeToPNG());
            var pixels = texture.GetPixels32();
            Check(pixels.Where((pixel, index) => index % 31 == 0).Select(pixel => (pixel.r, pixel.g, pixel.b)).Distinct().Take(16).Count() == 16,
                "Captured canvas is blank or lacks rendered UI: " + name);
        }
        finally
        {
            canvas.renderMode = mode; canvas.worldCamera = oldCamera; canvas.planeDistance = distance; RenderTexture.active = oldTarget;
            camera.targetTexture = null; RenderTexture.ReleaseTemporary(target);
            UnityEngine.Object.Destroy(texture); UnityEngine.Object.Destroy(owner);
        }
    }

    private static ZDO State(Component component) => ProductionFacilities.View(component).GetZDO();
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Fixture : IDisposable
    {
        internal readonly Action<string> Log;
        private readonly Vector3 point = new(813f, 155f, 817f);
        private readonly List<GameObject> objects = new();
        private readonly Player previousPlayer = Player.m_localPlayer;
        private readonly bool previousExists = Player.m_localPlayerExists;
        private readonly bool previousSceneEnabled = ZNetScene.instance.enabled;
        private readonly bool previousHudEnabled = MessageHud.instance && MessageHud.instance.enabled;
        private readonly Vector3 previousReference = ZNet.instance.GetReferencePosition();
        private readonly float previousRange = Plugin.SearchRange.Value;
        private readonly bool previousIconsAndTimers = Plugin.ShowStationIconsAndTimers.Value;
        private readonly bool previousOrderHint = Plugin.ShowInputOrderHint.Value;
        private readonly int previousRows = Plugin.HoverRows.Value;
        private readonly float previousScale = Plugin.HoverScale.Value;
        private readonly KeyboardShortcut previousShortcut = Plugin.FillAllKey.Value;
        private double? originalNetTime;
        private readonly string oldHoverText = Hud.instance ? Hud.instance.m_hoverName.text : null;
        private readonly bool oldHudVisible = Hud.instance && Hud.instance.IsVisible();
        private readonly bool oldCrosshairActive = Hud.instance && Hud.instance.m_crosshair.gameObject.activeSelf;
        private readonly bool oldHoverActive = Hud.instance && Hud.instance.m_hoverName.gameObject.activeSelf;
        internal Player Player;
        internal Container Near, Far;
        internal Inventory Bag => Player.GetInventory();
        internal Fixture(Action<string> log) => Log = log;
        internal void Initialize()
        {
            ZNetScene.instance.enabled = false;
            Plugin.SearchRange.Value = 20f;
            Plugin.ShowStationIconsAndTimers.Value = true; Plugin.HoverRows.Value = 2; Plugin.HoverScale.Value = 1f;
            Plugin.ShowInputOrderHint.Value = true;
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.None);
            Player = Spawn(Game.instance.m_playerPrefab, point).GetComponent<Player>();
            Player.SetPlayerID(Game.instance.GetPlayerProfile().GetPlayerID(), "CFC hover fixture"); Player.SetLocalPlayer();
            ZNet.instance.SetReferencePosition(point);
            if (MessageHud.instance) MessageHud.instance.enabled = false;
            // The synthetic local player is ready immediately; the real client's
            // intro may have moved Hud.m_rootObject 10,000 units offscreen earlier.
            // Use the original visibility method and restore it with the fixture.
            if (Hud.instance) { SetHudVisible(Hud.instance, true); Hud.instance.m_crosshair.gameObject.SetActive(true); }
            Bag.RemoveAll(); Far = Chest(point - Vector3.right); Near = Chest(point + Vector3.right * 3f);
            ChestCatalog.Invalidate(); StationHoverQueries.Reset();
        }
        private GameObject Spawn(GameObject prefab, Vector3 position)
        { Check(prefab, "Native hover prefab is missing"); var instance = UnityEngine.Object.Instantiate(prefab, position, Quaternion.identity); objects.Add(instance); return instance; }
        internal Container Chest(Vector3 position)
        {
            var chest = Spawn(ZNetScene.instance.GetPrefab("piece_chest_wood"), position).GetComponent<Container>();
            State(chest).Set(ZDOVars.s_creator, Player.GetPlayerID()); chest.m_checkGuardStone = false; chest.m_privacy = Container.PrivacySetting.Public;
            chest.GetInventory().RemoveAll(); Check(ChestAuthority.Ready(chest), "Native hover chest is unavailable"); return chest;
        }
        internal Smelter Smelter() => Spawn(ZNetScene.instance.GetPrefab("smelter"), point + Vector3.right * 4f).GetComponent<Smelter>();
        internal Smelter Windmill() => Spawn(ZNetScene.instance.GetPrefab("windmill"), point + Vector3.right * 4f).GetComponent<Smelter>();
        internal CookingStation Cooking() => Spawn(ZNetScene.instance.GetPrefab("piece_cookingstation"), point + Vector3.right * 4f).GetComponent<CookingStation>();
        internal CookingStation Oven()
        {
            var prefab = ZNetScene.instance.m_prefabs.First(p => p && p.GetComponent<CookingStation>() is { } station &&
                station.m_addFoodSwitch && station.m_addFuelSwitch && station.m_conversion.Any(c => c?.m_from && c.m_to));
            return Spawn(prefab, point + Vector3.right * 4f).GetComponent<CookingStation>();
        }
        internal Fireplace Fireplace()
        {
            var prefab = ZNetScene.instance.GetPrefab("fire_pit");
            if (!prefab || !prefab.GetComponent<Fireplace>())
                prefab = ZNetScene.instance.m_prefabs.FirstOrDefault(p => p && p.GetComponent<Fireplace>() is { } fire &&
                    fire.m_canRefill && !fire.m_infiniteFuel && fire.m_fuelItem);
            return Spawn(prefab, point + Vector3.right * 4f).GetComponent<Fireplace>();
        }
        internal Fermenter Fermenter()
        {
            var prefab = ZNetScene.instance.m_prefabs.FirstOrDefault(p => p && p.GetComponent<Fermenter>() is { } candidate &&
                candidate.m_conversion.Any(c => c?.m_from && c.m_to));
            var station = Spawn(prefab, point + Vector3.right * 4f).GetComponent<Fermenter>();
            station.CancelInvoke(); // No time advances in these synchronous query fixtures.
            return station;
        }
        internal void SetFermenterRemaining(Fermenter station, double seconds)
        {
            // GetHoverText calls the native GetStatus. A real ValheimCuisine
            // prefix can apply its configured duration there on every query.
            station.m_fermentationDuration = 70f;
            station.GetHoverText();
            double elapsed = station.m_fermentationDuration - seconds;
            Check(elapsed >= 0d && !double.IsInfinity(elapsed), "Invalid effective fermentation duration");
            var net = ZNet.instance;
            if (net.GetTimeSeconds() <= elapsed)
            {
                originalNetTime ??= net.GetTimeSeconds();
                net.SetNetTime(elapsed + 2d);
            }
            State(station).Set(ZDOVars.s_startTime, net.GetTime().Ticks - TimeSpan.FromSeconds(elapsed).Ticks);
        }
        internal ShieldGenerator Shield()
        {
            var prefab = ZNetScene.instance.m_prefabs.FirstOrDefault(p => p && p.GetComponentInChildren<ShieldGenerator>(true) is { } candidate &&
                candidate.m_addFuelSwitch && candidate.m_fuelItems.Any(item => item));
            var station = Spawn(prefab, point + Vector3.right * 4f).GetComponentInChildren<ShieldGenerator>(true);
            // Original ShieldGenerator registers its fuel switch in Start. This
            // fixture is created and destroyed synchronously before Unity's next
            // lifecycle tick, so invoke that original initialization once here.
            AccessTools.DeclaredMethod(typeof(ShieldGenerator), "Start", Type.EmptyTypes).Invoke(station, null);
            station.CancelInvoke();
            return station;
        }
        internal Turret Turret()
        {
            var prefab = ZNetScene.instance.m_prefabs.FirstOrDefault(p => p && p.GetComponent<Turret>() is { } station &&
                station.m_maxAmmo > 0 && station.m_targetEnemies && station.m_allowedAmmo.Count(a => a.m_ammo) >= 2 &&
                station.m_configTargets.Any(t => t.m_item));
            return Spawn(prefab, point + Vector3.right * 4f).GetComponent<Turret>();
        }
        internal void Add(Inventory inventory, ItemDrop input, int amount, int x, int y)
        {
            ((HashSet<string>)Known.GetValue(Player)).Add(input.m_itemData.m_shared.m_name);
            var item = input.m_itemData.Clone(); item.m_dropPrefab = input.gameObject; item.m_stack = amount;
            item.m_gridPos = new Vector2i(x, y); item.m_worldLevel = Game.m_worldLevel;
            inventory.GetAllItems().Add(item); Changed(inventory, true, false);
        }
        internal void Hover(Component station, bool fuel)
        {
            // These target transitions happen synchronously in one test frame.
            // Clear the previous provider display as its real next-frame expiry
            // would, then let the native HUD hook rebuild the current target.
            if (Chainloader.PluginInfos.TryGetValue("sighsorry.FineDining", out var provider))
                AccessTools.DeclaredMethod(provider.Instance.GetType().Assembly.GetType("FineDining.StationHintUi", true), "Hide").Invoke(null, null);
            var target = station is Smelter s ? (fuel ? s.m_addWoodSwitch : s.m_addOreSwitch) :
                station is CookingStation c ? (fuel ? c.m_addFuelSwitch : c.m_addFoodSwitch) :
                station is ShieldGenerator shield && fuel ? shield.m_addFuelSwitch : null;
            Hovering(Player) = target ? target.gameObject : station.gameObject;
            Hud.instance.m_hoverName.gameObject.SetActive(true);
            Hud.instance.m_hoverName.text = ((Hoverable)target ?? station as Hoverable)?.GetHoverText() ?? "";
        }
        public void Dispose()
        {
            if (originalNetTime.HasValue) ZNet.instance.SetNetTime(originalNetTime.Value);
            observing = false; StationHoverUi.Reset(); StationHoverRouting.Reset(); ProductionExecution.Cancel(); ChestAuthority.Cancel();
            for (int i = objects.Count - 1; i >= 0; --i)
            {
                var root = objects[i];
                if (!root) continue;
                // ZNetScene.Destroy unregisters only the root view. Some fixture prefabs
                // also register children, such as the Frost Foundry's activation sound.
                var views = root.GetComponentsInChildren<ZNetView>(true);
                for (int j = views.Length - 1; j >= 0; --j)
                {
                    var child = views[j];
                    if (child.gameObject != root && child.IsValid()) ZNetScene.instance.Destroy(child.gameObject);
                }
                ZNetScene.instance.Destroy(root);
            }
            Player.m_localPlayer = previousPlayer; Player.m_localPlayerExists = previousExists;
            ZNet.instance.SetReferencePosition(previousReference); ZNetScene.instance.enabled = previousSceneEnabled;
            if (MessageHud.instance) MessageHud.instance.enabled = previousHudEnabled;
            if (Hud.instance)
            {
                Hud.instance.m_hoverName.text = oldHoverText;
                Hud.instance.m_hoverName.gameObject.SetActive(oldHoverActive);
                Hud.instance.m_crosshair.gameObject.SetActive(oldCrosshairActive);
                SetHudVisible(Hud.instance, oldHudVisible);
            }
            Plugin.SearchRange.Value = previousRange;
            Plugin.ShowStationIconsAndTimers.Value = previousIconsAndTimers; Plugin.HoverRows.Value = previousRows;
            Plugin.ShowInputOrderHint.Value = previousOrderHint;
            Plugin.HoverScale.Value = previousScale; Plugin.FillAllKey.Value = previousShortcut;
            ChestCatalog.Invalidate();
            StationHoverQueries.Reset();
        }
    }
}
