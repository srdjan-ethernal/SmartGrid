using System.Collections.Concurrent;
using System.Diagnostics;
using SmartGrid.Scada;
using Xunit.Abstractions;

namespace SmartGrid.Tests;

/// <summary>
/// Many IEC 61850 devices at once, each with one report control block, as one regional node of EDS would have them. By default
/// a few hundred, so that the usual run stays short; SMARTGRID_REPORT_LOAD=8000 measures a node of the largest region.
/// The devices are one test server in the same process, so the numbers are on the safe side.
/// </summary>
[Collection(RealTime.Name)]
public class ReportLoadTests(ITestOutputHelper output)
{
    private const int PointsPerDevice = 4, Rounds = 5;

    [Fact]
    public async Task Reports_from_many_devices_reach_the_system_in_time()
    {
        var devices = int.TryParse(Environment.GetEnvironmentVariable("SMARTGRID_REPORT_LOAD"), out var n) && n > 0 ? n : 300;
        await using var server = new MmsTestServer();
        server.Values[("LD0", "LLN0$BR$brcbA$DatSet")] = Ber.Text(MmsData.Visible, "LD0/LLN0$Events");
        server.Values[("LD0", "LLN0$BR$brcbA$RptID")] = Ber.Text(MmsData.Visible, "rptA");
        server.Values[("LD0", "LLN0$BR$brcbA$RptEna")] = Ber.Tlv(MmsData.Boolean, [0]);
        for (var p = 1; p <= PointsPerDevice; p++) server.SetFloat("LD0", $"MMXU{p}$MX$TotW$mag$f", 0);
        server.Written = (_, _, _) => null;
        (string, string)[] members = [.. Enumerable.Range(1, PointsPerDevice).Select(p => ("LD0", $"MMXU{p}$MX$TotW"))];
        server.Other = pdu =>
        {
            var service = pdu.Children().Skip(1).First();
            if (service.Tag == MmsNames.Service) return MmsNames.Answer(["LLN0$BR$brcbA", .. members.Select(m => m.Item2)], false);
            if (service.Tag == MmsReports.GetVariableListAttributes) return MmsReports.ListAttributesAnswer(members);
            return null;
        };

        Iec61850Point[] points = [.. Enumerable.Range(1, PointsPerDevice).Select(p => new Iec61850Point(1, p, $"LD0/MMXU{p}.TotW.mag.f", true, false))];
        var latest = new ConcurrentDictionary<(int Device, int Address), double>();
        var masters = Enumerable.Range(0, devices).Select(d =>
        {
            var master = new Iec61850Master("127.0.0.1", server.Port, points);
            master.Received += (p, r) => latest[(d, p.Address)] = r.Value;
            return master;
        }).ToList();
        var memoryBefore = Memory();
        using var stop = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var runs = masters.Select(m => Task.Run(() => m.RunAsync(stop.Token))).ToList();
        try
        {
            await Until(() => masters.All(m => m.Reporting.Controls == 1), TimeSpan.FromSeconds(30 + devices / 50.0), "svi izveštaji uključeni");
            var setUp = clock.Elapsed;
            var memory = (Memory() - memoryBefore) / (double)devices;

            var times = new List<TimeSpan>();
            for (var round = 1; round <= Rounds; round++)
            {
                var value = round * 10.0;
                var power = new byte[5];
                power[0] = 8;
                System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(power.AsSpan(1), (float)value);
                var data = Ber.Tlv(MmsData.Structure, Ber.Tlv(MmsData.Structure, Ber.Tlv(MmsData.Float, power)));
                var report = MmsReports.Report("rptA", "LD0/LLN0$Events", PointsPerDevice, [.. Enumerable.Range(0, PointsPerDevice).Select(m => (m, data))]);
                var started = Stopwatch.StartNew();
                await server.PushAllAsync(() => report);
                await Until(() => latest.Count(x => x.Value == value) == devices * PointsPerDevice, TimeSpan.FromSeconds(60), $"krug {round}");
                times.Add(started.Elapsed);
            }
            var slowest = times.Max();
            var perSecond = devices * PointsPerDevice / times.Average(t => t.TotalSeconds);
            output.WriteLine($"Uređaja: {devices}, signala: {devices * PointsPerDevice}");
            output.WriteLine($"Veza i uključivanje izveštaja: {setUp.TotalSeconds:0.0} s");
            output.WriteLine($"Memorija po uređaju (sa probnim uređajem u istom procesu): {memory / 1024:0} KB");
            output.WriteLine($"Krug (svi uređaji javljaju promenu odjednom): prosečno {times.Average(t => t.TotalMilliseconds):0} ms, najduže {slowest.TotalMilliseconds:0} ms");
            output.WriteLine($"Primljenih vrednosti u sekundi: {perSecond:N0}");
            // A change everywhere at once, as after a storm, still arrives within the poll of the old way.
            Assert.True(slowest < TimeSpan.FromSeconds(Math.Max(2, devices / 1000.0)), $"Krug je trajao {slowest.TotalMilliseconds:0} ms.");
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(runs);
        }
    }

    private static long Memory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var self = Process.GetCurrentProcess();
        return self.PrivateMemorySize64;
    }

    private static async Task Until(Func<bool> condition, TimeSpan time, string what)
    {
        for (var end = DateTime.UtcNow + time; DateTime.UtcNow < end; await Task.Delay(20))
            if (condition()) return;
        Assert.Fail($"Nije dočekano: {what}");
    }
}
