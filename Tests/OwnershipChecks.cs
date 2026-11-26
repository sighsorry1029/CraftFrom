using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// Run in the isolated Unity test plugin. ZDOs and ZPackages are real, but socket
// delivery and the remote peer's replication order are controlled by the test.
internal static class OwnershipChecks
{
    private const long PreviousOwner = 21341981;
    private const long Requester = 21341982;

    internal static void Run()
    {
        var replica = new ZDO { m_uid = new ZDOID(PreviousOwner, 19), OwnerRevision = 23, DataRevision = 701 };
        replica.Init();
        try
        {
            replica.Set(ZDOVars.s_items, new byte[] { 1, 2, 3 });
            replica.DataRevision = 701;
            SetObservedOwner(replica, PreviousOwner, local: true);
            var request = new ChestAuthority.Transfer
            {
                Nonce = 19, Chest = replica.m_uid, Character = new ZDOID(Requester, 7), Generation = 23, Expiry = 100
            };
            var claim = new ChestAuthority.Claim { Owner = PreviousOwner, Generation = 23, Remote = true };
            var attempt = new ChestAuthority.Attempt { Nonce = request.Nonce, Character = request.Character };
            attempt.Claims.Add(replica.m_uid, claim);
            Check(!request.CurrentRequest(replica, 100) && !request.CurrentRequest(replica, 10),
                "Expired or implausibly future ownership request passed");
            Check(request.CurrentRequest(replica, 99), "Current owner refused the first eligible request");

            // First requester won. A second request arriving before its own client
            // heard the answer must fail even if it uses the same previous generation.
            SetObservedOwner(replica, Requester, local: false);
            replica.OwnerRevision++;
            Check(!request.CurrentRequest(replica, 99), "Competing request reused the old authority");
            var reply = request;
            reply.Reply = true;
            reply.Granted = true;
            reply.Generation = replica.OwnerRevision;
            reply.DataRevision = replica.DataRevision;
            reply.Payload = PayloadDigest.Of(replica);
            var wire = reply.Write();
            Check(wire.Size() == 80, "Incorrect payload-bound wire size");
            wire.SetPos(0);
            Check(ChestAuthority.Transfer.TryRead(wire, out reply), "Could not read an ordinary ownership reply");
            Check(wire.GetPos() == wire.Size() && reply.Character == request.Character &&
                reply.Chest == request.Chest && reply.Reply && reply.Expiry == request.Expiry &&
                reply.Payload.Equals(PayloadDigest.Of(replica)), "Invalid packet/digest round trip");

            var late = reply;
            late.Nonce--;
            Check(attempt.AcceptReply(PreviousOwner, late) && !claim.Granted, "A late grant authorized a new attempt");
            Check(attempt.AcceptReply(Requester, reply) && !claim.Granted, "Grant from unexpected peer was accepted");
            var denied = reply;
            denied.Granted = false;
            Check(!attempt.AcceptReply(PreviousOwner, denied) && !claim.Granted, "An explicit denial was accepted");
            var stale = reply;
            stale.Generation--;
            Check(!attempt.AcceptReply(PreviousOwner, stale) && !claim.Granted, "A stale generation was accepted");
            var missingDigest = reply;
            missingDigest.Payload = default;
            Check(!attempt.AcceptReply(PreviousOwner, missingDigest) && !claim.Granted,
                "A grant without an authoritative payload digest was accepted");

            SetObservedOwner(replica, PreviousOwner, local: false);
            replica.OwnerRevision = 23;
            Check(attempt.AcceptReply(PreviousOwner, reply) && claim.Granted, "Valid grant was rejected");
            Check(claim.StateOf(replica) == ChestAuthority.Replication.Waiting, "Spent before authority arrived");
            var duplicate = reply;
            duplicate.DataRevision = 1;
            using (var otherPayload = new AccessFixture())
                duplicate.Payload = PayloadDigest.Of(otherPayload.State);
            Check(!duplicate.Payload.Equals(reply.Payload), "Duplicate-digest fixture was not distinct");
            Check(attempt.AcceptReply(PreviousOwner, duplicate) && claim.DataRevision == 701 &&
                claim.ExpectedPayload.Equals(reply.Payload), "Duplicate grant replaced the required revision or payload digest");
            SetObservedOwner(replica, Requester, local: true);
            replica.OwnerRevision = 24;
            replica.DataRevision = 700;
            Check(claim.StateOf(replica) == ChestAuthority.Replication.Waiting, "Spent stale replicated inventory");
            replica.DataRevision++;
            Check(claim.StateOf(replica) == ChestAuthority.Replication.Ready, "Complete replication was rejected");
            replica.OwnerRevision += 2;
            Check(claim.StateOf(replica) == ChestAuthority.Replication.ChangedOwner, "Reacquired owner reused an old grant");
            CheckPayloadReplication();
            CheckStationArrivalEvidence();
            CheckCanonicalPayload();
            CheckFeedWireFormat();
            CheckPrivateChest();
            CheckWardCreators();
        }
        finally { replica.Reset(); }
    }

    private static void CheckFeedWireFormat()
    {
        var request = new ChestAuthority.Transfer { DataRevision = 5, FeedOperator = Requester };
        var packet = request.Write();
        packet.SetPos(0);
        Check(packet.Size() == 88 && ChestAuthority.Transfer.TryRead(packet, out var feed) && feed.FeedOperator == Requester,
            "Machine feed request lost its operator");
        byte[] bytes = packet.GetArray();
        Array.Resize(ref bytes, 80);
        Check(!ChestAuthority.Transfer.TryRead(new ZPackage(bytes), out _), "Feed request omitted its operator");

        request.Reply = true; // Revision 5 in a reply represents stock, independent of the original role.
        packet = request.Write();
        packet.SetPos(0);
        Check(packet.Size() == 80 && ChestAuthority.Transfer.TryRead(packet, out var reply) &&
            reply.Reply && reply.DataRevision == 5 && reply.FeedOperator == 0, "Stock revision 5 was treated as a feed request");
        bytes = packet.GetArray();
        Array.Resize(ref bytes, 88);
        Check(!ChestAuthority.Transfer.TryRead(new ZPackage(bytes), out _), "Ownership reply accepted a trailing operator");
    }

    private static void CheckPayloadReplication()
    {
        using var fixture = new AccessFixture();
        var state = fixture.State;
        state.Set(ZDOVars.s_items, new byte[] { 4, 5, 6 });
        state.Set(ZDOVars.s_fuel, 2.5f);
        SetObservedOwner(state, Requester, local: true);
        state.OwnerRevision = 24;
        state.DataRevision = 701;
        var expected = PayloadDigest.Of(state);
        var claim = new ChestAuthority.Claim
        {
            Owner = PreviousOwner, Generation = 23, Remote = true, Granted = true,
            DataRevision = 701, ExpectedPayload = expected, PayloadVerified = false
        };

        state.Set(ZDOVars.s_items, new byte[] { 7, 8, 9 });
        state.DataRevision = 700;
        Check(claim.StateOf(state) == ChestAuthority.Replication.Waiting,
            "A replica older than the grant stopped waiting for its authoritative update");
        foreach (uint revision in new uint[] { 701, 702 })
        {
            state.DataRevision = revision;
            Check(claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
                "Different inventory payload passed at observed data revision " + revision);
        }
        state.Set(ZDOVars.s_items, new byte[] { 4, 5, 6 });
        state.DataRevision = 700;
        Check(claim.StateOf(state) == ChestAuthority.Replication.Waiting, "Identical payload bypassed the required data revision");
        state.DataRevision = 702;
        Check(claim.StateOf(state) == ChestAuthority.Replication.Ready,
            "Identical payload at a higher data revision was rejected");

        // Serialized inventory bytes are mutable references. Before the terminal
        // refresh, neither a repeated revision nor an earlier comparison is proof.
        claim.PayloadVerified = false;
        var bytes = state.GetByteArray(ZDOVars.s_items);
        bytes[0] = 99;
        Check(state.DataRevision == 702 && claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
            "Same-revision in-place inventory mutation reused a cached digest");
        bytes[0] = 4;
        Check(claim.StateOf(state) == ChestAuthority.Replication.Ready, "Restored same-revision payload remained incorrectly cached");
        bytes[1] = 99;
        Check(claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
            "A second pre-verification comparison trusted an earlier hash result");
        bytes[1] = 5;

        // A terminal operation changes its own data after ownership and refresh
        // have been verified. The grant remains valid only in that generation.
        Check(claim.StateOf(state) == ChestAuthority.Replication.Ready, "Final verified payload did not match");
        claim.PayloadVerified = true;
        state.Set(ZDOVars.s_items, new byte[] { 10, 11 });
        state.Set(ZDOVars.s_fuel, 3.5f);
        Check(!expected.Equals(PayloadDigest.Of(state)) && claim.StateOf(state) == ChestAuthority.Replication.Ready,
            "Verified ownership rejected legitimate local writes during one terminal operation");
        state.OwnerRevision += 2;
        Check(claim.StateOf(state) == ChestAuthority.Replication.ChangedOwner,
            "Reacquiring a chest reused payload verification from an older owner generation");
        state.OwnerRevision = 24;
        claim.PayloadVerified = false;
        claim.ExpectedPayload = default;
        Check(claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
            "An absent expected digest authorized a replicated payload");
    }

    private static void CheckStationArrivalEvidence()
    {
        using var fixture = new AccessFixture();
        var station = fixture.Root.AddComponent<Smelter>();
        var state = fixture.State;
        state.Set(ZDOVars.s_fuel, 4.5f);
        state.Set(ZDOVars.s_queued, 1);
        state.Set("item0", "CopperOre");
        SetObservedOwner(state, Requester, local: true);
        state.OwnerRevision = 24;
        state.DataRevision = 701;
        var grantedPayload = PayloadDigest.Of(state);
        var claim = new ChestAuthority.Claim
        {
            Target = station, Owner = PreviousOwner, Generation = 23, Remote = true, Granted = true,
            DataRevision = 701, ExpectedPayload = grantedPayload,
            ReceivedPayload = grantedPayload, ReceivedGeneration = 24, ReceivedRevision = 701
        };
        // The original replication packet arrived, then a legitimate station tick
        // advanced its data while the grant still travelled on a different RPC.
        state.Set(ZDOVars.s_fuel, 4.25f);
        Check(state.DataRevision > 701 && !grantedPayload.Equals(PayloadDigest.Of(state)) &&
            claim.StateOf(state) == ChestAuthority.Replication.Ready,
            "Recorded authoritative station arrival did not survive a later normal update");
        claim.ReceivedGeneration = 23;
        Check(claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
            "Station arrival evidence from an earlier owner generation was reused");
        claim.ReceivedGeneration = 24;
        claim.ReceivedRevision = 700;
        Check(claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
            "Station arrival evidence older than the grant was accepted");
        claim.ReceivedRevision = 701;
        claim.ReceivedPayload = default;
        Check(claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
            "Station arrival evidence without its matching digest was accepted");
        claim.ReceivedPayload = grantedPayload;
        claim.Target = fixture.Root.AddComponent<Container>();
        Check(claim.StateOf(state) == ChestAuthority.Replication.DifferentData,
            "Station arrival exception bypassed the current chest inventory payload");
        claim.Target = station;
        state.OwnerRevision = 26;
        Check(claim.StateOf(state) == ChestAuthority.Replication.ChangedOwner,
            "Station arrival evidence authorized a reacquired owner generation");
    }

    private static void CheckCanonicalPayload()
    {
        using var first = new AccessFixture();
        using var second = new AccessFixture();
        var rotation = Quaternion.Euler(10, 20, 30);
        Action<ZDO>[] seed =
        {
            s => s.Set("digest-float-a", 1.25f), s => s.Set("digest-float-b", -2.5f),
            s => s.Set("digest-vector-a", new Vector3(1, 2, 3)), s => s.Set("digest-vector-b", Vector3.one),
            s => s.Set("digest-rotation-a", rotation), s => s.Set("digest-rotation-b", Quaternion.identity),
            s => s.Set("digest-int-a", 17), s => s.Set("digest-int-b", 29),
            s => s.Set("digest-long-a", 1234567890123L), s => s.Set("digest-long-b", -9876543210123L),
            s => s.Set("digest-string-a", "before"), s => s.Set("digest-string-b", "same UTF-8 재료"),
            s => s.Set("digest-bytes-a", new byte[] { 1, 2, 3 }), s => s.Set("digest-bytes-b", new byte[] { 4, 5 }),
            s => s.Set(ZDOVars.s_creator, Requester), s => s.Set(ZDOVars.s_fuel, 3.25f),
            s => s.Set(ZDOVars.s_queued, 2), s => s.Set("item0", "CopperOre"),
            s => s.Set("slot0", "RawMeat"), s => s.Set("slot0", 5.5f),
            s => s.Set("slotstatus0", 1), s => s.Set(ZDOVars.s_cheatedQueued, true), s => s.Set(ZDOVars.s_playerID, Requester)
        };
        foreach (var write in seed) write(first.State);
        for (int i = seed.Length - 1; i >= 0; --i) seed[i](second.State);
        first.State.DataRevision = 33;
        second.State.DataRevision = 911;
        first.State.OwnerRevision = 5;
        second.State.OwnerRevision = 18;
        SetObservedOwner(first.State, PreviousOwner, local: true);
        SetObservedOwner(second.State, Requester, local: false);
        var baseline = PayloadDigest.Of(first.State);
        Check(!baseline.Equals(default(PayloadDigest)) && baseline.Equals(PayloadDigest.Of(second.State)),
            "Equivalent typed payloads depended on insertion order, ZDO identity, owner or revisions");

        void Mutation(string name, Action<ZDO> change, Action<ZDO> restore)
        {
            change(first.State);
            Check(!baseline.Equals(PayloadDigest.Of(first.State)), "Payload digest omitted " + name);
            restore(first.State);
            Check(baseline.Equals(PayloadDigest.Of(first.State)), "Payload digest did not recover after restoring " + name);
        }

        Mutation("float data", s => s.Set("digest-float-a", 8.25f), s => s.Set("digest-float-a", 1.25f));
        Mutation("vector data", s => s.Set("digest-vector-a", Vector3.zero), s => s.Set("digest-vector-a", new Vector3(1, 2, 3)));
        Mutation("quaternion data", s => s.Set("digest-rotation-a", Quaternion.identity), s => s.Set("digest-rotation-a", rotation));
        Mutation("integer data", s => s.Set("digest-int-a", 18), s => s.Set("digest-int-a", 17));
        Mutation("long data", s => s.Set("digest-long-a", 1234567890124L), s => s.Set("digest-long-a", 1234567890123L));
        Mutation("string data", s => s.Set("digest-string-a", "after"), s => s.Set("digest-string-a", "before"));
        Mutation("in-place byte-array data", s => s.GetByteArray("digest-bytes-a")[0] = 99, s => s.GetByteArray("digest-bytes-a")[0] = 1);
        Mutation("chest creator", s => s.Set(ZDOVars.s_creator, PreviousOwner), s => s.Set(ZDOVars.s_creator, Requester));
        Mutation("station fuel", s => s.Set(ZDOVars.s_fuel, 4.25f), s => s.Set(ZDOVars.s_fuel, 3.25f));
        Mutation("station queue length", s => s.Set(ZDOVars.s_queued, 3), s => s.Set(ZDOVars.s_queued, 2));
        Mutation("station queued ingredient", s => s.Set("item0", "TinOre"), s => s.Set("item0", "CopperOre"));
        Mutation("cooking slot item", s => s.Set("slot0", "CookedMeat"), s => s.Set("slot0", "RawMeat"));
        Mutation("cooking slot progress", s => s.Set("slot0", 6.5f), s => s.Set("slot0", 5.5f));
        Mutation("cooking slot status", s => s.Set("slotstatus0", 2), s => s.Set("slotstatus0", 1));
        Mutation("cooking cheated metadata", s => s.Set(ZDOVars.s_cheatedQueued, false), s => s.Set(ZDOVars.s_cheatedQueued, true));
        Mutation("cooking creator metadata", s => s.Set(ZDOVars.s_playerID, PreviousOwner), s => s.Set(ZDOVars.s_playerID, Requester));
        Mutation("new metadata keys", s => s.Set("digest-new-key", "added"),
            s => ZDOExtraData.RemoveString(s.m_uid, "digest-new-key".GetStableHashCode()));
    }

    private static void SetObservedOwner(ZDO state, long uid, bool local)
    {
        ZDOExtraData.SetOwner(state.m_uid, ZDOID.AddUser(uid));
        AccessTools.DeclaredProperty(typeof(ZDO), "Owned").SetValue(state, true);
        AccessTools.DeclaredProperty(typeof(ZDO), "Owner").SetValue(state, local);
    }

    private static void CheckPrivateChest()
    {
        using var fixture = new AccessFixture();
        var piece = fixture.Piece;
        var chest = fixture.Root.AddComponent<Container>();
        AccessTools.DeclaredField(typeof(Container), "m_piece").SetValue(chest, piece);
        AccessTools.DeclaredField(typeof(Container), "m_nview").SetValue(chest, fixture.View);
        var state = fixture.State;
        bool Allows(long player) => ChestCatalog.CheckPrivacy(chest, state, player);
        fixture.CachedCreator = Requester;
        chest.m_privacy = Container.PrivacySetting.Public;
        Check(!Allows(Requester), "A stale nonzero cache admitted a creatorless public chest");
        fixture.CachedCreator = 0;
        state.Set(ZDOVars.s_creator, Requester);
        Check(Allows(Requester) && Allows(PreviousOwner), "A stale zero cache rejected a placed public chest");
        chest.m_privacy = Container.PrivacySetting.Private;
        Check(Allows(Requester) && !Allows(PreviousOwner), "Private chest did not use the current creator");
        fixture.CachedCreator = Requester;
        state.Set(ZDOVars.s_creator, PreviousOwner);
        Check(!Allows(Requester) && Allows(PreviousOwner), "Changed private creator retained old permissions");
        state.Set(ZDOVars.s_creator, 0L);
        Check(!Allows(Requester) && !Allows(PreviousOwner), "Creatorless private chest was admitted");
        state.Set(ZDOVars.s_creator, Requester);
        chest.m_privacy = Container.PrivacySetting.Group;
        Check(!Allows(Requester), "Vanilla group privacy was broadened");
        chest.m_privacy = Container.PrivacySetting.Private;
        fixture.CachedCreator = 0;
        Check(Allows(Requester) && piece.GetCreator() == 0, "CFC changed the game's creator cache outside the permission query");

        var patcher = new Harmony("sighsorry.CraftFrom.Tests.PermissionPatch");
        var method = AccessTools.DeclaredMethod(typeof(Container), "CheckAccess");
        try
        {
            patcher.Patch(method, postfix: new HarmonyMethod(typeof(OwnershipChecks), nameof(DenyAccess)));
            Check(!Allows(Requester), "CFC bypassed another mod's Container.CheckAccess veto");
            patcher.UnpatchSelf();
            patcher.Patch(method, postfix: new HarmonyMethod(typeof(OwnershipChecks), nameof(ThrowDuringAccess)));
            bool threw = false;
            try { Allows(Requester); }
            catch (InvalidOperationException error) when (error.Message == "CFC access fixture") { threw = true; }
            Check(threw && piece.GetCreator() == 0, "Creator scope leaked after an access callback failed");
        }
        finally { patcher.UnpatchSelf(); }
        Check(Allows(Requester), "Removing the fixture veto did not restore access");
    }

    private static void DenyAccess(ref bool __result) => __result = false;
    private static void ThrowDuringAccess() => throw new InvalidOperationException("CFC access fixture");

    private static void CheckWardCreators()
    {
        using var wardFixture = new AccessFixture();
        var ward = wardFixture.Root.AddComponent<PrivateArea>();
        AccessTools.DeclaredField(typeof(PrivateArea), "m_nview").SetValue(ward, wardFixture.View);
        AccessTools.DeclaredField(typeof(PrivateArea), "m_piece").SetValue(ward, wardFixture.Piece);
        var areas = (List<PrivateArea>)AccessTools.DeclaredField(typeof(PrivateArea), "m_allAreas").GetValue(null);
        var position = new Vector3(123456f, 0f, 123456f);
        wardFixture.Root.transform.position = position;
        wardFixture.State.Set(ZDOVars.s_enabled, true);
        wardFixture.CachedCreator = Requester;

        using var playerFixture = new AccessFixture();
        var player = playerFixture.Root.AddComponent<Player>();
        AccessTools.DeclaredField(typeof(Character), "m_nview").SetValue(player, playerFixture.View);
        playerFixture.State.Set(ZDOVars.s_playerID, Requester);
        var game = playerFixture.Root.AddComponent<Game>();
        var profile = new PlayerProfile(null, FileHelpers.FileSource.Local);
        AccessTools.DeclaredField(typeof(PlayerProfile), "m_playerID").SetValue(profile, Requester);
        AccessTools.DeclaredField(typeof(Game), "m_playerProfile").SetValue(game, profile);
        var previousGame = Game.instance;
        var previousPlayer = Player.m_localPlayer;
        areas.Add(ward);
        try
        {
            AccessTools.DeclaredProperty(typeof(Game), "instance").SetValue(null, game);
            bool Agrees(bool expected)
            {
                Player.m_localPlayer = null;
                bool remote = ChestCatalog.HasWardAccess(position, Requester);
                Player.m_localPlayer = player;
                return remote == expected && ChestCatalog.HasWardAccess(position, Requester) == expected;
            }
            Check(Agrees(false), "Creatorless ward used its stale creator cache");
            wardFixture.State.Set(ZDOVars.s_creator, PreviousOwner);
            Check(Agrees(false), "Changed ward creator retained old permissions");
            wardFixture.CachedCreator = 0;
            wardFixture.State.Set(ZDOVars.s_creator, Requester);
            Check(Agrees(true), "Ward with stale zero cache rejected its current creator");
            Check(wardFixture.Piece.GetCreator() == 0, "Ward query altered ordinary Piece.GetCreator behavior");
            wardFixture.State.Set(ZDOVars.s_creator, PreviousOwner);
            wardFixture.State.Set(ZDOVars.s_permitted, 1);
            wardFixture.State.Set("pu_id0", Requester);
            Check(Agrees(true), "Explicit ward permission was lost");
            wardFixture.State.Set(ZDOVars.s_permitted, 0);
            Check(Agrees(false), "Removed ward permission remained cached");
            wardFixture.State.Set(ZDOVars.s_enabled, false);
            Check(Agrees(true), "Disabled ward still blocked access");
            var patcher = new Harmony("sighsorry.CraftFrom.Tests.WardPatch");
            try
            {
                patcher.Patch(AccessTools.DeclaredMethod(typeof(PrivateArea), "CheckAccess"),
                    postfix: new HarmonyMethod(typeof(OwnershipChecks), nameof(DenyAccess)));
                Check(!ChestCatalog.HasWardAccess(position, Requester), "CFC bypassed a local ward access veto");
            }
            finally { patcher.UnpatchSelf(); }
        }
        finally
        {
            areas.Remove(ward);
            Player.m_localPlayer = previousPlayer;
            AccessTools.DeclaredProperty(typeof(Game), "instance").SetValue(null, previousGame);
        }
    }

    private sealed class AccessFixture : IDisposable
    {
        private static uint nextId = 9000;
        internal readonly GameObject Root;
        internal readonly ZNetView View;
        internal readonly Piece Piece;
        internal readonly ZDO State;
        internal long CachedCreator
        {
            set => AccessTools.DeclaredField(typeof(Piece), "m_creator").SetValue(Piece, value);
        }

        internal AccessFixture()
        {
            Root = new GameObject("CFC access fixture");
            Root.SetActive(false);
            View = Root.AddComponent<ZNetView>();
            Piece = Root.AddComponent<Piece>();
            State = new ZDO { m_uid = new ZDOID(PreviousOwner, nextId++) };
            State.Init();
            AccessTools.DeclaredField(typeof(ZNetView), "m_zdo").SetValue(View, State);
            AccessTools.DeclaredField(typeof(Piece), "m_nview").SetValue(Piece, View);
        }

        public void Dispose()
        {
            UnityEngine.Object.Destroy(Root);
            State.Reset();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
