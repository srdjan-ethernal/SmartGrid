using SmartGrid.Core;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

public sealed class PlanMarksTests
{
    private static readonly DateTime Day = new(2026, 12, 21);

    private static PlannedOutage Work(int id, string element, int hour, WorkPlanStatus? status = null, OrderStatus order = OrderStatus.Open, WorkProgram? program = null)
    {
        var row = new OrderRow { Id = id, Element = element, Title = $"Radovi {id}", NeedsIsolation = true, Status = order, PlannedFrom = Day.AddHours(hour), PlannedTo = Day.AddHours(hour + 4) };
        if (status is null) return new(row, null);
        var plan = new WorkPlanRow { OrderId = id, Status = status.Value };
        if (program is not null) plan.Keep(program);
        return new(row, plan);
    }

    [Fact]
    public void Planned_work_shows_its_place_and_who_stays_without_supply()
    {
        var model = SampleGrid.Create();
        var program = new WorkProgram("Z13-Z14", Day.AddHours(8), Day.AddHours(12), [], [], [],
            [new("Z14", "Dom zdravlja", 45), new("X99", "Nema je", 1)], [new("Z15", "Park", 290)], 50, 98, 120, null);
        var marks = PlanMarks.Create(model, [
            Work(1, "Z13-Z14", 8, WorkPlanStatus.Approved, program: program),
            Work(2, " z16 ", 6),
            Work(3, "Z12", 9, order: OrderStatus.Cancelled),
            Work(4, "Z12", 10, WorkPlanStatus.Completed),
            Work(5, "X1-X2", 11, WorkPlanStatus.Submitted),
        ], Day, Day.AddDays(7));

        Assert.Equal([2, 1], marks.Works.Select(w => w.Order));
        Assert.Equal(1, marks.Unplaced);
        var section = Assert.IsType<PlannedPlace>(marks.Of(ElementKind.Section, model.BranchById("Z13-Z14").Index));
        Assert.True(section.Calculated);
        Assert.Equal(46, section.Customers);
        Assert.Equal([model.BusById("Z14").Index], section.Dark);
        Assert.Contains(model.BusById("Z15").Index, marks.Brief);
        Assert.Equal(model.Map!.Along(model.BranchById("Z13-Z14"), 0.5), section.At);

        var station = marks.Works[0];
        Assert.Equal(ElementKind.Station, station.Element.Kind);
        Assert.False(station.Calculated);
        Assert.Equal("21.12. 06:00–10:00", MapView.PlanText(station));
        Assert.Contains("program isključenja nije izračunat", MapView.PlanLabel([station]));
        Assert.Contains("46 potrošača bez napona", MapView.PlanLabel([section]));
        Assert.Equal("Danas", PlanMarks.Period(1));
    }
}
