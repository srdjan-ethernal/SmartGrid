using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>Where a crew found a fault, beside where the system had put it: how good the calculation is.</summary>
public sealed class FaultFindingRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public int OrderId { get; set; }
    public string Section { get; set; } = "";
    /// <summary>The station the distances are measured from.</summary>
    public string FromBus { get; set; } = "";
    public double LengthKm { get; set; }
    /// <summary>Null when the system had no place for the fault.</summary>
    public double? ComputedKm { get; set; }
    public double FoundKm { get; set; }
    public string Source { get; set; } = "";
    public DateTime At { get; set; }
    public string By { get; set; } = "";

    /// <summary>Found minus computed: positive when the fault was farther than calculated.</summary>
    public double? ErrorKm => FoundKm - ComputedKm;
}

/// <summary>How far off the calculated places were, from what the crews found.</summary>
/// <param name="BiasPercent">Found against computed, on average: −10 means the faults were 10% nearer than calculated.</param>
public sealed record FindingAccuracy(int Count, double TypicalErrorM, double BiasPercent, IReadOnlyList<FaultFindingRow> Last)
{
    public const int LeastForBias = 3;

    public static FindingAccuracy Of(IReadOnlyList<FaultFindingRow> rows)
    {
        var known = rows.Where(r => r.ComputedKm is > 0).ToList();
        if (known.Count == 0) return new(0, 0, 0, rows);
        var errors = known.Select(r => Math.Abs(r.ErrorKm!.Value) * 1000).Order().ToList();
        var bias = known.Average(r => (r.FoundKm - r.ComputedKm!.Value) / r.ComputedKm!.Value) * 100;
        return new(known.Count, errors[errors.Count / 2], bias, rows);
    }

    public string Text => Count == 0 ? "Ekipe još nisu javile gde su našle kvar."
        : $"Po {Count} nalaza ekipa, proračun obično greši oko {TypicalErrorM:N0} m"
          + (Count >= LeastForBias && Math.Abs(BiasPercent) >= 3 ? $"; kvarovi su u proseku {Math.Abs(BiasPercent):0}% {(BiasPercent < 0 ? "bliže" : "dalje")} nego što proračun kaže." : ".");
}

public static class FaultFindings
{
    public const int Shown = 20;

    public static async Task<FindingAccuracy> AccuracyAsync(IDbContextFactory<DmsDb> factory, string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.FaultFindings.AsNoTracking().Where(f => f.Scope == scope).OrderByDescending(f => f.Id).Take(500).ToListAsync();
        var accuracy = FindingAccuracy.Of(rows);
        return accuracy with { Last = rows.Take(Shown).ToList() };
    }

    /// <summary>The calculated place of the fault of a section, if the system has one now.</summary>
    public static PinnedFault? Pinned(GridSnapshot snapshot, string section) =>
        snapshot.FaultPlaces.Values.Where(p => string.Equals(p.Section, section, StringComparison.OrdinalIgnoreCase)).MaxBy(p => p.At);
}
