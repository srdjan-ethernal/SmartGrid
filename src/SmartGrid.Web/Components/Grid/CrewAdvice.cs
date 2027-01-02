using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <param name="Distance">Metres as the crow flies from where the crew is, or will be when it is free.</param>
/// <param name="FreeAt">When it can set off: now for a free crew, the planned end of its work for a busy one.</param>
/// <param name="Arrival">When it could be at the place; null when that cannot be told.</param>
public sealed record CrewOption(MarkedCrew Crew, double? Distance, DateTime? FreeAt, TimeSpan? Travel, DateTime? Arrival, string Note);

/// <summary>
/// Which crew could be at the place of an order first. A crew is placed by its orders only, so the advice is as good as
/// the orders are kept. The speed comes from earlier trips of the crews, between the last place and the next one.
/// </summary>
public sealed record CrewAdvice(IReadOnlyList<CrewOption> Options, double SpeedKmh, int SpeedSamples)
{
    /// <summary>Roads are longer than the straight line.</summary>
    public const double RoadFactor = 1.3, DefaultSpeedKmh = 30;
    public const int MinSamples = 5, HistoryDays = 90;

    /// <summary>A crew that has worked for a whole day is never proposed; a person may still choose it.</summary>
    public CrewOption? Best => Options.FirstOrDefault(o => o.Arrival is not null && !(o.Crew.Tired >= SmartGrid.Core.Learning.CrewHours.Most));
    /// <summary>There would be one to propose if it were not for the rest.</summary>
    public bool OnlyTired => Best is null && Options.Any(o => o.Arrival is not null);

    public string SpeedText => SpeedSamples >= MinSamples
        ? L($"Put se računa sa {SpeedKmh:0} km/h, kao u proseku {SpeedSamples} ranijih polazaka, i putevima 30% dužim od vazdušne linije.")
        : L($"Put se računa sa {DefaultSpeedKmh:0} km/h, jer nema dovoljno zabeleženih polazaka i dolazaka, i putevima 30% dužim od vazdušne linije.");

    public static CrewAdvice? Create(GridModel model, CrewMarks marks, OrderRow order, DateTime now, IEnumerable<OrderRow> history) =>
        Create(model, marks, order, now, Speed(model, history));

    /// <param name="usual">The speed, when it is already known.</param>
    public static CrewAdvice? Create(GridModel model, CrewMarks marks, OrderRow order, DateTime now, (double Kmh, int Samples) usual)
    {
        if (model.Map is not { } map || GridElement.Find(model, order.Element) is not { } element) return null;
        var target = map.At(model, element);
        var (speed, samples) = usual;
        TimeSpan TravelOf(double metres) => TimeSpan.FromHours(metres * RoadFactor / 1000 / speed);

        var options = new List<CrewOption>();
        foreach (var crew in marks.Crews.Where(c => c.Order?.Id != order.Id))
        {
            if (crew.At is not { } at)
            {
                options.Add(new(crew, null, null, null, null, crew.Order is { } o ? L($"Ima nalog {o.Id}, mesto nije poznato.") : L("Mesto nije poznato: nije skoro završila nalog u mreži.")));
                continue;
            }
            var distance = map.Metres(at, target);
            var travel = TravelOf(distance);
            if (crew.Free)
                options.Add(new(crew, distance, now, travel, now + travel, L($"Slobodna, kod {crew.Element!.Name}{(crew.Since is { } s ? L($" od {s:HH:mm}") : "")}.")));
            else if (crew is { Where: CrewWhere.Working, Order: { PlannedTo: { } end } busy } && end > now - TimeSpan.FromMinutes(1))
                options.Add(new(crew, distance, end, travel, end + travel, L($"Radi na nalogu {busy.Id} kod {crew.Element!.Name}, planirano do {end:HH:mm}.")));
            else
                options.Add(new(crew, distance, null, travel, null, crew.Where switch
                {
                    CrewWhere.Working => L($"Radi na nalogu {crew.Order!.Id} kod {crew.Element!.Name}, kraj nije planiran."),
                    CrewWhere.EnRoute => L($"Na putu ka nalogu {crew.Order!.Id}."),
                    _ => L($"Čeka je nalog {crew.Order!.Id}."),
                }));
        }
        for (var i = 0; i < options.Count; i++)
            if (options[i].Crew.Tired is { } hours) options[i] = options[i] with { Note = options[i].Note + " " + L($"Na poslu je već {hours:0.0} h.") };
        // A crew that is tired comes after those that are not, however near it is.
        return new([.. options.OrderBy(o => o.Arrival is null).ThenBy(o => o.Crew.Tired is not null).ThenBy(o => o.Arrival).ThenBy(o => o.Distance is null).ThenBy(o => o.Distance)], speed, samples);
    }

    /// <summary>The usual speed of the crews, from trips whose start and end place are known.</summary>
    public static (double Kmh, int Samples) Speed(GridModel model, IEnumerable<OrderRow> history)
    {
        if (model.Map is not { } map) return (DefaultSpeedKmh, 0);
        var finished = history.Where(o => o is { Status: OrderStatus.Done, CrewId: not null, FinishedAt: not null }).ToList();
        var speeds = new List<double>();
        foreach (var order in finished)
        {
            var departed = order.Log.Where(l => l.Text == WorkOrders.LogDeparted).Select(l => (DateTime?)l.Time).Min();
            var arrived = order.Log.Where(l => l.Text.StartsWith(WorkOrders.LogArrived)).Select(l => (DateTime?)l.Time).Min() ?? order.StartedAt;
            if (departed is not { } from || arrived is not { } to || to <= from) continue;
            // Where the crew set off from: the order it had finished last before that.
            var before = finished.Where(o => o.CrewId == order.CrewId && o.Id != order.Id && o.FinishedAt <= from && from - o.FinishedAt <= CrewMarks.LastPlaceFor)
                .MaxBy(o => o.FinishedAt);
            if (before is null || GridElement.Find(model, before.Element) is not { } start || GridElement.Find(model, order.Element) is not { } end) continue;
            var metres = map.Metres(map.At(model, start), map.At(model, end)) * RoadFactor;
            if (metres < 300) continue;
            var kmh = metres / 1000 / (to - from).TotalHours;
            if (kmh is >= 5 and <= 120) speeds.Add(kmh);
        }
        if (speeds.Count < MinSamples) return (DefaultSpeedKmh, speeds.Count);
        speeds.Sort();
        return (speeds[speeds.Count / 2], speeds.Count);
    }
}
