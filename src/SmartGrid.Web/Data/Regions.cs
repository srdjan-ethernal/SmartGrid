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
