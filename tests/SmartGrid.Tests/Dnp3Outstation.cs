using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>
/// A small DNP3 outstation for the tests: one TCP port, any number of station addresses behind it. Double-bit inputs answer as
/// object 3/2 with events 4/2, binary inputs as 1/2 with events 2/2, analog inputs as 30/5 with events 32/7. Controls go to
/// <see cref="Operated"/>; select before operate is checked.
/// </summary>
public sealed class Dnp3Outstation : IAsyncDisposable
{
    private sealed class Station
    {
        public readonly SortedDictionary<int, int> Doubles = [];
        public readonly SortedDictionary<int, bool> Binaries = [];
        public readonly SortedDictionary<int, float> Analogs = [];
        public readonly List<byte[]> Events = [];
        public bool Restarted = true;
        public (int Index, byte Code)? Selected;
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<int, Station> _stations = [];
    private readonly Lock _gate = new();
    private readonly Task _serve;

    public int Port { get; }
    /// <summary>Station, index, close: true to close, false to open. Return a control status, 0 for success.</summary>
    public Func<int, int, bool, byte> Operated { get; set; } = (_, _, _) => 0;
    public int Requests;
    public int Restarts;

    public Dnp3Outstation()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _serve = ServeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _serve; } catch { /* stopping */ }
    }

    private Station Of(int station)
    {
        if (!_stations.TryGetValue(station, out var s)) _stations[station] = s = new();
        return s;
    }

    /// <summary>Sets a position: 1 open, 2 closed. An event is made when the station is already known to the master.</summary>
    public void SetDouble(int station, int index, bool closed, bool eventToo = true)
    {
        lock (_gate)
        {
            var s = Of(station);
            var state = closed ? 2 : 1;
            if (s.Doubles.TryGetValue(index, out var old) && old == state) return;
            s.Doubles[index] = state;
            if (eventToo) s.Events.Add([4, 2, 0x28, 1, 0, .. U16(index), (byte)(0x01 | state << 6), .. Now()]);
        }
    }

    public void SetBinary(int station, int index, bool on, bool eventToo = true)
    {
        lock (_gate)
        {
            var s = Of(station);
            s.Binaries[index] = on;
            if (eventToo) s.Events.Add([2, 2, 0x28, 1, 0, .. U16(index), (byte)(0x01 | (on ? 0x80 : 0)), .. Now()]);
        }
    }

    public void SetAnalog(int station, int index, float value, bool eventToo = false)
    {
        lock (_gate)
        {
            var s = Of(station);
            s.Analogs[index] = value;
            if (eventToo) s.Events.Add([32, 7, 0x28, 1, 0, .. U16(index), 0x01, .. F32(value), .. Now()]);
        }
    }

    private static byte[] U16(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); return b; }
    private static byte[] F32(float v) { var b = new byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, v); return b; }
    private static byte[] Now()
    {
        var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var b = new byte[6];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)ms);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), (ushort)(ms >> 32));
        return b;
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            var link = new Dnp3Link(client.GetStream(), master: false);
            try
            {
                while (true)
                {
                    var f = await link.ReceiveAsync(_stop.Token);
                    if (Answer(f.Destination, f.Data) is { } answer) await link.SendAsync(f.Source, f.Destination, answer, _stop.Token);
                }
            }
            catch (Exception) when (!_stop.IsCancellationRequested) { /* the master went away; wait for the next */ }
        }
    }

    private byte[]? Answer(int address, byte[] request)
    {
        var sequence = request[0] & 0x0F;
        var function = request[1];
        if (function == Dnp3Objects.Confirm) return null;
        Interlocked.Increment(ref Requests);
        lock (_gate)
        {
            var s = Of(address);
            var objects = new List<byte>();
            switch (function)
            {
                case Dnp3Objects.Read:
                    var integrity = Contains(request, [60, 1]);
                    if (integrity)
                    {
                        foreach (var (i, state) in s.Doubles) objects.AddRange([3, 2, 0x28, 1, 0, .. U16(i), (byte)(0x01 | state << 6)]);
                        foreach (var (i, on) in s.Binaries) objects.AddRange([1, 2, 0x28, 1, 0, .. U16(i), (byte)(0x01 | (on ? 0x80 : 0))]);
                        if (s.Analogs.Count > 0)
                        {
                            // Analogs in one run with start and stop, as most outstations send them.
                            var (first, last) = (s.Analogs.Keys.First(), s.Analogs.Keys.Last());
                            objects.AddRange([30, 5, 0x01, .. U16(first), .. U16(last)]);
                            for (var i = first; i <= last; i++) objects.AddRange([s.Analogs.ContainsKey(i) ? (byte)0x01 : (byte)0x00, .. F32(s.Analogs.GetValueOrDefault(i))]);
                        }
                    }
                    foreach (var e in s.Events) objects.AddRange(e);
                    s.Events.Clear();
                    break;
                case Dnp3Objects.Write:
                    if (Contains(request, [80, 1])) { s.Restarted = false; Interlocked.Increment(ref Restarts); }
                    break;
                case Dnp3Objects.Select or Dnp3Objects.Operate or Dnp3Objects.DirectOperate:
                    var index = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(7));
                    var code = request[9];
                    byte status;
                    if (function == Dnp3Objects.Select) { s.Selected = (index, code); status = 0; }
                    else if (function == Dnp3Objects.Operate && s.Selected != (index, code)) status = 2;
                    else status = Operated(address, index, (code & 0xC0) == 0x40 || code == 0x03);
                    if (function != Dnp3Objects.Select) s.Selected = null;
                    var echo = request[2..];
                    echo[^1] = status;
                    objects.AddRange(echo);
                    break;
                default:
                    return [Dnp3Objects.Control(true, true, false, false, sequence), Dnp3Objects.Response, 0, 0x01]; // function not supported
            }
            var iin1 = (byte)((s.Restarted ? 0x80 : 0) | (s.Events.Count > 0 ? 0x02 : 0));
            return [Dnp3Objects.Control(true, true, false, false, sequence), Dnp3Objects.Response, iin1, 0, .. objects];
        }
    }

    private static bool Contains(byte[] request, byte[] groupVariation)
    {
        for (var i = 2; i + 1 < request.Length; i++)
            if (request[i] == groupVariation[0] && request[i + 1] == groupVariation[1]) return true;
        return false;
    }
}
