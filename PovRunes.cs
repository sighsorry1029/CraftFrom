using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// Materialize the two PoV ledgers only for rune-table or explicit anvil operations.
// Persist deltas against the native, unbounded balance and the exact observed payload.
internal static class PovRunes
{
    private const string Anvil = "RunicCraft.Anvil";
    private static Func<Player, bool> table;
    private static Func<Container, bool> isAnvil, isVault, cache, recovery, open;
    private static Func<string, bool> dust, vaultItem;
    private static Func<Player, List<Container>> anvils, vaults;
    private static Func<Player, Container, List<Container>> around;
    private static StoreType anvilStore, vaultStore;
    private static FieldInfo count, sample, lease, pending, holdUntil;
    private static readonly AccessTools.FieldRef<InventoryGui, Inventory> DragInventory = AccessTools.FieldRefAccess<InventoryGui, Inventory>("m_dragInventory");
    private static ConditionalWeakTable<Container, Ledger> ledgers = new();

    private sealed class StoreType
    {
        internal readonly Type Type;
        internal readonly MethodInfo Read, Copy, Commit, Damaged;
        internal readonly FieldInfo Busy;
        internal readonly string Key;
        internal StoreType(string name, string key)
        {
            Type = PathOfValheiman.Type(name);
            Read = AccessTools.DeclaredMethod(Type, "Read", Type.EmptyTypes);
            Copy = AccessTools.DeclaredMethod(Type, "Copy", Type.EmptyTypes);
            Key = key;
            Commit = AccessTools.DeclaredMethod(Type, "Commit");
            Damaged = AccessTools.PropertyGetter(Type, "Damaged");
            Busy = AccessTools.DeclaredField(Type, "Busy");
            if (Read == null || Copy == null || Commit?.ReturnType != typeof(bool) || Damaged?.ReturnType != typeof(bool) ||
                Busy?.FieldType != typeof(bool) || !typeof(IDictionary).IsAssignableFrom(Copy.ReturnType) ||
                !Commit.GetParameters().Select(p => p.ParameterType).SequenceEqual(key == "pt.anvil.stock.v1" ?
                    new[] { Copy.ReturnType, typeof(string) } : new[] { Copy.ReturnType, typeof(string), typeof(bool) }))
                throw new NotSupportedException("Runic ledger contract changed: " + name);
        }
    }
    private static Harmony patches;
    internal static bool Installed { get; private set; }
    internal static bool DeferredTable(Player p) => !Installed && p && p.GetCurrentCraftingStation() is { } station &&
        (table != null ? table(p) : Utils.GetPrefabName(station.gameObject) == "PT_RuneCarverTable");
    internal static void Install()
    {
        patches = new Harmony(Plugin.Id + ".PoVRunes");
        try { BindStores(); Installed = true; }
        catch (Exception e) { patches.UnpatchSelf(); Plugin.Log.LogWarning("Runic workstations retain PoV payment: " + e.GetBaseException().Message); }
    }
    internal static void Uninstall() { Installed = false; patches?.UnpatchSelf(); Reset(); }
    private static void BindStores()
    {
        table = PathOfValheiman.Bind<Func<Player, bool>>(Anvil, "AtTable");
        isAnvil = PathOfValheiman.Bind<Func<Container, bool>>(Anvil, "Is");
        cache = PathOfValheiman.Bind<Func<Container, bool>>(Anvil, "IsCache");
        open = PathOfValheiman.Bind<Func<Container, bool>>(Anvil, "Open");
        isVault = PathOfValheiman.Bind<Func<Container, bool>>("RuneChest", "Is");
        recovery = PathOfValheiman.Bind<Func<Container, bool>>("RuneChest", "IsRecovery");
        dust = PathOfValheiman.Bind<Func<string, bool>>(Anvil, "IsDust");
        vaultItem = PathOfValheiman.Bind<Func<string, bool>>(Anvil, "InRuneChest");
        anvils = PathOfValheiman.Bind<Func<Player, List<Container>>>(Anvil, "AnvilsNear");
        vaults = PathOfValheiman.Bind<Func<Player, List<Container>>>(Anvil, "RuneChestsNear");
        around = PathOfValheiman.Bind<Func<Player, Container, List<Container>>>(Anvil, "AnvilsAround");
        lease = AccessTools.DeclaredField(PathOfValheiman.Type(Anvil), "leaseFor");
        pending = AccessTools.DeclaredField(PathOfValheiman.Type(Anvil), "pending");
        holdUntil = AccessTools.DeclaredField(PathOfValheiman.Type(Anvil), "holdUntil");
        if (lease?.FieldType != typeof(Container) || pending == null || holdUntil?.FieldType != typeof(float)) throw new NotSupportedException("PoV anvil lease changed.");
        anvilStore = new StoreType(Anvil + "+Store", "pt.anvil.stock.v1");
        vaultStore = new StoreType("RuneChest+Store", "pt.runevault.v1");
        var balance = PathOfValheiman.Type("RuneChest+Balance");
        count = AccessTools.DeclaredField(balance, "Count");
        sample = AccessTools.DeclaredField(balance, "Sample");
        if (count?.FieldType != typeof(BigInteger) || sample?.FieldType != typeof(ItemDrop.ItemData))
            throw new NotSupportedException("Rune vault balance changed.");
        patches.Patch(PathOfValheiman.Method(Anvil + "+Store", "RPC_Claim", typeof(long)),
            prefix: new HarmonyMethod(typeof(PovRunes), nameof(AllowClaim)));
        PovRepair.Install(patches);
    }
    private static bool AllowClaim(Component __instance) =>
        !PathOfValheiman.Active || !ChestAuthority.HasTransactionAuthority(__instance.GetComponent<Container>()) &&
        !ChestAuthority.RequiresProof(__instance.GetComponent<Container>());

    internal static bool Special(Container chest) => PathOfValheiman.Present && chest && (isAnvil?.Invoke(chest) == true || isVault?.Invoke(chest) == true ||
        !Installed && Utils.GetPrefabName(chest.gameObject) is "PT_RunicAnvil" or "PT_RunicAnvilCache" or "PT_RuneVault" or "PT_RuneVaultRecovery");
    internal static bool AtTable(Player p) => Installed && PathOfValheiman.Active && p && table(p);
    internal static bool IsAnvil(Container c) => Installed && c && isAnvil(c);
    internal static bool Open(Container c) => c && open(c);
    internal static bool Access(Container c, UnityEngine.Vector3 position, long actor, float range)
    {
        if (!Installed || !PathOfValheiman.Active || !c.isActiveAndEnabled || actor == 0 || range <= 0 || (c.transform.position - position).sqrMagnitude > range * range) return false;
        bool a = isAnvil(c);
        if (a ? cache(c) : recovery(c)) return false;
        var view = c.GetComponent<ZNetView>();
        if (!view || !view.IsValid()) return false;
        var type = a ? anvilStore : vaultStore;
        var store = c.GetComponent(type.Type);
        if ((bool)type.Busy.GetValue(store) || (bool)type.Damaged.Invoke(store, null)) return false;
        bool localActor = Player.m_localPlayer && Player.m_localPlayer.GetPlayerID() == actor;
        if (!localActor && a && (Open(c) || Time.unscaledTime < (float)holdUntil.GetValue(null) ||
            (Container)lease.GetValue(null) == c && pending.GetValue(null) != null ||
            InventoryGui.instance && DragInventory(InventoryGui.instance) == c.GetInventory())) return false;
        if (!localActor || !view.IsOwner())
        {
            float distance = InventoryGui.instance ? InventoryGui.instance.m_autoCloseDistance : 4f;
            if (Player.GetAllPlayers().Any(other => other && other.GetPlayerID() != actor &&
                (other.transform.position - c.transform.position).sqrMagnitude <= distance * distance)) return false;
        }
        bool ownWindow = a && Player.m_localPlayer && Player.m_localPlayer.GetPlayerID() == actor && Open(c);
        return (!(c.IsInUse() || view.GetZDO().GetInt(ZDOVars.s_inUse) != 0) || ownWindow) &&
            ChestCatalog.AccessFor(c, actor) && ChestCatalog.HasWardAccess(c.transform.position, actor, c);
    }

    internal static IEnumerable<ExtraInventory> Nearby(Player p, Container at = null)
    {
        if (!Installed || !PathOfValheiman.Active || !p || !(ChestCatalog.Range > 0f) || (!at && !AtTable(p))) yield break;
        var candidates = at ? around(p, at).ToArray() : anvils(p).Concat(vaults(p)).Distinct().ToArray();
        foreach (var c in candidates)
        {
            if (!c || !ChestAuthority.CanQuery(c) || !Access(c, p.transform.position, p.GetPlayerID(), ChestCatalog.Range)) continue;
            var ledger = ledgers.GetValue(c, Make);
            if (ledger.Refresh()) yield return ledger;
        }
    }
    private static Ledger Make(Container c)
    {
        var t = isAnvil(c) ? anvilStore : vaultStore;
        var ledger = new Ledger(c, t);
        MaterialSources.Register(ledger);
        return ledger;
    }
    internal static void Reset() { ledgers = new(); PovRepair.Reset(); }

    private sealed class Ledger : ExtraInventory
    {
        private readonly Container chest;
        private readonly StoreType type;
        private readonly Component store;
        private string raw;
        private bool repack;
        private Dictionary<string, int> projected = new();
        internal Ledger(Container c, StoreType t)
        {
            chest = c; type = t; store = c.GetComponent(t.Type);
            Inventory = new Inventory("PoV ledger", null, 1, 1);
        }
        internal override Component Target => chest;
        private ZDO State => chest.GetComponent<ZNetView>().GetZDO();
        private BigInteger Amount(object value) => type == anvilStore ? new BigInteger((long)value) : (BigInteger)count.GetValue(value);
        internal bool Refresh()
        {
            string current = State.GetString(type.Key);
            if (current == raw && (!repack || ChestAuthority.HasTransactionAuthority(chest))) return !Mutating;
            if (Mutating || raw != null && ChestAuthority.HasTransactionAuthority(chest)) return false;
            repack = false;
            var book = (IDictionary)type.Read.Invoke(store, null);
            if ((bool)type.Damaged.Invoke(store, null)) return false;
            var stacks = Inventory.GetAllItems();
            stacks.Clear();
            projected.Clear();
            foreach (DictionaryEntry entry in book)
            {
                var id = (string)entry.Key;
                if (!(type == anvilStore ? dust(id) : vaultItem(id))) continue;
                var prefab = ObjectDB.instance?.GetItemPrefab(id);
                if (!prefab || !(Amount(entry.Value) > 0)) continue;
                var item = (type == vaultStore ? sample.GetValue(entry.Value) as ItemDrop.ItemData : null)?.Clone() ??
                    prefab.GetComponent<ItemDrop>().m_itemData.Clone();
                item.m_dropPrefab = prefab;
                if (type == anvilStore) item.m_worldLevel = (byte)Game.m_worldLevel;
                item.m_stack = (int)BigInteger.Min(int.MaxValue, Amount(entry.Value));
                item.m_gridPos = new Vector2i(stacks.Count, 0);
                stacks.Add(item);
                projected[id] = item.m_stack;
            }
            raw = current;
            return true;
        }
        internal override bool Ready() => chest && ChestAuthority.Ready(chest) && raw == State.GetString(type.Key);
        internal override void Save()
        {
            if (!ChestAuthority.HasTransactionAuthority(chest) || State.GetString(type.Key) != raw ||
                (bool)type.Busy.GetValue(store) || (bool)type.Damaged.Invoke(store, null))
                throw new InvalidOperationException("Runic ledger changed before commit.");
            var next = Inventory.GetAllItems().ToDictionary(i => i.m_dropPrefab.name, i => i.m_stack);
            type.Busy.SetValue(store, true);
            try
            {
                var book = (IDictionary)type.Copy.Invoke(store, null);
                foreach (var id in projected.Keys.Union(next.Keys))
                {
                    projected.TryGetValue(id, out int before);
                    next.TryGetValue(id, out int after);
                    if (before == after) continue;
                    object entry = book[id];
                    BigInteger updated = (entry == null ? BigInteger.Zero : Amount(entry)) + ((long)after - before);
                    if (updated >= int.MaxValue || before == int.MaxValue) repack = true;
                    if (updated < 0 || type == vaultStore && entry == null) throw new InvalidOperationException("Invalid runic balance.");
                    if (type == anvilStore) book[id] = (long)updated;
                    else count.SetValue(entry, updated);
                }
                var args = type == anvilStore ? new object[] { book, raw } : new object[] { book, raw, true };
                if (!(bool)type.Commit.Invoke(store, args)) throw new InvalidOperationException("PoV rejected the runic ledger update.");
                projected = next;
                raw = State.GetString(type.Key);
                ChestCatalog.Invalidate();
            }
            finally { type.Busy.SetValue(store, false); }
        }
    }
}
