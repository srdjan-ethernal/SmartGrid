using System.Diagnostics;

namespace SmartGrid.Scada;

/// <summary>Timeouts and windows of the standard, with its default values.</summary>
/// <param name="Confirm">t1: how long to wait for an acknowledgement.</param>
/// <param name="Acknowledge">t2: latest acknowledgement of received messages.</param>
/// <param name="Idle">t3: silence after which the line is tested.</param>
public sealed record LinkTimes(TimeSpan Connect, TimeSpan Confirm, TimeSpan Acknowledge, TimeSpan Idle)
{
    public static readonly LinkTimes Standard = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20));
    public const int SendWindow = 12, ReceiveWindow = 8;
}

/// <summary>
/// Transport layer of IEC 60870-5-104: frames, numbering, acknowledgements and line tests.
/// The same code serves both ends of the connection.
/// </summary>
public sealed class Iec104Link(Stream stream, LinkTimes times)
{
    private const byte Start = 0x68, StartAct = 0x07, StartCon = 0x0B, StopAct = 0x13, StopCon = 0x23, TestAct = 0x43, TestCon = 0x83;
    private const int Modulo = 1 << 15;

    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly SemaphoreSlim _window = new(LinkTimes.SendWindow, LinkTimes.SendWindow);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly Queue<long> _waiting = new(); // when each message still without acknowledgement was sent
    private int _sent, _received, _unacknowledged;
    private long _oldestUnacknowledged, _lastReceived = Stopwatch.GetTimestamp();
    private long? _testSent;

    /// <summary>True while messages with data may be exchanged.</summary>
    public bool Started { get; private set; }

    /// <summary>Works until the connection ends, which is always reported as an exception.</summary>
    public async Task RunAsync(Func<Asdu, ValueTask> received, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var read = ReadAsync(received, stop.Token);
        var watch = WatchAsync(stop.Token);
        var first = await Task.WhenAny(read, watch);
        await stop.CancelAsync();
        try { await Task.WhenAll(read, watch); } catch { /* the first one explains what happened */ }
        await first;
    }

    /// <summary>Opens the transfer of data, from the controlling side.</summary>
    public async Task StartAsync(CancellationToken cancel)
    {
        await WriteAsync([Start, 4, StartAct, 0, 0, 0], cancel);
        await _started.Task.WaitAsync(times.Confirm, cancel);
    }

    public async Task SendAsync(Asdu asdu, CancellationToken cancel)
    {
        if (!Started) throw new IOException(L("Veza nije otvorena."));
        var body = asdu.Encode();
        await _window.WaitAsync(cancel);
        await _write.WaitAsync(cancel);
        try
        {
            var frame = new byte[6 + body.Length];
            lock (_gate)
            {
                (frame[0], frame[1]) = (Start, (byte)(4 + body.Length));
                (frame[2], frame[3]) = ((byte)(_sent << 1), (byte)(_sent >> 7));
                (frame[4], frame[5]) = ((byte)(_received << 1), (byte)(_received >> 7));
                _sent = (_sent + 1) % Modulo;
                _unacknowledged = 0;
                _waiting.Enqueue(Stopwatch.GetTimestamp());
            }
            body.CopyTo(frame, 6);
            await stream.WriteAsync(frame, cancel);
        }
        finally { _write.Release(); }
    }

    private async Task ReadAsync(Func<Asdu, ValueTask> received, CancellationToken cancel)
    {
        var header = new byte[6];
        while (true)
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, 2), cancel);
            if (header[0] != Start || header[1] is < 4 or > 253) throw new ProtocolException(L("Primljeno je nešto što nije IEC 104 poruka."));
            await stream.ReadExactlyAsync(header.AsMemory(2, 4), cancel);
            var body = new byte[header[1] - 4];
            await stream.ReadExactlyAsync(body, cancel);
            lock (_gate) _lastReceived = Stopwatch.GetTimestamp();

            if ((header[2] & 1) == 0) // numbered message with data
            {
                var number = (header[2] | header[3] << 8) >> 1;
                bool answer;
                lock (_gate)
                {
                    if (number != _received) throw new ProtocolException(L($"Poruka broj {number} umesto {_received}."));
                    _received = (_received + 1) % Modulo;
                    if (_unacknowledged++ == 0) _oldestUnacknowledged = _lastReceived;
                    answer = _unacknowledged >= LinkTimes.ReceiveWindow;
                }
                Confirmed((header[4] | header[5] << 8) >> 1);
                if (answer) await AcknowledgeAsync(cancel);
                if (Started) await received(Asdu.Decode(body));
            }
            else if ((header[2] & 2) == 0) // only an acknowledgement
            {
                Confirmed((header[4] | header[5] << 8) >> 1);
            }
            else
            {
                await ControlAsync(header[2], cancel);
            }
        }
    }

    private async Task ControlAsync(byte function, CancellationToken cancel)
    {
        switch (function)
        {
            case StartAct:
                Started = true;
                await WriteAsync([Start, 4, StartCon, 0, 0, 0], cancel);
                break;
            case StartCon:
                Started = true;
                _started.TrySetResult();
                break;
            case StopAct:
                Started = false;
                await WriteAsync([Start, 4, StopCon, 0, 0, 0], cancel);
                break;
            case TestAct:
                await WriteAsync([Start, 4, TestCon, 0, 0, 0], cancel);
                break;
            case TestCon:
                lock (_gate) _testSent = null;
                break;
        }
    }

    private void Confirmed(int next)
    {
        int count;
        lock (_gate)
        {
            var first = (_sent - _waiting.Count + Modulo) % Modulo;
            count = (next - first + Modulo) % Modulo;
            if (count > _waiting.Count) throw new ProtocolException(L($"Potvrđena je poruka {next}, koja nije poslata."));
            for (var i = 0; i < count; i++) _waiting.Dequeue();
        }
        if (count > 0) _window.Release(count);
    }

    private async Task AcknowledgeAsync(CancellationToken cancel)
    {
        byte[] frame;
        lock (_gate)
        {
            frame = [Start, 4, 1, 0, (byte)(_received << 1), (byte)(_received >> 7)];
            _unacknowledged = 0;
        }
        await WriteAsync(frame, cancel);
    }

    private async Task WatchAsync(CancellationToken cancel)
    {
        var shortest = Math.Min(times.Acknowledge.TotalMilliseconds, Math.Min(times.Idle.TotalMilliseconds, times.Confirm.TotalMilliseconds));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Clamp(shortest / 5, 10, 500)));
        while (await timer.WaitForNextTickAsync(cancel))
        {
            bool acknowledge, test;
            lock (_gate)
            {
                if (_waiting.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest) > times.Confirm)
                    throw new TimeoutException(L("Uređaj ne potvrđuje poruke.")) { Data = { ["own"] = true } };
                if (_testSent is { } sent && Stopwatch.GetElapsedTime(sent) > times.Confirm)
                    throw new TimeoutException(L("Uređaj ne odgovara na proveru veze.")) { Data = { ["own"] = true } };
                acknowledge = _unacknowledged > 0 && Stopwatch.GetElapsedTime(_oldestUnacknowledged) > times.Acknowledge * 0.8;
                test = _testSent is null && Stopwatch.GetElapsedTime(_lastReceived) > times.Idle;
                if (test) _testSent = Stopwatch.GetTimestamp();
            }
            if (acknowledge) await AcknowledgeAsync(cancel);
            if (test) await WriteAsync([Start, 4, TestAct, 0, 0, 0], cancel);
        }
    }

    private async Task WriteAsync(byte[] frame, CancellationToken cancel)
    {
        await _write.WaitAsync(cancel);
        try { await stream.WriteAsync(frame, cancel); }
        finally { _write.Release(); }
    }
}
