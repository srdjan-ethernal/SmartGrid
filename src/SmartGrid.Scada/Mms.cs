using System.Buffers.Binary;
using System.Text;

namespace SmartGrid.Scada;

/// <summary>Basic encoding rules of ASN.1, as far as MMS needs them: tags of one byte or, for tag numbers from 31 to 127, two; definite lengths.</summary>
public static class Ber
{
    public static byte[] Tlv(byte tag, params byte[][] content) => Tlv((int)tag, content);

    /// <param name="tag">One byte, or two written as 0xBF48: the first with the low five bits set, then the tag number.</param>
    public static byte[] Tlv(int tag, params byte[][] content)
    {
        var length = content.Sum(c => c.Length);
        var head = Length(length);
        byte[] tagBytes = tag > 0xFF ? [(byte)(tag >> 8), (byte)tag] : [(byte)tag];
        var result = new byte[tagBytes.Length + head.Length + length];
        tagBytes.CopyTo(result, 0);
        head.CopyTo(result, tagBytes.Length);
        var at = tagBytes.Length + head.Length;
        foreach (var c in content) { c.CopyTo(result, at); at += c.Length; }
        return result;
    }

    /// <summary>The tag of context class with a number above 30, as MMS file services use.</summary>
    public static int Context(int number, bool constructed) => (constructed ? 0xBF00 : 0x9F00) | number;

    public static byte[] Length(int length) => length switch
    {
        < 0x80 => [(byte)length],
        < 0x100 => [0x81, (byte)length],
        < 0x10000 => [0x82, (byte)(length >> 8), (byte)length],
        _ => [0x83, (byte)(length >> 16), (byte)(length >> 8), (byte)length],
    };

    /// <summary>The shortest two's complement form, as BER wants it.</summary>
    public static byte[] Integer(byte tag, long value) => Integer((int)tag, value);

    public static byte[] Integer(int tag, long value)
    {
        var bytes = new List<byte>();
        do { bytes.Insert(0, (byte)value); value >>= 8; }
        while (!(value == 0 && (bytes[0] & 0x80) == 0 || value == -1 && (bytes[0] & 0x80) != 0));
        return Tlv(tag, [.. bytes]);
    }

    /// <summary>Unsigned: a leading zero when the top bit is set.</summary>
    public static byte[] Unsigned(byte tag, ulong value)
    {
        var bytes = new List<byte>();
        do { bytes.Insert(0, (byte)value); value >>= 8; } while (value != 0);
        if ((bytes[0] & 0x80) != 0) bytes.Insert(0, 0);
        return Tlv(tag, [.. bytes]);
    }

    public static byte[] Text(byte tag, string text) => Tlv(tag, Encoding.ASCII.GetBytes(text));

    /// <summary>One element read from a buffer.</summary>
    public readonly record struct Node(int Tag, byte[] Buffer, int Start, int Length)
    {
        public ReadOnlySpan<byte> Content => Buffer.AsSpan(Start, Length);
        public bool Constructed => ((Tag > 0xFF ? Tag >> 8 : Tag) & 0x20) != 0;

        public IEnumerable<Node> Children()
        {
            var at = Start;
            while (at < Start + Length)
            {
                var child = Read(Buffer, at, Start + Length);
                yield return child;
                at = child.Start + child.Length;
            }
        }

        public Node? Child(int tag) => Children().Cast<Node?>().FirstOrDefault(c => c!.Value.Tag == tag);

        public long Integer()
        {
            if (Length is 0 or > 8) throw new FormatException("integer");
            long value = (sbyte)Buffer[Start];
            for (var i = 1; i < Length; i++) value = value << 8 | Buffer[Start + i];
            return value;
        }

        public string Text() => Encoding.ASCII.GetString(Content);
    }

    public static Node Read(byte[] buffer, int at, int end)
    {
        if (at + 2 > end) throw new FormatException(L("BER: kratka poruka"));
        int tag = buffer[at];
        if ((tag & 0x1F) == 0x1F)
        {
            if (at + 3 > end || buffer[at + 1] >= 0x80) throw new FormatException(L("BER: oznaka duža od dva bajta"));
            tag = tag << 8 | buffer[++at];
        }
        int length = buffer[at + 1], start = at + 2;
        if (length == 0x80) throw new FormatException(L("BER: neodređena dužina"));
        if (length > 0x80)
        {
            var count = length & 0x7F;
            if (count > 3 || start + count > end) throw new FormatException(L("BER: dužina"));
            length = 0;
            for (var i = 0; i < count; i++) length = length << 8 | buffer[start + i];
            start += count;
        }
        if (start + length > end) throw new FormatException(L("BER: sadržaj prelazi kraj poruke"));
        return new(tag, buffer, start, length);
    }

    public static Node Read(byte[] buffer) => Read(buffer, 0, buffer.Length);
}

/// <summary>
/// The layers under MMS: TPKT (RFC 1006) and COTP class 0 (ISO 8073) on TCP, then the session (ISO 8327) and presentation
/// (ISO 8823) kernels and the association control (ISO 8650), with the selectors IEC 61850 devices use by default.
/// </summary>
public static class IsoStack
{
    public static readonly byte[] TsapLocal = [0x00, 0x01], TsapRemote = [0x00, 0x01];
    public static readonly byte[] SessionSelector = [0x00, 0x01];
    public static readonly byte[] PresentationSelector = [0x00, 0x00, 0x00, 0x01];
    public const int AcseContext = 1, MmsContext = 3;
    public const int TpduSize = 1024;

    private static readonly byte[] AcseSyntax = [0x52, 0x01, 0x00, 0x01];      // 2.2.1.0.1
    private static readonly byte[] BerSyntax = [0x51, 0x01];                    // 2.1.1
    private static readonly byte[] MmsSyntax = [0x28, 0xCA, 0x22, 0x02, 0x01];  // 1.0.9506.2.1
    private static readonly byte[] MmsContextName = [0x28, 0xCA, 0x22, 0x02, 0x03]; // 1.0.9506.2.3

    // ---- TPKT and COTP -----------------------------------------------------------------------

    public static byte[] Tpkt(byte[] payload)
    {
        var result = new byte[4 + payload.Length];
        result[0] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)result.Length);
        payload.CopyTo(result, 4);
        return result;
    }

    public static byte[] ConnectionRequest() =>
        Tpkt([0x11, 0xE0, 0x00, 0x00, 0x00, 0x01, 0x00, 0xC0, 0x01, 0x0A, 0xC2, 0x02, TsapRemote[0], TsapRemote[1], 0xC1, 0x02, TsapLocal[0], TsapLocal[1]]);

    public static byte[] ConnectionConfirm(byte[] request) =>
        Tpkt([0x11, 0xD0, request.Length > 9 ? request[8] : (byte)0, request.Length > 9 ? request[9] : (byte)1, 0x00, 0x02, 0x00, 0xC0, 0x01, 0x0A,
            0xC2, 0x02, TsapRemote[0], TsapRemote[1], 0xC1, 0x02, TsapLocal[0], TsapLocal[1]]);

    /// <summary>Data in as many TPDUs as the size allows; the last one says it ends there.</summary>
    public static IEnumerable<byte[]> Data(byte[] payload)
    {
        var room = TpduSize - 3;
        for (var at = 0; ; at += room)
        {
            var last = at + room >= payload.Length;
            yield return Tpkt([0x02, 0xF0, (byte)(last ? 0x80 : 0x00), .. payload.AsSpan(at, Math.Min(room, payload.Length - at))]);
            if (last) yield break;
        }
    }

    /// <summary>Reads one TPKT. Null when the other side has closed the connection.</summary>
    public static async Task<byte[]?> ReadTpktAsync(Stream stream, CancellationToken cancel)
    {
        var head = new byte[4];
        if (!await FillAsync(stream, head, cancel)) return null;
        if (head[0] != 3) throw new IOException(L("TPKT: pogrešna verzija"));
        var length = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(2));
        if (length < 7) throw new IOException(L("TPKT: prekratko"));
        var body = new byte[length - 4];
        return await FillAsync(stream, body, cancel) ? body : null;
    }

    /// <summary>Reads COTP data TPDUs until the one that ends the unit, and returns what they carry.</summary>
    public static async Task<byte[]?> ReadDataAsync(Stream stream, CancellationToken cancel)
    {
        var unit = new List<byte>();
        while (true)
        {
            if (await ReadTpktAsync(stream, cancel) is not { } tpdu) return null;
            if (tpdu.Length < 3 || tpdu[1] != 0xF0) throw new IOException(L($"COTP: očekivani su podaci, a stigla je poruka 0x{(tpdu.Length > 1 ? tpdu[1] : 0):X2}"));
            unit.AddRange(tpdu.AsSpan(1 + tpdu[0]));
            if ((tpdu[2] & 0x80) != 0) return [.. unit];
        }
    }

    private static async Task<bool> FillAsync(Stream stream, byte[] buffer, CancellationToken cancel)
    {
        var at = 0;
        while (at < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(at), cancel);
            if (read == 0) return false;
            at += read;
        }
        return true;
    }

    // ---- session, presentation and ACSE --------------------------------------------------------

    /// <summary>Session CONNECT carrying the presentation CP-type with the ACSE AARQ that carries the MMS initiate request.</summary>
    public static byte[] Connect(byte[] initiate)
    {
        var aarq = Ber.Tlv(0x60,
            Ber.Tlv(0xA1, Ber.Tlv(0x06, MmsContextName)),
            Ber.Tlv(0xBE, Ber.Tlv(0x28, Ber.Integer(0x02, MmsContext), Ber.Tlv(0xA0, initiate))));
        var cp = Ber.Tlv(0x31,
            Ber.Tlv(0xA0, Ber.Tlv(0x80, [0x01])),
            Ber.Tlv(0xA2,
                Ber.Tlv(0x81, PresentationSelector),
                Ber.Tlv(0x82, PresentationSelector),
                Ber.Tlv(0xA4,
                    Ber.Tlv(0x30, Ber.Integer(0x02, AcseContext), Ber.Tlv(0x06, AcseSyntax), Ber.Tlv(0x30, Ber.Tlv(0x06, BerSyntax))),
                    Ber.Tlv(0x30, Ber.Integer(0x02, MmsContext), Ber.Tlv(0x06, MmsSyntax), Ber.Tlv(0x30, Ber.Tlv(0x06, BerSyntax)))),
                Ber.Tlv(0x61, Ber.Tlv(0x30, Ber.Integer(0x02, AcseContext), Ber.Tlv(0xA0, aarq)))));
        byte[] parameters =
        [
            0x05, 0x06, 0x13, 0x01, 0x00, 0x16, 0x01, 0x02, // connect/accept item: protocol options, version 2
            0x14, 0x02, 0x00, 0x02,                         // session requirements: duplex
            0x33, 0x02, .. SessionSelector,                 // calling session selector
            0x34, 0x02, .. SessionSelector,                 // called session selector
            .. SessionParameter(0xC1, cp),                  // user data
        ];
        return [0x0D, .. SessionLength(parameters.Length), .. parameters];
    }

    /// <summary>Session ACCEPT for a test server: the presentation CPA with the AARE and the MMS initiate response.</summary>
    public static byte[] Accept(byte[] initiateResponse, bool accepted = true)
    {
        var aare = Ber.Tlv(0x61,
            Ber.Tlv(0xA1, Ber.Tlv(0x06, MmsContextName)),
            Ber.Tlv(0xA2, Ber.Integer(0x02, accepted ? 0 : 1)),
            Ber.Tlv(0xBE, Ber.Tlv(0x28, Ber.Integer(0x02, MmsContext), Ber.Tlv(0xA0, initiateResponse))));
        var cpa = Ber.Tlv(0x31,
            Ber.Tlv(0xA0, Ber.Tlv(0x80, [0x01])),
            Ber.Tlv(0xA2,
                Ber.Tlv(0x83, PresentationSelector),
                Ber.Tlv(0xA5, Ber.Tlv(0x30, Ber.Tlv(0x80, [0x00]), Ber.Tlv(0x81, BerSyntax)), Ber.Tlv(0x30, Ber.Tlv(0x80, [0x00]), Ber.Tlv(0x81, BerSyntax))),
                Ber.Tlv(0x61, Ber.Tlv(0x30, Ber.Integer(0x02, AcseContext), Ber.Tlv(0xA0, aare)))));
        byte[] parameters = [0x05, 0x06, 0x13, 0x01, 0x00, 0x16, 0x01, 0x02, 0x14, 0x02, 0x00, 0x02, .. SessionParameter(0xC1, cpa)];
        return [0x0E, .. SessionLength(parameters.Length), .. parameters];
    }

    /// <summary>Session give-tokens and data transfer around the presentation data of the MMS context.</summary>
    public static byte[] Wrap(byte[] mms) =>
        [0x01, 0x00, 0x01, 0x00, .. Ber.Tlv(0x61, Ber.Tlv(0x30, Ber.Integer(0x02, MmsContext), Ber.Tlv(0xA0, mms)))];

    /// <summary>The MMS PDU from a session data transfer.</summary>
    public static byte[] Unwrap(byte[] spdu)
    {
        var at = 0;
        // Give tokens, then data transfer: each a type, a length and that many bytes of parameters.
        for (var i = 0; i < 2 && at < spdu.Length && spdu[at] == 0x01; i++)
        {
            var (length, size) = ReadSessionLength(spdu, at + 1);
            at += 1 + size + length;
        }
        if (at >= spdu.Length) throw new IOException(L("Sesija: poruka bez podataka"));
        var user = Ber.Read(spdu, at, spdu.Length);
        if (user.Tag != 0x61) throw new IOException(L($"Prezentacija: očekivani su podaci, a stiglo je 0x{user.Tag:X2}"));
        var pdv = user.Child(0x30) ?? throw new IOException(L("Prezentacija: nema liste podataka"));
        var data = pdv.Child(0xA0) ?? throw new IOException(L("Prezentacija: nema podataka"));
        return data.Content.ToArray();
    }

    /// <summary>The MMS initiate response from a session ACCEPT, or why the association was refused.</summary>
    public static (byte[]? Initiate, string? Refusal) ReadAccept(byte[] spdu)
    {
        if (spdu.Length == 0) return (null, L("prazan odgovor"));
        if (spdu[0] != 0x0E)
            return (null, spdu[0] switch { 0x0C => L("uređaj odbija sesiju"), 0x19 or 0x1A => L("uređaj je prekinuo sesiju"), _ => L($"neočekivan odgovor sesije 0x{spdu[0]:X2}") });
        var (total, size) = ReadSessionLength(spdu, 1);
        var at = 1 + size;
        var end = Math.Min(spdu.Length, at + total);
        byte[]? user = null;
        while (at < end)
        {
            var code = spdu[at];
            var (length, lsize) = ReadSessionLength(spdu, at + 1);
            var start = at + 1 + lsize;
            if (code is 0xC1 or 0xC2) user = spdu[start..(start + length)];
            at = start + length;
        }
        if (user is null) return (null, L("sesija je prihvaćena bez korisničkih podataka"));
        var cpa = Ber.Read(user);
        var normal = cpa.Child(0xA2) ?? throw new IOException(L("Prezentacija: nema parametara"));
        var data = normal.Child(0x61) ?? throw new IOException(L("Prezentacija: nema podataka"));
        var aare = (data.Child(0x30) ?? throw new IOException(L("Prezentacija: nema liste podataka"))).Child(0xA0) is { } a
            ? Ber.Read(a.Content.ToArray()) : throw new IOException(L("Prezentacija: nema ACSE odgovora"));
        if (aare.Child(0xA2) is { } result && result.Child(0x02) is { } code2 && code2.Integer() != 0) return (null, L("uređaj odbija asocijaciju (ACSE)"));
        var info = aare.Child(0xBE)?.Child(0x28)?.Child(0xA0) ?? throw new IOException(L("ACSE: nema MMS odgovora"));
        return (info.Content.ToArray(), null);
    }

    /// <summary>For a test server: the MMS initiate request from a session CONNECT.</summary>
    public static byte[] ReadConnect(byte[] spdu)
    {
        if (spdu.Length == 0 || spdu[0] != 0x0D) throw new IOException(L("Sesija: očekivan je CONNECT"));
        var (total, size) = ReadSessionLength(spdu, 1);
        var at = 1 + size;
        var end = Math.Min(spdu.Length, at + total);
        while (at < end)
        {
            var code = spdu[at];
            var (length, lsize) = ReadSessionLength(spdu, at + 1);
            var start = at + 1 + lsize;
            if (code is 0xC1)
            {
                var cp = Ber.Read(spdu[start..(start + length)]);
                var pdv = cp.Child(0xA2)!.Value.Child(0x61)!.Value.Child(0x30)!.Value;
                var aarq = Ber.Read(pdv.Child(0xA0)!.Value.Content.ToArray());
                return aarq.Child(0xBE)!.Value.Child(0x28)!.Value.Child(0xA0)!.Value.Content.ToArray();
            }
            at = start + length;
        }
        throw new IOException(L("Sesija: CONNECT bez korisničkih podataka"));
    }

    private static byte[] SessionLength(int length) => length < 255 ? [(byte)length] : [0xFF, (byte)(length >> 8), (byte)length];

    private static byte[] SessionParameter(byte code, byte[] value) => [code, .. SessionLength(value.Length), .. value];

    private static (int Length, int Size) ReadSessionLength(byte[] buffer, int at) =>
        at >= buffer.Length ? (0, 1) : buffer[at] == 0xFF && at + 2 < buffer.Length ? (buffer[at + 1] << 8 | buffer[at + 2], 3) : (buffer[at], 1);
}
