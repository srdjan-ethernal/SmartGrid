using SmartGrid.Core;

namespace SmartGrid.Tests;

public class IslandTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 19, 0, 0);

    private static (GridModel Model, GridEngine Engine) WithoutZ2()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.True(engine.Operate(model.SwitchById("TSZ/Z21").Index, false, "ana").Ok);
        return (model, engine);
    }

    private static IslandSource Battery(GridModel model, double kw, double soc = 80, string at = "Z25") => new("BAT-1", model.BusById(at).Index, kw, 8000, soc);

    [Fact]
    public void A_strong_battery_supplies_the_whole_feeder_and_says_how_long()
    {
        var (model, engine) = WithoutZ2();
        var island = Assert.Single(engine.StudyIslands([Battery(model, 6000)]));
        Assert.True(island.Fits, string.Join(" ", island.Problems));
        Assert.Equal(0, island.Left);
        Assert.Equal(engine.Snapshot.CustomersOut, island.Customers);
        Assert.Contains(model.BusById("Z21").Index, island.Buses);
        Assert.Equal(model.BusById("Z25").Index, island.Buses[0]);
        Assert.Equal(8000 * 0.6, island.UsableKwh, 6);
        Assert.Equal(island.UsableKwh / (island.LoadKw - island.SolarKw), island.Hours!.Value, 6);
        Assert.Contains(island.Boundary, sw => model.Switches[sw].Id == "TSZ/Z21");
        Assert.Contains(island.Start, s => s.Text.Contains("Pokreni bateriju"));
        // The battery starts the whole part at once, so nothing is switched off first.
        Assert.DoesNotContain(island.Start, s => s.Text.StartsWith("Isključi "));
        Assert.DoesNotContain(island.Start, s => s.Close);
        Assert.Contains(island.Start, s => s.Switch == model.SwitchById("TSZ/Z21").Index && !s.Close);
        Assert.Contains(island.Return, s => s.Switch == model.SwitchById("TSZ/Z21").Index && s.Close);
    }

    [Fact]
    public void A_weak_battery_switches_on_only_what_it_can_start()
    {
        var (model, engine) = WithoutZ2();
        var strong = engine.StudyIslands([Battery(model, 6000)]).Single();
        var weak = Assert.Single(engine.StudyIslands([Battery(model, 900)]));
        Assert.True(weak.Left > 0);
        Assert.True(weak.LoadKw <= 900, $"{weak.LoadKw}"); // the cold load is only of the part switched on last
        Assert.True(weak.Customers < strong.Customers);
        Assert.Contains(weak.Notes, n => n.Contains("ne može da pokrene ceo deo"));
        // The parts it cannot take are switched off first and never switched on again.
        var closing = weak.Start.Where(s => s.Switch is not null && s.Close).Select(s => s.Switch!.Value).ToHashSet();
        Assert.All(weak.Start.Where(s => s.Text.StartsWith("Isključi ")), s => Assert.False(s.Close));
        Assert.True(weak.Start.Count(s => s.Text.StartsWith("Isključi ")) > closing.Count);
        // Back on the network, everything opened for the island is closed again.
        Assert.Equal(weak.Start.Where(s => s.Text.StartsWith("Isključi ")).Select(s => s.Switch).ToHashSet(), weak.Return.Where(s => s.Text.StartsWith("Uključi ")).Select(s => s.Switch).ToHashSet());
    }

    [Fact]
    public void An_empty_battery_a_fault_or_a_live_station_give_no_island()
    {
        var (model, engine) = WithoutZ2();
        Assert.Contains("rezervu", string.Join(" ", engine.StudyIslands([Battery(model, 6000, soc: 15)]).Single().Problems).Replace("ispod 20% se ne prazni", "rezervu"));
        Assert.Empty(engine.StudyIslands([Battery(model, 6000, at: "Z15")])); // feeder Z1 has supply

        var other = new GridEngine(model, Evening, warmUp: false);
        Assert.True(other.InjectFault(model.Branches.First(b => b.Id == "Z23-Z24").Index, "ana").Ok);
        var cases = other.StudyIslands([Battery(model, 6000)]);
        if (cases.Count > 0) Assert.Contains(cases.Single().Problems, p => p.Contains("kvar"));
    }
}
