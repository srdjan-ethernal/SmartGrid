namespace SmartGrid.Scada;

/// <summary>
/// Names of ICCP (TASE.2, IEC 60870-6) data values. "Bilateral/Name" is a value of the bilateral table (ICC-specific,
/// the domain is the table), a name alone is a value that every partner sees (VCC-specific).
/// </summary>
public static class Tase2Reference
{
    /// <summary>MMS identifiers are at most 32 characters: letters, digits, _ and $, not beginning with a digit.</summary>
    public const int Longest = 32;

    public static string? Problem(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return L("nedostaje ime ICCP tačke");
        var parts = reference.Trim().Split('/');
        if (parts.Length > 2) return L($"„{reference}“: najviše jedna kosa crta, između bilateralne tabele i imena tačke");
        foreach (var part in parts)
        {
            if (part.Length == 0) return L($"„{reference}“: prazan deo imena");
            if (part.Length > Longest) return L($"„{part}“: duže od {Longest} znakova");
            if (char.IsAsciiDigit(part[0]) || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$')) return L($"„{part}“: dozvoljena su slova, cifre, _ i $, a prvo ne sme da bude cifra");
        }
        return null;
    }

    /// <returns>The domain, null for a VCC-specific value, and the name.</returns>
    public static (string? Domain, string Item) Name(string reference)
    {
        var parts = reference.Trim().Split('/');
        return parts.Length == 2 ? (parts[0], parts[1]) : (null, parts[0]);
    }
}

/// <summary>
/// Indication points of TASE.2 (IEC 60870-6-802): Data_Real, Data_State and Data_Discrete, alone or with quality (Q) and a
/// time tag (TimeTag). The flags are one octet, the first bit highest: State in bits 0–1 (01 tripped/off, 10 closed/on),
/// Validity in bits 4–5 (00 valid). The layout of the flags is what the standard gives; check it with the bilateral table
/// of the partner before the first real connection.
/// </summary>
public static class Tase2Data
{
    public static Reading? Reading(MmsData data, bool measured)
    {
        switch (data.Tag)
        {
            case MmsData.Float: return new((double)data.Value!, double.IsFinite((double)data.Value!), null);
            case MmsData.Integer when measured: return new((long)data.Value!, true, null);
            case MmsData.BitString when !measured && Flags(data) is { } flags: return State(flags, null);
            case MmsData.Structure when data.Items.Count >= 2 && data.Items[^1].Tag == MmsData.BitString && Flags(data.Items[^1]) is { } flags:
            {
                var first = data.Items[0];
                DateTime? time = data.Items.Count >= 3 && data.Items[1].Tag == MmsData.Integer ? Gmt((long)data.Items[1].Value!) : null;
                if (!measured)
                    // Data_StateQ with a time tag: {TimeStamp, Flags}; the state is in the flags.
                    return first.Tag == MmsData.Integer && data.Items.Count == 2 ? State(flags, Gmt((long)first.Value!)) : null;
                var valid = Valid(flags);
                return first.Tag switch
                {
                    MmsData.Float => new((double)first.Value!, valid && double.IsFinite((double)first.Value!), time),
                    MmsData.Integer => new((long)first.Value!, valid, time),
                    _ => null,
                };
            }
            default: return null;
        }
    }

    private static byte? Flags(MmsData bits) => bits.Value is byte[] { Length: >= 2 } b ? b[1] : null;

    private static bool Valid(byte flags) => (flags >> 2 & 0b11) == 0;

    private static Reading State(byte flags, DateTime? time) => (flags >> 6) switch
    {
        0b10 => new(1, Valid(flags), time),
        0b01 => new(0, Valid(flags), time),
        _ => new(0, false, time),
    };

    /// <summary>GMTBasedS: seconds since 1970.</summary>
    private static DateTime Gmt(long seconds) => DateTime.UnixEpoch.AddSeconds(seconds).ToLocalTime();

    /// <summary>The flags of a state for the test server: closed or open, valid or not.</summary>
    public static byte StateFlags(bool closed, bool valid = true) => (byte)((closed ? 0b10 : 0b01) << 6 | (valid ? 0 : 0b11) << 2);

    public static byte ValueFlags(bool valid = true) => (byte)((valid ? 0 : 0b11) << 2);
}
