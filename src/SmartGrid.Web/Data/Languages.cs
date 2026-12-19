using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Import;
using SmartGrid.Core;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>The language of the whole installation: chosen by an administrator, kept in the database.</summary>
public sealed class LanguageDesk(AccessGuard guard, IDbContextFactory<DmsDb> factory, IAuditLog log)
{
    public const string Setting = "Language";

    public async Task<CommandResult> ChooseAsync(string code)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return new(false, L("Ovo može samo administrator."));
        if (Lang.Find(code) is not { } language) return new(false, L("Taj jezik ne postoji."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Settings.FirstOrDefaultAsync(s => s.Key == Setting) is { } row) row.Value = language.Code;
        else db.Settings.Add(new SettingRow { Key = Setting, Value = language.Code });
        await db.SaveChangesAsync();
        Lang.Use(language.Code);
        log.Audit(user.UserName!, L($"Jezik sistema: {language.Name}"));
        return new(true, L($"Sistem sada radi na jeziku {language.Name}. Otvorene strane treba osvežiti."));
    }

    /// <summary>At start: the language saved in the database, else the one from the settings, else English.</summary>
    public static async Task ApplyAsync(IServiceProvider services, string? configured, CancellationToken cancel = default)
    {
        string? saved = null;
        try
        {
            await using var db = await services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync(cancel);
            saved = (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == Setting, cancel))?.Value;
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex)) { }
        Lang.Use(saved ?? configured ?? Lang.Default);
    }
}

/// <summary>What a file of texts changed: corrections taken, returned to the original, and rows refused with their reason.</summary>
public sealed record TextImportResult(bool Ok, string Message, int Corrected, int Restored, int Unchanged, IReadOnlyList<ImportMessage> Problems);

/// <summary>
/// Translations corrected by the utility itself: the texts of a language go out to Excel, and the file comes back with the
/// corrections, which win over the translations that came with the system. Kept in the database, one setting for each language.
/// </summary>
public sealed class TextCorrectionDesk(AccessGuard guard, IDbContextFactory<DmsDb> factory, IAuditLog log)
{
    public const string Prefix = "Texts:";

    /// <summary>Every text of the system, in the order of its English translation's catalog.</summary>
    public static IEnumerable<string> Keys() => Lang.Catalog(Lang.Default).Keys.Order(StringComparer.Ordinal);

    public async Task<byte[]?> ExportAsync(string code)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null || Lang.Find(code) is not { } language) return null;
        return ExcelTexts.Export(language.Name, Keys().Select(k => (k, Lang.Translate(Lang.Default, k), Lang.Translate(language.Code, k))));
    }

    public async Task<int> CountAsync(string code)
    {
        await using var db = await factory.CreateDbContextAsync();
        return Read(await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == Prefix + code)).Count;
    }

    public async Task<TextImportResult> ImportAsync(string code, Stream file)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return new(false, L("Ovo može samo administrator."), 0, 0, 0, []);
        if (Lang.Find(code) is not { } language) return new(false, L("Taj jezik ne postoji."), 0, 0, 0, []);
        var (lines, messages) = ExcelTexts.Import(file);
        if (lines is null) return new(false, L("Datoteka nije primljena."), 0, 0, 0, messages);
        var problems = messages.ToList();
        var known = Keys().ToHashSet(StringComparer.Ordinal);
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == Prefix + language.Code);
        var fixes = Read(row);
        var (corrected, restored, unchanged) = (0, 0, 0);
        foreach (var line in lines)
        {
            var place = L($"Red {line.Row}");
            if (!known.Contains(line.Key))
            {
                problems.Add(new(MessageLevel.Warning, place, L("Sistem nema takav srpski tekst; red je preskočen.")));
                continue;
            }
            var original = Lang.Original(language.Code, line.Key);
            if (line.Text.Trim().Length == 0 || line.Text == original)
            {
                if (fixes.Remove(line.Key)) restored++;
                else unchanged++;
                continue;
            }
            if (fixes.TryGetValue(line.Key, out var before) && before == line.Text)
            {
                unchanged++;
                continue;
            }
            if (!Lang.Fits(line.Key, line.Text))
            {
                problems.Add(new(MessageLevel.Error, place, L($"Mesta za vrednosti se ne slažu sa srpskim tekstom „{line.Key}“; prevod nije primljen.")));
                continue;
            }
            fixes[line.Key] = line.Text;
            corrected++;
        }
        if (corrected + restored > 0)
        {
            var json = JsonSerializer.Serialize(fixes);
            if (row is null) db.Settings.Add(new SettingRow { Key = Prefix + language.Code, Value = json });
            else row.Value = json;
            if (fixes.Count == 0 && row is not null) db.Settings.Remove(row);
            await db.SaveChangesAsync();
            Lang.Correct(language.Code, fixes);
            log.Audit(user.UserName!, L($"Ispravke prevoda, {language.Name}: {corrected} novih, {restored} vraćeno na prvobitni tekst; ukupno {fixes.Count} ispravki"));
        }
        var message = L($"Primljeno: {corrected} ispravki, {restored} vraćeno na prvobitni tekst, {unchanged} bez promene.");
        return new(problems.All(p => p.Level != MessageLevel.Error) || corrected + restored > 0, message, corrected, restored, unchanged, problems);
    }

    /// <summary>Removes every correction of a language: its texts are again those that came with the system.</summary>
    public async Task<CommandResult> ClearAsync(string code)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return new(false, L("Ovo može samo administrator."));
        if (Lang.Find(code) is not { } language) return new(false, L("Taj jezik ne postoji."));
        await using var db = await factory.CreateDbContextAsync();
        var count = await db.Settings.Where(s => s.Key == Prefix + language.Code).ExecuteDeleteAsync();
        Lang.Correct(language.Code, new Dictionary<string, string>());
        if (count > 0) log.Audit(user.UserName!, L($"Obrisane ispravke prevoda, {language.Name}"));
        return new(true, L($"Tekstovi na jeziku {language.Name} su ponovo oni koji su došli sa sistemom."));
    }

    /// <summary>At start: the corrections of every language from the database.</summary>
    public static async Task ApplyAsync(IServiceProvider services, CancellationToken cancel = default)
    {
        try
        {
            await using var db = await services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync(cancel);
            foreach (var row in await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(Prefix)).ToListAsync(cancel))
                if (Lang.Find(row.Key[Prefix.Length..]) is { } language) Lang.Correct(language.Code, Read(row));
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex)) { }
    }

    private static Dictionary<string, string> Read(SettingRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Value)) return new(StringComparer.Ordinal);
        try { return new(JsonSerializer.Deserialize<Dictionary<string, string>>(row.Value) ?? [], StringComparer.Ordinal); }
        catch (JsonException) { return new(StringComparer.Ordinal); }
    }
}
