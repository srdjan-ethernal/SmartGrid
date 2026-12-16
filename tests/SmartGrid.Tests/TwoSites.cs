using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace SmartGrid.Tests;

/// <summary>A test that needs two PostgreSQL servers of its own, made with the programs in the SMARTGRID_TEST_PGBIN folder.</summary>
public sealed class TwoSitesFactAttribute : FactAttribute
{
    public TwoSitesFactAttribute() => Skip = AppTest.Server is null || TwoSites.Programs is null ? "SMARTGRID_TEST_PG and SMARTGRID_TEST_PGBIN are not set." : null;
}

/// <summary>
/// Two PostgreSQL servers, the second one a copy of the first. The copy gets the changes as files from a folder, not over
/// a connection: it is the same recovery and the same takeover, but it needs nothing beyond the basic programs.
/// </summary>
internal sealed class TwoSites : IDisposable
{
    internal static readonly string? Programs = Environment.GetEnvironmentVariable("SMARTGRID_TEST_PGBIN") is { Length: > 0 } given ? given : null;

    private readonly string _folder = Directory.CreateTempSubdirectory("dms-sites-").FullName;
    private readonly int _mainPort = FreePort(), _copyPort = FreePort();

    public string Main => Connection(_mainPort, "dms");
    public string Copy => Connection(_copyPort, "dms");

    public TwoSites()
    {
        var log = Directory.CreateDirectory(Path.Combine(_folder, "log")).FullName.Replace("\\", @"\\");
        Run("initdb", "-D", Folder("main"), "-U", "dms", "-A", "trust", "-E", "UTF8", "--wal-segsize=1", "--no-sync");
        File.AppendAllText(Path.Combine(Folder("main"), "postgresql.conf"),
            $"""

             listen_addresses = '127.0.0.1'
             port = {_mainPort}
             shared_buffers = 16MB
             fsync = off
             archive_mode = on
             archive_timeout = 1
             archive_command = 'copy "%p" "{log}\\%f"'
             """);
        Start("main");
        Execute(Connection(_mainPort, "postgres"), "CREATE DATABASE dms");
        MakeCopy(log);
        Start("copy");
    }

    private void MakeCopy(string log)
    {
        using var connection = new NpgsqlConnection(Connection(_mainPort, "postgres"));
        connection.Open();
        using (var start = new NpgsqlCommand("SELECT pg_backup_start('kopija', true)", connection)) start.ExecuteNonQuery();
        CopyFolder(Folder("main"), Folder("copy"));
        using (var stop = new NpgsqlCommand("SELECT labelfile FROM pg_backup_stop(false)", connection))
            File.WriteAllText(Path.Combine(Folder("copy"), "backup_label"), (string)stop.ExecuteScalar()!);
        Directory.CreateDirectory(Path.Combine(Folder("copy"), "pg_wal", "archive_status"));
        File.WriteAllText(Path.Combine(Folder("copy"), "standby.signal"), "");
        File.AppendAllText(Path.Combine(Folder("copy"), "postgresql.conf"),
            $"""

             port = {_copyPort}
             archive_mode = off
             restore_command = 'copy "{log}\\%f" "%p"'
             wal_retrieve_retry_interval = 200ms
             """);
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var folder in Directory.GetDirectories(from))
            if (Path.GetFileName(folder) != "pg_wal") CopyFolder(folder, Path.Combine(to, Path.GetFileName(folder)));
        foreach (var file in Directory.GetFiles(from))
        {
            if (Path.GetFileName(file) is "postmaster.pid" or "postmaster.opts") continue;
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = File.Create(Path.Combine(to, Path.GetFileName(file)));
            source.CopyTo(target);
        }
    }

    /// <summary>The location is gone from one moment to the next.</summary>
    public void Lose(bool copy) => Run("pg_ctl", "-D", Folder(copy ? "copy" : "main"), "-m", "immediate", "-w", "stop");

    public void Return(bool copy) => Start(copy ? "copy" : "main");

    private void Start(string name) => Run("pg_ctl", "-D", Folder(name), "-l", Path.Combine(_folder, name + ".log"), "-w", "start");

    private string Folder(string name) => Path.Combine(_folder, name);

    private static string Connection(int port, string database) => $"Host=127.0.0.1;Port={port};Username=dms;Database={database};MaxPoolSize=15";

    public static void Execute(string connectionString, string sql)
    {
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var command = new NpgsqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static void Run(string program, params string[] arguments)
    {
        // Output that is read would keep this waiting for as long as the server runs, because the server inherits it.
        var info = new ProcessStartInfo(Path.Combine(Programs!, program)) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        if (!process.WaitForExit(TimeSpan.FromMinutes(2))) throw new TimeoutException($"{program} did not finish.");
        if (process.ExitCode != 0) throw new InvalidOperationException($"{program} {string.Join(' ', arguments)} ended with {process.ExitCode}.");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        foreach (var connection in new[] { Main, Copy, Connection(_mainPort, "postgres") })
            using (var pool = new NpgsqlConnection(connection)) NpgsqlConnection.ClearPool(pool);
        foreach (var copy in new[] { false, true })
            if (File.Exists(Path.Combine(Folder(copy ? "copy" : "main"), "postmaster.pid"))) Lose(copy);
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(_folder, recursive: true); return; }
            catch (Exception ex) when (attempt < 50 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }
}
