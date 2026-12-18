using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SmartGrid.Core;

namespace SmartGrid.Scada;

/// <summary>
/// Stands in for the equipment in the field: remote stations that speak IEC 104, switches that take time to
/// move, protection that trips, and measurements. It knows nothing about the rules of the control system,
/// just like real equipment. Reachable only from this computer.
/// </summary>
public sealed class FieldSimulator : IAsyncDisposable
{
    private sealed class Rtu(TcpListener listener)
    {
        public TcpListener Listener => listener;
        public TcpClient? Client;
        public Iec104Link? Link;
        public bool Cut;
        public (int Address, byte Data, DateTime At)? Selected;
    }

    private readonly FieldMap _map;
    private readonly GridModel _model;
    private readonly LinkTimes _times;
    private readonly Rtu[] _rtus;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Random _random = new(7);
    private readonly Dictionary<(SignalKind Kind, int Element), (int Rtu, int Station, int Address, bool Inverted, double Factor)> _points = [];
    private readonly Dictionary<(SignalKind Kind, int Element), double> _sent = [];
    private readonly bool[] _closed, _supplyClosed, _trips, _indicators;
    private readonly int[] _supplyTaps;
    private readonly SupplySolver? _supplySolver;
    private SupplyFlowResult? _supplyFlow;
    private readonly HashSet<int> _supplyFaults = [];
    private readonly double[] _plantKw, _plantShare;
    private readonly HashSet<int> _faults = [];
    private readonly HashSet<int> _stuck = [];
    private readonly List<Task> _work = [];
    private Topology _topology;
    private PowerFlowResult _flow;

    /// <summary>Time a switch needs to move after a command.</summary>
    public TimeSpan MoveTime { get; set; } = TimeSpan.FromSeconds(1.5);
    public bool RefuseCommands { get; set; }

    public IReadOnlyList<int> Ports { get; }
    public IReadOnlyCollection<int> Faults { get { lock (_gate) return [.. _faults]; } }
    /// <summary>Elements of the supply network with a short circuit.</summary>
    public IReadOnlyCollection<int> SupplyFaults { get { lock (_gate) return [.. _supplyFaults]; } }

    /// <summary>Commands that reached the equipment, oldest first.</summary>
    public List<string> Log { get; } = [];

    /// <param name="closed">Positions by switch number. Without those of the supply network it starts in its normal state.</param>
    public FieldSimulator(FieldMap map, bool[] closed, LinkTimes? times = null)
    {
        _map = map;
        _model = map.Model;
        _times = times ?? LinkTimes.Standard;
        _closed = closed[.._model.Switches.Count];
        _supplyClosed = closed.Length == _model.SwitchCount ? closed[_model.Switches.Count..] : _model.Supply?.NormalState() ?? [];
        _supplyTaps = new int[_model.Supply?.Elements.Count ?? 0];
        if (_model.Supply is not null) _supplySolver = new SupplySolver(_model);
        _trips = new bool[_model.SwitchCount];
        _indicators = new bool[_model.SwitchCount];
        (_plantKw, _plantShare) = (new double[_model.Plants.Count], [.. _model.Plants.Select(_ => 1.0)]);
        (_topology, _flow) = Calculate();
        for (var i = 0; i < map.Values.Count; i++)
            // The simulator speaks IEC 104 on every connection: a trial checks the system, not the wire.
            foreach (var ((station, key), target) in map.Values[i]) _points[(target.Kind, target.Element)] = (i, station, FieldMap.Address(key), target.Inverted, target.Factor);
        _rtus = map.Config.Connections.Select(_ =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new Rtu(listener);
        }).ToArray();
        Ports = [.. _rtus.Select(r => ((IPEndPoint)r.Listener.LocalEndpoint).Port)];
        foreach (var rtu in _rtus) Track(() => AcceptAsync(rtu));
        Track(MeasureAsync);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var rtu in _rtus) { rtu.Listener.Stop(); rtu.Client?.Dispose(); }
        Task[] work;
        lock (_work) work = [.. _work];
        try { await Task.WhenAll(work); } catch { /* stopping */ }
    }

    // ---- what can happen in the field ----------------------------------------------------------

    /// <param name="sw">Number of the switch in either network.</param>
    public bool IsClosed(int sw) { lock (_gate) return Position(sw); }
    private bool Position(int sw) => _model.IsSupplySwitch(sw) ? _supplyClosed[sw - _model.Switches.Count] : _closed[sw];

    /// <summary>Permanent short circuit. Returns false when the section is not live.</summary>
    public bool InjectFault(int branch)
    {
        lock (_gate)
        {
            if (!_topology.IsLive(_model.BranchNode(branch))) return false;
            _faults.Add(branch);
            Protect();
        }
        _ = ReportAsync();
        return true;
    }

    /// <summary>Permanent short circuit on a line or a transformer of the supply network. Returns false when it is not live.</summary>
    public bool InjectSupplyFault(int element)
    {
        lock (_gate)
        {
            if (!SupplyTopology.Trace(_model.Supply!, _supplyClosed).Live[_model.Supply!.ElementNode(element)]) return false;
            _supplyFaults.Add(element);
            Protect();
        }
        _ = ReportAsync();
        return true;
    }

    public void RepairFaults() { lock (_gate) { _faults.Clear(); _supplyFaults.Clear(); } }

    /// <summary>Somebody operates a switch on the spot.</summary>
    public void MoveLocally(int sw, bool close)
    {
        lock (_gate) Move(sw, close);
        _ = ReportAsync();
    }

    /// <summary>The switch takes commands but does not move.</summary>
    public void Jam(int sw, bool jammed) { lock (_gate) { if (jammed) _stuck.Add(sw); else _stuck.Remove(sw); } }

    /// <summary>The operator of the plant does what was agreed by telephone.</summary>
    /// <param name="percent">Of the approved power, 0 when it is disconnected.</param>
    public void LimitPlant(int plant, double percent)
    {
        lock (_gate) { _plantShare[plant] = percent / 100; (_topology, _flow) = Calculate(); }
        _ = ReportAsync();
    }

    public bool IsCut(int connection) => _rtus[connection].Cut;

    public void Cut(int connection, bool cut)
    {
        _rtus[connection].Cut = cut;
        if (cut) _rtus[connection].Client?.Dispose();
    }

    private void Move(int sw, bool close)
    {
        if (_stuck.Contains(sw) || Position(sw) == close) return;
        if (_model.IsSupplySwitch(sw)) _supplyClosed[sw - _model.Switches.Count] = close;
        else _closed[sw] = close;
        if (close)
        {
            // Protection and indicators are ready again once the feeder is put back into service.
            _trips[sw] = false;
            if (!_model.IsSupplySwitch(sw) && _model.FeederOfHead(sw) >= 0)
            {
                var after = Trace();
                foreach (var s in _model.Switches)
                    if (after.NodeFeeder[_model.BranchNode(s.Branch)] == _model.FeederOfHead(sw)) _indicators[s.Index] = false;
            }
        }
        Protect();
    }

    private Topology Trace() => Topology.Trace(_model, _closed, _model.Supply is not { } net ? null
        : [.. SupplyTopology.Trace(net, _supplyClosed).Available(_model).Index().Where(s => s.Item).Select(s => s.Index)]);

    /// <summary>Opens the breakers at the ends of a short circuit. Where an end has none, the whole busbar there goes off.</summary>
    private void ProtectSupply()
    {
        if (_model.Supply is not { } net) return;
        foreach (var fault in _supplyFaults)
        {
            var node = net.ElementNode(fault);
            Trip(net.SwitchesAt(node));
            if (SupplyTopology.Trace(net, _supplyClosed).Live[node])
                Trip(net.SwitchesAt(node).Where(sw => _supplyClosed[sw]).SelectMany(sw => net.SwitchesAt(net.Switches[sw].Bus)).ToList());

            void Trip(IReadOnlyList<int> switches)
            {
                if (!SupplyTopology.Trace(net, _supplyClosed).Live[node]) return;
                foreach (var sw in switches.Where(sw => _supplyClosed[sw] && net.Switches[sw].Kind == SwitchKind.CircuitBreaker))
                    (_supplyClosed[sw], _trips[_model.SupplySwitchNumber(sw)]) = (false, true);
            }
        }
    }

    /// <summary>Trips the breaker in front of every fault that is live.</summary>
    private void Protect()
    {
        ProtectSupply();
        _topology = Trace();
        foreach (var fault in _faults)
        {
            var node = _model.BranchNode(fault);
            while (_topology.IsLive(node))
            {
                var path = _topology.PathToSource(_model, node).ToList();
                var breaker = path.FirstOrDefault(sw => _model.Switches[sw].Kind == SwitchKind.CircuitBreaker, -1);
                if (breaker < 0) break;
                foreach (var sw in path) _indicators[sw] = true;
                _trips[breaker] = true;
                _closed[breaker] = false;
                _topology = Trace();
            }
        }
        (_topology, _flow) = Calculate();
    }

    private (Topology, PowerFlowResult) Calculate()
    {
        var topology = Trace();
        var kw = new double[_model.Buses.Count];
        var kvar = new double[_model.Buses.Count];
        var now = DateTime.Now;
        foreach (var p in _model.Plants) _plantKw[p.Index] = topology.IsLive(p.Bus) ? Math.Min(p.PossibleKw(Demand.SolarFactor(now) * 0.5), p.Kw * _plantShare[p.Index]) : 0;
        foreach (var b in _model.Buses)
        {
            // Deliberately not what the control system expects, otherwise its use of measurements would prove nothing.
            kw[b.Index] = b.PeakKw * Demand.Factor(b.Profile, now) * 0.8 - b.PvKwp * Demand.SolarFactor(now) * 0.5
                - _model.PlantsAt(b.Index).Sum(p => _plantKw[p.Index]);
            kvar[b.Index] = b.PeakKw * Demand.Factor(b.Profile, now) * 0.8 * Math.Tan(Math.Acos(b.PowerFactor));
        }
        var flow = Solve(null);
        if (_supplySolver is null) return (topology, flow);
        var (takenKw, takenKvar) = SupplyFlow.Demand(_model, flow);
        _supplyFlow = _supplySolver.Solve(_supplyClosed, _supplyTaps, takenKw, takenKvar);
        _supplyFlow.Taps.CopyTo(_supplyTaps, 0);
        return (topology, _supplyFlow.Converged ? Solve([.. _supplyFlow.SupplyPu.Select(v => v > 0 ? v : 1)]) : flow);

        PowerFlowResult Solve(double[]? supplyPu) =>
            VoltageRegulator.SolveSettled(_model, topology, new BusLoads(kw, kvar) { SupplyPu = supplyPu }, new int[_model.Substations.Count], allowLoops: true);
    }

    // ---- remote stations -----------------------------------------------------------------------

    private async Task AcceptAsync(Rtu rtu)
    {
        while (!_stop.IsCancellationRequested)
        {
            using var client = await rtu.Listener.AcceptTcpClientAsync(_stop.Token);
            if (rtu.Cut) continue;
            client.NoDelay = true;
            rtu.Client = client;
            var link = new Iec104Link(client.GetStream(), _times);
            rtu.Link = link;
            // Answers wait for free places in the window, so they must not hold up the reading of acknowledgements.
            try { await link.RunAsync(asdu => { Track(() => ServeAsync(rtu, link, asdu)); return ValueTask.CompletedTask; }, _stop.Token); }
            catch { /* the controlling side will connect again */ }
            rtu.Link = null;
        }
    }

    private void Track(Func<Task> work) 
    {
        lock (_work)
        {
            _work.RemoveAll(t => t.IsCompleted);
            _work.Add(Task.Run(work));
        }
    }

    private async Task ServeAsync(Rtu rtu, Iec104Link link, Asdu asdu)
    {
        var index = Array.IndexOf(_rtus, rtu);
        if (asdu.Cause != Cause.Activation || asdu.Objects.Count != 1) return;
        var o = asdu.Objects[0];
        if (_map.Config.Signals.All(s => s.Station != asdu.Station))
        {
            await link.SendAsync(asdu with { Cause = Cause.UnknownStation, Negative = true }, _stop.Token);
            return;
        }
        if (asdu.Type == AsduType.Interrogation)
        {
            await AnswerAllAsync(index, link, asdu);
            return;
        }
        if (asdu.Type is not (AsduType.SingleCommand or AsduType.DoubleCommand)) return;

        var (sw, command) = _map.Commands.FirstOrDefault(c => c.Value.Connection == index && c.Value.Point.Station == asdu.Station && c.Value.Point.Address == o.Address);
        if (command.Point is null)
        {
            await link.SendAsync(asdu with { Cause = Cause.UnknownAddress, Negative = true }, _stop.Token);
            return;
        }
        var select = (o.Data[0] & 0x80) != 0;
        var value = (byte)(o.Data[0] & 0x7F);
        var ready = !command.Point.Select || select || (rtu.Selected is { } s && s.Address == o.Address && s.Data == value && DateTime.UtcNow - s.At < TimeSpan.FromSeconds(30));
        if (RefuseCommands || !ready || command.Point.Double != (asdu.Type == AsduType.DoubleCommand))
        {
            await link.SendAsync(asdu with { Cause = Cause.ActivationConfirmed, Negative = true }, _stop.Token);
            return;
        }
        if (select) rtu.Selected = (o.Address, value, DateTime.UtcNow);
        await link.SendAsync(asdu with { Cause = Cause.ActivationConfirmed }, _stop.Token);
        if (select) return;
        rtu.Selected = null;
        var close = (asdu.Type == AsduType.DoubleCommand ? value == 2 : value == 1) != command.Inverted;
        lock (Log) Log.Add($"{_model.SwitchId(sw)} {(close ? "uključi" : "isključi")}");
        await Task.Delay(MoveTime, _stop.Token);
        lock (_gate) Move(sw, close);
        await ReportAsync();
        if (link.Started) await link.SendAsync(asdu with { Cause = Cause.ActivationEnded }, _stop.Token);
    }

    private async Task AnswerAllAsync(int index, Iec104Link link, Asdu request)
    {
        await link.SendAsync(request with { Cause = Cause.ActivationConfirmed }, _stop.Token);
        var points = _points.Where(p => p.Value.Rtu == index && p.Value.Station == request.Station).ToList();
        foreach (var group in points.GroupBy(p => p.Key.Kind))
        {
            foreach (var part in group.Chunk(25))
            {
                List<Information> objects;
                lock (_gate) objects = [.. part.Select(p => new Information(p.Value.Address, Data(p.Key.Kind, Raw(p.Key, p.Value.Inverted, p.Value.Factor), null)))];
                await link.SendAsync(new Asdu(TypeOf(group.Key, timed: false), Cause.Interrogated, request.Station, objects), _stop.Token);
            }
        }
        await link.SendAsync(request with { Cause = Cause.ActivationEnded }, _stop.Token);
    }

    private async Task MeasureAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(_stop.Token))
        {
            lock (_gate) (_topology, _flow) = Calculate();
            await ReportAsync();
        }
    }

    private readonly SemaphoreSlim _report = new(1, 1);

    /// <summary>Sends everything that has changed since the last report.</summary>
    private async Task ReportAsync()
    {
        try
        {
            await _report.WaitAsync(_stop.Token);
            try
            {
                var messages = new List<(int Rtu, Asdu Message)>();
                lock (_gate)
                {
                    foreach (var (key, (rtu, station, address, inverted, factor)) in _points)
                    {
                        var value = Value(key.Kind, key.Element);
                        var deadband = key.Kind switch { SignalKind.Current => 1, SignalKind.Power or SignalKind.Plant => 15, SignalKind.Voltage => 0.01, _ => 0.5 };
                        if (_sent.TryGetValue(key, out var last) && Math.Abs(last - value) < deadband) continue;
                        _sent[key] = value;
                        messages.Add((rtu, new Asdu(TypeOf(key.Kind, timed: true), Cause.Spontaneous, station, [new(address, Data(key.Kind, Raw(key, inverted, factor), DateTime.Now))])));
                    }
                }
                foreach (var (rtu, message) in messages)
                {
                    if (_rtus[rtu].Link is not { Started: true } link) continue;
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    limit.CancelAfter(TimeSpan.FromSeconds(5));
                    try { await link.SendAsync(message, limit.Token); } catch (Exception) when (!_stop.IsCancellationRequested) { /* asked for again after reconnection */ }
                }
            }
            finally { _report.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The value as this remote station was set up to send it.</summary>
    private double Raw((SignalKind Kind, int Element) key, bool inverted, double factor) =>
        (inverted ? 1 - Value(key.Kind, key.Element) : Value(key.Kind, key.Element)) / factor;

    private double Value(SignalKind kind, int element) => kind switch
    {
        SignalKind.Position => Position(element) ? 1 : 0,
        SignalKind.Trip => _trips[element] ? 1 : 0,
        SignalKind.Indicator => _indicators[element] ? 1 : 0,
        SignalKind.Current when element >= _model.Branches.Count => Measured(_supplyFlow!.CurrentA[element - _model.Branches.Count]),
        SignalKind.Power when element >= _model.Feeders.Count => Measured(_supplyFlow!.FlowKw[element - _model.Feeders.Count]),
        SignalKind.Current => Measured(_flow.CurrentA[element]),
        SignalKind.Power => Measured(_flow.FeederKw[element]),
        SignalKind.Plant => Measured(_plantKw[element]),
        SignalKind.Voltage when element >= _model.Buses.Count => _supplyFlow!.VoltagePu[element - _model.Buses.Count] is var pu && double.IsNaN(pu) ? 0
            : pu * _model.Supply!.Buses[element - _model.Buses.Count].Kv,
        _ => double.IsNaN(_flow.VoltagePu[element]) ? 0 : _flow.VoltagePu[element] * _model.Kv(element),
    };

    private double Measured(double value) => value * (1 + (_random.NextDouble() - 0.5) * 0.01);

    private static byte TypeOf(SignalKind kind, bool timed) => kind switch
    {
        SignalKind.Position => timed ? AsduType.DoublePointTime : AsduType.DoublePoint,
        SignalKind.Trip or SignalKind.Indicator => timed ? AsduType.SinglePointTime : AsduType.SinglePoint,
        _ => timed ? AsduType.FloatValueTime : AsduType.FloatValue,
    };

    private byte[] Data(SignalKind kind, double value, DateTime? time)
    {
        var type = TypeOf(kind, time is not null);
        var data = new byte[Asdu.SizeOf(type)];
        var target = kind switch { SignalKind.Position => value > 0.5 ? 2 : 1, SignalKind.Trip or SignalKind.Indicator => value > 0.5 ? 1 : 0, _ => -1 };
        if (target >= 0) data[0] = (byte)target;
        else BinaryPrimitives.WriteSingleLittleEndian(data, (float)value);
        if (time is { } t) Reading.WriteTime(data.AsSpan(target >= 0 ? 1 : 5), t);
        return data;
    }
}
