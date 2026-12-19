namespace SmartGrid.Web;

/// <summary>
/// Texts the code translates through a variable (<c>L(step.Text)</c>, <c>L(useful.Kind)</c>, validation messages, sources of the journal): named here so
/// that the list of texts to translate, which is read from the code, has them.
/// </summary>
internal static class TextKeys
{
    internal static string[] All() =>
    [
        L("Mesto rada odvojeno sa svih strana, aparati osigurani od ponovnog uključenja"),
        L("Utvrđeno beznaponsko stanje na mestu rada"),
        L("Postavljeno uzemljenje i kratak spoj"),
        L("Mesto rada ograđeno od delova pod naponom"),
        L("Posle rada: uklonjeni uzemljenje i alat, svi ljudi su napustili mesto rada"),
        L("položaj prekidača"),
        L("položaj rastavljača"),
        L("komanda aparata"),
        L("prorada prekostrujne zaštite"),
        L("pobuda prekostrujne zaštite"),
        L("isključenje zaštite"),
        L("prorada zemljospojne zaštite"),
        L("indikator kvara"),
        L("aktivna snaga"),
        L("reaktivna snaga"),
        L("struje faza"),
        L("fazni naponi"),
        L("linijski naponi"),
        L("frekvencija"),
        L("položaj regulacione sklopke"),
        L("temperatura"),
        L("alarm temperature transformatora"),
        L("Unesi trenutnu lozinku."),
        L("Unesi novu lozinku."),
        L("Lozinke se ne poklapaju."),
        L("Unesi ime i prezime."),
        L("Unesi korisničko ime."),
        L("Unesi lozinku."),
        L("Upiši kod."),
        L("Alarm"),
        L("Centar"),
        L("Ekipa"),
        L("FLISR"),
        L("Sistem"),
        L("Vežba"),
        L("Zaštita"),
        L("Oprema"),
        L("Održavanje"),
        L("Probni rad"),
        L("Puštanje u rad"),
        L("javna strana"),
        L("ostrvo"),
        L("Čuvanje podataka"),
    ];
}
