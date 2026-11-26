using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class ProductionWorkflow
{
    private const string CreditFence = "CraftFrom.Tests.CookingCreditFence";

    // The client owns the rack at insertion. The dedicated server takes over its replicated
    // ZDO for one synchronous collection. Only fixture discovery and barriers use files.
    internal static IEnumerator ServerCookingCredit(string shared, Action<string> log)
    {
        var peer = ZNet.instance.GetPeers().Single(p => p.IsReady());
        float deadline = Time.realtimeSinceStartup + 50f;
        string ready = Path.Combine(shared, "cooking-station");
        while (!File.Exists(ready) && Time.realtimeSinceStartup < deadline) yield return null;
        Check(File.Exists(ready), "Client did not publish a cooking station");
        var id = new ZPackage(File.ReadAllBytes(ready)).ReadZDOID();
        while (Time.realtimeSinceStartup < deadline &&
            (ZDOMan.instance.GetZDO(id)?.GetLong(ZDOVars.s_playerID) != peer.m_uid ||
             !ZNet.instance.GetPlayerList().Any(p => p.m_characterID.UserID == peer.m_uid))) yield return null;
        var state = ZDOMan.instance.GetZDO(id);
        Check(state != null && state.GetLong(ZDOVars.s_playerID) == peer.m_uid, "Inserted food did not replicate with its crafter");
        var crafter = ZNet.instance.GetPlayerList().Single(p => p.m_characterID.UserID == peer.m_uid);

        // Dedicated servers unload the scene outside their simulation area. Materialize the
        // original ZDO just for this interaction; let normal zone management release the view.
        var scene = ZNetScene.instance;
        var rack = scene.FindInstance(id);
        if (!rack)
        {
            var create = AccessTools.DeclaredMethod(typeof(ZNetScene), "CreateObject", new[] { typeof(ZDO) });
            rack = (GameObject)create.Invoke(scene, new object[] { state });
        }
        var station = rack.GetComponent<CookingStation>();
        var view = rack.GetComponent<ZNetView>();
        view.ClaimOwnership();
        var recipe = station.m_conversion.Single(c => c?.m_from && c.m_from.name == state.GetString("slot0"));
        Check(view.IsOwner() && view.GetZDO() == state && peer.m_uid != ZNet.GetUID(), "Collector did not acquire the inserted rack");
        station.m_recordCrafter = true;
        station.m_canGiveBonusYield = false;
        SetCookingSlot(station, 0, recipe.m_to, 1);
        SetCookingSlot(station, 1, station.m_overCookedItem, 2);
        var previous = ZNet.instance.GetReferencePosition();
        try
        {
            using var unlockMessages = new DedicatedUnlockMessages();
            using var collector = new Fixture(log, state.GetPosition() + Vector3.forward);
            collector.Initialize();
            var counts = Game.instance.GetPlayerProfile().m_playerStats[0].m_itemCraftStats;
            string item = recipe.m_to.m_itemData.m_shared.m_name;
            counts.TryGetValue(item, out var before);
            WithNativeDrops(drops =>
            {
                PressBulkFood(station, collector.Player);
                var outputs = drops();
                var drop = outputs.Single(i => WorldPrefab(i) == recipe.m_to.name);
                Check(outputs.Length == 2 && outputs.Count(i => WorldPrefab(i) == station.m_overCookedItem.name) == 1 &&
                    state.GetString("slot0") == "" && state.GetString("slot1") == "" &&
                    drop.m_itemData.m_crafterID == peer.m_uid && drop.m_itemData.m_crafterName == crafter.m_name,
                    "One bulk collection must clear both slots and credit the cooked food to its crafter");
                counts.TryGetValue(item, out var after);
                Check(after == before, "The collector received the remote crafter's credit");
            });
            view.InvokeRPC(peer.m_uid, CreditFence);
        }
        finally { ZNet.instance.SetReferencePosition(previous); }
        while (!File.Exists(Path.Combine(shared, "cooking-credited")) && Time.realtimeSinceStartup < deadline) yield return null;
        Check(File.Exists(Path.Combine(shared, "cooking-credited")), "Crafter did not confirm credit");
        log("CFC_COOKING_CREDIT_PASS one bulk collection produced both drops, remote food retained its crafter, no local food credit");
    }

    internal static IEnumerator ClientCookingCredit(string shared, Action<string> log)
    {
        var player = Player.m_localPlayer;
        var rack = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("piece_cookingstation"),
            player.transform.position + Vector3.right * 2f, Quaternion.identity);
        var view = rack.GetComponent<ZNetView>();
        try
        {
            var station = rack.GetComponent<CookingStation>();
            rack.GetComponent<WearNTear>().m_noSupportWear = false;
            var recipe = station.m_conversion.First(c => c?.m_from && c.m_to);
            var bag = player.GetInventory();
            string raw = recipe.m_from.m_itemData.m_shared.m_name, cooked = recipe.m_to.m_itemData.m_shared.m_name;
            var counts = Game.instance.GetPlayerProfile().m_playerStats[0].m_itemCraftStats;
            counts.TryGetValue(cooked, out var before);
            int stock = bag.CountItems(raw);
            long server = ZNet.instance.GetServerPeer().m_uid;
            bool collected = false;
            view.Register(CreditFence, sender => collected = sender == server);
            Check(view.IsOwner() && bag.AddItem(recipe.m_from.gameObject, 1), "Could not prepare client-owned rack and input");
            Check((bool)ProductionExecution.Cook.Invoke(station, new object[] { player, bag.GetItem(raw) }) &&
                bag.CountItems(raw) == stock && State(station).GetString("slot0") == recipe.m_from.name &&
                State(station).GetLong(ZDOVars.s_playerID) == ZNet.GetUID(), "Native cooking did not record and charge one input");
            var id = State(station).m_uid;
            ZDOMan.instance.ForceSendZDO(id);
            var pkg = new ZPackage();
            pkg.Write(id);
            string ready = Path.Combine(shared, "cooking-station");
            File.WriteAllBytes(ready + ".tmp", pkg.GetArray());
            File.Move(ready + ".tmp", ready);

            // The native stat RPC and the later fence travel on the same ordered connection.
            float deadline = Time.realtimeSinceStartup + 50f;
            while (!collected && Time.realtimeSinceStartup < deadline) yield return null;
            counts.TryGetValue(cooked, out var after);
            Check(collected && after == before + 1, $"Expected exactly one native craft stat: fence={collected}, before={before}, after={after}");
            File.WriteAllText(Path.Combine(shared, "cooking-credited"), "");
            log("CFC_COOKING_CREDIT_PASS connected crafter spent one input and received exactly one native item craft stat");
        }
        finally
        {
            if (rack && view.IsValid())
            {
                view.ClaimOwnership();
                ZNetScene.instance.Destroy(rack);
            }
        }
    }
}
