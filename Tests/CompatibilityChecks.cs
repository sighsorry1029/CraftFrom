using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;
using F = CraftFrom.Tests.MaterialApiChecks.Fixture;
using Result = CraftFrom.Tests.MaterialApiChecks.Result;

namespace CraftFrom.Tests;

internal static class CompatibilityChecks
{
    internal static IEnumerable<(string Name, Func<F, IEnumerator> Test)> Cases()
    {
        foreach (var entry in new[] { ("org.bepinex.plugins.backpacks", "Backpacks", "bp_explorer", "Wood"),
                     ("Azumatt.BowsBeforeHoes", "BowsBeforeHoes", "BBH_Leather_Quiver", "ArrowWood"),
                     ("org.bepinex.plugins.jewelcrafting", "Jewelcrafting", "JC_Gem_Bag", "") })
            if (Chainloader.PluginInfos.ContainsKey(entry.Item1))
                yield return (entry.Item2 + "NativeSaveRollback", f => Carrier(f, entry.Item1, entry.Item2, entry.Item3, entry.Item4));
        if (Chainloader.PluginInfos.ContainsKey("kg.ItemDrawers")) yield return ("KGDrawerDebitAndReentry", Drawer);
        if (Chainloader.PluginInfos.ContainsKey("sighsorry.TrollingFishing")) yield return ("FishingRodMaterialUseAndRollback", FishingRod);
        if (Chainloader.PluginInfos.ContainsKey("Azumatt.WardIsLove")) yield return ("WardIsLovePermissions", Ward);
        if (Chainloader.PluginInfos.ContainsKey("randyknapp.mods.epicloot")) yield return ("EpicLootExactPaymentRewardsRollback", EpicLoot);
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private static IEnumerator FishingRod(F f)
    {
        var type = Chainloader.PluginInfos["sighsorry.TrollingFishing"].Instance.GetType().Assembly.GetType("TrollingFishing.FishingOverrideSystem", true);
        var rod = f.Add(f.Bag, "FishingRod", 1);
        var temporary = new Inventory("seed", null, 2, 1);
        var bait = f.Add(temporary, "FishingBait", 3);
        var store = AccessTools.DeclaredMethod(type, "SaveFishingRodBagStoredItems");
        store.Invoke(null, new object[] { rod, new List<ItemDrop.ItemData> { bait }, null });
        int Stock() => API.GetAvailableMaterialCount(f.Player, "FishingBait", null);
        Check(Stock() == 3, "Closed fishing rod stock was not counted");
        var result = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "FishingBait" }, new[] { 1 }, 2, null, () => true,
            (n, commit) => { if (n == 0) commit(); }, n => { }, result.Complete));
        yield return result.Wait();
        Check(result.Units == 1 && Stock() == 2, "Fishing rod did not retain the paid unit and roll back the unpaid unit");
        var saved = new ZPackage();
        f.Bag.Save(saved);
        f.Bag.RemoveAll();
        Check(Stock() == 0, "Unequipped and removed fishing rod remained visible");
        saved.SetPos(0); f.Bag.Load(saved);
        Check(Stock() == 2, "Rod item lost its serialized bait count after reload");
        rod = f.Bag.GetAllItems().Single(i => i.m_dropPrefab.name == "FishingRod");
        var conflict = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "FishingBait" }, new[] { 1 }, 1, null, () => true,
            (_, __) =>
            {
                bait.m_stack = 7;
                store.Invoke(null, new object[] { rod, new List<ItemDrop.ItemData> { bait }, null });
            }, _ => { }, conflict.Complete));
        yield return conflict.Wait();
        Check(conflict.Status == "rollback-failed" && conflict.Units == 0 && Stock() == 7,
            "Rollback replaced a newer serialized fishing bag or reported a successful operation");
    }
    private static IEnumerator Carrier(F f, string id, string name, string prefab, string input)
    {
        var assembly = Chainloader.PluginInfos[id].Instance.GetType().Assembly;
        var api = assembly.GetType(name + ".API", true);
        if (input == "")
            input = ((IDictionary)AccessTools.Field(assembly.GetType("Jewelcrafting.GemStoneSetup", true), "uncutGems").GetValue(null))
                .Values.Cast<GameObject>().First().name;
        var parent = f.Add(f.Bag, prefab, 1);
        Inventory Read(ItemDrop.ItemData p) => name == "Backpacks" ?
            ((IEnumerable<Inventory>)api.GetMethod("GetAllBackpackInventories").Invoke(null, new object[] { f.Bag })).Single() :
            (Inventory)api.GetMethod(name == "BowsBeforeHoes" ? "GetQuiverInventory" : "GetItemContainerInventory").Invoke(null, new object[] { p });
        var inventory = Read(parent);
        Check(inventory != null, name + " did not create its native inventory");
        inventory.RemoveAll();
        f.Add(inventory, input, 3);
        if (name == "BowsBeforeHoes") api.GetMethod("SaveQuiver").Invoke(null, new object[] { parent });
        // Native BBH/BP saves before this observer; CF must not retire its active
        // binding when a UI asks for counts during that change notification.
        Action observe = () => API.GetAvailableMaterialUnits(f.Player, new[] { input }, new[] { 1 }, 10, null);
        inventory.m_onChanged += observe;
        Check(API.GetAvailableMaterialUnits(f.Player, new[] { input }, new[] { 1 }, 10, null) == 3, name + " preview missing stock");
        var upgrade = ScriptableObject.CreateInstance<Recipe>();
        try
        {
            upgrade.m_item = ObjectDB.instance.GetItemPrefab(prefab).GetComponent<ItemDrop>();
            upgrade.m_resources = new[] { new Piece.Requirement { m_resItem = ObjectDB.instance.GetItemPrefab(input).GetComponent<ItemDrop>(),
                m_amount = 1, m_amountPerLevel = 1 } };
            Check(RecipePlanner.Plan(f.Player, upgrade, 2, 1, Array.Empty<Container>(), parent) == null &&
                RecipePlanner.Rows(f.Player, upgrade, 2, 1, parent)[0].Available == 0,
                name + " advertised the contents of the carrier being replaced by an upgrade");
        }
        finally { UnityEngine.Object.Destroy(upgrade); RecipePlanner.Reset(); }
        var result = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { input }, new[] { 1 }, 2, null, () => true,
            (n, receipt) => { if (n == 0) receipt(); else throw new InvalidOperationException("CFC_COMPAT_EXPECTED second unit"); },
            _ => { }, result.Complete));
        yield return result.Wait();
        inventory.m_onChanged -= observe;
        Check(result.Units == 1 && API.GetAvailableMaterialUnits(f.Player, new[] { input }, new[] { 1 }, 10, null) == 2,
            name + " did not retain the first debit and restore only the second");
        var saved = new ZPackage(); f.Bag.Save(saved);
        f.Bag.RemoveAll(); saved.SetPos(0); f.Bag.Load(saved);
        parent = f.Bag.GetAllItems().Single(i => i.m_dropPrefab.name == prefab);
        var reloaded = Read(parent);
        Check(reloaded.GetAllItems().Where(i => i.m_dropPrefab.name == input).Sum(i => i.m_stack) == 2,
            name + " parent roundtrip lost the exact saved quantity");
    }

    private static IEnumerator Drawer(F f)
    {
        var type = Chainloader.PluginInfos["kg.ItemDrawers"].Instance.GetType().Assembly.GetType("kg_ItemDrawers.DrawerComponent", true);
        var prefab = ZNetScene.instance.m_prefabs.First(p => p.GetComponent(type));
        var drawer = f.Spawn(prefab, f.Player.transform.position + Vector3.forward * 2).GetComponent(type);
        var zdo = drawer.GetComponent<ZNetView>().GetZDO();
        zdo.Set(ZDOVars.s_creator, f.Player.GetPlayerID());
        zdo.Set("Prefab", "Wood"); zdo.Set("Quality", 1); zdo.Set("Amount", 5);
        f.Add(f.Bag, "Wood", 1); f.Bag.RemoveAll();
        Check(API.GetAvailableMaterialUnits(f.Player, new[] { "Wood" }, new[] { 1 }, 10, null) == 5, "Drawer count missing");
        var projection = DrawerStorage.RefreshNearby(f.Player, collectSources: true).Single(s => s.Target == drawer).Inventory;
        int reentered = 0;
        projection.m_onChanged += () =>
        {
            ++reentered;
            AccessTools.Method(type, "RPC_ForceRemove").Invoke(drawer, new object[] { ZNet.GetUID(), 1 });
            API.GetAvailableMaterialUnits(f.Player, new[] { "Wood" }, new[] { 1 }, 10, null);
        };
        var result = new Result();
        f.Track(API.RequestMaterialUse(f.Player, new[] { "Wood" }, new[] { 1 }, 2, null, () => true,
            (n, receipt) => { if (n == 0) receipt(); else throw new InvalidOperationException("CFC_COMPAT_EXPECTED drawer rollback"); },
            _ => { }, result.Complete));
        yield return result.Wait();
        Check(result.Units == 1 && zdo.GetInt("Amount") == 4 && reentered > 0,
            "Drawer native reentry bypassed the transaction or rollback quantity diverged");
        Check(API.GetAvailableMaterialUnits(f.Player, new[] { "Wood" }, new[] { 1 }, 10, null) == 4, "Drawer projection stale after rollback");
        var view = drawer.GetComponent<ZNetView>();
        ZRoutedRpc.RoutedRPCData Request(long message, string item, int count)
        {
            var data = new ZRoutedRpc.RoutedRPCData { m_msgID = message, m_senderPeerID = ZNet.GetUID(),
                m_targetPeerID = ZNet.GetUID(), m_targetZDO = zdo.m_uid, m_methodHash = "AddItem_Request".GetStableHashCode() };
            ZRpc.Serialize(new object[] { item, count, 1 }, ref data.m_parameters);
            data.m_parameters.SetPos(0);
            return data;
        }
        var accepted = Request(91000001, "Wood", 2);
        view.HandleRoutedRPC(accepted);
        Check(zdo.GetInt("Amount") == 6, "Native addressed deposit failed");
        accepted.m_parameters.SetPos(0); view.HandleRoutedRPC(accepted);
        Check(zdo.GetInt("Amount") == 6, "Repeated deposit was applied twice");
        // Keep a valid old prefab at zero, as native withdrawal does.
        zdo.Set("Amount", 0);
        var rejected = Request(91000002, "Stone", 2);
        view.HandleRoutedRPC(rejected);
        string stone = ObjectDB.instance.GetItemPrefab("Stone").GetComponent<ItemDrop>().m_itemData.m_shared.m_name;
        Check(zdo.GetInt("Amount") == 0 && f.Bag.CountItems(stone) == 2, "Mismatched empty drawer did not return the native prepaid deposit");
        rejected.m_parameters.SetPos(0); view.HandleRoutedRPC(rejected);
        Check(f.Bag.CountItems(stone) == 2, "Repeated rejected deposit refunded twice");
        zdo.SetOwner(ZNet.GetUID() + 719000);
        var late = Request(91000003, "Stone", 1);
        view.HandleRoutedRPC(late);
        late.m_parameters.SetPos(0); view.HandleRoutedRPC(late);
        Check(zdo.GetInt("Amount") == 0 && f.Bag.CountItems(stone) == 3, "Old-owner late deposit was lost or refunded twice");
        zdo.SetOwner(ZNet.GetUID());
    }
    private static IEnumerator Ward(F f)
    {
        var assembly = Chainloader.PluginInfos["Azumatt.WardIsLove"].Instance.GetType().Assembly;
        var type = assembly.GetType("WardIsLove.Util.WardMonoscript", true);
        var ext = assembly.GetType("WardIsLove.Extensions.WardMonoscriptExt", true);
        var prefab = ZNetScene.instance.m_prefabs.First(p => p.GetComponent(type));
        var ward = f.Spawn(prefab, f.Player.transform.position).GetComponent(type);
        var zdo = ward.GetComponent<ZNetView>().GetZDO();
        long actor = f.Player.GetPlayerID();
        zdo.Set(ZDOVars.s_creator, actor);
        zdo.Set("WILLimitedWard", true);
        zdo.Set("WILLimitedWardTime", -1);
        AccessTools.Field(type, "m_limitCheckedAt").SetValue(ward, float.NegativeInfinity);
        AccessTools.Method(type, "SetEnabled").Invoke(ward, new object[] { true });
        Check((bool)AccessTools.Method(type, "IsEnabled").Invoke(ward, null), "Native WIL fixture disabled");
        Check(ChestCatalog.HasWardAccess(f.Player.transform.position, actor, f.Source), "Owner denied");
        zdo.Set(ZDOVars.s_creator, actor + 900);
        var setMode = AccessTools.Method(ext, "SetAccessMode");
        setMode.Invoke(null, new object[] { ward, Enum.ToObject(setMode.GetParameters()[1].ParameterType, 1) });
        AccessTools.Method(ext, "SetChestInteractOn").Invoke(null, new object[] { ward, false });
        Check(!ChestCatalog.HasWardAccess(f.Player.transform.position, actor, f.Source) &&
            !ChestCatalog.HasWardAccess(f.Player.transform.position, actor + 901, f.Source), "Stale creator/local actor leaked WIL permissions");
        AccessTools.Method(ext, "SetChestInteractOn").Invoke(null, new object[] { ward, true });
        Check(ChestCatalog.HasWardAccess(f.Player.transform.position, actor, f.Source), "Live chest exception ignored");
        AccessTools.Method(ext, "SetChestInteractOn").Invoke(null, new object[] { ward, false });
        setMode.Invoke(null, new object[] { ward, Enum.ToObject(setMode.GetParameters()[1].ParameterType, 2) });
        Check(ChestCatalog.HasWardAccess(f.Player.transform.position, actor + 901, f.Source), "Remote Everyone access ignored");
        yield break;
    }
    private static IEnumerator EpicLoot(F f)
    {
        Check(EpicLootMaterials.Installed, "EpicLoot compatibility did not install");
        var assembly = Chainloader.PluginInfos["randyknapp.mods.epicloot"].Instance.GetType().Assembly;
        var type = assembly.GetType("EpicLoot_UnityLib.InventoryManagement", true);
        var manager = type.GetProperty("Instance").GetValue(null);
        var remove = type.GetMethod("RemoveItem", new[] { typeof(string), typeof(int) });
        var give = type.GetMethod("GiveItem", new[] { typeof(ItemDrop.ItemData), typeof(bool) });
        var wood = f.Add(f.Left, "Wood", 5);
        var count = type.GetMethod("CountItem", new[] { typeof(string) });
        var panelObject = new GameObject("CFC native EpicLoot scope");
        panelObject.SetActive(false);
        try
        {
            var panelType = assembly.GetType("EpicLoot_UnityLib.RuneUI", true);
            var panel = panelObject.AddComponent(panelType);
            var listType = assembly.GetType("EpicLoot_UnityLib.MultiSelectItemList", true);
            var list = panelObject.AddComponent(listType);
            var rows = new GameObject("rows", typeof(RectTransform)); rows.transform.SetParent(panelObject.transform, false);
            AccessTools.Field(listType, "ListContainer").SetValue(list, rows.transform);
            AccessTools.Field(panelType, "AvailableItems").SetValue(panel, list);
            var itemType = assembly.GetType("EpicLoot_UnityLib.InventoryItemListElement", true);
            var cost = Activator.CreateInstance(itemType);
            var costItem = wood.Clone(); costItem.m_stack = 2;
            itemType.GetField("Item").SetValue(cost, costItem);
            var costs = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType)); costs.Add(cost);
            Check((int)count.Invoke(manager, new object[] { wood.m_shared.m_name }) == 0, "EpicLoot materials leaked outside a supported query");
            Check((bool)AccessTools.Method(panelType, "LocalPlayerCanAffordRuneCost").Invoke(panel, new object[] { costs }),
                "Native rune affordability did not include the same external stock");
            Check((int)count.Invoke(manager, new object[] { wood.m_shared.m_name }) == 0, "EpicLoot query scope leaked after return");
        }
        finally { UnityEngine.Object.Destroy(panelObject); }
        var sword = f.Add(f.Bag, "SwordBronze", 1);
        var magicData = assembly.GetType("EpicLoot.MagicItemData", true);
        var getMagic = magicData.GetMethod("GetOrCreate");
        var component = getMagic.Invoke(null, new object[] { sword });
        var magicType = assembly.GetType("EpicLoot.MagicItem", true);
        var magic = Activator.CreateInstance(magicType);
        var effects = (IList)magicType.GetField("Effects").GetValue(magic);
        effects.Add(Activator.CreateInstance(assembly.GetType("EpicLoot.MagicItemEffect", true), "Indestructible", 1f));
        component.GetType().GetMethod("SetMagicItem").Invoke(component, new[] { magic });
        Check(!sword.m_shared.m_useDurability, "Native EpicLoot indestructible fixture failed");
        var reward = ObjectDB.instance.GetItemPrefab("Stone").GetComponent<ItemDrop>().m_itemData.Clone();
        reward.m_dropPrefab = ObjectDB.instance.GetItemPrefab("Stone"); reward.m_stack = 2;
        bool called = false, success = true;
        ChestAuthority.Acquire(f.Player, new[] { f.Source }, granted =>
        {
            Check(granted, "EpicLoot authority not granted");
            success = EpicLootMaterials.Execute(f.Player, new[] { (f.Bag, (Container)null), (f.Left, f.Source) }, () =>
            {
                Check((int)remove.Invoke(manager, new object[] { wood.m_shared.m_name, 2 }) == 2, "EpicLoot did not pay exact cost");
                give.Invoke(manager, new object[] { reward.Clone(), false });
                magicType.GetField("AugmentedEffectIndex").SetValue(magic, 0); // failure before SaveMagicItem
                throw new InvalidOperationException("CFC_COMPAT_EXPECTED after queued reward");
            });
            called = true;
        });
        Check(called && !success && f.Left.CountItems(wood.m_shared.m_name) == 5 && f.Bag.CountItems(reward.m_shared.m_name) == 0,
            "EpicLoot rollback left payment or queued output behind");
        component = getMagic.Invoke(null, new object[] { sword });
        var restoredMagic = component.GetType().GetField("MagicItem").GetValue(component);
        Check((int)magicType.GetField("AugmentedEffectIndex").GetValue(restoredMagic) == -1 && !sword.m_shared.m_useDurability,
            "EpicLoot cached unsaved equipment mutation survived rollback");
        magicData.GetMethod("Remove").Invoke(null, new object[] { sword });
        Check(sword.m_shared.m_useDurability, "Rollback lost EpicLoot's original shared-data mapping");
        ChestAuthority.Acquire(f.Player, new[] { f.Source }, granted =>
        {
            success = EpicLootMaterials.Execute(f.Player, new[] { (f.Bag, (Container)null), (f.Left, f.Source) }, () =>
            {
                remove.Invoke(manager, new object[] { wood.m_shared.m_name, 2 });
                give.Invoke(manager, new object[] { reward.Clone(), false });
            });
        });
        Check(success && f.Left.CountItems(wood.m_shared.m_name) == 3 && f.Bag.CountItems(reward.m_shared.m_name) == 2,
            "EpicLoot payment/reward did not commit exactly once");
        yield break;
    }
}
