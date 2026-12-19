namespace SmartGrid.Scada;

/// <summary>
/// The GetNameList service of MMS (ISO 9506): the logical devices of an IEC 61850 device are its domains, and the data of
/// each are named variables such as <c>XCBR1$ST$Pos$stVal</c>. With it the system sees what a device offers.
/// </summary>
public static class MmsNames
{
    public const byte Service = 0xA1;
    public const int NamedVariable = 0, Domain = 9;
    private const byte Identifier = 0x1A;

    /// <param name="domain">Null for the domains themselves, which belong to the whole device.</param>
    public static byte[] Request(int invoke, int objectClass, string? domain, string? continueAfter = null) => Ber.Tlv(MmsPdu.ConfirmedRequest,
        Ber.Integer(0x02, invoke),
        Ber.Tlv(Service,
            Ber.Tlv(0xA0, Ber.Integer(0x80, objectClass)),
            Ber.Tlv(0xA1, domain is null ? Ber.Tlv(0x80, Array.Empty<byte>()) : Ber.Text(0x81, domain)),
            continueAfter is null ? [] : Ber.Text(0x82, continueAfter)));

    /// <summary>The names of one answer, and whether the device has more; it has unless it says otherwise.</summary>
    public static (List<string> Names, bool More) Read(Ber.Node service) =>
        ([.. (service.Child(0xA0)?.Children() ?? []).Where(c => c.Tag == Identifier).Select(c => c.Text())],
         service.Child(0x81) is not { Length: > 0 } more || more.Content[0] != 0);

    // ---- a device, for the tests ----------------------------------------------------------------

    public static byte[] Answer(IEnumerable<string> names, bool more) =>
        Ber.Tlv(Service, Ber.Tlv(0xA0, [.. names.SelectMany(n => Ber.Text(Identifier, n))]), Ber.Tlv(0x81, [(byte)(more ? 0xFF : 0x00)]));

    /// <summary>What the client asked: the class, the domain (null for the device) and where to continue.</summary>
    public static (int Class, string? Domain, string? After) Asked(Ber.Node service) =>
        ((int)(service.Child(0xA0)?.Child(0x80)?.Integer() ?? -1),
         service.Child(0xA1)?.Child(0x81)?.Text(),
         service.Child(0x82)?.Text());
}

/// <summary>A data object of a device, as IEC 61850 names it, and what it is for the system.</summary>
/// <param name="Reference">In the form the connections use, such as <c>IED1LD0/XCBR1.Pos</c>.</param>
public sealed record OfferedPoint(string Reference, string Kind, bool Measured);

/// <summary>Picks from the named variables of a device the data objects a distribution network needs.</summary>
public static class Iec61850Offer
{
    /// <summary>Logical node classes and data objects the system can use, with what they are.</summary>
    private static readonly (string Class, string Object, string Kind, bool Measured)[] Useful =
    [
        ("XCBR", "Pos", "položaj prekidača", false),
        ("XSWI", "Pos", "položaj rastavljača", false),
        ("CSWI", "Pos", "komanda aparata", false),
        ("PTOC", "Op", "prorada prekostrujne zaštite", false),
        ("PTOC", "Str", "pobuda prekostrujne zaštite", false),
        ("PTRC", "Op", "isključenje zaštite", false),
        ("PTEF", "Op", "prorada zemljospojne zaštite", false),
        ("SFPI", "FltInd", "indikator kvara", false),
        ("MMXU", "TotW", "aktivna snaga", true),
        ("MMXU", "TotVAr", "reaktivna snaga", true),
        ("MMXU", "A", "struje faza", true),
        ("MMXU", "PhV", "fazni naponi", true),
        ("MMXU", "PPV", "linijski naponi", true),
        ("MMXU", "Hz", "frekvencija", true),
        ("YLTC", "TapPos", "položaj regulacione sklopke", false),
        ("STMP", "Tmp", "temperatura", true),
        ("SPTR", "HPTmpAlm", "alarm temperature transformatora", false),
    ];

    /// <summary>The useful data objects among the named variables of one logical device, without the attributes below them.</summary>
    public static IReadOnlyList<OfferedPoint> Pick(string domain, IEnumerable<string> variables)
    {
        var result = new Dictionary<string, OfferedPoint>(StringComparer.Ordinal);
        foreach (var v in variables)
        {
            // LN$FC$DO[$DA...]
            var parts = v.Split('$');
            if (parts.Length < 3 || parts[1] is not ("ST" or "MX")) continue;
            var (node, data) = (parts[0], parts[2]);
            var cls = LogicalNodeClass(node);
            if (Useful.FirstOrDefault(u => u.Class == cls && u.Object == data) is not { Kind: not null } useful) continue;
            var reference = $"{domain}/{node}.{data}";
            result.TryAdd(reference, new(reference, L(useful.Kind), useful.Measured)); // ključevi: vidi niz Useful
        }
        return [.. result.Values.OrderBy(p => p.Reference, StringComparer.Ordinal)];
    }

    /// <summary>The class of a logical node: its name without the prefix before and the instance number after, such as Q0XCBR1 → XCBR.</summary>
    public static string LogicalNodeClass(string node)
    {
        var end = node.Length;
        while (end > 0 && char.IsDigit(node[end - 1])) end--;
        return end >= 4 ? node[(end - 4)..end] : node[..end];
    }
}
