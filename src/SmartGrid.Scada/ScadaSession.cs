using System.Collections.Concurrent;
using SmartGrid.Core;

namespace SmartGrid.Scada;

/// <summary>The last value of one signal, for checking the connections one by one.</summary>
/// <param name="Value">After inversion and factor, null until the first message arrives.</param>
public sealed record SignalState(ScadaSignal Signal, double? Value, bool Good, DateTime? ReceivedAt, DateTime? DeviceTime);

/// <param name="Text">What has to be corrected in the device or in the list of signals.</param>
public sealed record LinkProblem(string Connection, string Text, DateTime LastSeen, int Count);

/// <summary>Connects one engine with the equipment for as long as that engine is in use.</summary>
public sealed class ScadaSession : IAsyncDisposable
{
    private static readonly TimeSpan BatchTime = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RecordTime = TimeSpan.FromSeconds(5);
    private const int MaxProblems = 200;

    private readonly GridEngine _engine;
    private readonly FieldMap _map;
    private readonly Iec104Master[] _masters;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<FieldValue> _received = new();
    private readonly ConcurrentDictionary<(SignalKind Kind, int Element), (double Value, bool Good, DateTime At, DateTime? DeviceTime)> _last = [];
    private readonly ConcurrentDictionary<(int Connection, string Text), (DateTime At, int Count)> _problems = [];
    private readonly LinkState[] _links;
    private readonly Lock _gate = new();
    private readonly List<Task> _work = [];

    /// <summary>The equipment when it is simulated.</summary>
    public FieldSimulator? Simulator { get; }

    /// <summary>Writes a command down before it is sent. Null when nobody keeps records.</summary>
    private readonly Func<PendingCommand, CancellationToken, Task>? _record;

    /// <param name="simulator">Replaces the addresses from the list. Disposed together with the session.</param>
    /// <param name="record">A command that it could not write down is not sent.</param>
    public ScadaSession(GridEngine engine, FieldMap map, FieldSimulator? simulator = null, LinkTimes? times = null,
        Func<PendingCommand, CancellationToken, Task>? record = null)
    {
        _record = record;
        if (map.Setup.Trial != simulator is not null) throw new ArgumentException("A trial needs simulated equipment, and real work must not have it.");
        (_engine, _map, Simulator) = (engine, map, simulator);
        _links = [.. map.Config.Connections.Select(c => new LinkState(c.Name, false, DateTime.Now, "Povezivanje je u toku."))];
        _masters = new Iec104Master[map.Config.Connections.Count];
        for (var i = 0; i < _masters.Length; i++)
        {
            var (connection, index) = (map.Config.Connections[i], i);
            var stations = map.Config.Signals.Where(s => string.Equals(s.Connection, connection.Name, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Station).Distinct().ToList();
            var readOnly = map.Setup.ReadOnly;
            var master = simulator is null ? new Iec104Master(connection.Host, connection.Port, stations, times, readOnly)
                : new Iec104Master("127.0.0.1", simulator.Ports[i], stations, times, readOnly);
            master.Received += asdu => Take(index, asdu);
            master.StateChanged += (connected, reason) => SetLink(index, connected, reason);
            master.Problem += text => Report(index, text);
            _masters[i] = master;
        }
        engine.CommandIssued += OnCommand;
        engine.RefreshWanted += RefreshAll;
        if (simulator is not null) engine.Changed += PlayCrews;
        engine.SetLinks([.. _links]);
        foreach (var master in _masters) _work.Add(Task.Run(() => master.RunAsync(_stop.Token)));
        _work.Add(Task.Run(DeliverAsync));
    }

    public async ValueTask DisposeAsync()
    {
        _engine.CommandIssued -= OnCommand;
        _engine.RefreshWanted -= RefreshAll;
        _engine.Changed -= PlayCrews;
        await _stop.CancelAsync();
        try { await Task.WhenAll(_work); } catch (OperationCanceledException) { }
        if (Simulator is not null) await Simulator.DisposeAsync();
    }

    // ---- diagnostics -------------------------------------------------------------------------

    public IReadOnlyList<LinkState> Links { get { lock (_gate) return [.. _links]; } }

    public IReadOnlyList<LinkProblem> Problems =>
        [.. _problems.Select(p => new LinkProblem(_map.Config.Connections[p.Key.Connection].Name, p.Key.Text, p.Value.At, p.Value.Count)).OrderByDescending(p => p.LastSeen)];

    public IReadOnlyList<SignalState> Signals()
    {
        var elements = new Dictionary<(string, int, int), FieldTarget>();
        for (var i = 0; i < _map.Values.Count; i++)
            foreach (var ((station, address), target) in _map.Values[i])
                elements[(_map.Config.Connections[i].Name.ToUpperInvariant(), station, address)] = target;
        return [.. _map.Config.Signals.Where(s => s.Kind != SignalKind.Command).Select(s =>
        {
            var target = elements[(s.Connection.ToUpperInvariant(), s.Station, s.Address)];
            return _last.TryGetValue((target.Kind, target.Element), out var v)
                ? new SignalState(s, v.Value, v.Good, v.At, v.DeviceTime) : new SignalState(s, null, false, null, null);
        })];
    }

    private void Report(int connection, string text)
    {
        if (_problems.Count >= MaxProblems && !_problems.ContainsKey((connection, text))) return;
        _problems.AddOrUpdate((connection, text), (DateTime.Now, 1), (_, old) => (DateTime.Now, old.Count + 1));
    }

    // ---- from the equipment --------------------------------------------------------------------

    private void Take(int connection, Asdu asdu)
    {
        foreach (var o in asdu.Objects)
        {
            if (Reading.From(asdu.Type, o.Data) is not { } reading)
            {
                Report(connection, $"Stanica {asdu.Station} šalje poruke vrste {asdu.Type}, koje sistem ne koristi.");
                continue;
            }
            if (!_map.Values[connection].TryGetValue((asdu.Station, o.Address), out var target))
            {
                Report(connection, $"Stanica {asdu.Station} šalje signal {o.Address}, koga nema u spisku.");
                continue;
            }
            var measured = target.Kind is SignalKind.Current or SignalKind.Power or SignalKind.Voltage;
            if (measured == IsState(asdu.Type))
            {
                Report(connection, $"Signal {o.Address} stanice {asdu.Station} je u spisku „{FieldMap.Name(target.Kind)}“, a uređaj šalje {(measured ? "stanje" : "merenje")}.");
                continue;
            }
            var value = measured ? reading.Value * target.Factor : target.Inverted ? 1 - reading.Value : reading.Value;
            _last[(target.Kind, target.Element)] = (value, reading.Good, DateTime.Now, reading.DeviceTime);
            _received.Enqueue(new FieldValue(target.Kind, target.Element, value, reading.Good, reading.DeviceTime));
        }
    }

    private static bool IsState(byte type) => type is 1 or 2 or 3 or 4 or 30 or 31;

    private void SetLink(int index, bool connected, string? reason)
    {
        lock (_gate)
        {
            var old = _links[index];
            _links[index] = new LinkState(old.Name, connected, old.Connected == connected ? old.Since : DateTime.Now, reason);
            // Without the link nothing is known any more. Values arrive again right after it is restored.
            if (old.Connected && !connected)
                foreach (var target in _map.Values[index].Values)
                {
                    _received.Enqueue(new FieldValue(target.Kind, target.Element, 0, false));
                    if (_last.TryGetValue((target.Kind, target.Element), out var v)) _last[(target.Kind, target.Element)] = v with { Good = false };
                }
            _linksChanged = true;
        }
    }

    private bool _linksChanged;

    /// <summary>Signals of one event arrive in several messages, so the engine gets them together.</summary>
    private async Task DeliverAsync()
    {
        using var timer = new PeriodicTimer(BatchTime);
        while (await timer.WaitForNextTickAsync(_stop.Token))
        {
            LinkState[]? links = null;
            var batch = new List<FieldValue>();
            lock (_gate)
            {
                if (_linksChanged) (links, _linksChanged) = ([.. _links], false);
                while (_received.TryDequeue(out var value)) batch.Add(value);
            }
            if (links is not null) _engine.SetLinks(links);
            if (batch.Count > 0) _engine.Receive(batch);
        }
    }

    // ---- to the equipment ----------------------------------------------------------------------

    private void OnCommand(PendingCommand command) => _ = Task.Run(async () =>
    {
        var (connection, point, inverted) = _map.Commands[command.Switch];
        if (_map.Setup.ReadOnly)
        {
            _engine.CommandRejected(command.Id, "probni rad, sistem samo prati opremu");
            return;
        }
        try
        {
            if (_record is not null && !await RecordAsync(command)) return;
            var reply = await _masters[connection].CommandAsync(point, command.Close != inverted, _stop.Token);
            // Anything else is decided by the position that the equipment reports, or by its absence.
            if (reply.Outcome == CommandOutcome.Rejected) _engine.CommandRejected(command.Id, reply.Text);
        }
        catch (OperationCanceledException) { /* the session ends, the engine waits for the position */ }
    });

    /// <returns>False when the command must not be sent.</returns>
    private async Task<bool> RecordAsync(PendingCommand command)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(RecordTime);
        try { await _record!(command, limit.Token); }
        catch (Exception) when (!_stop.IsCancellationRequested)
        {
            _engine.CommandRejected(command.Id, "nije mogla da se upiše u bazu, pa nije ni poslata");
            return false;
        }
        // Writing may have taken longer than the engine was ready to wait for the new position.
        return _engine.IsPending(command.Id);
    }

    /// <summary>
    /// In a trial there are no people in the field. What the dispatcher confirms in their name has to happen
    /// to the simulated equipment too, and a switch that reports its position is moved as soon as it is ordered.
    /// </summary>
    private void PlayCrews()
    {
        var s = _engine.Snapshot;
        foreach (var sw in _map.Model.Switches.Where(x => x.IsOperable && !_map.Setup.Telemetered[x.Index]))
            if (Simulator!.IsClosed(sw.Index) != s.Closed[sw.Index]) Simulator.MoveLocally(sw.Index, s.Closed[sw.Index]);
        foreach (var job in s.CrewJobs.Where(j => !j.Standby && _map.Setup.Telemetered[j.Switch]))
            if (Simulator!.IsClosed(job.Switch) != job.Close) Simulator.MoveLocally(job.Switch, job.Close);
    }

    private void RefreshAll() { foreach (var master in _masters) master.Refresh(); }
}
