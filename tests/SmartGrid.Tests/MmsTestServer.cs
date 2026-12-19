using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>
/// A very small IEC 61850 server for the tests: it accepts the association and answers MMS read and write requests from
/// a table of values, as a device keeps its data objects.
/// </summary>
public sealed class MmsTestServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;

    /// <summary>Encoded data by domain and item.</summary>
    public ConcurrentDictionary<(string Domain, string Item), byte[]> Values { get; } = new();
    public ConcurrentQueue<(string Domain, string Item, byte[] Data)> Writes { get; } = new();
    public ConcurrentQueue<(string Domain, string Item)> Reads { get; } = new();
    /// <summary>Answers a write: null is success, a number is the access error.</summary>
    public Func<string, string, Ber.Node, int?>? Written { get; set; }
    public bool RefuseAssociation { get; set; }
    /// <summary>Answers any other service, such as the file services; null leaves the request without an answer.</summary>
    public Func<Ber.Node, byte[]?>? Other { get; set; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private Stream? _client;
    /// <summary>Every associated client, with the lock that keeps its messages whole.</summary>
    private readonly ConcurrentDictionary<Stream, SemaphoreSlim> _clients = new();

    public int Clients => _clients.Count;

    /// <summary>Sends an unconfirmed message, such as a report, to the client connected last.</summary>
    public Task PushAsync(byte[] pdu) => _client is { } stream ? SendAsync(stream, pdu) : throw new InvalidOperationException("No client is connected.");

    /// <summary>Sends a message of its own to every client, as many devices would at once.</summary>
    public Task PushAllAsync(Func<byte[]> pdu) => Task.WhenAll(_clients.Keys.Select(stream => SendAsync(stream, pdu())));

    private async Task SendAsync(Stream stream, byte[] pdu)
    {
        if (!_clients.TryGetValue(stream, out var gate)) return;
        await gate.WaitAsync();
        try { foreach (var t in IsoStack.Data(IsoStack.Wrap(pdu))) await stream.WriteAsync(t); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        finally { gate.Release(); }
    }

    public MmsTestServer()
    {
        _listener.Start();
        _accept = Task.Run(AcceptAsync);
    }

    public void SetPosition(string domain, string ln, bool closed) =>
        Values[(domain, $"{ln}$ST$Pos")] = Ber.Tlv(MmsData.Structure,
            Ber.Tlv(MmsData.BitString, [0x06, (byte)(closed ? 0x80 : 0x40)]),
            Ber.Tlv(MmsData.BitString, [0x03, 0x00, 0x00]),
            Ber.Tlv(MmsData.UtcTime, MmsData.Utc(DateTime.Now)));

    public void SetFloat(string domain, string item, float value)
    {
        var bytes = new byte[5];
        bytes[0] = 8;
        System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(1), value);
        Values[(domain, item)] = Ber.Tlv(MmsData.Float, bytes);
    }

    public void SetBoolean(string domain, string item, bool value) => Values[(domain, item)] = Ber.Tlv(MmsData.Boolean, [(byte)(value ? 1 : 0)]);

    private async Task AcceptAsync()
    {
        var clients = new List<Task>();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                clients.Add(Task.Run(() => ServeAsync(client)));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        await Task.WhenAll(clients);
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var cancel = _stop.Token;
        try
        {
            if (await IsoStack.ReadTpktAsync(stream, cancel) is not { } request || request[1] != 0xE0) return;
            await stream.WriteAsync(IsoStack.ConnectionConfirm(request), cancel);
            if (await IsoStack.ReadDataAsync(stream, cancel) is not { } connect) return;
            var initiate = IsoStack.ReadConnect(connect);
            if (initiate[0] != MmsPdu.InitiateRequest) return;
            foreach (var t in IsoStack.Data(IsoStack.Accept(MmsPdu.InitiateAnswer(), !RefuseAssociation))) await stream.WriteAsync(t, cancel);
            if (RefuseAssociation) return;
            _client = stream;
            var gate = _clients[stream] = new SemaphoreSlim(1, 1);
            while (await IsoStack.ReadDataAsync(stream, cancel) is { } unit)
            {
                var pdu = Ber.Read(IsoStack.Unwrap(unit));
                if (pdu.Tag != MmsPdu.ConfirmedRequest) continue;
                var invoke = pdu.Child(0x02)!.Value.Integer();
                byte[] service;
                if (pdu.Child(MmsPdu.Read) is { } read)
                {
                    var names = Names(read.Child(0xA1)!.Value.Child(0xA0)!.Value);
                    service = Ber.Tlv(MmsPdu.Read, Ber.Tlv(0xA1, [.. names.SelectMany(n =>
                    {
                        Reads.Enqueue(n);
                        if (n.Item.EndsWith("$SBO", StringComparison.Ordinal)) return Ber.Text(MmsData.Visible, $"{n.Domain}/{n.Item.Replace('$', '.')}");
                        return Values.TryGetValue(n, out var data) ? data : Ber.Integer(0x80, 10);
                    })]));
                }
                else if (pdu.Child(MmsPdu.Write) is { } write)
                {
                    var children = write.Children().ToList();
                    var name = Names(children[0]).Single();
                    var data = children[1].Children().First();
                    Writes.Enqueue((name.Domain, name.Item, data.Content.ToArray()));
                    var error = Written?.Invoke(name.Domain, name.Item, data);
                    service = Ber.Tlv(MmsPdu.Write, error is { } code ? Ber.Integer(0x80, code) : Ber.Tlv(0x81));
                }
                else if (Other?.Invoke(pdu) is { } other) service = other;
                else continue;
                await gate.WaitAsync(cancel);
                try { foreach (var t in IsoStack.Data(IsoStack.Wrap(Ber.Tlv(MmsPdu.ConfirmedResponse, Ber.Integer(0x02, invoke), service)))) await stream.WriteAsync(t, cancel); }
                finally { gate.Release(); }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        finally { _clients.TryRemove(stream, out var _gone); }
    }

    private static List<(string Domain, string Item)> Names(Ber.Node list) =>
    [
        .. list.Children().Select(variable =>
        {
            var name = variable.Child(0xA0)!.Value;
            // A VMD-specific name, as ICCP uses for the values that every partner sees, has no domain.
            if (name.Child(0x80) is { } vmd) return ("", vmd.Text());
            var domainSpecific = name.Child(0xA1)!.Value.Children().ToList();
            return (domainSpecific[0].Text(), domainSpecific[1].Text());
        }),
    ];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accept;
    }
}
