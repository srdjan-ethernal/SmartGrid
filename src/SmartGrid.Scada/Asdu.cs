using System.Buffers.Binary;

namespace SmartGrid.Scada;

/// <summary>The other side broke the protocol. The connection has to be opened again.</summary>
public sealed class ProtocolException(string message) : IOException(message);

/// <summary>Type identifications from IEC 60870-5-101/104 that are used here.</summary>
public static class AsduType
{
    public const byte SinglePoint = 1, DoublePoint = 3, NormalizedValue = 9, ScaledValue = 11, FloatValue = 13,
        SinglePointTime = 30, DoublePointTime = 31, FloatValueTime = 36,
        SingleCommand = 45, DoubleCommand = 46, EndOfInitialization = 70, Interrogation = 100;
}

/// <summary>Causes of transmission.</summary>
public static class Cause
{
    public const int Spontaneous = 3, Activation = 6, ActivationConfirmed = 7, ActivationEnded = 10, Interrogated = 20,
        UnknownType = 44, UnknownCause = 45, UnknownStation = 46, UnknownAddress = 47;
}

/// <param name="Address">Information object address.</param>
public sealed record Information(int Address, byte[] Data);

/// <summary>One application message: 2 octets for cause, 2 for the station address and 3 for the object address.</summary>
/// <param name="Station">Common address of the station.</param>
public sealed record Asdu(byte Type, int Cause, int Station, IReadOnlyList<Information> Objects, bool Negative = false, bool Test = false)
{
    public const int MaxLength = 249;

    /// <summary>Octets of one information element, 0 for types this system does not use.</summary>
    public static int SizeOf(byte type) => type switch
    {
        1 or 3 => 1,
        2 or 4 => 4,
        5 => 2,
        9 or 11 => 3,
        10 or 12 => 6,
        13 => 5,
        14 => 8,
        21 => 2,
        30 or 31 => 8,
        32 => 9,
        34 or 35 => 10,
        36 => 12,
        45 or 46 or 70 or 100 => 1,
        _ => 0,
    };

    public byte[] Encode()
    {
        var size = SizeOf(Type);
        var bytes = new byte[6 + Objects.Count * (3 + size)];
        if (bytes.Length > MaxLength || Objects.Count > 127) throw new ArgumentException("Too many objects for one message.");
        bytes[0] = Type;
        bytes[1] = (byte)Objects.Count;
        bytes[2] = (byte)(Cause | (Negative ? 0x40 : 0) | (Test ? 0x80 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)Station);
        var at = 6;
        foreach (var o in Objects)
        {
            WriteAddress(bytes.AsSpan(at), o.Address);
            o.Data.CopyTo(bytes, at + 3);
            at += 3 + size;
        }
        return bytes;
    }

    /// <summary>A type that is not used comes back without objects, so that it can be skipped.</summary>
    public static Asdu Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 6) throw new ProtocolException(L("Poruka je kraća od zaglavlja."));
        var type = bytes[0];
        var sequence = (bytes[1] & 0x80) != 0;
        var count = bytes[1] & 0x7F;
        var size = SizeOf(type);
        var objects = new List<Information>(count);
        if (size > 0 && count > 0)
        {
            var expected = sequence ? 6 + 3 + count * size : 6 + count * (3 + size);
            if (bytes.Length != expected) throw new ProtocolException(L($"Poruka tipa {type} ima {bytes.Length} umesto {expected} bajtova."));
            var at = 6;
            var address = 0;
            for (var i = 0; i < count; i++)
            {
                // In a sequence only the first address is written, the rest follow one by one.
                if (i == 0 || !sequence)
                {
                    address = bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16;
                    at += 3;
                }
                else address++;
                objects.Add(new Information(address, bytes.Slice(at, size).ToArray()));
                at += size;
            }
        }
        return new Asdu(type, bytes[2] & 0x3F, BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]), objects,
            (bytes[2] & 0x40) != 0, (bytes[2] & 0x80) != 0);
    }

    private static void WriteAddress(Span<byte> target, int address)
    {
        target[0] = (byte)address;
        target[1] = (byte)(address >> 8);
        target[2] = (byte)(address >> 16);
    }
}

/// <param name="Good">False when the device itself marks the value as doubtful, or a switch is between positions.</param>
/// <param name="DeviceTime">Time stamped by the device, when it sends one that is valid.</param>
public readonly record struct Reading(double Value, bool Good, DateTime? DeviceTime)
{
    private const byte Overflow = 0x01, NotUsable = 0xF0; // blocked, substituted, not topical, invalid

    /// <summary>Returns null for types that carry no process value.</summary>
    public static Reading? From(byte type, byte[] data)
    {
        var time = type switch
        {
            30 or 31 => Time(data.AsSpan(1)),
            34 or 35 => Time(data.AsSpan(3)),
            36 => Time(data.AsSpan(5)),
            _ => null,
        };
        switch (type)
        {
            case 1 or 2 or 30:
                return new(data[0] & 1, (data[0] & NotUsable) == 0, time);
            case 3 or 4 or 31:
                // 1 is open, 2 is closed, 0 and 3 mean that the position is not known.
                var position = data[0] & 3;
                return new(position == 2 ? 1 : 0, position is 1 or 2 && (data[0] & NotUsable) == 0, time);
            case 9 or 10 or 34:
                return new(BinaryPrimitives.ReadInt16LittleEndian(data) / 32768.0, Usable(data[2]), time);
            case 21:
                return new(BinaryPrimitives.ReadInt16LittleEndian(data) / 32768.0, true, time);
            case 11 or 12 or 35:
                return new(BinaryPrimitives.ReadInt16LittleEndian(data), Usable(data[2]), time);
            case 13 or 14 or 36:
                var value = BinaryPrimitives.ReadSingleLittleEndian(data);
                return new(value, float.IsFinite(value) && Usable(data[4]), time);
            default:
                return null;
        }
    }

    private static bool Usable(byte quality) => (quality & (NotUsable | Overflow)) == 0;

    public static void WriteTime(Span<byte> target, DateTime time)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)(time.Second * 1000 + time.Millisecond));
        target[2] = (byte)time.Minute;
        target[3] = (byte)time.Hour;
        target[4] = (byte)time.Day;
        target[5] = (byte)time.Month;
        target[6] = (byte)(time.Year % 100);
    }

    private static DateTime? Time(ReadOnlySpan<byte> b)
    {
        if ((b[2] & 0x80) != 0) return null;
        var ms = BinaryPrimitives.ReadUInt16LittleEndian(b);
        int minute = b[2] & 0x3F, hour = b[3] & 0x1F, day = b[4] & 0x1F, month = b[5] & 0x0F, year = 2000 + (b[6] & 0x7F);
        if (ms > 59999 || minute > 59 || hour > 23 || month is < 1 or > 12 || year > 2099 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        return new DateTime(year, month, day, hour, minute, 0).AddMilliseconds(ms);
    }
}
