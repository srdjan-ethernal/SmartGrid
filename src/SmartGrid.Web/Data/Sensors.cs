using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum SensorKind { TransformerTemperature, Door, FaultIndicator, Voltage, Current, Other }

/// <summary>A small sensor in a station that publishes over MQTT, with its last value.</summary>
public sealed class SensorRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Station { get; set; } = "";
    public SensorKind Kind { get; set; }
    public string Name { get; set; } = "";
    /// <summary>How often it publishes. Three intervals of silence and it is reported.</summary>
    public int IntervalMinutes { get; set; } = 15;
    /// <summary>Instead of the usual limits of the kind.</summary>
    public double? WarnAbove { get; set; }
    public double? AlarmAbove { get; set; }
    public double? LastValue { get; set; }
    public string? LastText { get; set; }
    public DateTime? LastAt { get; set; }
}

/// <param name="At">UTC.</param>
public sealed record SensorReading(double? Value, string Text, DateTime At);

/// <param name="Alarm">Null when all is well.</param>
public sealed record SensorState(SensorRow Sensor, SensorReading? Reading, string Status, Severity? Alarm);

/// <summary>How the payload of a sensor is read, and when its value is an alarm.</summary>
public static class SensorRules
{
    public const double TemperatureWarn = 85, TemperatureAlarm = 100, VoltageLow = 207, VoltageHigh = 253;
    public const int SilentIntervals = 3;

    public static string Text(SensorKind kind) => kind switch
    {
        SensorKind.TransformerTemperature => "temperatura transformatora",
        SensorKind.Door => "vrata",
        SensorKind.FaultIndicator => "indikator kvara",
        SensorKind.Voltage => "napon 0,4 kV",
        SensorKind.Current => "struja",
        _ => "drugo",
    };

    public static string Unit(SensorKind kind) => kind switch
    {
        SensorKind.TransformerTemperature => "°C",
        SensorKind.Voltage => "V",
        SensorKind.Current => "A",
        _ => "",
    };

    /// <summary>
    /// A number ("63.5" or "63,5"), a state (1/0, true/false, on/off, open/closed, otvoreno/zatvoreno), or JSON with
    /// "value", "v", "vrednost" or "state", and the time in "time", "t" or "ts" (ISO 8601 or seconds since 1970).
    /// </summary>
    public static SensorReading? Parse(byte[] payload, DateTime receivedUtc)
    {
        var text = Encoding.UTF8.GetString(payload).Trim();
        if (text.Length == 0 || text.Length > 2000) return null;
        if (text[0] == '{')
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                var root = json.RootElement;
                JsonElement? Find(params string[] names) => names.Select(n => root.TryGetProperty(n, out var v) ? v : (JsonElement?)null).FirstOrDefault(v => v is not null);
                if (Find("value", "v", "vrednost", "state") is not { } value) return null;
                var at = receivedUtc;
                if (Find("time", "t", "ts") is { } time)
                {
                    if (time.ValueKind == JsonValueKind.Number && time.TryGetDouble(out var seconds)) at = DateTime.UnixEpoch.AddSeconds(seconds > 1e11 ? seconds / 1000 : seconds);
                    else if (time.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) at = t.UtcDateTime;
                }
                // A clock far ahead would keep the sensor from ever looking silent.
                if (at > receivedUtc.AddMinutes(5)) at = receivedUtc;
                return value.ValueKind switch
                {
                    JsonValueKind.Number => new(value.GetDouble(), value.GetRawText(), at),
                    JsonValueKind.True or JsonValueKind.False => new(value.GetBoolean() ? 1 : 0, value.GetRawText(), at),
                    JsonValueKind.String => Word(value.GetString() ?? "", at),
                    _ => null,
                };
            }
            catch (JsonException) { return null; }
        }
        return Word(text, receivedUtc);
    }

    private static SensorReading? Word(string text, DateTime at)
    {
        if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)) return new(number, text, at);
        return text.ToLowerInvariant() switch
        {
            "true" or "on" or "open" or "otvoreno" or "otvorena" or "alarm" => new(1, text, at),
            "false" or "off" or "closed" or "zatvoreno" or "zatvorena" or "ok" or "normal" => new(0, text, at),
            _ => null,
        };
    }

    public static SensorState State(SensorRow s, SensorReading? r, DateTime nowUtc)
    {
        if (r is null) return new(s, null, "još se nije javio", null);
        if (nowUtc - r.At > TimeSpan.FromMinutes(s.IntervalMinutes * SilentIntervals)) return new(s, r, $"ne javlja se od {r.At.ToLocalTime():dd.MM. HH:mm}", null);
        if (r.Value is not { } v) return new(s, r, "nečitljiva vrednost", null);
        var (warn, alarm) = s.Kind switch
        {
            SensorKind.TransformerTemperature => (s.WarnAbove ?? TemperatureWarn, s.AlarmAbove ?? TemperatureAlarm),
            _ => (s.WarnAbove, s.AlarmAbove),
        };
        return s.Kind switch
        {
            SensorKind.Door => v >= 0.5 ? new(s, r, "otvorena", Severity.Warning) : new(s, r, "zatvorena", null),
            SensorKind.FaultIndicator => v >= 0.5 ? new(s, r, "proradio", Severity.Critical) : new(s, r, "miruje", null),
            SensorKind.Voltage when v < VoltageLow || v > VoltageHigh => new(s, r, $"{v:0} V, van granica {VoltageLow:0}–{VoltageHigh:0} V", Severity.Warning),
            _ when alarm is { } a && v >= a => new(s, r, $"{v:0.#} {Unit(s.Kind)}, iznad {a:0.#}", Severity.Critical),
            _ when warn is { } w && v >= w => new(s, r, $"{v:0.#} {Unit(s.Kind)}, iznad {w:0.#}", Severity.Warning),
            _ => new(s, r, $"{v:0.#} {Unit(s.Kind)}".Trim(), null),
        };
    }

    /// <summary>Alarms for the engine: one per sensor in alarm, and one for all that are silent while the broker is connected.</summary>
    public static Dictionary<string, (Severity Severity, string Text)> Alarms(IReadOnlyList<SensorState> states, bool connected)
    {
        var result = new Dictionary<string, (Severity, string)>();
        foreach (var s in states.Where(s => s.Alarm is not null))
        {
            var what = s.Sensor.Kind switch
            {
                SensorKind.Door => $"Otvorena vrata u {s.Sensor.Station}",
                SensorKind.FaultIndicator => $"Indikator kvara u {s.Sensor.Station} je proradio: kvar je iza ove stanice",
                SensorKind.TransformerTemperature => $"Temperatura transformatora u {s.Sensor.Station}: {s.Status}",
                SensorKind.Voltage => $"Napon 0,4 kV u {s.Sensor.Station}: {s.Status}",
                _ => $"{s.Sensor.Name} u {s.Sensor.Station}: {s.Status}",
            };
            result[s.Sensor.Topic] = (s.Alarm!.Value, what);
        }
        var silent = states.Count(s => s.Reading is null || s.Status.StartsWith("ne javlja", StringComparison.Ordinal));
        if (connected && silent > 0) result["silent"] = (Severity.Warning, $"Senzora koji se ne javljaju: {silent}");
        return result;
    }
}

/// <summary>What has come over MQTT, kept in memory between the writes to the database.</summary>
public sealed class SensorHub
{
    public const int MostUnknown = 100;
    public ConcurrentDictionary<string, SensorReading> Latest { get; } = new(StringComparer.Ordinal);
    /// <summary>Topics without a sensor, with the last payload, so that they can be added.</summary>
    public ConcurrentDictionary<string, (DateTime At, string Text)> Unknown { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, byte> Changed { get; } = new(StringComparer.Ordinal);
    public bool Configured { get; set; }
    public bool Connected { get; private set; }
    public string? Reason { get; private set; } = "Veza se uspostavlja.";
    public DateTime Since { get; private set; } = DateTime.UtcNow;
    public long Messages;
    public volatile HashSet<string> Known = new(StringComparer.Ordinal);

    public void SetState(bool connected, string? reason) => (Connected, Reason, Since) = (connected, reason, DateTime.UtcNow);

    public void Take(MqttMessage message, DateTime nowUtc)
    {
        Interlocked.Increment(ref Messages);
        if (!Known.Contains(message.Topic))
        {
            if (Unknown.Count < MostUnknown || Unknown.ContainsKey(message.Topic)) Unknown[message.Topic] = (nowUtc, message.Text.Length > 200 ? message.Text[..200] : message.Text);
            return;
        }
        if (SensorRules.Parse(message.Payload, nowUtc) is not { } reading) reading = new(null, message.Text.Length > 200 ? message.Text[..200] : message.Text, nowUtc);
        Latest[message.Topic] = reading;
        Changed[message.Topic] = 0;
    }
}

/// <summary>Reads the sensors from the broker, writes their last values, and gives their alarms to the engine.</summary>
public sealed class SensorWatch(GridHost host, SensorHub hub, IDbContextFactory<DmsDb> factory, IConfiguration configuration, ILogger<SensorWatch> logger) : BackgroundService
{
    public const string Source = "sensor";
    public static TimeSpan Every { get; set; } = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var section = configuration.GetSection("Mqtt");
        Task? listen = null;
        if (section["Host"] is { Length: > 0 } broker)
        {
            hub.Configured = true;
            var topics = (section["Topic"] ?? "dms/#").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var mqtt = new MqttSubscriber(broker, int.TryParse(section["Port"], out var port) ? port : section["Tls"] == "true" ? 8883 : 1883,
                section["ClientId"] ?? $"smartgrid-dms-{Environment.MachineName}".ToLowerInvariant(), topics, section["User"], section["Password"], section["Tls"] == "true");
            mqtt.StateChanged += (up, reason) =>
            {
                hub.SetState(up, reason);
                if (up) logger.LogInformation("MQTT: povezano sa {Broker}", broker);
                else logger.LogWarning("MQTT: {Reason}", reason);
            };
            mqtt.Received += m => hub.Take(m, DateTime.UtcNow);
            listen = mqtt.RunAsync(stop);
        }
        else hub.SetState(false, "MQTT broker nije podešen (Mqtt:Host).");
        while (!stop.IsCancellationRequested)
        {
            try { await RunAsync(host, hub, factory, DateTime.UtcNow, stop); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Senzori: upis nije uspeo"); }
            try { await Task.Delay(Every, stop); } catch (OperationCanceledException) { break; }
        }
        if (listen is not null) await listen;
    }

    /// <summary>One round: writes what changed, and gives the alarms of the region to its engine.</summary>
    public static async Task RunAsync(GridHost host, SensorHub hub, IDbContextFactory<DmsDb> factory, DateTime nowUtc, CancellationToken cancel = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var engine = host.Current;
        var sensors = await db.Sensors.Where(s => s.Scope == engine.Scope).ToListAsync(cancel);
        hub.Known = new HashSet<string>(sensors.Select(s => s.Topic), StringComparer.Ordinal);
        foreach (var topic in hub.Unknown.Keys.Where(hub.Known.Contains).ToList()) hub.Unknown.TryRemove(topic, out _);
        foreach (var topic in hub.Changed.Keys.ToList())
        {
            hub.Changed.TryRemove(topic, out _);
            if (sensors.FirstOrDefault(s => s.Topic == topic) is not { } row || !hub.Latest.TryGetValue(topic, out var r)) continue;
            (row.LastValue, row.LastText, row.LastAt) = (r.Value, r.Text, r.At);
        }
        await db.SaveChangesAsync(cancel);
        var states = sensors.Select(s => SensorRules.State(s, hub.Latest.TryGetValue(s.Topic, out var r) ? r : Saved(s), nowUtc)).ToList();
        engine.SetOutsideAlarms(Source, SensorRules.Alarms(states, hub.Connected));
    }

    public static SensorReading? Saved(SensorRow s) => s.LastAt is { } at ? new(s.LastValue, s.LastText ?? "", at) : null;
}

public sealed record SensorView(IReadOnlyList<SensorState> Sensors, bool Configured, bool Connected, string? Reason, DateTime Since, long Messages,
    IReadOnlyList<(string Topic, DateTime At, string Text)> Unknown);

public sealed class SensorDesk(AccessGuard guard, GridHost host, GridEngine engine, SensorHub hub, IDbContextFactory<DmsDb> factory)
{
    public async Task<SensorView?> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        var sensors = await db.Sensors.AsNoTracking().Where(s => s.Scope == scope).OrderBy(s => s.Station).ThenBy(s => s.Kind).ToListAsync();
        var now = DateTime.UtcNow;
        var states = sensors.Select(s => SensorRules.State(s, hub.Latest.TryGetValue(s.Topic, out var r) ? r : SensorWatch.Saved(s), now))
            .OrderByDescending(s => s.Alarm).ThenBy(s => s.Sensor.Station).ToList();
        return new(states, hub.Configured, hub.Connected, hub.Reason, hub.Since, Interlocked.Read(ref hub.Messages),
            [.. hub.Unknown.OrderByDescending(u => u.Value.At).Select(u => (u.Key, u.Value.At, u.Value.Text))]);
    }

    public async Task<CommandResult> SaveAsync(int? id, string topic, string station, SensorKind kind, string name, int interval, double? warn, double? alarm)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Senzore upisuje dispečer ili administrator.");
        topic = topic.Trim();
        if (topic.Length is 0 or > 200 || topic.Contains('+') || topic.Contains('#')) return new(false, "Tema mora da bude tačna, bez + i #, najviše 200 znakova.");
        if (!engine.Model.Buses.Any(b => b.Id == station)) return new(false, $"Stanica „{station}“ ne postoji.");
        if (interval is < 1 or > 1440) return new(false, "Javljanje je od 1 do 1440 minuta.");
        if (warn is not null && alarm is not null && warn > alarm) return new(false, "Granica upozorenja mora da bude ispod granice alarma.");
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        if (await db.Sensors.AnyAsync(s => s.Scope == scope && s.Topic == topic && s.Id != (id ?? 0))) return new(false, $"Tema „{topic}“ već pripada drugom senzoru.");
        var row = id is { } i ? await db.Sensors.FirstOrDefaultAsync(s => s.Id == i && s.Scope == scope) : null;
        if (id is not null && row is null) return new(false, "Senzor ne postoji.");
        if (row is null) db.Sensors.Add(row = new SensorRow { Scope = scope });
        (row.Topic, row.Station, row.Kind, row.Name, row.IntervalMinutes, row.WarnAbove, row.AlarmAbove) =
            (topic, station, kind, string.IsNullOrWhiteSpace(name) ? SensorRules.Text(kind) : name.Trim(), interval, warn, alarm);
        await db.SaveChangesAsync();
        hub.Unknown.TryRemove(topic, out _);
        hub.Known = [.. hub.Known, topic];
        host.Audit(user.UserName!, $"Senzor {row.Name} u {station}: tema {topic}");
        return new(true, $"Senzor je upisan. Vrednost se vidi od sledeće poruke na temi {topic}.");
    }

    public async Task<CommandResult> RemoveAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Senzore briše dispečer ili administrator.");
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Sensors.FirstOrDefaultAsync(s => s.Id == id && s.Scope == engine.Scope) is not { } row) return new(false, "Senzor ne postoji.");
        db.Sensors.Remove(row);
        await db.SaveChangesAsync();
        hub.Latest.TryRemove(row.Topic, out _);
        host.Audit(user.UserName!, $"Obrisan senzor {row.Name} u {row.Station} ({row.Topic})");
        return new(true, "Senzor je obrisan.");
    }
}
