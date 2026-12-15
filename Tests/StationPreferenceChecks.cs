using System.Linq;
using HarmonyLib;

namespace CraftFrom.Tests;

internal static partial class ProductionWorkflow
{
    private static void StationPreferenceCases(Fixture f)
    {
        f.Case(nameof(PreferredOrePreviewAndPayment), () => PreferredOrePreviewAndPayment(f));
        f.Case(nameof(PreferredCookingInput), () => PreferredCookingInput(f));
        f.Case(nameof(PreferredFermenterInput), () => PreferredFermenterInput(f));
        f.Case(nameof(PreferredShieldFuel), () => PreferredShieldFuel(f));
        f.Case(nameof(PreferredBulkOrder), () => WithFillAll(() => PreferredBulkOrder(f)));
    }

    private static void PreferredOrePreviewAndPayment(Fixture f)
    {
        var first = f.Smelter();
        var station = f.Smelter();
        first.m_maxOre = 1;
        station.m_maxOre = 6;
        var inputs = f.Inputs(first);
        var a = inputs[0];
        var b = inputs[1];
        var ordinary = f.Add(f.Box, a, 3);
        var preferred = f.Add(f.Box, b, 1);
        f.ExpectInputs(station, a, b);
        var selected = f.Add(f.Bag, b, 1);
        Call(AddOre, first, null, f.Player, selected);
        Check(State(first).GetString("item0") == b.name && !f.Bag.ContainsItem(selected) &&
            StationPreference.For(station, false) == b.name && StationPreference.For(first, true) == null &&
            StationPreference.For(f.Cooking(), false) == null,
            "The accepted ore did not follow the smelter prefab or leaked to a different input");

        var rejected = f.Add(f.Bag, a, 1);
        Call(AddOre, first, null, f.Player, rejected);
        Check(f.Bag.ContainsItem(rejected) && StationPreference.For(station, false) == b.name,
            "A full smelter learned a rejected explicit ore");
        // Make a real payment fail at the receiver as well as at the initial capacity check.
        var veto = new Harmony("CFC.Tests.StationPreference.ReceiverVeto");
        rejectedStation = station;
        rejectedPayment = () => !f.Bag.ContainsItem(rejected);
        receiverRejected = receiverSawPayment = false;
        try
        {
            veto.Patch(AccessTools.DeclaredMethod(typeof(Smelter), "RPC_AddOre"),
                prefix: new HarmonyMethod(typeof(ProductionWorkflow), nameof(RejectOreReceiver)));
            Call(AddOre, station, null, f.Player, rejected);
            Check(receiverRejected && receiverSawPayment && f.Bag.ContainsItem(rejected) &&
                State(station).GetInt(ZDOVars.s_queued) == 0 && StationPreference.For(station, false) == b.name,
                "A rolled-back direct payment altered the remembered ore");
        }
        finally
        {
            veto.UnpatchSelf();
            rejectedStation = null;
            rejectedPayment = null;
        }
        var fuel = f.Add(f.Bag, first.m_fuelItem, 1);
        Call(AddFuel, first, null, f.Player, fuel);
        Check(!f.Bag.ContainsItem(fuel) && StationPreference.For(first, true) == null &&
            StationPreference.For(first, false) == b.name, "Fuel changed the ore preference");

        var state = State(station);
        f.ExpectInputs(station, a, b);
        Call(AddOre, station, null, f.Player, null);
        Check(state.GetString("item0") == a.name && !f.Bag.ContainsItem(rejected) && f.Box.ContainsItem(preferred) &&
            StationPreference.For(station, false) == b.name, "Automatic backpack use lost priority or changed the preference");
        f.ExpectInputs(station, b, a);
        var preview = API.GetStationHoverPreview(station, false, false);
        Check(preview.NextIndex == 0 && preview.Items[0] == b && preview.Available[0] == 1 &&
            preview.Backpack[0] == 0 && preview.Planned[0] == 1 && preview.Planned.Sum() == 1,
            "The upcoming preferred chest payment was not shown");
        Call(AddOre, station, null, f.Player, null);
        Check(state.GetString("item1") == b.name && !f.Box.ContainsItem(preferred) && ordinary.m_stack == 3,
            "The smelter did not debit the preferred chest ore exactly once");
        f.ExpectInputs(station, a);
        Call(AddOre, station, null, f.Player, null);
        Check(state.GetString("item2") == a.name && ordinary.m_stack == 2 && StationPreference.For(station, false) == b.name,
            "A missing preferred ore blocked the fallback or the automatic fallback replaced the preference");
        var restocked = f.Add(f.Box, b, 2);
        // Another world can omit a conversion added by a mod while the chest still has the item.
        var conversions = station.m_conversion;
        try
        {
            station.m_conversion = conversions.Where(c => c?.m_from != b).ToList();
            f.ExpectInputs(station, a);
            Check(StationPreference.For(station, false) == b.name, "A missing recipe erased the preference");
        }
        finally { station.m_conversion = conversions; }
        f.ExpectInputs(station, b, a);
        Call(AddOre, station, null, f.Player, null);
        Check(state.GetString("item3") == b.name && restocked.m_stack == 1 && ordinary.m_stack == 2,
            "Restocking the selected ore did not restore its priority");
        var next = f.Add(f.Bag, a, 1);
        Call(AddOre, station, null, f.Player, next);
        Check(state.GetString("item4") == a.name && StationPreference.For(first, false) == a.name,
            "A newer accepted explicit item did not replace the previous choice");
    }

    private static void PreferredCookingInput(Fixture f)
    {
        var station = f.Cooking();
        station.m_requireFire = false;
        var inputs = f.Inputs(station);
        var selected = f.Add(f.Bag, inputs[1], 1);
        var other = f.Add(f.Box, inputs[0], 1);
        var stored = f.Add(f.Box, inputs[1], 1);
        Call(UseFood, station, f.Player, selected);
        Check(State(station).GetString("slot0") == inputs[1].name && !f.Bag.ContainsItem(selected) &&
            StationPreference.For(station, false) == inputs[1].name &&
            StationPreference.For(f.Cooking(fuel: true), false) == null, "Cooking preference crossed station prefabs");
        Call(Cook, station, f.Player);
        Check(State(station).GetString("slot1") == inputs[1].name && !f.Box.ContainsItem(stored) && f.Box.ContainsItem(other),
            "Cooking did not follow the last successfully used food");
        f.CheckPlan(station, 1, inputs[1]);
    }

    private static void PreferredFermenterInput(Fixture f)
    {
        var first = f.Fermenter();
        var next = f.Fermenter();
        var inputs = f.Inputs(first);
        var selected = f.Add(f.Bag, inputs[1], 1);
        var other = f.Add(f.Box, inputs[0], 1);
        var stored = f.Add(f.Box, inputs[1], 1);
        first.UseItem(f.Player, selected);
        Check(State(first).GetInt(ZDOVars.s_content) == inputs[1].name.GetStableHashCode() && !f.Bag.ContainsItem(selected),
            "The first barrel did not accept the explicitly used recipe");
        WithCover(next, () => next.Interact(f.Player, false, false));
        Check(State(next).GetInt(ZDOVars.s_content) == inputs[1].name.GetStableHashCode() &&
            !f.Box.ContainsItem(stored) && f.Box.ContainsItem(other), "The next barrel ignored the last explicit recipe");
    }

    private static void PreferredShieldFuel(Fixture f)
    {
        var station = f.Shield();
        station.m_maxFuel = 5;
        State(station).Set(ZDOVars.s_fuel, 0f);
        var inputs = station.m_fuelItems.Where(i => i).Distinct().Take(2).ToArray();
        var selected = f.Add(f.Bag, inputs[1], 1);
        var other = f.Add(f.Box, inputs[0], 1);
        var stored = f.Add(f.Box, inputs[1], 1);
        station.m_addFuelSwitch.UseItem(f.Player, selected);
        Check(!f.Bag.ContainsItem(selected) && StationPreference.For(station, true) == inputs[1].name &&
            StationPreference.For(station, false) == null, "Explicit shield fuel did not remain scoped to its fuel input");
        station.m_addFuelSwitch.Interact(f.Player, false, false);
        Check(State(station).GetFloat(ZDOVars.s_fuel) == 2f && !f.Box.ContainsItem(stored) && f.Box.ContainsItem(other),
            "The shield generator did not use the last explicit fuel first");
    }

    private static void PreferredBulkOrder(Fixture f)
    {
        var first = f.Smelter();
        var station = f.Smelter();
        station.m_maxOre = 5;
        var inputs = f.Inputs(first);
        var a = inputs[0];
        var b = inputs[1];
        var selected = f.Add(f.Bag, b, 1);
        Call(AddOre, first, null, f.Player, selected);
        Check(!f.Bag.ContainsItem(selected) && StationPreference.For(station, false) == b.name,
            "An explicit bulk insertion did not remember its accepted stack");
        var hand = f.Add(f.Bag, a, 1);
        var carrier = f.Add(f.Bag, ObjectDB.instance.GetItemPrefab("Hammer").GetComponent<ItemDrop>(), 1);
        var contents = new Inventory("test carrier", null, 1, 1);
        var carried = f.Add(contents, a, 1);
        int saves = 0;
        using var provider = API.RegisterCarriedMaterialSource("CFC.Tests.StationPreference", _ => carrier, (_, __) => contents,
            (_, __, inventory) => inventory == contents, (_, __, ___) => ++saves);
        var ordinary = f.Add(f.Box, a, 2);
        var preferred = f.Add(f.Box, b, 2);
        var preview = API.GetStationHoverPreview(station, false, true);
        Check(preview.NextIndex == 0 && preview.Items.SequenceEqual(new[] { a, b }) &&
            preview.Backpack.SequenceEqual(new[] { 2, 0 }) && preview.Planned.SequenceEqual(new[] { 3, 2 }) && saves == 0,
            "Bulk preview moved chest items ahead of carried materials or mutated the carrier");
        Call(AddOre, station, null, f.Player, null);
        var state = State(station);
        var expected = new[] { a.name, a.name, b.name, b.name, a.name };
        Check(state.GetInt(ZDOVars.s_queued) == expected.Length &&
            expected.Select((name, i) => state.GetString("item" + i) == name).All(matches => matches) &&
            !f.Bag.ContainsItem(hand) && !contents.ContainsItem(carried) && saves == 1 &&
            !f.Box.ContainsItem(preferred) && ordinary.m_stack == 1 && StationPreference.For(station, false) == b.name,
            "Bulk fill lost backpack, carried, preferred chest and ordinary chest order or exceeded capacity");

        f.Add(f.Box, b, 1);
        f.ExpectInputs(first, b, a);
        StationPreference.Reset();
        Check(StationPreference.For(first, false) == null, "The dedicated server retained a test player's choice");
        f.ExpectInputs(first, a, b);
    }
}
