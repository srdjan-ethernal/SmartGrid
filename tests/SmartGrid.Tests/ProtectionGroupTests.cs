using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

public class ProtectionGroupTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 19, 0, 0);

    /// <summary>The rural sample, where the relay of TSD/D11 has a second group with a lower pickup for the reserve supply.</summary>
    private static GridModel WithGroup(double pickup = 70)
    {
        var model = SampleGrid.CreateWithProtection();
        var d11 = model.SwitchById("TSD/D11").Index;
        return model.WithProtections([.. model.Protections.Select(p => p.Switch == d11 ? p with { Group2 = new Protection(d11, pickup, 1.1, null, 0) } : p)]);
    }

    private static int Switch(GridModel model, string id) => model.SwitchById(id).Index;

    private static IEnumerable<Alarm> Alarms(GridEngine engine, string key) => engine.Snapshot.Alarms.Where(a => a.Key == key && a.Active);

    [Fact]
    public void The_reserve_needs_the_second_group_and_the_normal_state_the_first()
    {
        var model = WithGroup();
        var engine = new GridEngine(model, Evening, warmUp: false);
        var d11 = Switch(model, "TSD/D11");
        Assert.True(engine.HasProtectionGroups);
        var normal = Assert.Single(engine.ProtectionGroups());
        Assert.Equal((1, 1, false), (normal.Active, normal.Wanted, normal.Change));

        // D1 takes over the whole of B1, and with group 1 its relay does not see a fault at the far end.
        Assert.True(engine.Operate(Switch(model, "TSB/B11"), false, "ana").Ok);
        Assert.True(engine.Operate(Switch(model, "B16/D16"), true, "ana").Ok);
        var reserve = Assert.Single(engine.ProtectionGroups());
        Assert.Equal((1, 2, true), (reserve.Active, reserve.Wanted, reserve.Change));
        Assert.Contains("Ne vidi", reserve.Reason);
        Assert.Single(Alarms(engine, "group:TSD/D11"));
        Assert.Single(Alarms(engine, "blind:TSD/D11"));

        Assert.True(engine.SetProtectionGroup(d11, 2, "ana").Ok);
        Assert.Equal(2, engine.ActiveGroup(d11));
        Assert.Empty(Alarms(engine, "group:TSD/D11"));
        Assert.Empty(Alarms(engine, "blind:TSD/D11"));
        var now = engine.StudyProtection(normal: false).Single(c => c.Id == "TSD/D11");
        Assert.Equal(70, now.Settings!.PickupA);
        Assert.DoesNotContain(now.Issues, i => i.Serious);
        Assert.Equal(180, engine.StudyProtection(normal: true).Single(c => c.Id == "TSD/D11").Settings!.PickupA);
        Assert.False(engine.SetProtectionGroup(d11, 2, "ana").Ok);

        // Back in the normal state the first group fits, so it is asked for again.
        Assert.True(engine.Operate(Switch(model, "B16/D16"), false, "ana").Ok);
        Assert.True(engine.Operate(Switch(model, "TSB/B11"), true, "ana").Ok);
        var back = Assert.Single(engine.ProtectionGroups());
        Assert.Equal((2, 1), (back.Active, back.Wanted));
        Assert.Single(Alarms(engine, "group:TSD/D11"));
    }

    [Fact]
    public void In_a_simulation_the_system_may_switch_the_groups_itself_and_keeps_them_in_the_saved_state()
    {
        var model = WithGroup();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.True(engine.SetProtectionGroupsAuto(true, "ana").Ok);
        engine.Operate(Switch(model, "TSB/B11"), false, "ana");
        engine.Operate(Switch(model, "B16/D16"), true, "ana");
        Assert.Equal(2, engine.ActiveGroup(Switch(model, "TSD/D11")));
        Assert.Contains(engine.Snapshot.Events, e => e.Source == "Zaštita" && e.Text.Contains("uključena grupa 2"));
        Assert.Empty(Alarms(engine, "group:TSD/D11"));

        var state = engine.PrepareSave().State;
        Assert.Equal(["TSD/D11"], state.ProtectionGroup2);
        var again = GridEngine.Restore(model, state, [], []);
        Assert.Equal(2, again.ActiveGroup(Switch(model, "TSD/D11")));
        Assert.True(again.ProtectionGroupsAuto);
    }

    [Fact]
    public void A_second_group_that_does_not_fit_either_is_said_so()
    {
        var model = WithGroup(pickup: 175);
        var engine = new GridEngine(model, Evening, warmUp: false);
        engine.Operate(Switch(model, "TSB/B11"), false, "ana");
        engine.Operate(Switch(model, "B16/D16"), true, "ana");
        var advice = Assert.Single(engine.ProtectionGroups());
        Assert.True(advice.NeitherFits);
        Assert.False(advice.Change);
        Assert.Contains("ni jedna", Assert.Single(Alarms(engine, "group:TSD/D11")).Text);
    }

    [Fact]
    public void The_second_group_goes_through_the_excel_file_and_is_checked()
    {
        var model = WithGroup();
        var back = ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(model)), "x");
        var relay = back.Model!.ProtectionOf(back.Model.SwitchById("TSD/D11").Index)!;
        Assert.Equal((70, 1.1), (relay.Group2!.PickupA, relay.Group2.TimeS));
        Assert.Null(back.Model.ProtectionOf(back.Model.SwitchById("TSB/B11").Index)!.Group2);

        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        var sheet = book.Worksheet("Zaštita");
        var row = sheet.RowsUsed().First(r => r.Cell(1).GetString() == "TSD/D11");
        var time = sheet.Row(1).CellsUsed().First(c => c.GetString() == "t> grupa 2 (s)").Address.ColumnNumber;
        row.Cell(time).Clear();
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        var wrong = ExcelNetwork.Import(stream, "x");
        Assert.Contains(wrong.Messages, m => m.Level == MessageLevel.Error && (m.Text.Contains("t> grupa 2") || m.Place.Contains("Zaštita")));
    }

    [Fact]
    public void The_relay_without_a_second_group_cannot_switch()
    {
        var model = SampleGrid.CreateWithProtection();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.False(engine.HasProtectionGroups);
        Assert.Empty(engine.ProtectionGroups());
        Assert.False(engine.SetProtectionGroup(Switch(model, "TSD/D11"), 2, "ana").Ok);
    }
}
