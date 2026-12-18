using System.Text;

namespace SmartGrid.Scada;

/// <summary>A report control block of a device and the data set it reports.</summary>
/// <param name="Domain">The logical device.</param>
/// <param name="Name">Such as <c>LLN0$BR$brcbEv01</c>; buffered when it holds $BR$.</param>
/// <param name="Members">The members of the data set, as MMS names them in the domain, in their order.</param>
public sealed record ReportControl(string Domain, string Name, string ReportId, string DataSet, IReadOnlyList<(string Domain, string Item)> Members)
{
    public bool Buffered => Name.Contains("$BR$", StringComparison.Ordinal);
}

/// <summary>One report as a device sends it: which control block, and the values of the members it includes.</summary>
public sealed record MmsReport(string ReportId, string? DataSet, IReadOnlyList<(int Member, MmsData Value)> Values);

/// <summary>
/// Reports of IEC 61850 (8-1, clause 17): instead of being asked every few seconds, a device sends the members of a data set
/// when they change, as an unconfirmed information report. Here the services a client needs for them, and the reading of a report.
/// </summary>
public static class MmsReports
{
    public const byte InformationReport = 0xA0, GetVariableListAttributes = 0xAC;
    private const byte Identifier = 0x1A;

    /// <summary>The control blocks among the named variables of a logical device: LLN0$BR$x and LLN0$RP$x.</summary>
    public static IEnumerable<string> Controls(IEnumerable<string> variables) =>
        variables.Where(v => v.Split('$') is [_, "BR" or "RP", _]).Distinct(StringComparer.Ordinal);

    public static byte[] ListAttributesRequest(int invoke, string domain, string item) => Ber.Tlv(MmsPdu.ConfirmedRequest,
        Ber.Integer(0x02, invoke),
        Ber.Tlv(GetVariableListAttributes, Ber.Tlv(0xA1, Ber.Text(Identifier, domain), Ber.Text(Identifier, item))));

    /// <summary>The members of a data set from the answer of a device.</summary>
    public static List<(string Domain, string Item)> ReadListAttributes(Ber.Node service) =>
    [
        .. (service.Child(0xA1)?.Children() ?? []).Select(v => v.Child(0xA0)?.Child(0xA1) is { } name && name.Children().ToList() is [var d, var i]
            ? (d.Text(), i.Text()) : ("", "")).Where(m => m.Item2.Length > 0),
    ];

    /// <summary>The value of DatSet, "LD/LLN0$Events", as the domain and the item of the named variable list.</summary>
    public static (string Domain, string Item)? DataSet(string value)
    {
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1) return null;
        return (value[..slash], value[(slash + 1)..].Replace('.', '$'));
    }

    /// <summary>Null when the information report is not a report of IEC 61850.</summary>
    public static MmsReport? Read(Ber.Node unconfirmed)
    {
        if (unconfirmed.Child(InformationReport) is not { } report) return null;
        var parts = report.Children().ToList();
        // The variable list name "RPT", then the access results.
        if (parts.Count < 2 || parts[0].Child(0x80) is not { } list || Encoding.ASCII.GetString(list.Content) != "RPT") return null;
        var values = parts[1].Children().Select(MmsData.Parse).ToList();
        var at = 0;
        MmsData? Next() => at < values.Count ? values[at++] : null;
        if (Next() is not { Value: string id } || Next() is not { Tag: MmsData.BitString, Value: byte[] options }) return null;
        bool Has(int bit) => options.Length > 1 + bit / 8 && (options[1 + bit / 8] & (0x80 >> (bit % 8))) != 0;
        if (Has(1)) Next(); // sequence number
        if (Has(2)) Next(); // time of entry
        string? dataSet = Has(4) ? Next()?.Value as string : null;
        if (Has(6)) Next(); // buffer overflow
        if (Has(7)) Next(); // entry identifier
        if (Has(8)) Next(); // configuration revision
        if (Has(9)) { Next(); Next(); } // segmentation
        if (Next() is not { Tag: MmsData.BitString, Value: byte[] inclusion }) return null;
        var included = new List<int>();
        for (var bit = 0; bit < (inclusion.Length - 1) * 8 - inclusion[0]; bit++)
            if ((inclusion[1 + bit / 8] & (0x80 >> (bit % 8))) != 0) included.Add(bit);
        if (Has(5)) at += included.Count; // data references
        var result = new List<(int, MmsData)>();
        foreach (var member in included)
            if (Next() is { } value) result.Add((member, value));
        return new(id, dataSet, result);
    }

    // ---- a device, for the tests ----------------------------------------------------------------

    public static byte[] ListAttributesAnswer(IEnumerable<(string Domain, string Item)> members) => Ber.Tlv(GetVariableListAttributes,
        Ber.Tlv(0x80, [0x00]),
        Ber.Tlv(0xA1, [.. members.SelectMany(m => Ber.Tlv(0x30, Ber.Tlv(0xA0, Ber.Tlv(0xA1, Ber.Text(Identifier, m.Domain), Ber.Text(Identifier, m.Item)))))]));

    public static (string Domain, string Item) ListAsked(Ber.Node service) =>
        service.Child(0xA1)?.Children().ToList() is [var d, var i] ? (d.Text(), i.Text()) : ("", "");

    /// <summary>A report with the data set name and the included members, as most devices send them.</summary>
    public static byte[] Report(string reportId, string dataSet, int members, IReadOnlyList<(int Member, byte[] Data)> values)
    {
        var bits = new byte[(members + 7) / 8];
        foreach (var (m, _) in values) bits[m / 8] |= (byte)(0x80 >> (m % 8));
        var unused = (byte)(bits.Length * 8 - members);
        return Ber.Tlv(MmsPdu.Unconfirmed, Ber.Tlv(InformationReport,
            Ber.Tlv(0xA1, Ber.Text(0x80, "RPT")),
            Ber.Tlv(0xA0,
                Ber.Text(MmsData.Visible, reportId),
                Ber.Tlv(MmsData.BitString, [0x06, 0x08, 0x00]), // data set name only
                Ber.Text(MmsData.Visible, dataSet),
                Ber.Tlv(MmsData.BitString, [unused, .. bits]),
                [.. values.OrderBy(v => v.Member).SelectMany(v => v.Data)])));
    }
}
