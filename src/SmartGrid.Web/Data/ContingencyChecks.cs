using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="Fingerprint">The network it was made for. Another network makes it old.</param>
public sealed record ContingencyRun(string Scope, string Fingerprint, ContingencyResult Result);

/// <summary>
/// N-1 takes a search for switching after every possible fault, so it is made in the background on request and kept until
/// the network changes. The plan of investments and the overview for the management read the latest one.
/// </summary>
public sealed class ContingencyChecks(GridHost host, ILogger<ContingencyChecks> logger)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ContingencyRun> _results = [];
    private (string Scope, int Done, int Total)? _running;

    /// <summary>The latest result of this scope, with whether the network has changed since.</summary>
    public (ContingencyResult? Result, bool Old) Latest(GridEngine engine)
    {
        lock (_lock)
        {
            if (!_results.TryGetValue(engine.Scope, out var run)) return (null, false);
            return (run.Result, run.Fingerprint != EngineState.Fingerprint(engine.Model));
        }
    }

    /// <summary>The latest result, only if it was made for the network as it is now.</summary>
    public ContingencyResult? Fresh(GridEngine engine) => Latest(engine) is ({ } result, false) ? result : null;

    public (int Done, int Total)? Progress(string scope)
    {
        lock (_lock) return _running is { } r && r.Scope == scope ? (r.Done, r.Total) : null;
    }

    public CommandResult Start(GridEngine engine, string user)
    {
        var model = engine.Model;
        var sections = ContingencyStudy.Sections(model, Topology.Trace(model, model.NormalState())).Count;
        if (sections == 0) return new(false, "Nema izvoda pod naponom u osnovnom stanju.");
        lock (_lock)
        {
            if (_running is not null) return new(false, "Proračun je već u toku.");
            _running = (engine.Scope, 0, sections);
        }
        host.Audit(user, $"Pokrenuta provera N-1 za {sections} delova mreže između aparata");
        _ = Task.Run(() =>
        {
            try
            {
                var fingerprint = EngineState.Fingerprint(model);
                var result = engine.StudyContingencies((done, total) => { lock (_lock) _running = (engine.Scope, done, total); });
                lock (_lock) _results[engine.Scope] = new(engine.Scope, fingerprint, result);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "N-1 could not be calculated");
            }
            finally
            {
                lock (_lock) _running = null;
            }
        });
        return new(true, $"Provera je pokrenuta za {sections} delova mreže. Strana se sama osvežava.");
    }
}

/// <summary>For pages: who may start it.</summary>
public sealed class ContingencyDesk(AccessGuard guard, GridEngine engine, ContingencyChecks checks)
{
    public async Task<(ContingencyResult? Result, bool Old, (int Done, int Total)? Progress)> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return (null, false, null);
        var (result, old) = checks.Latest(engine);
        return (result, old, checks.Progress(engine.Scope));
    }

    public async Task<CommandResult> StartAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Proveru pokreće dispečer ili administrator.");
        return checks.Start(engine, user.UserName!);
    }
}
