using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace SmartGrid.Scada;

/// <summary>A value as MMS carries it.</summary>
public sealed record MmsData(int Tag, object? Value, IReadOnlyList<MmsData> Items)
{
    public const byte Failure = 0x80, Array = 0xA1, Structure = 0xA2, Boolean = 0x83, BitString = 0x84, Integer = 0x85, Unsigned = 0x86,
        Float = 0x87, Octets = 0x89, Visible = 0x8A, Mms = 0x90, UtcTime = 0x91;

    public static MmsData Parse(Ber.Node node) => node.Tag switch
    {
        Array or Structure => new(node.Tag, null, [.. node.Children().Select(Parse)]),
        Boolean => new(node.Tag, node.Length > 0 && node.Content[0] != 0, []),
        BitString => new(node.Tag, node.Content.ToArray(), []),
        Integer => new(node.Tag, node.Integer(), []),
        Unsigned => new(node.Tag, Whole(node.Content), []),
        Float when node.Length == 5 => new(node.Tag, (double)BinaryPrimitives.ReadSingleBigEndian(node.Content[1..]), []),
        Float when node.Length == 9 => new(node.Tag, BinaryPrimitives.ReadDoubleBigEndian(node.Content[1..]), []),
        Visible or Mms => new(node.Tag, Encoding.UTF8.GetString(node.Content), []),
        UtcTime when node.Length == 8 => new(node.Tag, Time(node.Content), []),
        Failure => new(node.Tag, node.Length > 0 ? (long)node.Integer() : 0L, []),
        _ => new(node.Tag, node.Content.ToArray(), []),
    };

    public bool Failed => Tag == Failure;

    private static long Whole(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        foreach (var b in bytes) value = value << 8 | b;
        return value;
    }

    /// <summary>What the system can use: a position, a state or a measurement, with its quality and time when the value is a whole data object.</summary>
    public Reading? Reading()
    {
        if (Tag == Structure)
        {
            if (Items.Count == 0 || Items[0].Reading() is not { } first) return null;
            var good = first.Good && (Items.Count < 2 || Items[1].Tag != BitString || Items[1].QualityGood);
            var time = Items.FirstOrDefault(i => i.Tag == UtcTime)?.Value as DateTime?;
            return first with { Good = good, DeviceTime = time ?? first.DeviceTime };
        }
        return Tag switch
        {
            Boolean => new((bool)Value! ? 1 : 0, true, null),
            // Dbpos: 01 off, 10 on; 00 and 11 mean that the position is not known.
            BitString when Value is byte[] { Length: >= 2 } bits && bits[0] <= 6 => (bits[1] & 0xC0) switch
            {
                0x80 => new(1, true, null),
                0x40 => new(0, true, null),
                _ => new(0, false, null),
            },
            Integer or Unsigned => new((long)Value!, true, null),
            Float => new((double)Value!, double.IsFinite((double)Value!), null),
            _ => null,
        };
    }

    /// <summary>Validity of the quality bit string: the first two bits are 00 when the value is good.</summary>
    public bool QualityGood => Value is byte[] { Length: >= 2 } q && (q[1] & 0xC0) == 0;

    public static DateTime Time(ReadOnlySpan<byte> utc)
    {
        var seconds = BinaryPrimitives.ReadUInt32BigEndian(utc);
        var fraction = (utc[4] << 16 | utc[5] << 8 | utc[6]) / (double)(1 << 24);
        return DateTime.UnixEpoch.AddSeconds(seconds + fraction).ToLocalTime();
    }

    public static byte[] Utc(DateTime time)
    {
        var since = time.ToUniversalTime() - DateTime.UnixEpoch;
        var seconds = (uint)Math.Floor(since.TotalSeconds);
        var fraction = (int)((since.TotalSeconds - seconds) * (1 << 24));
        var result = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(result, seconds);
        (result[4], result[5], result[6], result[7]) = ((byte)(fraction >> 16), (byte)(fraction >> 8), (byte)fraction, 0x0A); // 10 bits of accuracy
        return result;
    }
}

/// <summary>Messages of MMS (ISO 9506) that a client of IEC 61850 devices needs.</summary>
public static class MmsPdu
{
    public const byte ConfirmedRequest = 0xA0, ConfirmedResponse = 0xA1, ConfirmedError = 0xA2, Unconfirmed = 0xA3, Reject = 0xA4,
        InitiateRequest = 0xA8, InitiateResponse = 0xA9, InitiateError = 0xAA, ConcludeRequest = 0xAB;
    public const byte Read = 0xA4, Write = 0xA5;

    public static byte[] Initiate() => Ber.Tlv(InitiateRequest,
        Ber.Integer(0x80, 65000),
        Ber.Integer(0x81, 5),
        Ber.Integer(0x82, 5),
        Ber.Integer(0x83, 10),
        Ber.Tlv(0xA4,
            Ber.Integer(0x80, 1),
            Ber.Tlv(0x81, [0x05, 0xF1, 0x00]),
            Ber.Tlv(0x82, [0x03, 0xEE, 0x1C, 0x00, 0x00, 0x04, 0x08, 0x00, 0x00, 0x79, 0xEF, 0x18])));

    public static byte[] InitiateAnswer() => Ber.Tlv(InitiateResponse,
        Ber.Integer(0x80, 65000), Ber.Integer(0x81, 5), Ber.Integer(0x82, 5), Ber.Integer(0x83, 10),
        Ber.Tlv(0xA4, Ber.Integer(0x80, 1), Ber.Tlv(0x81, [0x05, 0xF1, 0x00]), Ber.Tlv(0x82, [0x03, 0xEE, 0x1C, 0x00, 0x00, 0x04, 0x08, 0x00, 0x00, 0x79, 0xEF, 0x18])));

    /// <summary>A domain-specific object name, or a VMD-specific one without a domain.</summary>
    private static byte[] Name(string? domain, string item) => Ber.Tlv(0xA0, string.IsNullOrEmpty(domain) ? Ber.Text(0x80, item) : Ber.Tlv(0xA1, Ber.Text(0x1A, domain), Ber.Text(0x1A, item)));

    public static byte[] ReadRequest(int invoke, IEnumerable<(string? Domain, string Item)> names) => Ber.Tlv(ConfirmedRequest,
        Ber.Integer(0x02, invoke),
        Ber.Tlv(Read, Ber.Tlv(0xA1, Ber.Tlv(0xA0, [.. names.SelectMany(n => Ber.Tlv(0x30, Name(n.Domain, n.Item)))]))));

    public static byte[] WriteRequest(int invoke, string domain, string item, byte[] data) => Ber.Tlv(ConfirmedRequest,
        Ber.Integer(0x02, invoke),
        Ber.Tlv(Write, Ber.Tlv(0xA0, Ber.Tlv(0x30, Name(domain, item))), Ber.Tlv(0xA0, data)));

    /// <summary>Oper or SBOw of a controllable double point with normal security, as IEC 61850-7-2 describes it.</summary>
    public static byte[] Operate(bool close, byte number, DateTime at, string originator) => Ber.Tlv(MmsData.Structure,
        Ber.Tlv(MmsData.Boolean, [(byte)(close ? 0xFF : 0x00)]),
        Ber.Tlv(MmsData.Structure, Ber.Integer(MmsData.Integer, 3), Ber.Tlv(MmsData.Octets, Encoding.ASCII.GetBytes(originator))),
        Ber.Unsigned(MmsData.Unsigned, number),
        Ber.Tlv(MmsData.UtcTime, MmsData.Utc(at)),
        Ber.Tlv(MmsData.Boolean, [0x00]),
        Ber.Tlv(MmsData.BitString, [0x06, 0x00]));

    public static string AccessError(long code) => code switch
    {
        1 => L("kvar uređaja"),
        2 => L("privremeno nedostupno"),
        3 => L("pristup nije dozvoljen"),
        4 => L("objekat nije definisan"),
        5 => L("pogrešna adresa"),
        6 or 7 => L("pogrešan tip podatka"),
        9 => L("pristup nije podržan"),
        10 => L("objekat ne postoji"),
        11 => L("pogrešna vrednost"),
        _ => L($"greška pristupa {code}"),
    };
}

/// <summary>An object reference of IEC 61850, such as <c>IED1LD0/XCBR1.Pos</c>, and where MMS keeps it.</summary>
public static class Iec61850Reference
{
    private static readonly string[] Measured = ["mag", "cVal", "instMag", "instCVal"];

    /// <summary>Null when it is fine, otherwise why not.</summary>
    public static string? Problem(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return L("nedostaje IEC 61850 referenca");
        var text = Strip(reference, out _);
        var slash = text.IndexOf('/');
        if (slash <= 0 || slash == text.Length - 1) return L($"referenca „{reference}“ nema oblik LD/LN.DO");
        var parts = text[(slash + 1)..].Split('.');
        if (parts.Length < 2 || parts.Any(p => p.Length == 0)) return L($"referenca „{reference}“ nema oblik LD/LN.DO");
        return text.Any(c => c > 127 || char.IsWhiteSpace(c)) ? L($"referenca „{reference}“ sme da ima samo slova bez kvačica, brojeve i znake") : null;
    }

    /// <summary>A state or a measurement. The functional constraint is ST, or MX for magnitudes, unless it is given as [FC].</summary>
    public static (string Domain, string Item) Value(string reference)
    {
        var text = Strip(reference, out var fc);
        var (domain, parts) = Split(text);
        fc ??= parts.Skip(2).Any(p => Measured.Contains(p, StringComparer.Ordinal)) ? "MX" : "ST";
        return (domain, string.Join('$', [parts[0], fc, .. parts.Skip(1)]));
    }

    /// <summary>The control object of a controllable data object, such as <c>LD/CSWI1.Pos</c>: Oper, SBO or SBOw.</summary>
    public static (string Domain, string Item) Control(string reference, string attribute)
    {
        var (domain, parts) = Split(Strip(reference, out _));
        return (domain, string.Join('$', [parts[0], "CO", parts[1], attribute]));
    }

    private static (string Domain, string[] Parts) Split(string text)
    {
        var slash = text.IndexOf('/');
        return (text[..slash], text[(slash + 1)..].Split('.'));
    }

    private static string Strip(string reference, out string? fc)
    {
        var text = reference.Trim();
        fc = null;
        if (text.EndsWith(']') && text.LastIndexOf('[') is var open and > 0)
        {
            fc = text[(open + 1)..^1].Trim().ToUpperInvariant();
            text = text[..open].Trim();
        }
        return text;
    }
}

/// <param name="Address">Number of the signal in the list, by which the session knows it.</param>
/// <param name="Command">A control object; otherwise a value that is read.</param>
public sealed record Iec61850Point(int Station, int Address, string Reference, bool Measured, bool Command);

/// <summary>
/// Client of IEC 61850 devices over MMS: keeps one association open, reads all states and measurements every few seconds,
/// and controls switches by writing Oper, after SBO when select before operate is wanted (normal security). Reports are not
/// used yet: the values are read, so a change is seen at the next reading.
/// </summary>
/// <param name="readOnly">Never sends a command, whatever asks for it.</param>
/// <param name="tase2">
/// The other end is a control centre speaking ICCP (TASE.2) over the same MMS: the references are names of its data
/// values (see <see cref="Tase2Reference"/>), the values are its indication points, and nothing is ever commanded.
/// </param>
public sealed class Iec61850Master(string host, int port, IReadOnlyList<Iec61850Point> points, bool readOnly = false, bool tase2 = false) : IFieldMaster
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    public static TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(2);
    public static TimeSpan AnswerTime { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Values that come by reports are still read now and then, in case a report was lost.</summary>
    public static TimeSpan ReportedPoll { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>Uses the report control blocks of the devices when they have them.</summary>
    public static bool UseReports { get; set; } = true;
    public const int MostPerRead = 40;
    public const string Originator = "SmartGrid DMS";

    private readonly ConcurrentDictionary<int, TaskCompletionSource<Ber.Node>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private Stream? _stream;
    private int _invoke;
    private byte _control;

    /// <summary>By report identifier: the control block, and per member of its data set the points it gives.</summary>
    private readonly ConcurrentDictionary<string, (ReportControl Control, List<Iec61850Point>[] Points)> _reports = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Iec61850Point, bool> _covered = new();

    /// <summary>Points whose values come by reports, and the control blocks that send them.</summary>
    public (int Points, int Controls) Reporting => (_covered.Count, _reports.Count);

    public event Action<bool, string?>? StateChanged;
    public event Action<Iec61850Point, Reading>? Received;
    public event Action<string>? Problem;

    public void Refresh()
    {
        if (_refresh.CurrentCount == 0) try { _refresh.Release(); } catch (SemaphoreFullException) { }
    }

    public async Task RunAsync(CancellationToken cancel)
    {
        var failures = 0;
        while (!cancel.IsCancellationRequested)
        {
            string reason;
            try
            {
                using var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(host, port, cancel);
                var stream = client.GetStream();
                if (await AssociateAsync(stream, cancel) is { } refused) throw new IOException(refused);
                _stream = stream;
                failures = 0;
                StateChanged?.Invoke(true, null);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                var receive = ReceiveAsync(stream, session.Token);
                _reports.Clear();
                _covered.Clear();
                // Beside the reading, so that a device that does not know the services does not hold the values back.
                var reports = !tase2 && UseReports ? SetUpReportsAsync(session.Token) : Task.CompletedTask;
                var full = DateTime.MinValue;
                try
                {
                    while (!session.IsCancellationRequested && !receive.IsCompleted)
                    {
                        var all = DateTime.UtcNow - full >= ReportedPoll;
                        await ReadAllAsync(all, session.Token);
                        if (all) full = DateTime.UtcNow;
                        await Task.WhenAny(_refresh.WaitAsync(Poll, session.Token), receive);
                    }
                    await receive;
                    reason = L("Uređaj je prekinuo vezu.");
                }
                finally
                {
                    await session.CancelAsync();
                    try { await reports; } catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or SocketException or FormatException or TimeoutException or OperationCanceledException or ObjectDisposedException)
            {
                reason = Explain(ex);
            }
            _stream = null;
            foreach (var p in _pending.Values) p.TrySetCanceled();
            _pending.Clear();
            StateChanged?.Invoke(false, reason);
            try { await Task.Delay(Pauses[Math.Min(failures++, Pauses.Length - 1)], cancel); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static async Task<string?> AssociateAsync(Stream stream, CancellationToken cancel)
    {
        await stream.WriteAsync(IsoStack.ConnectionRequest(), cancel);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        wait.CancelAfter(AnswerTime);
        if (await IsoStack.ReadTpktAsync(stream, wait.Token) is not { Length: > 1 } confirm) return L("Uređaj je zatvorio vezu pre odgovora.");
        if (confirm[1] != 0xD0) return L("Uređaj odbija transportnu vezu (COTP). Proveri TSAP.");
        foreach (var tpdu in IsoStack.Data(IsoStack.Connect(MmsPdu.Initiate()))) await stream.WriteAsync(tpdu, cancel);
        if (await IsoStack.ReadDataAsync(stream, wait.Token) is not { } accept) return L("Uređaj je zatvorio vezu pre odgovora.");
        var (initiate, refusal) = IsoStack.ReadAccept(accept);
        if (refusal is not null) return L($"Uređaj ne prihvata MMS vezu: {refusal}.");
        return initiate is { Length: > 0 } && initiate[0] == MmsPdu.InitiateResponse ? null : L("Uređaj odbija MMS inicijalizaciju.");
    }

    private async Task ReceiveAsync(Stream stream, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            if (await IsoStack.ReadDataAsync(stream, cancel) is not { } unit) return;
            var pdu = Ber.Read(IsoStack.Unwrap(unit));
            if (pdu.Tag is MmsPdu.ConfirmedResponse or MmsPdu.ConfirmedError && pdu.Child(0x02) is { } id && _pending.TryRemove((int)id.Integer(), out var waiting))
                waiting.TrySetResult(pdu);
            else if (pdu.Tag == MmsPdu.Reject) Problem?.Invoke(L("Uređaj odbija poruku (MMS reject)."));
            else if (pdu.Tag == MmsPdu.Unconfirmed && MmsReports.Read(pdu) is { } report) Take(report);
        }
    }

    private async Task<Ber.Node?> AskAsync(Func<int, byte[]> request, CancellationToken cancel)
    {
        if (_stream is not { } stream) return null;
        var invoke = Interlocked.Increment(ref _invoke) & 0x7FFFFFFF;
        var answer = new TaskCompletionSource<Ber.Node>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[invoke] = answer;
        await _send.WaitAsync(cancel);
        try { foreach (var tpdu in IsoStack.Data(IsoStack.Wrap(request(invoke)))) await stream.WriteAsync(tpdu, cancel); }
        finally { _send.Release(); }
        try { return await answer.Task.WaitAsync(AnswerTime, cancel); }
        catch (TimeoutException) { _pending.TryRemove(invoke, out _); return null; }
    }

    /// <summary>The values of a report to the points that its members give.</summary>
    private void Take(MmsReport report)
    {
        var known = _reports.TryGetValue(report.ReportId, out var r) ? r
            : _reports.Values.FirstOrDefault(x => report.DataSet is { } d && MmsReports.DataSet(d) is { } set && x.Control.Members.Count > 0 && set == DataSetOf(x.Control));
        if (known.Points is null) return;
        foreach (var (member, value) in report.Values)
        {
            if (member >= known.Points.Length) continue;
            foreach (var point in known.Points[member])
                if (value.Reading() is { } reading) Received?.Invoke(point, reading);
        }
    }

    private static (string, string)? DataSetOf(ReportControl c) => MmsReports.DataSet(c.DataSet);

    /// <summary>
    /// Finds the report control blocks of the logical devices that hold the points, takes those whose data set gives some of
    /// the points and is free, and enables them, with a general interrogation for the whole picture. Their points are then read
    /// only now and then. A device without them, or that refuses, is simply read as before.
    /// </summary>
    private async Task SetUpReportsAsync(CancellationToken cancel)
    {
        var wanted = points.Where(p => !p.Command && Iec61850Reference.Problem(p.Reference) is null)
            .GroupBy(p => Iec61850Reference.Value(p.Reference)).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var domain in wanted.Keys.Select(k => k.Domain).Distinct(StringComparer.Ordinal))
        {
            if (await NamesAsync(MmsNames.NamedVariable, domain, cancel) is not { } names) return;
            foreach (var rcb in MmsReports.Controls(names))
            {
                var read = await AskAsync(id => MmsPdu.ReadRequest(id, [(domain, rcb + "$DatSet"), (domain, rcb + "$RptID"), (domain, rcb + "$RptEna")]), cancel);
                if (read?.Child(MmsPdu.Read)?.Child(0xA1)?.Children().Select(MmsData.Parse).ToList() is not [{ Value: string dataSet }, var id, var enabled]) continue;
                // Enabled already: another client uses it.
                if (enabled.Value is true || MmsReports.DataSet(dataSet) is not { } set) continue;
                var attributes = await AskAsync(i => MmsReports.ListAttributesRequest(i, set.Domain, set.Item), cancel);
                if (attributes?.Child(MmsReports.GetVariableListAttributes) is not { } list) continue;
                var members = MmsReports.ReadListAttributes(list);
                var byMember = members.Select(m => wanted.Where(w => Gives(m, w.Key)).SelectMany(w => w.Value).Where(p => !_covered.ContainsKey(p)).ToList()).ToArray();
                if (byMember.All(l => l.Count == 0)) continue;
                var control = new ReportControl(domain, rcb, id.Value as string ?? "", dataSet, members);
                if (!control.Buffered && !await WriteAsync(domain, rcb + "$Resv", cancel)) continue;
                var reportId = control.ReportId.Length > 0 ? control.ReportId : $"{domain}/{rcb}";
                _reports[reportId] = (control, byMember);
                if (!await WriteAsync(domain, rcb + "$RptEna", cancel)) { _reports.TryRemove(reportId, out _); continue; }
                foreach (var p in byMember.SelectMany(l => l)) _covered[p] = true;
                await WriteAsync(domain, rcb + "$GI", cancel);
            }
        }
    }

    /// <summary>
    /// A member of a data set gives the value of a point when it is the same, a whole data object the point is part of (Pos for
    /// Pos.stVal is not, but Pos for Pos, or TotW for TotW.mag.f), or the state value of the point's data object.
    /// The value of a whole data object reads as its first attribute: stVal, general or mag.
    /// </summary>
    internal static bool Gives((string Domain, string Item) member, (string Domain, string Item) point) =>
        member.Domain == point.Domain && (member.Item == point.Item || point.Item.StartsWith(member.Item + "$", StringComparison.Ordinal)
            || member.Item == point.Item + "$stVal" || member.Item == point.Item + "$general");

    /// <summary>Writes true to an attribute of a control block.</summary>
    private async Task<bool> WriteAsync(string domain, string item, CancellationToken cancel) =>
        await AskAsync(id => MmsPdu.WriteRequest(id, domain, item, Ber.Tlv(MmsData.Boolean, [0xFF])), cancel) is { Tag: MmsPdu.ConfirmedResponse } answer
        && answer.Child(MmsPdu.Write)?.Children().FirstOrDefault() is { Tag: 0x81 };

    private async Task ReadAllAsync(bool all, CancellationToken cancel)
    {
        var values = points.Where(p => !p.Command && (all || !_covered.ContainsKey(p))).ToList();
        for (var at = 0; at < values.Count; at += MostPerRead)
        {
            var part = values.Skip(at).Take(MostPerRead).ToList();
            var answer = await AskAsync(id => MmsPdu.ReadRequest(id, part.Select(p => tase2 ? Tase2Reference.Name(p.Reference) : ((string?, string))Iec61850Reference.Value(p.Reference))), cancel)
                ?? throw new TimeoutException(L("Uređaj nije odgovorio na čitanje."));
            if (answer.Tag != MmsPdu.ConfirmedResponse) throw new IOException(L("Uređaj odbija čitanje."));
            var results = answer.Child(MmsPdu.Read)?.Child(0xA1)?.Children().ToList() ?? [];
            for (var i = 0; i < part.Count; i++)
            {
                if (i >= results.Count) { Problem?.Invoke(L($"Uređaj nije vratio vrednost za {part[i].Reference}.")); continue; }
                var data = MmsData.Parse(results[i]);
                if (data.Failed) { Problem?.Invoke(L($"{part[i].Reference}: {MmsPdu.AccessError((long)data.Value!)}.")); continue; }
                if ((tase2 ? Tase2Data.Reading(data, part[i].Measured) : data.Reading()) is { } reading) Received?.Invoke(part[i], reading);
                else Problem?.Invoke(L($"{part[i].Reference}: vrednost koju sistem ne koristi."));
            }
        }
    }

    public async Task<CommandReply> CommandAsync(CommandPoint point, bool close, CancellationToken cancel)
    {
        if (tase2) return new(CommandOutcome.Rejected, L("ICCP veza samo čita"));
        if (readOnly) return new(CommandOutcome.Rejected, L("probni rad, veza sa opremom samo čita"));
        if (_stream is null) return new(CommandOutcome.Rejected, L("nema veze sa uređajem"));
        if (points.FirstOrDefault(p => p.Command && p.Station == point.Station && p.Address == point.Address) is not { } target)
            return new(CommandOutcome.Rejected, L("za komandu nema IEC 61850 reference"));
        try
        {
            if (point.Select)
            {
                var (domain, item) = Iec61850Reference.Control(target.Reference, "SBO");
                var selected = await AskAsync(id => MmsPdu.ReadRequest(id, [(domain, item)]), cancel);
                if (selected?.Child(MmsPdu.Read)?.Child(0xA1)?.Children().FirstOrDefault() is not { } result) return new(CommandOutcome.Rejected, L("izbor aparata: uređaj nije odgovorio"));
                var data = MmsData.Parse(result);
                if (data.Failed || data.Value is not string { Length: > 0 }) return new(CommandOutcome.Rejected, data.Failed ? L($"izbor aparata nije uspeo: {MmsPdu.AccessError((long)data.Value!)}") : L("izbor aparata nije uspeo"));
            }
            var oper = Iec61850Reference.Control(target.Reference, "Oper");
            var number = unchecked(++_control);
            var answer = await AskAsync(id => MmsPdu.WriteRequest(id, oper.Domain, oper.Item, MmsPdu.Operate(close, number, DateTime.Now, Originator)), cancel);
            if (answer is null) return new(CommandOutcome.Unknown, L("uređaj nije odgovorio"));
            if (answer.Value.Tag != MmsPdu.ConfirmedResponse) return new(CommandOutcome.Rejected, L("uređaj odbija upis komande"));
            var outcome = answer.Value.Child(MmsPdu.Write)?.Children().FirstOrDefault();
            return outcome is { Tag: 0x81 } ? new(CommandOutcome.Accepted, L("uređaj je prihvatio komandu"))
                : new(CommandOutcome.Rejected, outcome is { Tag: 0x80 } failure ? MmsPdu.AccessError(failure.Integer()) : L("uređaj nije vratio ishod komande"));
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException && !cancel.IsCancellationRequested)
        {
            return new(CommandOutcome.Unknown, L("veza je prekinuta dok je komanda slata"));
        }
    }

    /// <summary>True while the association with the device stands.</summary>
    public bool Connected => _stream is not null;

    /// <summary>Files in a folder of the device, such as "COMTRADE/". Null when the device does not answer or refuses.</summary>
    public async Task<IReadOnlyList<MmsFile>?> DirectoryAsync(string? folder, CancellationToken cancel)
    {
        if (tase2) return null;
        var files = new List<MmsFile>();
        string? after = null;
        for (var page = 0; page < 100; page++)
        {
            var answer = await AskAsync(id => MmsFiles.DirectoryRequest(id, folder, after), cancel);
            if (answer is not { Tag: MmsPdu.ConfirmedResponse } || answer.Value.Child(MmsFiles.Directory) is not { } service) return null;
            var (part, more) = MmsFiles.ReadDirectory(service);
            files.AddRange(part);
            if (!more || part.Count == 0) break;
            after = part[^1].Name;
        }
        return files;
    }

    /// <summary>
    /// What the device offers: its logical devices and in each the data objects a distribution network can use. Null when
    /// the device does not answer or refuses to list its names.
    /// </summary>
    public async Task<IReadOnlyList<OfferedPoint>?> OfferAsync(CancellationToken cancel)
    {
        if (tase2) return null;
        if (await NamesAsync(MmsNames.Domain, null, cancel) is not { } domains) return null;
        var offered = new List<OfferedPoint>();
        foreach (var domain in domains)
            if (await NamesAsync(MmsNames.NamedVariable, domain, cancel) is { } variables) offered.AddRange(Iec61850Offer.Pick(domain, variables));
        return offered;
    }

    private async Task<List<string>?> NamesAsync(int objectClass, string? domain, CancellationToken cancel)
    {
        var names = new List<string>();
        string? after = null;
        for (var page = 0; page < 1000; page++)
        {
            var answer = await AskAsync(id => MmsNames.Request(id, objectClass, domain, after), cancel);
            if (answer is not { Tag: MmsPdu.ConfirmedResponse } || answer.Value.Child(MmsNames.Service) is not { } service) return null;
            var (part, more) = MmsNames.Read(service);
            names.AddRange(part);
            if (!more || part.Count == 0) break;
            after = part[^1];
        }
        return names;
    }

    /// <summary>The whole file, or null when the device refuses it, does not answer, or it is longer than allowed.</summary>
    public async Task<byte[]?> ReadFileAsync(string name, long most, CancellationToken cancel)
    {
        if (tase2) return null;
        var opened = await AskAsync(id => MmsFiles.OpenRequest(id, name), cancel);
        if (opened is not { Tag: MmsPdu.ConfirmedResponse } || opened.Value.Child(MmsFiles.Open) is not { } open) return null;
        var (frsm, size) = MmsFiles.ReadOpen(open);
        try
        {
            if (size > most) return null;
            using var data = new MemoryStream();
            while (true)
            {
                var answer = await AskAsync(id => MmsFiles.ReadRequest(id, frsm), cancel);
                if (answer is not { Tag: MmsPdu.ConfirmedResponse } || answer.Value.Child(MmsFiles.Read) is not { } read) return null;
                var (part, more) = MmsFiles.ReadData(read);
                data.Write(part);
                if (data.Length > most) return null;
                if (!more) return data.ToArray();
                if (part.Length == 0) return null;
            }
        }
        finally { await AskAsync(id => MmsFiles.CloseRequest(id, frsm), cancel); }
    }

    private static string Explain(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => L("Uređaj odbija vezu. Proveri adresu i port (obično 102)."),
        SocketException { SocketErrorCode: SocketError.HostNotFound } => L("Adresa ne postoji."),
        SocketException { SocketErrorCode: SocketError.TimedOut } => L("Uređaj se ne javlja."),
        TimeoutException or OperationCanceledException => L("Uređaj nije odgovorio na vreme."),
        FormatException => L("Uređaj šalje poruke koje sistem ne razume."),
        _ => ex.Message,
    };
}
