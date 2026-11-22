using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

internal static class ChestCatalog
{
    private const int CellSize = 32;
    private const float RefreshSeconds = 0.2f;
    private static readonly Dictionary<Container, Entry> Entries = new();
    private static readonly Dictionary<ZNetView, Entry> ByView = new();
    private static readonly Dictionary<Vector2Int, List<Entry>> Cells = new();
    private static readonly List<Container> Current = new();
    private static readonly List<Container> Scratch = new();
    private static readonly List<(Entry Entry, bool Local)> PendingProofs = new();
    private static readonly List<Inventory> Watched = new();
    private static Inventory playerInventory;
    private static long lastPlayerId;
    private static Vector3 lastPosition;
    private static float lastRange;
    private static float refreshAt;
    private static long queryGeneration;
    private static long distanceGeneration = -1;
    private static Vector3 distanceOrigin;
    private static readonly List<DistanceEntry> Distances = new();
    private static readonly List<DistanceEntry> SortedDistances = new();
    private static readonly List<Container> DistanceOrder = new();
    [ThreadStatic] private static int creatorReadDepth;

    private static readonly Func<Container, long, bool> CheckContainerAccess = (Func<Container, long, bool>)
        AccessTools.Method(typeof(Container), "CheckAccess", new[] { typeof(long) }).CreateDelegate(typeof(Func<Container, long, bool>));
    private static readonly AccessTools.FieldRef<Piece, ZNetView> PieceView =
        AccessTools.FieldRefAccess<Piece, ZNetView>("m_nview");

    internal static long Revision { get; private set; }
    internal static long OrderingRevision { get; private set; }
    internal static float Range => Plugin.ActiveSearchRange;

    private sealed class Entry
    {
        internal readonly Container Chest;
        internal readonly ZNetView View;
        internal readonly Piece Piece;
        internal readonly ZDOID Id;
        internal readonly Vector2Int Cell;

        internal Entry(Container chest, ZNetView view, Piece piece)
        {
            Chest = chest;
            View = view;
            Piece = piece;
            Id = view.GetZDO().m_uid;
            Cell = CellOf(chest.transform.position);
        }
    }

    private readonly struct DistanceEntry
    {
        internal readonly Container Chest;
        internal readonly ZDOID Id;
        internal readonly float SquaredDistance;

        internal DistanceEntry(Container chest, ZDOID id, Vector3 origin)
        {
            Chest = chest;
            Id = id;
            SquaredDistance = (chest.transform.position - origin).sqrMagnitude;
        }
    }

    private static Vector2Int CellOf(Vector3 point) => new(Mathf.FloorToInt(point.x / CellSize), Mathf.FloorToInt(point.z / CellSize));

    internal static ZNetView View(Container chest) => chest && Entries.TryGetValue(chest, out var entry) ? entry.View : null;

    private static void ContentsChanged() => Revision++;

    internal static void Invalidate()
    {
        refreshAt = float.NegativeInfinity;
        ContentsChanged();
    }

    private static void Register(Container chest)
    {
        if (!chest || chest.m_rootObjectOverride || chest.m_wagon || chest.GetInventory() == null || Entries.ContainsKey(chest)) return;
        var view = chest.GetComponent<ZNetView>();
        var piece = chest.GetComponent<Piece>();
        if (!view || !view.IsValid() || !piece || view.GetZDO().m_uid == ZDOID.None || ByView.ContainsKey(view)) return;
        if (chest.GetComponentInParent<Ship>() || chest.GetComponentInParent<Vagon>() ||
            chest.GetComponentInParent<TombStone>() || chest.GetComponentInParent<Character>()) return;

        // A newly placed piece receives its creator after Awake. Check it when querying or committing.
        var entry = new Entry(chest, view, piece);
        Entries.Add(chest, entry);
        ByView.Add(view, entry);
        if (!Cells.TryGetValue(entry.Cell, out var bucket)) Cells.Add(entry.Cell, bucket = new List<Entry>());
        bucket.Add(entry);
        if ((chest.transform.position - lastPosition).sqrMagnitude <= lastRange * lastRange)
            refreshAt = float.NegativeInfinity;
    }

    private static void Unregister(ZNetView view)
    {
        if (!ByView.TryGetValue(view, out var entry)) return;
        ByView.Remove(view);
        Entries.Remove(entry.Chest);
        var bucket = Cells[entry.Cell];
        bucket.Remove(entry);
        if (bucket.Count == 0) Cells.Remove(entry.Cell);
        int shown = Current.IndexOf(entry.Chest);
        if (shown >= 0)
        {
            Watched[shown].m_onChanged -= ContentsChanged;
            Watched.RemoveAt(shown);
            Current.RemoveAt(shown);
            ++queryGeneration;
            Invalidate();
        }
    }

    internal static bool CanUse(Container chest, Vector3 position, long playerId, float range)
    {
        if (!chest || playerId == 0 || !(range > 0f) || !Entries.TryGetValue(chest, out var entry)) return false;
        if (!entry.Piece || !entry.View || !entry.View.IsValid() || !chest.isActiveAndEnabled) return false;
        var zdo = entry.View.GetZDO();
        var point = chest.transform.position;
        if (zdo.m_uid != entry.Id || !((point - position).sqrMagnitude <= range * range) || chest.IsInUse() || zdo.GetInt(ZDOVars.s_inUse) != 0) return false;
        if (!CheckPrivacy(chest, zdo, playerId)) return false;
        return HasWardAccess(point, playerId, chest, chest.m_checkGuardStone);
    }

    internal static bool CanUseSource(Container chest, Vector3 position, long playerId, float range) =>
        MaterialPolicies.SourceAllowed(chest) && CanUse(chest, position, playerId, range);

    internal static bool CheckPrivacy(Container chest, ZDO state, long playerId)
    {
        if (state.GetLong(ZDOVars.s_creator, 0L) == 0L) return false;
        return AccessFor(chest,playerId);
    }

    internal static bool AccessFor(Container chest, long playerId)
    {
        creatorReadDepth++;
        try { return CheckContainerAccess(chest, playerId); }
        finally { creatorReadDepth--; }
    }

    internal static bool HasWardAccess(Vector3 point, long playerId, Component target = null, bool vanilla = true)
    {
        if (playerId == 0L) return false;
        creatorReadDepth++;
        try
        {
            if (WardAccess.Check(point, playerId, target) == false) return false;
            if (WardAccess.ManagedStorage(target, point, playerId) is bool allowed)
            {
                if (!allowed) return false;
                // STUWard can replace Container.CheckAccess in a managed ward.
                // Keep the chest's own privacy even when that prefix grants access.
                if (target is Container chest && chest.m_privacy != Container.PrivacySetting.Public &&
                    (chest.m_privacy != Container.PrivacySetting.Private || CurrentCreator(chest.GetComponent<Piece>()) != playerId)) return false;
                if (!vanilla) return true;
                try
                {
                    return RemoteWards.Allow(point, playerId, excludeManaged: true) &&
                        (!Player.m_localPlayer || Player.m_localPlayer.GetPlayerID() != playerId || WardAccess.LocalContainer(point));
                }
                catch (Exception error) { WardAccess.FailManaged(error); return false; }
            }
            return !vanilla || (Player.m_localPlayer && Player.m_localPlayer.GetPlayerID() == playerId
                ? PrivateArea.CheckAccess(point, 0f, flash: false) : RemoteWards.Allow(point, playerId));
        }
        finally { creatorReadDepth--; }
    }

    private static long CurrentCreator(Piece piece)
    {
        if (!piece) return 0L;
        var view = PieceView(piece);
        return view && view.IsValid() ? view.GetZDO().GetLong(ZDOVars.s_creator, 0L) : 0L;
    }

    internal static IEnumerable<CodeInstruction> ScopedCreatorCalls(IEnumerable<CodeInstruction> instructions)
    {
        var getter = AccessTools.Method(typeof(Piece), nameof(Piece.GetCreator));
        var scoped = AccessTools.Method(typeof(ChestCatalog), nameof(ReadCreator));
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(getter)) { instruction.opcode = OpCodes.Call; instruction.operand = scoped; }
            yield return instruction;
        }
    }
    private static long ReadCreator(Piece piece) => creatorReadDepth > 0 ? CurrentCreator(piece) : piece.GetCreator();

    // Recompile the permission callers too: Mono may already have inlined the
    // tiny getter while an earlier optional plugin was initializing.
    [HarmonyPatch]
    private static class AccessCreatorCalls
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Container), "CheckAccess");
            yield return AccessTools.Method(typeof(Piece), nameof(Piece.IsCreator));
        }
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) => ScopedCreatorCalls(instructions);
    }

    [HarmonyPatch(typeof(Piece), nameof(Piece.GetCreator))]
    private static class AccessCreatorPatch
    {
        // Keep the game's cache and other mods' access patches intact. Only creator
        // reads made synchronously within a CraftFrom permission query use replicated data.
        [HarmonyPriority(Priority.First)]
        private static void Postfix(Piece __instance, ref long __result)
        {
            if (creatorReadDepth > 0) __result = CurrentCreator(__instance);
        }
    }

    private static class RemoteWards
    {
        // PrivateArea.CheckAccess reads the local player. For a request handled by another peer,
        // reproduce Container.Interact's vanilla overlap rule with the authenticated requester's ID.
        private static readonly List<PrivateArea> All = (List<PrivateArea>)AccessTools.Field(typeof(PrivateArea), "m_allAreas").GetValue(null);
        private static readonly Func<PrivateArea, bool> Enabled = (Func<PrivateArea, bool>)
            AccessTools.Method(typeof(PrivateArea), "IsEnabled", Type.EmptyTypes).CreateDelegate(typeof(Func<PrivateArea, bool>));
        private static readonly Func<PrivateArea, Vector3, float, bool> Inside = (Func<PrivateArea, Vector3, float, bool>)
            AccessTools.Method(typeof(PrivateArea), "IsInside", new[] { typeof(Vector3), typeof(float) }).CreateDelegate(typeof(Func<PrivateArea, Vector3, float, bool>));
        private static readonly Func<PrivateArea, long, bool> Permitted = (Func<PrivateArea, long, bool>)
            AccessTools.Method(typeof(PrivateArea), "IsPermitted", new[] { typeof(long) }).CreateDelegate(typeof(Func<PrivateArea, long, bool>));

        internal static bool Allow(Vector3 point, long playerId, bool excludeManaged = false)
        {
            bool insideWard = false;
            foreach (var ward in All)
            {
                if (!ward || !Enabled(ward) || !Inside(ward, point, 0f) || excludeManaged && WardAccess.ManagedArea(ward)) continue;
                insideWard = true;
                var piece = ward.GetComponent<Piece>();
                if (piece && (CurrentCreator(piece) == playerId || Permitted(ward, playerId))) return true;
            }
            return !insideWard;
        }
    }

    internal static IReadOnlyList<Container> Nearby(Player player)
    {
        var chests = FindNearby(player);
        if (!player || !(Range > 0f) || ChestAuthority.IsReadOnlyQuery || !PendingProofs.Exists(p => p.Local)) return chests;
        // Container.Load can synchronously query this catalog. Publish the safe
        // membership first, then recover outside the scan using a stable snapshot.
        bool recovered = false;
        foreach (var candidate in PendingProofs.ToArray())
        {
            var chest = candidate.Entry.Chest;
            if (candidate.Local && CanUseSource(chest, player.transform.position, player.GetPlayerID(), Range) &&
                ChestAuthority.CanQuery(chest)) recovered = true;
        }
        return recovered ? FindNearby(player) : chests;
    }

    private static IReadOnlyList<Container> FindNearby(Player player)
    {
        if (!player) return Array.Empty<Container>();
        var inventory = player.GetInventory();
        if (!ReferenceEquals(playerInventory, inventory))
        {
            if (playerInventory != null) playerInventory.m_onChanged -= ContentsChanged;
            playerInventory = inventory;
            if (inventory != null) inventory.m_onChanged += ContentsChanged;
            Invalidate();
        }
        float range = Range;
        if (lastRange != range)
        {
            lastRange = range;
            Invalidate(); // A carrier or rune ledger can be the only source that changed eligibility.
        }
        if (!(range > 0f))
        {
            if (Current.Count != 0)
            {
                UnwatchChests();
                Current.Clear();
                ++queryGeneration;
            }
            return Current;
        }
        CarriedContainers.Read(player);
        CarriedMaterialProviders.Refresh(player);
        DrawerStorage.RefreshNearby(player, collectSources: false);
        long playerId = player.GetPlayerID();
        var position = player.transform.position;
        float now = Time.unscaledTime;
        if (playerId == lastPlayerId && now < refreshAt && (position - lastPosition).sqrMagnitude < 0.0625f &&
            ProofsUnchanged()) return Current;
        lastPlayerId = playerId;
        lastPosition = position;
        refreshAt = now + RefreshSeconds;

        var min = CellOf(position - new Vector3(range, 0f, range));
        var max = CellOf(position + new Vector3(range, 0f, range));
        Scratch.Clear();
        PendingProofs.Clear();
        for (int x = min.x; x <= max.x; x++)
        for (int z = min.y; z <= max.y; z++)
        {
            if (!Cells.TryGetValue(new Vector2Int(x, z), out var bucket)) continue;
            foreach (var entry in bucket)
            {
                if (!CanUseSource(entry.Chest, position, playerId, range)) continue;
                if (ChestAuthority.HasProofFor(entry.Id))
                {
                    bool local = entry.View.GetZDO().IsOwner();
                    PendingProofs.Add((entry, local));
                    if (local) continue;
                }
                if (ChestAuthority.CanQuery(entry.Chest)) Scratch.Add(entry.Chest);
            }
        }
        Scratch.Sort(CompareIds);
        if (!SameChests())
        {
            UnwatchChests();
            Current.Clear();
            Current.AddRange(Scratch);
            foreach (var chest in Current)
            {
                var contents = chest.GetInventory();
                contents.m_onChanged += ContentsChanged;
                Watched.Add(contents);
            }
            ContentsChanged();
        }
        Scratch.Clear();
        ++queryGeneration;
        return Current;
    }

    // Ownership can arrive between two queries in one frame.
    private static bool ProofsUnchanged()
    {
        foreach (var proof in PendingProofs)
            if (!ChestAuthority.HasProofFor(proof.Entry.Id) || !proof.Entry.View ||
                proof.Entry.View.GetZDO()?.IsOwner() != proof.Local) return false;
        return true;
    }

    // Eligibility/range remains player-relative. Only consumption priority uses
    // the actual facility, or the player when crafting without a station.
    internal static IReadOnlyList<Container> Nearby(Player player, Component origin)
    {
        var candidates = Nearby(player);
        if (!player) return candidates;
        var point = origin ? origin.transform.position : player.transform.position;
        if (distanceGeneration == queryGeneration && point.Equals(distanceOrigin)) return DistanceOrder;

        // The candidate list is in stable ID order. Compare cached keys before
        // sorting: unchanged chests/facility need no re-sort at each 0.2s refresh.
        bool changed = Distances.Count != candidates.Count;
        for (int i = 0; i < candidates.Count; ++i)
        {
            var chest = candidates[i];
            var key = new DistanceEntry(chest, Entries[chest].Id, point);
            if (i == Distances.Count) Distances.Add(key);
            else
            {
                var previous = Distances[i];
                if (!ReferenceEquals(previous.Chest, chest) || previous.Id != key.Id ||
                    previous.SquaredDistance != key.SquaredDistance) changed = true;
                Distances[i] = key;
            }
        }
        if (Distances.Count > candidates.Count) Distances.RemoveRange(candidates.Count, Distances.Count - candidates.Count);
        distanceGeneration = queryGeneration;
        distanceOrigin = point;
        if (!changed) return DistanceOrder;

        SortedDistances.Clear();
        SortedDistances.AddRange(Distances);
        SortedDistances.Sort(CompareDistances);
        bool orderChanged = DistanceOrder.Count != SortedDistances.Count;
        for (int i = 0; !orderChanged && i < SortedDistances.Count; ++i)
            orderChanged = !ReferenceEquals(DistanceOrder[i], SortedDistances[i].Chest);
        if (orderChanged)
        {
            DistanceOrder.Clear();
            foreach (var entry in SortedDistances) DistanceOrder.Add(entry.Chest);
            ++OrderingRevision;
        }
        return DistanceOrder;
    }

    private static int CompareDistances(DistanceEntry a, DistanceEntry b)
    {
        int distance = a.SquaredDistance.CompareTo(b.SquaredDistance);
        if (distance != 0) return distance;
        int user = a.Id.UserID.CompareTo(b.Id.UserID);
        return user != 0 ? user : a.Id.ID.CompareTo(b.Id.ID);
    }

    private static int CompareIds(Container a, Container b)
    {
        var left = Entries[a].Id;
        var right = Entries[b].Id;
        int user = left.UserID.CompareTo(right.UserID);
        return user != 0 ? user : left.ID.CompareTo(right.ID);
    }

    private static bool SameChests()
    {
        if (Current.Count != Scratch.Count) return false;
        for (int i = 0; i < Current.Count; i++)
            if (!ReferenceEquals(Current[i], Scratch[i])) return false;
        return true;
    }

    private static void UnwatchChests()
    {
        foreach (var inventory in Watched) inventory.m_onChanged -= ContentsChanged;
        Watched.Clear();
    }

    internal static void Reset()
    {
        UnwatchChests();
        if (playerInventory != null) playerInventory.m_onChanged -= ContentsChanged;
        playerInventory = null;
        Entries.Clear();
        ByView.Clear();
        Cells.Clear();
        Current.Clear();
        Scratch.Clear();
        PendingProofs.Clear();
        Distances.Clear();
        SortedDistances.Clear();
        DistanceOrder.Clear();
        distanceGeneration = -1;
        ++queryGeneration;
        ++OrderingRevision;
        Invalidate();
    }

    [HarmonyPatch(typeof(Container), "Awake")]
    private static class AwakePatch
    {
        private static void Postfix(Container __instance) => Register(__instance);
    }

    [HarmonyPatch(typeof(ZNetView), nameof(ZNetView.ResetZDO))]
    private static class UnloadPatch
    {
        private static void Prefix(ZNetView __instance) => Unregister(__instance);
    }

    [HarmonyPatch(typeof(ZNetView), "OnDestroy")]
    private static class DestroyPatch
    {
        private static void Prefix(ZNetView __instance) => Unregister(__instance);
    }
}
