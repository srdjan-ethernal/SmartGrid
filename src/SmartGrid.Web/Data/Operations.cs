using SmartGrid.Core;

namespace SmartGrid.Web.Data;

public enum OutageCause { Unknown, Equipment, Weather, Vegetation, Animals, ThirdParty, Overload, HumanError, Upstream, Planned }

/// <summary>
/// One outage. The first group of columns is written only by the engine, the second only by people, so neither
/// can overwrite the other. An outage in the low-voltage network is entered by people as a whole.
/// </summary>
public sealed class OutageRow
{
    /// <summary>The number people use.</summary>
    public int Id { get; set; }
    public Guid Key { get; set; }
    /// <summary>See <see cref="EngineState.Scope"/>.</summary>
    public string Scope { get; set; } = "";
    public OutageOrigin Origin { get; set; }
    public string Device { get; set; } = "";
    public string Feeder { get; set; } = "";
    public string? Section { get; set; }
    /// <summary>The 0.4 kV feeder without supply. Empty for the whole station and for all other outages.</summary>
    public string LowFeeder { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public DateTime? RepairedAt { get; set; }
    public double EnergyKwh { get; set; }
    public List<InterruptionRow> Stations { get; set; } = [];

    public OutageCause Cause { get; set; }
    /// <summary>Something no utility could have prevented. Reported separately.</summary>
    public bool ForceMajeure { get; set; }
    public DateTime? EstimatedAt { get; set; }
    public string Note { get; set; } = "";
    /// <summary>The planned work that made it necessary.</summary>
    public int? PlannedOrderId { get; set; }

    public int Customers => Stations.DistinctBy(s => s.Station).Sum(s => s.Customers);
    public int CustomersOut => Stations.Where(s => s.To is null).Sum(s => s.Customers);
    public TimeSpan Duration(DateTime now) => (EndedAt ?? now) - StartedAt;
    /// <summary>On its own. Customers who were already without supply are left out only in <see cref="OutageReports"/>.</summary>
    public Reliability Figures(int totalCustomers, DateTime now) => OutageStatistics.Compute(Interruptions(), totalCustomers, now, EnergyKwh);
    public IEnumerable<Interruption> Interruptions() => Stations.Select(s => new Interruption(s.Station, s.Name, s.Customers, s.From, s.To, Origin == OutageOrigin.Reported));
}

public sealed class InterruptionRow
{
    public long Id { get; set; }
    public int OutageId { get; set; }
    /// <summary>Order in which the engine recorded it. A station can be interrupted more than once.</summary>
    public int Position { get; set; }
    public string Station { get; set; } = "";
    public string Name { get; set; } = "";
    public int Customers { get; set; }
    public DateTime From { get; set; }
    public DateTime? To { get; set; }
}

public enum CallKind { NoSupply, BadVoltage, Danger, Other }

/// <summary>A report from a customer.</summary>
public sealed class CallRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public string ReceivedBy { get; set; } = "";
    public CallKind Kind { get; set; }
    public string Station { get; set; } = "";
    /// <summary>From the bill of the customer. Empty when nobody asked for it.</summary>
    public string MeteringPoint { get; set; } = "";
    /// <summary>The 0.4 kV feeder of the metering point, empty when it is not known.</summary>
    public string LowFeeder { get; set; } = "";
    public string Caller { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Address { get; set; } = "";
    /// <summary>
    /// Where the customer is on the map, in the units of the network: from the list of metering points, or put there by
    /// the dispatcher. Null when it is not known.
    /// </summary>
    public double? MapX { get; set; }
    public double? MapY { get; set; }
    public string Note { get; set; } = "";
    public int? OutageId { get; set; }
    public int? OrderId { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string ClosedBy { get; set; } = "";
    public string Resolution { get; set; } = "";
}

public sealed class CrewRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Members { get; set; } = "";
    public string Phone { get; set; } = "";
    public bool Active { get; set; } = true;
}

public enum OrderKind { Repair, Maintenance, Inspection, Connection, Other }
public enum OrderPriority { Low, Normal, High, Urgent }
public enum OrderStatus { Open, Assigned, EnRoute, Working, Done, Cancelled }

public sealed class OrderRow
{
    /// <summary>The number people use.</summary>
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public OrderKind Kind { get; set; }
    public OrderPriority Priority { get; set; } = OrderPriority.Normal;
    public OrderStatus Status { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>A station, a section or a switch, by identifier. Empty for work outside the network.</summary>
    public string Element { get; set; } = "";
    /// <summary>Work may begin only when the element is separated, without voltage and banned for this order.</summary>
    public bool NeedsIsolation { get; set; }
    /// <summary>Switches around the element, by identifier, as they were when the order was written.</summary>
    public List<string> Isolation { get; set; } = [];
    public DateTime? PlannedFrom { get; set; }
    public DateTime? PlannedTo { get; set; }
    public int? CrewId { get; set; }
    public CrewRow? Crew { get; set; }
    public int? OutageId { get; set; }
    /// <summary>The equipment the work is about. When the order is finished, it is written into its history.</summary>
    public int? AssetId { get; set; }
    /// <summary>The periodic job this order carries out.</summary>
    public int? PlanId { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    /// <summary>The crew is at the place and waits for the dispatcher's permission.</summary>
    public DateTime? PermissionAskedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string Result { get; set; } = "";
    public double PersonHours { get; set; }
    /// <summary>Grows with every change, so that an old form cannot overwrite somebody else's work.</summary>
    public int Version { get; set; } = 1;
    public List<OrderStepRow> Steps { get; set; } = [];
    public List<OrderMaterialRow> Materials { get; set; } = [];
    public List<OrderLogRow> Log { get; set; } = [];

    public bool IsActive => Status is not (OrderStatus.Done or OrderStatus.Cancelled);
    public bool IsLate(DateTime now) => IsActive && PlannedTo < now;
}

/// <summary>A photograph taken by the crew. Not loaded together with the order.</summary>
public sealed class OrderPhotoRow
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public DateTime Time { get; set; }
    public string User { get; set; } = "";
    public string ContentType { get; set; } = "";
    /// <summary>The same photograph sent twice is stored once.</summary>
    public string Hash { get; set; } = "";
    public byte[] Data { get; set; } = [];
}

public sealed class OrderStepRow
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string Text { get; set; } = "";
    public DateTime? DoneAt { get; set; }
    public string DoneBy { get; set; } = "";
}

public sealed class OrderMaterialRow
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string Name { get; set; } = "";
    public double Quantity { get; set; }
    public string Unit { get; set; } = "";
    /// <summary>The spare part it was taken from, when its name is on the list of the warehouse.</summary>
    public int? StockItemId { get; set; }
}

/// <summary>What happened with an order. Rows are only ever added.</summary>
public sealed class OrderLogRow
{
    public long Id { get; set; }
    public int OrderId { get; set; }
    public DateTime Time { get; set; }
    public DateTime RecordedAt { get; set; }
    public string User { get; set; } = "";
    public string Text { get; set; } = "";
}
