using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>
/// What a customer who has called may be told, in any language of the system. Without the names of stations and numbers of outages, which
/// mean nothing to people, and without anything that is not known.
/// </summary>
/// <param name="Since">When the outage of this customer began; null when none is known.</param>
/// <param name="Live">The station of the customer has supply.</param>
/// <param name="Part">Another part of the same station has no supply, and it is not known on which one the customer is.</param>
/// <param name="Said">When a dispatcher expects the supply back.</param>
/// <param name="Guess">By similar outages, when no dispatcher has said it.</param>
/// <param name="Crew">State of the order for this outage, null without one.</param>
/// <param name="Medical">Somebody depends on a medical device.</param>
public sealed record CallReply(CallKind Kind, DateTime Now, DateTime? Since, bool Live, bool Part, DateTime? Said, RestorationEstimate? Guess, OrderStatus? Crew, bool Medical)
{
    /// <summary>The language the call was written in, when the text tells.</summary>
    public string? Language { get; init; }

    public string Text(string code) => Lang.In(code, () => string.Join(" ", Lines()));

    /// <summary>The signs say that the fault is in the network, see <see cref="CallSide"/>.</summary>
    public bool InNetwork { get; init; }

    private IEnumerable<string> Lines()
    {
        if (Kind == CallKind.Danger)
        {
            yield return L("Hvala što ste javili. Udaljite se i ne dirajte ništa, ni žicu ni ono što ona dodiruje.");
            yield return L("Zadržite i druge ljude podalje dok ekipa ne stigne. Ako je neko povređen, odmah zovite hitnu pomoć.");
        }
        else if (Kind == CallKind.NoSupply && Since is { } since)
        {
            yield return since.Date == Now.Date ? L($"Znamo za prekid u Vašem delu mreže. Struje nema od {since:HH:mm}.") : L($"Znamo za prekid u Vašem delu mreže. Struje nema od {ShowShortTime(since)}.");
            if (Crew is OrderStatus.Working) yield return L("Ekipa već radi na kvaru.");
            else if (Crew is OrderStatus.EnRoute) yield return L("Ekipa je na putu.");
            if (Said is { } said && said > Now) yield return L($"Očekujemo da se struja vrati oko {Time(said)}.");
            else if (Guess is { } g) yield return L($"Po ranijim sličnim prekidima, struja se obično vrati između {Time(g.Early)} i {Time(g.Late)}. To je procena, ne obećanje.");
            else yield return L("Još ne znamo kada će se struja vratiti.");
        }
        else if (Kind == CallKind.NoSupply && !Live) yield return L("Vidimo da u Vašem delu mreže nema struje i upravo tražimo uzrok. Još ne znamo kada će se vratiti.");
        else if (Kind == CallKind.NoSupply && Part) yield return L("U delu mreže u Vašem kraju nema struje. Pročitajte nam broj mernog mesta sa računa, da proverimo da li ste i Vi na tom delu.");
        else if (Kind == CallKind.NoSupply && InNetwork) yield return L("Kvar je verovatno na mreži, a ne kod Vas. Prijavu smo zabeležili. Još ne znamo kada će se struja vratiti.");
        else if (Kind == CallKind.NoSupply)
        {
            yield return L("Po našim podacima u Vašem kraju ima struje, pa je kvar verovatno u kući ili na priključku.");
            yield return L("Proverite osigurače i pitajte komšije da li imaju struju. Ako su osigurači u redu ili ni komšije nemaju struju, javite nam ponovo.");
        }
        else if (Kind == CallKind.BadVoltage) yield return L("Prijava je zabeležena. Dok ne proverimo napon, isključite osetljive uređaje iz utičnice.");
        else yield return L("Hvala, prijava je zabeležena.");
        if (Medical) yield return L("Ako neko zavisi od medicinskog uređaja, proverite koliko traje baterija i na vreme zovite hitnu pomoć.");
    }

    private string Time(DateTime t) => t.Date == Now.Date ? t.ToString("HH:mm") : ShowShortTime(t);
}
