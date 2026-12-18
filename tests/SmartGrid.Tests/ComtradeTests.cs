using System.Globalization;
using System.Numerics;
using System.Text;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

public class ComtradeTests
{
    private const double Hz = 50, Rate = 1000;
    private static readonly Complex Loop = new(1.2, 2.5);

    /// <summary>
    /// 0.3 s of a 10 kV feeder: 100 A of load, then from 0.1 s for <paramref name="faultS"/> a fault of the given phases with
    /// <paramref name="faultA"/>, the voltages of the faulted phases following the loop impedance <see cref="Loop"/>.
    /// </summary>
    private static (double[] Ia, double[] Ib, double[] Ic, double[] In, double[] Va, double[] Vb, double[] Vc) Wave(string faulted, double faultA = 2000, double faultS = 0.08)
    {
        var n = (int)(0.3 * Rate);
        var w = new double[7][];
        for (var k = 0; k < 7; k++) w[k] = new double[n];
        var phase = new[] { 0.0, -2 * Math.PI / 3, 2 * Math.PI / 3 };
        var volts = 10_000 / Math.Sqrt(3);
        for (var i = 0; i < n; i++)
        {
            var t = i / Rate;
            var during = t >= 0.1 && t < 0.1 + faultS;
            var currents = new Complex[3];
            var voltages = new Complex[3];
            for (var p = 0; p < 3; p++)
            {
                currents[p] = Complex.FromPolarCoordinates(100, phase[p] - 0.3);
                voltages[p] = Complex.FromPolarCoordinates(volts, phase[p]);
            }
            if (during)
            {
                var at = faulted.Select(c => c - 'A').ToArray();
                if (at.Length == 2)
                {
                    var i2 = Complex.FromPolarCoordinates(faultA, phase[at[0]] - Math.PI / 2);
                    (currents[at[0]], currents[at[1]]) = (i2, -i2);
                    var middle = (voltages[at[0]] + voltages[at[1]]) / 2;
                    (voltages[at[0]], voltages[at[1]]) = (middle + Loop * i2, middle - Loop * i2);
                }
                else foreach (var p in at)
                {
                    currents[p] = Complex.FromPolarCoordinates(faultA, phase[p] - 1.2);
                    voltages[p] = Loop * currents[p];
                }
            }
            for (var p = 0; p < 3; p++)
            {
                w[p][i] = Math.Sqrt(2) * currents[p].Magnitude * Math.Cos(2 * Math.PI * Hz * t + currents[p].Phase);
                w[4 + p][i] = Math.Sqrt(2) * voltages[p].Magnitude * Math.Cos(2 * Math.PI * Hz * t + voltages[p].Phase);
            }
            w[3][i] = w[0][i] + w[1][i] + w[2][i];
        }
        return (w[0], w[1], w[2], w[3], w[4], w[5], w[6]);
    }

    internal static string Cfg(int samples, string format = "ASCII", double scaleA = 0.1, double scaleV = 1, string revision = "1999") => string.Join("\r\n",
    [
        $"TS 35/10 Zapad,REL_Z1,{revision}",
        "8,7A,1D",
        $"1,IL1,L1,Z1,A,{F(scaleA)},0,0,-32767,32767,400,1,P",
        $"2,IL2,L2,Z1,A,{F(scaleA)},0,0,-32767,32767,400,1,P",
        $"3,IL3,L3,Z1,A,{F(scaleA)},0,0,-32767,32767,400,1,P",
        $"4,IN,N,Z1,A,{F(scaleA)},0,0,-32767,32767,400,1,P",
        $"5,UL1,A,Z1,kV,{F(scaleV / 1000)},0,0,-32767,32767,10000,100,P",
        $"6,UL2,B,Z1,kV,{F(scaleV / 1000)},0,0,-32767,32767,10000,100,P",
        $"7,UL3,C,Z1,kV,{F(scaleV / 1000)},0,0,-32767,32767,10000,100,P",
        "1,Trip,,Z1,0",
        "50",
        "1",
        $"{F(Rate)},{samples}",
        "18/12/2026,21:15:00.000000",
        "18/12/2026,21:15:00.100000",
        format,
        "1",
    ]) + "\r\n";

    private static string F(double v) => v.ToString(CultureInfo.InvariantCulture);

    internal static double[][] Channels(string faulted, double faultA = 2000)
    {
        var w = Wave(faulted, faultA);
        return [w.Ia, w.Ib, w.Ic, w.In, w.Va, w.Vb, w.Vc];
    }

    internal static byte[] AsciiDat(double[][] c, double scaleA = 0.1, double scaleV = 1)
    {
        var text = new StringBuilder();
        for (var i = 0; i < c[0].Length; i++)
        {
            text.Append(i + 1).Append(',').Append(i * 1000);
            for (var k = 0; k < 7; k++) text.Append(',').Append(Math.Round(c[k][i] / (k < 4 ? scaleA : scaleV)).ToString(CultureInfo.InvariantCulture));
            text.Append(',').Append(i >= 160 ? 1 : 0).Append("\r\n");
        }
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    private static byte[] BinaryDat(double[][] c, double scaleA, double scaleV)
    {
        var data = new MemoryStream();
        var w = new BinaryWriter(data);
        for (var i = 0; i < c[0].Length; i++)
        {
            w.Write((uint)(i + 1));
            w.Write((uint)(i * 1000));
            for (var k = 0; k < 7; k++) w.Write((short)Math.Round(c[k][i] / (k < 4 ? scaleA : scaleV)));
            w.Write((ushort)(i >= 160 ? 1 : 0));
        }
        return data.ToArray();
    }

    [Fact]
    public void Two_phase_fault_gives_phases_duration_current_and_loop_impedance()
    {
        var c = Channels("BC");
        var record = Comtrade.Read(Cfg(c[0].Length), AsciiDat(c));
        Assert.Equal(("TS 35/10 Zapad", "REL_Z1", 1999), (record.Station, record.Device, record.Revision));
        Assert.Equal(new DateTime(2026, 12, 18, 21, 15, 0, 100), record.Trigger);
        Assert.Equal(["A", "B", "C", "N", "A", "B", "C"], record.Analog.Select(a => a.Phase));
        Assert.Equal(0.299, record.Times[^1], 6);
        Assert.InRange(record.Values[1][120] - Math.Sqrt(2) * 2000 * Math.Cos(2 * Math.PI * 50 * 0.12 - 2 * Math.PI / 3 - Math.PI / 2), -0.06, 0.06);
        Assert.False(record.States[0][100]);
        Assert.True(record.States[0][200]);

        var a = Comtrade.Analyse(record);
        Assert.Null(a.Problem);
        Assert.Equal(("B, C", false, FaultType.TwoPhase), (a.Phases, a.Earth, a.Type));
        Assert.Equal("dvopolni", a.Kind);
        Assert.Equal(2000, a.FaultA, 0);
        Assert.Equal(2000, a.LocateA, 0);
        Assert.Equal(100, a.PreFaultA, 0);
        Assert.Equal(0.1, a.FromS, 2);
        Assert.InRange(a.DurationMs, 78, 82); // one sample is 1 ms
        Assert.True(a.Cleared);
        Assert.Equal(Loop.Real, a.ImpedanceOhm!.Value.Real, 1); // (Ub - Uc) / (Ib - Ic) is the impedance of one phase
        Assert.Equal(Loop.Imaginary, a.ImpedanceOhm.Value.Imaginary, 1);
    }

    [Fact]
    public void Binary_and_combined_files_read_the_same()
    {
        var c = Channels("ABC", 3000);
        var ascii = Comtrade.Read(Cfg(c[0].Length, scaleA: 0.2, scaleV: 1), AsciiDat(c, 0.2, 1));
        var binary = Comtrade.Read(Cfg(c[0].Length, "BINARY", 0.2, 1), BinaryDat(c, 0.2, 1));
        Assert.Equal(ascii.Values[2], binary.Values[2]);
        Assert.Equal(ascii.States[0], binary.States[0]);
        var a = Comtrade.Analyse(binary);
        Assert.Equal(("A, B, C", FaultType.ThreePhase, "tropolni"), (a.Phases, a.Type, a.Kind));
        Assert.InRange(a.LocateA, 2990, 3010);

        var cff = Encoding.Latin1.GetBytes("--- file type: CFG ---\r\n" + Cfg(c[0].Length, "BINARY", 0.2, 1) + "--- file type: INF ---\r\n\r\n--- file type: HDR ---\r\n\r\n"
            + $"--- file type: DAT BINARY: {BinaryDat(c, 0.2, 1).Length} ---\r\n").Concat(BinaryDat(c, 0.2, 1)).ToArray();
        var combined = Comtrade.ReadCombined(cff);
        Assert.Equal(binary.Values[1], combined.Values[1]);
    }

    [Fact]
    public void One_phase_with_earth_is_found_but_not_located_by_current()
    {
        var c = Channels("A", 1500);
        var a = Comtrade.Analyse(Comtrade.Read(Cfg(c[0].Length), AsciiDat(c)));
        Assert.Equal(("A", true, (FaultType?)null), (a.Phases, a.Earth, a.Type));
        Assert.Equal("jednopolni sa zemljom", a.Kind);
    }

    [Fact]
    public void A_recording_without_a_fault_or_without_three_currents_says_so()
    {
        var c = Channels("BC", faultA: 120);
        Assert.Contains("nema kratkog spoja", Comtrade.Analyse(Comtrade.Read(Cfg(c[0].Length), AsciiDat(c))).Problem);
        var cfg = Cfg(c[0].Length).Replace("3,IL3,L3,Z1,A", "3,IL3,L3,Z1,V");
        Assert.Contains("tri faze", Comtrade.Analyse(Comtrade.Read(cfg, AsciiDat(c))).Problem);
        Assert.Throws<FormatException>(() => Comtrade.Read("x", []));
        Assert.Throws<FormatException>(() => Comtrade.Read(Cfg(10), Encoding.ASCII.GetBytes("1,0,5\r\n")));
    }

    [Fact]
    public void Secondary_values_and_1991_dates_are_turned_into_primary()
    {
        var c = Channels("BC");
        var secondary = Cfg(c[0].Length, revision: "1991").Replace("18/12/2026", "12/18/26")
            .Replace("1,IL1,L1,Z1,A,0.1,0,0,-32767,32767,400,1,P", "1,IL1,L1,Z1,A,0.00025,0,0,-32767,32767,400,1,S");
        var record = Comtrade.Read(secondary, AsciiDat(c));
        Assert.Equal(new DateTime(2026, 12, 18, 21, 15, 0), record.Start);
        Assert.Equal(record.Values[1].Length, record.Values[0].Length);
        var plain = Comtrade.Read(Cfg(c[0].Length), AsciiDat(c));
        Assert.Equal(plain.Values[0][50], record.Values[0][50], 6);
    }
}
