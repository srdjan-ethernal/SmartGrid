using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>What an import would do. Nothing is imported while there are problems.</summary>
public sealed record AssetImportPreview(int New, int Changed, int Same, IReadOnlyList<ImportMessage> Problems);

public sealed partial class AssetDesk
{
    public async Task<AssetImportPreview> PreviewAsync(IReadOnlyList<AssetLine> lines)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await MergeAsync(db, lines, "");
    }

    public Task<AssetResult> ImportAsync(IReadOnlyList<AssetLine> lines, string fileName) => WriteAsync(Administrators, async (db, user) =>
    {
        // Somebody may have changed the equipment since the preview, so everything is checked again.
        var result = await MergeAsync(db, lines, user);
        if (result.Problems.Count > 0) return new(false, L("Spisak više ne odgovara evidenciji. Izaberi datoteku ponovo."));
        await db.SaveChangesAsync();
        host.Audit(user, L($"Uvezen spisak opreme {OutageDesk.Clip(fileName, 100)}: novih {result.New}, izmenjenih {result.Changed}"));
        return new(true, L($"Spisak je uvezen. Novih: {result.New}, izmenjenih: {result.Changed}, bez promene: {result.Same}."));
    });

    /// <summary>Applies the lines to the context without saving it.</summary>
    private async Task<AssetImportPreview> MergeAsync(DmsDb db, IReadOnlyList<AssetLine> lines, string user)
    {
        var scope = engine.Scope;
        var problems = new List<ImportMessage>();
        var existing = (await db.Assets.Where(a => a.Scope == scope).ToListAsync())
            .DistinctBy(a => a.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(a => a.Code, StringComparer.OrdinalIgnoreCase);
        var rated = (await db.AssetRecords.AsNoTracking()
                .Where(r => r.Rating != null && r.WithdrawnBy == "" && db.Assets.Any(a => a.Id == r.AssetId && a.Scope == scope))
                .Select(r => new { r.AssetId, r.Date, r.Rating }).ToListAsync())
            .Select(r => (r.AssetId, r.Date, r.Rating!.Value)).ToHashSet();
        var busy = (await db.Orders.Where(o => o.Scope == scope && o.AssetId != null && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
            .Select(o => o.AssetId!.Value).ToListAsync()).ToHashSet();
        var (added, changed, same) = (0, 0, 0);
        foreach (var line in lines)
        {
            var old = existing.GetValueOrDefault(OutageDesk.Clip(line.Code, 60));
            var before = old is null ? new() : AssetInput.From(old);
            var input = Combine(before, line);
            if (Obstacle(line, input, old, busy) is { } obstacle)
            {
                problems.Add(new(MessageLevel.Error, L($"Oprema, red {line.Row}"), obstacle));
                continue;
            }
            var asset = old;
            if (asset is null)
            {
                asset = new() { Scope = scope };
                Fill(asset, input);
                asset.Records.Add(Change(user, L("Uvezeno iz Excela"), null));
                db.Assets.Add(asset);
                existing.Add(asset.Code, asset);
            }
            else
            {
                var probe = new AssetRow();
                Fill(probe, input);
                if (AssetInput.From(probe) != before) Update(asset, input, user, L("Izmenjeno uvozom iz Excela"));
            }
            if (line is { Rating: { } rating, RatedOn: { } on } && (old is null || !rated.Contains((old.Id, on, rating))))
                asset.Records.Add(new() { Date = on, Kind = AssetRecordKind.Inspection, Rating = rating, Text = L("Ocena iz uvezenog spiska"), User = user });
            if (old is null) added++;
            else if (asset.Records.Count > 0) changed++;
            else same++;
        }
        // Checked at the end, because a list may move equipment from one switch to another.
        foreach (var group in existing.Values.Where(IsAlone).GroupBy(a => a.Element, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add(new(MessageLevel.Error, group.Key, L($"Na jednom aparatu ne može da bude više opreme u pogonu: {string.Join(", ", group.Select(a => a.Code))}.")));
        return new(added, changed, same, problems);
    }

    /// <summary>An empty cell keeps what is already known.</summary>
    private static AssetInput Combine(AssetInput old, AssetLine line)
    {
        var status = line.Status ?? old.Status;
        return new()
        {
            Code = old.Code == "" ? line.Code : old.Code, Kind = line.Kind ?? old.Kind, Status = status, Name = line.Name ?? old.Name, Element = line.Element ?? old.Element,
            Location = line.Location ?? old.Location, Manufacturer = line.Manufacturer ?? old.Manufacturer, Type = line.Type ?? old.Type, Serial = line.Serial ?? old.Serial,
            YearMade = line.YearMade ?? old.YearMade, InstalledOn = line.InstalledOn ?? old.InstalledOn, RatedValue = line.RatedValue ?? old.RatedValue,
            LengthKm = line.LengthKm ?? old.LengthKm, Note = line.Note ?? old.Note,
            // Equipment that is used again loses the old date.
            RetiredOn = line.RetiredOn ?? (status == AssetStatus.Retired ? old.RetiredOn : null),
        };
    }

    private string? Obstacle(AssetLine line, AssetInput input, AssetRow? old, HashSet<int> busy) =>
        old is null && line.Kind is null ? L("Za novu opremu upiši vrstu.")
        : Problem(input, old) is { } problem ? problem
        : (line.Rating is null) != (line.RatedOn is null) ? L("Datum pregleda i ocena se upisuju zajedno.")
        : line.Rating is < 1 or > 5 ? L("Ocena mora da bude od 1 do 5.")
        : line.RatedOn > Today || line.RatedOn < input.InstalledOn || line.RatedOn?.Year < 1950 ? L("Datum pregleda nije moguć.")
        : old is not null && input.Status == AssetStatus.Retired && old.Status != AssetStatus.Retired && busy.Contains(old.Id)
            ? L("Za ovu opremu postoji otvoren nalog, pa ne može da se rashoduje.") : null;
}
