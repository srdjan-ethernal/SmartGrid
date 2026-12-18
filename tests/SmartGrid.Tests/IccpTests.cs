using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

[Collection(RealTime.Name)]
public class IccpTests
{
    private static readonly GridModel Sample = SampleGrid.Create();

    private static byte[] Real(float value) => Ber.Tlv(MmsData.Float, [8, .. BitConverter.GetBytes(value).Reverse()]);
    private static byte[] Flags(byte flags) => Ber.Tlv(MmsData.BitString, [0x00, flags]);
    private static byte[] Gmt(DateTime at) => Ber.Integer(MmsData.Integer, (long)(at.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds);

    [Fact]
    public void Names_are_of_the_bilateral_table_or_of_every_partner()
    {
        Assert.Equal(("BLT_EDS", "TS110_Beograd5_P"), Tase2Reference.Name("BLT_EDS/TS110_Beograd5_P"));
        Assert.Equal(((string?)null, "Frekvencija"), Tase2Reference.Name("Frekvencija"));
        Assert.Null(Tase2Reference.Problem("BLT_EDS/TS110_Beograd5_P"));
        Assert.NotNull(Tase2Reference.Problem(null));
        Assert.NotNull(Tase2Reference.Problem("a/b/c"));
        Assert.NotNull(Tase2Reference.Problem("BLT/1abc"));
        Assert.NotNull(Tase2Reference.Problem("BLT/ima razmak"));
        Assert.NotNull(Tase2Reference.Problem("BLT/" + new string('x', 33)));
    }

    [Fact]
    public void Indication_points_give_value_state_quality_and_time()
    {
        var at = new DateTime(2026, 12, 18, 21, 30, 0, DateTimeKind.Local);
        MmsData Read(byte[] bytes) => MmsData.Parse(Ber.Read(bytes));
        Assert.Equal((112.5, true), Pair(Tase2Data.Reading(Read(Real(112.5f)), measured: true)));
        var realQTime = Tase2Data.Reading(Read(Ber.Tlv(MmsData.Structure, Real(37.25f), Gmt(at), Flags(Tase2Data.ValueFlags()))), true)!.Value;
        Assert.Equal((37.25, true, at), (realQTime.Value, realQTime.Good, realQTime.DeviceTime!.Value));
        Assert.False(Tase2Data.Reading(Read(Ber.Tlv(MmsData.Structure, Real(37.25f), Flags(Tase2Data.ValueFlags(valid: false)))), true)!.Value.Good);
        Assert.Equal((4.0, true), Pair(Tase2Data.Reading(Read(Ber.Integer(MmsData.Integer, 4)), true)));

        Assert.Equal((1.0, true), Pair(Tase2Data.Reading(Read(Flags(Tase2Data.StateFlags(closed: true))), measured: false)));
        Assert.Equal((0.0, true), Pair(Tase2Data.Reading(Read(Flags(Tase2Data.StateFlags(closed: false))), false)));
        Assert.False(Tase2Data.Reading(Read(Flags(Tase2Data.StateFlags(true, valid: false))), false)!.Value.Good);
        Assert.False(Tase2Data.Reading(Read(Flags(0b11 << 6)), false)!.Value.Good); // state invalid
        var stateTime = Tase2Data.Reading(Read(Ber.Tlv(MmsData.Structure, Gmt(at), Flags(Tase2Data.StateFlags(true)))), false)!.Value;
        Assert.Equal((1.0, at), (stateTime.Value, stateTime.DeviceTime!.Value));
        Assert.Null(Tase2Data.Reading(Read(Ber.Text(MmsData.Visible, "x")), true));
    }

    private static (double, bool) Pair(Reading? r) => (r!.Value.Value, r.Value.Good);

    [Fact]
    public async Task Master_reads_the_values_of_the_control_centre_and_never_commands()
    {
        await using var server = new MmsTestServer();
        server.Values[("BLT_EDS", "TS110_Bg5_P")] = Ber.Tlv(MmsData.Structure, Real(42.5f), Gmt(DateTime.Now), Flags(Tase2Data.ValueFlags()));
        server.Values[("", "Frekvencija")] = Real(49.98f);
        server.Values[("BLT_EDS", "DV110_Bg5_Bg8")] = Flags(Tase2Data.StateFlags(closed: true));
        Iec61850Point[] points =
        [
            new(1, 1, "BLT_EDS/TS110_Bg5_P", true, false),
            new(1, 2, "Frekvencija", true, false),
            new(1, 3, "BLT_EDS/DV110_Bg5_Bg8", false, false),
        ];
        var master = new Iec61850Master("127.0.0.1", server.Port, points, tase2: true);
        var received = new System.Collections.Concurrent.ConcurrentDictionary<int, Reading>();
        master.Received += (p, r) => received[p.Address] = r;
        using var stop = new CancellationTokenSource();
        var run = master.RunAsync(stop.Token);
        try
        {
            for (var end = DateTime.UtcNow.AddSeconds(10); received.Count < 3 && DateTime.UtcNow < end;) await Task.Delay(30);
            Assert.Equal(42.5, received[1].Value);
            Assert.Equal(49.98, received[2].Value, 2);
            Assert.Equal((1.0, true), (received[3].Value, received[3].Good));
            Assert.Contains(server.Reads, r => r == ("", "Frekvencija"));
            var command = await master.CommandAsync(new CommandPoint(1, 3, true, false), close: false, CancellationToken.None);
            Assert.Equal(CommandOutcome.Rejected, command.Outcome);
            Assert.Empty(server.Writes);
        }
        finally
        {
            await stop.CancelAsync();
            await run;
        }
    }

    [Fact]
    public void A_command_or_a_bad_name_on_an_iccp_connection_is_refused()
    {
        var proposed = ScadaConfig.Propose(Sample);
        var voltage = proposed.Signals.First(s => s.Kind == SignalKind.Voltage);
        var command = proposed.Signals.First(s => s.Kind == SignalKind.Command);
        ScadaConfig With(params ScadaSignal[] signals) => proposed with { Connections = [new("EMS", "127.0.0.1", 102, 0, FieldProtocol.Iccp)], Signals = signals };
        Assert.DoesNotContain(FieldMap.Create(With(voltage with { Connection = "EMS", Station = 1, Address = 1, Reference = "BLT_EDS/U_" + voltage.Element.Replace("-", "_") }), Sample, trial: false).Problems,
            p => p.Error && p.Text.Contains("ICCP"));
        Assert.Contains(FieldMap.Create(With(command with { Connection = "EMS", Station = 1, Address = 2, Reference = "BLT/X" }), Sample, trial: false).Problems,
            p => p.Error && p.Text.Contains("samo prima vrednosti"));
        Assert.Contains(FieldMap.Create(With(voltage with { Connection = "EMS", Station = 1, Address = 1, Reference = "a b" }), Sample, trial: false).Problems,
            p => p.Error && p.Text.Contains("ICCP"));
    }
}
