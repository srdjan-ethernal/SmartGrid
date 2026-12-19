using System.Globalization;
using System.Text;

namespace SmartGrid.Scada;

/// <param name="Modified">UTC, null when the device does not say.</param>
public sealed record MmsFile(string Name, long Size, DateTime? Modified);

/// <summary>
/// The file services of MMS (ISO 9506): directory, open, read and close, with which IEC 61850 devices give their files,
/// such as the COMTRADE recordings of a relay. The requests of a client and the answers of a device, for the tests.
/// </summary>
public static class MmsFiles
{
    public static readonly int Open = Ber.Context(72, true), Read = Ber.Context(73, true), Close = Ber.Context(74, false), Directory = Ber.Context(77, true);
    private static readonly int ReadRequestTag = Ber.Context(73, false);
    private const byte GraphicString = 0x19;

    private static byte[] FileName(byte tag, string name) => Ber.Tlv(tag, Ber.Text(GraphicString, name));

    private static byte[] Request(int invoke, byte[] service) => Ber.Tlv(MmsPdu.ConfirmedRequest, Ber.Integer(0x02, invoke), service);

    public static byte[] DirectoryRequest(int invoke, string? folder, string? continueAfter = null) => Request(invoke,
        Ber.Tlv(Directory, folder is null ? [] : FileName(0xA0, folder), continueAfter is null ? [] : FileName(0xA1, continueAfter)));

    public static byte[] OpenRequest(int invoke, string name) => Request(invoke, Ber.Tlv(Open, FileName(0xA0, name), Ber.Unsigned(0x81, 0)));

    public static byte[] ReadRequest(int invoke, long frsm) => Request(invoke, Ber.Integer(ReadRequestTag, frsm));

    public static byte[] CloseRequest(int invoke, long frsm) => Request(invoke, Ber.Integer(Close, frsm));

    /// <summary>The name of a FileName: its parts joined, as most devices give one part.</summary>
    public static string Name(Ber.Node fileName) => string.Concat(fileName.Children().Select(c => Encoding.UTF8.GetString(c.Content)));

    public static (long Size, DateTime? Modified) Attributes(Ber.Node attributes) =>
        (attributes.Child(0x80) is { } size ? Unsigned(size) : 0, attributes.Child(0x81) is { } time ? Time(time.Text()) : null);

    private static long Unsigned(Ber.Node node)
    {
        long value = 0;
        foreach (var b in node.Content) value = value << 8 | b;
        return value;
    }

    /// <summary>GeneralizedTime: "20261218213015Z", with or without a fraction of a second.</summary>
    public static DateTime? Time(string text) =>
        DateTime.TryParseExact(text.TrimEnd('Z'), ["yyyyMMddHHmmss", "yyyyMMddHHmmss.f", "yyyyMMddHHmmss.ff", "yyyyMMddHHmmss.fff", "yyyyMMddHHmmss.ffffff"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    public static string Time(DateTime utc) => utc.ToUniversalTime().ToString("yyyyMMddHHmmss.fff", CultureInfo.InvariantCulture) + "Z";

    public static (List<MmsFile> Files, bool More) ReadDirectory(Ber.Node service)
    {
        var files = (service.Child(0xA0)?.Children() ?? []).Select(entry =>
        {
            var (size, modified) = entry.Child(0xA1) is { } a ? Attributes(a) : (0, null);
            return new MmsFile(entry.Child(0xA0) is { } n ? Name(n) : "", size, modified);
        }).Where(f => f.Name.Length > 0).ToList();
        return (files, service.Child(0x81) is { Length: > 0 } more && more.Content[0] != 0);
    }

    public static (long Frsm, long Size) ReadOpen(Ber.Node service) =>
        (service.Child(0x80)?.Integer() ?? throw new FormatException(L("MMS: otvaranje fajla bez broja")), service.Child(0xA1) is { } a ? Attributes(a).Size : 0);

    /// <summary>moreFollows is true when it is left out.</summary>
    public static (byte[] Data, bool More) ReadData(Ber.Node service) =>
        (service.Child(0x80)?.Content.ToArray() ?? [], service.Child(0x81) is not { Length: > 0 } more || more.Content[0] != 0);

    // ---- answers of a device -----------------------------------------------------------------

    private static byte[] Attributes(long size, DateTime? modified) =>
        Ber.Tlv(0xA1, Ber.Unsigned(0x80, (ulong)size), modified is { } m ? Ber.Text(0x81, Time(m)) : []);

    public static byte[] DirectoryAnswer(IEnumerable<MmsFile> files, bool more) => Ber.Tlv(Directory,
        Ber.Tlv(0xA0, [.. files.Select(f => Ber.Tlv(0x30, FileName(0xA0, f.Name), Attributes(f.Size, f.Modified)))]),
        more ? Ber.Tlv(0x81, [0xFF]) : []);

    public static byte[] OpenAnswer(long frsm, long size, DateTime? modified) => Ber.Tlv(Open, Ber.Integer(0x80, frsm), Attributes(size, modified));

    public static byte[] ReadAnswer(byte[] data, bool more) => Ber.Tlv(Read, Ber.Tlv(0x80, data), Ber.Tlv(0x81, [(byte)(more ? 0xFF : 0)]));

    public static byte[] CloseAnswer() => Ber.Tlv(Close);

    /// <summary>For a device: the file name of an open request, the number of a read or close request.</summary>
    public static string OpenedName(Ber.Node service) => Name(service.Child(0xA0)!.Value);

    public static string? Folder(Ber.Node service) => service.Child(0xA0) is { } n ? Name(n) : null;

    public static string? ContinueAfter(Ber.Node service) => service.Child(0xA1) is { } n ? Name(n) : null;

    public static bool IsReadRequest(Ber.Node node) => node.Tag == ReadRequestTag;
}
