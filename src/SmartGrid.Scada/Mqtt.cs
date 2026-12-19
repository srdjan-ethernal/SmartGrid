using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace SmartGrid.Scada;

public sealed record MqttMessage(string Topic, byte[] Payload)
{
    public string Text => Encoding.UTF8.GetString(Payload);
}

/// <summary>Packets of MQTT 3.1.1 that a subscriber needs, and that a small broker for the tests needs.</summary>
public static class MqttPacket
{
    public const byte Connect = 0x10, ConnAck = 0x20, Publish = 0x30, PubAck = 0x40, PubRec = 0x50, PubRel = 0x62, PubComp = 0x70,
        Subscribe = 0x82, SubAck = 0x90, PingReq = 0xC0, PingResp = 0xD0, Disconnect = 0xE0;

    public static byte[] Frame(byte type, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var result = new List<byte> { type };
        var length = body.Length;
        do
        {
            var digit = (byte)(length % 128);
            length /= 128;
            result.Add(length > 0 ? (byte)(digit | 0x80) : digit);
        } while (length > 0);
        result.AddRange(body);
        return [.. result];
    }

    public static byte[] Text(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return [(byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
    }

    public static byte[] Id(int id) => [(byte)(id >> 8), (byte)id];

    public static byte[] ConnectPacket(string clientId, string? user, string? password, TimeSpan keepAlive)
    {
        var flags = (byte)(0x02 | (user is null ? 0 : 0x80) | (password is null ? 0 : 0x40));
        var seconds = (int)keepAlive.TotalSeconds;
        return Frame(Connect, Text("MQTT"), [4, flags, (byte)(seconds >> 8), (byte)seconds], Text(clientId),
            user is null ? [] : Text(user), password is null ? [] : Text(password));
    }

    public static byte[] SubscribePacket(int id, IEnumerable<string> topics) => Frame(Subscribe, [.. Id(id), .. topics.SelectMany(t => Text(t).Append((byte)1))]);

    public static byte[] PublishPacket(string topic, byte[] payload, int qos = 0, int id = 0, bool retain = false) =>
        Frame((byte)(Publish | qos << 1 | (retain ? 1 : 0)), Text(topic), qos > 0 ? Id(id) : [], payload);

    /// <returns>Type and flags, and the rest; null when the other side has closed the connection.</returns>
    public static async Task<(byte Header, byte[] Body)?> ReadAsync(Stream stream, CancellationToken cancel)
    {
        var one = new byte[1];
        if (await stream.ReadAsync(one, cancel) == 0) return null;
        var header = one[0];
        int length = 0, shift = 0;
        while (true)
        {
            if (await stream.ReadAsync(one, cancel) == 0) return null;
            length |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0) break;
            if ((shift += 7) > 21) throw new FormatException(L("MQTT: dužina poruke nije ispravna."));
        }
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancel);
        return (header, body);
    }

    /// <summary>The topic, packet identifier (0 with QoS 0) and payload of a PUBLISH.</summary>
    public static (string Topic, int Id, byte[] Payload) ReadPublish(byte header, byte[] body)
    {
        var length = BinaryPrimitives.ReadUInt16BigEndian(body);
        var topic = Encoding.UTF8.GetString(body, 2, length);
        var at = 2 + length;
        var id = 0;
        if ((header >> 1 & 3) > 0) { id = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(at)); at += 2; }
        return (topic, id, body[at..]);
    }

    public static string? Refusal(byte code) => code switch
    {
        0 => null,
        1 => L("broker ne podržava MQTT 3.1.1"),
        2 => L("broker odbija ime klijenta"),
        3 => L("broker trenutno ne radi"),
        4 => L("pogrešno korisničko ime ili lozinka"),
        5 => L("klijent nema dozvolu"),
        _ => L($"broker odbija vezu (kod {code})"),
    };
}

/// <summary>
/// Subscriber of MQTT 3.1.1: keeps one connection to the broker, subscribes to the topics with QoS 1, answers QoS 1 and 2,
/// and sends a ping when nothing else goes. Reconnects after a pause, longer after each failure.
/// </summary>
/// <param name="tls">Over TLS, with the certificate checked by the system.</param>
public sealed class MqttSubscriber(string host, int port, string clientId, IReadOnlyList<string> topics, string? user = null, string? password = null, bool tls = false)
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];
    public static TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(30);
    public static TimeSpan AnswerTime { get; set; } = TimeSpan.FromSeconds(10);

    public event Action<MqttMessage>? Received;
    public event Action<bool, string?>? StateChanged;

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
                Stream stream = client.GetStream();
                if (tls)
                {
                    var secure = new SslStream(stream);
                    await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cancel);
                    stream = secure;
                }
                await using var _ = stream;
                reason = await SessionAsync(stream, () => failures = 0, cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or SocketException or FormatException or TimeoutException or OperationCanceledException
                or System.Security.Authentication.AuthenticationException or ObjectDisposedException or ArgumentOutOfRangeException)
            {
                reason = ex switch
                {
                    SocketException { SocketErrorCode: SocketError.ConnectionRefused } => L("Broker odbija vezu. Proveri adresu i port (obično 1883, sa TLS-om 8883)."),
                    SocketException { SocketErrorCode: SocketError.HostNotFound } => L("Adresa brokera ne postoji."),
                    System.Security.Authentication.AuthenticationException => L("TLS: sertifikat brokera nije prihvaćen."),
                    TimeoutException or OperationCanceledException => L("Broker nije odgovorio na vreme."),
                    _ => ex.Message,
                };
            }
            StateChanged?.Invoke(false, reason);
            try { await Task.Delay(Pauses[Math.Min(failures++, Pauses.Length - 1)], cancel); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<string> SessionAsync(Stream stream, Action connected, CancellationToken cancel)
    {
        var send = new SemaphoreSlim(1, 1);
        async Task Send(byte[] packet)
        {
            await send.WaitAsync(cancel);
            try { await stream.WriteAsync(packet, cancel); }
            finally { send.Release(); }
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        wait.CancelAfter(AnswerTime);
        await Send(MqttPacket.ConnectPacket(clientId, user, password, KeepAlive));
        if (await MqttPacket.ReadAsync(stream, wait.Token) is not { } ack) return L("Broker je zatvorio vezu pre odgovora.");
        if ((ack.Header & 0xF0) != MqttPacket.ConnAck || ack.Body.Length < 2) return L("Broker ne odgovara kao MQTT broker.");
        if (MqttPacket.Refusal(ack.Body[1]) is { } refused) return L($"MQTT: {refused}.");
        await Send(MqttPacket.SubscribePacket(1, topics));
        connected();
        StateChanged?.Invoke(true, null);

        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var last = DateTime.UtcNow;
        var ping = Task.Run(async () =>
        {
            while (!session.IsCancellationRequested)
            {
                await Task.Delay(KeepAlive / 2, session.Token);
                await Send(MqttPacket.Frame(MqttPacket.PingReq));
            }
        }, session.Token);
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var read = MqttPacket.ReadAsync(stream, session.Token);
                // The broker answers every ping, so silence for one and a half keep-alive means the connection is gone.
                if (await Task.WhenAny(read, Task.Delay(KeepAlive * 1.5, session.Token)) != read) return L("Broker se ne javlja.");
                if (await read is not { } packet) return L("Broker je prekinuo vezu.");
                last = DateTime.UtcNow;
                switch (packet.Header & 0xF0)
                {
                    case MqttPacket.Publish:
                    {
                        var (topic, id, payload) = MqttPacket.ReadPublish(packet.Header, packet.Body);
                        var qos = packet.Header >> 1 & 3;
                        if (qos == 1) await Send(MqttPacket.Frame(MqttPacket.PubAck, MqttPacket.Id(id)));
                        else if (qos == 2) await Send(MqttPacket.Frame(MqttPacket.PubRec, MqttPacket.Id(id)));
                        Received?.Invoke(new(topic, payload));
                        break;
                    }
                    case MqttPacket.PubRel & 0xF0:
                        await Send(MqttPacket.Frame(MqttPacket.PubComp, packet.Body[..2]));
                        break;
                    case MqttPacket.SubAck when packet.Body.Skip(2).Any(code => code == 0x80):
                        return L("Broker odbija pretplatu na teme. Proveri dozvole naloga.");
                }
            }
            return L("Veza je zatvorena.");
        }
        finally
        {
            await session.CancelAsync();
            try { await ping; } catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }
}
