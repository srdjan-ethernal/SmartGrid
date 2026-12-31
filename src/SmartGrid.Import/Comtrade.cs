using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using SmartGrid.Core;

namespace SmartGrid.Import;

/// <param name="Phase">A, B, C or N after the usual names (L1, R, a…) are read; empty when it is not known.</param>
/// <param name="Current">The unit is A or kA; otherwise V or kV, or something else.</param>
public sealed record ComtradeChannel(int Number, string Id, string Phase, string Circuit, string Unit, bool Current, bool Voltage);

/// <summary>A disturbance recording of a relay or a recorder, in primary amperes and volts.</summary>
/// <param name="Times">Seconds from <see cref="Start"/>, per sample.</param>
/// <param name="Values">Per analog channel, per sample.</param>
public sealed record ComtradeRecord(string Station, string Device, int Revision, double Frequency, DateTime Start, DateTime Trigger,
    IReadOnlyList<ComtradeChannel> Analog, IReadOnlyList<string> Digital, double[] Times, double[][] Values, bool[][] States)
{
    public double TriggerS => (Trigger - Start).TotalSeconds;
}

/// <summary>What the recording says about the fault.</summary>
/// <param name="Phases">The faulted phases, as "B, C".</param>
/// <param name="Type">For the location by the current, null when it cannot be used (one phase with earth).</param>
/// <param name="FaultA">The largest current of a faulted phase, RMS over one cycle.</param>
/// <param name="LocateA">The current to locate with: the largest of three phases, or the mean of two.</param>
/// <param name="FromS">From the start of the recording to the beginning of the fault; <paramref name="DurationMs"/> until the current is interrupted.</param>
/// <param name="Cleared">The current fell back within the recording.</param>
/// <param name="ImpedanceOhm">The impedance of the fault loop seen by the relay, when the recording has the voltages.</param>
public sealed record ComtradeAnalysis(string? Problem, IReadOnlyList<int> PhaseChannels, int? NeutralChannel, IReadOnlyList<int> VoltageChannels,
    double PreFaultA, double FaultA, string Phases, bool Earth, FaultType? Type, double LocateA, double FromS, double DurationMs, bool Cleared, Complex? ImpedanceOhm,
    double[][] Rms)
{
    public string Kind => Problem is not null ? L("nije određeno") : (Phases.Count(char.IsLetter), Earth) switch
    {
        (1, _) => L("jednopolni sa zemljom"),
        (2, false) => L("dvopolni"),
        (2, true) => L("dvopolni sa zemljom"),
        _ => L("tropolni"),
    };
}

/// <summary>
/// COMTRADE (IEEE C37.111 / IEC 60255-24), revisions 1991, 1999 and 2013: the .cfg with its .dat in ASCII, BINARY, BINARY32
/// or FLOAT32, or the single .cff of 2013. Values are turned into primary amperes and volts.
/// </summary>
public static partial class Comtrade
{
    public const int MaxFile = 50 * 1024 * 1024;

    /// <summary>Writes a calculated wave as a recording of 1999 with values in text, for trials and exercises.</summary>
    /// <param name="kv">Between the phases.</param>
    public static (string Cfg, byte[] Dat) Write(string station, string device, string circuit, SmartGrid.Core.Learning.Wave wave, DateTime start, double kv)
    {
        double[][] channels = [wave.Ia, wave.Ib, wave.Ic, .. wave.V ?? []];
        var rate = wave.SamplesPerCycle * 50;
        var cfg = new StringBuilder();
        void Line(FormattableString text) => cfg.Append(FormattableString.Invariant(text)).Append("\r\n");
        Line($"{station},{device},1999");
        Line($"{channels.Length},{channels.Length}A,0D");
        for (var c = 0; c < channels.Length; c++)
            Line($"{c + 1},{(c < 3 ? "I" : "U")}{"ABC"[c % 3]},{"ABC"[c % 3]},{circuit},{(c < 3 ? "A" : "kV")},{(c < 3 ? 0.1 : 0.001)},0,0,-9999999,9999999,1,1,P");
        Line($"50");
        Line($"1");
        Line($"{rate},{wave.Ia.Length}");
        var trigger = start.AddSeconds(0.04);
        Line($"{start:dd/MM/yyyy},{start:HH:mm:ss.ffffff}");
        Line($"{trigger:dd/MM/yyyy},{trigger:HH:mm:ss.ffffff}");
        Line($"ASCII");
        Line($"1");
        var dat = new StringBuilder();
        for (var i = 0; i < wave.Ia.Length; i++)
        {
            dat.Append(CultureInfo.InvariantCulture, $"{i + 1},{i / rate * 1e6:0}");
            // The voltages of a calculated wave are thousandths of their usual peak.
            for (var c = 0; c < channels.Length; c++) dat.Append(CultureInfo.InvariantCulture, $",{Math.Round(channels[c][i] * (c < 3 ? 10 : kv * Math.Sqrt(2.0 / 3)))}");
            dat.Append("\r\n");
        }
        return (cfg.ToString(), Encoding.ASCII.GetBytes(dat.ToString()));
    }

    public static ComtradeRecord Read(string cfg, byte[] dat)
    {
        var lines = cfg.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count < 2) throw new FormatException(L("Datoteka .cfg je prazna ili nepotpuna."));
        var at = 0;
        string[] Next() => at < lines.Count ? lines[at++].Split(',').Select(f => f.Trim()).ToArray() : throw new FormatException(L("Datoteka .cfg je kraća nego što treba."));

        var head = Next();
        var (station, device) = (head[0], head.ElementAtOrDefault(1) ?? "");
        var revision = int.TryParse(head.ElementAtOrDefault(2), out var r) ? r : 1991;
        var counts = Next();
        var analogs = Count(counts, 'A');
        var digitals = Count(counts, 'D');
        var channels = new List<ComtradeChannel>();
        var scale = new List<(double A, double B, double Factor)>();
        for (var i = 0; i < analogs; i++)
        {
            var f = Next();
            if (f.Length < 10) throw new FormatException(L($"Analogni kanal {i + 1}: nedostaju podaci."));
            var (id, phase, circuit, unit) = (f[1], f[2], f[3], f[4]);
            var (a, b) = (Number(f[5]), Number(f[6]));
            // Values of 1999 and later may be given on the secondary side of the transformers.
            var factor = 1.0;
            if (f.Length >= 13 && f[12].Equals("S", StringComparison.OrdinalIgnoreCase) && Number(f[11]) is var secondary and > 0) factor = Number(f[10]) / secondary;
            var u = unit.Trim().ToLowerInvariant();
            if (u.StartsWith('k')) factor *= 1000;
            var isCurrent = u is "a" or "ka";
            var isVoltage = u is "v" or "kv";
            channels.Add(new(i + 1, id, PhaseOf(phase, id), circuit, unit, isCurrent, isVoltage));
            scale.Add((a, b, factor));
        }
        var digital = new List<string>();
        for (var i = 0; i < digitals; i++) digital.Add(Next().ElementAtOrDefault(1) ?? $"D{i + 1}");
        var frequency = Number(Next()[0]) is var hz and > 0 ? hz : 50;
        var rates = (int)Number(Next()[0]);
        var segments = new List<(double Rate, long Last)>();
        for (var i = 0; i < Math.Max(rates, 1); i++)
        {
            var f = Next();
            segments.Add((Number(f[0]), (long)Number(f[1])));
        }
        var start = Time(Next(), revision);
        var trigger = Time(Next(), revision);
        var format = (at < lines.Count ? Next()[0] : "ASCII").ToUpperInvariant();
        var multiplier = at < lines.Count && double.TryParse(lines[at].Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > 0 ? m : 1;

        var samples = format == "ASCII" ? Ascii(dat, analogs, digitals) : Binary(dat, format, analogs, digitals);
        if (samples.Count == 0) throw new FormatException(L("Datoteka .dat nema nijedan uzorak."));
        var n = samples.Count;
        var times = new double[n];
        var byRate = rates > 0 && segments.All(s => s.Rate > 0);
        for (var i = 0; i < n; i++)
        {
            if (byRate)
            {
                // Each rate lasts until its last sample number.
                double t = 0;
                long before = 0;
                foreach (var (rate, last) in segments)
                {
                    var upTo = Math.Min(i + 1, last);
                    if (upTo > before) t += (upTo - before) / rate;
                    before = last;
                    if (i + 1 <= last) break;
                }
                times[i] = t - 1 / segments[0].Rate;
            }
            else times[i] = samples[i].Stamp * multiplier * 1e-6;
        }
        var values = new double[analogs][];
        for (var c = 0; c < analogs; c++)
        {
            values[c] = new double[n];
            var (a, b, factor) = scale[c];
            for (var i = 0; i < n; i++) values[c][i] = (a * samples[i].Analog[c] + b) * factor;
        }
        var states = new bool[digitals][];
        for (var d = 0; d < digitals; d++)
        {
            states[d] = new bool[n];
            for (var i = 0; i < n; i++) states[d][i] = samples[i].Digital[d];
        }
        return new(station, device, revision, frequency, start, trigger, channels, digital, times, values, states);
    }

    /// <summary>The single file of 2013: the .cfg and the .dat one after the other, each under a line that names it.</summary>
    public static ComtradeRecord ReadCombined(byte[] cff)
    {
        var text = Encoding.Latin1.GetString(cff);
        var cfgAt = Header().Match(text);
        if (!cfgAt.Success || !cfgAt.Groups[1].Value.Equals("CFG", StringComparison.OrdinalIgnoreCase)) throw new FormatException(L("Datoteka .cff ne počinje delom CFG."));
        var datAt = Header().Matches(text).FirstOrDefault(h => h.Groups[1].Value.StartsWith("DAT", StringComparison.OrdinalIgnoreCase))
            ?? throw new FormatException(L("Datoteka .cff nema deo DAT."));
        var cfgEnd = Header().Matches(text).First(h => h.Index > cfgAt.Index).Index;
        var cfg = text[(cfgAt.Index + cfgAt.Length)..cfgEnd];
        var start = datAt.Index + datAt.Length;
        while (start < text.Length && text[start] is '\r' or '\n') start++;
        byte[] dat;
        if (datAt.Groups[2].Success && int.TryParse(datAt.Groups[2].Value, out var bytes)) dat = cff.AsSpan(start, Math.Min(bytes, cff.Length - start)).ToArray();
        else
        {
            var end = Header().Matches(text).FirstOrDefault(h => h.Index > datAt.Index)?.Index ?? text.Length;
            dat = cff.AsSpan(start, end - start).ToArray();
        }
        return Read(cfg, dat);
    }

    [GeneratedRegex(@"^---\s*file type:\s*([A-Z]+(?: [A-Z0-9]+)?)(?::\s*(\d+))?\s*---\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex Header();

    private static int Count(string[] fields, char kind) =>
        fields.Skip(1).Select(f => f.Trim()).FirstOrDefault(f => f.EndsWith(kind) || f.EndsWith(char.ToLowerInvariant(kind))) is { } text && int.TryParse(text[..^1], out var n) ? n : 0;

    private static double Number(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : throw new FormatException(L($"„{text}“ nije broj."));

    private static DateTime Time(string[] f, int revision)
    {
        var text = $"{f[0]},{f.ElementAtOrDefault(1)}";
        // 1991 wrote mm/dd/yy, later revisions dd/mm/yyyy.
        string[] formats = revision >= 1999 ? ["d/M/yyyy,H:m:s.FFFFFFF", "d/M/yyyy,H:m:s"] : ["M/d/yy,H:m:s.FFFFFFF", "M/d/yyyy,H:m:s.FFFFFFF", "M/d/yy,H:m:s"];
        // More than seven decimals (nanoseconds) are cut.
        var cut = Regex.Replace(text, @"(\.\d{7})\d+", "$1");
        return DateTime.TryParseExact(cut, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : throw new FormatException(L($"Vreme „{text}“ nije u obliku COMTRADE."));
    }

    private static string PhaseOf(string phase, string id)
    {
        static string? Name(string text) => text.Trim().ToUpperInvariant() switch
        {
            "A" or "L1" or "R" or "1" => "A",
            "B" or "L2" or "S" or "2" => "B",
            "C" or "L3" or "T" or "3" => "C",
            "N" or "E" or "0" or "G" or "R0" => "N",
            _ => null,
        };
        if (Name(phase) is { } p) return p;
        var m = Regex.Match(id, @"(?:^|[^A-Za-z])(?:I|U|V)?[ _\-]?(L[123]|[ABCRSTNE])(?:$|[^A-Za-z0-9])", RegexOptions.IgnoreCase);
        return m.Success ? Name(m.Groups[1].Value) ?? "" : "";
    }

    private sealed record Sample(long Stamp, double[] Analog, bool[] Digital);

    private static List<Sample> Ascii(byte[] dat, int analogs, int digitals)
    {
        var result = new List<Sample>();
        foreach (var raw in Encoding.ASCII.GetString(dat).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '\u001A') continue;
            var f = line.Split(',');
            if (f.Length < 2 + analogs + digitals) throw new FormatException(L($"Uzorak {result.Count + 1}: ima {f.Length} vrednosti, a treba {2 + analogs + digitals}."));
            var stamp = long.TryParse(f[1].Trim(), out var s) ? s : 0;
            var analog = new double[analogs];
            for (var i = 0; i < analogs; i++)
                // An empty value (or 99999) means that the sample is missing.
                analog[i] = double.TryParse(f[2 + i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v != 99999 ? v : double.NaN;
            var digital = new bool[digitals];
            for (var i = 0; i < digitals; i++) digital[i] = f[2 + analogs + i].Trim() == "1";
            result.Add(new(stamp, analog, digital));
        }
        return result;
    }

    private static List<Sample> Binary(byte[] dat, string format, int analogs, int digitals)
    {
        var size = format switch { "BINARY" => 2, "BINARY32" or "FLOAT32" => 4, _ => throw new FormatException(L($"Nepoznat oblik datoteke .dat: {format}.")) };
        var words = (digitals + 15) / 16;
        var record = 8 + analogs * size + words * 2;
        var result = new List<Sample>();
        for (var at = 0; at + record <= dat.Length; at += record)
        {
            var span = dat.AsSpan(at, record);
            var stamp = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
            var analog = new double[analogs];
            for (var i = 0; i < analogs; i++)
            {
                var v = span.Slice(8 + i * size, size);
                analog[i] = format switch
                {
                    "BINARY" => BinaryPrimitives.ReadInt16LittleEndian(v) is var x && x == short.MinValue ? double.NaN : x,
                    "BINARY32" => BinaryPrimitives.ReadInt32LittleEndian(v) is var y && y == int.MinValue ? double.NaN : y,
                    _ => BinaryPrimitives.ReadSingleLittleEndian(v),
                };
            }
            var digital = new bool[digitals];
            for (var i = 0; i < digitals; i++)
                digital[i] = (BinaryPrimitives.ReadUInt16LittleEndian(span[(8 + analogs * size + i / 16 * 2)..]) >> (i % 16) & 1) == 1;
            result.Add(new(stamp, analog, digital));
        }
        return result;
    }

    // ---- analysis ----------------------------------------------------------------------------------

    /// <summary>A phase is faulted when its current is at least this part of the largest one, and well above its load.</summary>
    public const double PhaseShare = 0.5;
    /// <summary>Earth is involved when the residual current is at least this part of the largest phase current.</summary>
    public const double EarthShare = 0.15;

    public static ComtradeAnalysis Analyse(ComtradeRecord record)
    {
        var currents = record.Analog.Where(c => c.Current).ToList();
        int[] phases = [.. new[] { "A", "B", "C" }.Select(p => currents.FirstOrDefault(c => c.Phase == p)?.Number - 1 ?? -1)];
        int? neutral = currents.FirstOrDefault(c => c.Phase == "N")?.Number - 1;
        int[] voltages = [.. new[] { "A", "B", "C" }.Select(p => record.Analog.FirstOrDefault(c => c.Voltage && c.Phase == p)?.Number - 1 ?? -1)];
        var n = record.Times.Length;
        var rate = n > 1 ? (n - 1) / (record.Times[^1] - record.Times[0]) : 0;
        var cycle = rate > 0 ? (int)Math.Round(rate / record.Frequency) : 0;
        var rms = record.Values.Select(v => Rms(v, Math.Max(cycle, 1))).ToArray();
        ComtradeAnalysis Fail(string why) => new(why, phases, neutral, voltages, 0, 0, "", false, null, 0, 0, 0, false, null, rms);
        if (phases.Any(p => p < 0)) return Fail(L("U zapisu nisu prepoznate struje sve tri faze (kanali sa jedinicom A i fazama A, B, C ili L1, L2, L3)."));
        if (cycle < 8) return Fail(L("Premalo uzoraka po periodi za analizu (treba bar 8)."));
        if (n < 3 * cycle) return Fail(L("Zapis je kraći od tri periode."));

        // Before the fault: the first full cycle. The fault: where the largest phase current is the largest.
        var pre = phases.Select(p => rms[p][cycle - 1]).ToArray();
        var peakAt = Enumerable.Range(cycle - 1, n - cycle + 1).MaxBy(i => phases.Max(p => rms[p][i]));
        var peak = phases.Select(p => rms[p][peakAt]).ToArray();
        var largest = peak.Max();
        if (largest < 1.5 * Math.Max(pre.Max(), 1e-9)) return Fail(L("Struja ne raste bar 1,5 puta u odnosu na početak zapisa, pa u njemu nema kratkog spoja."));
        var faulted = Enumerable.Range(0, 3).Where(i => peak[i] >= PhaseShare * largest && peak[i] >= 1.5 * pre[i]).ToList();
        var residual = new double[n];
        for (var i = 0; i < n; i++) residual[i] = neutral is { } nc ? record.Values[nc][i] : phases.Sum(p => record.Values[p][i]);
        var earth = Rms(residual, cycle)[peakAt] >= EarthShare * largest;

        // The mean square over a cycle grows in step with the part of the cycle that is in the fault, so it crosses
        // the middle of the two squares half a cycle after the current changes.
        var middle = Math.Sqrt((pre.Max() * pre.Max() + largest * largest) / 2);
        var max = Enumerable.Range(0, n).Select(i => faulted.Max(f => rms[phases[f]][i])).ToArray();
        var rise = Array.FindIndex(max, cycle - 1, v => v >= middle);
        var fall = Array.FindIndex(max, peakAt, v => v < middle);
        var half = 0.5 / record.Frequency;
        var from = record.Times[rise] - half;
        var cleared = fall >= 0;
        var duration = ((cleared ? record.Times[fall] : record.Times[^1] + half) - record.Times[rise]) * 1000;

        FaultType? type = faulted.Count switch { 3 => FaultType.ThreePhase, 2 => FaultType.TwoPhase, _ => null };
        var locate = faulted.Count == 2 ? faulted.Average(f => peak[f]) : largest;
        // The loop impedance, from one cycle in the middle of the fault, when the voltages are there.
        Complex? impedance = null;
        if (voltages.All(v => v >= 0) && faulted.Count > 0)
        {
            var end = Math.Min(n - 1, rise + cycle + cycle / 2);
            if (cleared) end = Math.Min(end, fall - 1);
            if (end - cycle + 1 > rise - cycle / 2)
            {
                Complex P(int channel) => Phasor(record.Values[channel], end, cycle);
                Complex? z = faulted.Count switch
                {
                    2 => (P(voltages[faulted[0]]) - P(voltages[faulted[1]])) / (P(phases[faulted[0]]) - P(phases[faulted[1]])),
                    _ => P(voltages[faulted[0]]) / P(phases[faulted[0]]),
                };
                if (z is { } value && double.IsFinite(value.Real) && double.IsFinite(value.Imaginary)) impedance = value;
            }
        }
        var names = string.Join(", ", faulted.Select(f => "ABC"[f].ToString()));
        return new(null, phases, neutral, voltages, pre.Max(), largest, names, earth, type, locate, from, duration, cleared, impedance, rms);
    }

    /// <summary>RMS over the cycle that ends at each sample; the first cycle repeats its first full value.</summary>
    private static double[] Rms(double[] v, int cycle)
    {
        var result = new double[v.Length];
        double sum = 0;
        for (var i = 0; i < v.Length; i++)
        {
            var x = double.IsFinite(v[i]) ? v[i] : 0;
            sum += x * x;
            if (i >= cycle) { var old = double.IsFinite(v[i - cycle]) ? v[i - cycle] : 0; sum -= old * old; }
            result[i] = Math.Sqrt(Math.Max(sum, 0) / cycle);
        }
        for (var i = 0; i < Math.Min(cycle - 1, v.Length); i++) result[i] = result[Math.Min(cycle - 1, v.Length - 1)];
        return result;
    }

    /// <summary>The fundamental over one cycle that ends at <paramref name="end"/>, in RMS.</summary>
    private static Complex Phasor(double[] v, int end, int cycle)
    {
        Complex sum = 0;
        for (var k = 0; k < cycle; k++)
        {
            var i = end - cycle + 1 + k;
            var x = double.IsFinite(v[i]) ? v[i] : 0;
            sum += x * Complex.FromPolarCoordinates(1, -2 * Math.PI * k / cycle);
        }
        return sum * Math.Sqrt(2) / cycle;
    }
}
