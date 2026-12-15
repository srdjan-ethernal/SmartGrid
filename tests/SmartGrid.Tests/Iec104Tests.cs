using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>The other end of the line is written byte by byte, so that an error in our own coder cannot hide.</summary>
[Collection(RealTime.Name)]
public sealed class Iec104Tests : IDisposable
{
    private static readonly LinkTimes Fast = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(600));

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));
    private Task _run = Task.CompletedTask;

    public Iec104Tests() => _listener.Start();

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _run.Wait(TimeSpan.FromSeconds(5));
    }

    private Iec104Master Master(params int[] stations) =>
        new("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, stations.Length == 0 ? [1] : stations, Fast);

    private async Task<NetworkStream> AcceptAsync(Iec104Master master)
    {
        if (_run.IsCompleted) _run = master.RunAsync(_stop.Token);
        return (await _listener.AcceptTcpClientAsync(_stop.Token)).GetStream();
    }

    private async Task<string> ReadAsync(Stream s)
    {
        var head = new byte[2];
        await s.ReadExactlyAsync(head, _stop.Token);
        var rest = new byte[head[1]];
        await s.ReadExactlyAsync(rest, _stop.Token);
        return Convert.ToHexString([.. head, .. rest]);
    }

    /// <summary>The next message with data, after answering line tests and skipping acknowledgements.</summary>
    private async Task<string> ReadDataAsync(Stream s)
    {
        while (true)
        {
            var frame = await ReadAsync(s);
            if (frame == "680443000000") await WriteAsync(s, "680483000000");
            else if ((Convert.FromHexString(frame)[2] & 1) == 0) return frame;
        }
    }

    private Task WriteAsync(Stream s, string hex) => s.WriteAsync(Convert.FromHexString(hex.Replace(" ", "")), _stop.Token).AsTask();

    /// <summary>Opens the transfer and answers the first interrogation.</summary>
    private async Task<NetworkStream> ConnectedAsync(Iec104Master master)
    {
        var s = await AcceptAsync(master);
        Assert.Equal("680407000000", await ReadAsync(s));
        await WriteAsync(s, "68040B000000");
        Assert.Equal("680E0000000064010600010000000014", await ReadDataAsync(s));
        await WriteAsync(s, "680E0000020064010700010000000014");
        await WriteAsync(s, "680E0200020064010A00010000000014");
        return s;
    }

    [Fact]
    public async Task Start_and_interrogation_are_coded_as_in_the_standard()
    {
        var master = Master();
        var connected = new TaskCompletionSource();
        master.StateChanged += (on, _) => { if (on) connected.TrySetResult(); };
        await ConnectedAsync(master);
        await connected.Task.WaitAsync(_stop.Token);
    }

    [Fact]
    public async Task Values_of_all_used_types_are_understood()
    {
        var master = Master();
        var readings = new List<(int Address, Reading Reading)>();
        var all = new TaskCompletionSource();
        master.Received += a => { lock (readings) { readings.AddRange(a.Objects.Select(o => (o.Address, Reading.From(a.Type, o.Data)!.Value))); if (readings.Count == 8) all.TrySetResult(); } };
        var s = await ConnectedAsync(master);
        await WriteAsync(s, "680F 0400 0200 01 82 1400 0100 640000 01 00");        // sequence: 100 on, 101 off
        await WriteAsync(s, "6816 0600 0200 03 03 1400 0100 C80000 02 C90000 01 CA0000 03"); // closed, open, fault
        await WriteAsync(s, "6812 0800 0200 0D 01 0300 0100 881300 00003841 00"); // 11.5
        await WriteAsync(s, "6810 0A00 0200 0B 01 0300 0100 010000 18FC 00"); // −1000 scaled
        await WriteAsync(s, "6815 0C00 0200 1E 01 0300 0100 020000 01 D430 1E 11 0F 01 1A"); // 15.01.2026 17:30:12.500
        await all.Task.WaitAsync(_stop.Token);

        Assert.Equal([(100, 1.0), (101, 0.0), (200, 1.0), (201, 0.0), (202, 0.0), (5000, 11.5), (1, -1000.0), (2, 1.0)], readings.Select(r => (r.Address, r.Reading.Value)));
        Assert.Equal([202], readings.Where(r => !r.Reading.Good).Select(r => r.Address));
        Assert.Equal(new DateTime(2026, 1, 15, 17, 30, 12, 500), readings[^1].Reading.DeviceTime);
    }

    [Theory]
    [InlineData(3, "82", false)]          // closed, invalid
    [InlineData(3, "00", false)]          // between positions
    [InlineData(3, "42", false)]          // closed, not topical
    [InlineData(1, "11", false)]          // on, blocked
    [InlineData(13, "0000C07F00", false)] // not a number
    [InlineData(13, "0000803F01", false)] // overflow
    [InlineData(13, "0000803F00", true)]
    public void Doubtful_values_are_marked(byte type, string data, bool good) =>
        Assert.Equal(good, Reading.From(type, Convert.FromHexString(data))!.Value.Good);

    [Fact]
    public async Task Command_is_selected_first_and_then_executed()
    {
        var master = Master();
        var s = await ConnectedAsync(master);
        var reply = master.CommandAsync(new CommandPoint(1, 3000, Double: true, Select: true), close: true, _stop.Token);
        Assert.Equal("2E010600" + "0100" + "B80B00" + "82", (await ReadDataAsync(s))[12..]);
        await WriteAsync(s, "680E 0400 0400 2E 01 0700 0100 B80B00 82");
        Assert.Equal("2E010600" + "0100" + "B80B00" + "02", (await ReadDataAsync(s))[12..]);
        Assert.False(reply.IsCompleted);
        await WriteAsync(s, "680E 0600 0600 2E 01 0700 0100 B80B00 02");
        Assert.Equal(CommandOutcome.Accepted, (await reply).Outcome);
    }

    [Fact]
    public async Task Refused_selection_never_becomes_a_command()
    {
        var master = Master();
        var s = await ConnectedAsync(master);
        var reply = master.CommandAsync(new CommandPoint(1, 3000, Double: false, Select: true), close: false, _stop.Token);
        Assert.Equal("2D010600" + "0100" + "B80B00" + "80", (await ReadDataAsync(s))[12..]);
        await WriteAsync(s, "680E 0400 0400 2D 01 4700 0100 B80B00 80");
        Assert.Equal(CommandOutcome.Rejected, (await reply).Outcome);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadDataAsync(s).WaitAsync(TimeSpan.FromMilliseconds(400)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Command_without_an_answer_has_an_unknown_result_and_is_not_repeated(bool cut)
    {
        var master = Master();
        var s = await ConnectedAsync(master);
        var reply = master.CommandAsync(new CommandPoint(1, 3000, Double: true, Select: false), close: true, _stop.Token);
        Assert.StartsWith("2E", (await ReadDataAsync(s))[12..]);
        if (cut) s.Dispose();
        Assert.Equal(CommandOutcome.Unknown, (await reply).Outcome);

        // On the new connection there is only the interrogation.
        if (!cut) s.Dispose();
        s = await AcceptAsync(master);
        await ReadAsync(s);
        await WriteAsync(s, "68040B000000");
        Assert.StartsWith("6401", (await ReadDataAsync(s))[12..]);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadDataAsync(s).WaitAsync(TimeSpan.FromMilliseconds(400)));
    }

    [Fact]
    public async Task Command_without_a_connection_is_rejected()
    {
        Assert.Equal(CommandOutcome.Rejected, (await Master().CommandAsync(new CommandPoint(1, 1, true, false), true, _stop.Token)).Outcome);
    }

    [Fact]
    public async Task Received_messages_are_acknowledged_after_eight_or_after_a_while()
    {
        var s = await ConnectedAsync(Master());
        for (var i = 2; i < 8; i++) await WriteAsync(s, $"680E {2 * i:X2}00 0200 01 01 0300 0100 640000 01");
        Assert.Equal("680401001000", await ReadAsync(s));
        await WriteAsync(s, "680E 1000 0200 01 01 0300 0100 640000 00");
        Assert.Equal("680401001200", await ReadAsync(s));
    }

    [Fact]
    public async Task Silent_line_is_tested_and_a_dead_one_is_closed()
    {
        var master = Master();
        var lost = new TaskCompletionSource<string?>();
        master.StateChanged += (on, reason) => { if (!on) lost.TrySetResult(reason); };
        var s = await ConnectedAsync(master);
        string frame;
        do frame = await ReadAsync(s); while (frame.StartsWith("680401"));
        Assert.Equal("680443000000", frame);
        Assert.NotNull(await lost.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("680E 0800 0200 01 01 0300 0100 640000 01")] // a message is missing
    [InlineData("474554202F20485454502F312E310D0A")]         // something else on that port
    [InlineData("680E 0400 0200 01 05 0300 0100 640000 01")] // says five objects, has one
    [InlineData("6804 0100 2000")]                           // confirms what was never sent
    public async Task Wrong_message_closes_the_connection(string hex)
    {
        var master = Master();
        var lost = new TaskCompletionSource();
        master.StateChanged += (on, _) => { if (!on) lost.TrySetResult(); };
        var s = await ConnectedAsync(master);
        await WriteAsync(s, hex);
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        (await AcceptAsync(master)).Dispose();
    }

    [Fact]
    public async Task No_more_than_twelve_messages_wait_for_an_acknowledgement()
    {
        using var client = new TcpClient();
        var accept = _listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port);
        using var server = await accept;
        var link = new Iec104Link(server.GetStream(), Fast with { Confirm = TimeSpan.FromSeconds(10), Idle = TimeSpan.FromSeconds(10) });
        _run = link.RunAsync(_ => ValueTask.CompletedTask, _stop.Token).ContinueWith(_ => { });
        var s = client.GetStream();
        await WriteAsync(s, "680407000000");
        Assert.Equal("68040B000000", await ReadAsync(s));

        var message = new Asdu(AsduType.SinglePoint, Cause.Spontaneous, 1, [new(100, [1])]);
        var sending = Task.Run(async () => { for (var i = 0; i < 13; i++) await link.SendAsync(message, _stop.Token); });
        for (var i = 0; i < 12; i++) Assert.Equal($"680E{2 * i:X2}000000", (await ReadAsync(s))[..12]);
        await Task.Delay(200);
        Assert.False(sending.IsCompleted);
        await WriteAsync(s, "680401000600");
        await sending.WaitAsync(_stop.Token);
    }

    [Fact]
    public void Coding_and_decoding_agree_for_large_addresses()
    {
        var data = new byte[5];
        BinaryPrimitives.WriteSingleLittleEndian(data, 12.5f);
        var asdu = new Asdu(AsduType.FloatValue, Cause.Spontaneous, 0x1234, [new(0xABCDEF, data), new(3, data)], Negative: true);
        var back = Asdu.Decode(asdu.Encode());
        Assert.Equal((asdu.Type, asdu.Cause, asdu.Station, asdu.Negative), (back.Type, back.Cause, back.Station, back.Negative));
        Assert.Equal([0xABCDEF, 3], back.Objects.Select(o => o.Address));
        Assert.Equal(data, back.Objects[0].Data);
    }
}
