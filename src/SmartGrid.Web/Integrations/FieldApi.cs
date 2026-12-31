using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Integrations;

/// <summary>What the crew's pages send and ask for. The pages are ordinary ones, because a phone in a pocket keeps no connection.</summary>
public static partial class FieldApi
{
    public const string Root = "/teren";

    /// <param name="Verzija">After a change, the version of the order: the next action that waited on the phone is sent with it.</param>
    private sealed record Answer(bool Ok, string Poruka, int? Verzija = null);

    [GeneratedRegex("^/nalozi/[0-9]+/slike/[0-9]+$")]
    private static partial Regex PhotoPath();

    /// <summary>The only parts of the region a crew may reach. Everything else, also what is added later, is closed to it.</summary>
    public static bool IsOpenToCrews(PathString path) =>
        path.StartsWithSegments(Root) || path.StartsWithSegments("/nalog") || PhotoPath().IsMatch(path.Value ?? "");

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup(Root).RequireAuthorization(p => p.RequireRole(Roles.Crew));

        group.MapGet("/stanje", (WorkOrders orders) => SafelyAsync(async () =>
            await orders.MineAsync() is { } work ? Results.Json(new { Oznaka = work.Mark }) : Results.Json(new Answer(false, L("Prijava više ne važi.")), statusCode: 403)));

        group.MapGet("/nalozi/{id:int}/stanje", (int id, WorkOrders orders) => SafelyAsync(async () =>
        {
            if (await orders.FindMineAsync(id) is not { } order) return Results.Json(new Answer(false, L("Nalog više nije dodeljen tvojoj ekipi.")), statusCode: 403);
            var site = orders.Site(order);
            return Results.Json(new
            {
                Oznaka = orders.Mark(order), Mesto = site.Safety.ToString().ToLowerInvariant(),
                Tekst = site.Text, Vreme = site.Time.ToString("HH:mm:ss"),
            });
        }));

        group.MapPost("/nalozi/{id:int}/radnja", (int id, WorkOrders orders, [FromForm] string radnja, [FromForm] int verzija, [FromForm] int? stavka,
            [FromForm] string? tekst, [FromForm] string? broj, [FromForm] string? jedinica, [FromForm] string? uzrok, [FromForm] string? ocena,
            [FromForm] string? procitano, HttpRequest request) => SafelyAsync(async () =>
            await WithVersionAsync(orders, id, await (radnja switch
            {
                "krenuli" => orders.DepartAsync(id, verzija),
                "dozvola" => orders.AskPermissionAsync(id, verzija),
                "pocinjemo" => orders.BeginAsync(id, verzija),
                "prekini" => orders.PauseAsync(id, tekst ?? "", verzija),
                "manipulacija" => orders.ReportSwitchingAsync(id, stavka ?? 0, verzija),
                "korak" => orders.SetStepAsync(id, stavka ?? 0, true, verzija),
                "korak-ponisti" => orders.SetStepAsync(id, stavka ?? 0, false, verzija),
                "materijal" => orders.AddMaterialAsync(id, tekst ?? "", Number(broj), jedinica ?? "", verzija),
                "materijal-ukloni" => orders.RemoveMaterialAsync(id, stavka ?? 0, verzija),
                "beleska" => orders.AddNoteAsync(id, tekst ?? "", verzija),
                "mesto-kvara" => orders.ReportFaultPlaceAsync(id, Number(broj), verzija),
                "pregled" => orders.AnswerAsync(id, stavka ?? -1, broj == "1", tekst ?? "", verzija),
                "zavrsi" => orders.FinishAsync(id, tekst ?? "", Number(broj), int.TryParse(ocena, out var rating) ? rating : null,
                    Enum.TryParse<OutageCause>(uzrok, out var cause) ? cause : null, verzija,
                    Materials(request.Form), procitano == "1"),
                _ => Task.FromResult(new CommandResult(false, L("Nepoznata radnja."))),
            }))));

        // Only reads the sentence. The crew looks at what was understood, and sends it with the end of the work.
        group.MapPost("/nalozi/{id:int}/procitaj", (int id, WorkOrders orders, [FromForm] string? tekst) => SafelyAsync(async () =>
            await orders.ReadReportAsync(id, tekst ?? "") is not { } read ? Results.Json(new Answer(false, L("Nalog više nije dodeljen tvojoj ekipi.")), statusCode: 403) : Results.Json(new
            {
                Ok = true, Uzrok = ModelDesk.CauseOf(read.Note) is var cause and not OutageCause.Unknown ? cause.ToString() : "", Sati = read.PersonHours?.ToString("0.##"),
                Materijal = read.Materials.Select(m => new { Naziv = m.Name, Kolicina = m.Quantity.ToString("0.###"), Mera = m.Unit }), Nejasno = read.Unclear,
                Dolazak = read.Note.State != "fixed" || read.Note.Follow ? L("Zapisano je da treba ponovo doći: dispečer dobija predlog za trajnu popravku.") : "",
            })));

        group.MapPost("/nalozi/{id:int}/slika", (int id, WorkOrders orders, IFormFile slika) => SafelyAsync(async () =>
        {
            if (slika.Length > WorkOrders.MaxPhotoBytes) return Result(new(false, L("Slika je veća od 5 MB.")));
            using var memory = new MemoryStream();
            await slika.CopyToAsync(memory);
            return Result(await orders.AddPhotoAsync(id, memory.ToArray()));
        }));

        // For the dispatcher as well as for the crew, so the order itself is checked.
        app.MapGet("/nalozi/{id:int}/slike/{photo:int}", async (int id, int photo, WorkOrders orders, HttpContext context) =>
        {
            if (await orders.PhotoAsync(id, photo) is not { } row) return Results.NotFound();
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.Bytes(row.Data, row.ContentType);
        });
    }

    /// <summary>People write a decimal comma or a point, whatever the language of the phone is; never an exponent.</summary>
    /// <summary>Rows of the same three fields, in the order of the page.</summary>
    private static IReadOnlyList<FilledMaterial> Materials(IFormCollection form) =>
        [.. form["materijal"].Select((name, i) => new FilledMaterial(name ?? "", Number(form["kolicina"].ElementAtOrDefault(i)), form["mera"].ElementAtOrDefault(i) ?? ""))];

    private static double Number(string? text) =>
        text is not null && !text.Contains('e', StringComparison.OrdinalIgnoreCase) && NumberText.Read(text) is { } value && value >= 0 ? value : double.NaN;

    private static async Task<IResult> WithVersionAsync(WorkOrders orders, int id, CommandResult result) =>
        !result.Ok ? Result(result) : Results.Json(new Answer(true, result.Message, (await orders.FindMineAsync(id))?.Version));

    private static IResult Result(CommandResult result) => Results.Json(new Answer(result.Ok, result.Message), statusCode: result.Ok ? 200 : 409);

    private static async Task<IResult> SafelyAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            return Results.Json(new Answer(false, L("Baza ne odgovara. Pokušaj ponovo, a za hitno pozovi dispečera.")), statusCode: 503);
        }
    }
}
