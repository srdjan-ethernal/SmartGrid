using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>A piece of equipment.</summary>
public sealed class AssetRow
{
    public int Id { get; set; }
    /// <summary>See <see cref="EngineState.Scope"/>.</summary>
    public string Scope { get; set; } = "";
    /// <summary>Inventory number, the name people know it by. Unique in the scope.</summary>
    public string Code { get; set; } = "";
    public AssetKind Kind { get; set; }
    public AssetStatus Status { get; set; }
    public string Name { get; set; } = "";
    /// <summary>A station, a section or a switch, by identifier. Empty for equipment outside the network.</summary>
    public string Element { get; set; } = "";
    public string Location { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Type { get; set; } = "";
    public string Serial { get; set; } = "";
    public int? YearMade { get; set; }
    public DateOnly? InstalledOn { get; set; }
    public DateOnly? RetiredOn { get; set; }
    /// <summary>See <see cref="AssetNames.RatedValue"/>.</summary>
    public double? RatedValue { get; set; }
    public double? LengthKm { get; set; }
    public string Note { get; set; } = "";
    /// <summary>The asset this one took the place of.</summary>
    public int? ReplacesId { get; set; }
    /// <summary>Grows with every change, so that an old form cannot overwrite somebody else's work.</summary>
    public int Version { get; set; } = 1;
    public List<AssetRecordRow> Records { get; set; } = [];
}

public enum AssetRecordKind { Inspection, Measurement, Maintenance, Repair, Change }

/// <summary>What happened with an asset. A wrong record is withdrawn, never erased.</summary>
public sealed class AssetRecordRow
{
    public int Id { get; set; }
    public int AssetId { get; set; }
    public DateOnly Date { get; set; }
    public AssetRecordKind Kind { get; set; }
    /// <summary>Condition from 1 (unusable) to 5 (as new).</summary>
    public int? Rating { get; set; }
    public string Text { get; set; } = "";
    /// <summary>The periodic job that was done.</summary>
    public int? PlanId { get; set; }
    public int? OrderId { get; set; }
    public int? OutageId { get; set; }
    public string User { get; set; } = "";
    /// <summary>Who withdrew the record, empty while it stands.</summary>
    public string WithdrawnBy { get; set; } = "";
}

/// <summary>A job repeated on all equipment of one kind. Shared by all scopes, like the crews.</summary>
public sealed class MaintenancePlanRow
{
    public int Id { get; set; }
    public AssetKind AssetKind { get; set; }
    public OrderKind OrderKind { get; set; } = OrderKind.Inspection;
    public string Title { get; set; } = "";
    public int Months { get; set; }
    /// <summary>For equipment on which the job has never been recorded.</summary>
    public DateOnly FirstDue { get; set; }
    public bool NeedsIsolation { get; set; }
    public bool Active { get; set; } = true;
}

/// <summary>Expected life entered by the utility instead of <see cref="AssetRules.DefaultLife"/>.</summary>
public sealed class AssetLifeRow
{
    public AssetKind Kind { get; set; }
    public int Years { get; set; }
}
