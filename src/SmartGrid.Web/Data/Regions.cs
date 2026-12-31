using Microsoft.AspNetCore.Identity;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>A choice or a fact about this node, by name.</summary>
public sealed class SettingRow
{
    /// <summary>Identifies this database. Two databases can then never pass for the same region.</summary>
    public const string Instance = "Instance";
    /// <summary>Present when only dispatchers on duty may give commands.</summary>
    public const string DutyRequired = "DutyRequired";
    /// <summary>Present after the database was made from a copy, until an administrator confirms that the network was checked.</summary>
    public const string Restored = "Restored";
    /// <summary>Number of the right to control and the location to which it was handed over, as <c>7|Novi Sad</c>.</summary>
    public const string ControlOffer = "ControlOffer";
    /// <summary>How long before planned work the customers have to be told, in hours.</summary>
    public const string NoticeHours = "NoticeHours";
    /// <summary>Days from an order of spare parts to their delivery.</summary>
    public const string StockLeadDays = "StockLeadDays";

    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>One dispatcher on duty, from taking over until being relieved. Rows are never deleted.</summary>
public sealed class DutyRow
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public DateTime From { get; set; }
    public DateTime? To { get; set; }
    /// <summary>The handover that ended this duty.</summary>
    public int? HandoverId { get; set; }
}

/// <summary>What the outgoing dispatcher leaves to the next one.</summary>
public sealed class HandoverRow
{
    public int Id { get; set; }
    public string FromUser { get; set; } = "";
    public DateTime WrittenAt { get; set; }
    public string Note { get; set; } = "";
    /// <summary>What the system had written before the dispatcher corrected it. Empty when it was not asked.</summary>
    public string Draft { get; set; } = "";
    /// <summary>See <see cref="EngineState.Scope"/>. Empty in the rows of older versions.</summary>
    public string Scope { get; set; } = "";
    public DateTime? AcceptedAt { get; set; }
    public string AcceptedBy { get; set; } = "";
    public DateTime? WithdrawnAt { get; set; }
    /// <summary>Why somebody took over although nobody had handed over. Empty in a regular handover.</summary>
    public string ForcedReason { get; set; } = "";
    /// <summary>What the network looked like at the moment of acceptance, see <see cref="HandoverSection"/>.</summary>
    public string StateJson { get; set; } = "[]";
}

// ---- only in the centre ------------------------------------------------------------------------------

/// <summary>A region as the centre knows it.</summary>
public sealed class RegionRow
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Where its screens are. Only a link for people, the centre never connects to a region.</summary>
    public string Url { get; set; } = "";
    /// <summary>SHA-256 of the key the region signs in with.</summary>
    public string KeyHash { get; set; } = "";
    public bool Active { get; set; } = true;
    /// <summary>See <see cref="SettingRow.Instance"/>.</summary>
    public Guid? Instance { get; set; }
    /// <summary>Last journal entry received from that database.</summary>
    public long LastEventId { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public string? StatusJson { get; set; }
}

/// <summary>What a user may do in one region.</summary>
public sealed class RegionAccessRow
{
    public string UserId { get; set; } = "";
    public string Region { get; set; } = "";
    public string Role { get; set; } = "";
}

/// <summary>A journal entry received from a region, or made in the centre itself when the region is empty.</summary>
public sealed class RegionEventRow
{
    public long Id { get; set; }
    public string Region { get; set; } = "";
    public Guid Instance { get; set; }
    /// <summary>Its number in the region's own journal, null for the centre.</summary>
    public long? SourceId { get; set; }
    public DateTime Time { get; set; }
    public DateTime RecordedAt { get; set; }
    public string Source { get; set; } = "";
    public string Text { get; set; } = "";
    public Severity Severity { get; set; }
    public OperatingMode Mode { get; set; }
}

/// <summary>A copy of a region's outage. The region sends it again after every change.</summary>
public sealed class CenterOutageRow
{
    public long Id { get; set; }
    public string Region { get; set; } = "";
    /// <summary>The same as <see cref="OutageRow.Key"/> in the region.</summary>
    public Guid Key { get; set; }
    /// <summary>The number people use in the region.</summary>
    public int SourceId { get; set; }
    public string Scope { get; set; } = "";
    public OutageOrigin Origin { get; set; }
    public OutageCause Cause { get; set; }
    public bool ForceMajeure { get; set; }
    public string Device { get; set; } = "";
    public string Feeder { get; set; } = "";
    public string? Section { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public DateTime? EstimatedAt { get; set; }
    public double EnergyKwh { get; set; }
    public int Customers { get; set; }
    public int CustomersOut { get; set; }
    /// <summary>The interruptions, see <see cref="Regions.SharedInterruption"/>.</summary>
    public string StationsJson { get; set; } = "[]";
    public DateTime ReceivedAt { get; set; }
}

/// <summary>A copy of a region's work order, without its description.</summary>
public sealed class CenterOrderRow
{
    public long Id { get; set; }
    public string Region { get; set; } = "";
    /// <summary>The region's database, because order numbers begin anew in a new one.</summary>
    public Guid Instance { get; set; }
    public int SourceId { get; set; }
    public string Scope { get; set; } = "";
    public OrderKind Kind { get; set; }
    public OrderPriority Priority { get; set; }
    public OrderStatus Status { get; set; }
    public string Title { get; set; } = "";
    public string Element { get; set; } = "";
    public DateTime? PlannedFrom { get; set; }
    public DateTime? PlannedTo { get; set; }
    public string Crew { get; set; } = "";
    public int? OutageId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public double PersonHours { get; set; }
    public DateTime ReceivedAt { get; set; }
}
