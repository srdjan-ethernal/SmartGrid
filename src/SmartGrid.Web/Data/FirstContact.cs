using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>A data object that a device offers, what the list of signals does with it, and what the system proposes.</summary>
/// <param name="Used">The signal of the list that reads it, null when none does.</param>
/// <param name="Proposed">The signal to add, null when it is used or the system has no use for it yet.</param>
public sealed record OfferLine(OfferedPoint Point, ScadaSignal? Used, ScadaSignal? Proposed, string? Note);

/// <param name="Missing">Signals of the list whose data object the device does not have: usually a typing error or another device.</param>
public sealed record DeviceOffer(string Connection, string Host, int Port, DateTime At, string? Problem, IReadOnlyList<OfferLine> Lines, IReadOnlyList<ScadaSignal> Missing)
{
    public IEnumerable<ScadaSignal> Proposed => Lines.Select(l => l.Proposed).OfType<ScadaSignal>();
}

/// <summary>
/// The first connection with real equipment: asks an IEC 61850 device what it offers, compares that with the list of signals,
/// and proposes signals for what is not in the list yet, tied to the network by the names in the references. Only reads.
/// </summary>
public sealed class FirstContactDesk(AccessGuard guard, GridHost host, IDbContextFactory<DmsDb> factory)
{
    public static TimeSpan ConnectTime { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The last answer of each device, for the file with the proposed signals.</summary>
    private static readonly ConcurrentDictionary<string, DeviceOffer> Last = new(StringComparer.OrdinalIgnoreCase);

    public static DeviceOffer? LastOffer(string connection) => Last.TryGetValue(connection, out var offer) ? offer : null;

    public async Task<(ScadaConfig? Config, IReadOnlyList<ScadaConnection> Devices)> DevicesAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return (null, []);
        var config = await ConfigAsync();
        return (config, config?.Connections.Where(c => c.Iec61850).ToList() ?? []);
    }

    private async Task<ScadaConfig?> ConfigAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return GridStore.ReadSignals(await db.Scada.AsNoTracking().FirstOrDefaultAsync());
    }

    public async Task<DeviceOffer?> AskAsync(string name, CancellationToken cancel = default)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return null;
        if (await ConfigAsync() is not { } config || config.Connections.FirstOrDefault(c => c.Iec61850 && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } connection)
            return null;
        var offer = await AskAsync(connection, config, host.Current.Model, cancel);
        Last[connection.Name] = offer;
        host.Audit(user.UserName!, L($"Prva veza: uređaj {connection.Name} ({connection.Host}:{connection.Port}) {offer.Problem ?? L($"nudi {offer.Lines.Count} podataka, predloženo {offer.Proposed.Count()} signala")}"));
        return offer;
    }

    public static async Task<DeviceOffer> AskAsync(ScadaConnection connection, ScadaConfig config, GridModel model, CancellationToken cancel = default)
    {
        var at = DateTime.Now;
        DeviceOffer Failed(string problem) => new(connection.Name, connection.Host, connection.Port, at, problem, [], []);
        if (string.IsNullOrWhiteSpace(connection.Host)) return Failed(L("Veza nema adresu uređaja."));
        var master = new Iec61850Master(connection.Host, connection.Port, [], readOnly: true);
        string? reason = null;
        master.StateChanged += (_, why) => reason ??= why;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var run = master.RunAsync(stop.Token);
        try
        {
            for (var waited = TimeSpan.Zero; !master.Connected && waited < ConnectTime && !run.IsCompleted; waited += TimeSpan.FromMilliseconds(50))
                await Task.Delay(50, cancel);
            if (!master.Connected) return Failed(reason ?? L("Uređaj se nije javio."));
            var offered = await master.OfferAsync(stop.Token);
            return offered is null ? Failed(L("Uređaj ne daje spisak svojih podataka (GetNameList).")) : Compare(connection, config, model, offered, at);
        }
        finally
        {
            await stop.CancelAsync();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    /// <summary>What the list of signals does with each data object the device offers, and the signals it lacks.</summary>
    public static DeviceOffer Compare(ScadaConnection connection, ScadaConfig config, GridModel model, IReadOnlyList<OfferedPoint> offered, DateTime at)
    {
        var mine = config.Signals.Where(s => string.Equals(s.Connection, connection.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var address = mine.Select(s => s.Address).DefaultIfEmpty(0).Max();
        var station = mine.Select(s => s.Station).DefaultIfEmpty(1).Max();
        var lines = new List<OfferLine>();
        foreach (var point in offered)
        {
            var used = mine.FirstOrDefault(s => s.Reference is { } r && DataObject(r).Equals(point.Reference, StringComparison.OrdinalIgnoreCase));
            if (used is not null) { lines.Add(new(point, used, null, null)); continue; }
            var (kind, suffix) = Signal(point.Reference);
            if (kind is null) { lines.Add(new(point, null, null, L("sistem ovaj podatak još ne koristi"))); continue; }
            var element = Element(model, kind.Value, point.Reference);
            var proposed = new ScadaSignal(connection.Name, station, ++address, kind.Value, element ?? "?", Reference: point.Reference + suffix);
            lines.Add(new(point, null, proposed, element is null ? L("element mreže nije prepoznat po imenu: upiši ga u spisak") : null));
        }
        var offeredRefs = offered.Select(p => p.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = mine.Where(s => s.Reference is { } r && !offeredRefs.Contains(DataObject(r))).ToList();
        return new(connection.Name, connection.Host, connection.Port, at, null, lines, missing);
    }

    /// <summary>The data object of a reference, without the attributes below it and the functional constraint: LD/LN.DO.</summary>
    public static string DataObject(string reference)
    {
        var text = reference.Trim();
        if (text.EndsWith(']') && text.LastIndexOf('[') is var open and > 0) text = text[..open].Trim();
        var slash = text.IndexOf('/');
        if (slash < 0) return text;
        var parts = text[(slash + 1)..].Split('.');
        return parts.Length < 2 ? text : $"{text[..slash]}/{parts[0]}.{parts[1]}";
    }

    /// <summary>The kind of signal a data object gives, and what to add to its reference to read the value.</summary>
    public static (SignalKind? Kind, string Suffix) Signal(string reference)
    {
        var slash = reference.IndexOf('/');
        var parts = reference[(slash + 1)..].Split('.');
        if (parts.Length < 2) return (null, "");
        return (Iec61850Offer.LogicalNodeClass(parts[0]), parts[1]) switch
        {
            ("XCBR" or "XSWI", "Pos") => (SignalKind.Position, ""),
            ("CSWI", "Pos") => (SignalKind.Command, ""),
            ("PTOC" or "PTRC" or "PTEF", "Op") => (SignalKind.Trip, ""),
            ("SFPI", "FltInd") => (SignalKind.Indicator, ""),
            ("MMXU", "A") => (SignalKind.Current, ".phsA.cVal.mag.f"),
            ("MMXU", "TotW") => (SignalKind.Power, ".mag.f"),
            ("MMXU", "PPV") => (SignalKind.Voltage, ".phsAB.cVal.mag.f"),
            _ => (null, ""),
        };
    }

    /// <summary>The element of the network whose designation the reference holds, the longest one when several fit.</summary>
    public static string? Element(GridModel model, SignalKind kind, string reference)
    {
        IEnumerable<string> ids = kind switch
        {
            SignalKind.Position or SignalKind.Command or SignalKind.Trip or SignalKind.Indicator => model.Switches.Select(s => s.Id),
            SignalKind.Current => model.Branches.Select(b => b.Id),
            SignalKind.Power => model.Feeders.Select(f => f.Id),
            SignalKind.Voltage => model.Buses.Select(b => b.Id),
            _ => [],
        };
        var text = Plain(reference);
        return ids.Where(id => Plain(id) is { Length: >= 2 } p && text.Contains(p, StringComparison.Ordinal)).OrderByDescending(id => Plain(id).Length).FirstOrDefault();
    }

    private static string Plain(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    /// <summary>The list of signals with the proposed ones added, as the file the list is imported from.</summary>
    public static byte[]? ProposedFile(ScadaConfig config, string connection) =>
        LastOffer(connection) is { Problem: null } offer ? Import.ExcelSignals.Export(config with { Signals = [.. config.Signals, .. offer.Proposed] }) : null;
}
