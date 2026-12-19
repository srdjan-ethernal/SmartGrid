using System.Buffers.Binary;

namespace SmartGrid.Scada;

/// <summary>A value from a DNP3 outstation. Binary and double-bit inputs are states, analog inputs are measurements.</summary>
public readonly record struct Dnp3Point(bool Measured, int Index, Reading Reading);

/// <summary>An answer of the application layer.</summary>
/// <param name="Iin">Internal indications: the first byte in the high half.</param>
public sealed record Dnp3Response(bool First, bool Final, bool Confirm, bool Unsolicited, int Sequence, byte Function, ushort Iin, IReadOnlyList<Dnp3Point> Points,
    IReadOnlyList<byte> ControlStatus, string? Unreadable);

/// <summary>The application layer of DNP3: requests that the master sends and the objects of the answers it reads.</summary>
public static class Dnp3Objects
{
    public const byte Confirm = 0x00, Read = 0x01, Write = 0x02, Select = 0x03, Operate = 0x04, DirectOperate = 0x05;
    public const byte Response = 0x81, UnsolicitedResponse = 0x82;
    /// <summary>IIN: the outstation has restarted; the master clears it.</summary>
    public const ushort DeviceRestart = 0x8000;
    public const ushort EventsAvailable = 0x0E00;
    /// <summary>IIN2: function or object not supported, wrong parameter.</summary>
    public const ushort Refused = 0x0007;

    // Binary input flags: online, restart, comm lost, remote forced, local forced. Analogs add over range and reference error.
    private const byte Online = 0x01;

    public static byte Control(bool first, bool final, bool confirm, bool unsolicited, int sequence) =>
        (byte)((first ? 0x80 : 0) | (final ? 0x40 : 0) | (confirm ? 0x20 : 0) | (unsolicited ? 0x10 : 0) | (sequence & 0x0F));

    /// <summary>Asks for all static values (class 0) and the events of classes 1 to 3, or only the events.</summary>
    public static byte[] ReadClasses(int sequence, bool integrity)
    {
        var request = new List<byte> { Control(true, true, false, false, sequence), Read };
        foreach (var variation in integrity ? new byte[] { 2, 3, 4, 1 } : [2, 3, 4]) request.AddRange([60, variation, 0x06]);
        return [.. request];
    }

    public static byte[] ConfirmOf(int sequence, bool unsolicited) => [Control(true, true, false, unsolicited, sequence), Confirm];

    /// <summary>Clears the restart indication: object 80, index 7, written as 0.</summary>
    public static byte[] ClearRestart(int sequence) => [Control(true, true, false, false, sequence), Write, 80, 1, 0x00, 7, 7, 0x00];

    /// <summary>
    /// A control relay output block for one point. A double command is a trip or close pulse, which breakers usually expect;
    /// a single one latches on or off.
    /// </summary>
    public static byte[] Crob(int sequence, byte function, int index, bool close, bool pulse)
    {
        var code = pulse ? (byte)(close ? 0x41 : 0x81) : (byte)(close ? 0x03 : 0x04);
        var request = new byte[2 + 3 + 2 + 2 + 11]; // header, object header, count, index, the block
        (request[0], request[1]) = (Control(true, true, false, false, sequence), function);
        (request[2], request[3], request[4]) = (12, 1, 0x28);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(5), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(7), (ushort)index);
        request[9] = code;
        request[10] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(11), 1000);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(15), 1000);
        return request;
    }

    public static string ControlStatus(byte status) => status switch
    {
        0 => L("uspešno"),
        1 => L("isteklo vreme između izbora i izvršenja"),
        2 => L("izvršenje bez izbora"),
        3 => L("pogrešan format komande"),
        4 => L("uređaj ne podržava ovu komandu"),
        5 => L("komanda je već u toku"),
        6 => L("greška opreme"),
        7 => L("aparat je na lokalnom upravljanju"),
        8 => L("previše komandi"),
        9 => L("nije dozvoljeno"),
        10 => L("blokirano"),
        _ => L($"uređaj je odbio (status {status})"),
    };

    public static Dnp3Response Parse(byte[] fragment)
    {
        if (fragment.Length < 2) return new(true, true, false, false, 0, 0, 0, [], [], L("prekratka poruka"));
        var control = fragment[0];
        var (first, final, confirm, unsolicited, sequence) = ((control & 0x80) != 0, (control & 0x40) != 0, (control & 0x20) != 0, (control & 0x10) != 0, control & 0x0F);
        var function = fragment[1];
        if (function is not (Response or UnsolicitedResponse) || fragment.Length < 4)
            return new(first, final, confirm, unsolicited, sequence, function, 0, [], [], function is Response or UnsolicitedResponse ? L("prekratak odgovor") : null);
        var iin = BinaryPrimitives.ReadUInt16BigEndian(fragment.AsSpan(2));
        var points = new List<Dnp3Point>();
        var statuses = new List<byte>();
        string? unreadable = null;
        try { ReadObjects(fragment.AsSpan(4), points, statuses); }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or NotSupportedException)
        {
            unreadable = ex is NotSupportedException ? ex.Message : L("objekti u odgovoru su pogrešne dužine");
        }
        return new(first, final, confirm, unsolicited, sequence, function, iin, points, statuses, unreadable);
    }

    private static void ReadObjects(ReadOnlySpan<byte> data, List<Dnp3Point> points, List<byte> statuses)
    {
        var at = 0;
        while (at < data.Length)
        {
            var (group, variation, qualifier) = (data[at], data[at + 1], data[at + 2]);
            at += 3;
            var prefix = (qualifier >> 4) & 0x07;
            var range = qualifier & 0x0F;
            int count, start = 0;
            switch (range)
            {
                case 0: start = data[at]; count = data[at + 1] - start + 1; at += 2; break;
                case 1: start = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]); count = BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 2)..]) - start + 1; at += 4; break;
                case 2: start = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[at..]); count = (int)(BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 4)..]) - start + 1); at += 8; break;
                case 7: count = data[at]; at += 1; break;
                case 8: count = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]); at += 2; break;
                case 9: count = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[at..]); at += 4; break;
                default: throw new NotSupportedException(L($"nepoznat kvalifikator {qualifier:X2}"));
            }
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(data));
            var indexBytes = prefix switch { 0 => 0, 1 => 1, 2 => 2, 3 => 4, _ => throw new NotSupportedException(L($"nepoznat kvalifikator {qualifier:X2}")) };
            // Packed bits come without prefixes, one or two bits a point.
            if ((group, variation) is (1, 1) or (10, 1) or (3, 1) or (80, 1))
            {
                var bits = group == 3 ? 2 : 1;
                for (var i = 0; i < count; i++)
                {
                    var bit = i * bits;
                    var value = (data[at + bit / 8] >> (bit % 8)) & (bits == 2 ? 3 : 1);
                    if (group == 1) points.Add(new(false, start + i, new(value, true, null)));
                    else if (group == 3) points.Add(new(false, start + i, new(value == 2 ? 1 : 0, value is 1 or 2, null)));
                }
                at += (count * bits + 7) / 8;
                continue;
            }
            var size = Size(group, variation);
            for (var i = 0; i < count; i++)
            {
                var index = indexBytes switch
                {
                    0 => start + i,
                    1 => data[at],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]),
                    _ => (int)BinaryPrimitives.ReadUInt32LittleEndian(data[at..]),
                };
                at += indexBytes;
                var o = data.Slice(at, size);
                at += size;
                if (Point(group, variation, index, o) is { } point) points.Add(point);
                if (group == 12 && variation == 1) statuses.Add(o[10]);
            }
        }
    }

    private static Dnp3Point? Point(byte group, byte variation, int index, ReadOnlySpan<byte> o)
    {
        var flags = o.Length > 0 ? o[0] : (byte)0;
        switch (group)
        {
            case 1 or 2:
                return new(false, index, new((flags & 0x80) != 0 ? 1 : 0, (flags & 0x1F) == Online, Time(group == 2 && variation == 2 ? o[1..] : default)));
            case 3 or 4:
                var state = (flags >> 6) & 3; // 1 is off (open), 2 is on (closed), 0 and 3 mean the position is not known
                return new(false, index, new(state == 2 ? 1 : 0, state is 1 or 2 && (flags & 0x1F) == Online, Time(group == 4 && variation == 2 ? o[1..] : default)));
            case 30 or 32:
                var (value, flagged, timeAt) = (group, variation) switch
                {
                    (30, 1) or (32, 1) => ((double)BinaryPrimitives.ReadInt32LittleEndian(o[1..]), true, 0),
                    (30, 2) or (32, 2) => (BinaryPrimitives.ReadInt16LittleEndian(o[1..]), true, 0),
                    (30, 3) => (BinaryPrimitives.ReadInt32LittleEndian(o), false, 0),
                    (30, 4) => (BinaryPrimitives.ReadInt16LittleEndian(o), false, 0),
                    (30, 5) or (32, 5) => (BinaryPrimitives.ReadSingleLittleEndian(o[1..]), true, 0),
                    (30, 6) or (32, 6) => (BinaryPrimitives.ReadDoubleLittleEndian(o[1..]), true, 0),
                    (32, 3) => (BinaryPrimitives.ReadInt32LittleEndian(o[1..]), true, 5),
                    (32, 4) => (BinaryPrimitives.ReadInt16LittleEndian(o[1..]), true, 3),
                    (32, 7) => (BinaryPrimitives.ReadSingleLittleEndian(o[1..]), true, 5),
                    (32, 8) => (BinaryPrimitives.ReadDoubleLittleEndian(o[1..]), true, 9),
                    _ => (double.NaN, false, 0),
                };
                return new(true, index, new(value, double.IsFinite(value) && (!flagged || (flags & 0x7F) == Online), timeAt > 0 ? Time(o[timeAt..]) : null));
            default:
                return null;
        }
    }

    /// <summary>Bytes of one object, without its index prefix.</summary>
    private static int Size(byte group, byte variation) => (group, variation) switch
    {
        (1, 2) or (2, 1) or (3, 2) or (4, 1) or (10, 2) or (11, 1) => 1,
        (2, 2) or (4, 2) or (11, 2) => 7,
        (2, 3) or (4, 3) => 3,
        (12, 1) => 11,
        (20 or 21 or 22, 1) or (30 or 32 or 40 or 41 or 42, 1) or (30 or 32 or 42, 5) or (40 or 41, 3) => 5,
        (20 or 21 or 22, 2) or (30 or 32 or 40 or 41 or 42, 2) => 3,
        (20, 5) or (30, 3) => 4,
        (20, 6) or (30, 4) or (52, _) => 2,
        (21 or 22, 5) or (32 or 42, 3) or (32 or 42, 7) => 11,
        (21 or 22, 6) or (32 or 42, 4) or (30 or 32 or 40 or 41 or 42, 6) => 9,
        (21, 9) => 4,
        (21, 10) => 2,
        (32 or 42, 8) => 15,
        (40 or 41, 4) => 9,
        (50, 1) or (51, _) => 6,
        (110 or 111, var length) => length,
        _ => throw new NotSupportedException(L($"uređaj šalje objekat {group} varijantu {variation}, koju sistem ne čita")),
    };

    /// <summary>Milliseconds since 1970 in UTC, shown in local time. Zero means the device does not know the time.</summary>
    private static DateTime? Time(ReadOnlySpan<byte> b)
    {
        if (b.Length < 6) return null;
        var ms = (long)BinaryPrimitives.ReadUInt32LittleEndian(b) | (long)BinaryPrimitives.ReadUInt16LittleEndian(b[4..]) << 32;
        return ms <= 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
    }
}
