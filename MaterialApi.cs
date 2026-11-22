using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CraftFrom;

public static partial class API
{
    /// <summary>Version of the material transaction semantics, independent of station APIs.</summary>
    public static int MaterialContractVersion => 1;

    public static bool IsMaterialServiceAvailable(Player player) => MaterialOperations.Usable(player);

    /// <summary>Counts eligible units of one exact prefab without the per-request limit of 256 operations.</summary>
    public static int GetAvailableMaterialCount(Player player, string prefabName, Func<ItemDrop.ItemData, bool> inventoryFilter) =>
        MaterialOperations.CountItems(player, prefabName, inventoryFilter);

    // Trust/quarantine query, not an access grant. Integrations still enforce
    // their own actor and destination rules before reading or changing ledgers.
    public static bool IsMaterialTargetBlocked(Container target) => ChestAuthority.RequiresProof(target);

    // Valid only during the synchronous applyUnit callback. Keep item provenance
    // even when every input came from a chest rather than the player's inventory.
    public static bool GetCurrentMaterialCheated() => MaterialOperations.CurrentCheated;

    public static bool IsPlainDepositItem(ItemDrop.ItemData item) => MaterialOperations.Plain(item);

    /// <summary>
    /// Imports proof from a registered integration's authenticated owner-to-server
    /// handoff. Call only after that protocol has verified the actual socket peer,
    /// frozen the sender, validated actor/access/identity, and applied its exact
    /// payload while advancing ownership by one generation. This writes no ZDO
    /// payload or ownership: it checks the supplied evidence, reloads inventory,
    /// and releases an older CraftFrom quarantine without restarting cancelled actions.
    /// It is not a permission grant or a substitute for the caller's wire protocol.
    /// </summary>
    public static bool AcceptMaterialDestinationHandoff(string providerId, ZDO state, ZNetPeer previousOwner,
        ushort previousGeneration, byte[] authoritativePayload) =>
        ChestAuthority.AcceptDestinationHandoff(providerId, state, previousOwner, previousGeneration, authoritativePayload);

    /// <summary>
    /// Registers exact network-prefab exclusions on every participating peer.
    /// destinationAccess runs on the current owner with the authenticated player's ID;
    /// it must not depend on Player.m_localPlayer. Disposing denies deposits but keeps
    /// source exclusions until the process ends. Normal access and ward checks still apply.
    /// </summary>
    public static IDisposable RegisterContainerPolicy(string providerId, string[] excludedPrefabs,
        Func<Container, long, bool> destinationAccess) => MaterialPolicies.Register(providerId, excludedPrefabs, destinationAccess);

    /// <summary>
    /// A non-reserving preview using the same exact-prefab rules as RequestMaterialUse.
    /// Duplicate requirements are summed; backpack precedes eligible chests and lower
    /// quality precedes higher quality within each inventory. inventoryFilter applies
    /// only to the backpack. Call on Unity's main thread for the local player.
    /// </summary>
    public static int GetAvailableMaterialUnits(Player player, string[] prefabNames, int[] unitAmounts,
        int maxUnits, Func<ItemDrop.ItemData, bool> inventoryFilter) =>
        MaterialOperations.Count(player, prefabNames, unitAmounts, maxUnits, inventoryFilter);

    /// <summary>
    /// Acquires and verifies all planned sources before rechecking affordability.
    /// For each unit (up to 256), debits first, then invokes applyUnit synchronously.
    /// Invoke its receipt exactly once when the output exists. Exceptions after that
    /// receipt retain payment. Without a receipt, rollbackUnit must remove any output
    /// before CraftFrom restores that unit's sources. Earlier successful units remain paid.
    /// Callbacks must not yield, spend sources themselves or transfer their ownership.
    /// completed runs once on a subsequent Update with the committed-unit count and
    /// status; disposing cancels unstarted work and never refunds committed outputs.
    /// </summary>
    public static IDisposable RequestMaterialUse(Player player, string[] prefabNames, int[] unitAmounts,
        int maxUnits, Func<ItemDrop.ItemData, bool> inventoryFilter, Func<bool> validate,
        Action<int, Action> applyUnit, Action<int> rollbackUnit, Action<int, string> completed) =>
        MaterialOperations.Use(player, prefabNames, unitAmounts, maxUnits, inventoryFilter,
            validate, applyUnit, rollbackUnit, completed);

    /// <summary>
    /// Moves available plain materials into a registered destination within 5 metres.
    /// getMissing is read-only and reevaluated after source/destination ownership.
    /// deposit receives exact removed amounts (possibly empty, to fold existing
    /// destination stacks into its ledger) and may update only this destination's
    /// inventory/ZDO; return true to accept. False/throw restores their snapshots and
    /// sources, then reports failure. rollback repairs private caches only; it must not
    /// emit/refund items. Completion count is items, not units. Effects, external stores
    /// and asynchronous work belong after completion, with their own authority checks.
    /// This coordinates live operations, not a crash-atomic character/world save.
    /// </summary>
    public static IDisposable RequestMaterialDeposit(Player player, Container destination,
        Func<KeyValuePair<string, int>[]> getMissing, Func<ItemDrop.ItemData, bool> inventoryFilter,
        Func<bool> validate, Func<KeyValuePair<string, int>[], bool> deposit, Action rollback,
        Action<int, string> completed) =>
        MaterialOperations.Deposit(player, destination, getMissing, inventoryFilter, validate, deposit, rollback, completed);
}

internal static class MaterialPolicies
{
    private sealed class Policy : IDisposable
    {
        internal readonly string Id;
        internal readonly HashSet<string> Prefabs;
        private readonly HashSet<int> networkPrefabIds;
        internal Func<Container, long, bool> Access;
        internal bool Active = true;

        internal Policy(string id, HashSet<string> prefabs, Func<Container, long, bool> access)
        {
            Id = id;
            Prefabs = prefabs;
            networkPrefabIds = new HashSet<int>(prefabs.Select(name => name.GetStableHashCode()));
            Access = access;
        }

        internal bool Matches(ZDO state) => networkPrefabIds.Contains(state.GetPrefab());

        internal bool Matches(GameObject instance)
        {
            var state = instance.GetComponent<ZNetView>()?.GetZDO();
            return state != null ? Matches(state) : Prefabs.Contains(Utils.GetPrefabName(instance));
        }

        public void Dispose()
        {
            Active = false;
            Access = null;
            // Keep the exclusions when an integration shuts down. Its escrow must
            // not silently become an ordinary crafting source on an unload/failure.
            ChestCatalog.Invalidate();
        }
    }

    private static readonly Dictionary<string, Policy> Policies = new(StringComparer.Ordinal);

    internal static IDisposable Register(string id, string[] prefabs, Func<Container, long, bool> access)
    {
        if (string.IsNullOrWhiteSpace(id) || prefabs == null || prefabs.Length == 0 ||
            prefabs.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("A policy needs an ID and exact prefab names.");
        var names = new HashSet<string>(prefabs, StringComparer.Ordinal);
        if (Policies.TryGetValue(id, out var previous)) names.UnionWith(previous.Prefabs);
        var policy = new Policy(id, names, access);
        Policies[id] = policy;
        ChestCatalog.Invalidate();
        RecipePlanner.Reset();
        return policy;
    }

    internal static bool IsProtected(GameObject instance) => instance && Policies.Values.Any(p => p.Matches(instance));

    internal static bool SourceAllowed(Container chest) => chest && !IsProtected(chest.gameObject) && !PovRunes.Special(chest);

    internal static bool OwnsDestination(string provider, ZDO state) => provider != null && state != null &&
        Policies.TryGetValue(provider, out var policy) && policy.Active && policy.Access != null &&
        policy.Matches(state);

    internal static bool DestinationAllowed(Container chest, long playerId)
    {
        if (!chest || playerId == 0) return false;
        bool matched = false;
        foreach (var policy in Policies.Values)
        {
            if (!policy.Matches(chest.gameObject)) continue;
            matched = true;
            if (!policy.Active || policy.Access == null) return false;
            try { if (!policy.Access(chest, playerId)) return false; }
            catch (Exception error)
            {
                Plugin.Log.LogWarning($"Material destination policy {policy.Id} failed. {error.GetBaseException().Message}");
                return false;
            }
        }
        return matched;
    }
}

internal static class MaterialOperations
{
    private sealed class Operation : IDisposable
    {
        internal Player Player;
        internal ZDOID Character;
        internal Func<bool> Validate;
        internal Action<int, string> Completed;
        internal bool Done, Cancelled, Applying, Waiting;
        internal int Committed;

        internal bool Valid() => !Done && !Cancelled && Player && Player == Player.m_localPlayer &&
            !Player.IsDead() && !Player.IsTeleporting() && Player.GetZDOID() == Character && Validate();

        public void Dispose()
        {
            if (Done) return;
            Cancelled = true;
            if (Applying) return;
            if (active == this && Waiting) ChestAuthority.Cancel();
            Finish(this, "cancelled");
        }
    }

    private sealed class Plan
    {
        internal readonly List<Debit> Debits = new();
        internal readonly List<KeyValuePair<string, int>> Amounts = new();
    }

    private static Operation active;
    [ThreadStatic] internal static bool CurrentCheated;
    private static bool resetting;
    private static readonly Queue<Action> Notifications = new();

    internal static bool Usable(Player player) => !resetting && Plugin.PatchesReady && ZNet.instance &&
        player && player == Player.m_localPlayer && !player.IsDead() && !player.IsTeleporting();

    private static KeyValuePair<string, int>[] Normalize(IEnumerable<KeyValuePair<string, int>> costs)
    {
        if (costs == null) throw new ArgumentNullException(nameof(costs));
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var cost in costs)
        {
            if (string.IsNullOrWhiteSpace(cost.Key) || cost.Value < 0) throw new ArgumentException("Invalid material requirement.");
            if (cost.Value == 0) continue;
            if (!ObjectDB.instance || !ObjectDB.instance.GetItemPrefab(cost.Key))
                throw new ArgumentException("Unknown material prefab: " + cost.Key);
            result.TryGetValue(cost.Key, out int before);
            result[cost.Key] = checked(before + cost.Value);
            if (result.Count > 128) throw new ArgumentException("Too many material kinds.");
        }
        return result.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
    }

    private static KeyValuePair<string, int>[] Requirements(string[] prefabs, int[] amounts)
    {
        if (prefabs == null || amounts == null || prefabs.Length != amounts.Length)
            throw new ArgumentException("Material arrays must have equal lengths.");
        return Normalize(prefabs.Select((prefab, i) => new KeyValuePair<string, int>(prefab, amounts[i])));
    }

    internal static bool Plain(ItemDrop.ItemData item)
    {
        if (item == null || !item.m_dropPrefab || item.m_shared == null || item.m_stack <= 0 ||
            item.m_worldLevel != Game.m_worldLevel || item.m_quality != 1 || item.m_cheated || item.m_shared.m_questItem ||
            item.m_customData != null && item.m_customData.Count != 0 || item.m_shared.m_maxStackSize <= 1) return false;
        var original = item.m_dropPrefab.GetComponent<ItemDrop>()?.m_itemData;
        return original != null && item.m_variant == original.m_variant && item.m_durability == original.m_durability &&
            item.m_crafterID == original.m_crafterID && item.m_crafterName == original.m_crafterName;
    }

    private static bool Eligible(ItemDrop.ItemData item, string prefab, bool plain) =>
        item != null && item.m_dropPrefab && item.m_dropPrefab.name == prefab && item.m_stack > 0 &&
        item.m_worldLevel >= Game.m_worldLevel && (!plain || Plain(item));

    private static IEnumerable<(Inventory inventory, Container chest)> Inventories(Player player, IEnumerable<Container> chests)
        => MaterialSources.Read(player, chests.ToArray(), player.transform.position, byDistance: false);

    private static bool Allowed(Player player, Inventory inventory, Container chest, ItemDrop.ItemData item, Func<ItemDrop.ItemData, bool> filter) =>
        MaterialSources.Allows(inventory, item) && (MaterialSources.IsWorld(inventory, chest)
            ? player.IsKnownMaterial(item.m_shared.m_name) : filter == null || filter(item));

    internal static int CountItems(Player player, string prefab, Func<ItemDrop.ItemData, bool> filter)
    {
        if (!Usable(player) || string.IsNullOrEmpty(prefab)) return 0;
        using (ChestAuthority.ReadOnlyQuery())
        {
            long count = 0;
            foreach (var source in Inventories(player, Sources(player)))
                foreach (var item in source.inventory.GetAllItems())
                    if (Eligible(item, prefab, false) && Allowed(player, source.inventory, source.chest, item, filter))
                        count += item.m_stack;
            return (int)Math.Min(int.MaxValue, count);
        }
    }

    private static Plan PlanFor(Player player, KeyValuePair<string, int>[] costs, IEnumerable<Container> chests,
        Func<ItemDrop.ItemData, bool> filter, bool partial)
    {
        var result = new Plan();
        var inventories = Inventories(player, chests).ToArray();
        foreach (var cost in costs)
        {
            int remaining = cost.Value;
            foreach (var source in inventories)
            {
                var items = source.inventory.GetAllItems().Where(i => Eligible(i, cost.Key, partial))
                    .OrderBy(i => i.m_quality).ToArray();
                foreach (var item in items)
                {
                    if (!Allowed(player, source.inventory, source.chest, item, filter)) continue;
                    int take = Math.Min(remaining, item.m_stack);
                    if (take <= 0) break;
                    result.Debits.Add(new Debit(source.inventory, source.chest, item, take));
                    remaining -= take;
                }
                if (remaining == 0) break;
            }
            if (!partial && remaining > 0) return null;
            if (remaining < cost.Value) result.Amounts.Add(new KeyValuePair<string, int>(cost.Key, cost.Value - remaining));
        }
        return result;
    }

    private static Container[] Sources(Player player) => ChestCatalog.Nearby(player)
        .Where(c => c && MaterialPolicies.SourceAllowed(c)).ToArray();

    private static int Affordable(Player player, KeyValuePair<string, int>[] costs, Container[] chests,
        int max, Func<ItemDrop.ItemData, bool> filter)
    {
        if (costs.Length == 0) return 0;
        int low = 0, high = Math.Max(0, Math.Min(256, max));
        while (low < high)
        {
            int n = low + (high - low + 1) / 2;
            bool fits = costs.All(c => (long)c.Value * n <= int.MaxValue) &&
                PlanFor(player, costs.Select(c => new KeyValuePair<string, int>(c.Key, c.Value * n)).ToArray(), chests, filter, false) != null;
            if (fits) low = n; else high = n - 1;
        }
        return low;
    }

    internal static int Count(Player player, string[] prefabs, int[] amounts, int max, Func<ItemDrop.ItemData, bool> filter)
    {
        if (!Usable(player)) return 0;
        using var query = ChestAuthority.ReadOnlyQuery();
        try { return Affordable(player, Requirements(prefabs, amounts), Sources(player), max, filter); }
        catch (Exception error)
        {
            Plugin.Log.LogWarning($"Material availability query failed. {error.GetBaseException().Message}");
            return 0;
        }
    }

    private static Operation Start(Player player, Func<bool> validate, Action<int, string> completed)
    {
        var request = new Operation { Player = player, Character = player ? player.GetZDOID() : ZDOID.None,
            Validate = validate, Completed = completed };
        if (active != null || ChestAuthority.IsBusy) { Finish(request, "busy"); return request; }
        if (!Usable(player) || validate == null || completed == null) { Finish(request, "unavailable"); return request; }
        active = request;
        return request;
    }

    internal static IDisposable Use(Player player, string[] prefabs, int[] amounts, int max,
        Func<ItemDrop.ItemData, bool> filter, Func<bool> validate, Action<int, Action> apply,
        Action<int> rollback, Action<int, string> completed)
    {
        var request = Start(player, validate, completed);
        if (request.Done) return request;
        try
        {
            if (apply == null || rollback == null || !request.Valid()) { Finish(request, "stale"); return request; }
            var costs = Requirements(prefabs, amounts);
            var nearby = Sources(player);
            int count = Affordable(player, costs, nearby, max, filter);
            if (count == 0) { Finish(request, "empty"); return request; }
            var preliminary = PlanFor(player, costs.Select(c => new KeyValuePair<string, int>(c.Key, checked(c.Value * count))).ToArray(), nearby, filter, false);
            var chests = preliminary.Debits.Where(d => d.Chest).Select(d => d.Chest).Distinct().ToArray();
            request.Waiting = true;
            ChestAuthority.Acquire(player, chests, granted =>
            {
                request.Waiting = false;
                if (request.Done) return;
                try
                {
                    if (!granted || !request.Valid() || chests.Any(c => !ChestAuthority.Ready(c)))
                    { Finish(request, request.Cancelled ? "cancelled" : "stale"); return; }
                    int available = Affordable(player, costs, chests, count, filter);
                    for (int i = 0; i < available; ++i)
                    {
                        if (!request.Valid() || chests.Any(c => !ChestAuthority.Ready(c)))
                        { Finish(request, request.Cancelled ? "cancelled" : "stale"); return; }
                        var plan = PlanFor(player, costs, chests, filter, false);
                        if (plan == null) { Finish(request, "stale"); return; }
                        var snapshots = Snapshots(plan);
                        bool committed = false, receiptOpen = false, applied = false;
                        bool previousCheated = CurrentCheated;
                        Exception failure = null;
                        request.Applying = true;
                        try
                        {
                            Pay(plan);
                            if (!request.Valid() || chests.Any(c => !ChestAuthority.Ready(c)))
                                throw new InvalidOperationException("Material operation changed during payment.");
                            receiptOpen = true;
                            applied = true;
                            CurrentCheated = plan.Debits.Any(d => d.Item.m_cheated);
                            apply(i, () =>
                            {
                                if (!receiptOpen || committed) throw new InvalidOperationException("The material receipt is no longer open.");
                                committed = true;
                                request.Committed++;
                            });
                        }
                        catch (Exception error) { failure = error; }
                        finally
                        {
                            receiptOpen = false;
                            CurrentCheated = previousCheated;
                            if (!committed)
                            {
                                try
                                {
                                    if (applied) rollback(i);
                                    RestoreSources(plan, snapshots);
                                }
                                catch (Exception error)
                                {
                                    // Do not refund if the consumer could not remove its
                                    // uncommitted output: that would create a duplicate.
                                    failure = error;
                                    Finish(request, "rollback-failed");
                                }
                            }
                            request.Applying = false;
                        }
                        if (request.Done) return;
                        if (failure != null)
                        {
                            Plugin.Log.LogWarning($"Material unit interrupted (committed={committed}). {failure.GetBaseException().Message}");
                            Finish(request, committed ? "interrupted" : request.Cancelled ? "cancelled" : "failed"); return;
                        }
                        if (!committed) { Finish(request, request.Cancelled ? "cancelled" : "failed"); return; }
                    }
                    Finish(request, request.Committed > 0 ? "committed" : "empty");
                }
                catch (Exception error) { Fail(request, error); }
            }, inventories: preliminary.Debits.Select(d => d.Inventory));
        }
        catch (Exception error) { Fail(request, error); }
        return request;
    }

    internal static IDisposable Deposit(Player player, Container destination,
        Func<KeyValuePair<string, int>[]> missing, Func<ItemDrop.ItemData, bool> filter,
        Func<bool> validate, Func<KeyValuePair<string, int>[], bool> deposit, Action rollback,
        Action<int, string> completed)
    {
        var request = Start(player, validate, completed);
        if (request.Done) return request;
        try
        {
            if (!destination || missing == null || deposit == null || rollback == null ||
                !MaterialPolicies.DestinationAllowed(destination, player.GetPlayerID()) || !request.Valid())
            { Finish(request, "unavailable"); return request; }
            var costs = Normalize(missing());
            var preliminary = PlanFor(player, costs, Sources(player).Where(c => c != destination), filter, true);
            var chests = preliminary.Debits.Where(d => d.Chest).Select(d => d.Chest).Distinct().ToArray();
            var targets = chests.Append(destination).Distinct().ToArray();
            var destinationId = destination.GetComponent<ZNetView>().GetZDO().m_uid;
            request.Waiting = true;
            ChestAuthority.Acquire(player, targets, granted =>
            {
                request.Waiting = false;
                if (request.Done) return;
                try
                {
                    if (!granted || !request.Valid() || !destination ||
                        destination.GetComponent<ZNetView>().GetZDO()?.m_uid != destinationId ||
                        targets.Any(c => !ChestAuthority.Ready(c)))
                    { Finish(request, request.Cancelled ? "cancelled" : "stale"); return; }
                    var plan = PlanFor(player, Normalize(missing()), chests, filter, true);
                    int total = plan.Amounts.Sum(a => a.Value); // Check overflow before any mutation.
                    var sourceSnapshots = Snapshots(plan);
                    var targetInventory = new InventorySnapshot(destination.GetInventory());
                    var targetData = new StationSnapshot(destination.GetComponent<ZNetView>().GetZDO());
                    bool accepted = false;
                    request.Applying = true;
                    try
                    {
                        Pay(plan);
                        if (!request.Valid() || targets.Any(c => !ChestAuthority.Ready(c)))
                            throw new InvalidOperationException("Material deposit changed during payment.");
                        bool deposited = deposit(plan.Amounts.ToArray());
                        if (!request.Valid() || targets.Any(c => !ChestAuthority.HasTransactionAuthority(c)))
                            throw new InvalidOperationException("Material deposit changed during destination update.");
                        if (deposited) ChestAuthority.Persist(destination);
                        accepted = deposited;
                        if (accepted) request.Committed = total;
                    }
                    catch (Exception error) { Plugin.Log.LogWarning($"Material deposit failed. {error.GetBaseException().Message}"); }
                    finally
                    {
                        if (!accepted)
                        {
                            try
                            {
                                if (!ChestAuthority.HasTransactionAuthority(destination))
                                    throw new InvalidOperationException("Cannot restore a destination whose ownership changed.");
                                InventorySnapshot.RestoreAll(new[] { targetInventory });
                                // Inventory notifications may also write metadata;
                                // restore the complete ledger payload after them.
                                targetData.Restore();
                                ChestAuthority.Persist(destination);
                                // Private-cache repair must not prevent a refund once
                                // the authoritative destination has been restored.
                                try { rollback(); }
                                finally { RestoreSources(plan, sourceSnapshots); }
                            }
                            catch (Exception error)
                            {
                                Plugin.Log.LogError($"Material deposit rollback failed. {error}");
                                Finish(request, "rollback-failed");
                            }
                        }
                        request.Applying = false;
                    }
                    if (!request.Done) Finish(request, accepted ? (total > 0 ? "committed" : "empty") : request.Cancelled ? "cancelled" : "failed");
                }
                catch (Exception error) { Fail(request, error); }
            }, inventories: preliminary.Debits.Select(d => d.Inventory));
        }
        catch (Exception error) { Fail(request, error); }
        return request;
    }

    private static InventorySnapshot[] Snapshots(Plan plan) =>
        MaterialSources.Snapshots(plan.Debits.Select(d => d.Inventory), Player.m_localPlayer);

    private static void RestoreSources(Plan plan, InventorySnapshot[] snapshots)
    {
        var chests = plan.Debits.Where(d => d.Chest).Select(d => d.Chest).Distinct().ToArray();
        if (chests.Any(c => !ChestAuthority.HasTransactionAuthority(c)))
            throw new InvalidOperationException("Cannot restore a material source whose ownership changed.");
        InventorySnapshot.RestoreAll(snapshots);
        foreach (var chest in chests) ChestAuthority.Persist(chest);
    }

    private static void Pay(Plan plan)
    {
        foreach (var debit in plan.Debits)
        {
            if (!MaterialSources.Ready(debit.Inventory, debit.Chest)) throw new InvalidOperationException("Material source lost authority.");
            int remaining = debit.Item.m_stack - debit.Amount;
            if (debit.Amount <= 0 || !debit.Inventory.ContainsItem(debit.Item) || debit.Item.m_stack < debit.Amount ||
                !MaterialSources.Remove(debit.Inventory, debit.Item, debit.Amount)) throw new InvalidOperationException("Material stack changed.");
            if (remaining == 0 ? debit.Inventory.ContainsItem(debit.Item) :
                !debit.Inventory.ContainsItem(debit.Item) || debit.Item.m_stack != remaining)
                throw new InvalidOperationException("Material removal did not preserve the expected stack delta.");
            // Persist before any Ready/Load call. Another change observer can
            // advance ZDO metadata while omitting Container.Save; loading then
            // would resurrect the old serialized stack before it is paid.
            if (debit.Chest) ChestAuthority.Persist(debit.Chest);
        }
    }

    private static void Fail(Operation request, Exception error)
    {
        Plugin.Log.LogWarning($"Material request failed. {error.GetBaseException().Message}");
        Finish(request, request.Committed > 0 ? "interrupted" : "failed");
    }

    private static void Finish(Operation request, string status)
    {
        if (request.Done) return;
        request.Done = true;
        if (active == request) active = null;
        var callback = request.Completed;
        int count = request.Committed;
        request.Completed = null;
        request.Validate = null;
        request.Player = null;
        if (callback != null) Notifications.Enqueue(() => callback(count, status));
        ChestCatalog.Invalidate();
    }

    internal static void Update()
    {
        int count = Math.Min(Notifications.Count, 64);
        for (int i = 0; i < count; ++i)
        {
            try { Notifications.Dequeue()(); }
            catch (Exception error) { Plugin.Log.LogError($"Material completion callback failed. {error}"); }
        }
    }

    internal static void Reset()
    {
        resetting = true;
        try { active?.Dispose(); Update(); }
        finally { resetting = false; }
    }
}
