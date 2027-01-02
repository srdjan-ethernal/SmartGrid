namespace SmartGrid.Core;

/// <param name="Rank">0 for work that can wait, 3 for urgent work.</param>
/// <param name="At">Null when the place is not on the map.</param>
/// <param name="From">Work agreed for this hour. It does not begin sooner, nor much later.</param>
/// <param name="Due">Later than this costs, but is not forbidden.</param>
/// <param name="Crew">The only crew that may do it, null for any.</param>
public sealed record DayJob(int Id, int Rank, DiagramPoint? At, TimeSpan Length, DateTime? From = null, DateTime? Due = null, int? Crew = null);

/// <param name="Free">When it can set off.</param>
public sealed record DayCrew(int Id, DateTime Free, DiagramPoint? At)
{
    /// <summary>A crew that has been at work for long gets no more work that would end later. Null for a rested one.</summary>
    public DateTime? Until { get; init; }
}

/// <param name="Km">Null when one of the two places is not known; an ordinary trip is counted then.</param>
public sealed record DayStop(DayJob Job, double? Km, DateTime Arrive, DateTime Start, DateTime End);

public sealed record DayRoute(DayCrew Crew, IReadOnlyList<DayStop> Stops);

/// <param name="Left">Jobs that no crew can do before the end of the day.</param>
public sealed record DayPlan(IReadOnlyList<DayRoute> Routes, IReadOnlyList<DayJob> Left)
{
    /// <summary>How late a crew may come to work agreed for an hour.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);
    /// <summary>For a trip whose length nobody can tell.</summary>
    public static readonly TimeSpan UnknownTrip = TimeSpan.FromMinutes(20);
    private static readonly double[] Weights = [1, 2, 6, 30];
    private const int Passes = 4;

    /// <summary>
    /// Shares the jobs among the crews: what is urgent waits the least, and the crews drive as little as possible. Every job goes to the
    /// place where it costs least, and then each is tried once more everywhere, until nothing gets better.
    /// </summary>
    /// <param name="metres">Along the roads.</param>
    public static DayPlan Create(IReadOnlyList<DayJob> jobs, IReadOnlyList<DayCrew> crews, DateTime end, Func<DiagramPoint, DiagramPoint, double> metres, double kmh)
    {
        var routes = crews.Select(_ => new List<DayJob>()).ToArray();
        var costs = new double[crews.Count];
        (int Crew, int At, double Gain)? Best(DayJob job)
        {
            (int, int, double)? best = null;
            for (var c = 0; c < crews.Count; c++)
            {
                if (job.Crew is { } own && own != crews[c].Id) continue;
                for (var at = 0; at <= routes[c].Count; at++)
                {
                    routes[c].Insert(at, job);
                    var cost = Cost(crews[c], routes[c]);
                    routes[c].RemoveAt(at);
                    if (cost is { } total && total - costs[c] is var more && (best is null || more < best.Value.Item3 - 1e-9)) best = (c, at, more);
                }
            }
            return best;
        }
        void Put(DayJob job, int crew, int at)
        {
            routes[crew].Insert(at, job);
            costs[crew] = Cost(crews[crew], routes[crew])!.Value;
        }

        List<DayJob> left = [];
        // Agreed hours cannot give way, so they go first; then by urgency.
        foreach (var job in jobs.OrderBy(j => j.From is null).ThenByDescending(j => j.Rank).ThenBy(j => j.From ?? j.Due ?? DateTime.MaxValue).ThenBy(j => j.Id))
            if (Best(job) is { } b) Put(job, b.Crew, b.At);
            else left.Add(job);

        for (var pass = 0; pass < Passes; pass++)
        {
            var better = false;
            foreach (var job in routes.SelectMany(r => r).ToList())
            {
                var c = Array.FindIndex(routes, r => r.Contains(job));
                var at = routes[c].IndexOf(job);
                var before = costs[c];
                routes[c].RemoveAt(at);
                // Without a job the others may be too early for nothing, never too late, so a route stays possible.
                costs[c] = Cost(crews[c], routes[c]) ?? 0;
                if (Best(job) is { } b && b.Gain < before - costs[c] - 1e-6)
                {
                    Put(job, b.Crew, b.At);
                    better = true;
                }
                else Put(job, c, at);
            }
            foreach (var job in left.ToList())
                if (Best(job) is { } b)
                {
                    Put(job, b.Crew, b.At);
                    left.Remove(job);
                    better = true;
                }
            if (!better) break;
        }
        return new([.. crews.Select((c, i) => new DayRoute(c, Walk(c, routes[i])))], left);

        List<DayStop> Walk(DayCrew crew, List<DayJob> route)
        {
            var (time, place) = (crew.Free, crew.At);
            List<DayStop> stops = [];
            foreach (var job in route)
            {
                double? km = place is { } from && job.At is { } to ? metres(from, to) / 1000 : null;
                var arrive = time + (km is { } far ? TimeSpan.FromHours(far / kmh) : UnknownTrip);
                var start = job.From > arrive ? job.From.Value : arrive;
                time = start + job.Length;
                place = job.At ?? place;
                stops.Add(new(job, km, arrive, start, time));
            }
            return stops;
        }

        // Null when the route is not possible.
        double? Cost(DayCrew crew, List<DayJob> route)
        {
            var cost = 0.0;
            foreach (var s in Walk(crew, route))
            {
                if (s.Job.From is { } agreed && s.Arrive > agreed + Grace) return null;
                // Urgent work is not left for tomorrow because the day is over.
                if (s.End > end && s.Job.Rank < 3) return null;
                // A tired crew gets only what a person gives it, or what is urgent when there is nobody else.
                if (s.End > crew.Until && s.Job.Crew != crew.Id)
                {
                    if (s.Job.Rank < 3) return null;
                    cost += 1000;
                }
                cost += Weights[Math.Clamp(s.Job.Rank, 0, 3)] * (s.Start - crew.Free).TotalHours + (s.Km ?? 0) / kmh;
                if (s.Job.Due is { } due && s.End > due) cost += 5 * Math.Min(24, (s.End - due).TotalHours);
            }
            return cost;
        }
    }
}
