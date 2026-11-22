using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

internal static class PovStations
{
    private static Harmony feedPatches, brewPatches;
    internal static bool FeedInstalled { get; private set; }
    private static bool brewInstalled;
    private static Harmony cookPatches;
    private static Func<bool> batchCook;
    private static Func<Fermenter, int> nativeStatus;
    private static int fermentingStatus, readyStatus;
    private const string CheatedBatch = "CraftFrom.PoV.QueuedCheated";
    [ThreadStatic] private static GameObject cheatedDrop;
    private static Func<Smelter, Container> target;
    private static Func<Smelter, string> key;
    private static Func<Smelter, float> radius;
    private static Func<string, float> setting;
    private static Func<ZNetView, string, bool> built;
    private static Func<Fermenter, Humanoid, ItemDrop.ItemData, bool> queue;
    private static Func<ItemDrop.ItemData, float> power, keep;
    private static ConditionalWeakTable<Smelter, StrongBox<float>> timers = new();
    private static readonly Func<Smelter, string, bool> AllowedOre = AccessTools.MethodDelegate<Func<Smelter, string, bool>>(AccessTools.DeclaredMethod(typeof(Smelter), "IsItemAllowed", new[] { typeof(string) }));
    private static readonly Action<Smelter, long, string, bool> AddOre = AccessTools.MethodDelegate<Action<Smelter, long, string, bool>>(AccessTools.DeclaredMethod(typeof(Smelter), "RPC_AddOre"));
    private static readonly Action<Smelter, long> AddFuel = AccessTools.MethodDelegate<Action<Smelter, long>>(AccessTools.DeclaredMethod(typeof(Smelter), "RPC_AddFuel"));
    internal static void Install()
    {
        feedPatches = new Harmony(Plugin.Id + ".PoVFeed");
        try
        {
            target = PathOfValheiman.Bind<Func<Smelter, Container>>("CraftSmith", "Target");
            key = PathOfValheiman.Bind<Func<Smelter, string>>("CraftSmith", "KeyFor");
            radius = PathOfValheiman.Bind<Func<Smelter, float>>("CraftSmith", "Radius");
            setting = PathOfValheiman.Bind<Func<string, float>>("Tunables", "Of");
            built = PathOfValheiman.Bind<Func<ZNetView, string, bool>>("Built", "Has");
            var feed = PathOfValheiman.Method("CraftSmith+Smelter_Feed", "Postfix", typeof(Smelter));
            PathOfValheiman.RequireLive(AccessTools.DeclaredMethod(typeof(Smelter), "UpdateSmelter"), feed);
            feedPatches.Patch(feed, transpiler: new HarmonyMethod(typeof(PovStations), nameof(AfterFacilitySync)));
            PathOfValheiman.Recompose(feedPatches, AccessTools.DeclaredMethod(typeof(Smelter), "UpdateSmelter"));
            feedPatches.Patch(target.Method, transpiler: new HarmonyMethod(typeof(PovStations), nameof(CurrentChestCreator)));
            FeedInstalled = true;
        }
        catch (Exception e) { feedPatches.UnpatchSelf(); Plugin.Log.LogWarning("PoV automatic feed retains its native handler: " + e.GetBaseException().Message); }
        brewPatches = new Harmony(Plugin.Id + ".PoVBrew");
        try
        {
            built = PathOfValheiman.Bind<Func<ZNetView, string, bool>>("Built", "Has");
            var status = AccessTools.DeclaredMethod(typeof(Fermenter), "GetStatus");
            fermentingStatus = (int)Enum.Parse(status.ReturnType, "Fermenting");
            readyStatus = (int)Enum.Parse(status.ReturnType, "Ready");
            var station = System.Linq.Expressions.Expression.Parameter(typeof(Fermenter));
            nativeStatus = System.Linq.Expressions.Expression.Lambda<Func<Fermenter, int>>(System.Linq.Expressions.Expression.Convert(
                System.Linq.Expressions.Expression.Call(station, status), typeof(int)), station).Compile();
            power = PathOfValheiman.Bind<Func<ItemDrop.ItemData, float>>("Brewing", "Power");
            keep = PathOfValheiman.Bind<Func<ItemDrop.ItemData, float>>("Brewing", "Keep");
            var m = PathOfValheiman.Method("CraftBrewer", "Queue", typeof(Fermenter), typeof(Humanoid), typeof(ItemDrop.ItemData));
            PathOfValheiman.RequireLive(ProductionExecution.FermenterAdd, AccessTools.DeclaredMethod(PathOfValheiman.Type("CraftBrewer+Fermenter_AddItem"), "Prefix"));
            brewPatches.Patch(m, prefix: new HarmonyMethod(typeof(PovStations), nameof(QueueGuard)),
                transpiler: new HarmonyMethod(typeof(PovStations), nameof(QueuePayment)));
            queue = (Func<Fermenter, Humanoid, ItemDrop.ItemData, bool>)m.CreateDelegate(typeof(Func<Fermenter, Humanoid, ItemDrop.ItemData, bool>));
            var promote = PathOfValheiman.Method("CraftBrewer+Fermenter_Promote", "Postfix", typeof(Fermenter));
            var destroy = PathOfValheiman.Method("CraftBrewer+Fermenter_DropQueue", "Prefix", typeof(Fermenter));
            brewPatches.Patch(promote, prefix: new HarmonyMethod(typeof(PovStations), nameof(BeforePromotion)), postfix: new HarmonyMethod(typeof(PovStations), nameof(Promoted)));
            brewPatches.Patch(destroy, prefix: new HarmonyMethod(typeof(PovStations), nameof(BeforeDrop)), finalizer: new HarmonyMethod(typeof(PovStations), nameof(EndDrop)));
            brewPatches.Patch(AccessTools.DeclaredMethod(typeof(Fermenter), "drop"), transpiler: new HarmonyMethod(typeof(PovStations), nameof(DropProvenance)));
            PathOfValheiman.Recompose(brewPatches, AccessTools.DeclaredMethod(typeof(Fermenter), "DelayedTap"));
            PathOfValheiman.Recompose(brewPatches, AccessTools.DeclaredMethod(typeof(Fermenter), "DropAllItems"));
            brewInstalled = true;
        }
        catch (Exception e) { brewPatches.UnpatchSelf(); Plugin.Log.LogWarning("PoV second batch retains its native handler: " + e.GetBaseException().Message); }
    }

    internal static bool BatchCook(Component station, bool fuel) => !fuel && station is CookingStation && batchCook?.Invoke() == true;
    internal static void InstallBatchCook()
    {
        cookPatches = new Harmony(Plugin.Id + ".PoVBatchCook");
        try
        {
            var node = PathOfValheiman.CookNode("BatchCook");
            var hook = AccessTools.DeclaredMethod(PathOfValheiman.Type("CraftCook+Station_CookItem"), "Postfix");
            PathOfValheiman.RequireLive(ProductionExecution.Cook, hook);
            cookPatches.Patch(hook, prefix: new HarmonyMethod(typeof(PovStations), nameof(NativeBatch)));
            PathOfValheiman.Recompose(cookPatches, ProductionExecution.Cook);
            batchCook = node;
        }
        catch (Exception e) { cookPatches.UnpatchSelf(); Plugin.Log.LogWarning("PoV batch cooking retains native input: " + e.GetBaseException().Message); }
    }
    private static bool NativeBatch(CookingStation __0) => !ProductionExecution.Inserting(__0);
    private static void BeforePromotion(Fermenter __0, out int __state)
    {
        var s = ProductionFacilities.View(__0)?.GetZDO();
        __state = s != null && s.IsOwner() && s.GetInt(ZDOVars.s_content) == 0 && s.GetBool(CheatedBatch) ? s.GetInt("pt.q") : 0;
    }
    private static void Promoted(Fermenter __0, int __state)
    {
        var s = ProductionFacilities.View(__0)?.GetZDO();
        if (__state != 0 && s != null && s.IsOwner() && s.GetInt("pt.q") == 0 && s.GetInt(ZDOVars.s_content) == __state)
        { s.Set(ZDOVars.s_cheatedQueued, true); s.Set(CheatedBatch, false); }
    }
    private static void BeforeDrop(Fermenter __0, out GameObject __state)
    {
        __state = cheatedDrop;
        var s = ProductionFacilities.View(__0)?.GetZDO();
        cheatedDrop = s != null && s.IsOwner() && s.GetBool(CheatedBatch) ? ZNetScene.instance.GetPrefab(s.GetInt("pt.q")) : null;
    }
    private static void EndDrop(Fermenter __0, GameObject __state)
    {
        var s = ProductionFacilities.View(__0)?.GetZDO();
        if (cheatedDrop && s != null && s.IsOwner() && s.GetInt("pt.q") == 0) s.Set(CheatedBatch, false);
        cheatedDrop = __state;
    }
    private static IEnumerable<CodeInstruction> DropProvenance(IEnumerable<CodeInstruction> instructions)
    {
        var create = AccessTools.DeclaredMethod(typeof(ItemDrop), "OnCreateNew", new[] { typeof(GameObject), typeof(bool) });
        int matches = 0;
        foreach (var i in instructions)
        {
            if (i.Calls(create)) { matches++; i.operand = AccessTools.DeclaredMethod(typeof(PovStations), nameof(Dropped)); }
            yield return i;
        }
        if (matches != 1) throw new NotSupportedException("Fermenter drop changed.");
    }
    private static void Dropped(GameObject item, bool cheated) => ItemDrop.OnCreateNew(item, cheated ||
        cheatedDrop && item && Utils.GetPrefabName(item) == cheatedDrop.name);
    internal static bool Ready(Fermenter f) => brewInstalled ? nativeStatus(f) == readyStatus : ProductionFacilities.FermenterReady(f);
    internal static void TagQueue(ZDO state, ItemDrop.ItemData item) => state.Set(CheatedBatch, item.m_cheated);

    private static IEnumerable<CodeInstruction> AfterFacilitySync(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = instructions.ToList();
        int sync = code.FindIndex(i => i.operand is MethodInfo m && m.DeclaringType == PathOfValheiman.Type("Built") && m.Name == "Sync");
        if (sync < 0 || sync + 1 >= code.Count || !code.Any(i => i.Calls(target.Method)) ||
            !code.Any(i => i.Calls(AccessTools.DeclaredMethod(typeof(Inventory), "RemoveOneItem"))))
            throw new NotSupportedException("Unrecognized PoV feed loop.");
        var native = generator.DefineLabel();
        code[sync + 1].labels.Add(native);
        code.InsertRange(sync + 1, new[]{new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(PovStations),nameof(Feed))),
            new CodeInstruction(OpCodes.Brfalse,native),new CodeInstruction(OpCodes.Ret)});
        return code;
    }
    private static IEnumerable<CodeInstruction> CurrentChestCreator(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var creator = AccessTools.DeclaredMethod(typeof(Piece), nameof(Piece.GetCreator));
        if (code.Count(i => i.Calls(creator)) != 1) throw new NotSupportedException("PoV feed chest selection changed.");
        foreach (var i in code)
        {
            if (i.Calls(creator)) { i.opcode = OpCodes.Call; i.operand = AccessTools.DeclaredMethod(typeof(PovStations), nameof(Creator)); }
            yield return i;
        }
    }
    private static long Creator(Piece piece) => FeedInstalled && Plugin.BuildingAndProductionEnabled.Value ?
        piece.GetComponent<ZNetView>()?.GetZDO()?.GetLong(ZDOVars.s_creator) ?? 0 : piece.GetCreator();

    internal static bool NetworkFeed(ZDO station, long owner, ZDO chest)
    {
        if (!FeedInstalled || !Plugin.BuildingAndProductionEnabled.Value || station == null || chest == null || station.GetOwner() != owner ||
            station.GetLong(ZDOVars.s_creator) == 0 || !ZNetScene.instance) return false;
        var prefab = ZNetScene.instance.GetPrefab(station.GetPrefab());
        return prefab && prefab.GetComponent<Smelter>() &&
            (station.GetFloat("pt.b.chestfeed") > 0 || station.GetFloat("pt.b.loomchain") > 0) &&
            (station.GetPosition() - chest.GetPosition()).sqrMagnitude <= 400f;
    }
    internal static bool FeedAccess(Smelter station, Component resource, long owner, float cap)
    {
        if (!FeedInstalled || !Plugin.BuildingAndProductionEnabled.Value || !station || !resource || cap <= 0) return false;
        var view = station.GetComponent<ZNetView>();
        if (!view || !view.IsValid() || view.GetZDO().GetOwner() != owner || !built(view, key(station))) return false;
        var creator = view.GetZDO().GetLong(ZDOVars.s_creator);
        if (creator == 0 || !ChestCatalog.HasWardAccess(station.transform.position, creator, station)) return false;
        if (resource == station) return true;
        return resource is Container chest && MaterialPolicies.SourceAllowed(chest) && target(station) == chest &&
            ChestCatalog.CanUse(chest, station.transform.position, creator, Mathf.Min(radius(station), cap));
    }
    private static bool Feed(Smelter station)
    {
        if (!FeedInstalled || !Plugin.BuildingAndProductionEnabled.Value) return false;
        var view = station.GetComponent<ZNetView>();
        if (!view || !view.IsValid() || !view.IsOwner() || ChestAuthority.HasAttempt || !built(view, key(station))) return true;
        var time = timers.GetOrCreateValue(station);
        if (Time.time < time.Value) return true;
        time.Value = Time.time + Mathf.Max(0.25f, setting("feed.every"));
        var chest = target(station);
        if (!chest || !FeedAccess(station, chest, ZNet.GetUID(), ChestCatalog.Range) || !chest.GetInventory().GetAllItems().Any(i => CanInsert(station, i, out _))) return true;
        ChestAuthority.AcquireFeed(station, chest, granted =>
        {
            if (!granted) { time.Value = Time.time + Mathf.Max(8f, setting("feed.every")); return; }
            if (!chest || !station) return;
            foreach (var item in chest.GetInventory().GetAllItems().ToArray())
            {
                if (!ChestAuthority.Ready(station) || !ChestAuthority.Ready(chest)) return;
                if (!CanInsert(station, item, out bool fuel)) continue;
                if (!Insert(station, chest, item, fuel)) return;
            }
        });
        return true;
    }
    private static bool CanInsert(Smelter station, ItemDrop.ItemData item, out bool fuel)
    {
        fuel = false;
        if (item?.m_dropPrefab == null || item.m_stack <= 0) return false;
        if (ProductionPlanner.Capacity(station, false) > 0 && AllowedOre(station, item.m_dropPrefab.name)) return true;
        return fuel = station.m_fuelItem && item.m_shared.m_name == station.m_fuelItem.m_itemData.m_shared.m_name &&
            Mathf.FloorToInt(station.m_maxFuel - 1 - ProductionFacilities.Fuel(station)) > 0;
    }
    private static bool Insert(Smelter station, Container chest, ItemDrop.ItemData item, bool fuel)
    {
        var inventory = chest.GetInventory();
        var state = station.GetComponent<ZNetView>().GetZDO();
        var source = new InventorySnapshot(inventory);
        var dest = new StationSnapshot(state);
        int slot = state.GetInt(ZDOVars.s_queued);
        float before = ProductionFacilities.Fuel(station);
        bool dispatched = false, accepted = false;
        try
        {
            if (!MaterialSources.Remove(inventory, item, 1)) return false;
            ChestAuthority.Persist(chest);
            if (!ChestAuthority.Ready(station) || !ChestAuthority.Ready(chest)) return false;
            if (state.GetInt(ZDOVars.s_queued) != slot || ProductionFacilities.Fuel(station) != before ||
                (fuel ? Mathf.FloorToInt(station.m_maxFuel - 1 - before) <= 0 : slot >= station.m_maxOre)) return false;
            dispatched = true;
            if (fuel) AddFuel(station, ZNet.GetUID());
            else AddOre(station, ZNet.GetUID(), item.m_dropPrefab.name, item.m_cheated);
        }
        finally
        {
            accepted = dispatched && (fuel ? ProductionFacilities.Fuel(station) == before + 1 :
                state.GetInt(ZDOVars.s_queued) == slot + 1 && state.GetString("item" + slot) == item.m_dropPrefab.name);
            if (!accepted && ChestAuthority.HasTransactionAuthority(chest) && (!dispatched || ChestAuthority.HasTransactionAuthority(station)))
            {
                if (dispatched) dest.Restore();
                InventorySnapshot.RestoreAll(new[] { source });
                ChestAuthority.Persist(chest);
            }
        }
        return accepted;
    }

    internal static bool Double(Fermenter f) => brewInstalled && Plugin.BuildingAndProductionEnabled.Value && f && built(ProductionFacilities.View(f), "double");
    internal static bool PromotionPending(Fermenter f) => brewInstalled && ProductionFacilities.View(f)?.GetZDO()?.GetInt("pt.q") != 0;
    internal static bool Second(Fermenter f, bool explicitItem = false) => Double(f) && !ProductionFacilities.FermenterEmpty(f) &&
        (explicitItem || nativeStatus(f) == fermentingStatus) && ProductionFacilities.View(f).GetZDO().GetInt("pt.q") == 0;
    internal static bool Queue(Fermenter f, Player p, ItemDrop.ItemData item) => queue(f, p, item);
    internal static bool Queued(ZDO state, Player p, ItemDrop.ItemData item) =>
        state.GetInt("pt.q") == item.m_dropPrefab.name.GetStableHashCode() && state.GetFloat("pt.q.power") == power(item) &&
        state.GetFloat("pt.q.keep") == keep(item) && state.GetLong("pt.work.queued-brewer") == p.GetPlayerID();
    private static bool QueueGuard(Fermenter __0, Humanoid __1) =>
        !brewInstalled || __1 != Player.m_localPlayer || !ProductionExecution.Available(__0) ||
        ProductionExecution.Queuing(__0) || !ChestAuthority.RequiresProof(__0) && !ChestAuthority.CanQuery(__0);
    private static IEnumerable<CodeInstruction> QueuePayment(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var pay = AccessTools.DeclaredMethod(typeof(Inventory), "RemoveOneItem");
        if (code.Count(i => i.Calls(pay)) != 1 || !code.Any(i => i.opcode == OpCodes.Ldstr && Equals(i.operand, "PT_FermQueue")))
            throw new NotSupportedException("PoV fermenter queue payment changed.");
        foreach (var i in code)
        {
            if (i.Calls(pay)) { i.opcode = OpCodes.Call; i.operand = AccessTools.DeclaredMethod(typeof(ProductionExecution), "PayOne"); }
            yield return i;
        }
    }
    internal static void Uninstall()
    {
        FeedInstalled = brewInstalled = false;
        feedPatches?.UnpatchSelf(); brewPatches?.UnpatchSelf(); cookPatches?.UnpatchSelf(); batchCook = null;
        timers = new();
    }
}
