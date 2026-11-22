using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace CraftFrom.Tests;

internal static partial class StationHoverChecks
{
    private static bool WithFineDining => Chainloader.PluginInfos.ContainsKey("sighsorry.FineDining");
    private static string PlainText(string value) => Regex.Replace(value ?? "", "<[^>]*>", "");
    private static string[] Labels(Transform card) => card.GetComponentsInChildren<TMP_Text>()
        .Where(t => t.enabled && !string.IsNullOrWhiteSpace(t.text)).Select(t => PlainText(t.text).Trim()).ToArray();

    private static Transform[] Cards(string standalone, string fineDining) =>
        Hud.instance.m_hoverName.transform.parent.GetComponentsInChildren<Transform>()
            .Where(t => t.parent && (t.parent.name == standalone || t.parent.name == fineDining)).ToArray();

    private static Transform[] InputCards() => Cards("CraftFrom_Inputs", "FineDining_AvailableStationInputs");
    private static Transform[] SlotCards() => Cards("CraftFrom_CookingProgress", "FineDining_CookingProgress");

    private static void CheckCardOwners(int expected)
    {
        var roots = Hud.instance.m_hoverName.transform.parent.GetComponentsInChildren<Transform>()
            .Where(t => t.name == "CraftFrom_StationHints" || t.name == "FineDining_StationHints").ToArray();
        Check(roots.Length == expected && (expected == 0 || roots.Single().name ==
            (WithFineDining ? "FineDining_StationHints" : "CraftFrom_StationHints")),
            "Unexpected active station hint roots: " + string.Join(", ", roots.Select(root => root.name)));
    }

    private static void Quantity(ItemDrop item, int total)
    {
        CheckCardOwners(1);
        var labels = Labels(InputCards().Single());
        string name = Localization.instance.Localize(item.m_itemData.m_shared.m_name);
        Check(labels.Length == 2 && labels.Contains(name) && labels.Contains("×" + total),
            $"Expected only '{name}' and '×{total}' in the input cell, got [{string.Join(", ", labels)}]");
    }

    private static void Snapshot(bool enabled, string name)
    {
        if (enabled) Capture(Hud.instance.m_hoverName.GetComponentInParent<Canvas>(), name + ".png");
    }

    // All assertions below query the actual active HUD children. Reuse the same
    // hovered object across state changes to exercise both renderers' caches.
    private static void FermenterProgressAndCards(Fixture f, bool screenshots)
    {
        var station = f.Fermenter();
        var state = State(station);
        var input = ProductionPlanner.Inputs(station, false).First();
        f.Add(f.Bag, input, 2, 0, 0);
        f.Add(f.Near.GetInventory(), input, 5, 0, 0);
        SetShelter(station, true, false);
        f.Hover(station, false);
        RunCrosshair(f, station, false);
        Quantity(input, 7);

        state.Set(ZDOVars.s_content, input.name.GetStableHashCode());
        f.SetFermenterRemaining(station, 70d);
        AssertReadOnly(f, station, () =>
        {
            RunCrosshair(f, station, false);
            CheckCardOwners(0);
            Check(InputCards().Length == 0 && SlotCards().Length == 0, "An occupied fermenter rendered item cards");
            string hover = PlainText(Hud.instance.m_hoverName.text);
            Check(Regex.Matches(hover, @"(?<![\d:])\d{2}:\d{2}(?![\d:])").Count == 1,
                "An occupied fermenter needs exactly one displayed duration: " + hover);
            Check(!Regex.IsMatch(hover, "Time left|남은 시간", RegexOptions.IgnoreCase),
                "Fermentation introduced an extra heading in the native hover: " + hover);
        });
        Snapshot(screenshots, "fermenter-occupied-time");

        f.SetFermenterRemaining(station, -1d);
        RunCrosshair(f, station, false);
        CheckCardOwners(0);
        string ready = PlainText(Hud.instance.m_hoverName.text);
        Check(ready.Contains(PlainText(Localization.instance.Localize("$piece_fermenter_tap"))) &&
            !Regex.IsMatch(ready, @"\d{2}:\d{2}"), "Ready fermenter retained a timer or lost its collect action: " + ready);
        state.Set(ZDOVars.s_content, 0);
        state.Set(ZDOVars.s_startTime, 0L);
        RunCrosshair(f, station, false);
        Quantity(input, 7);
        Check(!Regex.IsMatch(PlainText(Hud.instance.m_hoverName.text), @"\d{2}:\d{2}"), "Empty fermenter retained its timer");
        Snapshot(screenshots, "fermenter-empty-stock");
    }

    private static void SmelterTimerAndQuantity(Fixture f, bool screenshots)
    {
        var station = f.Smelter();
        var state = State(station);
        var ore = ProductionPlanner.Inputs(station, false).First();
        f.Add(f.Bag, ore, 2, 0, 0); f.Add(f.Near.GetInventory(), ore, 5, 0, 0);
        station.m_secPerProduct = 20f;
        state.Set(ZDOVars.s_queued, 2);
        state.Set(ZDOVars.s_item0, ore.name);
        state.Set(ZDOVars.s_fuel, 4f);
        state.Set(ZDOVars.s_bakeTimer, 8f);
        Check(station.IsActive(), "Original smelter is not processing its seeded queue");
        f.Hover(station, false);
        AssertReadOnly(f, station, () =>
        {
            RunCrosshair(f, station, false);
            Quantity(ore, 7);
            string hover = PlainText(Hud.instance.m_hoverName.text);
            Check(Regex.Matches(hover, @"(?<!\d)(?:00:12|12\s*(?:s\b|초))").Count == 1,
                "Expected one 12-second next product timer on the ore switch: " + hover);
            Check(!Regex.IsMatch(hover, "Next product|다음 생산", RegexOptions.IgnoreCase) &&
                Regex.IsMatch(hover, @"\(2/" + station.m_maxOre + @"\)\s+12\s*(?:s\b|초)"),
                "Smelter countdown did not follow the native queue count: " + hover);
        });
        Snapshot(screenshots, "smelter-time-stock");
        CheckDisabledFacilityHover(f, station, ore, cooking: false);
        var shortcut = new Harmony("CraftFrom.Tests.HeldStationHoverModifier");
        try
        {
            shortcut.Patch(AccessTools.DeclaredMethod(typeof(ProductionExecution), "FillAllRequested"),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(AlwaysFillAll)));
            Check(API.IsStationFillAllRequested() && API.GetStationHoverPreview(station, false, true).Planned.Single() > 1,
                "Bulk fixture did not exercise multiple planned inputs");
            RunCrosshair(f, station, false);
            Quantity(ore, 7);
        }
        finally { shortcut.UnpatchSelf(); }
        Check(!Regex.IsMatch(PlainText(station.m_addWoodSwitch.GetHoverText()), @"00:12|12\s*(?:s\b|초)"),
            "Ore processing timer leaked to the fuel switch");
        if (!WithFineDining)
        {
            var pending = (Dictionary<ZDOID, List<ChestAuthority.Attempt>>)Unverified.GetValue(null);
            var attempt = new ChestAuthority.Attempt();
            var claim = new ChestAuthority.Claim { Target = station, Remote = true };
            attempt.Claims.Add(state.m_uid, claim);
            pending.Add(state.m_uid, new List<ChestAuthority.Attempt> { attempt });
            try
            {
                AssertReadOnly(f, station, () =>
                {
                    RunCrosshair(f, station, false);
                    CheckCardOwners(0);
                    Check(!Regex.IsMatch(PlainText(Hud.instance.m_hoverName.text), @"12\s*(?:s\b|초)") &&
                        pending.ContainsKey(state.m_uid) && !claim.PayloadVerified,
                        "Preview exposed an unverified countdown or changed the pending proof");
                });
            }
            finally { pending.Remove(state.m_uid); }
        }
        state.Set(ZDOVars.s_queued, 0);
        Check(!Regex.IsMatch(PlainText(station.m_addOreSwitch.GetHoverText()), @"00:12|12\s*(?:s\b|초)"),
            "Empty queue retained the previous timer");
        CheckWindmillTime(f, screenshots);
    }

    private static void CheckWindmillTime(Fixture f, bool screenshots)
    {
        var station = f.Windmill();
        Check(station && station.m_windmill && station.m_addOreSwitch && station.m_maxFuel == 0,
            "Expected the original wind-powered, fuel-free conversion station");
        var grain = ProductionPlanner.Inputs(station, false).First();
        f.Bag.RemoveAll(); f.Near.GetInventory().RemoveAll();
        f.Add(f.Bag, grain, 3, 0, 0);
        var state = State(station);
        station.m_secPerProduct = 20f;
        state.Set(ZDOVars.s_queued, 1); state.Set(ZDOVars.s_item0, grain.name);
        state.Set(ZDOVars.s_bakeTimer, 8f);
        Check(station.IsActive(), "Native windmill did not accept its active grain queue");

        // Drive the two actual inputs to Windmill.GetPowerOutput synchronously.
        // The native conversion, wind interpolation, switch and HUD stay intact.
        var wind = AccessTools.FieldRefAccess<EnvMan, Vector4>("m_wind");
        var cover = AccessTools.FieldRefAccess<Windmill, float>("m_cover");
        var originalWind = wind(EnvMan.instance);
        float originalCover = cover(station.m_windmill);
        const string anyTimer = @"(?<!\d)\d+\s*(?:s\b|초)|\d{2}:\d{2}";
        try
        {
            var testWind = originalWind; testWind.w = 1f;
            wind(EnvMan.instance) = testWind;
            cover(station.m_windmill) = .5f;
            Check(station.m_windmill.GetPowerOutput() == .5f, "Native wind output did not reach half power");
            f.Hover(station, false);
            RunCrosshair(f, station, false);
            string hover = PlainText(Hud.instance.m_hoverName.text);
            Check(Regex.Matches(hover, anyTimer).Count == 1 &&
                Regex.IsMatch(hover, @"\(1/" + station.m_maxOre + @"\)\s+24\s*(?:s\b|초)"),
                "Windmill needs exactly one 24-second next output at half power: " + hover);
            Quantity(grain, 3);
            Snapshot(screenshots, "windmill-half-power");
            Check(!station.m_addWoodSwitch && API.GetStationHoverPreview(station, true, false).Status == "unsupported",
                "Native windmill unexpectedly exposed a fuel input");
            cover(station.m_windmill) = 1f;
            Check(station.m_windmill.GetPowerOutput() == 0f, "Native windmill failed to stop in full cover");
            RunCrosshair(f, station, false);
            hover = PlainText(Hud.instance.m_hoverName.text);
            Check(!Regex.IsMatch(hover, anyTimer) && hover.Contains("(1/" + station.m_maxOre + ")"),
                "Stopped windmill retained an output estimate or lost its native queue count: " + hover);
        }
        finally { cover(station.m_windmill) = originalCover; wind(EnvMan.instance) = originalWind; }
    }

    private static void CookingProgressAndInputRows(Fixture f, bool screenshots)
    {
        var station = f.Cooking();
        var recipe = station.m_conversion.First(c => c?.m_from && c.m_to && c.m_cookTime >= 12f);
        var state = State(station);
        var input = recipe.m_from;
        f.Add(f.Bag, input, 2, 0, 0); f.Add(f.Near.GetInventory(), input, 5, 0, 0);
        station.m_requireFire = false;
        station.m_useFuel = true;
        state.Set(ZDOVars.s_fuel, 3f);
        state.Set("slot0", input.name); state.Set("slot0", recipe.m_cookTime - 12f);
        f.Hover(station, false);
        RunCrosshair(f, station, false);
        Quantity(input, 7);
        var slot = SlotCards().Single();
        Check(Labels(slot).Any(label => Regex.IsMatch(label, @"(?<!\d)12\s*(?:s\b|초)")),
            "Cooking slot did not display 12 seconds: " + string.Join(", ", Labels(slot)));
        Canvas.ForceUpdateCanvases();
        var slotRect = (RectTransform)slot.parent;
        var inputRect = (RectTransform)InputCards().Single().parent;
        Check(Math.Abs(slotRect.anchoredPosition.x - inputRect.anchoredPosition.x) < .1f &&
            slotRect.anchoredPosition.y > inputRect.anchoredPosition.y + 70f,
            $"Input row was not separately positioned under progress: {slotRect.anchoredPosition} / {inputRect.anchoredPosition}");
        Snapshot(screenshots, "cooking-progress-stock");
        CheckDisabledFacilityHover(f, station, input, cooking: true);

        var shortcut = new Harmony("CraftFrom.Tests.HeldCookingHoverModifier");
        try
        {
            shortcut.Patch(AccessTools.DeclaredMethod(typeof(ProductionExecution), "FillAllRequested"),
                prefix: new HarmonyMethod(typeof(StationHoverChecks), nameof(AlwaysFillAll)));
            RunCrosshair(f, station, false);
            Quantity(input, 7);
            Check(SlotCards().Length == 1, "Modifier changed the occupied-slot count");
        }
        finally { shortcut.UnpatchSelf(); }

        var rows = Plugin.HoverRows;
        if (WithFineDining)
        {
            var assembly = Chainloader.PluginInfos["sighsorry.FineDining"].Instance.GetType().Assembly;
            rows = (ConfigEntry<int>)AccessTools.Property(assembly.GetType("FineDining.StationModule", true), "CookingStationRows").GetValue(null);
        }
        int previousRows = rows.Value;
        try
        {
            rows.Value = 1;
            RunCrosshair(f, station, false);
            CheckCardOwners(1);
            Check(SlotCards().Length == 1 && InputCards().Length == 0, "Progress did not reserve the only configured row");
            rows.Value = 0;
            RunCrosshair(f, station, false);
            CheckCardOwners(0);
        }
        finally { rows.Value = previousRows; }

        station.m_requireFire = true; station.m_useFuel = false;
        state.Set(ZDOVars.s_fuel, 0f);
        RunCrosshair(f, station, false);
        CheckCardOwners(1);
        Check(API.GetStationHoverPreview(station, false, false).Status == "need-fire" &&
            SlotCards().Length == 1 && InputCards().Length == 0, "Unlit station lost progress or offered unreachable inputs");
        Snapshot(screenshots, "cooking-blocked-progress");

        station.m_requireFire = false;
        state.Set("slot0", recipe.m_to.name); state.Set("slotstatus0", 1);
        RunCrosshair(f, station, false);
        CheckCardOwners(1);
        Check(API.GetStationHoverPreview(station, false, false).Status == "collect" &&
            InputCards().Length == 0 && SlotCards().Length == 1 &&
            Labels(SlotCards().Single()).Contains(Localization.instance.Localize(recipe.m_to.m_itemData.m_shared.m_name)),
            "Cooked item was replaced by stocked input cards");
        if (!WithFineDining) Check(StationHoverTime.CookingSlots(station).Single().CollectNext,
            "Standalone cooked slot was not marked as the next pickup");

        var oven = f.Oven();
        var ovenInput = ProductionPlanner.Inputs(oven, false).First();
        f.Bag.RemoveAll(); f.Near.GetInventory().RemoveAll();
        f.Add(f.Bag, ovenInput, 3, 0, 0);
        State(oven).Set(ZDOVars.s_fuel, 3f);
        f.Hover(oven, false);
        Hovering(f.Player) = oven.gameObject;
        Check(!StationHoverUi.TryResolve(oven.gameObject, out _, out _),
            "Oven body with a separate food switch resolved as an insertion target");
        AccessTools.DeclaredMethod(typeof(Hud), "UpdateCrosshair").Invoke(Hud.instance, new object[] { f.Player, 0f });
        LayoutFineDining();
        CheckCardOwners(0);
        f.Hover(oven, false);
        RunCrosshair(f, oven, false);
        Quantity(ovenInput, 3);
    }

    private static void CheckDisabledFacilityHover(Fixture f, Component station, ItemDrop input, bool cooking)
    {
        Plugin.BuildingAndProductionEnabled.Value = false;
        try
        {
            RunCrosshair(f, station, false);
            if (WithFineDining)
            {
                CheckCardOwners(1);
                Check(Labels(InputCards().Single()).SequenceEqual(new[] { Localization.instance.Localize(input.m_itemData.m_shared.m_name) }) &&
                    SlotCards().Length == (cooking ? 1 : 0), "FineDining did not resume its own facility hints");
            }
            else
            {
                CheckCardOwners(0);
                Check(!PlainText(Hud.instance.m_hoverName.text).Contains("12s"), "Disabled CraftFrom left a facility timer visible");
            }
        }
        finally { Plugin.BuildingAndProductionEnabled.Value = true; }
        RunCrosshair(f, station, false);
        Quantity(input, 7);
    }
}
