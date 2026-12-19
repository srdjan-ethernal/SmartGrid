using System.Globalization;

namespace SmartGrid.Web.Installation;

/// <summary>
/// The application started by the Windows Task Scheduler has no window and no service control, so nobody could ask it to
/// stop without killing it in the middle of a save. It holds one file open while it runs and watches for another one that
/// asks it to stop. The first file also prevents a second copy with the same data.
/// </summary>
public sealed class RunningInstance : IDisposable
{
    /// <summary>The setting with the folder. Without it none of this happens.</summary>
    public const string Setting = "Service:Folder";
    private const string RunningFile = "aplikacija-radi", Started = "spremna", StopFile = "zaustavi-aplikaciju";

    private readonly FileStream _running;
    private readonly string _stop;
    private readonly Timer _watch;

    /// <exception cref="InvalidOperationException">It is already running.</exception>
    public RunningInstance(string folder, IHostApplicationLifetime lifetime, ILogger<RunningInstance> logger)
    {
        Directory.CreateDirectory(folder);
        _stop = Path.Combine(folder, StopFile);
        _running = Hold(folder) ?? throw new InvalidOperationException($"The application with the folder {folder} is already running.");
        _running.SetLength(0);
        _running.Write(System.Text.Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)));
        _running.Flush();
        File.Delete(_stop); // from an earlier request that came too late
        lifetime.ApplicationStarted.Register(() =>
        {
            _running.Write(System.Text.Encoding.ASCII.GetBytes("\n" + Started));
            _running.Flush();
        });
        _watch = new Timer(_ =>
        {
            if (lifetime.ApplicationStopping.IsCancellationRequested || !File.Exists(_stop)) return;
            logger.LogWarning("Stopping, because an administrator asked for it");
            lifetime.StopApplication();
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>The file exists only while somebody holds it, and Windows deletes it even when the process is killed.</summary>
    private static FileStream? Hold(string folder)
    {
        try { return new FileStream(Path.Combine(folder, RunningFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
    }

    public static bool IsRunning(string folder)
    {
        if (!File.Exists(Path.Combine(folder, RunningFile))) return false;
        try
        {
            using var free = Hold(folder);
            return free is null;
        }
        catch (UnauthorizedAccessException) { return File.Exists(Path.Combine(folder, RunningFile)); } // it is just being deleted, or somebody else runs it
    }

    public void Dispose()
    {
        _watch.Dispose();
        _running.Dispose();
    }

    /// <summary>Waits until the application has read everything and answers to browsers.</summary>
    public static async Task<int> WaitForStartAsync(string folder, TimeSpan patience, TextWriter output)
    {
        for (var until = DateTime.UtcNow + patience; DateTime.UtcNow < until; await Task.Delay(500))
            try
            {
                await using var file = new FileStream(Path.Combine(folder, RunningFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!(await new StreamReader(file).ReadToEndAsync()).EndsWith(Started)) continue;
                await output.WriteLineAsync(L("Aplikacija radi."));
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        await output.WriteLineAsync(L($"Aplikacija se nije pokrenula za {patience.TotalSeconds:0} s. Razlog je u Windows dnevniku (Event Viewer, Windows Logs, Application, izvor .NET Runtime)."));
        return 1;
    }

    /// <summary>Asks the application to stop and waits until it has saved everything and ended.</summary>
    /// <returns>Exit code of the program.</returns>
    public static async Task<int> StopAsync(string folder, TimeSpan patience, TextWriter output)
    {
        try
        {
            if (!IsRunning(folder))
            {
                await output.WriteLineAsync(L("Aplikacija ne radi."));
                return 0;
            }
            var request = Path.Combine(folder, StopFile);
            await File.WriteAllTextAsync(request, "");
            await output.WriteLineAsync(L("Čekam da aplikacija sačuva stanje i završi…"));
            var until = DateTime.UtcNow + patience;
            while (IsRunning(folder))
            {
                if (DateTime.UtcNow > until)
                {
                    await output.WriteLineAsync(L($"Aplikacija nije završila za {patience.TotalSeconds:0} s. Pogledaj Windows dnevnik pre nego što je prekineš."));
                    return 1;
                }
                await Task.Delay(250);
            }
            File.Delete(request);
            await output.WriteLineAsync(L("Aplikacija je zaustavljena."));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await output.WriteLineAsync(L("Zaustavljanje nije uspelo.") + " " + ex.Message);
            return 1;
        }
    }
}
