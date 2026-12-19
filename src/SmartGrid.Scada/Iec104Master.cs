using System.Net.Sockets;

namespace SmartGrid.Scada;

public enum CommandOutcome
{
    /// <summary>The device accepted the command. Only the reported position proves that it was carried out.</summary>
    Accepted,
    /// <summary>The device refused, or the command never left. The switch did not move because of it.</summary>
    Rejected,
    /// <summary>The command was sent and nothing is known about it.</summary>
    Unknown,
}

public sealed record CommandReply(CommandOutcome Outcome, string Text);

/// <param name="Double">Double command, otherwise a single one.</param>
/// <param name="Select">Select before operate.</param>
public sealed record CommandPoint(int Station, int Address, bool Double, bool Select);

/// <summary>Controlling station: keeps one connection open, asks for all values and sends commands.</summary>
/// <param name="readOnly">Never sends a command, whatever asks for it. Reading the station is still possible.</param>
public sealed class Iec104Master(string host, int port, IReadOnlyList<int> stations, LinkTimes? linkTimes = null, bool readOnly = false) : IFieldMaster
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    private static readonly TimeSpan FullRefresh = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LongestAnswer = TimeSpan.FromSeconds(60);

    private sealed record Request(byte Type, int Station, int Address, byte? Data, TaskCompletionSource<Asdu> Confirmed, TaskCompletionSource Ended);

    private readonly LinkTimes _times = linkTimes ?? LinkTimes.Standard;
    private readonly SemaphoreSlim _oneCommand = new(1, 1);
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private readonly Lock _gate = new();
    private readonly List<Request> _requests = [];
    private volatile Iec104Link? _link;

    /// <summary>Connected or not, with the reason when it is not.</summary>
    public event Action<bool, string?>? StateChanged;

    /// <summary>Every message that carries process values.</summary>
    public event Action<Asdu>? Received;

    /// <summary>Something that has to be corrected in the device or in the list of signals.</summary>
    public event Action<string>? Problem;

    /// <summary>Connects again after every interruption until it is cancelled.</summary>
    public async Task RunAsync(CancellationToken cancel)
    {
        var failures = 0;
        while (!cancel.IsCancellationRequested)
        {
            string reason;
            try
            {
                using var client = new TcpClient { NoDelay = true };
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    limit.CancelAfter(_times.Connect);
                    await client.ConnectAsync(host, port, limit.Token);
                }
                await WorkAsync(client.GetStream(), () => failures = 0, cancel);
                reason = L("Veza je zatvorena.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
            catch (Exception ex) { reason = Explain(ex); }
            StateChanged?.Invoke(false, reason);
            try { await Task.Delay(Pauses[Math.Min(failures++, Pauses.Length - 1)], cancel); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task WorkAsync(Stream stream, Action connected, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var link = new Iec104Link(stream, _times);
        var run = link.RunAsync(OnAsdu, stop.Token);
        var refresh = Task.CompletedTask;
        try
        {
            await await Task.WhenAny(run, link.StartAsync(stop.Token));
            _link = link;
            connected();
            StateChanged?.Invoke(true, null);
            refresh = RefreshAsync(link, stop.Token);
            await await Task.WhenAny(run, refresh);
        }
        finally
        {
            _link = null;
            await stop.CancelAsync();
            FailRequests();
            try { await Task.WhenAll(run, refresh); } catch { /* already reported */ }
        }
    }

    // ---- values ------------------------------------------------------------------------------

    /// <summary>Asks for all values as soon as possible.</summary>
    public void Refresh()
    {
        try { _refresh.Release(); } catch (SemaphoreFullException) { /* already asked for */ }
    }

    private async Task RefreshAsync(Iec104Link link, CancellationToken cancel)
    {
        while (true)
        {
            foreach (var station in stations)
            {
                var request = Expect(AsduType.Interrogation, station, 0, null);
                try
                {
                    await link.SendAsync(new Asdu(AsduType.Interrogation, Cause.Activation, station, [new(0, [20])]), cancel);
                    var answer = await request.Confirmed.Task.WaitAsync(LongestAnswer, cancel);
                    if (Refusal(answer) is { } refusal)
                    {
                        Problem?.Invoke(L($"Stanica {station} ne odgovara na zahtev za sve vrednosti: {refusal}"));
                        continue;
                    }
                    await request.Ended.Task.WaitAsync(LongestAnswer, cancel);
                }
                catch (TimeoutException) { Problem?.Invoke(L($"Stanica {station} nije završila slanje svih vrednosti.")); }
                finally { Forget(request); }
            }
            await _refresh.WaitAsync(FullRefresh, cancel);
        }
    }

    private ValueTask OnAsdu(Asdu asdu)
    {
        if (asdu.Test) return ValueTask.CompletedTask;
        if (asdu.Type is AsduType.Interrogation or AsduType.SingleCommand or AsduType.DoubleCommand || asdu.Cause is >= Cause.UnknownType and <= Cause.UnknownAddress)
        {
            Answer(asdu);
        }
        else if (asdu.Type == AsduType.EndOfInitialization)
        {
            Refresh(); // the device has restarted
        }
        else
        {
            Received?.Invoke(asdu);
        }
        return ValueTask.CompletedTask;
    }

    // ---- commands ----------------------------------------------------------------------------

    /// <summary>Sends one command. It is never repeated: a repeated command could act on a changed network.</summary>
    public async Task<CommandReply> CommandAsync(CommandPoint point, bool close, CancellationToken cancel)
    {
        if (readOnly) return new(CommandOutcome.Rejected, L("probni rad, veza sa opremom samo čita"));
        if (_link is not { } link) return new(CommandOutcome.Rejected, L("nema veze sa uređajem"));
        await _oneCommand.WaitAsync(cancel);
        try
        {
            if (point.Select)
            {
                var selected = await StepAsync(link, point, close, select: true, cancel);
                // Nothing has been executed yet, so every failure here is a refusal.
                if (selected.Outcome != CommandOutcome.Accepted) return new(CommandOutcome.Rejected, L($"izbor aparata: {selected.Text}"));
            }
            return await StepAsync(link, point, close, select: false, cancel);
        }
        finally { _oneCommand.Release(); }
    }

    private async Task<CommandReply> StepAsync(Iec104Link link, CommandPoint point, bool close, bool select, CancellationToken cancel)
    {
        var type = point.Double ? AsduType.DoubleCommand : AsduType.SingleCommand;
        var data = (byte)((point.Double ? close ? 2 : 1 : close ? 1 : 0) | (select ? 0x80 : 0));
        var request = Expect(type, point.Station, point.Address, data);
        var sent = false;
        try
        {
            if (!link.Started) return new(CommandOutcome.Rejected, L("nema veze sa uređajem"));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(_times.Confirm);
            sent = true; // from here on the message may have left even when sending reports an error
            await link.SendAsync(new Asdu(type, Cause.Activation, point.Station, [new(point.Address, [data])]), limit.Token);
            var answer = await request.Confirmed.Task.WaitAsync(limit.Token);
            return Refusal(answer) is { } refusal ? new(CommandOutcome.Rejected, refusal) : new(CommandOutcome.Accepted, L("uređaj je prihvatio komandu"));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            return sent ? new(CommandOutcome.Unknown, L("uređaj nije odgovorio")) : new(CommandOutcome.Rejected, L("komanda nije poslata"));
        }
        finally { Forget(request); }
    }

    private static string? Refusal(Asdu answer) => answer.Cause switch
    {
        Cause.ActivationConfirmed when !answer.Negative => null,
        Cause.ActivationConfirmed => L("uređaj je odbio"),
        Cause.UnknownType => L("uređaj ne poznaje ovu vrstu poruke"),
        Cause.UnknownStation => L("uređaj ne poznaje adresu stanice"),
        Cause.UnknownAddress => L("uređaj ne poznaje adresu signala"),
        _ => L($"uređaj je odbio (uzrok {answer.Cause})"),
    };

    // ---- answers -----------------------------------------------------------------------------

    private Request Expect(byte type, int station, int address, byte? data)
    {
        var request = new Request(type, station, address, data,
            new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate) _requests.Add(request);
        return request;
    }

    private void Forget(Request request) { lock (_gate) _requests.Remove(request); }

    private void Answer(Asdu asdu)
    {
        var o = asdu.Objects.FirstOrDefault();
        Request? request;
        lock (_gate)
            request = _requests.FirstOrDefault(r => r.Type == asdu.Type && r.Station == asdu.Station && (o is null || r.Address == o.Address)
                && (r.Data is null || o is null || o.Data[0] == r.Data));
        if (request is null) return;
        if (asdu.Cause == Cause.ActivationEnded) request.Ended.TrySetResult();
        else if (asdu.Cause != Cause.Activation) request.Confirmed.TrySetResult(asdu);
    }

    private void FailRequests()
    {
        lock (_gate)
            foreach (var r in _requests)
            {
                r.Confirmed.TrySetException(new IOException(L("Veza je prekinuta.")));
                r.Ended.TrySetException(new IOException(L("Veza je prekinuta.")));
                _ = r.Confirmed.Task.Exception;
                _ = r.Ended.Task.Exception;
            }
    }

    private static string Explain(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => L("Uređaj odbija vezu. Proveri adresu i port."),
        SocketException { SocketErrorCode: SocketError.HostNotFound } => L("Adresa ne postoji."),
        SocketException => L("Uređaj nije dostupan na mreži."),
        OperationCanceledException => L("Uređaj nije odgovorio na vreme."),
        TimeoutException t when t.Data.Contains("own") => t.Message,
        TimeoutException => L("Uređaj nije odgovorio na vreme."),
        ProtocolException p => p.Message,
        EndOfStreamException => L("Uređaj je zatvorio vezu."),
        _ => L("Veza je prekinuta."),
    };
}
