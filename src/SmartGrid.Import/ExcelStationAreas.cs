using ClosedXML.Excel;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>Customers who must be told about an outage on their own, because people depend on them.</summary>
public enum KeyCustomerKind { Health, Water, Heating, School, Care, Industry, Other }

/// <summary>Where a station supplies: the settlement and its streets, as they are written in an announcement.</summary>
/// <param name="Streets">As written in the file, separated by commas. Empty when the whole settlement is meant.</param>
public sealed record AreaLine(int Row, string Station, string Place, string Streets = "");

/// <summary>An institution or company supplied from a station. No private persons.</summary>
public sealed record KeyCustomerLine(int Row, string Station, string Name, KeyCustomerKind Kind, string Contact = "");

/// <summary>Reads and writes the areas of the stations and the key customers, for announcements of planned outages.</summary>
public static class ExcelStationAreas
{
    private const string AreaSheet = "Područja", CustomerSheet = "Važni potrošači";
    private const string Station = "Stanica", Place = "Naselje", Streets = "Ulice", Name = "Naziv", Kind = "Vrsta", Contact = "Kontakt";
    public const int MaxStreets = 2000, MaxName = 200, MaxContact = 200;

    public static readonly (string Text, KeyCustomerKind Value)[] Kinds =
    [
        ("Zdravstvo", KeyCustomerKind.Health), ("Vodovod i kanalizacija", KeyCustomerKind.Water), ("Grejanje", KeyCustomerKind.Heating),
        ("Škola i vrtić", KeyCustomerKind.School), ("Socijalna zaštita", KeyCustomerKind.Care), ("Privreda", KeyCustomerKind.Industry), ("Ostalo", KeyCustomerKind.Other),
    ];

    public static string Text(this KeyCustomerKind kind) => L(Kinds.First(k => k.Value == kind).Text);

    public static (IReadOnlyList<AreaLine>? Areas, IReadOnlyList<KeyCustomerLine>? Customers, IReadOnlyList<ImportMessage> Messages) Import(Stream stream)
    {
        var messages = new List<ImportMessage>();
        var read = Open(stream, messages, Read);
        return messages.Any(m => m.Level == MessageLevel.Error) || read is null ? (null, null, messages) : (read.Areas, read.Customers, messages);
    }

    private sealed record Lines(List<AreaLine> Areas, List<KeyCustomerLine> Customers);

    private static Lines? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        if (Table.Open(book, AreaSheet, messages, Station, Place) is not { } areas) return null;
        var result = new Lines([], []);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in areas.Rows())
        {
            var (station, place, streets) = (r.Text(Station), r.Text(Place), r.Text(Streets) ?? "");
            if (station is null) r.Error(Station, L("nedostaje vrednost"));
            else if (!seen.TryAdd(station, r.Index)) r.Error(Station, L($"„{station}“ već postoji u redu {seen[station]}"));
            if (place is null) r.Error(Place, L("nedostaje vrednost"));
            if (streets.Length > MaxStreets) r.Error(Streets, L($"najviše {MaxStreets} znakova"));
            if (station is not null && place is not null) result.Areas.Add(new(r.Index, station, place, streets));
            if (messages.Count >= 100) return result;
        }
        if (Table.Optional(book, CustomerSheet, messages, Station, Name, Kind) is { } customers)
            foreach (var r in customers.Rows())
            {
                var (station, name, contact) = (r.Text(Station), r.Text(Name), r.Text(Contact) ?? "");
                var kind = r.Choice(Kind, Kinds);
                if (station is null) r.Error(Station, L("nedostaje vrednost"));
                if (name is null) r.Error(Name, L("nedostaje vrednost"));
                else if (name.Length > MaxName) r.Error(Name, L($"najviše {MaxName} znakova"));
                if (r.Text(Kind) is null) r.Error(Kind, L("nedostaje vrednost"));
                if (contact.Length > MaxContact) r.Error(Contact, L($"najviše {MaxContact} znakova"));
                if (station is not null && name is not null && kind is { } k) result.Customers.Add(new(r.Index, station, name, k, contact));
                if (messages.Count >= 100) return result;
            }
        if (result.Areas.Count == 0 && result.Customers.Count == 0 && messages.Count == 0)
            messages.Add(new(MessageLevel.Error, Say(AreaSheet), L("List nema nijedan red sa podacima.")));
        return result;
    }

    public static byte[] Export(IEnumerable<AreaLine> areas, IEnumerable<KeyCustomerLine> customers)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, AreaSheet, [Station, Place, Streets], areas.Select(a => (XLCellValue[])[a.Station, a.Place, a.Streets == "" ? Blank.Value : a.Streets]));
        Write(book, CustomerSheet, [Station, Name, Kind, Contact],
            customers.Select(c => (XLCellValue[])[c.Station, c.Name, c.Kind.Text(), c.Contact == "" ? Blank.Value : c.Contact]),
            (Kind, string.Join(",", Kinds.Select(k => k.Text))));
        return Save(book);
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjavaju područja stanica i važni potrošači",
        "Od ovih podataka sistem pravi najavu planiranog isključenja: koja naselja i ulice ostaju bez napona i koga treba posebno obavestiti.",
        "",
        "List „Područja“: jedan red za svaku stanicu.",
        "Stanica: šifra trafostanice u aktivnoj mreži.",
        "Naselje: naselje ili deo grada, kako se piše u najavi (na primer Vračar ili Ovča).",
        "Ulice: ulice koje stanica napaja, odvojene zarezom, sa brojevima ako se ulica deli (na primer Lipa 1-25, Javorova). Prazno znači celo naselje.",
        "",
        "List „Važni potrošači“: ustanove i preduzeća koje treba posebno obavestiti, na primer dom zdravlja, pumpa vodovoda ili toplana.",
        "Stanica i Naziv su obavezni. Vrsta je jedna od ponuđenih. Kontakt je telefon ili mejl dežurne službe ustanove.",
        "Ovde se ne upisuju privatna lica ni lični podaci, ni potrošači sa medicinskim aparatima kod kuće. Te podatke vodi distribucija posebno.",
        "",
        "Uvoz zamenjuje oba dosadašnja spiska. Redovi čija stanica ne postoji u mreži ne uvoze se i navode se posle uvoza.",
    ];
}
