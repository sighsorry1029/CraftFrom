using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// Runs the public material API against original game inventories and real Unity
// prefab instances in the disposable server. The pending-cancellation case
// controls a peer capability and observed ZDO owner; it is not a remote login test.
internal static class MaterialApiChecks
{
    private const string IsolatedFolder = "cfc-native-1811a1283c5f4280bbf426b5f45694b2";
    private const string LedgerKey = "CFC.Tests.MaterialLedger";
    private const long UnresponsiveOwner = 71941928801L;

    internal static IEnumerator Run(Action<string> log)
    {
        if (!string.Equals(new System.IO.DirectoryInfo(Paths.GameRootPath).Name, IsolatedFolder, StringComparison.OrdinalIgnoreCase))
        {
            log("CFC_MATERIAL_SKIPPED requires the named isolated runtime");
            yield break;
        }
        float deadline = Time.realtimeSinceStartup + 120f;
        while (!WorldReady() && Time.realtimeSinceStartup < deadline) yield return new WaitForSecondsRealtime(0.5f);
        if (!WorldReady())
        {
            log("CFC_MATERIAL_FAIL world scene not ready");
            yield break;
        }
        var cases = new (string Name, Func<Fixture, IEnumerator> Test)[]
        {
            (nameof(SplitExactPrefabAndBagFilter), SplitExactPrefabAndBagFilter),
            (nameof(QueuedCraftUsesChestAndStation), QueuedCraftUsesChestAndStation),
            (nameof(RepeatedRequirementAndLastStock), RepeatedRequirementAndLastStock),
            (nameof(UnreceiptedEffectRollsBack), UnreceiptedEffectRollsBack),
            (nameof(PartialUnitsRestoreOnlyFailedUnit), PartialUnitsRestoreOnlyFailedUnit),
            (nameof(ReceiptedExceptionKeepsPayment), ReceiptedExceptionKeepsPayment),
            (nameof(InterruptedNativeDebitRestoresIdentity), InterruptedNativeDebitRestoresIdentity),
            (nameof(RollbackNotificationFailureStillPersists), RollbackNotificationFailureStillPersists),
            (nameof(MetadataOnlyChangeCannotReloadUnpaidStock), MetadataOnlyChangeCannotReloadUnpaidStock),
            (nameof(CheatedProvenanceIsScopedToApply), CheatedProvenanceIsScopedToApply),
            (nameof(PlainDepositItemClassification), PlainDepositItemClassification),
            (nameof(ReentrantRequestAndCompletionFailure), ReentrantRequestAndCompletionFailure),
            (nameof(CancelUnansweredOwnershipRequest), CancelUnansweredOwnershipRequest),
            (nameof(DepositPartialPlainMaterials), DepositPartialPlainMaterials),
            (nameof(DepositPersistsDestinationWithoutNativeSave), DepositPersistsDestinationWithoutNativeSave),
            (nameof(DepositFoldsExistingTargetWithNoSourcePayment), DepositFoldsExistingTargetWithNoSourcePayment),
            (nameof(DepositRejectAndExceptionRestoreEverything), DepositRejectAndExceptionRestoreEverything),
            (nameof(DepositRechecksMissingAndValidation), DepositRechecksMissingAndValidation),
            (nameof(DisposedDestinationPolicyKeepsSourceExcluded), DisposedDestinationPolicyKeepsSourceExcluded),
            (nameof(ReplacingPolicyKeepsEarlierPrefabsProtected), ReplacingPolicyKeepsEarlierPrefabsProtected)
        };
        int passed = 0;
        foreach (var test in cases.Concat(CompatibilityChecks.Cases()))
        {
            Fixture fixture = null;
            IEnumerator steps = null;
            Exception failure = null;
            try { fixture = new Fixture(log); fixture.Initialize(); steps = test.Test(fixture); }
            catch (Exception error) { failure = error; }
            if (failure == null)
            {
                // Flatten nested iterators so failures after a Unity frame also
                // reach the suite's explicit failure result and fixture cleanup.
                var stack = new Stack<IEnumerator>();
                stack.Push(steps);
                while (stack.Count > 0 && failure == null)
                {
                    object current = null;
                    bool moved = false;
                    try { moved = stack.Peek().MoveNext(); if (moved) current = stack.Peek().Current; }
                    catch (Exception error) { failure = error; }
                    if (failure != null) break;
                    if (!moved) { (stack.Pop() as IDisposable)?.Dispose(); continue; }
                    if (current is IEnumerator nested) { stack.Push(nested); continue; }
                    yield return current;
                }
                while (stack.Count > 0) (stack.Pop() as IDisposable)?.Dispose();
            }
            try { fixture?.Dispose(); }
            catch (Exception error) { failure ??= error; }
            if (failure != null)
            {
                log($"CFC_MATERIAL_FAIL {test.Name} after {passed}: {failure}");
                yield break;
            }
            ++passed;
            log("CFC_MATERIAL_PASS " + test.Name);
        }
        log($"CFC_MATERIAL_SUITE_PASS {passed} public API groups; original native inventories/prefabs, controlled pending owner in cancellation case");
    }

    private static bool WorldReady() => Game.instance && ZNet.instance && ZNet.instance.IsServer() &&
        ZNetScene.instance && ObjectDB.instance && ZoneSystem.instance && EnvMan.instance &&
        Game.instance.GetPlayerProfile() != null && Game.instance.m_playerPrefab &&
        ZNetScene.instance.GetPrefab("piece_chest_wood") && ZNetScene.instance.GetPrefab("piece_chest_private");

    private static IEnumerator SplitExactPrefabAndBagFilter(Fixture f)
    {
        var hand = f.Add(f.Bag, "Wood", 1);
        var protectedHand = f.Add(f.Bag, "Wood", 4, marker: "keep");
        var last = f.Add(f.Left, "Wood", 1);
        var partial = f.Add(f.Right, "Wood", 3);
        var lookalike = f.Add(f.Left, "Stone", 7, sharedName: hand.m_shared.m_name);
        Func<ItemDrop.ItemData, bool> filter = item => !item.m_customData.ContainsKey("CFC.Tests.Marker");
        Check(API.IsMaterialServiceAvailable(f.Player) && API.GetAvailableMaterialCount(f.Player, "Wood", filter) == 5,
            "Single-prefab stock disagrees with the transaction's exact prefab and bag filter");
        Check(API.GetAvailableMaterialUnits(f.Player, new[] { "Wood" }, new[] { 2 }, 20, filter) == 2,
            "Preview ignored exact prefab or backpack filter");
        int effects = 0;
        var result = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 2, filter, () => true,
            (index, receipt) => { Check(index == effects++, "Unit indices were not ordered"); receipt(); },
            index => throw new InvalidOperationException("Successful unit unexpectedly rolled back"), result.Complete));
        Check(result.Calls == 0, "Completion ran inline rather than at the next update");
        yield return result.Wait();
        Check(result.Units == 2 && effects == 2 && !f.Bag.ContainsItem(hand) && !f.Left.ContainsItem(last) &&
            f.Right.ContainsItem(partial) && partial.m_stack == 1 && protectedHand.m_stack == 4 &&
            lookalike.m_stack == 7, "Exact split payment or protected stock changed");
    }

    private static IEnumerator QueuedCraftUsesChestAndStation(Fixture f)
    {
        var recipe = ScriptableObject.CreateInstance<Recipe>();
        try
        {
            recipe.m_item = ObjectDB.instance.GetItemPrefab("Club").GetComponent<ItemDrop>();
            recipe.m_amount = 3;
            recipe.m_requireOnlyOneIngredient = true;
            recipe.m_resources = new[] { new Piece.Requirement { m_amount = 2,
                m_resItem = ObjectDB.instance.GetItemPrefab("Wood").GetComponent<ItemDrop>() } };
            var stock = f.Add(f.Left, "Wood", 2);
            ((HashSet<string>)AccessTools.DeclaredField(typeof(Player), "m_knownRecipes").GetValue(f.Player))
                .Add(recipe.m_item.m_itemData.m_shared.m_name);
            Check(API.TryGetQueuedCraftOutput(f.Player, recipe, out int output, out bool wait) && !wait && output == 3,
                $"Chest-only queue output={output}, waiting={wait}, rows={RecipePlanner.Rows(f.Player, recipe, 1, 1, null)[0].Available}");
            recipe.m_craftingStation = ZNetScene.instance.GetPrefab("piece_workbench").GetComponent<CraftingStation>();
            Check(API.TryGetQueuedCraftOutput(f.Player, recipe, out output, out wait) && !wait && output == 0 &&
                stock.m_stack == 2, "Queue bypassed the required station or consumed preview stock");
            recipe.m_craftingStation = null;
            f.Left.RemoveItem(stock);
            Check(API.TryGetQueuedCraftOutput(f.Player, recipe, out output, out wait) && !wait && output == 0,
                "Queue dereferenced or reported a missing final alternative");
        }
        finally { UnityEngine.Object.Destroy(recipe); }
        yield break;
    }

    private static IEnumerator RepeatedRequirementAndLastStock(Fixture f)
    {
        var last = f.Add(f.Left, "Wood", 5);
        string[] prefabs = { "Wood", "Wood" };
        int[] amounts = { 2, 3 };
        Check(API.GetAvailableMaterialUnits(f.Player, prefabs, amounts, 2, null) == 1 &&
            API.GetAvailableMaterialUnits(f.Player, prefabs, amounts, 2, null) == 1,
            "Repeated rows double-counted stock, or two previews did not see the same final unit");
        var first = new Result();
        var second = new Result();
        int effects = 0;
        f.Track(API.RequestMaterialUse(f.Player, prefabs, amounts, 2, null, () => true,
            (index, receipt) => { ++effects; receipt(); }, index => --effects, first.Complete));
        f.Track(API.RequestMaterialUse(f.Player, prefabs, amounts, 2, null, () => true,
            (index, receipt) => { ++effects; receipt(); }, index => --effects, second.Complete));
        yield return first.Wait();
        yield return second.Wait();
        Check(first.Units == 1 && second.Units == 0 && effects == 1 && !f.Left.ContainsItem(last),
            "Competing requests spent a stale preview or repeated the last unit");
    }

    private static IEnumerator UnreceiptedEffectRollsBack(Fixture f)
    {
        var hand = f.Add(f.Bag, "Wood", 1);
        var chest = f.Add(f.Left, "Wood", 3);
        int effect = 0, rollbacks = 0;
        var result = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 2, null, () => true,
            (index, receipt) => { effect = 1; throw new InvalidOperationException("Injected before receipt"); },
            index => { effect = 0; ++rollbacks; }, result.Complete));
        yield return result.Wait();
        Check(result.Units == 0 && result.Status == "failed" && effect == 0 && rollbacks == 1 && f.Bag.GetAllItems().Single() == hand &&
            hand.m_stack == 1 && f.Left.GetAllItems().Single() == chest && chest.m_stack == 3,
            "An unreceipted effect failed to restore the original source identities and amounts");
    }

    private static IEnumerator ReceiptedExceptionKeepsPayment(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 6);
        int effects = 0, rollbacks = 0;
        var result = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 3, null, () => true,
            (index, receipt) => { ++effects; receipt(); throw new InvalidOperationException("Injected after receipt"); },
            index => ++rollbacks, result.Complete));
        yield return result.Wait();
        Check(result.Units == 1 && result.Status == "interrupted" && effects == 1 && rollbacks == 0 && source.m_stack == 4,
            "Receipt was refunded or remaining units ran after a committed effect threw");
    }

    private static IEnumerator PartialUnitsRestoreOnlyFailedUnit(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 6);
        int effects = 0, rollbacks = 0;
        var result = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 3, null, () => true,
            (index, receipt) =>
            {
                ++effects;
                if (index == 1) throw new InvalidOperationException("Injected before second unit receipt");
                receipt();
            }, index => { Check(index == 1, "Rollback targeted an earlier committed unit"); --effects; ++rollbacks; }, result.Complete));
        yield return result.Wait();
        Check(result.Units == 1 && result.Status == "failed" && effects == 1 && rollbacks == 1 && source.m_stack == 4,
            "A partial batch refunded an earlier success or kept the failed unit's payment");
    }

    private static IEnumerator InterruptedNativeDebitRestoresIdentity(Fixture f)
    {
        var hand = f.Add(f.Bag, "Wood", 1);
        var chest = f.Add(f.Left, "Wood", 3);
        byte[] saved = f.SourceState.GetByteArray(ZDOVars.s_items).ToArray();
        bool interrupted = false;
        int effects = 0;
        Action failOnce = () => { if (!interrupted) { interrupted = true; throw new InvalidOperationException("Injected native Inventory.Changed failure"); } };
        f.Left.m_onChanged += failOnce;
        var result = new Result();
        try
        {
            f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 1, null, () => true,
                (index, receipt) => { ++effects; receipt(); }, index => { }, result.Complete));
            yield return result.Wait();
        }
        finally { f.Left.m_onChanged -= failOnce; }
        Check(interrupted && result.Units == 0 && result.Status == "failed" && effects == 0 && f.Bag.GetAllItems().Single() == hand &&
            hand.m_stack == 1 && f.Left.GetAllItems().Single() == chest && chest.m_stack == 3 &&
            saved.SequenceEqual(f.SourceState.GetByteArray(ZDOVars.s_items)),
            "An exception after partial native removal leaked payment, changed identity or left saved chest stock dirty");
    }

    private static IEnumerator ReentrantRequestAndCompletionFailure(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 4);
        var outer = new Result { AfterComplete = () => throw new InvalidOperationException("Injected completion observer failure") };
        var nested = new Result();
        int nestedEffects = 0;
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 1, null, () => true,
            (index, receipt) =>
            {
                f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 1, null, () => true,
                    (other, commit) => { ++nestedEffects; commit(); }, other => { }, nested.Complete));
                receipt();
            }, index => { }, outer.Complete));
        yield return outer.Wait();
        yield return nested.Wait();
        Check(outer.Units == 1 && nested.Units == 0 && nestedEffects == 0 && source.m_stack == 2,
            "Reentrant payment was allowed or a throwing completion observer refunded a committed unit");
        var next = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 1, null, () => true,
            (index, receipt) => receipt(), index => { }, next.Complete));
        yield return next.Wait();
        Check(next.Units == 1 && !f.Left.ContainsItem(source), "Completion exception left the engine busy");
    }

    private static IEnumerator RollbackNotificationFailureStillPersists(Fixture f)
    {
        var hand = f.Add(f.Bag, "Wood", 1);
        var chest = f.Add(f.Left, "Wood", 3);
        byte[] saved = f.SourceState.GetByteArray(ZDOVars.s_items).ToArray();
        Action original = f.Left.m_onChanged;
        int notifications = 0, effects = 0;
        bool dirtySnapshotObserved = false;
        Action interrupt = () =>
        {
            ++notifications;
            if (notifications == 1) f.SaveNativeSource();
            dirtySnapshotObserved |= !saved.SequenceEqual(f.SourceState.GetByteArray(ZDOVars.s_items));
            throw new InvalidOperationException("Injected notification before native save, including rollback notification");
        };
        // The first callback explicitly writes the partially consumed payload.
        // The rollback callback throws before vanilla's save delegate can run;
        // only production RestoreSources' explicit Persist can repair the ZDO.
        f.Left.m_onChanged = interrupt + original;
        var result = new Result();
        try
        {
            f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 1, null, () => true,
                (index, receipt) => { ++effects; receipt(); }, index => { }, result.Complete));
            yield return result.Wait();
        }
        finally { f.Left.m_onChanged = original; }
        Check(notifications >= 2 && dirtySnapshotObserved && effects == 0 && result.Units == 0 && result.Status == "failed" &&
            f.Bag.GetAllItems().Single() == hand && hand.m_stack == 1 && f.Left.GetAllItems().Single() == chest &&
            chest.m_stack == 3 && saved.SequenceEqual(f.SourceState.GetByteArray(ZDOVars.s_items)),
            "A failed rollback notification prevented durable source restoration");
    }

    private static IEnumerator CheatedProvenanceIsScopedToApply(Fixture f)
    {
        f.Add(f.Left, "Wood", 1);
        f.Add(f.Left, "Wood", 1, cheated: true);
        Check(!API.GetCurrentMaterialCheated(), "Material provenance leaked before an operation");
        var seen = new List<bool>();
        bool completionClean = false;
        var first = new Result { AfterComplete = () => completionClean = !API.GetCurrentMaterialCheated() };
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 1 }, 2, null,
            () => { Check(!API.GetCurrentMaterialCheated(), "Provenance leaked into validation"); return true; },
            (index, receipt) => { seen.Add(API.GetCurrentMaterialCheated()); receipt(); }, index => { }, first.Complete));
        yield return first.Wait();
        Check(first.Units == 2 && completionClean && seen.SequenceEqual(new[] { false, true }) && !API.GetCurrentMaterialCheated(),
            "Per-unit provenance was missing, aggregated across units or remained set after apply");
        var restored = f.Add(f.Left, "Wood", 1, cheated: true);
        int rollbacks = 0;
        bool rollbackClean = false;
        var failed = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 1 }, 1, null, () => true,
            (index, receipt) =>
            {
                Check(API.GetCurrentMaterialCheated(), "Cheated source did not mark the synchronous apply scope");
                throw new InvalidOperationException("Injected provenance-scope failure");
            }, index => { ++rollbacks; rollbackClean = !API.GetCurrentMaterialCheated(); }, failed.Complete));
        yield return failed.Wait();
        Check(failed.Units == 0 && failed.Status == "failed" && rollbacks == 1 && rollbackClean &&
            f.Left.ContainsItem(restored) && restored.m_stack == 1 && restored.m_cheated &&
            !API.GetCurrentMaterialCheated(), "Exception cleanup lost or leaked material provenance");
    }

    private static IEnumerator MetadataOnlyChangeCannotReloadUnpaidStock(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 3);
        Action original = f.Left.m_onChanged;
        int notifications = 0, effects = 0;
        f.Left.m_onChanged = () =>
        {
            ++notifications;
            // Deliberately omit Container.OnContainerChanged/Save, but advance
            // another ZDO field. Repeating the same value during a native Load
            // does not advance the revision again. A premature Ready/Load would
            // restore the old saved three Wood and then wrongly permit an effect.
            f.SourceState.Set(LedgerKey + ".sourceMetadata", 1);
        };
        var result = new Result();
        try
        {
            f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 1 }, 1, null, () => true,
                (index, receipt) => { ++effects; receipt(); }, index => { }, result.Complete));
            yield return result.Wait();
        }
        finally { f.Left.m_onChanged = original; }
        var current = new ZPackage();
        f.Left.Save(current);
        Check(notifications > 0 && result.Units == 1 && result.Status == "committed" && effects == 1 &&
            f.Left.GetAllItems().Single() == source && source.m_stack == 2 &&
            f.SourceState.GetInt(LedgerKey + ".sourceMetadata") == 1 &&
            current.GetArray().SequenceEqual(f.SourceState.GetByteArray(ZDOVars.s_items)),
            "A metadata-only revision change reloaded unpaid stock before forced persistence");
    }

    private static IEnumerator PlainDepositItemClassification(Fixture f)
    {
        var plain = f.Add(f.Left, "Wood", 1);
        Check(API.IsPlainDepositItem(plain) && !API.IsPlainDepositItem(null), "Plain/native-null classification is incorrect");
        Action<Action<ItemDrop.ItemData>, string> reject = (change, reason) =>
        {
            var candidate = plain.Clone();
            change(candidate);
            Check(!API.IsPlainDepositItem(candidate), "Count-only deposit accepted " + reason);
        };
        reject(item => item.m_dropPrefab = null, "missing prefab");
        reject(item => item.m_stack = 0, "empty stack");
        reject(item => item.m_quality = 2, "nonbaseline quality");
        reject(item => item.m_cheated = true, "cheated provenance");
        reject(item => item.m_customData["CFC.Tests.Marker"] = "private data", "custom metadata");
        reject(item => item.m_variant++, "nonbaseline variant");
        reject(item => item.m_crafterID++, "crafter identity");
        reject(item => item.m_crafterName += "different", "crafter name");
        reject(item => item.m_durability += 1f, "nonbaseline durability");
        reject(item => item.m_worldLevel = Game.m_worldLevel - 1, "lower world level");
        reject(item => item.m_worldLevel = Game.m_worldLevel + 1, "higher world level");
        reject(item => item.m_shared = new ItemDrop.ItemData.SharedData { m_name = "fixture", m_maxStackSize = 50, m_questItem = true }, "quest material");
        reject(item => item.m_shared = new ItemDrop.ItemData.SharedData { m_name = "fixture", m_maxStackSize = 1 }, "nonstackable item");
        Check(API.IsPlainDepositItem(plain) && plain.m_customData.Count == 0,
            "Classification fixtures mutated shared live item metadata");
        yield break;
    }

    private static IEnumerator CancelUnansweredOwnershipRequest(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 2);
        f.SetUnresponsiveOwner(UnresponsiveOwner);
        var result = new Result();
        int effects = 0;
        var request = f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 2 }, 1, null, () => true,
            (index, receipt) => { ++effects; receipt(); }, index => { }, result.Complete));
        Check(request != null && result.Calls == 0 && effects == 0 && source.m_stack == 2,
            "A request spent before the controlled remote owner's response");
        request.Dispose();
        request.Dispose();
        yield return result.Wait();
        // An owner-only arrival after cancellation cannot restart this operation.
        f.SourceState.SetOwner(ZNet.GetUID());
        ChestAuthority.Tick();
        yield return null;
        Check(result.Calls == 1 && result.Units == 0 && result.Status == "cancelled" && effects == 0 && source.m_stack == 2,
            "Cancellation was repeated or the detached operation resumed on late ownership");
        Check(API.IsMaterialTargetBlocked(f.Source) && !API.IsMaterialTargetBlocked(f.Destination) &&
            !API.IsMaterialTargetBlocked(null), "Public quarantine query did not distinguish unproved local ownership from a trusted target");
        Check(API.GetAvailableMaterialUnits(f.Player, new[] { "Wood" }, new[] { 1 }, 5, null) == 0,
            "An owner-only arrival exposed quarantined materials to the public availability query");
    }

    private static IEnumerator DepositPartialPlainMaterials(Fixture f)
    {
        var hand = f.Add(f.Bag, "Wood", 1);
        var wood = f.Add(f.Left, "Wood", 4);
        var stone = f.Add(f.Right, "Stone", 2);
        var quality = f.Add(f.Right, "Wood", 3, quality: 2);
        var metadata = f.Add(f.Right, "Wood", 3, marker: "metadata");
        var cheated = f.Add(f.Right, "Wood", 3, cheated: true);
        var destinationItem = f.Add(f.Destination.GetInventory(), "Wood", 9);
        var result = new Result();
        int reads = 0;
        KeyValuePair<string, int>[] received = null;
        f.Track(API.RequestMaterialDeposit(f.Player, f.Destination,
            () => { ++reads; return Pairs(("Wood", 8), ("Stone", 4)); }, null, () => true,
            actual => { received = actual; f.DestinationState.Set(LedgerKey, actual.Sum(pair => pair.Value)); return true; },
            () => throw new InvalidOperationException("Successful deposit unexpectedly rolled back"), result.Complete));
        yield return result.Wait();
        Check(result.Units == 7 && reads >= 2 && received != null && received.Sum(pair => pair.Key == "Wood" ? pair.Value : 0) == 5 &&
            received.Sum(pair => pair.Key == "Stone" ? pair.Value : 0) == 2 && !f.Bag.ContainsItem(hand) &&
            !f.Left.ContainsItem(wood) && !f.Right.ContainsItem(stone) && quality.m_stack == 3 && metadata.m_stack == 3 &&
            cheated.m_stack == 3 && destinationItem.m_stack == 9 && f.DestinationState.GetInt(LedgerKey) == 7,
            "Partial deposit misreported counts, consumed metadata-bearing stock or pulled from its destination");
    }

    private static IEnumerator DepositPersistsDestinationWithoutNativeSave(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 3);
        f.Add(f.Destination.GetInventory(), "Stone", 2);
        Inventory target = f.Destination.GetInventory();
        Action changed = target.m_onChanged;
        var result = new Result();
        bool absorbed = false;
        try
        {
            // A cooperating observer can write the escrow while suppressing the
            // native inventory-save notification. The committed inventory must
            // still be durable before the source payment is accepted.
            target.m_onChanged = () => f.DestinationState.Set(LedgerKey + ".metadata", 1);
            f.Track(API.RequestMaterialDeposit(f.Player, f.Destination, () => Pairs(("Wood", 1)), null, () => true,
                amounts =>
                {
                    absorbed = target.RemoveItem(target.GetAllItems().Single(), 1);
                    f.DestinationState.Set(LedgerKey, 1 + amounts.Sum(p => p.Value));
                    return absorbed;
                }, () => { }, result.Complete));
            yield return result.Wait();
        }
        finally { target.m_onChanged = changed; }
        var expected = new ZPackage();
        target.Save(expected);
        Check(absorbed && result.Status == "committed" && result.Units == 1 && source.m_stack == 2 &&
            target.GetAllItems().Single().m_stack == 1 && f.DestinationState.GetInt(LedgerKey) == 2 &&
            expected.GetArray().SequenceEqual(f.DestinationState.GetByteArray(ZDOVars.s_items)),
            "Accepted escrow mutation left its absorbed physical item in the serialized destination inventory");
    }

    private static IEnumerator DepositFoldsExistingTargetWithNoSourcePayment(Fixture f)
    {
        f.Add(f.Destination.GetInventory(), "Wood", 3);
        foreach (bool accept in new[] { false, true })
        {
            int callbacks = 0, rollback = 0;
            var result = new Result();
            f.Track(API.RequestMaterialDeposit(f.Player, f.Destination, () => Pairs(), null, () => true,
                amounts =>
                {
                    callbacks++;
                    if (amounts.Length != 0) throw new InvalidOperationException("Unexpected source payment");
                    var item = f.Destination.GetInventory().GetAllItems().Single();
                    if (!f.Destination.GetInventory().RemoveItem(item)) throw new InvalidOperationException("Target absorption failed");
                    f.DestinationState.Set(LedgerKey, 3);
                    return accept;
                }, () => rollback++, result.Complete));
            yield return result.Wait();
            Check(callbacks == 1 && result.Units == 0 && result.Status == (accept ? "empty" : "failed") &&
                rollback == (accept ? 0 : 1) && f.DestinationState.GetInt(LedgerKey) == (accept ? 3 : 0) &&
                f.Destination.GetInventory().NrOfItems() == (accept ? 0 : 1) && f.Bag.NrOfItems() == 0 && f.Left.NrOfItems() == 0,
                "Destination-only absorption skipped its transaction, leaked a rejected ledger mutation or charged an external source");
        }
    }

    private static IEnumerator DepositRejectAndExceptionRestoreEverything(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 4);
        f.Add(f.Destination.GetInventory(), "Stone", 2);
        f.DestinationState.Set(LedgerKey, 23);
        f.DestinationState.Set(LedgerKey + ".bytes", new byte[] { 3, 7, 11 });
        foreach (bool throws in new[] { false, true })
        {
            int reads = 0, rollbacks = 0;
            bool mutated = false, exceptionReached = false, restoredBeforeCacheReload = false;
            PayloadDigest expected = default;
            ItemDrop.ItemData transactionItem = null, originalItemState = null;
            var result = new Result();
            Action originalChanged = f.Destination.GetInventory().m_onChanged;
            bool observeMutations = false;
            Action metadataWriter = () => { if (observeMutations) f.DestinationState.Set(LedgerKey + ".observer", 1); };
            f.Destination.GetInventory().m_onChanged += metadataWriter;
            try
            {
            f.Track(API.RequestMaterialDeposit(f.Player, f.Destination,
                () =>
                {
                    // Writing the test ledger invalidated Container's load cache.
                    // Capture identities only after Acquire has refreshed the
                    // authoritative inventory, which may replace prior objects.
                    if (++reads >= 2)
                    {
                        expected = PayloadDigest.Of(f.DestinationState);
                        transactionItem = f.Destination.GetInventory().GetAllItems().Single();
                        originalItemState = transactionItem.Clone();
                    }
                    return Pairs(("Wood", 3));
                }, null, () => true,
                actual =>
                {
                    observeMutations = true;
                    f.DestinationState.Set(LedgerKey, 99);
                    f.DestinationState.Set(LedgerKey + ".new", "must disappear");
                    f.DestinationState.Set(LedgerKey + ".bytes", new byte[] { 9 });
                    Check(transactionItem != null && f.Destination.GetInventory().RemoveItem(transactionItem),
                        "Destination mutation fixture failed after authoritative refresh");
                    transactionItem.m_customData["CFC.Tests.AfterSnapshot"] = "must disappear";
                    transactionItem.m_quality++;
                    transactionItem.m_variant++;
                    transactionItem.m_crafterID++;
                    transactionItem.m_crafterName += "changed";
                    transactionItem.m_durability += 17f;
                    f.Add(f.Destination.GetInventory(), "Wood", 1);
                    mutated = true;
                    if (throws)
                    {
                        exceptionReached = true;
                        throw new InvalidOperationException("Injected destination ledger failure");
                    }
                    return false;
                },
                () =>
                {
                    ++rollbacks;
                    // Production intentionally contains consumer exceptions. Record
                    // this observation and assert outside the callback so a swallowed
                    // assertion can never produce a passing regression result.
                    restoredBeforeCacheReload = expected.Equals(PayloadDigest.Of(f.DestinationState)) &&
                        f.Destination.GetInventory().GetAllItems().SequenceEqual(new[] { transactionItem }) &&
                        transactionItem.m_stack == originalItemState.m_stack &&
                        transactionItem.m_quality == originalItemState.m_quality &&
                        transactionItem.m_variant == originalItemState.m_variant &&
                        transactionItem.m_crafterID == originalItemState.m_crafterID &&
                        transactionItem.m_crafterName == originalItemState.m_crafterName &&
                        transactionItem.m_durability == originalItemState.m_durability &&
                        transactionItem.m_customData.Count == originalItemState.m_customData.Count &&
                        transactionItem.m_customData.All(pair => originalItemState.m_customData.TryGetValue(pair.Key, out var value) && value == pair.Value);
                }, result.Complete));
            yield return result.Wait();
            }
            finally { f.Destination.GetInventory().m_onChanged = originalChanged; }
            Check(reads >= 2 && mutated && exceptionReached == throws && result.Units == 0 && result.Status == "failed" &&
                rollbacks == 1 && restoredBeforeCacheReload && f.Left.GetAllItems().Single() == source && source.m_stack == 4 &&
                transactionItem.m_stack == 2 && expected.Equals(PayloadDigest.Of(f.DestinationState)),
                "Rejected/throwing destination transaction did not restore exact source, inventory and complete ledger payload");
        }
    }

    private static IEnumerator DepositRechecksMissingAndValidation(Fixture f)
    {
        var source = f.Add(f.Left, "Wood", 4);
        int reads = 0, callbacks = 0;
        var first = new Result();
        f.Track(API.RequestMaterialDeposit(f.Player, f.Destination,
            () => Pairs(("Wood", ++reads == 1 ? 4 : 1)), null, () => true,
            actual => { ++callbacks; return actual.Sum(pair => pair.Value) == 1; }, () => { }, first.Complete));
        yield return first.Wait();
        Check(first.Units == 1 && reads >= 2 && callbacks == 1 && source.m_stack == 3,
            "Deposit used requirements captured before the authoritative destination refresh");
        var denied = new Result();
        f.Track(API.RequestMaterialDeposit(f.Player, f.Destination, () => Pairs(("Wood", 3)), null, () => false,
            actual => { ++callbacks; return true; }, () => { }, denied.Complete));
        yield return denied.Wait();
        Check(denied.Units == 0 && callbacks == 1 && source.m_stack == 3, "Invalid consumer context spent materials");
    }

    private static IEnumerator DisposedDestinationPolicyKeepsSourceExcluded(Fixture f)
    {
        var reserved = f.Add(f.Destination.GetInventory(), "Wood", 5);
        f.ClosePolicy();
        Check(API.GetAvailableMaterialUnits(f.Player, new[] { "Wood" }, new[] { 1 }, 10, null) == 0 &&
            !ChestCatalog.Nearby(f.Player).Contains(f.Destination), "A stopped integration exposed its escrow as a source");
        var result = new Result();
        int deposits = 0;
        f.Track(API.RequestMaterialDeposit(f.Player, f.Destination, () => Pairs(("Wood", 1)), null, () => true,
            actual => { ++deposits; return true; }, () => { }, result.Complete));
        yield return result.Wait();
        Check(result.Units == 0 && deposits == 0 && reserved.m_stack == 5,
            "An inactive destination access policy accepted a transaction");
    }

    private static IEnumerator ReplacingPolicyKeepsEarlierPrefabsProtected(Fixture f)
    {
        const string provider = "CFC.Tests.MaterialApi";
        long actor = f.Player.GetPlayerID();
        f.Add(f.Left, "Wood", 2);
        f.Add(f.Destination.GetInventory(), "Wood", 3);
        int AvailableWood() => API.GetAvailableMaterialUnits(f.Player, new[] { "Wood" }, new[] { 1 }, 10, null);
        Check(AvailableWood() == 2, "Only the original private chest should be protected initially");

        using (API.RegisterContainerPolicy(provider, new[] { "piece_chest_wood" }, (chest, id) => id == actor))
        {
            f.ClosePolicy(); // A delayed release of the old registration must not disable its replacement.
            Check(AvailableWood() == 0 && MaterialPolicies.DestinationAllowed(f.Source, actor) &&
                MaterialPolicies.DestinationAllowed(f.Destination, actor), "Replacement lost a prefab or its new access rule");
            Check(MaterialPolicies.OwnsDestination(provider, f.SourceState) && MaterialPolicies.OwnsDestination(provider, f.DestinationState) &&
                MaterialPolicies.IsProtected(ZNetScene.instance.GetPrefab("piece_chest_private")) &&
                MaterialPolicies.IsProtected(ZNetScene.instance.GetPrefab("piece_chest_wood")),
                "Live network identities and scene prefab checks disagreed after re-registration");
        }
        Check(AvailableWood() == 0 && !MaterialPolicies.DestinationAllowed(f.Source, actor) &&
            !MaterialPolicies.OwnsDestination(provider, f.DestinationState), "Closing the replacement changed escrow access or exclusions");
        yield break;
    }

    private static KeyValuePair<string, int>[] Pairs(params (string Prefab, int Amount)[] values) =>
        values.Select(value => new KeyValuePair<string, int>(value.Prefab, value.Amount)).ToArray();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal sealed class Result
    {
        internal int Calls, Units;
        internal string Status;
        internal Action AfterComplete;
        internal void Complete(int units, string status)
        {
            ++Calls;
            Units = units;
            Status = status;
            AfterComplete?.Invoke();
        }
        internal IEnumerator Wait()
        {
            float deadline = Time.realtimeSinceStartup + 8f;
            while (Calls == 0 && Time.realtimeSinceStartup < deadline) yield return null;
            Check(Calls == 1, "Completion was missing or repeated; status=" + Status);
            yield return null;
            yield return null;
            Check(Calls == 1, "Completion was delivered more than once");
        }
    }

    internal sealed class Fixture : IDisposable
    {
        private static readonly MethodInfo AddAt = AccessTools.DeclaredMethod(typeof(Inventory), "AddItem",
            new[] { typeof(ItemDrop.ItemData), typeof(int), typeof(int), typeof(int), typeof(bool) });
        private static readonly MethodInfo Save = AccessTools.DeclaredMethod(typeof(Container), "Save", Type.EmptyTypes);
        private static readonly FieldInfo KnownMaterials = AccessTools.DeclaredField(typeof(Player), "m_knownMaterial");
        private static readonly FieldInfo PeerRanges = AccessTools.DeclaredField(typeof(ChestAuthority), "PeerRanges");
        private static readonly FieldInfo Unverified = AccessTools.DeclaredField(typeof(ChestAuthority), "Unverified");
        private static readonly FieldInfo Policies = AccessTools.DeclaredField(typeof(MaterialPolicies), "Policies");
        private readonly Action<string> log;
        private readonly List<GameObject> spawned = new();
        private readonly List<IDisposable> requests = new();
        private readonly Player oldPlayer = Player.m_localPlayer;
        private readonly bool oldLocalExists = Player.m_localPlayerExists;
        private readonly bool oldHudEnabled = MessageHud.instance && MessageHud.instance.enabled;
        private readonly bool oldSceneEnabled = ZNetScene.instance && ZNetScene.instance.enabled;
        private readonly Vector3 oldReferencePosition = ZNet.instance.GetReferencePosition();
        private readonly Dictionary<long, float> oldRanges = new();
        private readonly object previousPolicy;
        private IDisposable policy;
        internal Player Player;
        internal Container Source, OtherSource, Destination;
        internal Inventory Bag => Player.GetInventory();
        internal Inventory Left => Source.GetInventory();
        internal Inventory Right => OtherSource.GetInventory();
        internal ZDO SourceState => State(Source);
        internal ZDO DestinationState => State(Destination);

        internal Fixture(Action<string> log)
        {
            this.log = log;
            previousPolicy = ((IDictionary)Policies.GetValue(null))["CFC.Tests.MaterialApi"];
        }

        internal void Initialize()
        {
            // Streaming is orthogonal to this API suite. Keep fixture instances
            // loaded across deferred completion frames; direct native scene/RPC,
            // ZDO, Inventory and authority calls remain active and unpatched.
            ZNetScene.instance.enabled = false;
            var point = new Vector3(617f, 153f, 619f);
            Player = Spawn(Game.instance.m_playerPrefab, point).GetComponent<Player>();
            Player.SetPlayerID(Game.instance.GetPlayerProfile().GetPlayerID(), "CFC public material API fixture");
            Player.SetLocalPlayer();
            ZNet.instance.SetReferencePosition(point);
            if (MessageHud.instance) MessageHud.instance.enabled = false;
            Bag.RemoveAll();
            Source = Chest("piece_chest_wood", point + Vector3.forward);
            OtherSource = Chest("piece_chest_wood", point + Vector3.right);
            Destination = Chest("piece_chest_private", point - Vector3.forward);
            policy = API.RegisterContainerPolicy("CFC.Tests.MaterialApi", new[] { "piece_chest_private" },
                (container, actor) => container == Destination && actor == Player.GetPlayerID());
            Check(API.MaterialContractVersion == 1 && policy != null && Player.GetZDOID() != ZDOID.None &&
                ChestAuthority.Ready(Source) && ChestAuthority.Ready(OtherSource), "Public material contract or native fixture is unavailable");
            ChestCatalog.Invalidate();
        }

        internal GameObject Spawn(GameObject prefab, Vector3 point)
        {
            Check(prefab, "Native material fixture prefab is missing");
            var instance = UnityEngine.Object.Instantiate(prefab, point, Quaternion.identity);
            spawned.Add(instance);
            return instance;
        }

        private Container Chest(string prefab, Vector3 point)
        {
            var container = Spawn(ZNetScene.instance.GetPrefab(prefab), point).GetComponent<Container>();
            State(container).Set(ZDOVars.s_creator, Player.GetPlayerID());
            container.m_checkGuardStone = false;
            container.m_privacy = Container.PrivacySetting.Public;
            container.GetInventory().RemoveAll();
            return container;
        }

        internal ItemDrop.ItemData Add(Inventory inventory, string prefabName, int amount, int quality = 1,
            string marker = null, bool cheated = false, string sharedName = null)
        {
            var prefab = ObjectDB.instance.GetItemPrefab(prefabName);
            Check(prefab, "Missing native item prefab " + prefabName);
            var item = prefab.GetComponent<ItemDrop>().m_itemData.Clone();
            item.m_dropPrefab = prefab;
            item.m_stack = amount;
            item.m_quality = quality;
            item.m_worldLevel = (byte)Game.m_worldLevel;
            item.m_cheated = cheated;
            if (marker != null) item.m_customData["CFC.Tests.Marker"] = marker;
            if (sharedName != null)
                item.m_shared = new ItemDrop.ItemData.SharedData { m_name = sharedName, m_maxStackSize = 50, m_maxQuality = 4 };
            ((HashSet<string>)KnownMaterials.GetValue(Player)).Add(item.m_shared.m_name);
            // The public AddItem overload merges by shared name and loses distinct
            // metadata test stacks. Invoke vanilla's private positional overload,
            // then retain the exact clone it placed in that empty slot.
            for (int y = 0; y < inventory.GetHeight(); ++y)
            for (int x = 0; x < inventory.GetWidth(); ++x)
            {
                if (inventory.GetItemAt(x, y) != null) continue;
                Check((bool)AddAt.Invoke(inventory, new object[] { item, amount, x, y, false }),
                    "Could not seed an exact native stack " + prefabName);
                var placed = inventory.GetItemAt(x, y);
                Check(placed != null && placed.m_stack == amount && placed.m_dropPrefab == prefab,
                    "Native positional insertion lost the expected stack");
                return placed;
            }
            throw new InvalidOperationException("Native material fixture inventory is full");
        }

        internal IDisposable Track(IDisposable request)
        {
            if (request != null) requests.Add(request);
            return request;
        }

        internal void ClosePolicy() => policy.Dispose();

        internal void SaveNativeSource() => Save.Invoke(Source, null);

        internal void SetUnresponsiveOwner(long uid)
        {
            var ranges = (Dictionary<long, float>)PeerRanges.GetValue(null);
            if (ranges.TryGetValue(uid, out var old)) oldRanges.Add(uid, old);
            else oldRanges.Add(uid, -1f);
            ranges[uid] = ChestCatalog.Range;
            SourceState.SetOwner(uid);
            ChestCatalog.Invalidate();
        }

        private static ZDO State(Component component) => component.GetComponent<ZNetView>().GetZDO();

        public void Dispose()
        {
            foreach (var request in requests) request.Dispose();
            policy?.Dispose();
            // Remove only the test-owned registration after checking its public
            // fail-closed disposal behavior; leave every other provider intact.
            var policies = (IDictionary)Policies.GetValue(null);
            if (previousPolicy == null) policies.Remove("CFC.Tests.MaterialApi");
            else policies["CFC.Tests.MaterialApi"] = previousPolicy;
            var proofs = (IDictionary)Unverified.GetValue(null);
            for (int i = spawned.Count - 1; i >= 0; --i)
            {
                var instance = spawned[i];
                if (!instance) continue;
                var view = instance.GetComponent<ZNetView>();
                if (view && view.IsValid())
                {
                    proofs.Remove(view.GetZDO().m_uid);
                    view.GetZDO().SetOwner(ZNet.GetUID());
                }
                try { ZNetScene.instance.Destroy(instance); }
                catch (Exception error) { log("CFC_MATERIAL_CLEANUP_FAIL " + error); }
            }
            var ranges = (Dictionary<long, float>)PeerRanges.GetValue(null);
            foreach (var previous in oldRanges)
                if (previous.Value < 0) ranges.Remove(previous.Key); else ranges[previous.Key] = previous.Value;
            Player.m_localPlayer = oldPlayer;
            Player.m_localPlayerExists = oldLocalExists;
            ZNet.instance.SetReferencePosition(oldPlayer ? oldPlayer.transform.position : oldReferencePosition);
            if (ZNetScene.instance) ZNetScene.instance.enabled = oldSceneEnabled;
            if (MessageHud.instance) MessageHud.instance.enabled = oldHudEnabled;
            ChestCatalog.Invalidate();
        }
    }
}
