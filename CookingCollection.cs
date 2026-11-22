using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace CraftFrom;

[HarmonyPatch(typeof(CookingStation), "OnInteract")]
internal static class CookingCollection
{
    private static readonly MethodInfo Interact = AccessTools.DeclaredMethod(typeof(CookingStation), "OnInteract");
    private static readonly MethodInfo Send = AccessTools.DeclaredMethod(typeof(ZNetView), nameof(ZNetView.InvokeRPC),
        new[] { typeof(string), typeof(object[]) });
    private static readonly MethodInfo Guard = AccessTools.DeclaredMethod(typeof(CookingCollection), nameof(Dispatch));
    private static readonly MethodInfo Rewriter = AccessTools.DeclaredMethod(typeof(CookingCollection), nameof(ProtectDispatch));
    private static readonly Func<CookingStation, string, bool> Done = AccessTools.MethodDelegate<Func<CookingStation, string, bool>>(
        AccessTools.DeclaredMethod(typeof(CookingStation), "IsItemDone", new[] { typeof(string) }));
    private static Batch current;
    private static bool contract;
    private static string verifiedGraph;
    private static float nextContractCheck;
    internal static bool IsBusy => current != null;

    private enum Step { Waiting, Between, Enter, Interact, Dispatch, Receiver }

    private sealed class Batch
    {
        internal CookingStation Station;
        internal Player Player;
        internal ZDO State;
        internal uint ClickRevision;
        internal PayloadDigest ClickPayload;
        internal List<Slot> Selection;
        internal Slot Target;
        internal Step Step;
        internal int Collected;
        internal bool Cancelled;
    }

    private sealed class Slot
    {
        internal int Index, Phase;
        internal string Name;
        internal long Identity, Crafter;
        internal bool Cheated;
        internal float Elapsed;

        internal bool Matches(ZDO state)
        {
            string key = "slot" + Index;
            return CookingSlotIdentity.Read(state, Index) == Identity && state.GetString(key) == Name &&
                state.GetInt("slotstatus" + Index) == Phase && state.GetBool(ZDOVars.s_cheatedQueued + Index) == Cheated &&
                state.GetLong(ZDOVars.s_playerID + Index) == Crafter && (Identity > 0 || state.GetFloat(key) == Elapsed);
        }
    }

    private static ZDO State(CookingStation station)
    {
        var view = ProductionFacilities.View(station);
        return view && view.IsValid() ? view.GetZDO() : null;
    }

    internal static int ReadyCount(CookingStation station)
    {
        var state = State(station);
        if (state == null || station.m_slots == null || !station.m_overCookedItem) return 0;
        int count = 0;
        for (int i = 0; i < station.m_slots.Length; i++)
        {
            string name = state.GetString("slot" + i);
            if (!string.IsNullOrEmpty(name) && Done(station, name)) count++;
        }
        return count;
    }

    internal static bool CanBatch(CookingStation station, bool recheck = false)
    {
        if (!station || !Plugin.CollectionPatchesReady || !Plugin.BuildingAndProductionEnabled.Value) return false;
        if (!recheck && UnityEngine.Time.unscaledTime < nextContractCheck) return contract;
        nextContractCheck = UnityEngine.Time.unscaledTime + 1f;
        try
        {
            var interaction = Harmony.GetPatchInfo(Interact);
            if (interaction?.Transpilers.Any(p => p.owner == Plugin.Id + ".Collection" && p.PatchMethod == Rewriter) != true ||
                !CookingDropReceipt.Available || !CookingSlotIdentity.Installed())
            {
                verifiedGraph = null;
                return contract = false;
            }
            string graph = ProductionExecution.PatchGraph(interaction) + "|" +
                ProductionExecution.PatchGraph(Harmony.GetPatchInfo(CookingDropReceipt.Spawn));
            if (graph != verifiedGraph)
            {
                contract = PatchProcessor.GetCurrentInstructions(Interact).Count(i => i.Calls(Guard)) == 1 &&
                    CookingDropReceipt.RecordsOutputs();
                verifiedGraph = graph;
            }
            return contract;
        }
        catch { verifiedGraph = null; return contract = false; }
    }

    // True indicates we handled the prefix; original grants exactly one native OnInteract entry.
    internal static bool Route(CookingStation station, Humanoid user, ref bool result, out bool original)
    {
        original = false;
        if (!(user is Player player) || player != Player.m_localPlayer) return false;
        var batch = current;
        if (batch != null && ReferenceEquals(batch.Station, station))
        {
            result = false;
            if (batch.Step == Step.Enter && ReferenceEquals(player, batch.Player) && ValidTarget(batch))
            {
                batch.Step = Step.Interact;
                original = true;
            }
            return true;
        }
        if (!ProductionExecution.FillAllRequested() || !station || !station.m_overCookedItem ||
            !ProductionPlanner.HaveDone(station) || !CanBatch(station, true) || !ProductionExecution.Available(station, true) ||
            !ChestAuthority.CanQuery(station)) return false;
        result = false;
        if (ProductionExecution.IsBusy || ChestAuthority.IsBusy || player.IsDead() || player.IsTeleporting()) return true;
        try
        {
            var state = State(station);
            if (state == null) return true;
            var slots = new List<Slot>();
            for (int i = 0; i < station.m_slots.Length; i++)
            {
                string key = "slot" + i;
                string name = state.GetString(key);
                if (string.IsNullOrEmpty(name) || !Done(station, name)) continue;
                slots.Add(new Slot { Index = i, Name = name, Identity = CookingSlotIdentity.Read(state, i),
                    Phase = state.GetInt("slotstatus" + i), Cheated = state.GetBool(ZDOVars.s_cheatedQueued + i),
                    Crafter = state.GetLong(ZDOVars.s_playerID + i), Elapsed = state.GetFloat(key) });
            }
            if (slots.Count == 0) return true;
            batch = new Batch { Player = player, Station = station, State = state, Selection = slots,
                ClickRevision = state.DataRevision, ClickPayload = slots.Any(s => s.Identity <= 0) ? PayloadDigest.Of(state) : default };
            current = batch;
            var ticket = batch;
            ChestAuthority.Acquire(player, Array.Empty<Container>(), granted => Complete(ticket, granted), station, cookingCollection: true);
            result = ReferenceEquals(current, ticket) || ticket.Collected > 0;
        }
        catch (Exception error)
        {
            if (batch != null && ReferenceEquals(batch, current)) Cancel();
            Plugin.Log?.LogWarning("Could not start cooking collection: " + error.GetBaseException().Message);
        }
        return true;
    }

    private static void Complete(Batch batch, bool granted)
    {
        if (!ReferenceEquals(batch, current)) return;
        batch.Step = Step.Between;
        try
        {
            if (!granted || !Valid(batch) || !CanBatch(batch.Station, true) || !ProductionExecution.Available(batch.Station, true)) return;
            bool legacyUnchanged = !batch.ClickPayload.IsEmpty && batch.State.DataRevision == batch.ClickRevision &&
                batch.ClickPayload.Equals(PayloadDigest.Of(batch.State));
            foreach (var slot in batch.Selection)
            {
                if (!Valid(batch)) break;
                if ((!legacyUnchanged && slot.Identity <= 0) || !slot.Matches(batch.State)) continue;
                batch.Target = slot;
                if (!ValidTarget(batch) || !CanSpawn(batch.Station, slot)) break;
                batch.Step = Step.Enter;
                CookingDropReceipt.Begin(batch.Station, slot.Index);
                bool cleared = false;
                try
                {
                    Interact.Invoke(batch.Station, new object[] { batch.Player });
                    cleared = batch.Step == Step.Receiver && ReferenceEquals(State(batch.Station), batch.State) &&
                        string.IsNullOrEmpty(batch.State.GetString("slot" + slot.Index));
                    if (cleared) batch.Collected++;
                }
                finally
                {
                    bool restore = !cleared && batch.Step == Step.Receiver && HasAuthority(batch) && slot.Matches(batch.State);
                    CookingDropReceipt.Finish(restore, batch.Station, slot.Index);
                    batch.Step = Step.Between;
                }
                if (!cleared) break;
            }
        }
        catch (Exception error)
        {
            Plugin.Log?.LogWarning("Cooking collection stopped: " + error.GetBaseException().Message);
        }
        finally { if (ReferenceEquals(batch, current)) current = null; }
    }

    private static bool CanSpawn(CookingStation station, Slot slot)
    {
        var prefab = ObjectDB.instance ? ObjectDB.instance.GetItemPrefab(slot.Name) : null;
        return prefab && prefab.GetComponent<ItemDrop>() && prefab.GetComponent<UnityEngine.Rigidbody>() &&
            (station.m_spawnPoint || station.m_slots[slot.Index]);
    }

    private static bool HasAuthority(Batch batch) => ReferenceEquals(current, batch) && batch.Station &&
        ReferenceEquals(State(batch.Station), batch.State) && batch.State.IsOwner() && ChestAuthority.Ready(batch.Station);

    private static bool Valid(Batch batch) => !batch.Cancelled && batch.Player && batch.Player == Player.m_localPlayer &&
        !batch.Player.IsDead() && !batch.Player.IsTeleporting() && Plugin.BuildingAndProductionEnabled.Value && HasAuthority(batch);

    private static bool ValidTarget(Batch batch)
    {
        if (!Valid(batch) || batch.Target == null || !batch.Target.Matches(batch.State)) return false;
        // Native removal cannot select an index. If another output now comes first,
        // do not send a request that would remove that different slot.
        for (int i = 0; i < batch.Station.m_slots.Length; i++)
        {
            string name = batch.State.GetString("slot" + i);
            if (!string.IsNullOrEmpty(name) && Done(batch.Station, name)) return i == batch.Target.Index;
        }
        return false;
    }

    internal static bool BlocksInsertion(CookingStation station) => current != null && ReferenceEquals(current.Station, station);

    internal static bool AllowRemove(CookingStation station, long sender)
    {
        var state = State(station);
        if (state == null || !state.IsOwner()) return false;
        var batch = current;
        if (batch == null || !ReferenceEquals(batch.Station, station) || batch.Step == Step.Waiting) return true;
        if (batch.Step != Step.Dispatch || sender != ZNet.GetUID() || !ValidTarget(batch)) return false;
        batch.Step = Step.Receiver;
        CookingDropReceipt.Receiving(station, batch.Target.Index);
        return true;
    }

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> ProtectDispatch(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var code in instructions)
        {
            if (code.Calls(Send))
            {
                // Keep the actual OnInteract caller even if a foreign callback
                // replaces its network view before the native RPC is dispatched.
                var caller = new CodeInstruction(OpCodes.Ldarg_0);
                caller.labels.AddRange(code.labels);
                code.labels.Clear();
                caller.blocks.AddRange(code.blocks);
                code.blocks.Clear();
                yield return caller;
                code.opcode = OpCodes.Call;
                code.operand = Guard;
            }
            yield return code;
        }
    }

    private static void Dispatch(ZNetView view, string name, object[] args, CookingStation caller)
    {
        var batch = current;
        if (batch != null && batch.Step != Step.Waiting && name == "RPC_RemoveDoneItem" && ReferenceEquals(caller, batch.Station))
        {
            if (batch.Step != Step.Interact || !view || !ReferenceEquals(view.GetZDO(), batch.State) || !ValidTarget(batch)) return;
            batch.Step = Step.Dispatch;
        }
        view.InvokeRPC(name, args);
    }

    internal static void Cancel()
    {
        nextContractCheck = 0;
        if (current == null) return;
        current.Cancelled = true;
        if (current.Step == Step.Waiting)
        {
            current = null;
            ChestAuthority.Cancel();
        }
    }
}
