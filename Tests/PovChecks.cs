using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

internal static class PovChecks
{
    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }
    internal static object CurrentStats()
    {
        var progressType = PathOfValheiman.Type("Progress");
        var progress = AccessTools.PropertyGetter(progressType, "Current").Invoke(null, null);
        // PoV 7.5.7 exposes the active stat set through a property.
        var getter = AccessTools.PropertyGetter(progressType, "Stats");
        return getter != null ? getter.Invoke(progress, null) : AccessTools.Field(progressType, "Stats").GetValue(progress);
    }
    internal static void AddStat(string name, float amount)
    {
        var stats = CurrentStats();
        var stat = PathOfValheiman.Type("Stat");
        var add = AccessTools.DeclaredMethod(stats.GetType(), "Add", new[] { stat, typeof(float) });
        add.Invoke(stats, new[] { Enum.Parse(stat, name), (object)amount });
    }

    internal static IEnumerator RunSuite(Action<string> log)
    {
        bool previous = Plugin.RequirePoVChestNodes.Value;
        try
        {
            Plugin.RequirePoVChestNodes.Value = true;
            Run(log);
            ProductionOwnershipWorkflow.Exercise(log, true);
            var placement = BuildingWorkflow.PovDiscountedPlacement(log);
            using (placement as IDisposable)
                while (placement.MoveNext()) yield return placement.Current;
        }
        finally { Plugin.RequirePoVChestNodes.Value = previous; }
    }

    private static void OrdinaryRepair(MaterialApiChecks.Fixture f, BepInEx.BaseUnityPlugin repair, Action<string> log)
    {
        var assembly = repair.GetType().Assembly;
        var costs = assembly.GetType("RepairRequiresMaterials.RepairCostSystem", true);
        var service = assembly.GetType("RepairRequiresMaterials.RepairService", true);
        var quote = AccessTools.DeclaredMethod(costs, "TryGetRepairPreview");
        var repairAll = AccessTools.DeclaredMethod(service, "RepairAllAffordable");
        var update = AccessTools.DeclaredMethod(service, "UpdatePendingRepair");
        var skillFree = (BepInEx.Configuration.ConfigEntryBase)AccessTools.Field(repair.GetType(), "EnableCraftingSkillFreeRepairs").GetValue(null);
        var previousSkill = skillFree.BoxedValue;
        var player = f.Player;
        var currentStation = AccessTools.Field(typeof(Player), "m_currentStation");
        var previousStation = player.GetCurrentCraftingStation();
        var bow = f.Add(f.Bag, "Bow", 1);
        bow.m_durability = 0;
        var wood = f.Add(f.Left, "Wood", 30);
        var leather = f.Add(f.Left, "LeatherScraps", 30);
        f.SaveNativeSource();
        var bench = f.Spawn(ZNetScene.instance.GetPrefab("piece_workbench"), player.transform.position + Vector3.left).GetComponent<CraftingStation>();
        bench.m_craftRequireRoof = bench.m_craftRequireFire = false;
        currentStation.SetValue(player, bench);

        object Quote()
        {
            var args = new object[] { player, bow, null, null };
            Check((bool)quote.Invoke(null, args) && args[2] != null, "RRM bow repair preview missing");
            return args[2];
        }
        void Finish()
        {
            update.Invoke(null, null);
            MaterialOperations.Update();
            update.Invoke(null, null);
        }
        try
        {
            skillFree.BoxedValue = Enum.Parse(skillFree.SettingType, "Off");
            var locked = Quote();
            Check(!(bool)AccessTools.DeclaredMethod(costs, "CanAfford").Invoke(null, new[] { player, locked }),
                "An ordinary repair could use chest materials without its node");
            Plugin.RequirePoVChestNodes.Value = false;
            var rows = ((IEnumerable)Traverse.Create(Quote()).Property("Costs").GetValue()).Cast<object>()
                .Select(row => Traverse.Create(row)).ToDictionary(row => row.Property("ResourcePrefabName").GetValue<string>(),
                    row => row.Property("RequiredAmount").GetValue<int>());
            Check(rows.Count > 0 && rows.Values.All(n => n > 0), "RRM bow repair gave an empty bill");
            repairAll.Invoke(null, new object[] { player });
            Plugin.RequirePoVChestNodes.Value = true;
            Finish();
            Check(bow.m_durability == 0 && wood.m_stack == 30 && leather.m_stack == 30,
                "A queued ordinary repair spent chest materials after the node requirement was restored");
            Plugin.RequirePoVChestNodes.Value = false;
            repairAll.Invoke(null, new object[] { player });
            Finish();
            int Required(string prefab) => rows.TryGetValue(prefab, out var n) ? n : 0;
            Check(bow.m_durability == bow.GetMaxDurability() && wood.m_stack == 30 - Required("Wood") &&
                leather.m_stack == 30 - Required("LeatherScraps"), "Ordinary repair did not pay the displayed chest cost");
            log("CFC_POV ordinary repair quote, policy change while queued, and exact chest payment passed");
        }
        finally
        {
            Plugin.RequirePoVChestNodes.Value = true;
            skillFree.BoxedValue = previousSkill;
            currentStation.SetValue(player, previousStation);
            f.Bag.RemoveItem(bow);
            f.Left.RemoveItem(wood);
            f.Left.RemoveItem(leather);
            f.SaveNativeSource();
        }
    }

    private static void Run(Action<string> log)
    {
        Check(PathOfValheiman.Active && PovStations.FeedInstalled, "PoV contracts did not activate");
        using var f = new MaterialApiChecks.Fixture(log);
        f.Initialize();
        var p = f.Player;
        if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("sighsorry.RepairRequiresMaterials", out var repair))
            OrdinaryRepair(f, repair.Instance, log);
        Action<string,float> Set = AddStat;
        var wood = ObjectDB.instance.GetItemPrefab("Wood").GetComponent<ItemDrop>();
        var recipe = ScriptableObject.CreateInstance<Recipe>();
        try
        {
            recipe.m_item = wood;
            recipe.m_resources = new[] { new Piece.Requirement { m_resItem = wood, m_amount = 2 } };
            var piece = f.Source.GetComponent<Piece>();
            piece.m_resources = recipe.m_resources;
            f.Add(f.Left, "Wood", 2);
            f.SaveNativeSource();
            var sources = new[] { f.Source };
            Check(!PathOfValheiman.ChestsFor(recipe) && !PathOfValheiman.ChestsFor(piece), "Expected fresh character");
            Check(API.TryGetRecipeRequirement(p, recipe, null, 1, 1, 0, out int available, out int needed, out _) &&
                available == 0 && needed == 2, "External recipe quote ignored the locked chest node");
            Check(RecipePlanner.Preview(p, recipe, 1, 1, null) == null && BuildingPlanner.Plan(p, piece, sources) == null, "Locked chest contributed materials");
            Plugin.RequirePoVChestNodes.Value = false;
            try
            {
                Check(API.TryGetRecipeRequirement(p, recipe, null, 1, 1, 0, out available, out needed, out _) &&
                    available == needed && needed == 2 && RecipePlanner.Plan(p, recipe, 1, 1, sources) != null &&
                    BuildingPlanner.Plan(p, piece, sources) != null, "Disabling the node requirement did not open chest materials");
            }
            finally { Plugin.RequirePoVChestNodes.Value = true; }
            Check(RecipePlanner.Preview(p, recipe, 1, 1, null) == null && RecipePlanner.Plan(p, recipe, 1, 1, sources) == null &&
                BuildingPlanner.Plan(p, piece, sources) == null, "Requiring nodes again left chest materials available");
            Set("ChestsBuilding", 1);
            Check(!PathOfValheiman.ChestsFor(recipe) && BuildingPlanner.Plan(p, piece, sources) != null, "Building-only entitlement leaked across actions");
            Set("CraftFromChests", 1);
            Check(API.TryGetRecipeRequirement(p, recipe, null, 1, 2, 0, out available, out needed, out _) &&
                available == 2 && needed == 4, "External recipe quote did not follow the unlocked node or batch");
            Check(RecipePlanner.Preview(p, recipe, 1, 1, null) != null && RecipePlanner.Plan(p, recipe, 1, 1, sources) != null, "Unlock did not refresh the displayed quote");
            Set("CraftFromChests", -1);
            Check(RecipePlanner.Preview(p, recipe, 1, 1, null) == null && RecipePlanner.Plan(p, recipe, 1, 1, sources) == null, "Stale privilege survived a respec");
            log("CFC_POV entitlement, cached quote, replan and building specialization passed");

            var origin = p.transform.position;
            GameObject Place(string name, Vector3 at)
            {
                var obj = f.Spawn(ZNetScene.instance.GetPrefab(name), at);
                obj.GetComponent<ZNetView>().GetZDO().Set(ZDOVars.s_creator, p.GetPlayerID());
                return obj;
            }
            var table = Place("PT_RuneCarverTable", origin + Vector3.back).GetComponent<CraftingStation>();
            var anvil = Place("PT_RunicAnvil", origin + Vector3.left).GetComponent<Container>();
            var vault = Place("PT_RuneVault", origin + Vector3.right).GetComponent<Container>();
            var blank = ObjectDB.instance.GetItemPrefab("PT_BlankRunestone");
            var sample = blank.GetComponent<ItemDrop>().m_itemData.Clone();
            sample.m_dropPrefab = blank;
            string packed = PathOfValheiman.Bind<Func<ItemDrop.ItemData, string>>("RuneChest", "Pack")(sample);
            var ledger = vault.GetComponent<ZNetView>().GetZDO();
            const string huge = "1000000000000000000000000000000";
            ledger.Set("pt.runevault.v1", "PT_BlankRunestone\t" + huge + "\t" + packed);
            var av = anvil.GetComponent<ZNetView>().GetZDO();
            var stationField = AccessTools.Field(typeof(Player), "m_currentStation");
            stationField.SetValue(p, table);
            av.Set("pt.anvil.stock.v1", "PT_AzuriteDust=" + ((long)int.MaxValue + 10));
            Check(!MaterialPolicies.SourceAllowed(anvil), "Runic work slot exposed as normal inventory");
            var vaultSource = PovRunes.Nearby(p).Single(x => x.Target == vault);
            var getBalance = PathOfValheiman.Method("RuneChest", "Count", typeof(Container), typeof(string));
            bool vaultPaid = false;
            ChestAuthority.Acquire(p, Array.Empty<Container>(), ok =>
            {
                Check(ok && MaterialSources.Remove(vaultSource.Inventory, vaultSource.Inventory.GetAllItems().Single(), 1), "Vault debit rejected");
                Check(getBalance.Invoke(null, new object[] { vault, blank.name }).ToString() == "999999999999999999999999999999", "Vault balance truncated on debit");
                vaultPaid = true;
            }, inventories: new[] { vaultSource.Inventory });
            Check(vaultPaid, "Vault transfer did not complete");
            var rune = PovRunes.Nearby(p).Single(x => x.Target == anvil);
            Check(rune.Inventory.GetAllItems().Single().m_stack == int.MaxValue, "Large runic balance projection");
            bool finished = false;
            ChestAuthority.Acquire(p, Array.Empty<Container>(), ok =>
            {
                Check(ok, "Runic owner claim denied");
                var snap = new InventorySnapshot(rune.Inventory);
                Check(MaterialSources.Remove(rune.Inventory, rune.Inventory.GetAllItems().Single(), 3), "PoV ledger refused debit");
                Check(av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + ((long)int.MaxValue + 7), "Large ledger was truncated");
                InventorySnapshot.RestoreAll(new[] { snap });
                Check(av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + ((long)int.MaxValue + 10), "Runic rollback changed ledger");
                finished = true;
            }, inventories: new[] { rune.Inventory });
            Check(finished, "Runic debit transaction did not finish");
            var dust = ObjectDB.instance.GetItemPrefab("PT_AzuriteDust").GetComponent<ItemDrop>();
            recipe.m_resources = new[] { new Piece.Requirement { m_resItem = dust, m_amount = 2 } };
            Check(RecipePlanner.Preview(p, recipe, 1, 1, null) != null, "Table privilege requires general chest unlock");
            var applies = PathOfValheiman.Bind<Func<ItemDrop.ItemData, bool>>("Loot.UniqueRepair", "Applies");
            var unique = ObjectDB.instance.m_items.Select(x => x.GetComponent<ItemDrop>()).FirstOrDefault(drop => drop && applies(drop.m_itemData));
            if (!unique) unique = ObjectDB.instance.m_items.Select(x => x.GetComponent<ItemDrop>()).First(drop =>
            {
                if (!drop) return false;
                var sample = drop.m_itemData.Clone(); sample.m_dropPrefab = drop.gameObject;
                return applies(sample);
            });
            var equipment = f.Add(f.Bag, unique.name, 1);
            equipment.m_durability = 1;
            var gui = InventoryGui.instance;
            var uiObject = new GameObject("CraftFrom test repair UI"); uiObject.SetActive(false);
            if (!gui) gui = uiObject.AddComponent<InventoryGui>();
            var singleton = AccessTools.Field(typeof(InventoryGui), "m_instance");
            var oldGui = singleton.GetValue(null);
            var hidden = AccessTools.Field(typeof(InventoryGui), "m_hiddenFrames");
            object oldFrames = hidden.GetValue(gui);
            try
            {
                singleton.SetValue(null, gui); hidden.SetValue(gui, 0);
                table.m_craftRequireRoof = false;
                table.m_craftRequireFire = false;
                recipe.m_craftingStation = table;
                int repairCost = PathOfValheiman.Bind<Func<int>>("Loot.UniqueRepair", "get_Cost")();
                var button = AccessTools.DeclaredMethod(typeof(InventoryGui), "RepairOneItem");
                button.Invoke(gui, null);
                if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("sighsorry.RepairRequiresMaterials", out var rrm))
                {
                    button.Invoke(gui, null);
                    Check(equipment.m_durability == 1 && av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + ((long)int.MaxValue + 10),
                        "Repair button mutated a PoV unique or charged twice before the deferred selection");
                    AccessTools.DeclaredMethod(rrm.Instance.GetType().Assembly.GetType("RepairRequiresMaterials.RepairService", true),
                        "UpdatePendingRepair").Invoke(null, null);
                }
                Check(equipment.m_durability == equipment.GetMaxDurability() && av.GetString("pt.anvil.stock.v1") ==
                    "PT_AzuriteDust=" + ((long)int.MaxValue + 10 - repairCost), "Unique repair did not exchange its native dust price for restored durability; got " + av.GetString("pt.anvil.stock.v1") + " durability=" + equipment.m_durability);
                equipment.m_durability = 1;
                var direct = PathOfValheiman.Method("Loot.UniqueRepair", "RepairAtAnvil", typeof(Container), typeof(ItemDrop.ItemData), typeof(string).MakeByRefType());
                var args = new object[] { anvil, equipment, null };
                var looseDust = f.Add(f.Left, "PT_AzuriteDust", repairCost);
                f.SaveNativeSource();
                Check((bool)direct.Invoke(null, args) && equipment.m_durability == equipment.GetMaxDurability(), "Direct anvil repair failed: " + args[2]);
                long expected = (long)int.MaxValue + 10 - 2L * repairCost;
                Check(av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + expected && f.Left.ContainsItem(looseDust),
                    "Direct anvil repair spent locked chest dust or charged an incorrect amount");
                Plugin.RequirePoVChestNodes.Value = false;
                try
                {
                    equipment.m_durability = 1;
                    Check((bool)direct.Invoke(null, args) && equipment.m_durability == equipment.GetMaxDurability() &&
                        !f.Left.ContainsItem(looseDust) && av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + expected,
                        "Disabling the repair node requirement did not spend chest dust exactly once");
                }
                finally { Plugin.RequirePoVChestNodes.Value = true; }
                equipment.m_durability = 1;
                float radius = Plugin.SearchRange.Value;
                try
                {
                    Plugin.SearchRange.Value = 0;
                    f.Add(f.Bag, "PT_AzuriteDust", repairCost);
                    Check((bool)direct.Invoke(null, args) && equipment.m_durability == equipment.GetMaxDurability() &&
                        av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + expected,
                        "Inventory-only direct repair failed or spent stored dust");
                }
                finally { Plugin.SearchRange.Value = radius; }
                equipment.m_durability = 1;
                int callbacks = 0;
                bool repaired = true;
                void Report(bool value) { callbacks++; repaired = value; }
                Check(API.TryRequestPovUniqueRepair(p, equipment, () => false, Report) && callbacks == 1 && !repaired &&
                    equipment.m_durability == 1 && av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + expected,
                    "Rejected selected repair changed the equipment or ledger");
                Check(API.TryRequestPovUniqueRepair(p, equipment, () => true, Report) && callbacks == 2 && repaired &&
                    equipment.m_durability == equipment.GetMaxDurability(), "Selected native runic repair did not complete once");
                expected -= repairCost;
                Check(av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + expected, "Selected repair charged the wrong price");
                var selected = AccessTools.Field(typeof(InventoryGui), "m_craftRecipe");
                var savedRecipe = selected.GetValue(gui);
                try
                {
                    selected.SetValue(gui, recipe);
                    Check(p.RequiredCraftingStation(recipe, 1, true) && table.CheckUsable(p, false) && InventoryGui.IsVisible(), "Rune recipe fixture did not meet station requirements");
                    int before = f.Bag.CountItems(wood.m_itemData.m_shared.m_name);
                    AccessTools.DeclaredMethod(typeof(PathOfValheiman), "Begin").Invoke(null, new object[] { gui, p });
                    Check(f.Bag.CountItems(wood.m_itemData.m_shared.m_name) == before + recipe.m_amount &&
                        av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + (expected - 2), "Rune table craft did not exchange two dust for the output: " + av.GetString("pt.anvil.stock.v1"));
                    recipe.m_item = ObjectDB.instance.GetItemPrefab("Club").GetComponent<ItemDrop>();
                    recipe.m_resources[0].m_amountPerLevel = 3;
                    recipe.m_minStationLevel = 0;
                    var upgradeField = AccessTools.Field(typeof(InventoryGui), "m_craftUpgradeItem");
                    var club = f.Add(f.Bag, "Club", 1);
                    upgradeField.SetValue(gui, club);
                    try
                    {
                        Check(p.RequiredCraftingStation(recipe, 2, true), "Upgrade fixture station level mismatch");
                        AccessTools.DeclaredMethod(typeof(PathOfValheiman), "Begin").Invoke(null, new object[] { gui, p });
                        Check(f.Bag.GetAllItems().Count(i => i.m_dropPrefab.name == "Club" && i.m_quality == 2) == 1 &&
                            av.GetString("pt.anvil.stock.v1") == "PT_AzuriteDust=" + (expected - 2 - recipe.m_resources[0].GetAmount(2)),
                            "Rune table upgrade did not charge the quality-two bill");
                    }
                    finally { upgradeField.SetValue(gui, null); }

                    recipe.m_item = wood;
                    var cauldron = Place("piece_cauldron", origin + Vector3.forward).GetComponent<CraftingStation>();
                    cauldron.m_craftRequireRoof = false;
                    cauldron.m_craftRequireFire = false;
                    stationField.SetValue(p, cauldron);
                    recipe.m_craftingStation = cauldron;
                    var stone = ObjectDB.instance.GetItemPrefab("Stone").GetComponent<ItemDrop>();
                    recipe.m_resources = new[] { new Piece.Requirement { m_resItem = stone, m_amount = 2 } };
                    f.Add(f.Left, "Stone", 4);
                    f.SaveNativeSource();
                    Set("CraftFromChests", 1);
                    Set("DoublePot", 1);
                    int prior = f.Bag.CountItems(wood.m_itemData.m_shared.m_name);
                    Check(PathOfValheiman.DoublePot(p, null), "DoublePot fixture did not unlock");
                    Check(API.TryGetQueuedCraftOutput(p, recipe, out int queueOutput, out bool waiting) &&
                        !waiting && queueOutput == 2 * recipe.m_amount, "Next queue step did not account for DoublePot's output size");
                    AccessTools.DeclaredMethod(typeof(PathOfValheiman), "Begin").Invoke(null, new object[] { gui, p });
                    Check(f.Bag.CountItems(wood.m_itemData.m_shared.m_name) == prior + 2 * recipe.m_amount &&
                        f.Left.CountItems(stone.m_itemData.m_shared.m_name) == 0, "DoublePot did not charge four chest ingredients for two outputs");
                    Set("CraftFromChests", -1);
                    recipe.m_resources = new[] { new Piece.Requirement { m_resItem = dust, m_amount = 2 } };
                }
                finally { selected.SetValue(gui, savedRecipe); }
            }
            finally { hidden.SetValue(gui, oldFrames); singleton.SetValue(null, oldGui); UnityEngine.Object.Destroy(uiObject); }
            stationField.SetValue(p, null);
            Check(RecipePlanner.Preview(p, recipe, 1, 1, null) == null, "Leaving the table retained rune entitlement");
            log("CFC_POV rune access, native ledger debit, rollback and station exit passed");

            Set("BatchCook", 1);
            var rack = Place("piece_cookingstation", origin + Vector3.back).GetComponent<CookingStation>();
            rack.m_requireFire = false;
            var raw = rack.m_conversion.First(x => x.m_from && x.m_to).m_from;
            var picked = f.Add(f.Bag, raw.name, 1);
            f.Add(f.Left, raw.name, 1);
            f.SaveNativeSource();
            rack.UseItem(p, picked);
            var slots = rack.GetComponent<ZNetView>().GetZDO();
            Check(slots.GetString("slot0") == raw.name && slots.GetString("slot1") == raw.name && !f.Bag.ContainsItem(picked) &&
                f.Left.CountItems(raw.m_itemData.m_shared.m_name) == 0, "BatchCook did not fill from the selected stack and an eligible chest");
            Set("ChestFeed", 1);
            var smelter = Place("smelter", f.Source.transform.position + Vector3.forward * 0.25f).GetComponent<Smelter>();
            var sm = smelter.GetComponent<ZNetView>().GetZDO();
            sm.Set("pt.b.chestfeed", 1f);
            f.Add(f.Left, "CopperOre", 1);
            f.SaveNativeSource();
            var feed = AccessTools.DeclaredMethod(PathOfValheiman.Type("CraftSmith+Smelter_Feed"), "Postfix");
            feed.Invoke(null, new object[] { smelter });
            Check(sm.GetInt(ZDOVars.s_queued) == 1 && sm.GetString("item0") == "CopperOre" &&
                !f.Left.GetAllItems().Any(i => i.m_dropPrefab.name == "CopperOre"), "Auto feed failed. Selected=" + PathOfValheiman.Bind<Func<Smelter, Container>>("CraftSmith", "Target")(smelter) + " expected=" + f.Source + " authorized=" + PovStations.FeedAccess(smelter, f.Source, ZNet.GetUID(), ChestCatalog.Range) + " mark=" + sm.GetFloat("pt.b.chestfeed") + " queue=" + sm.GetInt(ZDOVars.s_queued));
            feed.Invoke(null, new object[] { smelter });
            Check(sm.GetInt(ZDOVars.s_queued) == 1, "Feed replay duplicated ore");
            var interrupted = Place("smelter", f.Source.transform.position + Vector3.right * 0.25f).GetComponent<Smelter>();
            var interruptedState = interrupted.GetComponent<ZNetView>().GetZDO();
            interruptedState.Set("pt.b.chestfeed", 1f);
            f.Add(f.Left, "CopperOre", 1);
            f.SaveNativeSource();
            void MoveOwner() => interruptedState.SetOwner(7123456L);
            f.Left.m_onChanged += MoveOwner;
            try { feed.Invoke(null, new object[] { interrupted }); }
            finally { f.Left.m_onChanged -= MoveOwner; }
            Check(interruptedState.GetInt(ZDOVars.s_queued) == 0 && f.Left.GetAllItems().Single(i => i.m_dropPrefab.name == "CopperOre").m_stack == 1,
                "Changing only station ownership before dispatch lost the unpaid input");
            interruptedState.SetOwner(ZNet.GetUID());
            var fermenter = Place("fermenter", origin + 2 * Vector3.left).GetComponent<Fermenter>();
            var fv = fermenter.GetComponent<ZNetView>().GetZDO();
            fv.Set("pt.b.double", 1f);
            Check(ProductionPlanner.Capacity(fermenter, false) == 2, "DoubleBatch facility unlock unavailable");
            var ingredient = fermenter.m_conversion.First(x => x.m_from).m_from;
            var chosen = f.Add(f.Bag, ingredient.gameObject.name, 2, cheated: true);
            fermenter.UseItem(p, chosen);
            Check(fv.GetInt(ZDOVars.s_content) == ingredient.gameObject.name.GetStableHashCode(), "First batch did not enter fermenter");
            fermenter.UseItem(p, chosen);
            Check(fv.GetInt("pt.q") == ingredient.gameObject.name.GetStableHashCode() && !f.Bag.ContainsItem(chosen) &&
                fv.GetLong("pt.work.queued-brewer") == p.GetPlayerID() && fv.GetBool("CraftFrom.PoV.QueuedCheated"), "Second batch was not charged and credited once");
            fv.Set(ZDOVars.s_content, 0);
            Check(ProductionPlanner.Capacity(fermenter, false) == 0, "Paid second batch lost its promotion slot");
            var promote = AccessTools.DeclaredMethod(PathOfValheiman.Type("CraftBrewer+Fermenter_Promote"), "Postfix");
            promote.Invoke(null, new object[] { fermenter });
            Check(fv.GetInt("pt.q") == 0 && fv.GetInt(ZDOVars.s_content) == ingredient.gameObject.name.GetStableHashCode() && fv.GetBool(ZDOVars.s_cheatedQueued), "Second batch lost provenance on promotion");
            log("CFC_POV facility unlocks, auto-feed receipt and pending promotion passed");

        }
        finally { UnityEngine.Object.Destroy(recipe); }
    }
}
