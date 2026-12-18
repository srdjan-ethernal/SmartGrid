using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

/// <summary>An outage played back on the map, moment by moment.</summary>
public sealed class OutageReplayTests
{
    private static readonly DateTime Start = new(2026, 12, 10, 10, 0, 0);

    private static OutageRow Outage() => new()
    {
        Id = 7, StartedAt = Start, EndedAt = Start.AddMinutes(50), Feeder = "Izvod 1", Device = "Z12-P", Section = "Z13-Z14",
        Stations =
        [
            new() { Station = "Z13", Customers = 100, From = Start, To = Start.AddMinutes(10), Position = 0 },
            new() { Station = "Z14", Customers = 40, From = Start, To = Start.AddMinutes(50), Position = 1 },
            new() { Station = "Z15", Customers = 60, From = Start, To = Start.AddMinutes(10), Position = 2 },
            // Z15 went dark again while the crew was switching.
            new() { Station = "Z15", Customers = 60, From = Start.AddMinutes(20), To = Start.AddMinutes(25), Position = 3 },
        ],
    };

    [Fact]
    public void Every_change_of_supply_has_a_frame_with_who_was_dark()
    {
        var replay = OutageReplay.Create(Outage(), [], Start.AddHours(2));

        Assert.Equal([0, 10, 20, 25, 50], replay.Frames.Select(f => (int)(f.Time - Start).TotalMinutes));
        Assert.Equal([200, 40, 100, 40, 0], replay.Frames.Select(f => f.Customers));
        Assert.Equal(["Z14", "Z15"], replay.Frames[2].Dark.Order());
        Assert.Equal(["Z13", "Z14", "Z15"], replay.Stations);
        Assert.Equal(1, replay.At(Start.AddMinutes(15)));
        Assert.Equal(4, replay.At(Start.AddDays(1)));
    }

    [Fact]
    public void The_journal_adds_its_moments_and_every_entry_is_shown_once()
    {
        ReplayEntry[] entries =
        [
            new(Start.AddMinutes(-1), "Zaštita", "Isključio Z12-P", Alarm: true),
            new(Start.AddMinutes(5), "Nalog 3", "Ekipa krenula"),
            new(Start.AddMinutes(10), "Dispečer", "Uključen Z13-S"),
            new(Start.AddMinutes(52), "Nalog 3", "Završeno"),
        ];
        var replay = OutageReplay.Create(Outage(), entries, Start.AddHours(2));

        Assert.Equal([0, 5, 10, 20, 25, 50], replay.Frames.Select(f => (int)(f.Time - Start).TotalMinutes));
        Assert.Equal(["Isključio Z12-P"], replay.Frames[0].Happened.Select(e => e.Text));
        Assert.Equal(["Ekipa krenula"], replay.Frames[1].Happened.Select(e => e.Text));
        Assert.Equal(["Završeno"], replay.Frames[^1].Happened.Select(e => e.Text));
        Assert.Equal(entries, replay.Frames.SelectMany(f => f.Happened));
    }

    [Fact]
    public void A_running_outage_ends_now_and_a_busy_journal_does_not_make_endless_frames()
    {
        var outage = Outage();
        outage.EndedAt = null;
        outage.Stations[1].To = null;
        var now = Start.AddHours(10);
        var busy = Enumerable.Range(1, 2000).Select(i => new ReplayEntry(Start.AddSeconds(i * 15), "SCADA", $"Merenje {i}")).ToList();
        var replay = OutageReplay.Create(outage, busy, now);

        Assert.Equal(now, replay.Frames[^1].Time);
        Assert.Equal(["Z14"], replay.Frames[^1].Dark);
        Assert.InRange(replay.Frames.Count, 5, OutageReplay.MaxFrames + 5);
        Assert.Equal(busy.Count, replay.Frames.Sum(f => f.Happened.Count));
    }

    [Theory]
    [InlineData("Prekid 7 je završen", true)]
    [InlineData("Isključio Z12-P zbog kvara", true)]
    [InlineData("Uključen Z15", true)]
    [InlineData("Uključen Z150", false)]
    [InlineData("Na deonici Z13-Z14 nađen kvar", true)]
    [InlineData("Prekid 71 je završen", false)]
    [InlineData("Merenje napona na Z11", false)]
    public void Only_journal_entries_about_the_outage_are_taken(string text, bool about) =>
        Assert.Equal(about, OutageReplay.About(Outage(), text));
}
