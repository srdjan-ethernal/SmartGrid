using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>One kind of answer, and how many examples of it there are.</summary>
public sealed record ExampleKind(string Text, int Count);

/// <param name="Judged">Answers of a model that a person has confirmed or corrected.</param>
/// <param name="Work">What people have entered in their usual work: the kind of a call they chose, the cause a crew has found.</param>
/// <param name="Simulated">How many of all of them come from a simulated network.</param>
/// <param name="Waiting">Answers that nobody has looked at yet.</param>
public sealed record ExampleGroup(string Task, int Judged, int Corrected, int Work, int Simulated, int Waiting, IReadOnlyList<ExampleKind> Kinds, IReadOnlyList<string> Missing)
{
    public int Total => Judged + Work;
}

/// <summary>
/// Examples for a later training of the models. They are gathered from the usual work and from the marks people give to the answers,
/// and stay on the server until an administrator takes them out.
/// </summary>
public static partial class TrainingSet
{
    public static readonly IReadOnlyList<string> Tasks = ["call", "note", "ask", "wave", "meter", "advice", "handover", "plan", "fill", "story", "look", "flisr", "search", "summary", "draft", "needs", "when", "site", "length", "reply", "near"];
    private static readonly string[] CallKinds = ["danger", "no_supply", "bad_voltage", "other"];
    private static readonly string[] Causes = ["equipment", "weather", "vegetation", "animals", "third_party", "overload", "human_error"];

    /// <param name="Kind">In the words of the model, such as "no_supply".</param>
    /// <param name="Answer">JSON. Only the kind when it comes from the usual work.</param>
    private sealed record Item(string Task, string Kind, string Answer, string Input, byte[]? Features, bool Judged, bool Corrected, bool Simulated, DateTime At);

    public static async Task<IReadOnlyList<ExampleGroup>> CountAsync(DmsDb db, CancellationToken cancel = default)
    {
        var items = await ItemsAsync(db, false, cancel);
        var waiting = await db.ModelAnswers.AsNoTracking().Where(a => a.Verdict == ModelVerdict.None).GroupBy(a => a.Task).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancel);
        return [.. Tasks.Select(task =>
        {
            var own = items.Where(i => i.Task == task).ToList();
            var counts = own.GroupBy(i => i.Kind).ToDictionary(g => g.Key, g => g.Count());
            var kinds = KindsOf(task).ToList();
            return new ExampleGroup(task, own.Count(i => i.Judged), own.Count(i => i.Corrected), own.Count(i => !i.Judged), own.Count(i => i.Simulated), waiting.GetValueOrDefault(task),
                [.. kinds.Where(counts.ContainsKey).OrderByDescending(k => counts[k]).Select(k => new ExampleKind(TextOf(task, k), counts[k]))], [.. kinds.Where(k => !counts.ContainsKey(k)).Select(k => TextOf(task, k))]);
        })];
    }

    /// <summary>One example a line.</summary>
    public static async Task<(string Lines, int Count)> ExportAsync(DmsDb db, CancellationToken cancel = default)
    {
        // What a network cannot see again is of no use for a training.
        var items = (await ItemsAsync(db, true, cancel)).Where(i => i.Task is not ("wave" or "meter") || i.Features is not null).ToList();
        var text = new StringBuilder();
        foreach (var i in items)
        {
            text.Append("{\"task\":").Append(JsonSerializer.Serialize(i.Task)).Append(",\"by\":\"").Append(i.Judged ? "person" : "work").Append("\",\"simulated\":").Append(i.Simulated ? "true" : "false")
                .Append(",\"day\":\"").Append(i.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('"');
            if (i.Features is { } seen)
                text.Append(",\"seen\":[").AppendJoin(',', ModelBook.Unpack(seen).Select(v => v.ToString("0.####", CultureInfo.InvariantCulture))).Append("],\"answer\":").Append(JsonSerializer.Serialize(i.Answer));
            else text.Append(",\"text\":").Append(JsonSerializer.Serialize(Mask(i.Input), ModelBook.Json)).Append(",\"answer\":").Append(i.Answer);
            text.Append("}\n");
        }
        return (text.ToString(), items.Count);
    }

    private static async Task<List<Item>> ItemsAsync(DmsDb db, bool features, CancellationToken cancel)
    {
        var judged = await db.ModelAnswers.AsNoTracking().Where(a => a.Verdict != ModelVerdict.None).OrderBy(a => a.Id)
            .Select(a => new { a.Scope, a.Task, a.Subject, a.Input, a.Answer, a.Correction, a.Verdict, a.At, Features = features ? a.Features : null }).ToListAsync(cancel);
        List<Item> items = [];
        foreach (var a in judged)
        {
            var final = a.Verdict == ModelVerdict.Corrected ? a.Correction : a.Answer;
            if (KindOf(a.Task, final) is { } kind) items.Add(new(a.Task, kind, final, a.Input, a.Features, true, a.Verdict == ModelVerdict.Corrected, IsSimulated(a.Scope), a.At));
        }
        // A person has said more about these than the usual work does.
        var known = judged.Where(a => a.Subject != "").Select(a => (a.Scope, a.Task, a.Subject)).ToHashSet();
        var fromPublic = L("Sa javne strane. ").Trim();
        foreach (var c in await db.Calls.AsNoTracking().Where(c => c.Note != "" && c.ReceivedBy != "").OrderBy(c => c.Id).Select(c => new { c.Id, c.Scope, c.Kind, c.Note, c.ReceivedAt }).ToListAsync(cancel))
            if (!c.Note.StartsWith(fromPublic, StringComparison.Ordinal) && !known.Contains((c.Scope, "call", c.Id.ToString())))
            {
                var kind = c.Kind switch { CallKind.NoSupply => "no_supply", CallKind.BadVoltage => "bad_voltage", CallKind.Danger => "danger", _ => "other" };
                items.Add(new("call", kind, $"{{\"kind\":\"{kind}\"}}", c.Note, null, false, false, IsSimulated(c.Scope), c.ReceivedAt));
            }
        var notes = await (from o in db.Orders.AsNoTracking()
                           join u in db.Outages.AsNoTracking() on o.OutageId equals u.Id
                           where o.Kind == OrderKind.Repair && o.Status == OrderStatus.Done && o.Result != "" && u.Cause != OutageCause.Unknown
                           orderby o.Id
                           select new { o.Id, o.Scope, o.Result, o.FinishedAt, u.Cause }).ToListAsync(cancel);
        foreach (var n in notes)
            if (CauseName(n.Cause) is { } cause && !known.Contains((n.Scope, "note", n.Id.ToString())))
                items.Add(new("note", cause, $"{{\"cause\":\"{cause}\"}}", n.Result, null, false, false, IsSimulated(n.Scope), n.FinishedAt ?? default));
        // A decision about a proposal is judged by the person who made it. One that was put off says little, but it is an answer too.
        foreach (var p in await db.Proposals.AsNoTracking().OrderBy(p => p.Id).ToListAsync(cancel))
        {
            if (Proposals.Elsewhere.Contains(p.Kind))
            {
                var taken = p.Decision == ProposalDecision.Accepted;
                var said = taken ? p.Kind == "look" ? "stopped" : "kept" : p.Reason;
                var answer = new JsonObject { ["decision"] = said, ["facts"] = Masked(JsonNode.Parse(p.Facts == "" ? "{}" : p.Facts)) }.ToJsonString(ModelBook.Json);
                items.Add(new(p.Kind, said, answer, $"{p.Title}\n{p.Why}", null, true, !taken, IsSimulated(p.Scope), p.At));
                continue;
            }
            var kind = p.Decision switch { ProposalDecision.Accepted => "accepted", ProposalDecision.Later => "later", _ => p.Reason };
            items.Add(new("advice", kind, JsonSerializer.Serialize(new { decision = p.Decision.ToString().ToLowerInvariant(), reason = p.Reason, note = Mask(p.Note) }, ModelBook.Json),
                $"{p.Kind}\n{p.Title}\n{p.Why}\n{p.Facts}", null, true, p.Decision == ProposalDecision.Rejected, IsSimulated(p.Scope), p.At));
        }
        foreach (var h in await db.Handovers.AsNoTracking().Where(h => h.Draft != "" && h.Note != "").OrderBy(h => h.Id).Select(h => new { h.Scope, h.Draft, h.Note, h.WrittenAt }).ToListAsync(cancel))
        {
            var kept = h.Draft.Trim() == h.Note.Trim();
            items.Add(new("handover", kept ? "kept" : "changed", JsonSerializer.Serialize(new { note = Mask(h.Note) }, ModelBook.Json), h.Draft, null, true, !kept, IsSimulated(h.Scope), h.WrittenAt));
        }
        // The same words with different answers say nothing about any of them, and the same words with one answer are one example.
        var same = items.Where(i => !i.Judged).GroupBy(i => (i.Task, Text: Plain(i.Input))).ToList();
        var left = same.Where(g => g.Select(i => i.Kind).Distinct().Count() == 1).Select(g => g.First()).ToHashSet();
        return [.. items.Where(i => i.Judged || left.Contains(i))];
    }

    private static string Plain(string text) => string.Join(' ', text.ToLowerInvariant().Split([' ', '.', ',', '!', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    private static bool IsSimulated(string scope) => scope.StartsWith("sim:", StringComparison.Ordinal);

    private static string? CauseName(OutageCause cause) => cause switch
    {
        OutageCause.Equipment => "equipment", OutageCause.Weather => "weather", OutageCause.Vegetation => "vegetation", OutageCause.Animals => "animals",
        OutageCause.ThirdParty => "third_party", OutageCause.Overload => "overload", OutageCause.HumanError => "human_error", _ => null,
    };

    /// <summary>The same data, without telephones and addresses in its texts. Numbers stay numbers.</summary>
    private static JsonNode? Masked(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Masked(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Masked)]),
        JsonValue v when v.TryGetValue<string>(out var text) => Mask(text),
        _ => node?.DeepClone(),
    };

    private static IEnumerable<string> KindsOf(string task) => task switch
    {
        "call" => CallKinds, "note" => Causes, "ask" => LanguageTasks.Commands, "wave" => Enum.GetNames<WaveKind>(),
        "advice" => ["accepted", "later", .. Proposals.Reasons], "flisr" => ["kept", .. PlanDecisions.Reasons], "search" => ["kept", "changed", "none"], "handover" or "plan" or "fill" or "story" or "summary" or "draft" or "needs" or "when" or "site" or "length" or "reply" or "near" => ["kept", "changed"], "look" => ["stopped", "went_on"], _ => Enum.GetNames<MeterKind>(),
    };

    private static string TextOf(string task, string kind) => task switch
    {
        "call" => LanguageTasks.KindText(kind), "note" => ModelDesk.CauseOf(new(kind, "", "", false)).Text(), "ask" => LanguageTasks.CommandText(kind),
        "advice" => kind switch { "accepted" => L("prihvaćeno"), "later" => L("odloženo"), _ => Proposals.ReasonText(kind) },
        "near" => kind == "kept" ? L("prihvaćeno") : L("odbijeno"),
        "look" => kind == "stopped" ? L("odustao od komande") : L("komanda ipak izdata"),
        "flisr" => kind == "kept" ? L("odobren") : PlanDecisions.ReasonText(kind), "search" => kind switch { "kept" => L("pravi je bio prvi"), "changed" => L("pravi je bio niže"), _ => L("nije nađeno") },
        "site" => kind == "kept" ? L("važi") : L("više ne važi"),
        "handover" or "plan" or "fill" or "story" or "summary" or "draft" or "needs" or "when" or "length" or "reply" => kind == "kept" ? L("prihvaćen bez izmene") : L("dopunjen ili ispravljen"), _ => ModelDesk.Text(task, kind),
    };

    /// <returns>Null when the answer cannot be read.</returns>
    private static string? KindOf(string task, string answer)
    {
        try
        {
            return task switch
            {
                "call" => JsonSerializer.Deserialize<CallReading>(answer, ModelBook.Json) is { } c ? c.Danger ? "danger" : c.Kind : null,
                "note" => JsonSerializer.Deserialize<NoteReading>(answer, ModelBook.Json)?.Cause,
                "ask" => JsonSerializer.Deserialize<AskCommand>(answer, ModelBook.Json)?.Do,
                _ => answer,
            };
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Telephone numbers and e-mail addresses teach a model nothing. Names and street addresses cannot be found so surely, and stay.</summary>
    public static string Mask(string text) => Phone().Replace(Mail().Replace(text, "[e-mail]"), m => Day().IsMatch(m.Value) ? m.Value : "[tel]");

    [GeneratedRegex(@"[\w.+-]+@[\w-]+(\.[\w-]+)+")]
    private static partial Regex Mail();

    [GeneratedRegex(@"(?<![\w.,:])\+?\d(?:[ /\-()]{0,2}\d){7,14}(?![\w:])")]
    private static partial Regex Phone();

    [GeneratedRegex(@"^(19|20)\d\d-\d\d-\d\d")]
    private static partial Regex Day();
}
