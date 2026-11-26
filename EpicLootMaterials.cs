using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// EpicLoot's provider callbacks are synchronous and swallow payment failures.
// Keep its equipment/provider lists intact and wrap only verified table actions.
internal static class EpicLootMaterials
{
    private static readonly HashSet<string> Panels = new(StringComparer.Ordinal)
        { "EnchantUI", "AugmentUI", "DisenchantUI", "ConvertUI", "SacrificeUI", "RuneUI" };
    private static readonly Dictionary<Type, FieldInfo[]> Options = new();
    private static readonly Dictionary<Type, FieldInfo> Costs = new();
    private static Harmony patches;
    private static Type panelBase;
    private static FieldInfo stash, available, uiRoot, providers;
    private static PropertyInfo uiInstance, sourceTable;
    private static MethodInfo stashItems, selected, cancel, magicGet, magicLoad;
    private static MethodInfo getItem, getElement, getListElement;
    private static FieldInfo listContainer;
    private static ConditionalWeakTable<ItemDrop.ItemData, ItemDrop.ItemData.SharedData> originalShared;
    private static object pending;
    private static Transaction active;
    private static int readDepth;
    private static bool enterOriginal;
    internal static bool Installed { get; private set; }

    internal static void Install()
    {
        if (!Chainloader.PluginInfos.TryGetValue("randyknapp.mods.epicloot", out var plugin)) return;
        try
        {
            var assembly = plugin.Instance.GetType().Assembly;
            Type Type(string name) => assembly.GetType(name, true);
            var management = Type("EpicLoot_UnityLib.InventoryManagement");
            var api = Type("EpicLoot.API");
            providers = AccessTools.Field(api, "AnyInventoryProviders") ?? throw new MissingMemberException("AnyInventoryProviders");
            stash = AccessTools.Field(management, "ActiveStash");
            stashItems = CarriedContainers.Required(stash.FieldType, "GetSnapshotItems");
            panelBase = Type("EpicLoot_UnityLib.EnchantingTableUIPanelBase");
            available = AccessTools.Field(panelBase, "AvailableItems");
            selected = available.FieldType.GetMethod("GetSelectedItems").MakeGenericMethod(typeof(object));
            getElement = CarriedContainers.Required(available.FieldType, "GetElement", typeof(int));
            listContainer = AccessTools.Field(available.FieldType, "ListContainer");
            getListElement = CarriedContainers.Required(Type("EpicLoot_UnityLib.MultiSelectItemListElement"), "GetListElement");
            getItem = CarriedContainers.Required(Type("EpicLoot_UnityLib.IListElement"), "GetItem");
            cancel = CarriedContainers.Required(panelBase, "Cancel");
            var ui = Type("EpicLoot_UnityLib.EnchantingTableUI");
            uiInstance = ui.GetProperty("instance") ?? throw new MissingMemberException("EnchantingTableUI.instance");
            uiRoot = AccessTools.Field(ui, "Root");
            sourceTable = ui.GetProperty("SourceTable");
            var indestructible = Type("EpicLoot.MagicItemEffects.Indestructible");
            originalShared = (ConditionalWeakTable<ItemDrop.ItemData, ItemDrop.ItemData.SharedData>)
                AccessTools.Field(indestructible, "originalShared").GetValue(null);
            magicGet = CarriedContainers.Required(Type("EpicLoot.MagicItemData"), "GetOrCreate", typeof(ItemDrop.ItemData));
            magicLoad = CarriedContainers.Required(magicGet.ReturnType, "Load");
            patches = new Harmony(Plugin.Id + ".EpicLoot");
            Patch(CarriedContainers.Required(management, "CountItem", typeof(string)), null, nameof(CountName));
            Patch(CarriedContainers.Required(management, "CountProviderItem", typeof(ItemDrop.ItemData)), null, nameof(CountItem));
            Patch(CarriedContainers.Required(management, "RemoveItem", typeof(string), typeof(int)), nameof(Remove));
            Patch(CarriedContainers.Required(management, "RemoveExactItem", typeof(ItemDrop.ItemData), typeof(int)), nameof(RemoveExact));
            Patch(CarriedContainers.Required(management, "GiveItem", typeof(ItemDrop.ItemData), typeof(bool)), nameof(Give));
            foreach (string name in Panels)
            {
                var panel = Type("EpicLoot_UnityLib." + name);
                Patch(CarriedContainers.Required(panel, "DoMainAction"), nameof(ActionPrefix));
                Costs[panel] = panel.GetField("CostList") ?? throw new MissingFieldException(name, "CostList");
                Options[panel] = new[] { "_rarity", "_augmentIndex", "_sacrificeMode", "_mode", "_runeAction", "_selectedRarity", "_selectedEnchantmentIndex", "_selectedItem" }
                    .Select(n => panel.GetField(n, BindingFlags.Instance | BindingFlags.NonPublic)).Where(f => f != null).ToArray();
            }
            foreach (var pair in new[] { ("EnchantUI", "OnRarityChanged"), ("AugmentUI", "OnAugmentIndexChanged"),
                         ("DisenchantUI", "OnSelectedItemsChanged"), ("ConvertUI", "OnSelectedItemsChanged"),
                         ("SacrificeUI", "LocalPlayerCanAffordIdentifyCost"), ("RuneUI", "LocalPlayerCanAffordRuneCost"),
                         ("MultiSelectItemListElement", "SetItem"), ("MultiSelectItemListElement", "Refresh") })
                Scope(AccessTools.DeclaredMethod(Type("EpicLoot_UnityLib." + pair.Item1), pair.Item2) ?? throw new MissingMethodException(pair.Item2));
            Scope(AccessTools.DeclaredMethod(Type("EpicLoot.CraftingV2.EnchantingUIController"), "GetConversionRecipes"));
            Installed = true;
            Plugin.Log.LogInfo("EpicLoot table material compatibility installed (native equipment and stash/provider paths retained).");
        }
        catch (Exception error)
        {
            patches?.UnpatchSelf();
            Plugin.Log.LogWarning($"EpicLoot material compatibility is unavailable. {error.GetBaseException().Message}");
        }
    }
    private static Dictionary<string, int> DisplayedCosts(Component panel)
    {
        var costs = new Dictionary<string, int>(StringComparer.Ordinal);
        var list = Costs[panel.GetType()].GetValue(panel);
        var root = (Transform)listContainer.GetValue(list);
        for (int i = 0; i < root.childCount; ++i)
        {
            if (!root.GetChild(i).gameObject.activeSelf) continue;
            var element = getElement.Invoke(list, new object[] { i });
            var value = getListElement.Invoke(element, null);
            var item = (ItemDrop.ItemData)getItem.Invoke(value, null);
            if (item == null || item.m_stack <= 0) continue;
            costs.TryGetValue(item.m_shared.m_name, out int previous);
            costs[item.m_shared.m_name] = checked(previous + item.m_stack);
        }
        return costs;
    }
    private static void Patch(MethodInfo method, string prefix = null, string postfix = null) => patches.Patch(method,
        prefix: prefix == null ? null : new HarmonyMethod(typeof(EpicLootMaterials), prefix) { priority = Priority.First },
        postfix: postfix == null ? null : new HarmonyMethod(typeof(EpicLootMaterials), postfix));
    private static void Scope(MethodInfo method) => patches.Patch(method,
        prefix: new HarmonyMethod(typeof(EpicLootMaterials), nameof(ReadPrefix)),
        finalizer: new HarmonyMethod(typeof(EpicLootMaterials), nameof(ReadFinally)));
    private static bool CanShare()
    {
        if (!Installed || !Plugin.PatchesReady || !Player.m_localPlayer || Player.m_localPlayer.IsDead() || Player.m_localPlayer.IsTeleporting()) return false;
        // Native stash debits are asynchronous; other providers can have the same
        // property. Never advertise materials that require mixing those ledgers.
        if ((bool)providers.GetValue(null)) return false;
        var current = stash.GetValue(null);
        return current == null || !((IEnumerable)stashItems.Invoke(current, null)).Cast<ItemDrop.ItemData>().Any(i => i != null && i.m_stack > 0);
    }
    private static void ReadPrefix(object __instance, out bool __state)
    {
        __state = false;
        if (__instance is Component component)
        {
            var panel = panelBase.IsInstanceOfType(component) ? component : component.GetComponentInParent(panelBase);
            if (!panel || !Panels.Contains(panel.GetType().Name) || !SupportsSelection(panel)) return;
        }
        if (!CanShare()) return;
        ++readDepth;
        __state = true;
    }
    private static void ReadFinally(bool __state) { if (__state) --readDepth; }
    private static bool SupportsSelection(Component panel)
    {
        var list = available.GetValue(panel);
        if (list == null) return false;
        foreach (Tuple<object, int> entry in (IEnumerable)selected.Invoke(list, null))
        {
            if (entry.Item1.GetType().Name != "InventoryItemListElement") continue;
            var item = (ItemDrop.ItemData)getItem.Invoke(entry.Item1, null);
            if (item != null && Player.m_localPlayer && Player.m_localPlayer.IsItemEquiped(item)) return false;
        }
        return true;
    }
    private static (Inventory Inventory, Container Chest)[] Sources(Player player) => MaterialSources.Read(player,
        ChestCatalog.Nearby(player), player.transform.position).ToArray();
    private static bool Eligible((Inventory Inventory, Container Chest) source, ItemDrop.ItemData item) =>
        item != null && item.m_shared != null && item.m_stack > 0 && item.m_worldLevel >= Game.m_worldLevel &&
        MaterialSources.Allows(source.Inventory, item) && (!MaterialSources.IsWorld(source.Inventory, source.Chest) ||
            Player.m_localPlayer.IsKnownMaterial(item.m_shared.m_name));
    private static int Extra(string name)
    {
        if (active == null && (readDepth == 0 || !CanShare())) return 0;
        var player = Player.m_localPlayer;
        long count = 0;
        foreach (var source in active?.Sources ?? Sources(player))
            if (source.Inventory != player.GetInventory())
                foreach (var item in source.Inventory.GetAllItems())
                    if (Eligible(source, item) && item.m_shared.m_name == name) count += item.m_stack;
        return (int)Math.Min(int.MaxValue, count);
    }
    private static void CountName(string item, ref int __result) => __result = (int)Math.Min(int.MaxValue, (long)__result + Extra(item));
    private static void CountItem(ItemDrop.ItemData item, ref int __result) => CountName(item.m_shared.m_name, ref __result);

    private sealed class Selection
    {
        internal readonly List<object> Values = new();
        internal Selection(Component panel)
        {
            foreach (var field in Options[panel.GetType()]) Values.Add(field.GetValue(panel));
            foreach (string name in new[] { "AvailableItems", "AvailableRunes" })
            {
                var field = panel.GetType().GetField(name);
                var list = field?.GetValue(panel);
                if (list == null) continue;
                foreach (Tuple<object, int> entry in (IEnumerable)selected.Invoke(list, null))
                {
                    Values.Add(entry.Item1); Values.Add(entry.Item2);
                    var item = entry.Item1.GetType().GetMethod("GetItem")?.Invoke(entry.Item1, null) as ItemDrop.ItemData;
                    if (item != null) { Values.Add(item); Values.Add(item.m_stack); Values.Add(string.Join(";", item.m_customData.OrderBy(p => p.Key).Select(p => p.Key + "=" + p.Value))); }
                }
            }
            var identify = panel.GetType().GetField("IdentifyStyle")?.GetValue(panel);
            if (identify != null) Values.Add(identify.GetType().GetProperty("value")?.GetValue(identify));
        }
        internal bool Matches(Component panel) => Values.SequenceEqual(new Selection(panel).Values);
    }
    private static bool ActionPrefix(Component __instance, MethodBase __originalMethod)
    {
        if (active != null) { bool enter = enterOriginal; enterOriginal = false; return enter; }
        if (!CanShare() || !SupportsSelection(__instance)) return true;
        if (pending != null || ChestAuthority.IsBusy) return false;
        var player = Player.m_localPlayer;
        var panel = __instance;
        if (player.NoCostCheat() || panel.GetType().Name == "SacrificeUI" &&
            Convert.ToInt32(Options[panel.GetType()].Single(f => f.Name == "_sacrificeMode").GetValue(panel)) == 0) return true;
        // Reserve the displayed cost, then let the original action recompute and
        // validate its real cost after acquisition. This avoids copying EpicLoot's
        // pricing/discount policy and keeps bag-only actions completely native.
        var costs = DisplayedCosts(panel);
        var missing = costs.ToDictionary(p => p.Key, p => Math.Max(0, p.Value - player.GetInventory().CountItems(p.Key, -1, true)));
        if (missing.Values.All(n => n == 0)) return true;
        var sources = Sources(player).Where(s =>
        {
            if (s.Inventory == player.GetInventory()) return true;
            bool used = false;
            foreach (var item in s.Inventory.GetAllItems())
                if (Eligible(s, item) && missing.TryGetValue(item.m_shared.m_name, out int amount) && amount > 0)
                { missing[item.m_shared.m_name] = Math.Max(0, amount - item.m_stack); used = true; }
            return used;
        }).ToArray();
        if (missing.Values.Any(n => n > 0)) { cancel.Invoke(panel, null); return false; }
        var ui = uiInstance.GetValue(null);
        var table = sourceTable.GetValue(ui) as Component;
        var selection = new Selection(panel);
        object ticket = pending = new object();
        ChestAuthority.Acquire(player, sources.Where(s => s.Chest).Select(s => s.Chest).Distinct().ToArray(), granted =>
        {
            if (pending != ticket) return;
            pending = null;
            if (!granted || !CanShare() || !panel || !SupportsSelection(panel) || !(panel is Behaviour behaviour) || !behaviour.isActiveAndEnabled ||
                !ReferenceEquals(uiInstance.GetValue(null), ui) || !(uiRoot.GetValue(ui) as GameObject).activeInHierarchy ||
                sourceTable.GetValue(ui) as Component != table || !selection.Matches(panel))
            { if (panel) cancel.Invoke(panel, null); return; }
            // The ownership callback runs with all claimed sources locked. Re-read
            // inventory objects after the owner has supplied its current payload.
            var current = Sources(player).Where(s => sources.Any(old => old.Inventory == s.Inventory || old.Chest && old.Chest == s.Chest)).ToArray();
            var dialogs = panel.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(GameObject) && f.Name.EndsWith("Dialog", StringComparison.Ordinal))
                .ToDictionary(f => f, f => f.GetValue(panel));
            bool success = false;
            try { success = Execute(player, current, () => { enterOriginal = true; ((MethodInfo)__originalMethod).Invoke(panel, null); }); }
            finally
            {
                if (!success) foreach (var pair in dialogs)
                    if (!ReferenceEquals(pair.Key.GetValue(panel), pair.Value))
                    {
                        var created = pair.Key.GetValue(panel) as GameObject;
                        if (created) { created.SetActive(false); UnityEngine.Object.Destroy(created); }
                        pair.Key.SetValue(panel, null);
                    }
                if (!success) cancel.Invoke(panel, null);
            }
        }, inventories: sources.Select(s => s.Inventory));
        return false;
    }

    private sealed class Transaction
    {
        internal (Inventory Inventory, Container Chest)[] Sources;
        internal readonly List<ItemDrop.ItemData> Outputs = new();
    }
    internal static bool Execute(Player player, (Inventory Inventory, Container Chest)[] sources, Action action)
    {
        if (active != null) throw new InvalidOperationException("Nested EpicLoot transaction.");
        var snapshots = MaterialSources.Snapshots(sources.Select(s => s.Inventory), player);
        var equipment = player.GetInventory().GetAllItems().ToArray();
        var shared = equipment.ToDictionary(i => i, i => originalShared.TryGetValue(i, out var value) ? value : null);
        active = new Transaction { Sources = sources };
        try
        {
            action();
            foreach (var source in sources)
                if (!MaterialSources.Ready(source.Inventory, source.Chest)) throw new InvalidOperationException("EpicLoot material access changed.");
            // Stage every reward in an isolated inventory first. A failed action
            // never leaves world drops behind; shared actions require bag space.
            var bag = player.GetInventory();
            var staging = new Inventory("CraftFrom EpicLoot rewards", null, bag.GetWidth(), bag.GetHeight());
            foreach (var item in bag.GetAllItems()) staging.GetAllItems().Add(item.Clone());
            foreach (var item in active.Outputs)
                if (!staging.AddItem(item.Clone())) throw new InvalidOperationException("Make room in the inventory for the EpicLoot rewards.");
            foreach (var item in active.Outputs)
                if (!bag.AddItem(item.Clone())) throw new InvalidOperationException("EpicLoot reward insertion failed.");
            return true;
        }
        catch (Exception error)
        {
            InventorySnapshot.RestoreAll(snapshots);
            foreach (var source in sources.Where(s => s.Chest)) ChestAuthority.Persist(source.Chest);
            foreach (var item in equipment)
            {
                originalShared.Remove(item);
                if (shared[item] != null) originalShared.Add(item, shared[item]);
                magicLoad.Invoke(magicGet.Invoke(null, new object[] { item }), null);
            }
            Plugin.Log.LogWarning($"EpicLoot material action restored: {error.GetBaseException().Message}");
            player.Message(MessageHud.MessageType.Center, "$msg_missingrequirement");
            return false;
        }
        finally { active = null; enterOriginal = false; ChestCatalog.Invalidate(); }
    }
    private static bool Remove(string item, int amount, ref int __result)
    {
        if (active == null) return true;
        int remaining = amount;
        foreach (var source in active.Sources)
        {
            foreach (var stack in source.Inventory.GetAllItemsInGridOrder())
            {
                if (remaining <= 0) break;
                if (!Eligible(source, stack) || stack.m_shared.m_name != item) continue;
                int take = Math.Min(remaining, stack.m_stack);
                if (!MaterialSources.Ready(source.Inventory, source.Chest) || !MaterialSources.Remove(source.Inventory, stack, take))
                    throw new InvalidOperationException("EpicLoot material payment changed.");
                if (source.Chest) ChestAuthority.Persist(source.Chest);
                remaining -= take;
            }
            if (remaining <= 0) break;
        }
        if (amount < 0 || remaining != 0) throw new InvalidOperationException("EpicLoot material payment was incomplete.");
        __result = amount;
        return false;
    }
    private static bool RemoveExact(ItemDrop.ItemData item, int amount, ref int __result)
    {
        if (active == null) return true;
        if (!Player.m_localPlayer.GetInventory().ContainsItem(item) || !MaterialSources.Remove(Player.m_localPlayer.GetInventory(), item, amount))
            throw new InvalidOperationException("The selected EpicLoot item is no longer in the inventory.");
        __result = amount;
        return false;
    }
    private static bool Give(ItemDrop.ItemData item, bool announce, ref bool __result)
    {
        if (active == null) return true;
        if (item == null || item.m_stack <= 0 || item.m_shared.m_maxStackSize <= 0) throw new InvalidOperationException("Invalid EpicLoot reward.");
        int remaining = item.m_stack;
        while (remaining > 0)
        {
            var copy = item.Clone();
            copy.m_stack = Math.Min(remaining, copy.m_shared.m_maxStackSize);
            active.Outputs.Add(copy);
            remaining -= copy.m_stack;
        }
        item.m_stack = 0;
        __result = true;
        return false;
    }
    internal static void Reset() { pending = null; }
    internal static void Uninstall() { Reset(); patches?.UnpatchSelf(); Installed = false; }
}
