using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// Uses original prefab instances in the disposable native server. Timing is a
// local microprobe, not a frame-rate claim or a comparison against another mod.
internal static class StationOrderingChecks
{
    private const string IsolatedFolder = "cfc-native-1811a1283c5f4280bbf426b5f45694b2";
    private static readonly MethodInfo AddOre = AccessTools.DeclaredMethod(typeof(Smelter), "OnAddOre");
    private static readonly FieldInfo Known = AccessTools.DeclaredField(typeof(Player), "m_knownMaterial");
    private static readonly Action<Inventory, bool, bool> Changed = AccessTools.MethodDelegate<Action<Inventory, bool, bool>>(
        AccessTools.DeclaredMethod(typeof(Inventory), "Changed"));

    internal static IEnumerator Run(Action<string> log)
    {
        if (!string.Equals(new System.IO.DirectoryInfo(Paths.GameRootPath).Name, IsolatedFolder, StringComparison.OrdinalIgnoreCase))
        {
            log("CFC_ORDERING_SKIPPED requires the named isolated runtime");
            yield break;
        }
        if (!Game.instance || !ZNet.instance || !ZNet.instance.IsServer() || !ZNetScene.instance || !ObjectDB.instance)
        {
            log("CFC_ORDERING_FAIL native server world is not ready");
            yield break;
        }
        var cases = new (string Name, Action<Fixture> Test)[]
        {
            (nameof(FacilityOriginSwitchAndTie), FacilityOriginSwitchAndTie),
            (nameof(PlayerRangeAccessAndUnregister), PlayerRangeAccessAndUnregister),
            (nameof(CraftingPreviewAndSlotOrder), CraftingPreviewAndSlotOrder),
            (nameof(ProductionPreviewAndPayment), ProductionPreviewAndPayment),
            (nameof(QueryMicroprobe), QueryMicroprobe)
        };
        int passed = 0;
        foreach (var test in cases)
        {
            Fixture f = null;
            Exception failure = null;
            try { f = new Fixture(log); f.Initialize(); test.Test(f); }
            catch (Exception error) { failure = error; }
            finally { f?.Dispose(); }
            if (failure != null)
            {
                log($"CFC_ORDERING_FAIL {test.Name} after {passed}: {failure}");
                yield break;
            }
            log("CFC_ORDERING_PASS " + test.Name);
            ++passed;
        }
        log($"CFC_ORDERING_PASS {passed} native station ordering groups");
    }

    private static void FacilityOriginSwitchAndTie(Fixture f)
    {
        var right = f.Bench(4f);
        var left = f.Bench(-4f);
        Check(State(f.Far).m_uid.ID < State(f.Near).m_uid.ID, "Fixture must create the farther chest first");
        Check(ChestCatalog.Nearby(f.Player).SequenceEqual(new[] { f.Far, f.Near }), "Material API stable-ID query changed");
        Check(f.Order(right).SequenceEqual(new[] { f.Near, f.Far }), "Facility distance lost to player distance or creation ID");
        long revision = ChestCatalog.OrderingRevision;
        for (int i = 0; i < 20; ++i) f.Order(right);
        Check(ChestCatalog.OrderingRevision == revision, "An unchanged warm query invalidated the ordered view");
        ChestCatalog.Invalidate();
        f.Order(right);
        Check(ChestCatalog.OrderingRevision == revision, "A refresh with unchanged distance keys invalidated the ordered view");
        Check(f.Order(left).SequenceEqual(new[] { f.Far, f.Near }) && ChestCatalog.OrderingRevision > revision,
            "Switching the facility in the same frame retained the previous order");
        Check(f.Order(null).SequenceEqual(new[] { f.Far, f.Near }), "Stationless crafting did not use player distance");
        right.transform.position = f.Point + Vector3.right; // both chests are exactly 2m away
        Check(f.Order(right).SequenceEqual(new[] { f.Far, f.Near }), "Equal distances did not use stable ZDO-ID order");
        right.transform.position = f.Point + Vector3.right * 4f;
        Check(f.Order(right).First() == f.Near, "Moving the origin did not immediately recompute its distances");
        f.Near.transform.position = f.Point + Vector3.right * 12f;
        ChestCatalog.Invalidate();
        Check(f.Order(right).First() == f.Far, "A changed loaded chest position retained cached distance keys");
    }

    private static void PlayerRangeAccessAndUnregister(Fixture f)
    {
        var station = f.Bench(4f);
        var outsidePlayer = f.Chest(f.Point + Vector3.right * 21f, requireReady: false);
        var insidePlayer = f.Chest(f.Point - Vector3.right * 19f);
        var order = f.Order(station);
        Check(!order.Contains(outsidePlayer) && order.Contains(insidePlayer),
            "Station-centered priority accidentally changed the player's search-radius boundary");
        State(f.Near).Set(ZDOVars.s_inUse, 1);
        ChestCatalog.Invalidate();
        Check(!f.Order(station).Contains(f.Near), "Busy chest remained in distance ordering");
        State(f.Near).Set(ZDOVars.s_inUse, 0);
        f.Near.m_privacy = Container.PrivacySetting.Private;
        State(f.Near).Set(ZDOVars.s_creator, f.Player.GetPlayerID() + 1);
        ChestCatalog.Invalidate();
        Check(!f.Order(station).Contains(f.Near), "Distance ordering bypassed current private-chest access");
        State(f.Near).Set(ZDOVars.s_creator, f.Player.GetPlayerID());
        ChestCatalog.Invalidate();
        Check(f.Order(station).First() == f.Near, "Restored access did not refresh membership");
        var removed = f.Near;
        ZNetScene.instance.Destroy(removed.gameObject);
        Check(!f.Order(station).Contains(removed), "Unregister left a destroyed chest in the distance cache");
    }

    private static void CraftingPreviewAndSlotOrder(Fixture f)
    {
        var wood = ObjectDB.instance.GetItemPrefab("Wood").GetComponent<ItemDrop>();
        var right = f.Bench(4f);
        var left = f.Bench(-4f);
        var handLate = f.Add(f.Bag, wood, 2, 5, 0);
        var handEarly = f.Add(f.Bag, wood, 2, 1, 0);
        var nearLate = f.Add(f.Near.GetInventory(), wood, 2, 3, 1);
        var nearEarly = f.Add(f.Near.GetInventory(), wood, 1, 4, 0);
        var farLate = f.Add(f.Far.GetInventory(), wood, 2, 2, 1);
        var farEarly = f.Add(f.Far.GetInventory(), wood, 2, 0, 0);
        var recipe = f.Recipe(wood, 9);
        f.Player.SetCraftingStation(right);
        var preview = RecipePlanner.Preview(f.Player, recipe, 1, 1, null);
        Check(preview != null && preview.Debits.Select(d => d.Item).SequenceEqual(new[] { handEarly, handLate, nearEarly, nearLate, farEarly }),
            "Craft preview did not use backpack, facility-distance chest, then row-major slot order");
        var live = RecipePlanner.Plan(f.Player, recipe, 1, 1, f.Order(right));
        var choices = CraftExecution.CaptureChoices(live);
        Check(live.Debits.Select(d => d.Item).SequenceEqual(preview.Debits.Select(d => d.Item)),
            "Live crafting debit order differs from its preview");
        f.Player.SetCraftingStation(left);
        var switched = RecipePlanner.Preview(f.Player, recipe, 1, 1, null);
        Check(switched.Debits.Select(d => d.Item).SequenceEqual(new[] { handEarly, handLate, farEarly, farLate, nearEarly }),
            "Craft display cache survived a facility switch with a different chest order");
        Check(!CraftExecution.SameChoices(choices, switched), "Craft transaction accepted a different source order after a facility switch");
        handLate.m_gridPos = new Vector2i(0, 0);
        Changed(f.Bag, false, false);
        var moved = RecipePlanner.Preview(f.Player, recipe, 1, 1, null);
        Check(moved.Debits[0].Item == handLate,
            "A notified backpack slot move did not refresh the display choice");
        choices = CraftExecution.CaptureChoices(moved);
        var package = new ZPackage();
        f.Far.GetInventory().Save(package);
        f.Far.GetInventory().Load(new ZPackage(package.GetArray()));
        var reloaded = RecipePlanner.Preview(f.Player, recipe, 1, 1, null);
        Check(reloaded != null && !reloaded.Debits.Any(d => ReferenceEquals(d.Item, farEarly) || ReferenceEquals(d.Item, farLate)) &&
            reloaded.Debits.Where(d => d.Chest == f.Far).Select(d => d.Item.m_gridPos).SequenceEqual(new[] { new Vector2i(0, 0), new Vector2i(2, 1) }),
            "Native Inventory.Load retained stale stack identities or lost the slot priority");
        Check(CraftExecution.SameChoices(choices, reloaded), "Craft payment rejected an equivalent native inventory reload");

        // The ingredient row order deliberately visits near before far. Filtering
        // acquired sources must preserve catalogue order instead of debit order.
        var stone = ObjectDB.instance.GetItemPrefab("Stone").GetComponent<ItemDrop>();
        f.Add(f.Near.GetInventory(), stone, 2, 0, 1);
        var multi = f.Recipe(wood, 5);
        multi.m_resources = new[] { new Piece.Requirement { m_resItem = stone, m_amount = 1 },
            new Piece.Requirement { m_resItem = wood, m_amount = 5 } };
        var initial = RecipePlanner.Plan(f.Player, multi, 1, 1, f.Order(left));
        var used = new HashSet<Container>(initial.Debits.Where(d => d.Chest).Select(d => d.Chest));
        var retained = f.Order(left).Where(used.Contains).ToArray();
        var plannedAgain = RecipePlanner.Plan(f.Player, multi, 1, 1, retained);
        Check(retained.SequenceEqual(new[] { f.Far, f.Near }) &&
            CraftExecution.SameChoices(CraftExecution.CaptureChoices(initial), plannedAgain),
            "Filtering acquired chest sources reordered a multi-ingredient craft plan");
    }

    private static void ProductionPreviewAndPayment(Fixture f)
    {
        var station = f.Spawn("smelter", f.Point + Vector3.right * 4f).GetComponent<Smelter>();
        station.m_maxOre = 4;
        var inputs = ProductionPlanner.Inputs(station, false).Distinct().Take(2).ToArray();
        Check(inputs.Length == 2 && ProductionExecution.Available(station, true), "Native smelter contract is unavailable");
        var a = inputs[0];
        var b = inputs[1];
        f.Add(f.Bag, a, 1, 0, 0);
        f.Add(f.Far.GetInventory(), a, 1, 0, 0);
        f.Add(f.Near.GetInventory(), a, 1, 4, 0); // later conversion inserted first deliberately
        f.Add(f.Near.GetInventory(), b, 1, 0, 0);
        Check(API.GetStationInputs(station).SequenceEqual(new[] { a, b }), "Production preview lost backpack priority");
        AddOre.Invoke(station, new object[] { null, f.Player, null });
        Check(State(station).GetString("item0") == a.name && f.Bag.GetAllItems().Count == 0,
            "Actual first ore payment did not debit the backpack");
        Check(API.GetStationInputs(station).SequenceEqual(new[] { a, b }),
            "Production preview lost the station conversion order for chest-supplied material types");
        var expected = new[] { a, a, b };
        for (int i = 0; i < expected.Length; ++i)
        {
            AddOre.Invoke(station, new object[] { null, f.Player, null });
            Check(State(station).GetString("item" + (i + 1)) == expected[i].name,
                "Native ore queue differs from preview/source/slot order at " + (i + 1));
            if (i == 0) Check(Count(f.Far, a) == 1 && Count(f.Near, a) == 0 && Count(f.Near, b) == 1,
                "The first chest conversion did not debit that material from the nearest chest");
        }
        Check(State(station).GetInt(ZDOVars.s_queued) == 4 && f.Far.GetInventory().GetAllItems().Count == 0 &&
            f.Near.GetInventory().GetAllItems().Count == 0, "Native distance-ordered payment did not conserve four inputs");
    }

    private static void QueryMicroprobe(Fixture f)
    {
        var station = f.Bench(4f);
        var wood = ObjectDB.instance.GetItemPrefab("Wood").GetComponent<ItemDrop>();
        var all = new List<Container> { f.Far, f.Near };
        for (int i = 0; i < 30; ++i)
            all.Add(f.Chest(f.Point + new Vector3((i % 6 - 3) * 2f, 0f, (i / 6 + 1) * 2f)));
        foreach (var chest in all)
            for (int i = 9; i >= 0; --i) f.Add(chest.GetInventory(), wood, 1, i % 5, i / 5);
        var recipe = f.Recipe(wood, 100);
        f.Player.SetCraftingStation(station);
        Check(f.Order(station).Length == 32 && RecipePlanner.Preview(f.Player, recipe, 1, 1, null) != null,
            "Performance fixture did not contain 32 eligible chests and 320 stacks");
        for (int i = 0; i < 50; ++i) { f.Order(station); RecipePlanner.Preview(f.Player, recipe, 1, 1, null); }
        long ordering = ChestCatalog.OrderingRevision;
        double warmQuery = Measure(5000, () => ChestCatalog.Nearby(f.Player, station));
        double warmPreview = Measure(5000, () => RecipePlanner.Preview(f.Player, recipe, 1, 1, null));
        double refreshedQuery = Measure(200, () => { ChestCatalog.Invalidate(); ChestCatalog.Nearby(f.Player, station); });
        double rebuiltPreview = Measure(100, () => { RecipePlanner.Reset(); RecipePlanner.Preview(f.Player, recipe, 1, 1, null); });
        Check(ChestCatalog.OrderingRevision == ordering, "Unchanged periodic refreshes unnecessarily changed ordering revision");
        f.Log($"CFC_ORDERING_TIMING chests=32 stacks=320 warmedQueryUs={warmQuery:F3} warmedCraftPreviewUs={warmPreview:F3} " +
            $"forcedRefreshQueryUs={refreshedQuery:F3} rebuiltCraftPreviewUs={rebuiltPreview:F3}; local microprobe, no FPS/baseline comparison");
    }

    private static double Measure(int count, Action action)
    {
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < count; ++i) action();
        timer.Stop();
        return timer.Elapsed.TotalMilliseconds * 1000d / count;
    }

    private static int Count(Container chest, ItemDrop input) => chest.GetInventory().GetAllItems()
        .Where(item => item.m_dropPrefab == input.gameObject).Sum(item => item.m_stack);
    private static ZDO State(Component component) => component.GetComponent<ZNetView>().GetZDO();
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly Action<string> Log;
        internal readonly Vector3 Point = new(713f, 155f, 717f);
        private readonly List<GameObject> spawned = new();
        private readonly List<Recipe> recipes = new();
        private readonly Player oldPlayer = Player.m_localPlayer;
        private readonly bool oldLocalExists = Player.m_localPlayerExists;
        private readonly bool oldSceneEnabled = ZNetScene.instance.enabled;
        private readonly bool oldHudEnabled = MessageHud.instance && MessageHud.instance.enabled;
        private readonly Vector3 oldReferencePosition = ZNet.instance.GetReferencePosition();
        private readonly float oldRange = Plugin.SearchRange.Value;
        private readonly bool oldProduction = Plugin.ProductionEnabled.Value;
        private readonly KeyboardShortcut oldShortcut = Plugin.FillAllKey.Value;
        internal Player Player;
        internal Container Far, Near;
        internal Inventory Bag => Player.GetInventory();

        internal Fixture(Action<string> log) => Log = log;
        internal void Initialize()
        {
            ZNetScene.instance.enabled = false;
            Plugin.SearchRange.Value = 20f;
            Plugin.ProductionEnabled.Value = true;
            Plugin.FillAllKey.Value = new KeyboardShortcut(KeyCode.None);
            Player = Spawn(Game.instance.m_playerPrefab, Point).GetComponent<Player>();
            Player.SetPlayerID(Game.instance.GetPlayerProfile().GetPlayerID(), "CFC station ordering fixture");
            Player.SetLocalPlayer();
            ZNet.instance.SetReferencePosition(Point);
            if (MessageHud.instance) MessageHud.instance.enabled = false;
            Bag.RemoveAll();
            Far = Chest(Point - Vector3.right);
            Near = Chest(Point + Vector3.right * 3f);
            RecipePlanner.Reset();
            ChestCatalog.Invalidate();
        }

        internal GameObject Spawn(string prefab, Vector3 point) => Spawn(ZNetScene.instance.GetPrefab(prefab), point);
        private GameObject Spawn(GameObject prefab, Vector3 point)
        {
            Check(prefab, "Required native ordering prefab is unavailable");
            var result = UnityEngine.Object.Instantiate(prefab, point, Quaternion.identity);
            spawned.Add(result);
            return result;
        }
        internal CraftingStation Bench(float x) => Spawn("piece_workbench", Point + Vector3.right * x).GetComponent<CraftingStation>();
        internal Container Chest(Vector3 point, bool requireReady = true)
        {
            var chest = Spawn("piece_chest_wood", point).GetComponent<Container>();
            State(chest).Set(ZDOVars.s_creator, Player.GetPlayerID());
            chest.m_checkGuardStone = false;
            chest.m_privacy = Container.PrivacySetting.Public;
            chest.GetInventory().RemoveAll();
            if (requireReady) Check(ChestAuthority.Ready(chest), "Native chest did not pass local ownership readiness");
            return chest;
        }
        internal Container[] Order(Component origin) => ChestCatalog.Nearby(Player, origin).ToArray();
        internal ItemDrop.ItemData Add(Inventory inventory, ItemDrop input, int amount, int x, int y)
        {
            ((HashSet<string>)Known.GetValue(Player)).Add(input.m_itemData.m_shared.m_name);
            var item = input.m_itemData.Clone();
            item.m_dropPrefab = input.gameObject;
            item.m_stack = amount;
            item.m_worldLevel = Game.m_worldLevel;
            item.m_gridPos = new Vector2i(x, y);
            // Seed distinct stacks at exact slots without native automatic merging.
            // Native Changed/Save and later RemoveItem/Load paths still execute.
            inventory.GetAllItems().Add(item);
            Changed(inventory, true, false);
            return item;
        }
        internal Recipe Recipe(ItemDrop input, int amount)
        {
            var recipe = ScriptableObject.CreateInstance<Recipe>();
            recipe.m_resources = new[] { new Piece.Requirement { m_resItem = input, m_amount = amount } };
            recipes.Add(recipe);
            return recipe;
        }
        public void Dispose()
        {
            ProductionExecution.Cancel();
            ChestAuthority.Cancel();
            if (Player) Player.SetCraftingStation(null);
            for (int i = spawned.Count - 1; i >= 0; --i)
                if (spawned[i]) ZNetScene.instance.Destroy(spawned[i]);
            foreach (var recipe in recipes) UnityEngine.Object.Destroy(recipe);
            Player.m_localPlayer = oldPlayer;
            Player.m_localPlayerExists = oldLocalExists;
            ZNet.instance.SetReferencePosition(oldReferencePosition);
            ZNetScene.instance.enabled = oldSceneEnabled;
            if (MessageHud.instance) MessageHud.instance.enabled = oldHudEnabled;
            Plugin.SearchRange.Value = oldRange;
            Plugin.ProductionEnabled.Value = oldProduction;
            Plugin.FillAllKey.Value = oldShortcut;
            RecipePlanner.Reset();
            ChestCatalog.Invalidate();
        }
    }
}
