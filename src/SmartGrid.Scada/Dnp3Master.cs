using System.Net.Sockets;

namespace SmartGrid.Scada;

/// <summary>What a session needs from the master of any protocol.</summary>
public interface IFieldMaster
{
    event Action<bool, string?>? StateChanged;
    event Action<string>? Problem;
    Task RunAsync(CancellationToken cancel);
    void Refresh();
    Task<CommandReply> CommandAsync(CommandPoint point, bool close, CancellationToken cancel);
}

/// <summary>
/// DNP3 master over TCP: keeps one connection open to one or more outstations, asks for all values (class 0) after connecting and
/// every quarter of an hour, asks for events (classes 1 to 3) every few seconds and whenever an outstation says it has some, takes
/// unsolicited answers, and sends commands as control relay output blocks, with select before operate when the point asks for it.
/// </summary>
/// <param name="stations">Link addresses of the outstations.</param>
/// <param name="address">Link address of this master.</param>
/// <param name="readOnly">Never sends a command, whatever asks for it.</param>
public sealed class Dnp3Master(string host, int port, IReadOnlyList<int> stations, int address = 1, LinkTimes? linkTimes = null, bool readOnly = false) : IFieldMaster
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    private static readonly TimeSpan FullRefresh = TimeSpan.FromMinutes(15);
    public static TimeSpan EventPoll { get; set; } = TimeSpan.FromSeconds(2);

    private sealed class Pending(int station, int sequence)
    {
        public int Station => station;
        public int Next = sequence;
        public readonly List<byte> Statuses = [];
        public ushort Iin;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly LinkTimes _times = linkTimes ?? LinkTimes.Standard;
    private readonly SemaphoreSlim _oneRequest = new(1, 1);
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private readonly Dictionary<int, int> _sequence = [];
    private readonly HashSet<int> _restarted = [];
    private readonly Lock _gate = new();
    private Pending? _pending;
    private volatile Dnp3Link? _link;

    public event Action<bool, string?>? StateChanged;
    /// <summary>Values of one outstation, as they arrive.</summary>
    public event Action<int, IReadOnlyList<Dnp3Point>>? Received;
    public event Action<string>? Problem;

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

    public void Refresh()
    {
        try { _refresh.Release(); } catch (SemaphoreFullException) { /* already asked for */ }
    }

    private async Task WorkAsync(Stream stream, Action connected, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var link = new Dnp3Link(stream, master: true);
        var receive = ReceiveAsync(link, stop.Token);
        Task poll = Task.CompletedTask;
        try
        {
            _link = link;
            connected();
            StateChanged?.Invoke(true, null);
            poll = PollAsync(link, stop.Token);
            await await Task.WhenAny(receive, poll);
        }
        finally
        {
            _link = null;
            await stop.CancelAsync();
            lock (_gate) _pending?.Done.TrySetException(new IOException("Veza je prekinuta."));
            try { await Task.WhenAll(receive, poll); } catch { /* already reported */ }
        }
    }

    // ---- values ------------------------------------------------------------------------------

    private async Task PollAsync(Dnp3Link link, CancellationToken cancel)
    {
        var nextFull = DateTime.MinValue;
        while (true)
        {
            var full = DateTime.UtcNow >= nextFull || _refresh.Wait(0);
            foreach (var station in stations)
            {
                if (TakeRestart(station))
                    await AskAsync(link, station, s => Dnp3Objects.ClearRestart(s), L("brisanje oznake ponovnog pokretanja"), cancel);
                await AskAsync(link, station, s => Dnp3Objects.ReadClasses(s, full), full ? L("zahtev za sve vrednosti") : L("zahtev za promene"), cancel);
            }
            if (full) nextFull = DateTime.UtcNow + FullRefresh;
            await Task.Delay(EventPoll, cancel);
        }
    }

    private bool TakeRestart(int station) { lock (_gate) return _restarted.Remove(station); }

    /// <summary>One request and its whole answer. A station that does not answer is reported and the others are asked anyway.</summary>
    private async Task<Pending?> AskAsync(Dnp3Link link, int station, Func<int, byte[]> request, string what, CancellationToken cancel)
    {
        await _oneRequest.WaitAsync(cancel);
        try
        {
            var sequence = NextSequence(station);
            var pending = new Pending(station, sequence);
            lock (_gate) _pending = pending;
            await link.SendAsync(station, address, request(sequence), cancel);
            try { await pending.Done.Task.WaitAsync(_times.Confirm, cancel); }
            catch (TimeoutException)
            {
                Problem?.Invoke(L($"Stanica {station} ne odgovara na {what}."));
                return null;
            }
            if ((pending.Iin & Dnp3Objects.Refused) != 0) Problem?.Invoke(L($"Stanica {station} odbija {what} (IIN {pending.Iin:X4})."));
            return pending;
        }
        finally
        {
            lock (_gate) _pending = null;
            _oneRequest.Release();
        }
    }

    private int NextSequence(int station)
    {
        lock (_gate)
        {
            var sequence = _sequence.GetValueOrDefault(station);
            _sequence[station] = (sequence + 1) & 0x0F;
            return sequence;
        }
    }

    private async Task ReceiveAsync(Dnp3Link link, CancellationToken cancel)
    {
        while (true)
        {
            var fragment = await link.ReceiveAsync(cancel);
            var r = Dnp3Objects.Parse(fragment.Data);
            if (r.Function is not (Dnp3Objects.Response or Dnp3Objects.UnsolicitedResponse)) continue;
            if (r.Unreadable is not null) Problem?.Invoke(L($"Stanica {fragment.Source}: {r.Unreadable}."));
            if (r.Points.Count > 0) Received?.Invoke(fragment.Source, r.Points);
            if ((r.Iin & Dnp3Objects.DeviceRestart) != 0) lock (_gate) _restarted.Add(fragment.Source);
            if (r.Confirm) await link.SendAsync(fragment.Source, address, Dnp3Objects.ConfirmOf(r.Sequence, r.Unsolicited), cancel);
            if (r.Unsolicited)
            {
                if ((r.Iin & Dnp3Objects.EventsAvailable) != 0) Refresh();
                continue;
            }
            lock (_gate)
            {
                if (_pending is not { } p || p.Station != fragment.Source || p.Next != r.Sequence) continue;
                p.Next = (r.Sequence + 1) & 0x0F; // the fragments of one answer are numbered on
                p.Statuses.AddRange(r.ControlStatus);
                p.Iin |= r.Iin;
                if (r.Final) p.Done.TrySetResult();
            }
        }
    }

    // ---- commands ----------------------------------------------------------------------------

    /// <summary>Sends one command. It is never repeated: a repeated command could act on a changed network.</summary>
    public async Task<CommandReply> CommandAsync(CommandPoint point, bool close, CancellationToken cancel)
    {
        if (readOnly) return new(CommandOutcome.Rejected, L("probni rad, veza sa opremom samo čita"));
        if (_link is not { } link) return new(CommandOutcome.Rejected, L("nema veze sa uređajem"));
        if (point.Select)
        {
            var selected = await StepAsync(link, point, close, Dnp3Objects.Select, cancel);
            if (selected.Outcome != CommandOutcome.Accepted) return new(CommandOutcome.Rejected, L($"izbor aparata: {selected.Text}"));
            return await StepAsync(link, point, close, Dnp3Objects.Operate, cancel);
        }
        return await StepAsync(link, point, close, Dnp3Objects.DirectOperate, cancel);
    }

    private async Task<CommandReply> StepAsync(Dnp3Link link, CommandPoint point, bool close, byte function, CancellationToken cancel)
    {
        Pending? answer;
        try { answer = await AskAsync(link, point.Station, s => Dnp3Objects.Crob(s, function, point.Address, close, point.Double), L("komandu"), cancel); }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return new(CommandOutcome.Unknown, L("veza je prekinuta dok je komanda slata"));
        }
        if (answer is null) return new(function == Dnp3Objects.Select ? CommandOutcome.Rejected : CommandOutcome.Unknown, L("uređaj nije odgovorio"));
        if ((answer.Iin & Dnp3Objects.Refused) != 0) return new(CommandOutcome.Rejected, L("uređaj ne poznaje ovu tačku ili komandu"));
        if (answer.Statuses.Count == 0) return new(CommandOutcome.Unknown, L("uređaj nije vratio stanje komande"));
        return answer.Statuses[0] == 0 ? new(CommandOutcome.Accepted, L("uređaj je prihvatio komandu")) : new(CommandOutcome.Rejected, Dnp3Objects.ControlStatus(answer.Statuses[0]));
    }

    private static string Explain(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => L("Uređaj odbija vezu. Proveri adresu i port."),
        SocketException { SocketErrorCode: SocketError.HostNotFound } => L("Adresa ne postoji."),
        SocketException => L("Uređaj nije dostupan na mreži."),
        OperationCanceledException => L("Uređaj nije odgovorio na vreme."),
        ProtocolException p => p.Message,
        EndOfStreamException => L("Uređaj je zatvorio vezu."),
        _ => L("Veza je prekinuta."),
    };
}
