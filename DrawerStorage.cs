using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

internal static class DrawerStorage
{
    internal sealed class Drawer : ExtraInventory
    {
        internal Component Component;
        internal ZDOID Id;
        internal string Prefab;
        internal int Amount, Quality;
        internal override Component Target => Component;
        internal override bool Ready() => Component && ChestAuthority.Ready(Component);
        internal override void Save()
        {
            if (!Component || !ChestAuthority.HasTransactionAuthority(Component))
                throw new InvalidOperationException("Drawer ownership changed before saving.");
            var view = View(Component);
            var state = view.GetZDO();
            if (state.GetString("Prefab") != Prefab || state.GetInt("Quality", 1) != Quality || state.GetInt("Amount") != Amount)
                throw new InvalidOperationException("Drawer contents changed before saving.");
            var items = Inventory.GetAllItems();
            if (items.Count > 1 || items.Any(i => !i.m_dropPrefab || i.m_dropPrefab.name != Prefab || i.m_quality != Quality || i.m_stack < 0))
                throw new InvalidOperationException("Drawer projection contains an unsupported item.");
            int remaining = items.Count == 0 ? 0 : items[0].m_stack;
            state.Set("Amount", remaining);
            Amount = remaining;
            if (!ChestAuthority.HasTransactionAuthority(Component) || state.GetInt("Amount") != remaining)
                throw new InvalidOperationException("Drawer did not persist its exact quantity.");
            // The native receiver updates presentation without changing storage.
            view.InvokeRPC(ZNetView.Everybody, "UpdateIcon", Prefab, remaining, Quality);
            ChestCatalog.Invalidate();
        }
        internal bool Refresh()
        {
            var view = View(Component);
            if (!view || !view.IsValid() || view.GetZDO().m_uid != Id) return false;
            var state = view.GetZDO();
            string prefab = state.GetString("Prefab");
            int amount = state.GetInt("Amount"), quality = state.GetInt("Quality", 1);
            if (amount < 0 || quality < 1) return false;
            if (Prefab == prefab && Amount == amount && Quality == quality) return true;
            if (Mutating || ChestAuthority.HasTransactionAuthority(Component)) return false;
            var original = ObjectDB.instance ? ObjectDB.instance.GetItemPrefab(prefab) : null;
            if (amount > 0 && (!original || !original.GetComponent<ItemDrop>())) return false;
            Inventory.GetAllItems().Clear();
            if (amount > 0)
            {
                var item = original.GetComponent<ItemDrop>().m_itemData.Clone();
                item.m_dropPrefab = original;
                item.m_stack = amount;
                item.m_quality = quality;
                item.m_worldLevel = (byte)Game.m_worldLevel;
                item.m_gridPos = new Vector2i(0, 0);
                Inventory.GetAllItems().Add(item);
            }
            Prefab = prefab; Amount = amount; Quality = quality;
            ChestCatalog.Invalidate();
            return true;
        }
    }

    private static Type type;
    private static FieldInfo all;
    private static PropertyInfo itemValid;
    private static Harmony patches;
    private static readonly HashSet<(long Sender, long Message, ZDOID Drawer)> Deposits = new();
    [ThreadStatic] private static ZRoutedRpc.RoutedRPCData envelope;
    private static readonly Dictionary<Component, Drawer> Sources = new();
    internal static bool IsDrawer(Component component) => component && type != null && component.GetType() == type;
    internal static Component Find(GameObject instance) => instance && type != null ? instance.GetComponent(type) : null;
    internal static ZNetView View(Component component) => IsDrawer(component) ? component.GetComponent<ZNetView>() : null;

    internal static void Install()
    {
        if (!Chainloader.PluginInfos.TryGetValue("kg.ItemDrawers", out var plugin)) return;
        try
        {
            type = plugin.Instance.GetType().Assembly.GetType("kg_ItemDrawers.DrawerComponent", true);
            all = AccessTools.Field(type, "AllDrawers") ?? throw new MissingFieldException("AllDrawers");
            itemValid = AccessTools.Property(type, "ItemValid") ?? throw new MissingMemberException("ItemValid");
            patches = new Harmony(Plugin.Id + ".Drawers");
            foreach (string name in new[] { "RPC_ForceRemove", "RPC_WithdrawItem_Request", "RPC_ApplyOptions", "Repeat" })
                patches.Patch(AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name),
                    prefix: new HarmonyMethod(typeof(DrawerStorage), nameof(MayWrite)) { priority = Priority.First });
            patches.Patch(CarriedContainers.Required(type, "RPC_AddItem", typeof(long), typeof(string), typeof(int), typeof(int)),
                prefix: new HarmonyMethod(typeof(DrawerStorage), nameof(Deposit)) { priority = Priority.First });
            foreach (string name in new[] { "Interact", "UseItem" })
                patches.Patch(AccessTools.DeclaredMethod(type, name), prefix: new HarmonyMethod(typeof(DrawerStorage), nameof(Interact)) { priority = Priority.First });
            patches.Patch(CarriedContainers.Required(typeof(ZNetView), "HandleRoutedRPC", typeof(ZRoutedRpc.RoutedRPCData)),
                prefix: new HarmonyMethod(typeof(DrawerStorage), nameof(Envelope)),
                finalizer: new HarmonyMethod(typeof(DrawerStorage), nameof(EndEnvelope)));
            patches.Patch(AccessTools.DeclaredMethod(type, "OnDestroy"),
                prefix: new HarmonyMethod(typeof(DrawerStorage), nameof(Destroyed)));
        }
        catch (Exception error)
        {
            patches?.UnpatchSelf();
            type = null;
            Plugin.Log.LogWarning($"ItemDrawers integration is unavailable. {error.GetBaseException().Message}");
        }
    }
    private static void Envelope(ZRoutedRpc.RoutedRPCData rpcData, out ZRoutedRpc.RoutedRPCData __state)
    { __state = envelope; envelope = rpcData; }
    private static void EndEnvelope(ZRoutedRpc.RoutedRPCData __state) => envelope = __state;
    private static bool Interact(Component __instance, ref bool __result)
    {
        if (!ChestAuthority.RequiresProof(__instance) && !ChestAuthority.HasTransactionAuthority(__instance)) return true;
        __result = false;
        return false;
    }
    private static bool Deposit(Component __instance, long sender, string prefab, int amount, int quality)
    {
        var view = View(__instance);
        if (!view || !view.IsValid()) return false;
        var state = view.GetZDO();
        bool routed = envelope != null && envelope.m_methodHash == "AddItem_Request".GetStableHashCode() &&
            envelope.m_senderPeerID == sender && envelope.m_targetPeerID == ZNet.GetUID() && envelope.m_targetZDO == state.m_uid;
        if (routed && !Deposits.Add((sender, envelope.m_msgID, state.m_uid))) return false;
        bool compatible = !(bool)itemValid.GetValue(__instance) || state.GetString("Prefab") == prefab && state.GetInt("Quality", 1) == Math.Max(1, quality);
        if (MayWrite(__instance) && compatible && amount > 0 && (long)state.GetInt("Amount") + amount <= int.MaxValue) return true;
        // The native sender has already paid before dispatch. A late delivery to
        // the previous owner must return its input, once per original envelope.
        // Direct calls/broadcasts have no unique addressed receipt and cannot refund.
        if (routed && amount > 0 && quality > 0 && ObjectDB.instance && ObjectDB.instance.GetItemPrefab(prefab))
            view.InvokeRPC(sender, "AddItem_Player", prefab, amount, quality);
        return false;
    }
    private static bool MayWrite(Component __instance)
    {
        var view = View(__instance);
        return view && view.IsValid() && view.GetZDO().IsOwner() && !ChestAuthority.RequiresProof(__instance) &&
            !ChestAuthority.HasTransactionAuthority(__instance);
    }
    private static void Destroyed(Component __instance)
    {
        Sources.Remove(__instance);
        ChestCatalog.Invalidate();
    }
    internal static bool CanUse(Component component, Vector3 position, long actor, float range)
    {
        var view = View(component);
        return component is Behaviour behaviour && behaviour.isActiveAndEnabled && view && view.IsValid() &&
            actor != 0 && range > 0 && view.GetZDO().GetLong(ZDOVars.s_creator) != 0 &&
            (component.transform.position - position).sqrMagnitude <= range * range &&
            ChestCatalog.HasWardAccess(component.transform.position, actor, component);
    }
    internal static bool Refresh(Component component)
    {
        if (!IsDrawer(component)) return false;
        if (!Sources.TryGetValue(component, out var drawer))
        {
            var view = View(component);
            if (!view || !view.IsValid()) return false;
            drawer = new Drawer { Component = component, Id = view.GetZDO().m_uid,
                Inventory = new Inventory("CraftFrom drawer", null, 1, 1), Amount = -1 };
            Sources.Add(component, drawer);
            MaterialSources.Register(drawer);
        }
        return drawer.Refresh();
    }
    internal static IReadOnlyList<ExtraInventory> RefreshNearby(Player player, bool collectSources)
    {
        if (type == null || !player) return Array.Empty<ExtraInventory>();
        List<ExtraInventory> result = null;
        foreach (Component component in (IEnumerable)all.GetValue(null))
        {
            if (!CanUse(component, player.transform.position, player.GetPlayerID(), ChestCatalog.Range) ||
                !ChestAuthority.CanQuery(component) || !Refresh(component)) continue;
            if (collectSources)
            {
                result ??= new List<ExtraInventory>();
                result.Add(Sources[component]);
            }
        }
        return result == null ? Array.Empty<ExtraInventory>() : result;
    }
    internal static void Reset() { Sources.Clear(); Deposits.Clear(); }
    internal static void Uninstall()
    {
        patches?.UnpatchSelf();
        Reset();
    }
}
