using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

internal static class CarriedContainers
{
    private sealed class Binding
    {
        internal string Id;
        internal MethodInfo Data, Get, Read, Save, CanRemove, Removing, SaveItems, SaveInfo;
        internal FieldInfo InventoryField, OpenInfo, OpenInventory, Sealed;
        internal PropertyInfo Key, InfoIndexer;
        internal Type Bag, Forbidden;
        internal bool Quiver;
    }

    private sealed class Carried : ExtraInventory
    {
        internal Binding Binding;
        internal Player Player;
        internal ItemDrop.ItemData Item;
        internal object Data, Container;
        private Dictionary<string, string> savedData;
        internal bool Retired;
        internal override ItemDrop.ItemData Parent => Item;

        internal void Remember() => savedData = new Dictionary<string, string>(Item.m_customData);
        internal bool Bound() => !Retired && Player && Player == Player.m_localPlayer &&
            Player.GetInventory().ContainsItem(Item) && !Player.IsDead() && !Player.IsTeleporting();
        internal override bool Ready() => Bound() && Allowed(Binding, Data, Container) &&
            Item.m_customData.Count == savedData.Count && savedData.All(p => Item.m_customData.TryGetValue(p.Key, out var value) && value == p.Value) &&
            (Binding.OpenInfo == null || !ReferenceEquals(Binding.OpenInfo.GetValue(null), Data) ||
                ReferenceEquals(Binding.OpenInventory.GetValue(null), Inventory));
        internal override bool Allows(ItemDrop.ItemData item) => Ready() &&
            (Binding.CanRemove == null || (bool)Binding.CanRemove.Invoke(Container, new object[] { item }));
        internal override bool BeforeRemove(ItemDrop.ItemData item) => Allows(item) &&
            (Binding.Removing == null || (bool)Binding.Removing.Invoke(Container, new object[] { item }));
        internal override void Save()
        {
            if (!Bound()) throw new InvalidOperationException("The carried container moved before saving.");
            if (Binding.Quiver) Binding.Save.Invoke(null, new object[] { Item });
            else if (Binding.SaveItems != null)
            {
                Binding.SaveItems.Invoke(Container, new object[] { Inventory });
                Binding.SaveInfo.Invoke(Data, Array.Empty<object>());
            }
            else Binding.Save.Invoke(Container, Array.Empty<object>());
            Remember();
            ChestCatalog.Invalidate();
        }
        internal void Changed() => ChestCatalog.Invalidate();
    }

    private static readonly List<Binding> Bindings = new();
    private static readonly Dictionary<ItemDrop.ItemData, Carried> Cached = new();
    private static readonly HashSet<string> Warnings = new();
    private static IReadOnlyList<ExtraInventory> lastRead = Array.Empty<ExtraInventory>();
    private static Player lastPlayer;
    private static long lastRevision = -1;
    private static float refreshAt;
    private static int parentCount;

    internal static void Install()
    {
        Bindings.Clear();
        Bind("org.bepinex.plugins.backpacks", "Backpacks", false);
        Bind("org.bepinex.plugins.jewelcrafting", "Jewelcrafting", false);
        Bind("Azumatt.BowsBeforeHoes", "BowsBeforeHoes", true);
    }

    private static void Bind(string id, string name, bool quiver)
    {
        if (!Chainloader.PluginInfos.TryGetValue(id, out var plugin)) return;
        try
        {
            var assembly = plugin.Instance.GetType().Assembly;
            var binding = new Binding { Id = id, Quiver = quiver };
            if (quiver)
            {
                var api = assembly.GetType(name + ".API", true);
                binding.Read = Required(api, "GetQuiverInventory", typeof(ItemDrop.ItemData));
                binding.Save = Required(api, "SaveQuiver", typeof(ItemDrop.ItemData));
            }
            else
            {
                var container = assembly.GetType(name + ".ItemContainer", true);
                binding.Data = Required(assembly.GetType("ItemDataManager.ItemExtensions", true), "Data", typeof(ItemDrop.ItemData));
                binding.Get = binding.Data.ReturnType.GetMethods().Single(m => m.Name == "Get" && m.IsGenericMethodDefinition &&
                    m.GetParameters().Length == 1).MakeGenericMethod(container);
                binding.Key = container.GetProperty("CustomDataKey") ?? throw new MissingMemberException("CustomDataKey");
                if (name == "Backpacks")
                {
                    binding.InventoryField = AccessTools.Field(container, "Inventory");
                    binding.Save = Required(container, "Save");
                    binding.CanRemove = Required(container, "CanRemoveItem", typeof(ItemDrop.ItemData));
                    binding.Removing = Required(container, "RemoveItem", typeof(ItemDrop.ItemData));
                }
                else
                {
                    binding.Bag = assembly.GetType("Jewelcrafting.ItemBag", true);
                    binding.Forbidden = assembly.GetType("Jewelcrafting.DropChest", true);
                    binding.Sealed = AccessTools.Field(container, "boxSealed");
                    binding.InfoIndexer = binding.Data.ReturnType.GetProperty("Item", new[] { typeof(string) });
                    binding.Read = Required(container, "ReadInventory");
                    binding.SaveItems = Required(container, "SaveSocketsInventory", typeof(Inventory));
                    binding.SaveInfo = Required(binding.Data.ReturnType, "Save");
                    var open = assembly.GetType("Jewelcrafting.GemStones+AddFakeSocketsContainer", true);
                    binding.OpenInfo = AccessTools.Field(open, "openEquipment");
                    binding.OpenInventory = AccessTools.Field(open, "openInventory");
                }
            }
            Bindings.Add(binding);
        }
        catch (Exception error) { Warn(id, error); }
    }

    internal static MethodInfo Required(Type type, string name, params Type[] args) =>
        AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.FullName, name);

    internal static IReadOnlyList<ExtraInventory> Read(Player player)
    {
        if (!player || player != Player.m_localPlayer || Bindings.Count == 0) return Array.Empty<ExtraInventory>();
        if (player == lastPlayer && lastRevision == ChestCatalog.Revision && Time.unscaledTime < refreshAt &&
            parentCount == player.GetInventory().GetAllItems().Count && Cached.Values.All(c => c.Mutating || c.Ready())) return lastRead;
        var result = new List<ExtraInventory>();
        var seen = new HashSet<ItemDrop.ItemData>();
        foreach (var item in player.GetInventory().GetAllItemsInGridOrder())
        foreach (var binding in Bindings)
        {
            try
            {
                object data = binding.Quiver ? null : binding.Data.Invoke(null, new object[] { item });
                object container = data == null ? null : binding.Get.Invoke(data, new object[] { "" });
                if (!binding.Quiver && container == null) continue;
                if (!Allowed(binding, data, container)) continue;
                bool same = Cached.TryGetValue(item, out var previous) && previous.Binding == binding &&
                    ReferenceEquals(previous.Container, container) && ReferenceEquals(previous.Data, data) &&
                    (previous.Mutating || previous.Ready());
                Inventory inventory;
                if (binding.Quiver) inventory = (Inventory)binding.Read.Invoke(null, new object[] { item });
                else if (binding.OpenInfo != null && ReferenceEquals(binding.OpenInfo.GetValue(null), data))
                    inventory = (Inventory)binding.OpenInventory.GetValue(null);
                else if (same) inventory = previous.Inventory;
                else inventory = binding.InventoryField != null ? (Inventory)binding.InventoryField.GetValue(container) :
                    (Inventory)binding.Read.Invoke(container, Array.Empty<object>());
                if (inventory == null) continue;
                if (!same || !ReferenceEquals(previous.Inventory, inventory))
                {
                    Retire(previous);
                    previous = new Carried { Binding = binding, Player = player, Item = item, Data = data, Container = container,
                        Inventory = inventory };
                    previous.Remember();
                    inventory.m_onChanged += previous.Changed;
                    Cached[item] = previous;
                    MaterialSources.Register(previous);
                    ChestCatalog.Invalidate();
                }
                seen.Add(item);
                result.Add(previous);
                break;
            }
            catch (Exception error) { Warn(binding.Id, error); }
        }
        foreach (var item in Cached.Keys.Where(i => !seen.Contains(i)).ToArray())
        {
            Retire(Cached[item]);
            Cached.Remove(item);
            ChestCatalog.Invalidate();
        }
        lastPlayer = player;
        lastRevision = ChestCatalog.Revision;
        refreshAt = Time.unscaledTime + 0.2f;
        parentCount = player.GetInventory().GetAllItems().Count;
        return lastRead = result;
    }

    private static bool Allowed(Binding binding, object data, object container) => binding.Bag == null ||
        binding.Bag.IsInstanceOfType(container) && !binding.Forbidden.IsInstanceOfType(container) &&
        !(bool)binding.Sealed.GetValue(container) && binding.InfoIndexer.GetValue(data, new object[] { "SocketsLock" }) == null &&
        binding.InfoIndexer.GetValue(data, new object[] { "Mirrored Item" }) == null;

    private static void Retire(Carried source)
    {
        if (source == null) return;
        source.Retired = true;
        source.Inventory.m_onChanged -= source.Changed;
    }
    private static void Warn(string id, Exception error)
    {
        if (Warnings.Add(id)) Plugin.Log.LogWarning($"Carried container integration {id} is unavailable. {error.GetBaseException().Message}");
    }
    internal static void Reset()
    {
        foreach (var source in Cached.Values) Retire(source);
        Cached.Clear();
        Warnings.Clear();
        lastRead = Array.Empty<ExtraInventory>();
        lastPlayer = null;
        lastRevision = -1;
    }
}
