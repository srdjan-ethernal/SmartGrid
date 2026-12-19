using Microsoft.EntityFrameworkCore;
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
