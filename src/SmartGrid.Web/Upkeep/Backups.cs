using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Upkeep;

/// <param name="Folder">Where the copies go. Null: no copies are made, and the administrator is told so.</param>
/// <param name="Time">When the daily copy is made, by the server's clock.</param>
/// <param name="KeepDays">Older copies are deleted, but never the newest good one.</param>
/// <param name="TestConnection">Another PostgreSQL server for trying out the copies, so that the one in use is not burdened.</param>
public sealed record BackupOptions(string? Folder, TimeOnly Time, int KeepDays, string? TestConnection)
{
    public static BackupOptions Read(IConfiguration configuration, string root)
    {
        var section = configuration.GetSection("Backup");
        var time = new TimeOnly(2, 30);
        if (section["Time"] is { Length: > 0 } text && !TimeOnly.TryParseExact(text, "HH:mm", out time))
            throw new InvalidOperationException($"Backup:Time must look like 02:30, not {text}.");
        var keep = section.GetValue("KeepDays", 14);
        if (keep is < 1 or > 3650) throw new InvalidOperationException("Backup:KeepDays must be between 1 and 3650.");
        return new(section["Folder"] is { Length: > 0 } folder ? Path.GetFullPath(folder, root) : null, time, keep,
            section["TestConnection"] is { Length: > 0 } connection ? connection : null);
    }

    /// <summary>The last moment, not later than now, when a copy should have been made.</summary>
    public DateTime Planned(DateTime now)
    {
        var planned = now.Date + Time.ToTimeSpan();
        return planned > now ? planned.AddDays(-1) : planned;
    }

    /// <summary>Also makes up for the time the server was off.</summary>
    public bool IsDue(DateTime? last, DateTime now) => last is null || last < Planned(now);
}

/// <summary>Written next to every copy. Without it, or when it does not fit the file, the copy is not restored.</summary>
public sealed record BackupInfo
{
    public required string File { get; init; }
    public required string Kind { get; init; }
    /// <summary>Which database, see <see cref="DatabaseCopy.Source"/>.</summary>
    public required string Source { get; init; }
    public required string Node { get; init; }
    public required string Reason { get; init; }
    /// <summary>UTC, when the copying began. Nothing written later is sure to be in the copy.</summary>
    public required DateTime TakenAt { get; init; }
    public required string Migration { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public required Dictionary<string, long> Rows { get; init; }
    /// <summary>A database was made from it and compared.</summary>
    public bool Restored { get; init; }
    public string Check { get; init; } = "";
    /// <summary>Code of the last journal entry. Kept outside the database, it also shows a journal that was cut off at the end.</summary>
    public string? JournalHash { get; init; }
    public long? JournalBrokenAt { get; init; }
}

/// <summary>The copies of this node's database: makes them, tries them out and deletes the old ones.</summary>
public sealed partial class Backups(BackupOptions options, NodeOptions node, IDbContextFactory<DmsDb> factory, JournalSeal seal, TimeProvider clock, ILogger<Backups> logger)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public BackupOptions Options => options;
    public bool Running { get; private set; }
    /// <summary>Why the last attempt failed, null after a good one.</summary>
    public string? Failure { get; private set; }
    /// <summary>UTC.</summary>
    public DateTime? FailedAt { get; private set; }

    private string Prefix => "dms" + node.Suffix.ToLowerInvariant();

    [GeneratedRegex(@"^(?<prefix>.+)-\d{8}-\d{6}\.(db|zip)$")] private static partial Regex Name();

    private bool IsMine(string file) => Name().Match(Path.GetFileName(file)) is { Success: true } m && m.Groups["prefix"].Value == Prefix;

    /// <summary>Finished copies of this database, the newest first.</summary>
    public IReadOnlyList<BackupInfo> List()
    {
        if (options.Folder is not { } folder || !Directory.Exists(folder)) return [];
        using var db = factory.CreateDbContext();
        var source = DatabaseCopy.Of(db).Source;
        return [.. Directory.EnumerateFiles(folder).Where(IsMine).Select(ReadInfo).OfType<BackupInfo>().Where(b => b.Source == source).OrderByDescending(b => b.TakenAt)];
    }

    public static string InfoFile(string file) => file + ".json";

    public static BackupInfo? ReadInfo(string file)
    {
        try { return JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(InfoFile(file))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>One at a time. A copy that fails leaves no file behind, and the reason stays on the screen.</summary>
    public async Task<(BackupInfo? Copy, string? Error)> RunAsync(string reason, CancellationToken cancel)
    {
        if (options.Folder is not { } folder) return (null, L("Fascikla za rezervne kopije nije podešena."));
        if (!await _gate.WaitAsync(0, cancel)) return (null, L("Rezervna kopija se već pravi."));
        Running = true;
        string? unfinished = null;
        try
        {
            CreateFolder(folder);
            // Left by a power cut. A younger one may be just being written by another server that shares the folder.
            foreach (var left in Directory.EnumerateFiles(folder, "*.tmp").Where(f => IsMine(f[..^4]) && File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)).ToList()) TryDelete(left);
            await using var db = await factory.CreateDbContextAsync(cancel);
            var copy = DatabaseCopy.Of(db);
            var taken = clock.GetUtcNow().UtcDateTime;
            var file = Path.Combine(folder, $"{Prefix}-{taken.ToLocalTime():yyyyMMdd-HHmmss}{copy.Extension}");
            if (File.Exists(file)) return (null, L("Rezervna kopija je upravo napravljena."));

            unfinished = file + ".tmp";
            // SQLite does all its work on the caller's thread.
            var content = await Task.Run(() => copy.WriteAsync(unfinished, cancel), cancel);
            var info = new BackupInfo
            {
                File = Path.GetFileName(file), Kind = copy.Kind, Source = copy.Source, Node = node.Name, Reason = reason, TakenAt = taken, Migration = content.Migration,
                // Read back from the disk, not from what was meant to be written.
                Size = new FileInfo(unfinished).Length, Sha256 = await HashAsync(unfinished, cancel), Rows = new(content.Rows),
            };
            var check = await Task.Run(() => copy.CheckAsync(unfinished, content, seal, options.TestConnection, cancel), cancel);
            info = info with { Restored = check.Restored, Check = check.Note, JournalHash = check.JournalHash, JournalBrokenAt = check.JournalBrokenAt };
            await File.WriteAllTextAsync(InfoFile(file), JsonSerializer.Serialize(info, Json), cancel);
            File.Move(unfinished, file);
            unfinished = null;
            (Failure, FailedAt) = (null, null);
            logger.LogInformation("Backup {File} made, {Size} bytes, restored: {Restored}", info.File, info.Size, info.Restored);
            DeleteOld();
            return (info, null);
        }
        catch (Exception ex) when (ex is CopyException or IOException or UnauthorizedAccessException or InvalidDataException || DatabaseSetup.IsDatabaseFailure(ex))
        {
            logger.LogError(ex, "The backup failed");
            (Failure, FailedAt) = (ex.Message, clock.GetUtcNow().UtcDateTime);
            return (null, ex.Message);
        }
        finally
        {
            if (unfinished is not null) TryDelete(unfinished);
            Running = false;
            _gate.Release();
        }
    }

    private void DeleteOld()
    {
        var all = List();
        var newest = all.FirstOrDefault(b => b.Restored) ?? all.FirstOrDefault();
        var limit = clock.GetUtcNow().UtcDateTime.AddDays(-options.KeepDays);
        foreach (var old in all.Where(b => b != newest && b.TakenAt < limit))
        {
            var file = Path.Combine(options.Folder!, old.File);
            if (!TryDelete(file)) continue;
            TryDelete(InfoFile(file));
            logger.LogInformation("Old backup {File} deleted", old.File);
        }
    }

    private bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("{File} could not be deleted: {Reason}", file, ex.Message);
            return false;
        }
    }

    /// <summary>The copies hold everything the database does, password codes and personal data included.</summary>
    private static void CreateFolder(string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static async Task<string> HashAsync(string file, CancellationToken cancel)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }
}

/// <param name="TakenAt">UTC, the moment whose data the database holds.</param>
/// <param name="RestoredAt">UTC.</param>
/// <param name="LostLocation">
/// The location that was lost, when its copy at this one took over. Then there is no file. Both are empty when this
/// location went on with its own database, and nobody could tell what the other one had done meanwhile.
/// </param>
public sealed record RestoreNote(string File, DateTime TakenAt, DateTime RestoredAt, string LostLocation = "")
{
    [JsonIgnore]
    public string Cause => File != "" ? L($"Baza je vraćena iz kopije {File}") : LostLocation != "" ? L($"Upravljanje je preuzeto posle prekida na lokaciji {LostLocation}")
        : L("Rad je nastavljen na ovoj lokaciji, a ne zna se da li je druga u međuvremenu upravljala");
}

/// <summary>
/// Started by hand on the server: <c>SmartGrid.Web --vrati-kopiju file</c>, with the same settings as the application.
/// Makes a new database from a copy and never touches the data that is there.
/// </summary>
public static class BackupRestore
{
    public const string Argument = "vrati-kopiju";

    /// <returns>Exit code of the program.</returns>
    public static async Task<int> RunAsync(string file, bool postgres, string connectionString, TextWriter output, CancellationToken cancel = default)
    {
        try
        {
            file = Path.GetFullPath(file);
            if (!File.Exists(file)) throw new CopyException(L($"Datoteka {file} ne postoji."));
            var info = Backups.ReadInfo(file) ?? throw new CopyException(L($"Pored kopije nema njenog kontrolnog zapisa ({Path.GetFileName(Backups.InfoFile(file))}), pa ne može da se proveri."));
            var copy = DatabaseCopy.Of(postgres, connectionString);
            if (info.Kind != copy.Kind) throw new CopyException(L($"Kopija je iz baze {info.Kind}, a podešena je baza {copy.Kind}."));
            if (await Backups.HashAsync(file, cancel) != info.Sha256) throw new CopyException(L("Kopija je oštećena ili izmenjena: kontrolni zbir nije isti."));
            await output.WriteLineAsync(L($"Vraćam {info.File}, stanje od {ShowDayTimeSec(info.TakenAt.ToLocalTime())}, u {copy.Source}."));
            var before = await copy.RestoreAsync(file, JsonSerializer.Serialize(new RestoreNote(info.File, info.TakenAt, DateTime.UtcNow)), cancel);
            if (before is not null) await output.WriteLineAsync(before);
            await output.WriteLineAsync(L("Baza je vraćena. Pokreni aplikaciju kao i obično."));
            await output.WriteLineAsync(L("Sve upisano posle tog trenutka nije u bazi: proveri zabrane, dozvole za rad, isključene korisnike i obrisane lične podatke."));
            return 0;
        }
        catch (Exception ex) when (ex is CopyException or IOException or UnauthorizedAccessException or InvalidDataException || DatabaseSetup.IsDatabaseFailure(ex))
        {
            await output.WriteLineAsync(L("Kopija nije vraćena.") + " " + ex.Message);
            return 1;
        }
    }
}
