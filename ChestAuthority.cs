using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

[HarmonyPatch]
internal static class ChestAuthority
{
    // Direct ZRpc connections let the server bind a request to the actual peer.
    // Vanilla routed-RPC sender IDs are read from the packet, not the socket.
    private const string Hello = Plugin.Id + ".Sharing7";
    private const string Capability = Plugin.Id + ".PeerSharing7";
    private const string Exchange = Plugin.Id + ".Ownership4";
    private const float Timeout = 6f;
    private const float StationRange = 5f;
    // In a request the revision field identifies the handoff role. Replies carry
    // the owner's real data revision. Earlier implementations reject role 2.
    private const uint BulkCookingRemoval = 2u;
    private const uint MachineFeed = 5u;
    private static readonly HashSet<long> Participants = new();
    private static readonly HashSet<ZNetPeer> Connections = new();
    private static readonly Func<Container, bool> LoadInventory =
        AccessTools.MethodDelegate<Func<Container, bool>>(AccessTools.DeclaredMethod(typeof(Container), "Load", Type.EmptyTypes));
    private static readonly Action<Container> SaveInventory =
        AccessTools.MethodDelegate<Action<Container>>(AccessTools.DeclaredMethod(typeof(Container), "Save", Type.EmptyTypes));
    private static readonly AccessTools.FieldRef<Container, uint> LoadedRevision =
        AccessTools.FieldRefAccess<Container, uint>("m_lastRevision");
    private static readonly AccessTools.FieldRef<Container, bool> Loading =
        AccessTools.FieldRefAccess<Container, bool>("m_loading");
    // Retain detached attempts too: a cancelled request can still transfer ownership.
    // Neither cancellation nor unloading a Container makes that replica trustworthy.
    private static readonly Dictionary<ZDOID, List<Attempt>> Unverified = new();
    private static readonly HashSet<ZDOID> Validating = new();
    [ThreadStatic] private static int receivingData;
    private static Attempt pending;
    private static Attempt executing;
    internal static bool IsBusy => pending is { Feeding: false } || executing != null;
    internal static bool HasAttempt => pending != null || executing != null;
    internal static bool HasProofFor(ZDOID id) => Unverified.ContainsKey(id);
    internal static bool IsReadOnlyQuery => readOnlyQueries > 0;

    internal enum Replication { Waiting, ChangedOwner, DifferentData, Ready }

    internal sealed class Claim
    {
        internal Component Target;
        internal long Owner;
        internal ushort Generation;
        internal bool Remote;
        internal bool Granted;
        internal uint DataRevision;
        internal PayloadDigest ExpectedPayload;
        internal bool PayloadVerified;
        internal PayloadDigest ReceivedPayload;
        internal uint ReceivedRevision;
        internal ushort ReceivedGeneration;

        internal Replication StateOf(ZDO zdo)
        {
            if (Remote && zdo.GetOwner() == Owner && zdo.OwnerRevision == Generation)
                return Replication.Waiting;
            if (!zdo.IsOwner() || zdo.OwnerRevision != Generation + (Remote ? 1 : 0))
                return Replication.ChangedOwner;
            if (Remote && (!Granted || zdo.DataRevision < DataRevision))
                return Replication.Waiting;
            if (Remote && !PayloadVerified)
            {
                // Stations may run a normal production tick after the actual ZDO
                // packet arrives but before its separate grant. Only a fingerprint
                // captured inside the native replication receiver can bridge that gap.
                bool received = IsStation(Target) && ReceivedGeneration == Generation + 1 &&
                    ReceivedRevision >= DataRevision && ExpectedPayload.Equals(ReceivedPayload);
                if (ExpectedPayload.IsEmpty || (!received && !ExpectedPayload.Equals(PayloadDigest.Of(zdo))))
                    return Replication.DifferentData;
            }
            return Replication.Ready;
        }
    }

    internal sealed class Attempt
    {
        internal Player Player;
        internal Smelter Machine;
        internal Container RepairAnvil;
        internal bool Feeding;
        internal ZDOID Character;
        internal long Nonce;
        internal float Deadline;
        internal Action<bool> Finished;
        internal readonly Dictionary<ZDOID, Claim> Claims = new();

        internal bool AcceptReply(long from, Transfer reply)
        {
            if (Nonce != reply.Nonce || Character != reply.Character ||
                !Claims.TryGetValue(reply.Chest, out var claim) || !claim.Remote ||
                claim.Owner != from || claim.Granted)
                return true; // Unrelated or duplicate; leave this attempt alone.
            if (!reply.Granted || reply.Generation != claim.Generation + 1 || reply.Payload.IsEmpty)
                return false;
            claim.Granted = true;
            claim.DataRevision = reply.DataRevision;
            claim.ExpectedPayload = reply.Payload;
            return true;
        }
    }

    internal struct Transfer
    {
        private const int BaseSize = 80;
        private const int FeedRequestSize = BaseSize + sizeof(long);
        internal bool Reply;
        internal long FeedOperator; // Authenticated by the relay for automatic feed requests only.
        internal long Nonce;
        internal ZDOID Chest;
        internal ZDOID Character;
        internal ushort Generation;
        // Request roles are ordinary stock/station (0), protected destination (1),
        // cooking collection (2), drawer (3), runic ledger (4) and machine feed (5).
        // Replies use the actual owner's DataRevision.
        internal uint DataRevision;
        internal double Expiry;
        internal bool Granted;
        internal PayloadDigest Payload;

        internal bool IsFeedRequest => !Reply && DataRevision == MachineFeed;

        internal bool CurrentRequest(ZDO zdo, double now) =>
            zdo != null && zdo.m_uid == Chest && zdo.IsOwner() &&
            zdo.OwnerRevision == Generation && Generation < ushort.MaxValue &&
            Expiry > now && Expiry <= now + Timeout + 2;

        internal ZPackage Write()
        {
            var pkg = new ZPackage();
            pkg.Write(Reply);
            pkg.Write(Nonce);
            pkg.Write(Chest);
            pkg.Write(Character);
            pkg.Write(Generation);
            pkg.Write(DataRevision);
            pkg.Write(Expiry);
            pkg.Write(Granted);
            Payload.Write(pkg);
            if (IsFeedRequest) pkg.Write(FeedOperator);
            return pkg;
        }

        internal static bool TryRead(ZPackage pkg, out Transfer transfer)
        {
            transfer = default;
            int size = pkg.Size();
            if (size != BaseSize && size != FeedRequestSize) return false;
            try
            {
                var message = new Transfer
                {
                    Reply = pkg.ReadBool(), Nonce = pkg.ReadLong(), Chest = pkg.ReadZDOID(),
                    Character = pkg.ReadZDOID(), Generation = pkg.ReadUShort(), DataRevision = pkg.ReadUInt(),
                    Expiry = pkg.ReadDouble(), Granted = pkg.ReadBool(), Payload = PayloadDigest.Read(pkg)
                };
                if (size != (message.IsFeedRequest ? FeedRequestSize : BaseSize)) return false;
                if (message.IsFeedRequest) message.FeedOperator = pkg.ReadLong();
                transfer = message;
                return true;
            }
            catch (System.IO.EndOfStreamException) { return false; }
        }
    }

    [HarmonyPatch(typeof(ZRoutedRpc), nameof(ZRoutedRpc.AddPeer)), HarmonyPostfix]
    private static void Connected(ZNetPeer peer)
    {
        if (!Connections.Add(peer))
            return;
        peer.m_rpc.Register(Hello, rpc => OnHello(peer));
        peer.m_rpc.Register<long, bool>(Capability, (rpc, uid, present) =>
        {
            if (ZNet.instance.IsServer() || peer != ZNet.instance.GetServerPeer() || uid == 0) return;
            if (present) Participants.Add(uid);
            else Participants.Remove(uid);
            ChestCatalog.Invalidate();
        });
        peer.m_rpc.Register<long, long, ZPackage>(Exchange,
            (rpc, from, to, pkg) => Receive(peer, from, to, pkg));
        if (!ZNet.instance.IsServer())
            peer.m_rpc.Invoke(Hello);
    }

    private static void OnHello(ZNetPeer peer)
    {
        if (!ZNet.instance.IsServer() || !peer.IsReady() || !Participants.Add(peer.m_uid)) return;
        peer.m_rpc.Invoke(Capability, ZNet.GetUID(), true);
        foreach (long uid in Participants)
            if (uid != peer.m_uid) peer.m_rpc.Invoke(Capability, uid, true);
        BroadcastParticipant(peer.m_uid, true);
    }

    private static void BroadcastParticipant(long uid, bool present)
    {
        foreach (long connected in Participants)
            ZNet.instance.GetPeer(connected)?.m_rpc.Invoke(Capability, uid, present);
        ChestCatalog.Invalidate();
    }

    [HarmonyPatch(typeof(ZRoutedRpc), nameof(ZRoutedRpc.RemovePeer)), HarmonyPrefix]
    private static void Disconnected(ZNetPeer peer)
    {
        Connections.Remove(peer);
        Unregister(peer);
        if (!ZNet.instance.IsServer())
        {
            Participants.Clear();
            ChestCatalog.Invalidate();
            Complete(false);
        }
        else if (Participants.Remove(peer.m_uid))
            BroadcastParticipant(peer.m_uid, false);
    }

    private static void Unregister(ZNetPeer peer)
    {
        peer.m_rpc.Unregister(Hello);
        peer.m_rpc.Unregister(Capability);
        peer.m_rpc.Unregister(Exchange);
    }

    private static bool IsStation(Component target) => ProductionPlanner.Supported(target);

    private static Component ResolveTarget(GameObject instance)
    {
        if (!instance) return null;
        var chest = instance.GetComponent<Container>();
        var drawer = DrawerStorage.Find(instance);
        var cooking = instance.GetComponent<CookingStation>();
        var smelter = instance.GetComponent<Smelter>();
        var fireplace = instance.GetComponent<Fireplace>();
        var fermenter = instance.GetComponent<Fermenter>();
        var turret = instance.GetComponent<Turret>();
        var view = instance.GetComponent<ZNetView>();
        ShieldGenerator shield = null;
        int shields = 0;
        // The native shield may live below its network root. Do not adopt a
        // nested shield with its own ZNetView or an ambiguous multi-role root.
        foreach (var candidate in instance.GetComponentsInChildren<ShieldGenerator>(true))
            if (ProductionFacilities.View(candidate) == view) { shield = candidate; ++shields; }
        // One network object must have one supported authority role.
        if ((chest ? 1 : 0) + (cooking ? 1 : 0) + (smelter ? 1 : 0) + (fireplace ? 1 : 0) +
            (fermenter ? 1 : 0) + (turret ? 1 : 0) + (drawer ? 1 : 0) + shields != 1) return null;
        if (chest) return chest;
        if (drawer) return drawer;
        return cooking ? (Component)cooking : smelter ? (Component)smelter : fireplace ? (Component)fireplace :
            fermenter ? (Component)fermenter : turret ? (Component)turret : shield;
    }

    private static ZDO State(Component target)
    {
        if (!target) return null;
        var view = DrawerStorage.IsDrawer(target) ? DrawerStorage.View(target) : target is Container chest ? ChestCatalog.View(chest) :
            IsStation(target) ? ProductionFacilities.View(target) : null;
        return view && view.IsValid() ? view.GetZDO() : null;
    }

    internal static bool CanQuery(Container chest)
    {
        var zdo = State(chest);
        if (zdo == null || !Player.m_localPlayer || !ReplicaTrusted(chest, zdo)) return false;
        float range = LimitFor(zdo.GetOwner());
        return range > 0 && (chest.transform.position - Player.m_localPlayer.transform.position).sqrMagnitude <= range * range;
    }

    internal static bool CanQuery(Component station)
    {
        if (station is Container chest) return CanQuery(chest);
        var zdo = State(station);
        var player = Player.m_localPlayer;
        return zdo != null && player &&
            CanUse(station, player.transform.position, player.GetPlayerID(), zdo.GetOwner());
    }

    private static bool CanUse(Component target, Vector3 position, long playerId, long source, Container repairAnvil = null)
    {
        if (!target || !ReplicaTrusted(target, State(target))) return false;
        if (target is Container chest)
        {
            if (PovRunes.Special(chest))
            {
                // An already owned anvil may be the repair destination even when its ledger cannot fund the repair.
                float range = LimitFor(source);
                if (range == 0 && chest == repairAnvil && source == ZNet.GetUID() && PovRunes.IsAnvil(chest))
                    range = StationRange;
                return PovRunes.Access(chest, position, playerId, range);
            }
            if (MaterialPolicies.IsProtected(chest.gameObject))
                return Participates(source) && ChestCatalog.CanUse(chest, position, playerId, StationRange) &&
                    MaterialPolicies.DestinationAllowed(chest, playerId);
            return ChestCatalog.CanUse(chest, position, playerId, LimitFor(source));
        }
        if (DrawerStorage.IsDrawer(target)) return DrawerStorage.CanUse(target, position, playerId, LimitFor(source));
        return IsStation(target) && Participates(source) &&
            (target.transform.position - position).sqrMagnitude <= StationRange * StationRange &&
            ProductionAccess.CanUse(target, position, playerId);
    }

    private static bool Participates(long uid) => uid != 0 && ZNet.instance &&
        (uid == ZNet.GetUID() || Participants.Contains(uid));

    private static float LimitFor(long source) => Participates(source) ? ChestCatalog.Range : 0f;

    internal static void Acquire(Player player, IReadOnlyList<Container> chests, Action<bool> finished, Component station = null,
        bool cookingCollection = false, IEnumerable<Inventory> inventories = null, Container repairAnvil = null)
    {
        if (pending?.Feeding == true && player && player == Player.m_localPlayer) Complete(false);
        if (pending != null || executing != null || !player || player != Player.m_localPlayer || player.IsDead())
        {
            finished(false);
            return;
        }
        var attempt = new Attempt
        {
            Player = player, RepairAnvil = repairAnvil, Character = player.GetZDOID(), Nonce = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0),
            Deadline = Time.realtimeSinceStartup + Timeout, Finished = finished
        };
        foreach (var chest in chests)
        {
            if (!AddClaim(attempt, chest))
            {
                finished(false);
                return;
            }
        }
        if (inventories != null)
            foreach (var target in MaterialSources.Targets(inventories))
                if (!AddClaim(attempt, target)) { finished(false); return; }
        if (!ReferenceEquals(station, null) && (!IsStation(station) || !AddClaim(attempt, station)))
        {
            finished(false);
            return;
        }
        Dispatch(attempt, cookingCollection);
    }

    internal static void AcquireFeed(Smelter station, Container chest, Action<bool> finished)
    {
        if (HasAttempt || !station || !chest) { finished(false); return; }
        var zdo = State(station);
        if (zdo == null || !zdo.IsOwner()) { finished(false); return; }
        var attempt = new Attempt { Feeding = true, Machine = station, Character = zdo.m_uid,
            Nonce = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(),0), Deadline = Time.realtimeSinceStartup + Timeout, Finished = finished };
        if (!AddClaim(attempt,station) || !AddClaim(attempt,chest)) { finished(false); return; }
        Dispatch(attempt, false);
    }

    private static void Dispatch(Attempt attempt, bool cookingCollection)
    {
        pending = attempt;
        foreach (var pair in attempt.Claims)
        {
            if (!pair.Value.Remote) continue;
            if (!Unverified.TryGetValue(pair.Key, out var proofs))
            {
                Unverified.Add(pair.Key, proofs = new List<Attempt>());
                if (pair.Value.Target is Container) ChestCatalog.Invalidate();
            }
            proofs.Add(attempt);
        }
        double expiry = ZNet.instance.GetTimeSeconds() + Timeout;
        foreach (var pair in attempt.Claims)
        {
            if (pending != attempt) return;
            var claim = pair.Value;
            if (claim.Remote)
                Send(ZNet.GetUID(), claim.Owner, new Transfer
                {
                    Nonce = attempt.Nonce, Character = attempt.Character, Chest = pair.Key,
                    Generation = claim.Generation, Expiry = expiry,
                    FeedOperator = attempt.Feeding && Player.m_localPlayer ? Player.m_localPlayer.GetPlayerID() : 0L,
                    DataRevision = attempt.Feeding ? MachineFeed : claim.Target is Container rune && PovRunes.Special(rune) ? 4u : DrawerStorage.IsDrawer(claim.Target) ? 3u :
                        cookingCollection && claim.Target is CookingStation ? BulkCookingRemoval :
                        claim.Target is Container && MaterialPolicies.IsProtected(claim.Target.gameObject) ? 1u : 0u
                });
        }
        Tick();
    }

    private static bool Allowed(Attempt attempt, Component target, long owner)
    {
        if (!attempt.Feeding)
            return CanUse(target, attempt.Player.transform.position, attempt.Player.GetPlayerID(), owner, attempt.RepairAnvil);
        if (owner != ZNet.GetUID() && target is Container chest)
        {
            var user = Player.m_localPlayer;
            if (user ? !MayReceiveFeedChest(ZNet.GetUID(), user.GetPlayerID(), chest) : !ZNet.instance.IsServer())
                return false;
        }
        return PovStations.FeedAccess(attempt.Machine, target, ZNet.GetUID(), LimitFor(owner)) && ReplicaTrusted(target, State(target));
    }

    private static bool AddClaim(Attempt attempt, Component target)
    {
        var zdo = State(target);
        if (zdo == null || !Allowed(attempt,target,zdo.GetOwner()) ||
            (!zdo.IsOwner() && zdo.OwnerRevision == ushort.MaxValue))
            return false;
        if (attempt.Claims.TryGetValue(zdo.m_uid, out var existing))
            return ReferenceEquals(existing.Target, target);
        attempt.Claims.Add(zdo.m_uid, new Claim
        {
            Target = target, Owner = zdo.GetOwner(), Generation = zdo.OwnerRevision, Remote = !zdo.IsOwner()
        });
        return true;
    }

    private static void Send(long from, long to, Transfer transfer)
    {
        if (to == ZNet.GetUID())
        {
            Handle(from, transfer);
            return;
        }
        var peer = ZNet.instance.IsServer() ? ZNet.instance.GetPeer(to) : ZNet.instance.GetServerPeer();
        if (peer != null && peer.IsReady() && Participants.Contains(peer.m_uid))
            peer.m_rpc.Invoke(Exchange, from, to, transfer.Write());
    }

    private static void Receive(ZNetPeer peer, long from, long to, ZPackage pkg)
    {
        // The v4 contract additionally requires registered destination policies.
        // Only peers participating in the current sharing protocol can exchange ownership.
        if (!peer.IsReady() || !Participants.Contains(peer.m_uid) || !Transfer.TryRead(pkg, out var transfer))
            return;
        if (ZNet.instance.IsServer())
        {
            if (from != peer.m_uid || to == from) return;
            if (!transfer.Reply)
            {
                bool feeding = transfer.IsFeedRequest;
                if (!feeding && transfer.Character != peer.m_characterID) return;
                if (feeding)
                {
                    var operatorState = Requester(from, peer.m_characterID);
                    transfer.FeedOperator = peer.m_playerID != 0 && operatorState?.GetLong(ZDOVars.s_playerID) == peer.m_playerID
                        ? peer.m_playerID : 0;
                }
                var actor = feeding ? ZDOMan.instance.GetZDO(transfer.Character) : Requester(from, transfer.Character);
                var target = ZDOMan.instance.GetZDO(transfer.Chest);
                var prefab = target != null && ZNetScene.instance ? ZNetScene.instance.GetPrefab(target.GetPrefab()) : null;
                var component = ResolveTarget(prefab);
                bool protectedDestination = component is Container && MaterialPolicies.IsProtected(prefab);
                bool roleMatches = ValidRequestRole(transfer.DataRevision, component, protectedDestination);
                float range = DrawerStorage.IsDrawer(component) ? LimitFor(to) :
                    component is Container ? (protectedDestination ? StationRange : LimitFor(to)) :
                    IsStation(component) ? StationRange : 0;
                if (feeding && (transfer.FeedOperator == 0 || !PovStations.NetworkFeed(actor,from,target)) || !roleMatches || actor == null || target == null || !(range > 0 && (target.GetPosition() - actor.GetPosition()).sqrMagnitude <= range * range))
                {
                    // The authenticated server may deny before forwarding to the owner.
                    transfer.Reply = true;
                    transfer.Granted = false;
                    Send(to, from, transfer);
                    return;
                }
            }
            Send(from, to, transfer);
        }
        else if (peer == ZNet.instance.GetServerPeer() && to == ZNet.GetUID())
            Handle(from, transfer);
    }

    // Ownership grants control over the entire inventory. The requesting client
    // must also be allowed to open it, even when a different player built the smelter.
    private static bool MayReceiveFeedChest(long peer, long playerId, Container chest)
    {
        if (playerId == 0)
            return !ZNet.instance.IsServer() && ZNet.instance.GetServerPeer()?.m_uid == peer;
        return ChestCatalog.CheckPrivacy(chest, State(chest), playerId) &&
            ChestCatalog.HasWardAccess(chest.transform.position, playerId, chest, chest.m_checkGuardStone);
    }

    private static ZDO Requester(long uid, ZDOID id)
    {
        var actor = ZDOMan.instance.GetZDO(id);
        // A dedicated server often has the character ZDO without a loaded avatar.
        return actor != null && actor.GetOwner() == uid && Game.instance && Game.instance.m_playerPrefab &&
            actor.GetPrefab() == Game.instance.m_playerPrefab.name.GetStableHashCode() &&
            actor.GetLong(ZDOVars.s_playerID) != 0 && !actor.GetBool(ZDOVars.s_dead) ? actor : null;
    }

    private static void Handle(long from, Transfer transfer)
    {
        if (transfer.Reply)
        {
            if (Unverified.TryGetValue(transfer.Chest, out var proofs))
                foreach (var attempt in proofs)
                {
                    if (attempt.Nonce != transfer.Nonce || attempt.Character != transfer.Character) continue;
                    if (!attempt.AcceptReply(from, transfer) && pending == attempt) Complete(false);
                    // A late reply may establish trust, but never restart a cancelled action.
                    ChestCatalog.Invalidate();
                    break;
                }
            return;
        }

        var scene = ZNetScene.instance;
        var characterObject = scene ? scene.FindInstance(transfer.Character) : null;
        var character = characterObject ? characterObject.GetComponent<Player>() : null;
        var targetObject = scene ? scene.FindInstance(transfer.Chest) : null;
        var target = ResolveTarget(targetObject);
        var zdo = State(target);
        bool feeding = transfer.IsFeedRequest;
        var characterState = feeding ? ZDOMan.instance.GetZDO(transfer.Character) : Requester(from, transfer.Character);
        bool roleMatches = ValidRequestRole(transfer.DataRevision, target,
            target is Container && MaterialPolicies.IsProtected(target.gameObject));
        transfer.Granted = roleMatches && transfer.CurrentRequest(zdo, ZNet.instance.GetTimeSeconds()) && characterState != null &&
            (feeding ? target is Container feedChest && MayReceiveFeedChest(from, transfer.FeedOperator, feedChest) &&
                PovStations.FeedAccess(characterObject ? characterObject.GetComponent<Smelter>() : null, target, from, LimitFor(from)) && ReplicaTrusted(target,zdo) :
             CanUse(target, character ? character.transform.position : characterState.GetPosition(),
                characterState.GetLong(ZDOVars.s_playerID), from)) &&
            (transfer.DataRevision != BulkCookingRemoval ||
                ProductionExecution.Available(target, true) && CookingCollection.CanBatch((CookingStation)target, true));
        if (transfer.Granted)
        {
            // ForceSendZDO queues replication. Its arrival is verified by Tick;
            // the reply alone can never authorize spending the local replica.
            try
            {
                if (target is Container chest && !PovRunes.Special(chest))
                {
                    if (!Refresh(chest)) throw new InvalidOperationException("Owner inventory did not load.");
                    SaveInventory(chest);
                }
                transfer.Payload = PayloadDigest.Of(zdo);
                zdo.SetOwner(from);
                ZDOMan.instance.ForceSendZDO(from, zdo.m_uid);
                transfer.Generation = zdo.OwnerRevision;
                transfer.DataRevision = zdo.DataRevision;
            }
            catch (Exception error)
            {
                transfer.Granted = false;
                Plugin.Log.LogWarning($"Could not hand off resource target {transfer.Chest}. {error.GetBaseException().Message}");
            }
        }
        transfer.Reply = true;
        Send(ZNet.GetUID(), from, transfer);
    }

    internal static void Tick()
    {
        var attempt = pending;
        if (attempt == null) return;
        if (!ZNet.instance || Time.realtimeSinceStartup >= attempt.Deadline ||
            (attempt.Feeding ? !attempt.Machine || State(attempt.Machine)?.m_uid != attempt.Character :
             !attempt.Player || attempt.Player != Player.m_localPlayer || attempt.Player.IsDead() || attempt.Player.GetZDOID() != attempt.Character))
        {
            Complete(false);
            return;
        }
        bool waiting = false;
        foreach (var pair in attempt.Claims)
        {
            var claim = pair.Value;
            var zdo = State(claim.Target);
            if (zdo == null || zdo.m_uid != pair.Key || (claim.Remote && !Participants.Contains(claim.Owner)))
            {
                Complete(false);
                return;
            }
            Replication replication;
            try { replication = claim.StateOf(zdo); }
            catch (Exception error)
            {
                Plugin.Log.LogWarning($"Could not verify resource target {pair.Key}; operation cancelled. {error.GetBaseException().Message}");
                Complete(false);
                return;
            }
            if (replication == Replication.ChangedOwner || replication == Replication.DifferentData)
            {
                if (replication == Replication.DifferentData)
                    Plugin.Log.LogWarning($"Resource target {pair.Key} differs from the owner's handoff payload (local revision {zdo.DataRevision}, approved {claim.DataRevision}); operation cancelled without payment.");
                Complete(false);
                return;
            }
            if (replication == Replication.Waiting)
                waiting = true;
        }
        if (!waiting)
        {
            foreach (var claim in attempt.Claims.Values)
            {
                if (!Allowed(attempt,claim.Target,claim.Owner) ||
                    !Refresh(claim.Target))
                {
                    Complete(false);
                    return;
                }
            }
            Complete(true);
        }
    }

    internal static bool Ready(Container chest) => Ready((Component)chest);

    // Rollback must not reload debited serialized data over restored ItemData.
    // Check the exact ownership generation without invoking Inventory.Load.
    internal static bool HasTransactionAuthority(Container chest)
        => HasTransactionAuthority((Component)chest);

    internal static bool HasTransactionAuthority(Component chest)
    {
        var state = State(chest);
        return state != null && state.IsOwner() && executing != null &&
            executing.Claims.TryGetValue(state.m_uid, out var claim) && ReferenceEquals(claim.Target, chest) &&
            claim.StateOf(state) == Replication.Ready;
    }

    internal static void Persist(Container chest)
    {
        if (!HasTransactionAuthority(chest)) throw new InvalidOperationException("Material source lost authority before saving.");
        SaveInventory(chest);
        if (!HasTransactionAuthority(chest)) throw new InvalidOperationException("Material source changed authority while saving.");
        var expected = new ZPackage();
        chest.GetInventory().Save(expected);
        byte[] saved = State(chest).GetByteArray(ZDOVars.s_items);
        if (saved == null || !saved.SequenceEqual(expected.GetArray()))
            throw new InvalidOperationException("Material inventory save did not preserve the committed stacks.");
    }

    internal static bool Ready(Component target)
    {
        var zdo = State(target);
        if (zdo == null || !zdo.IsOwner())
            return false;
        long source = zdo.GetOwner();
        if (executing != null)
        {
            if (!executing.Claims.TryGetValue(zdo.m_uid, out var claim) ||
                !ReferenceEquals(claim.Target, target) || claim.StateOf(zdo) != Replication.Ready)
                return false;
            if (executing.Feeding) return Allowed(executing,target,claim.Owner) && Refresh(target);
            source = claim.Owner;
        }
        var player = Player.m_localPlayer;
        if (!player || !CanUse(target, player.transform.position, player.GetPlayerID(), source, executing?.RepairAnvil)) return false;
        return Refresh(target);
    }

    private static bool Refresh(Component target, bool force = false)
    {
        if (target is Container rune && PovRunes.Special(rune)) return PovRunes.Installed && State(rune) != null;
        if (DrawerStorage.IsDrawer(target)) return DrawerStorage.Refresh(target);
        if (!(target is Container chest)) return target && IsStation(target);
        try
        {
            // Only invalidate on the first verified handoff, before planning any
            // debits. Repeating this during payment would replace ItemData objects.
            if (force) LoadedRevision(chest) = chest.GetComponent<ZNetView>().GetZDO().DataRevision ^ 0x80000000u;
            LoadInventory(chest);
            return LoadedRevision(chest) == chest.GetComponent<ZNetView>().GetZDO().DataRevision;
        }
        catch (Exception error)
        {
            if (force)
            {
                Loading(chest) = false;
                LoadedRevision(chest) = chest.GetComponent<ZNetView>().GetZDO().DataRevision ^ 0x80000000u;
            }
            Plugin.Log.LogWarning($"Could not refresh a chest for crafting. {error.GetBaseException().Message}");
            return false;
        }
    }

    internal static bool RequiresProof(Component target)
    {
        var state = State(target);
        return state != null && state.IsOwner() && Unverified.ContainsKey(state.m_uid) && !ReplicaTrusted(target, state);
    }

    // A display may be the only consumer of a chest after a cancelled handoff.
    // Let the chest's normal inventory poll settle its proof without resuming the craft.
    [HarmonyPatch(typeof(Container), "CheckForChanges"), HarmonyPostfix]
    private static void RecoverDetachedChest(Container __instance)
    {
        if (Unverified.Count == 0 || IsReadOnlyQuery || !Player.m_localPlayer) return;
        var state = State(__instance);
        if (state == null || !state.IsOwner() || !HasProofFor(state.m_uid) ||
            pending?.Claims.ContainsKey(state.m_uid) == true || executing?.Claims.ContainsKey(state.m_uid) == true ||
            !MaterialPolicies.SourceAllowed(__instance)) return;
        var player = Player.m_localPlayer;
        if (!ChestCatalog.CanUse(__instance, player.transform.position, player.GetPlayerID(), ChestCatalog.Range)) return;
        ReplicaTrusted(__instance, state);
    }

    internal static bool AcceptDestinationHandoff(string provider, ZDO state, ZNetPeer previousOwner,
        ushort previousGeneration, byte[] payload)
    {
        if (!Plugin.PatchesReady || !ZNet.instance || !ZNet.instance.IsServer() || state == null || !state.IsOwner() ||
            !ReferenceEquals(ZDOMan.instance.GetZDO(state.m_uid), state) ||
            !MaterialPolicies.OwnsDestination(provider, state) || previousOwner == null || !previousOwner.IsReady() ||
            !ZNet.instance.GetPeers().Contains(previousOwner) || previousOwner.m_uid == ZNet.GetUID() ||
            Requester(previousOwner.m_uid, previousOwner.m_characterID) == null || previousGeneration == ushort.MaxValue ||
            state.OwnerRevision != previousGeneration + 1 || payload == null || payload.Length == 0 || payload.Length > 1024 * 1024 ||
            executing != null && executing.Claims.ContainsKey(state.m_uid)) return false;
        try
        {
            var values = new ZPackage();
            state.Serialize(values);
            if (!values.GetArray().SequenceEqual(payload)) return false;
            var id = state.m_uid;
            var proof = new Attempt();
            var importedClaim = new Claim { Owner = previousOwner.m_uid, Generation = previousGeneration,
                Remote = true, Granted = true, DataRevision = state.DataRevision, ExpectedPayload = PayloadDigest.Of(payload) };
            proof.Claims.Add(id, importedClaim);
            // A newer verified protocol can release trust, never resurrect an
            // earlier request that was waiting for different owner evidence.
            if (pending != null && pending.Claims.ContainsKey(id)) Complete(false);
            Unverified.TryGetValue(id, out var previousProofs);
            Unverified.Remove(id);
            bool trusted = false;
            try
            {
                var view = ZNetScene.instance ? ZNetScene.instance.FindInstance(state) : null;
                if (view)
                {
                    var chest = view.GetComponent<Container>();
                    importedClaim.Target = chest;
                    if (!chest || !Refresh(chest, force: true)) return false;
                }
                values.Clear();
                state.Serialize(values);
                trusted = state.IsOwner() && state.OwnerRevision == previousGeneration + 1 && values.GetArray().SequenceEqual(payload);
                return trusted;
            }
            finally
            {
                if (!trusted)
                {
                    // Keep the new valid owner attestation even if refreshing a
                    // live inventory failed. A later exact-payload reload may
                    // recover trust without reviving any old transaction.
                    var proofs = previousProofs ?? new List<Attempt>();
                    proofs.Add(proof);
                    Unverified[id] = proofs;
                }
                ChestCatalog.Invalidate();
            }
        }
        catch (Exception error)
        {
            Plugin.Log.LogWarning($"Material destination handoff proof failed. {error.GetBaseException().Message}");
            return false;
        }
    }

    [HarmonyPatch(typeof(ZNetView), nameof(ZNetView.IsOwner)), HarmonyPostfix]
    private static void HoldUnverifiedStation(ZNetView __instance, ref bool __result)
    {
        // Do not let native production (or cooperating owner-only auto-ejects)
        // process a replica that CraftFrom acquired without its authoritative values.
        // This changes no ZDO owner or revision and affects tracked stations and
        // registered escrow destinations only.
        if (!__result || Unverified.Count == 0) return;
        var state = __instance.GetZDO();
        if (state == null || !Unverified.ContainsKey(state.m_uid)) return;
        var target = ResolveTarget(__instance.gameObject);
        if ((IsStation(target) || DrawerStorage.IsDrawer(target) || target is Container chest && (MaterialPolicies.IsProtected(chest.gameObject) || PovRunes.Special(chest))) &&
            RequiresProof(target)) __result = false;
    }

    private static bool ReplicaTrusted(Component target, ZDO state)
    {
        if (state == null) return false;
        if (!state.IsOwner() || !Unverified.TryGetValue(state.m_uid, out var proofs)) return true;
        if (readOnlyQueries > 0) return false;
        // Inventory.Load invokes change callbacks. A callback querying CraftFrom must
        // not recursively reload this same inventory before validation finishes.
        if (!Validating.Add(state.m_uid)) return false;
        try
        {
            foreach (var attempt in proofs)
            {
                var claim = attempt.Claims[state.m_uid];
                // A reloaded component can validate the same network object, but the
                // pending operation still requires its original component reference.
                if (claim.StateOf(state) != Replication.Ready) continue;
                if (!claim.PayloadVerified)
                {
                    if (!Refresh(target, force: true) || claim.StateOf(state) != Replication.Ready) return false;
                    claim.PayloadVerified = true;
                }
                Unverified.Remove(state.m_uid);
                if (target is Container) ChestCatalog.Invalidate();
                return true;
            }
        }
        catch (Exception error) { Plugin.Log.LogWarning($"Resource target {state.m_uid} remains unverified. {error.GetBaseException().Message}"); }
        finally { Validating.Remove(state.m_uid); }
        return false;
    }

    [ThreadStatic] private static int readOnlyQueries;
    internal readonly struct ReadOnlyQueryScope : IDisposable
    {
        public void Dispose() => --readOnlyQueries;
    }
    internal static ReadOnlyQueryScope ReadOnlyQuery()
    {
        ++readOnlyQueries;
        return new ReadOnlyQueryScope();
    }

    [HarmonyPatch(typeof(ZDOMan), "RPC_ZDOData"), HarmonyPrefix]
    private static void BeginReplication(out bool __state)
    {
        __state = true;
        receivingData++;
    }

    [HarmonyPatch(typeof(ZDOMan), "RPC_ZDOData"), HarmonyFinalizer]
    private static Exception EndReplication(Exception __exception, bool __state)
    {
        if (__state) receivingData--;
        return __exception;
    }

    [HarmonyPatch(typeof(ZDO), nameof(ZDO.Deserialize)), HarmonyPostfix]
    private static void ReceivedValues(ZDO __instance)
    {
        if (receivingData <= 0 || !__instance.IsOwner() ||
            !Unverified.TryGetValue(__instance.m_uid, out var proofs)) return;
        PayloadDigest? payload = null;
        foreach (var attempt in proofs)
        {
            var claim = attempt.Claims[__instance.m_uid];
            if (!IsStation(claim.Target) || claim.PayloadVerified || __instance.OwnerRevision != claim.Generation + 1) continue;
            claim.ReceivedPayload = payload ??= PayloadDigest.Of(__instance);
            claim.ReceivedRevision = __instance.DataRevision;
            claim.ReceivedGeneration = __instance.OwnerRevision;
        }
    }

    private static bool ValidRequestRole(uint role, Component target, bool protectedDestination) =>
        target is Container ledger && PovRunes.Special(ledger) ? role == 4u && PovRunes.Installed && PathOfValheiman.Active :
        role == MachineFeed ? PovStations.FeedInstalled && target is Container && !protectedDestination :
        role == 3u ? DrawerStorage.IsDrawer(target) :
        role == BulkCookingRemoval ? target is CookingStation && Plugin.CollectionPatchesReady :
        role <= 1 && !DrawerStorage.IsDrawer(target) && (role == 1) == protectedDestination;

    internal static void Cancel() => Complete(false);

    private static void Complete(bool success)
    {
        var attempt = pending;
        if (attempt == null) return;
        pending = null;
        if (success) executing = attempt;
        try { attempt.Finished(success); }
        finally
        {
            executing = null;
            // Detached proof needs only its IDs and claims, not GUI closures or
            // the cancelled action's Player object for the rest of the session.
            attempt.Finished = null;
            attempt.Player = null;
            attempt.Machine = null;
            attempt.RepairAnvil = null;
        }
    }

    internal static void Reset()
    {
        foreach (var peer in Connections) Unregister(peer);
        Connections.Clear();
        Participants.Clear();
        Unverified.Clear();
        Validating.Clear();
        Complete(false);
    }
}
