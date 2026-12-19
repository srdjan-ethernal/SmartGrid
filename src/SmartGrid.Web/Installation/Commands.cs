using System.Text;
using SmartGrid.Web.Data;
using SmartGrid.Web.Upkeep;

namespace SmartGrid.Web.Installation;

/// <summary>Work that the program does when it is started by hand with one of these arguments. The application itself does not start then.</summary>
public static class Commands
{
    public const string Stop = "zaustavi", WaitForStart = "sacekaj-pocetak";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Arguments without a value would otherwise take the next argument for their value.</summary>
    public static string[] Normalize(string[] args) =>
        [.. args.Select(a => new[] { ServerCheck.Argument, Stop, WaitForStart }.Any(n => a.Equals("--" + n, StringComparison.OrdinalIgnoreCase)) ? a + "=da" : a)];

    /// <returns>Exit code of the program, null when none of the arguments was given.</returns>
    public static async Task<int?> RunAsync(IConfiguration configuration, string root)
    {
        string? Value(string name) => configuration[name] is { Length: > 0 } value ? value : null;

        Func<TextWriter, Task<int>>? work =
            Value(BackupRestore.Argument) is { } copy ? output =>
            {
                var (postgres, target) = DatabaseSetup.Target(configuration, root);
                return BackupRestore.RunAsync(copy, postgres, target, output);
            }
            : Value(DataCommands.Check) is { } data ? output => Task.FromResult(DataCommands.CheckFolder(data, output, TimeProvider.System))
            : Value(DataCommands.Forms) is { } forms ? output => Task.FromResult(DataCommands.WriteForms(forms, output))
            : Value(ServerFiles.NewSettings) is { } settings ? output => Task.FromResult(ServerFiles.WriteSettings(settings, output))
            : Value(ServerFiles.NewTask) is { } task && Value(ServerFiles.Settings) is { } used ? output => Task.FromResult(ServerFiles.WriteTask(task, used, output))
            : Value(ServerCheck.Argument) is not null ? output => ServerCheck.RunAsync(configuration, root, output, TimeProvider.System)
            : Value(Stop) is not null ? output => Value(RunningInstance.Setting) is { } folder ? RunningInstance.StopAsync(folder, Patience, output) : NoFolderAsync(output)
            : Value(WaitForStart) is not null ? output => Value(RunningInstance.Setting) is { } folder ? RunningInstance.WaitForStartAsync(folder, Patience, output) : NoFolderAsync(output)
            : null;
        if (work is null) return null;
        Console.OutputEncoding = Encoding.UTF8;
        return await work(Console.Out);
    }

    private static async Task<int> NoFolderAsync(TextWriter output)
    {
        await output.WriteLineAsync(L($"U podešavanjima nema {RunningInstance.Setting}, pa odavde ne može da se vidi da li aplikacija radi."));
        return 1;
    }
}
