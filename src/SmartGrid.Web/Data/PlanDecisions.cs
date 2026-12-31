using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>What the dispatcher has said about a plan of the system, with what the plan looked like. Kept as an example for later.</summary>
public sealed class PlanDecisions(IDbContextFactory<DmsDb> factory)
{
    public static readonly IReadOnlyList<string> Reasons = ["better", "wait", "wrong", "other"];

    public static string ReasonText(string reason) => reason switch
    {
        "better" => L("znam bolji način"), "wait" => L("još nije vreme"), "wrong" => L("podatak nije tačan"), _ => L("drugo"),
    };

    /// <param name="reason">Null when it was approved.</param>
    public async Task KeepAsync(GridEngine engine, string user, SwitchingPlan plan, string? reason)
    {
        var model = engine.Model;
        string Name(int sw) => model.Switches[sw].Id;
        await using var db = await factory.CreateDbContextAsync();
        db.Proposals.Add(Proposals.Kept(engine, user, "flisr", $"flisr:{plan.Id}", $"{plan.Kind} {plan.Place}".Trim(), string.Join("\n", PlanWords.Why(plan, model).Concat(PlanWords.Others(plan, model))), new
        {
            kind = plan.Kind.ToString(), before = plan.CustomersOutBefore, after = plan.CustomersOutAfter, interrupted = plan.CustomersInterrupted, loading = Math.Round(plan.MaxLoadingAfter, 1),
            voltage = double.IsFinite(plan.MinVoltageAfter) ? Math.Round(plan.MinVoltageAfter, 3) : 0, steps = plan.Steps.Select(s => $"{(s.Close ? "close" : "open")} {Name(s.Switch)}"),
            options = plan.Options.Select(o => new { sw = Name(o.Switch), result = o.Result.ToString(), loading = Math.Round(o.Loading, 1) }),
        }, reason is null, otherwise: Reasons.Contains(reason ?? "") ? reason! : "other"));
        await db.SaveChangesAsync();
    }
}
