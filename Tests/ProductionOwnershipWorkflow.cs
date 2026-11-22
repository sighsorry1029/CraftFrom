using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// Two genuine TCP connections use synthetic authenticated ZNetPeer identities.
// This exercises the production packet handlers, not a real player login/client.
internal static class ProductionOwnershipWorkflow
{
    private const string IsolatedFolder = "cfc-native-1811a1283c5f4280bbf426b5f45694b2";
    private const string Hello = "sighsorry.CraftFrom.Sharing7";
    private const string Capability = "sighsorry.CraftFrom.PeerSharing7";
    private const string Exchange = "sighsorry.CraftFrom.Ownership4";
    private static readonly MethodInfo SaveContainer = AccessTools.DeclaredMethod(typeof(Container), "Save");
    private static readonly MethodInfo AddOre = AccessTools.DeclaredMethod(typeof(Smelter), "OnAddOre");
    private static readonly MethodInfo UpdateSmelter = AccessTools.DeclaredMethod(typeof(Smelter), "UpdateSmelter");
    private static readonly MethodInfo CookingInteract = AccessTools.DeclaredMethod(typeof(CookingStation), "OnInteract");
    private static readonly MethodInfo UpdateCooking = AccessTools.DeclaredMethod(typeof(CookingStation), "UpdateCooking");
    private static readonly MethodInfo RemoveDoneFood = AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_RemoveDoneItem");
    private static readonly MethodInfo ReceiveFood = AccessTools.DeclaredMethod(typeof(CookingStation), "RPC_AddItem");
    private static readonly FieldInfo LastRevision = AccessTools.DeclaredField(typeof(Container), "m_lastRevision");
    private static readonly FieldInfo ItemDrops = AccessTools.DeclaredField(typeof(ItemDrop), "s_instances");

    private sealed class Endpoint
    {
        internal ZNetPeer Peer;
        internal ZRpc Client;
        internal ZDO Actor;
        internal long Nonce;
        internal ZDOID Wanted, Facility;
        internal readonly HashSet<long> Participants = new();
        internal readonly List<ChestAuthority.Transfer> Replies = new();
        internal readonly List<ChestAuthority.Transfer> Requests = new();
    }

    internal static IEnumerator Run(Action<string> log)
    {
        if (!string.Equals(new DirectoryInfo(Paths.GameRootPath).Name, IsolatedFolder, StringComparison.OrdinalIgnoreCase))
        {
            log("CFC_PRODUCTION_OWNERSHIP_SKIPPED requires the named isolated runtime");
            yield break;
        }
        for (int i = 0; i < 240; ++i)
        {
            yield return new WaitForSecondsRealtime(0.5f);
            if (!Game.instance || !ZNetScene.instance || !ObjectDB.instance || !ZoneSystem.instance ||
                !ZNet.instance || !ZNet.instance.IsServer() || !Game.instance.m_playerPrefab ||
                !ZNetScene.instance.GetPrefab("smelter") || !ZNetScene.instance.GetPrefab("piece_chest_wood")) continue;
            try { Exercise(log); }
            catch (Exception error) { log("CFC_PRODUCTION_OWNERSHIP_FAIL " + error); }
            yield break;
        }
        log("CFC_PRODUCTION_OWNERSHIP_FAIL isolated world did not start");
    }

    private static Endpoint Connect(TcpListener listener, int number, Vector3 position)
    {
        var remote = ZSocket2.CreateSocket();
        remote.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var local = listener.AcceptTcpClient();
        local.NoDelay = true;
        var endpoint = new Endpoint
        {
            Client = new ZRpc(new ZSocket2(remote)),
            Peer = new ZNetPeer(new ZSocket2(local), false),
            Nonce = 60301 + number
        };
        long uid = 71019263740L + number;
        endpoint.Peer.m_uid = uid;
        endpoint.Peer.m_playerID = 5090123L + number;
        endpoint.Peer.m_refPos = position;
        int prefab = Game.instance.m_playerPrefab.name.GetStableHashCode();
        endpoint.Actor = ZDOMan.instance.CreateNewZDO(position, prefab);
        endpoint.Actor.SetPrefab(prefab);
        endpoint.Actor.Set(ZDOVars.s_playerID, endpoint.Peer.m_playerID);
        endpoint.Actor.SetOwner(uid);
        endpoint.Peer.m_characterID = endpoint.Actor.m_uid;
        endpoint.Client.Register<long, bool>(Capability, (rpc, target, present) =>
        {
            if (present) endpoint.Participants.Add(target); else endpoint.Participants.Remove(target);
        });
        endpoint.Client.Register<long, long, ZPackage>(Exchange, (rpc, from, to, packet) =>
        {
            Check(from == ZNet.GetUID() && to == uid, "Exchange peer identity was not authenticated");
            Check(ChestAuthority.Transfer.TryRead(packet, out var transfer), "Ownership message did not match the wire contract");
            Check(packet.Size() == (!transfer.Reply && transfer.DataRevision == 5u ? 88 : 80), "Unexpected ownership packet size");
            Check(packet.GetPos() == packet.Size(), "Exchange packet contained trailing bytes");
            if (!transfer.Reply)
            {
                endpoint.Requests.Add(transfer);
                return;
            }
            Check(transfer.Nonce == endpoint.Nonce && transfer.Chest == endpoint.Wanted &&
                transfer.Character == (endpoint.Facility != ZDOID.None ? endpoint.Facility : endpoint.Actor.m_uid), "Reply target/nonce/character mismatch");
            endpoint.Replies.Add(transfer);
        });
        ZNet.instance.GetPeers().Add(endpoint.Peer);
        ZDOMan.instance.AddPeer(endpoint.Peer);
        // The actual Harmony postfix registers the production handlers here.
        ZRoutedRpc.instance.AddPeer(endpoint.Peer);
        return endpoint;
    }

    private static void Pump(Endpoint[] peers, Func<bool> complete, string stage)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < 3)
        {
            foreach (var endpoint in peers)
            {
                endpoint.Peer.m_rpc.Update(0.001f);
                endpoint.Client.Update(0.001f);
            }
            if (complete()) return;
            Thread.Sleep(2);
        }
        throw new TimeoutException(stage);
    }

    internal static void Exercise(Action<string> log, bool pov = false, bool rangeOnly = false)
    {
        var position = new Vector3(563, 155, 582);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var endpoints = new List<Endpoint>();
        var targets = new List<GameObject>();
        long server = ZNet.GetUID();
        var oldPlayer = Player.m_localPlayer;
        bool oldLocalExists = Player.m_localPlayerExists;
        bool oldHudEnabled = MessageHud.instance && MessageHud.instance.enabled;
        try
        {
            listener.Start();
            endpoints.Add(Connect(listener, 0, position + Vector3.right * 4.75f));
            endpoints.Add(Connect(listener, 1, position + Vector3.forward));
            var peers = endpoints.ToArray();
            foreach (var endpoint in peers) endpoint.Client.Invoke(Hello);
            Pump(peers, () => peers.All(e => e.Participants.Contains(server) && peers.All(p => e.Participants.Contains(p.Peer.m_uid))),
                "two Sharing7 capability handshakes");
            log("CFC_PRODUCTION_OWNERSHIP_HANDSHAKE two localhost TCP ZRpc connections, current Sharing7/Ownership4 protocol");

            var chestObject = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("piece_chest_wood"), position, Quaternion.identity);
            targets.Add(chestObject);
            var chest = chestObject.GetComponent<Container>();
            var chestState = chestObject.GetComponent<ZNetView>().GetZDO();
            chestState.Set(ZDOVars.s_creator, 5090123L);
            chest.m_checkGuardStone = false;
            chest.m_privacy = Container.PrivacySetting.Public;
            var wood = ObjectDB.instance.GetItemPrefab("Wood");
            string woodName = wood.GetComponent<ItemDrop>().m_itemData.m_shared.m_name;
            Check(chest.GetInventory().AddItem(wood, 3), "Unable to seed chest inventory");
            byte[] stock = chestState.GetByteArray(ZDOVars.s_items).ToArray();
            if (rangeOnly)
            {
                float previous = Plugin.SearchRange.Value;
                try
                {
                    Plugin.SearchRange.Value = 0;
                    var requester = peers[0];
                    requester.Wanted = chestState.m_uid;
                    requester.Nonce += 10;
                    ushort generation = chestState.OwnerRevision;
                    requester.Client.Invoke(Exchange, requester.Peer.m_uid, server, new ChestAuthority.Transfer
                    {
                        Nonce = requester.Nonce, Chest = requester.Wanted, Character = requester.Actor.m_uid,
                        Generation = generation, Expiry = ZNet.instance.GetTimeSeconds() + 5
                    }.Write());
                    Pump(peers, () => requester.Replies.Count == 1, "inventory-only chest denial");
                    Check(!requester.Replies[0].Granted && chestState.IsOwner() && chestState.OwnerRevision == generation,
                        "A peer acquired an ordinary chest at zero range");
                    ProtectedDestinationPolicy(peers, position, targets, log);
                    var facility = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("smelter"), position, Quaternion.identity);
                    targets.Add(facility);
                    Race(peers, facility.GetComponent<ZNetView>().GetZDO());
                    Plugin.SearchRange.Value = 100;
                    Race(peers, chestState);
                    Check(stock.SequenceEqual(chestState.GetByteArray(ZDOVars.s_items)), "Range changes mutated chest stock");
                }
                finally { Plugin.SearchRange.Value = previous; }
                log("CFC_RANGE_PASS zero denied the chest, preserved protected deposits and facilities, then 100 allowed one chest owner without reconnect");
                return;
            }
            if (pov)
            {
                var special = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("PT_RunicAnvil"),position,Quaternion.identity);
                targets.Add(special);
                var ledger = special.GetComponent<ZNetView>().GetZDO();
                ledger.Set(ZDOVars.s_creator,5090123L);
                ledger.Set("pt.anvil.stock.v1","PT_AzuriteDust=1");
                Race(peers,ledger,4);
                Check(ledger.GetString("pt.anvil.stock.v1")=="PT_AzuriteDust=1","Role 4 transfer changed ledger");
                foreach (var peer in peers)
                {
                    var machine = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("smelter"),position+Vector3.left,Quaternion.identity);
                    targets.Add(machine);
                    var machineState=machine.GetComponent<ZNetView>().GetZDO();
                    machineState.Set(ZDOVars.s_creator,5090123L);
                    machineState.Set("pt.b.chestfeed",1f);
                    machineState.SetOwner(peer.Peer.m_uid);
                    peer.Facility=machineState.m_uid;
                }
                // Remove the special store from the automatic feed search radius.
                special.transform.position += Vector3.forward*40f;
                chest.m_privacy=Container.PrivacySetting.Private;
                // The second client owns a tagged machine built by the chest creator.
                // A claimed creator ID in its packet cannot authorize the private chest.
                var visitor=peers[1];
                visitor.Replies.Clear();
                visitor.Nonce+=10;
                visitor.Wanted=chestState.m_uid;
                var forged=new ChestAuthority.Transfer { Nonce=visitor.Nonce, Character=visitor.Facility, Chest=visitor.Wanted,
                    Generation=chestState.OwnerRevision, DataRevision=5, FeedOperator=5090123L, Expiry=ZNet.instance.GetTimeSeconds()+5 };
                visitor.Client.Invoke(Exchange,visitor.Peer.m_uid,server,forged.Write());
                Pump(peers,()=>visitor.Replies.Count==1,"private feed denial");
                Check(!visitor.Replies[0].Granted && chestState.IsOwner(),"Remote machine owner gained private chest control");
                chest.m_privacy=Container.PrivacySetting.Public;
                Race(peers,chestState,5);
                Check(chest.GetInventory().CountItems(woodName)==3 && stock.SequenceEqual(chestState.GetByteArray(ZDOVars.s_items)),"Role 5 handoff mutated unpaid stock");
                log("CFC_POV_TCP_PASS two independent machine owners and two repair users, one grant per generation, stale replay denied");
                return;
            }
            Race(peers, chestState);
            Check(chest.GetInventory().CountItems(woodName) == 3 && stock.SequenceEqual(chestState.GetByteArray(ZDOVars.s_items)),
                "Chest ownership exchange changed inventory");
            log("CFC_PRODUCTION_OWNERSHIP_CHEST_PASS one grant, one denial, original three Wood unchanged");

            ProtectedDestinationPolicy(peers, position, targets, log);

            var stationObject = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("smelter"), position, Quaternion.identity);
            targets.Add(stationObject);
            var station = stationObject.GetComponent<Smelter>();
            var stationState = stationObject.GetComponent<ZNetView>().GetZDO();
            Check(station.m_maxOre > 1 && station.m_conversion.Count > 0, "Smelter prefab lacks queue/conversions");
            string ore = station.m_conversion[0].m_from.gameObject.name;
            stationState.Set(ZDOVars.s_fuel, 0f);
            stationState.Set(ZDOVars.s_queued, station.m_maxOre - 1);
            for (int i = 0; i < station.m_maxOre - 1; ++i) stationState.Set("item" + i, ore);
            Check(ProductionPlanner.Capacity(station, false) == 1, "Smelter fixture must have exactly one remaining queue slot");
            var before = new ZPackage();
            stationState.Serialize(before);
            Race(peers.Reverse().ToArray(), stationState);
            var after = new ZPackage();
            stationState.Serialize(after);
            Check(before.GetArray().SequenceEqual(after.GetArray()) && ProductionPlanner.Capacity(station, false) == 1,
                "Facility ownership exchange mutated queue/fuel/metadata");
            log("CFC_PRODUCTION_OWNERSHIP_RACE_PASS station one grant/one denial, replay denied, generation/dataRevision/payload matched, last queue slot unchanged");

            var playerObject = UnityEngine.Object.Instantiate(Game.instance.m_playerPrefab, position + Vector3.right * 2f, Quaternion.identity);
            targets.Add(playerObject);
            var player = playerObject.GetComponent<Player>();
            player.SetPlayerID(Game.instance.GetPlayerProfile().GetPlayerID(), "CFC payload barrier fixture");
            player.SetLocalPlayer();
            if (MessageHud.instance) MessageHud.instance.enabled = false;
            player.GetInventory().RemoveAll();
            Check(player.GetPlayerID() != 0 && !player.IsDead(), "Native requester player was not initialized");

            RejectOwnerOnlyReplica(peers, player, position, targets, log, writeAfterRequest: false);
            RejectOwnerOnlyReplica(peers, player, position, targets, log, writeAfterRequest: true);
            RejectOwnerOnlyStation(peers, player, position, targets, log);
            FireplacePayloadBarriers(peers, player, position, targets, log, mismatch: true);
            FireplacePayloadBarriers(peers, player, position, targets, log, mismatch: false);
            foreach (var kind in new[] { typeof(Fermenter), typeof(ShieldGenerator), typeof(Turret) })
            {
                AdditionalFacilityPayloadBarrier(peers, player, position, targets, log, kind, mismatch: true);
                AdditionalFacilityPayloadBarrier(peers, player, position, targets, log, kind, mismatch: false);
            }
            RejectCompletedFoodCollection(peers, player, position, targets, log);
            CookingCollectionOwnerRace(peers, player, position, targets, log);
            AcceptMatchingHigherRevision(peers, player, position, targets, log);
            AcceptStationTickBeforeGrant(peers, player, position, targets, log);
            CancelledLateGrant(peers, player, position, targets, log);
            log("CFC_PRODUCTION_OWNERSHIP_PASS real TCP owner races plus native ZDOData payload barriers, quarantine/retry/handoff rejection and late-grant recovery");
        }
        finally
        {
            ProductionExecution.Cancel();
            ChestAuthority.Cancel();
            foreach (var target in targets)
            {
                if (!target) continue;
                var view = target.GetComponent<ZNetView>();
                if (view && view.IsValid()) { view.GetZDO().SetOwner(server); ZNetScene.instance.Destroy(target); }
                else UnityEngine.Object.Destroy(target);
            }
            Player.m_localPlayer = oldPlayer;
            Player.m_localPlayerExists = oldLocalExists;
            if (oldPlayer) ZNet.instance.SetReferencePosition(oldPlayer.transform.position);
            if (MessageHud.instance) MessageHud.instance.enabled = oldHudEnabled;
            foreach (var endpoint in endpoints)
            {
                if (endpoint.Actor != null) { endpoint.Actor.SetOwner(server); ZDOMan.instance.DestroyZDO(endpoint.Actor); }
                ZRoutedRpc.instance.RemovePeer(endpoint.Peer);
                ZNet.instance.GetPeers().Remove(endpoint.Peer);
                ZDOMan.instance.RemovePeer(endpoint.Peer);
                endpoint.Peer.m_rpc.Dispose();
                endpoint.Client.Dispose();
            }
            listener.Stop();
        }
    }

    private static void Race(Endpoint[] peers, ZDO state, uint role = 0)
    {
        Check(state.IsOwner(), "Fixture server must own the target initially");
        ushort generation = state.OwnerRevision;
        var requests = new Dictionary<Endpoint, ChestAuthority.Transfer>();
        foreach (var endpoint in peers)
        {
            endpoint.Replies.Clear();
            endpoint.Nonce += 10;
            endpoint.Wanted = state.m_uid;
            var request = new ChestAuthority.Transfer
            {
                Nonce = endpoint.Nonce,
                Chest = state.m_uid,
                Character = endpoint.Facility != ZDOID.None ? endpoint.Facility : endpoint.Actor.m_uid,
                Generation = generation,
                DataRevision = role,
                Expiry = ZNet.instance.GetTimeSeconds() + 5.0
            };
            requests.Add(endpoint, request);
            endpoint.Client.Invoke(Exchange, endpoint.Peer.m_uid, ZNet.GetUID(), request.Write());
        }
        Pump(peers, () => peers.All(e => e.Replies.Count == 1), "two ownership race replies");
        var winner = peers.Single(e => e.Replies[0].Granted);
        Check(peers.Count(e => !e.Replies[0].Granted) == 1, "Both peers claimed one owner generation");
        Check(state.GetOwner() == winner.Peer.m_uid && state.OwnerRevision == generation + 1 &&
            winner.Replies[0].Generation == state.OwnerRevision && winner.Replies[0].DataRevision == state.DataRevision &&
            winner.Replies[0].Payload.Equals(PayloadDigest.Of(state)),
            "Winner ownership or grant generation/data revision/payload mismatch");

        // Replaying the request cannot regain ownership or authorize a second use.
        foreach (var endpoint in peers)
            endpoint.Client.Invoke(Exchange, endpoint.Peer.m_uid, ZNet.GetUID(), requests[endpoint].Write());
        Pump(peers, () => peers.All(e => e.Replies.Count == 2), "replayed ownership requests");
        Check(peers.All(e => !e.Replies[1].Granted) && state.GetOwner() == winner.Peer.m_uid && state.OwnerRevision == generation + 1,
            "Replayed request transferred ownership a second time");
    }

    private static void CookingCollectionOwnerRace(Endpoint[] peers, Player player, Vector3 position, List<GameObject> targets, Action<string> log)
    {
        var instance = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("piece_cookingstation"), position, Quaternion.identity);
        targets.Add(instance);
        var station = instance.GetComponent<CookingStation>();
        var view = instance.GetComponent<ZNetView>();
        var state = view.GetZDO();
        var recipe = station.m_conversion.First(c => c?.m_from && c.m_to);
        station.m_canGiveBonusYield = false;
        for (int i = 0; i < 2; ++i)
        {
            ProductionWorkflow.SetCookingSlot(station, i, recipe.m_from, 0);
            ProductionWorkflow.SetCookingSlot(station, i, recipe.m_to, 1);
        }
        Race(peers, state, role: 2);
        var owner = peers.Single(p => p.Peer.m_uid == state.GetOwner());
        var initial = (List<ItemDrop>)ItemDrops.GetValue(null);
        var before = new HashSet<ItemDrop>(initial);
        var stock = new ZPackage(); player.GetInventory().Save(stock);
        try
        {
            // The race above uses real TCP and native ownership. Deliver a queued
            // vanilla RPC directly to the old owner's registered ZNetView handler.
            var parameters = new ZPackage(); parameters.Write(player.transform.position); parameters.Write(1); parameters.SetPos(0);
            view.HandleRoutedRPC(new ZRoutedRpc.RoutedRPCData { m_senderPeerID = owner.Peer.m_uid, m_targetPeerID = ZNet.GetUID(),
                m_targetZDO = state.m_uid, m_methodHash = "RPC_RemoveDoneItem".GetStableHashCode(), m_parameters = parameters });
            Check(state.GetString("slot0") == recipe.m_to.name && initial.All(before.Contains),
                "Previous owner paid a delayed native remove after transferring ownership");
            var request = CaptureRequest(peers, owner, player, station, () => ProductionWorkflow.PressBulkFood(station, player));
            Check(request.DataRevision == 2 && CookingCollection.IsBusy, "Bulk interaction used the ordinary station role");
            var generation = (ushort)(state.OwnerRevision + 1);
            uint revision = state.DataRevision + 1;
            var digest = PayloadDigest.Of(state);
            var approved = Payload(state);
            SendState(owner, state, generation, revision, approved);
            Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, "native cooking ownership payload");
            Check(CookingCollection.IsBusy && initial.All(before.Contains), "New owner paid before the authenticated grant arrived");
            SendGrant(owner, request, generation, revision, digest);
            Pump(peers, () => { ChestAuthority.Tick(); return !CookingCollection.IsBusy; }, "authorized cooking batch");
            var paid = initial.Where(i => i && !before.Contains(i)).ToArray();
            Check(paid.Length == 2 && paid.All(i => Utils.GetPrefabName(i.gameObject) == recipe.m_to.name) &&
                state.GetString("slot0") == "" && state.GetString("slot1") == "", "Winning cooking owner did not pay exactly two world outputs");
            SendGrant(owner, request, generation, revision, digest);
            const string fence = "CFC.Tests.CollectionFence";
            bool received = false;
            owner.Peer.m_rpc.Register(fence, rpc => rpc.Invoke(fence));
            owner.Client.Register(fence, rpc => received = true);
            owner.Client.Invoke(fence);
            Pump(peers, () => { ChestAuthority.Tick(); return received; }, "ordered acknowledgement after replayed cooking grant");
            var finalStock = new ZPackage(); player.GetInventory().Save(finalStock);
            Check(initial.Count(i => i && !before.Contains(i)) == 2 && stock.GetArray().SequenceEqual(finalStock.GetArray()),
                "Replayed grant or stale old-owner callback duplicated an output or changed backpack stock");
            log("CFC_COOKING_COLLECTION_OWNERSHIP_PASS real two-peer role-2 race, rejected old-owner registered receiver, matched native ZDOData/grant and exactly two world drops");
        }
        finally
        {
            foreach (var item in initial.Where(i => i && !before.Contains(i))) targets.Add(item.gameObject);
        }
    }

    private static void ProtectedDestinationPolicy(Endpoint[] peers, Vector3 position, List<GameObject> targets, Action<string> log)
    {
        const string provider = "CFC.Tests.TcpDestination";
        var policies = (IDictionary)AccessTools.DeclaredField(typeof(MaterialPolicies), "Policies").GetValue(null);
        object previous = policies[provider];
        var oldPlayer = Player.m_localPlayer;
        IDisposable policy = null;
        try
        {
            // A dedicated owner has no local player. Permission must use the
            // authenticated actor from each actual TCP connection instead.
            Player.m_localPlayer = null;
            var instance = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("piece_chest_private"), position, Quaternion.identity);
            targets.Add(instance);
            var chest = instance.GetComponent<Container>();
            var state = instance.GetComponent<ZNetView>().GetZDO();
            state.Set(ZDOVars.s_creator, peers[0].Peer.m_playerID);
            chest.m_privacy = Container.PrivacySetting.Public;
            chest.m_checkGuardStone = false;
            Check(chest.GetInventory().AddItem(ObjectDB.instance.GetItemPrefab("Wood"), 3), "Could not seed destination");
            var stock = state.GetByteArray(ZDOVars.s_items).ToArray();
            var actors = new List<long>();
            policy = API.RegisterContainerPolicy(provider, new[] { "piece_chest_private" }, (target, actor) =>
            {
                Check(!Player.m_localPlayer && target == chest, "Destination policy used a local avatar or wrong target");
                actors.Add(actor);
                return actor == peers[0].Peer.m_playerID;
            });
            instance.name = "Cosmetic destination rename";
            Check(!MaterialPolicies.SourceAllowed(chest), "Cosmetic rename exposed the registered escrow as a source");
            ushort generation = state.OwnerRevision;
            object registered = policies[provider];
            foreach (bool missingPolicy in new[] { false, true })
            {
                if (missingPolicy) policies.Remove(provider);
                var endpoint = peers[0];
                endpoint.Replies.Clear();
                endpoint.Nonce += 10;
                endpoint.Wanted = state.m_uid;
                endpoint.Client.Invoke(Exchange, endpoint.Peer.m_uid, ZNet.GetUID(), new ChestAuthority.Transfer
                {
                    Nonce = endpoint.Nonce, Chest = state.m_uid, Character = endpoint.Actor.m_uid,
                    Generation = generation, DataRevision = missingPolicy ? 1u : 0u, Expiry = ZNet.instance.GetTimeSeconds() + 5
                }.Write());
                Pump(peers, () => endpoint.Replies.Count == 1, "destination role mismatch response");
                policies[provider] = registered;
                Check(!endpoint.Replies[0].Granted && state.IsOwner() && state.OwnerRevision == generation,
                    "Missing owner policy or a downgraded source request granted the protected destination");
            }
            foreach (var endpoint in peers.Reverse())
            {
                endpoint.Replies.Clear();
                endpoint.Nonce += 10;
                endpoint.Wanted = state.m_uid;
                var request = new ChestAuthority.Transfer
                {
                    Nonce = endpoint.Nonce, Chest = state.m_uid, Character = endpoint.Actor.m_uid,
                    Generation = generation, DataRevision = 1, Expiry = ZNet.instance.GetTimeSeconds() + 5
                };
                endpoint.Client.Invoke(Exchange, endpoint.Peer.m_uid, ZNet.GetUID(), request.Write());
                Pump(peers, () => endpoint.Replies.Count == 1, "protected destination policy response");
                Check(endpoint.Replies[0].Granted == (endpoint == peers[0]), "Destination policy granted the wrong buyer");
                if (endpoint != peers[0]) Check(state.IsOwner() && state.OwnerRevision == generation,
                    "Denied destination request changed authority");
            }
            Check(state.GetOwner() == peers[0].Peer.m_uid && state.OwnerRevision == generation + 1 &&
                actors.Contains(peers[0].Peer.m_playerID) && actors.Contains(peers[1].Peer.m_playerID) &&
                stock.SequenceEqual(state.GetByteArray(ZDOVars.s_items)), "Policy did not preserve identity, exact generation or stock");
            log("CFC_MATERIAL_DESTINATION_TCP_PASS authenticated wrong buyer denied, permitted buyer granted without local avatar, renamed network prefab remained excluded, stock unchanged");

            // A cooperating provider can later complete its own authenticated
            // owner-to-server handoff while an older CFC proof is still detached.
            // This section supplies that verified protocol evidence explicitly;
            // Homestead's separate TCP suite verifies its wire-level exchange.
            ushort previousGeneration = state.OwnerRevision;
            byte[] authoritative = Payload(state).GetArray();
            state.SetOwner(ZNet.GetUID());
            var oldAttempt = new ChestAuthority.Attempt();
            oldAttempt.Claims.Add(state.m_uid, new ChestAuthority.Claim
            {
                Target = chest, Owner = peers[0].Peer.m_uid, Remote = true,
                Generation = (ushort)(previousGeneration - 1), Granted = true,
                DataRevision = state.DataRevision, ExpectedPayload = PayloadDigest.Of(authoritative)
            });
            var proofs = (Dictionary<ZDOID, List<ChestAuthority.Attempt>>)AccessTools.DeclaredField(typeof(ChestAuthority), "Unverified").GetValue(null);
            proofs[state.m_uid] = new List<ChestAuthority.Attempt> { oldAttempt };
            chest.GetInventory().GetAllItems().Single().m_stack = 9; // Stale managed replica only.
            Check(API.IsMaterialTargetBlocked(chest) && !instance.GetComponent<ZNetView>().IsOwner(),
                "Old proof did not quarantine the protected destination");
            Check(!API.AcceptMaterialDestinationHandoff("unknown provider", state, peers[0].Peer, previousGeneration, authoritative) &&
                !API.AcceptMaterialDestinationHandoff(provider, state, peers[0].Peer, (ushort)(previousGeneration - 1), authoritative) &&
                !API.AcceptMaterialDestinationHandoff(provider, state, peers[0].Peer, previousGeneration, new byte[] { 1, 2, 3 }) &&
                API.IsMaterialTargetBlocked(chest), "Unverified provider, generation or payload released quarantine");
            Check(API.AcceptMaterialDestinationHandoff(provider, state, peers[0].Peer, previousGeneration, authoritative) &&
                !API.IsMaterialTargetBlocked(chest) && instance.GetComponent<ZNetView>().IsOwner() &&
                chest.GetInventory().GetAllItems().Single().m_stack == 3 &&
                Payload(state).GetArray().SequenceEqual(authoritative), "Verified independent handoff did not restore exact inventory trust");
            log("CFC_MATERIAL_IMPORTED_PROOF_PASS wrong provider/generation/payload rejected; registered authenticated handoff released stale quarantine and force-loaded exact stock without payload mutation");
        }
        finally
        {
            policy?.Dispose();
            if (previous == null) policies.Remove(provider); else policies[provider] = previous;
            Player.m_localPlayer = oldPlayer;
            ChestCatalog.Invalidate();
        }
    }

    private sealed class InputFixture
    {
        internal Container Chest;
        internal Smelter Station;
        internal ItemDrop Input;
        internal ZDO ChestState => Chest.GetComponent<ZNetView>().GetZDO();
        internal ZDO StationState => Station.GetComponent<ZNetView>().GetZDO();
        internal string Name => Input.m_itemData.m_shared.m_name;
        internal int Stock => Chest.GetInventory().CountItems(Name);

        internal void Isolate()
        {
            Chest.enabled = false;
            ChestCatalog.Invalidate();
        }
    }

    private static InputFixture CreateInput(Player player, Vector3 position, List<GameObject> targets)
    {
        player.GetInventory().RemoveAll();
        var chestObject = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("piece_chest_wood"), position, Quaternion.identity);
        targets.Add(chestObject);
        var stationObject = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab("smelter"), position + Vector3.forward * 2f, Quaternion.identity);
        targets.Add(stationObject);
        var fixture = new InputFixture
        {
            Chest = chestObject.GetComponent<Container>(), Station = stationObject.GetComponent<Smelter>()
        };
        fixture.Station.m_maxOre = 3;
        fixture.Input = fixture.Station.m_conversion.First(c => c?.m_from).m_from;
        fixture.ChestState.Set(ZDOVars.s_creator, player.GetPlayerID());
        fixture.Chest.m_checkGuardStone = false;
        fixture.Chest.m_privacy = Container.PrivacySetting.Public;
        fixture.Chest.GetInventory().RemoveAll();
        Check(fixture.Chest.GetInventory().AddItem(fixture.Input.gameObject, 2), "Could not seed native production source");
        ((HashSet<string>)AccessTools.DeclaredField(typeof(Player), "m_knownMaterial").GetValue(player)).Add(fixture.Name);
        ChestCatalog.Invalidate();
        Check(ChestCatalog.Nearby(player).Contains(fixture.Chest) && ChestAuthority.Ready(fixture.Chest) &&
              ChestAuthority.Ready(fixture.Station), "Fresh native source/target is not eligible");
        return fixture;
    }

    private static ZPackage Payload(ZDO state)
    {
        var payload = new ZPackage();
        state.Serialize(payload);
        return payload;
    }

    private static void SendState(Endpoint owner, ZDO replica, ushort generation, uint revision, ZPackage payload)
    {
        // Use the game's real registered RPC, not a direct assignment or test copy
        // of its revision rule. The endpoint already belongs to ZDOMan.AddPeer.
        var packet = new ZPackage();
        packet.Write(0); // invalidated sector count
        packet.Write(replica.m_uid);
        packet.Write(generation);
        packet.Write(revision);
        packet.Write(ZNet.GetUID());
        packet.Write(replica.GetPosition());
        packet.Write(payload);
        packet.Write(ZDOID.None);
        owner.Client.Invoke("ZDOData", packet);
    }

    private static void SendGrant(Endpoint owner, ChestAuthority.Transfer request, ushort generation, uint revision, PayloadDigest payload)
    {
        request.Reply = true;
        request.Granted = true;
        request.Generation = generation;
        request.DataRevision = revision;
        request.Payload = payload;
        var packet = request.Write();
        Check(packet.Size() == 80, "Ownership grant did not contain the complete payload digest");
        owner.Client.Invoke(Exchange, owner.Peer.m_uid, ZNet.GetUID(), packet);
    }

    private static ChestAuthority.Transfer CaptureRequest(Endpoint[] peers, Endpoint owner, Player player, Component target, Action start)
    {
        owner.Requests.Clear();
        start();
        Pump(peers, () => owner.Requests.Count == 1, "native action's ownership request");
        var request = owner.Requests.Single();
        Check(!request.Reply && request.Chest == target.GetComponent<ZNetView>().GetZDO().m_uid &&
              request.Character == player.GetZDOID(), "Native action requested the wrong target or actor");
        return request;
    }

    private static void Insert(InputFixture fixture, Player player) => AddOre.Invoke(fixture.Station, new object[] { null, player, null });

    private static void RejectOwnerOnlyReplica(Endpoint[] peers, Player player, Vector3 position, List<GameObject> targets, Action<string> log,
        bool writeAfterRequest)
    {
        var fixture = CreateInput(player, position, targets);
        var state = fixture.ChestState;
        var owner = peers[0];
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint authoritativeRevision = state.DataRevision;
        var authoritativePayload = Payload(state);
        var authoritativeDigest = PayloadDigest.Of(state);
        var request = default(ChestAuthority.Transfer);
        if (writeAfterRequest)
            request = CaptureRequest(peers, owner, player, fixture.Chest, () => Insert(fixture, player));
        // Reproduce an external adapter calling Container.Save despite not owning
        // the chest. Vanilla OnContainerChanged would normally avoid this write.
        Check(fixture.Chest.GetInventory().AddItem(fixture.Input.gameObject, 2), "Could not create the divergent replica");
        SaveContainer.Invoke(fixture.Chest, null);
        uint dirtyRevision = state.DataRevision;
        Check(dirtyRevision > authoritativeRevision && !PayloadDigest.Of(state).Equals(authoritativeDigest) && fixture.Stock == 4,
            "Non-owner Save did not create a newer, different local payload");
        var dirtyBytes = state.GetByteArray(ZDOVars.s_items).ToArray();
        var stationBytes = Payload(fixture.StationState).GetArray();
        if (!writeAfterRequest)
            request = CaptureRequest(peers, owner, player, fixture.Chest, () => Insert(fixture, player));
        SendGrant(owner, request, generation, authoritativeRevision, authoritativeDigest);
        SendState(owner, state, generation, authoritativeRevision, authoritativePayload);
        Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, "native owner-only ZDOData delivery");
        Check(state.DataRevision == dirtyRevision && dirtyBytes.SequenceEqual(state.GetByteArray(ZDOVars.s_items)),
            "Native owner-only branch unexpectedly replaced the newer local payload");
        ChestAuthority.Tick();
        Check(fixture.Stock == 4 && player.GetInventory().NrOfItems() == 0 &&
              dirtyBytes.SequenceEqual(state.GetByteArray(ZDOVars.s_items)) &&
              stationBytes.SequenceEqual(Payload(fixture.StationState).GetArray()),
            "Payload mismatch spent source stock or produced an ore queue entry");

        bool? reacquired = null;
        ChestAuthority.Acquire(player, new[] { fixture.Chest }, granted => reacquired = granted);
        Check(reacquired == false && !ChestAuthority.Ready(fixture.Chest), "A dirty local owner bypassed the failed payload proof on retry");
        Insert(fixture, player);
        Check(fixture.Stock == 4 && fixture.StationState.GetInt(ZDOVars.s_queued) == 0 &&
              dirtyBytes.SequenceEqual(state.GetByteArray(ZDOVars.s_items)), "Native retry consumed the quarantined local replica");

        var requester = peers[1];
        requester.Nonce += 10;
        requester.Wanted = state.m_uid;
        requester.Replies.Clear();
        var handoff = new ChestAuthority.Transfer
        {
            Nonce = requester.Nonce, Chest = state.m_uid, Character = requester.Actor.m_uid,
            Generation = state.OwnerRevision, Expiry = ZNet.instance.GetTimeSeconds() + 5.0
        };
        requester.Client.Invoke(Exchange, requester.Peer.m_uid, ZNet.GetUID(), handoff.Write());
        Pump(peers, () => requester.Replies.Count == 1, "quarantined owner's attempted handoff");
        Check(!requester.Replies[0].Granted && state.IsOwner() && state.OwnerRevision == generation && fixture.Stock == 4 &&
              dirtyBytes.SequenceEqual(state.GetByteArray(ZDOVars.s_items)) && stationBytes.SequenceEqual(Payload(fixture.StationState).GetArray()),
            "A quarantined owner exported its unverified inventory to another peer");
        fixture.Isolate();
        log("CFC_PRODUCTION_PAYLOAD_MISMATCH_PASS " + (writeAfterRequest ? "write-during-handoff" : "write-before-request") +
            " native owner-only ZDOData retained revision-ahead payload; insert/local retry/remote handoff denied without stock or queue mutation");
    }

    private static void RejectOwnerOnlyStation(Endpoint[] peers, Player player, Vector3 position, List<GameObject> targets, Action<string> log)
    {
        var fixture = CreateInput(player, position, targets);
        fixture.Chest.GetInventory().RemoveAll();
        Check(player.GetInventory().AddItem(fixture.Input.gameObject, 1), "Could not seed quarantined station fixture");
        var state = fixture.StationState;
        var owner = peers[0];
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint authoritativeRevision = state.DataRevision;
        var authoritativePayload = Payload(state);
        var authoritativeDigest = PayloadDigest.Of(state);
        state.Set("item0", fixture.Input.name);
        state.Set(ZDOVars.s_queued, 1);
        uint dirtyRevision = state.DataRevision;
        var dirtyPayload = Payload(state).GetArray();
        Check(dirtyRevision > authoritativeRevision && ProductionPlanner.Capacity(fixture.Station, false) == 2,
            "Station fixture did not create a newer divergent queue with space remaining");
        var request = CaptureRequest(peers, owner, player, fixture.Station, () => Insert(fixture, player));
        SendGrant(owner, request, generation, authoritativeRevision, authoritativeDigest);
        SendState(owner, state, generation, authoritativeRevision, authoritativePayload);
        Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, "station owner-only ZDOData delivery");
        ChestAuthority.Tick();
        Check(state.DataRevision == dirtyRevision && ChestAuthority.RequiresProof(fixture.Station) &&
              dirtyPayload.SequenceEqual(Payload(state).GetArray()) && player.GetInventory().CountItems(fixture.Name) == 1,
            "Unverified station payload consumed backpack ore or changed its queue");
        UpdateSmelter.Invoke(fixture.Station, null);
        Check(state.IsOwner() && !fixture.Station.GetComponent<ZNetView>().IsOwner() &&
              dirtyPayload.SequenceEqual(Payload(state).GetArray()) && state.DataRevision == dirtyRevision,
            "Quarantined station's native owner tick changed its queue, fuel or startTime");
        Insert(fixture, player);
        Check(ChestAuthority.RequiresProof(fixture.Station) && dirtyPayload.SequenceEqual(Payload(state).GetArray()) &&
              player.GetInventory().CountItems(fixture.Name) == 1 && fixture.Stock == 0,
            "Quarantined local station fell back to vanilla backpack consumption");
        fixture.Isolate();
        log("CFC_PRODUCTION_STATION_QUARANTINE_PASS native owner-only station mismatch denied owner tick, insertion and subsequent vanilla-backpack fallback without payment");
    }

    private static void FireplacePayloadBarriers(Endpoint[] peers, Player player, Vector3 position,
        List<GameObject> targets, Action<string> log, bool mismatch)
    {
        player.GetInventory().RemoveAll();
        var prefab = ZNetScene.instance.GetPrefab("fire_pit");
        if (!prefab || !prefab.GetComponent<Fireplace>())
            prefab = ZNetScene.instance.m_prefabs.First(p => p && p.GetComponent<Fireplace>() &&
                p.GetComponent<Fireplace>().m_canRefill && !p.GetComponent<Fireplace>().m_infiniteFuel &&
                p.GetComponent<Fireplace>().m_fuelItem);
        var instance = UnityEngine.Object.Instantiate(prefab, position + Vector3.forward * 2f, Quaternion.identity);
        targets.Add(instance);
        var fire = instance.GetComponent<Fireplace>();
        fire.CancelInvoke();
        fire.m_maxFuel = 3f; fire.m_secPerFuel = 1000f; fire.m_canTurnOff = false;
        var view = instance.GetComponent<ZNetView>();
        var state = view.GetZDO();
        state.Set(ZDOVars.s_fuel, 0f);
        state.Set(ZDOVars.s_state, 1);
        state.Set(ZDOVars.s_lastTime, ZNet.instance.GetTime().Ticks - TimeSpan.TicksPerSecond);
        Check(ProductionExecution.Available(fire, true) && ChestAuthority.Ready(fire), "Fresh native Fireplace is not eligible");
        Check(player.GetInventory().AddItem(fire.m_fuelItem.gameObject, 2), "Could not seed Fireplace fuel");
        string name = fire.m_fuelItem.m_itemData.m_shared.m_name;
        ((HashSet<string>)AccessTools.DeclaredField(typeof(Player), "m_knownMaterial").GetValue(player)).Add(name);
        var selected = player.GetInventory().GetAllItems().Single();
        var owner = peers[0];
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint deliveredRevision = mismatch ? state.DataRevision : state.DataRevision + 1;
        var approved = Payload(state);
        var digest = PayloadDigest.Of(state);
        if (mismatch) state.Set(ZDOVars.s_fuel, 1f);
        byte[] current = Payload(state).GetArray();
        uint currentRevision = state.DataRevision;
        var request = CaptureRequest(peers, owner, player, fire, () => fire.Interact(player, false, false));
        if (mismatch) SendGrant(owner, request, generation, deliveredRevision, digest);
        SendState(owner, state, generation, deliveredRevision, approved);
        Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, "Fireplace native ownership payload");
        if (mismatch) ChestAuthority.Tick();
        var tick = AccessTools.DeclaredMethod(typeof(Fireplace), "UpdateFireplace");
        tick.Invoke(fire, null);
        AccessTools.DeclaredMethod(typeof(Fireplace), "RPC_AddFuel").Invoke(fire, new object[] { ZNet.GetUID() });
        AccessTools.DeclaredMethod(typeof(Fireplace), "RPC_AddFuelAmount").Invoke(fire, new object[] { ZNet.GetUID(), 2f });
        AccessTools.DeclaredMethod(typeof(Fireplace), "RPC_SetFuelAmount").Invoke(fire, new object[] { ZNet.GetUID(), 3f });
        Check(state.IsOwner() && !view.IsOwner() && ChestAuthority.RequiresProof(fire) &&
            player.GetInventory().CountItems(name) == 2 &&
            (mismatch ? current.SequenceEqual(Payload(state).GetArray()) && state.DataRevision == currentRevision :
                PayloadDigest.Of(state).Equals(digest) && state.DataRevision == deliveredRevision),
            "Unverified Fireplace owner tick/RPC mutated fuel, timestamp or source stock");
        if (mismatch)
        {
            fire.Interact(player, false, false);
            fire.UseItem(player, selected);
            Check(current.SequenceEqual(Payload(state).GetArray()) && player.GetInventory().CountItems(name) == 2 &&
                ChestAuthority.RequiresProof(fire), "Quarantined Fireplace fell back to native backpack fuel consumption");
            log("CFC_FIREPLACE_PAYLOAD_MISMATCH_PASS native owner-only revision-ahead payload; tick/RPC/Interact/UseItem denied without fuel or backpack mutation");
        }
        else
        {
            SendGrant(owner, request, generation, deliveredRevision, digest);
            Pump(peers, () => { ChestAuthority.Tick(); return !ProductionExecution.IsBusy; }, "Fireplace approved payload insertion");
            Check(!ChestAuthority.RequiresProof(fire) && view.IsOwner() && state.GetFloat(ZDOVars.s_fuel) == 1f &&
                player.GetInventory().CountItems(name) == 1, "Approved Fireplace payload did not commit exactly one native fuel item");
            long previous = state.GetLong(ZDOVars.s_lastTime);
            tick.Invoke(fire, null);
            Check(state.GetLong(ZDOVars.s_lastTime) > previous && state.GetFloat(ZDOVars.s_fuel) > 0f &&
                state.GetFloat(ZDOVars.s_fuel) <= 1f && player.GetInventory().CountItems(name) == 1,
                "Verified Fireplace did not resume native owner tick without another payment");
            log("CFC_FIREPLACE_PAYLOAD_MATCH_PASS native payload-before-grant held owner tick/RPC; matching grant accepted one fuel and resumed original UpdateFireplace");
        }
    }

    private static void AdditionalFacilityPayloadBarrier(Endpoint[] peers, Player player, Vector3 position,
        List<GameObject> targets, Action<string> log, Type kind, bool mismatch)
    {
        player.GetInventory().RemoveAll();
        string preferred = kind == typeof(Fermenter) ? "fermenter" : kind == typeof(ShieldGenerator) ? "piece_shieldgenerator" : "piece_turret";
        var prefab = ZNetScene.instance.m_prefabs.OrderByDescending(value => value && value.name == preferred).FirstOrDefault(value => value && value.GetComponentInChildren(kind) &&
            (kind != typeof(ShieldGenerator) || ((ShieldGenerator)value.GetComponentInChildren(kind)).m_fuelItems.Count > 0) &&
            (kind != typeof(Turret) || ((Turret)value.GetComponentInChildren(kind)).m_allowedAmmo.Count > 0));
        Check(prefab, "No native proof fixture for " + kind.Name);
        var instance = UnityEngine.Object.Instantiate(prefab, position + Vector3.forward * 2f, Quaternion.identity);
        targets.Add(instance);
        var station = instance.GetComponentInChildren(kind);
        if (station is ShieldGenerator initialize)
            AccessTools.DeclaredMethod(typeof(ShieldGenerator), "Start").Invoke(initialize, null);
        ((MonoBehaviour)station).CancelInvoke();
        var view = ProductionFacilities.View(station);
        var state = view.GetZDO();
        if (station is Fermenter barrel) state.Set(ZDOVars.s_content, 0);
        else if (station is ShieldGenerator shield) { shield.m_maxFuel = 3; state.Set(ZDOVars.s_fuel, 0f); }
        else
        {
            var turret = (Turret)station;
            turret.m_defaultAmmo = null; turret.m_maxAmmo = 3;
            state.Set(ZDOVars.s_ammo, 0); state.Set(ZDOVars.s_ammoType, "");
        }
        Check(ProductionExecution.Available(station, true) && ChestAuthority.Ready(station), "Fresh native facility proof fixture unavailable");
        var input = ProductionPlanner.Inputs(station, station is ShieldGenerator).First();
        Check(player.GetInventory().AddItem(input.gameObject, 1) && player.GetInventory().AddItem(input.gameObject, 1),
            "Could not seed two native facility proof items");
        string name = input.m_itemData.m_shared.m_name;
        Check(player.GetInventory().CountItems(name) == 2, "Native facility proof seed did not retain exactly two items");
        ((HashSet<string>)AccessTools.DeclaredField(typeof(Player), "m_knownMaterial").GetValue(player)).Add(name);
        var selected = player.GetInventory().GetAllItems().First();
        void Insert()
        {
            if (station is Fermenter fermenter) fermenter.UseItem(player, selected);
            else if (station is ShieldGenerator fuelStation)
                AccessTools.DeclaredMethod(typeof(ShieldGenerator), "OnAddFuel").Invoke(fuelStation, new object[] { fuelStation.m_addFuelSwitch, player, selected });
            else ((Turret)station).UseItem(player, selected);
        }
        void Receive()
        {
            if (station is Fermenter fermenter)
            {
                AccessTools.DeclaredMethod(typeof(Fermenter), "SlowUpdate").Invoke(fermenter, null);
                AccessTools.DeclaredMethod(typeof(Fermenter), "RPC_AddItem").Invoke(fermenter,
                    new object[] { ZNet.GetUID(), input.name.GetStableHashCode(), false });
                AccessTools.DeclaredMethod(typeof(Fermenter), "RPC_Tap").Invoke(fermenter, new object[] { ZNet.GetUID() });
            }
            else if (station is ShieldGenerator shieldStation)
            {
                AccessTools.DeclaredMethod(typeof(ShieldGenerator), "RPC_AddFuel").Invoke(shieldStation, new object[] { ZNet.GetUID() });
                AccessTools.DeclaredMethod(typeof(ShieldGenerator), "RPC_SetFuel").Invoke(shieldStation, new object[] { ZNet.GetUID(), 3f });
            }
            else AccessTools.DeclaredMethod(typeof(Turret), "RPC_AddAmmo").Invoke(station, new object[] { ZNet.GetUID(), input.name });
        }
        var owner = peers[0];
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint deliveredRevision = mismatch ? state.DataRevision : state.DataRevision + 1;
        var approved = Payload(state);
        var digest = PayloadDigest.Of(state);
        if (mismatch)
        {
            if (station is Fermenter fermenter)
            {
                state.Set(ZDOVars.s_content, input.name.GetStableHashCode());
                fermenter.m_fermentationDuration = 0f;
                state.Set(ZDOVars.s_startTime, Math.Max(1L, ZNet.instance.GetTime().Ticks - TimeSpan.TicksPerSecond));
            }
            else if (station is ShieldGenerator) state.Set(ZDOVars.s_fuel, 1f);
            else { state.Set(ZDOVars.s_ammo, 1); state.Set(ZDOVars.s_ammoType, input.name); }
        }
        byte[] dirty = Payload(state).GetArray();
        uint dirtyRevision = state.DataRevision;
        bool? acquired = null;
        var request = CaptureRequest(peers, owner, player, station, () =>
            ChestAuthority.Acquire(player, Array.Empty<Container>(), accepted => acquired = accepted, station));
        if (mismatch) SendGrant(owner, request, generation, deliveredRevision, digest);
        SendState(owner, state, generation, deliveredRevision, approved);
        Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, kind.Name + " original ZDOData owner delivery");
        if (mismatch) ChestAuthority.Tick();
        log($"CFC_FACILITY_PROOF_BEFORE kind={kind.Name} mismatch={mismatch} acquired={acquired} rawOwner={state.IsOwner()} viewOwner={view.IsOwner()} proof={ChestAuthority.RequiresProof(station)} revision={state.DataRevision}/{dirtyRevision}/{deliveredRevision} content={state.GetInt(ZDOVars.s_content)} start={state.GetLong(ZDOVars.s_startTime)}");
        Receive();
        Check(!view.IsOwner() && ChestAuthority.RequiresProof(station) && player.GetInventory().CountItems(name) == 2 &&
            (mismatch ? dirty.SequenceEqual(Payload(state).GetArray()) && state.DataRevision == dirtyRevision :
                PayloadDigest.Of(state).Equals(digest) && state.DataRevision == deliveredRevision),
            $"Unverified facility receiver/owner tick changed payload or stock: {kind.Name} rawOwner={state.IsOwner()} viewOwner={view.IsOwner()} proof={ChestAuthority.RequiresProof(station)} stock={player.GetInventory().CountItems(name)} revision={state.DataRevision}/{dirtyRevision}/{deliveredRevision} payloadSame={dirty.SequenceEqual(Payload(state).GetArray())} content={state.GetInt(ZDOVars.s_content)} start={state.GetLong(ZDOVars.s_startTime)}");
        if (mismatch)
        {
            Check(acquired == false, "Mismatching facility ownership claim was not cancelled");
            Insert();
            if (station is Fermenter ready) ready.Interact(player, false, false);
            Check(ChestAuthority.RequiresProof(station) && dirty.SequenceEqual(Payload(state).GetArray()) &&
                player.GetInventory().CountItems(name) == 2 &&
                (!(station is Fermenter tapped) || !tapped.IsInvoking("DelayedTap")),
                "Quarantined facility retried via native payment or completed-output collection");
            log("CFC_FACILITY_" + kind.Name.ToUpperInvariant() + "_PAYLOAD_MISMATCH_PASS real TCP native owner-only revision-ahead delivery; receiver/retry/collection denied without mutation");
        }
        else
        {
            SendGrant(owner, request, generation, deliveredRevision, digest);
            Pump(peers, () => { ChestAuthority.Tick(); return acquired.HasValue; }, kind.Name + " matching payload grant");
            Check(acquired == true && view.IsOwner() && !ChestAuthority.RequiresProof(station), "Matching facility payload was not trusted");
            Insert();
            bool output = station is Fermenter ? state.GetInt(ZDOVars.s_content) == input.name.GetStableHashCode() :
                station is ShieldGenerator ? state.GetFloat(ZDOVars.s_fuel) == 1f : state.GetInt(ZDOVars.s_ammo) == 1;
            Check(output && player.GetInventory().CountItems(name) == 1, "Verified facility did not accept exactly one native payment");
            log("CFC_FACILITY_" + kind.Name.ToUpperInvariant() + "_PAYLOAD_MATCH_PASS real TCP native payload-before-grant held receiver; matching proof accepted exactly one native item");
        }
    }

    private static void RejectCompletedFoodCollection(Endpoint[] peers, Player player, Vector3 position, List<GameObject> targets, Action<string> log)
    {
        player.GetInventory().RemoveAll();
        var prefab = ZNetScene.instance.GetPrefab("piece_cookingstation");
        if (!prefab || !prefab.GetComponent<CookingStation>())
            prefab = ZNetScene.instance.m_prefabs.First(p => p && p.GetComponent<CookingStation>() &&
                p.GetComponent<CookingStation>().m_slots.Length > 0 &&
                p.GetComponent<CookingStation>().m_conversion.Any(c => c?.m_from && c.m_to));
        var instance = UnityEngine.Object.Instantiate(prefab, position + Vector3.forward * 2f, Quaternion.identity);
        targets.Add(instance);
        var station = instance.GetComponent<CookingStation>();
        var conversion = station.m_conversion.First(c => c?.m_from && c.m_to);
        station.m_canGiveBonusYield = false;
        Check(ProductionExecution.Available(station, true), "Cooking collection fixture does not have the supported patch contract");
        Check(player.GetInventory().AddItem(conversion.m_from.gameObject, 2), "Could not seed cooking collection backpack stock");
        string inputName = conversion.m_from.m_itemData.m_shared.m_name;
        var originalStock = player.GetInventory().GetAllItems().ToArray();
        var state = instance.GetComponent<ZNetView>().GetZDO();
        var owner = peers[0];
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint authoritativeRevision = state.DataRevision;
        var authoritativePayload = Payload(state);
        var authoritativeDigest = PayloadDigest.Of(state);
        // The true owner's station is empty. Only this newer non-owner replica
        // contains a collectable completed result, which must never become a drop.
        state.Set("slot0", conversion.m_to.name);
        state.Set("slot0", conversion.m_cookTime);
        state.Set("slotstatus0", 1);
        uint dirtyRevision = state.DataRevision;
        var dirtyPayload = Payload(state).GetArray();
        Check(dirtyRevision > authoritativeRevision && ProductionPlanner.HaveDone(station),
            "Cooking fixture did not contain a divergent completed slot");
        bool? acquired = null;
        var request = CaptureRequest(peers, owner, player, station, () =>
            ChestAuthority.Acquire(player, Array.Empty<Container>(), granted => acquired = granted, station));
        SendGrant(owner, request, generation, authoritativeRevision, authoritativeDigest);
        SendState(owner, state, generation, authoritativeRevision, authoritativePayload);
        Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, "completed-food owner-only ZDOData delivery");
        ChestAuthority.Tick();
        Check(acquired == false && state.DataRevision == dirtyRevision && ChestAuthority.RequiresProof(station),
            "Divergent cooking payload did not enter quarantine");
        var dropsBefore = new HashSet<ItemDrop>((List<ItemDrop>)ItemDrops.GetValue(null));
        try
        {
            UpdateCooking.Invoke(station, null);
            bool collected = (bool)CookingInteract.Invoke(station, new object[] { player });
            RemoveDoneFood.Invoke(station, new object[] { ZNet.GetUID(), player.transform.position, 1 });
            ReceiveFood.Invoke(station, new object[] { ZNet.GetUID(), conversion.m_from.name, false });
            var dropsAfter = (List<ItemDrop>)ItemDrops.GetValue(null);
            Check(!collected && state.IsOwner() && !station.GetComponent<ZNetView>().IsOwner() &&
                  ChestAuthority.RequiresProof(station) && ProductionPlanner.HaveDone(station) &&
                  dirtyPayload.SequenceEqual(Payload(state).GetArray()) &&
                  player.GetInventory().GetAllItems().SequenceEqual(originalStock) && player.GetInventory().CountItems(inputName) == 2 &&
                  dropsBefore.Count == dropsAfter.Count && dropsAfter.All(dropsBefore.Contains),
                "Quarantined cooking tick, interaction or direct receiver changed the slot, backpack stock or world drop set");
        }
        finally
        {
            // Even if the regression returns, remove any erroneously emitted test
            // food with the other fixtures when Exercise exits.
            foreach (var drop in ((List<ItemDrop>)ItemDrops.GetValue(null)).Where(d => d && !dropsBefore.Contains(d)).ToArray())
                if (!targets.Contains(drop.gameObject)) targets.Add(drop.gameObject);
        }
        log("CFC_PRODUCTION_COOKING_COLLECTION_QUARANTINE_PASS native owner-only stale completed slot; UpdateCooking/OnInteract/direct AddItem and RemoveDoneItem denied without slot/backpack/drop mutation");
    }

    private static void AcceptMatchingHigherRevision(Endpoint[] peers, Player player, Vector3 position, List<GameObject> targets, Action<string> log)
    {
        var fixture = CreateInput(player, position, targets);
        var state = fixture.ChestState;
        var owner = peers[0];
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint authoritativeRevision = state.DataRevision;
        var authoritativePayload = Payload(state);
        var authoritativeDigest = PayloadDigest.Of(state);
        state.DataRevision += 20;
        uint higherRevision = state.DataRevision;
        // Matching ZDO bytes are insufficient if Container.Load would skip a
        // stale live Inventory. First proof must force a real reload once.
        fixture.Chest.GetInventory().GetAllItems().Single().m_stack = 9;
        LastRevision.SetValue(fixture.Chest, state.DataRevision);
        Check(fixture.Stock == 9 && PayloadDigest.Of(state).Equals(authoritativeDigest), "Could not isolate stale live inventory from matching ZDO payload");
        var request = CaptureRequest(peers, owner, player, fixture.Chest, () => Insert(fixture, player));
        bool observedLoad = false;
        bool inLoadCallback = false;
        bool recursiveLoad = false;
        bool queryWhileLoading = true;
        Action observeLoad = () =>
        {
            if (inLoadCallback) { recursiveLoad = true; return; }
            if (observedLoad) return;
            observedLoad = true;
            inLoadCallback = true;
            try { queryWhileLoading = ChestAuthority.CanQuery(fixture.Chest); }
            finally { inLoadCallback = false; }
        };
        fixture.Chest.GetInventory().m_onChanged += observeLoad;
        try
        {
            SendGrant(owner, request, generation, authoritativeRevision, authoritativeDigest);
            SendState(owner, state, generation, authoritativeRevision, authoritativePayload);
            Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, "matching-payload owner-only ZDOData delivery");
            Check(state.DataRevision == higherRevision, "Matching higher-revision fixture did not take the native owner-only branch");
            ChestAuthority.Tick();
        }
        finally { fixture.Chest.GetInventory().m_onChanged -= observeLoad; }
        Check(fixture.Stock == 1 && fixture.StationState.GetInt(ZDOVars.s_queued) == 1 &&
              fixture.StationState.GetString("item0") == fixture.Input.name && player.GetInventory().NrOfItems() == 0,
            "Matching higher revision was rejected or stale live Inventory was consumed instead of owner data");
        Check(observedLoad && !recursiveLoad && !queryWhileLoading && ChestAuthority.CanQuery(fixture.Chest),
            "Initial forced Load recursively entered verification or failed to restore query access afterwards");
        Insert(fixture, player);
        Check(fixture.Stock == 0 && fixture.StationState.GetInt(ZDOVars.s_queued) == 2,
            "Accepted proof rejected a normal subsequent local inventory change");
        fixture.Isolate();
        log("CFC_PRODUCTION_PAYLOAD_MATCH_PASS higher revision with identical payload accepted; stale live Inventory force-reloaded; CanQuery callback reentry denied without recursion; exact payment and subsequent local debit succeeded");
    }

    private static void AcceptStationTickBeforeGrant(Endpoint[] peers, Player player, Vector3 position, List<GameObject> targets, Action<string> log)
    {
        var fixture = CreateInput(player, position, targets);
        fixture.Chest.GetInventory().RemoveAll();
        Check(player.GetInventory().AddItem(fixture.Input.gameObject, 1), "Could not seed station arrival fixture");
        var state = fixture.StationState;
        var owner = peers[0];
        state.Set(ZDOVars.s_startTime, ZNet.instance.GetTime().Ticks - TimeSpan.TicksPerSecond);
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint deliveredRevision = state.DataRevision + 1;
        var authoritativePayload = Payload(state);
        var authoritativeDigest = PayloadDigest.Of(state);
        var request = CaptureRequest(peers, owner, player, fixture.Station, () => Insert(fixture, player));
        SendState(owner, state, generation, deliveredRevision, authoritativePayload);
        Pump(peers, () => state.IsOwner() && state.DataRevision == deliveredRevision, "station payload before grant");
        Check(PayloadDigest.Of(state).Equals(authoritativeDigest), "Native station Deserialize did not reproduce the owner payload");
        UpdateSmelter.Invoke(fixture.Station, null);
        Check(state.IsOwner() && !fixture.Station.GetComponent<ZNetView>().IsOwner() &&
              state.DataRevision == deliveredRevision && PayloadDigest.Of(state).Equals(authoritativeDigest) &&
              state.GetInt(ZDOVars.s_queued) == 0 && player.GetInventory().CountItems(fixture.Name) == 1,
            "Native station tick ran before its owner payload was approved");
        SendGrant(owner, request, generation, deliveredRevision, authoritativeDigest);
        Pump(peers, () =>
        {
            ChestAuthority.Tick();
            return state.GetInt(ZDOVars.s_queued) == 1;
        }, "approved station payload releasing its held insertion");
        Check(state.GetString("item0") == fixture.Input.name && player.GetInventory().CountItems(fixture.Name) == 0,
            "Station arrival proof did not permit exactly one later insertion");
        long previousStart = state.GetLong(ZDOVars.s_startTime);
        var beforeTick = PayloadDigest.Of(state);
        UpdateSmelter.Invoke(fixture.Station, null);
        Check(fixture.Station.GetComponent<ZNetView>().IsOwner() && !ChestAuthority.RequiresProof(fixture.Station) &&
              state.GetLong(ZDOVars.s_startTime) > previousStart && !PayloadDigest.Of(state).Equals(beforeTick) &&
              state.GetInt(ZDOVars.s_queued) == 1,
            "Normal native station update did not resume after its payload proof completed");
        fixture.Isolate();
        log("CFC_PRODUCTION_STATION_ARRIVAL_PASS native Deserialize preceded grant; owner tick held while proof pending; grant permitted one payment and resumed native UpdateSmelter");
    }

    private static void CancelledLateGrant(Endpoint[] peers, Player player, Vector3 position, List<GameObject> targets, Action<string> log)
    {
        var fixture = CreateInput(player, position, targets);
        var state = fixture.ChestState;
        var owner = peers[0];
        state.SetOwner(owner.Peer.m_uid);
        ushort generation = checked((ushort)(state.OwnerRevision + 1));
        uint revision = state.DataRevision;
        var authoritativePayload = Payload(state);
        var authoritativeDigest = PayloadDigest.Of(state);
        int firstCallbacks = 0;
        bool? firstResult = null;
        var request = CaptureRequest(peers, owner, player, fixture.Chest, () =>
            ChestAuthority.Acquire(player, new[] { fixture.Chest }, granted => { ++firstCallbacks; firstResult = granted; }));
        ChestAuthority.Cancel();
        Check(firstCallbacks == 1 && firstResult == false, "Cancelling an ownership wait did not cancel its action once");
        SendState(owner, state, generation, revision, authoritativePayload);
        Pump(peers, () => state.IsOwner() && state.OwnerRevision == generation, "cancelled attempt's late owner delivery");
        bool? retry = null;
        ChestAuthority.Acquire(player, new[] { fixture.Chest }, granted => retry = granted);
        Check(retry == false && !ChestAuthority.Ready(fixture.Chest), "Same-generation retry erased an unresolved handoff proof");
        SendGrant(owner, request, generation, revision, authoritativeDigest);
        Pump(peers, () =>
        {
            ChestAuthority.Tick();
            return ChestAuthority.Ready(fixture.Chest);
        }, "cancelled attempt's authenticated late proof");
        Check(firstCallbacks == 1 && firstResult == false && fixture.Stock == 2 &&
              fixture.StationState.GetInt(ZDOVars.s_queued) == 0 && player.GetInventory().NrOfItems() == 0,
            "Late valid proof resumed a cancelled action or mutated stock/output");
        Insert(fixture, player);
        Check(fixture.Stock == 1 && fixture.StationState.GetInt(ZDOVars.s_queued) == 1,
            "Late proof failed to release quarantine for a new explicit action");
        fixture.Isolate();
        log("CFC_PRODUCTION_LATE_GRANT_PASS cancel preserved proof across blocked local retry; authenticated late grant released quarantine without resuming action");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
