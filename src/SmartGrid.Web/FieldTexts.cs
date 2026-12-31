using System.Text.Json;
using SmartGrid.Core;

namespace SmartGrid.Web;

/// <summary>The texts of the scripts of the crew's phone (teren.js, teren-sw.js), in the language of the installation.</summary>
public static class FieldTexts
{
    public const string Path = "/teren/jezik.js";

    public static Dictionary<string, string> Texts() => new()
    {
        ["Na telefonu čeka slanje {0} radnji. Odjavom se brišu i neće stići do dispečera. Odjaviti se?"] = L("Na telefonu čeka slanje {0} radnji. Odjavom se brišu i neće stići do dispečera. Odjaviti se?"),
        ["Šalje se…"] = L("Šalje se…"),
        ["Ova datoteka ne može da se otvori kao slika."] = L("Ova datoteka ne može da se otvori kao slika."),
        ["Nema signala. Ovo ne može da čeka: pozovi dispečera telefonom i javi mu to."] = L("Nema signala. Ovo ne može da čeka: pozovi dispečera telefonom i javi mu to."),
        ["Nema signala: sačuvano na telefonu. Šalje se samo čim se veza vrati."] = L("Nema signala: sačuvano na telefonu. Šalje se samo čim se veza vrati."),
        ["Sačuvano na telefonu, šalje se posle onoga što već čeka."] = L("Sačuvano na telefonu, šalje se posle onoga što već čeka."),
        ["Nije upisano. Ponovo učitaj stranicu, uneto ostaje."] = L("Nije upisano. Ponovo učitaj stranicu, uneto ostaje."),
        ["Čeka slanje: {0}"] = L("Čeka slanje: {0}"),
        ["{0} nalog {1}: {2}"] = L("{0} nalog {1}: {2}"),
        [" — nije prihvaćeno: {0}"] = L(" — nije prihvaćeno: {0}"),
        [" — čeka signal"] = L(" — čeka signal"),
        ["prethodna radnja za ovaj nalog nije prihvaćena, pa ni ova nije poslata"] = L("prethodna radnja za ovaj nalog nije prihvaćena, pa ni ova nije poslata"),
        ["Prijava je istekla. Prijavi se ponovo na ovom telefonu, pa se sačuvano šalje samo."] = L("Prijava je istekla. Prijavi se ponovo na ovom telefonu, pa se sačuvano šalje samo."),
        ["Nije prihvaćeno. Proveri nalog, pa uradi ponovo ako treba."] = L("Nije prihvaćeno. Proveri nalog, pa uradi ponovo ako treba."),
        ["Poslato sa telefona: {0}."] = L("Poslato sa telefona: {0}."),
        ["Nema veze od {0}. Ne zna se da li je mesto rada i dalje bezbedno. Pozovite dispečera pre nego što nastavite."] = L("Nema veze od {0}. Ne zna se da li je mesto rada i dalje bezbedno. Pozovite dispečera pre nego što nastavite."),
        ["Nema veze od {0}. Spisak može da bude star."] = L("Nema veze od {0}. Spisak može da bude star."),
        ["Nalog je u međuvremenu izmenjen. Ponovo učitaj stranicu, uneto ostaje upisano."] = L("Nalog je u međuvremenu izmenjen. Ponovo učitaj stranicu, uneto ostaje upisano."),
        ["Prvo napiši šta je urađeno."] = L("Prvo napiši šta je urađeno."),
        ["Čitam…"] = L("Čitam…"),
        ["Nema signala. Popuni polja ručno."] = L("Nema signala. Popuni polja ručno."),
        ["Nije pročitano. Popuni polja ručno."] = L("Nije pročitano. Popuni polja ručno."),
        ["Pročitano. Proveri pre slanja, sve može da se ispravi."] = L("Pročitano. Proveri pre slanja, sve može da se ispravi."),
        ["U tekstu nije nađeno ništa za popunjavanje."] = L("U tekstu nije nađeno ništa za popunjavanje."),
        ["Utrošen materijal"] = L("Utrošen materijal"),
        ["Ukloni"] = L("Ukloni"),
        ["Nema veze"] = L("Nema veze"),
        ["Ova strana nije sačuvana na telefonu."] = L("Ova strana nije sačuvana na telefonu."),
        ["Moji nalozi"] = L("Moji nalozi"),
        ["se otvaraju i bez signala ako su jednom učitani."] = L("se otvaraju i bez signala ako su jednom učitani."),
        ["Za hitno pozovi dispečera."] = L("Za hitno pozovi dispečera."),
    };

    /// <summary>A script that works in a page and in the service worker alike; it holds no data, so anyone may load it.</summary>
    public static string Script() =>
        $"self.dmsText = {JsonSerializer.Serialize(Texts())};\nself.dmsLang = {JsonSerializer.Serialize(Lang.Current.Code)};\nself.dmsDir = {JsonSerializer.Serialize(Lang.Current.RightToLeft ? "rtl" : "ltr")};\n";

    public static void MapFieldTexts(this IEndpointRouteBuilder app) =>
        app.MapGet(Path, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Text(Script(), "text/javascript; charset=utf-8");
        }).AllowAnonymous();
}
