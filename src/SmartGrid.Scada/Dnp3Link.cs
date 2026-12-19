using System.Buffers.Binary;

namespace SmartGrid.Scada;

/// <summary>One fragment of the application layer, with the link addresses it came with.</summary>
public sealed record Dnp3Fragment(int Destination, int Source, byte[] Data);

/// <summary>
/// Data link and transport layers of DNP3 (IEEE 1815) over TCP: frames with their CRCs, splitting and joining of fragments, and
/// the link-status questions that an outstation may ask. Only unconfirmed user data is sent; over TCP the confirmation of every
/// frame adds nothing. The same code serves both ends of the connection.
/// </summary>
public sealed class Dnp3Link(Stream stream, bool master)
{
    private const byte Start1 = 0x05, Start2 = 0x64;
    private const int MostUserData = 250, MostSegment = 249, Block = 16;
    private const byte Dir = 0x80, Prm = 0x40;
    private const byte ResetLink = 0, TestLink = 2, ConfirmedData = 3, UnconfirmedData = 4, RequestStatus = 9;
    private const byte Ack = 0, LinkStatus = 11, NotSupported = 15;
    /// <summary>The largest fragment that is joined. Longer ones are a fault of the device.</summary>
    public const int MostFragment = 65_536;

    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Dictionary<int, (List<byte> Data, int Sequence)> _joining = [];
    private int _sequence;

    public static ushort Crc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA6BC) : (ushort)(crc >> 1);
        }
        return (ushort)~crc;
    }

    /// <summary>A whole frame: header, its CRC, and the user data in blocks of 16 bytes, each followed by its CRC.</summary>
    public static byte[] Frame(byte control, int destination, int source, ReadOnlySpan<byte> user)
    {
        if (user.Length > MostUserData) throw new ArgumentException("Too much user data for one frame.");
        var blocks = (user.Length + Block - 1) / Block;
        var frame = new byte[10 + user.Length + 2 * blocks];
        frame[0] = Start1;
        frame[1] = Start2;
        frame[2] = (byte)(5 + user.Length);
        frame[3] = control;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), (ushort)destination);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), (ushort)source);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8), Crc(frame.AsSpan(0, 8)));
        var at = 10;
        for (var b = 0; b < blocks; b++)
        {
            var part = user.Slice(b * Block, Math.Min(Block, user.Length - b * Block));
            part.CopyTo(frame.AsSpan(at));
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(at + part.Length), Crc(part));
            at += part.Length + 2;
        }
        return frame;
    }

    /// <summary>Sends a fragment, in as many transport segments as it needs.</summary>
    public async Task SendAsync(int destination, int source, byte[] fragment, CancellationToken cancel)
    {
        await _send.WaitAsync(cancel);
        try
        {
            var control = (byte)((master ? Dir : 0) | Prm | UnconfirmedData);
            for (var at = 0; at == 0 || at < fragment.Length; at += MostSegment)
            {
                var length = Math.Min(MostSegment, fragment.Length - at);
                var user = new byte[1 + length];
                user[0] = (byte)((at == 0 ? 0x40 : 0) | (at + length >= fragment.Length ? 0x80 : 0) | (_sequence++ & 0x3F));
                fragment.AsSpan(at, length).CopyTo(user.AsSpan(1));
                await stream.WriteAsync(Frame(control, destination, source, user), cancel);
            }
            await stream.FlushAsync(cancel);
        }
        finally { _send.Release(); }
    }

    /// <summary>Reads frames until a whole fragment has arrived. Link questions are answered on the way.</summary>
    /// <exception cref="ProtocolException">The device sends something that is not DNP3.</exception>
    public async Task<Dnp3Fragment> ReceiveAsync(CancellationToken cancel)
    {
        var header = new byte[10];
        while (true)
        {
            await stream.ReadExactlyAsync(header, cancel);
            if (header[0] != Start1 || header[1] != Start2) throw new ProtocolException(L("Uređaj ne govori DNP3: pogrešan početak okvira. Proveri port i protokol veze."));
            if (BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8)) != Crc(header.AsSpan(0, 8))) throw new ProtocolException(L("Uređaj šalje okvir sa pogrešnom kontrolnom sumom."));
            var length = header[2] - 5;
            if (length < 0) throw new ProtocolException(L("Uređaj šalje okvir pogrešne dužine."));
            var (control, destination, source) = (header[3], BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)), BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6)));
            var user = new byte[length];
            for (var at = 0; at < length; at += Block)
            {
                var part = Math.Min(Block, length - at);
                var raw = new byte[part + 2];
                await stream.ReadExactlyAsync(raw, cancel);
                if (BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(part)) != Crc(raw.AsSpan(0, part))) throw new ProtocolException(L("Uređaj šalje podatke sa pogrešnom kontrolnom sumom."));
                raw.AsSpan(0, part).CopyTo(user.AsSpan(at));
            }
            var function = control & 0x0F;
            if ((control & Prm) == 0) continue; // answers to questions this end never asks
            switch (function)
            {
                case RequestStatus:
                    await AnswerAsync(LinkStatus, source, destination, cancel);
                    continue;
                case ResetLink or TestLink:
                    await AnswerAsync(Ack, source, destination, cancel);
                    continue;
                case ConfirmedData:
                    await AnswerAsync(Ack, source, destination, cancel);
                    break;
                case UnconfirmedData:
                    break;
                default:
                    await AnswerAsync(NotSupported, source, destination, cancel);
                    continue;
            }
            if (user.Length == 0) continue;
            if (Join(source, user) is { } fragment) return new(destination, source, fragment);
        }
    }

    private byte[]? Join(int source, byte[] user)
    {
        var (fin, fir, sequence) = ((user[0] & 0x80) != 0, (user[0] & 0x40) != 0, user[0] & 0x3F);
        if (fir) _joining[source] = ([], sequence);
        else if (!_joining.TryGetValue(source, out var open) || open.Sequence != (sequence + 63) % 64)
        {
            _joining.Remove(source); // a lost segment: the fragment is thrown away, the device repeats or the next poll asks again
            return null;
        }
        var (data, _) = _joining[source];
        data.AddRange(user.AsSpan(1).ToArray());
        if (data.Count > MostFragment) throw new ProtocolException(L("Uređaj šalje predugačku poruku."));
        _joining[source] = (data, sequence);
        if (!fin) return null;
        _joining.Remove(source);
        return [.. data];
    }

    private async Task AnswerAsync(byte function, int destination, int source, CancellationToken cancel)
    {
        await _send.WaitAsync(cancel);
        try { await stream.WriteAsync(Frame((byte)((master ? Dir : 0) | function), destination, source, []), cancel); }
        finally { _send.Release(); }
    }
}
