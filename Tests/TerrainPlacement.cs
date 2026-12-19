using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class BuildingWorkflow
{
    private static IEnumerator TestTerrain(Action<string> log)
    {
        Check(PathOfValheiman.Active, "PoV integration unavailable");
        PathOfValheiman.RequireLive(Place, PathOfValheiman.Method("PickaxeDigArea+PlaceSoil", "Prefix",
            typeof(Player), typeof(Piece).MakeByRefType()));
        Check(ObjectDB.instance.TryGetTerrainOp("raise_v2", out var terrain), "Missing raise_v2");
        using var f = new Fixture(log);
        f.SpawnBuildStation(terrain);
        yield return null;
        f.InitializePlayer("Hoe");
        try { CheckTerrainPayments(f); }
        finally { PathOfValheiman.Method("Progress", "Forget", typeof(Player)).Invoke(null, new object[] { f.Player }); }
    }

    // A global AreaPct does not apply to tools. Give only this player PoV's Tool modifier.
    private static void AddToolArea()
    {
        var stats = PovChecks.CurrentStats();
        var mod = PathOfValheiman.Type("Mod");
        var subject = PathOfValheiman.Type("Subject");
        var tools = Array.CreateInstance(subject, 1);
        tools.SetValue(Enum.Parse(subject, "Tool"), 0);
        var mods = Array.CreateInstance(mod, 1);
        mods.SetValue(AccessTools.DeclaredMethod(mod, "Over_").Invoke(null, new object[]
            { Enum.Parse(PathOfValheiman.Type("Stat"), "AreaPct"), 0.2f, tools }), 0);
        AccessTools.DeclaredMethod(stats.GetType(), "AddAll", new[] { typeof(IEnumerable<>).MakeGenericType(mod) })
            .Invoke(stats, new object[] { mods });
    }

    private static Piece observedTerrain, substituteTerrain;
    private static float raiseRadius;
    private static void ObserveRaise(float __1)
    {
        if (active?.NativeCall == true) raiseRadius = __1;
    }
    private static void ObserveSoil(Player __instance, ref Piece piece)
    {
        if (active?.Player != __instance || !active.NativeCall) return;
        observedTerrain = piece;
        if (substituteTerrain) piece = substituteTerrain;
    }

    private static void CheckTerrainPayments(Fixture f)
    {
        bool groundwork = Chainloader.PluginInfos.TryGetValue("sighsorry.Groundwork", out var gw);
        // Groundwork takes over PlaceSoil for this configured brush with either setting.
        bool managedBrush = groundwork && gw.Instance.Config.ContainsKey(
            new BepInEx.Configuration.ConfigDefinition("99 - Compatibility", "RequirePoVToolArea"));
        bool wide = Environment.GetCommandLineArgs().Contains("-cfc-wide");
        Check(groundwork == Environment.GetCommandLineArgs().Contains("-cfc-groundwork"), "Unexpected Groundwork load state");
        int price = wide ? 8 : 2;
        var map = Heightmap.FindHeightmap(f.Position);
        var compiler = map.GetAndCreateTerrainCompiler();
        Check(compiler.IsOwner() && f.Required == price && BuildingExecution.Handles(f.Player, f.Piece, true),
            $"Expected owned terrain and a CraftFrom bill of {price} stone, got {f.Required}");
        int Operations() => (int)AccessTools.Field(typeof(TerrainComp), "m_operations").GetValue(compiler);
        float Height()
        {
            map.Regenerate();
            Check(map.GetWorldHeight(f.Position, out float y), "Cannot read terrain height");
            return y;
        }
        var chest = f.Near.GetInventory();
        string stone = ObjectDB.instance.GetItemPrefab("Stone").GetComponent<ItemDrop>().m_itemData.m_shared.m_name;
        int Stock() => f.Bag.CountItems(stone) + chest.CountItems(stone) + f.Far.GetInventory().CountItems(stone);
        void Click(string label, Piece expected, bool success, float radius)
        {
            int before = Stock(), operations = Operations();
            float y = Height();
            f.Position.y = y;
            f.SynchronizeGhost();
            observedTerrain = null;
            raiseRadius = 0;
            f.Click();
            f.Update(false);
            float delta = Height() - y;
            var persisted = new Inventory("saved chest", null, chest.GetWidth(), chest.GetHeight());
            persisted.Load(new ZPackage(Saved(f.Near)));
            f.Trace($"CFC_TERRAIN {label} ground={groundwork} target={observedTerrain?.name} bill={price} " +
                $"stone={before}->{Stock()} ops={Operations() - operations} height={delta:F3} radius={raiseRadius:F2}");
            Check(observedTerrain == expected && Operations() - operations == (success ? 1 : 0) &&
                Mathf.Abs(delta - (success ? 1f : 0f)) < 0.01f && before - Stock() == (success ? price : 0) &&
                persisted.CountItems(stone) == chest.CountItems(stone) &&
                Mathf.Abs(raiseRadius - radius) < 0.01f && !BuildingExecution.IsBusy,
                label + " target, payment or terrain mismatch");
        }

        var probe = new Harmony("CFC.Tests.ObserveSoil");
        GameObject counterfeit = null;
        try
        {
            probe.Patch(AccessTools.DeclaredMethod(typeof(TerrainComp), "RaiseTerrain"),
                prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ObserveRaise)));
            probe.Patch(Place, prefix: new HarmonyMethod(typeof(BuildingWorkflow), nameof(ObserveSoil))
                { after = new[] { PathOfValheiman.Guid, Plugin.Id + ".Building" }, priority = Priority.Last });
            f.Add(chest, price - 1, 0, 0);
            Click("shortage", null, false, 0);
            f.Add(f.Bag, 1, 6, 0);
            if (Plugin.PoVChestNodesRequired)
            {
                Check(!PathOfValheiman.ChestsFor(f.Piece), "New player already has chest access");
                Click("node-locked", null, false, 0);
                PovChecks.AddStat("ChestsBuilding", 1f);
                Check(PathOfValheiman.ChestsFor(f.Piece), "PoV building unlock did not apply");
            }
            Click("ordinary", f.Piece, true, wide ? 4f : 2f);
            AddToolArea();
            Check(ObjectDB.instance.TryGetTerrainOp("raise_v2_pt20", out var variant), "No PoV soil variant");
            var selected = managedBrush ? f.Piece : variant.GetComponent<Piece>();
            f.Add(chest, price * 2 + 1, 0, 0);
            Check(API.TryGetBuildingRequirement(f.Player, f.Piece, 0, out int available, out int needed, out bool affordable) &&
                needed == price && available == Stock() && affordable, $"Terrain HUD available={available} needed={needed}");
            float radius = !groundwork ? 2.4f : wide ? 4f : 2f;
            Click("pov-chest", selected, true, radius);
            counterfeit = UnityEngine.Object.Instantiate(selected.gameObject, variant.transform.parent);
            counterfeit.name = selected.name;
            substituteTerrain = counterfeit.GetComponent<Piece>();
            f.Add(f.Bag, 1, 6, 0);
            Click("same-name-rejected", selected, false, 0);
            Check(f.Bag.CountItems(stone) == 1 && chest.CountItems(stone) == price + 1, "Rollback changed source inventories");
            Check(ObjectDB.instance.TryGetTerrainOp("raise_v2_pt40", out var other), "Missing alternate PoV radius");
            substituteTerrain = other.GetComponent<Piece>();
            Click("wrong-bonus-rejected", selected, false, 0);
            substituteTerrain = null;
            Click("pov-split", selected, true, radius);
            Check(f.Bag.CountItems(stone) == 0 && chest.CountItems(stone) == 2, "Split debit did not prefer the bag");
        }
        finally
        {
            observedTerrain = substituteTerrain = null;
            if (counterfeit) UnityEngine.Object.Destroy(counterfeit);
            probe.UnpatchSelf();
            BuildingContracts.Reset();
        }
    }
}
