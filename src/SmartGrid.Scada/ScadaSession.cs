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
    private readonly IFieldMaster[] _masters;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<FieldValue> _received = new();
    private readonly ConcurrentDictionary<(SignalKind Kind, int Element), (double Value, bool Good, DateTime At, DateTime? DeviceTime)> _last = [];
    private readonly ConcurrentDictionary<(int Connection, string Text), (DateTime At, int Count)> _problems = [];
    private readonly LinkState[] _links;
    private readonly Lock _gate = new();
    private readonly List<Task> _work = [];

    /// <summary>The equipment when it is simulated.</summary>
    public FieldSimulator? Simulator { get; }

    /// <summary>IEC 61850 devices, which can also give files such as the recordings of their relays.</summary>
    public IReadOnlyList<(string Connection, Iec61850Master Master)> FileSources => _files;
    private readonly List<(string, Iec61850Master)> _files = [];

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
        _links = [.. map.Config.Connections.Select(c => new LinkState(c.Name, false, DateTime.Now, L("Povezivanje je u toku.")))];
        _masters = new IFieldMaster[map.Config.Connections.Count];
        for (var i = 0; i < _masters.Length; i++)
        {
            var (connection, index) = (map.Config.Connections[i], i);
            var stations = map.Config.Signals.Where(s => string.Equals(s.Connection, connection.Name, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Station).Distinct().ToList();
            var readOnly = map.Setup.ReadOnly;
            IFieldMaster master;
            if (simulator is null && connection.Dnp3)
            {
                var dnp3 = new Dnp3Master(connection.Host, connection.Port, stations, connection.MasterAddress, times, readOnly);
                dnp3.Received += (station, points) => { foreach (var p in points) Take(index, station, p.Index, p.Measured, p.Reading); };
                master = dnp3;
            }
            else if (simulator is null && (connection.Iec61850 || connection.Iccp))
            {
                var mine = map.Config.Signals.Where(s => string.Equals(s.Connection, connection.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(s => new Iec61850Point(s.Station, s.Address, s.Reference ?? "", s.Kind.IsMeasured(), s.Kind == SignalKind.Command)).ToList();
                var mms = new Iec61850Master(connection.Host, connection.Port, mine, readOnly, tase2: connection.Iccp);
                mms.Received += (point, reading) => Take(index, point.Station, point.Address, point.Measured, reading);
                if (connection.Iec61850) _files.Add((connection.Name, mms));
                master = mms;
            }
            else
            {
                var iec = simulator is null ? new Iec104Master(connection.Host, connection.Port, stations, times, readOnly)
                    : new Iec104Master("127.0.0.1", simulator.Ports[i], stations, times, readOnly);
                iec.Received += asdu => Take(index, asdu);
                master = iec;
            }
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
                Report(connection, L($"Stanica {asdu.Station} šalje poruke vrste {asdu.Type}, koje sistem ne koristi."));
                continue;
            }
            Take(connection, asdu.Station, o.Address, !IsState(asdu.Type), reading);
        }
    }

    private void Take(int connection, int station, int address, bool sentMeasured, Reading reading)
    {
        var dnp3 = _map.Config.Connections[connection].Dnp3;
        if (!_map.Values[connection].TryGetValue((station, FieldMap.Key(dnp3, address, sentMeasured)), out var target))
        {
            Report(connection, dnp3 ? L($"Stanica {station} šalje {(sentMeasured ? L("analogni") : L("binarni"))} ulaz {address}, koga nema u spisku.")
                : L($"Stanica {station} šalje signal {address}, koga nema u spisku."));
            return;
        }
        var measured = target.Kind.IsMeasured();
        if (measured != sentMeasured)
        {
            Report(connection, L($"Signal {address} stanice {station} je u spisku „{FieldMap.Name(target.Kind)}“, a uređaj šalje {(measured ? L("stanje") : L("merenje"))}."));
            return;
        }
        var value = measured ? reading.Value * target.Factor : target.Inverted ? 1 - reading.Value : reading.Value;
        _last[(target.Kind, target.Element)] = (value, reading.Good, DateTime.Now, reading.DeviceTime);
        _received.Enqueue(new FieldValue(target.Kind, target.Element, value, reading.Good, reading.DeviceTime));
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
            _engine.CommandRejected(command.Id, L("probni rad, sistem samo prati opremu"));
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
            _engine.CommandRejected(command.Id, L("nije mogla da se upiše u bazu, pa nije ni poslata"));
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
        foreach (var sw in Enumerable.Range(0, _map.Model.SwitchCount).Where(x => _map.Model.IsOperable(x) && !_map.Setup.Telemetered[x]))
            if (Simulator!.IsClosed(sw) != s.IsClosed(sw)) Simulator.MoveLocally(sw, s.IsClosed(sw));
        foreach (var job in s.CrewJobs.Where(j => !j.Standby && _map.Setup.Telemetered[j.Switch]))
            if (Simulator!.IsClosed(job.Switch) != job.Close) Simulator.MoveLocally(job.Switch, job.Close);
    }

    private void RefreshAll() { foreach (var master in _masters) master.Refresh(); }
}
