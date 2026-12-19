using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Translations that the utility checks in Excel and corrects itself.</summary>
public class TextCorrectionTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    [Fact]
    public void A_translation_must_keep_the_places_of_its_values()
    {
        Assert.True(Lang.Fits("Prekid {0} je završen.", "Outage {0} is over."));
        Assert.True(Lang.Fits("{0} od {1}", "{1}: {0}"));
        Assert.True(Lang.Fits("Snaga {0:0.0} kW", "Power {0:0.0} kW"));
        Assert.False(Lang.Fits("Prekid {0} je završen.", "Outage is over."));
        Assert.False(Lang.Fits("Prekid {0} je završen.", "Outage {0} {1} is over."));
        Assert.False(Lang.Fits("Prekid {0} je završen.", "Outage {0 is over."));
        // A plain text may have braces of its own.
        Assert.True(Lang.Fits("\"Mqtt\": { \"Host\"", "\"Mqtt\": { \"Host\""));
        Assert.Equal([0, 1, 1], Lang.Holes("{1} {0:0.0} {1,-5} {{2}}"));
    }

    [Fact]
    public void Texts_go_out_to_Excel_and_come_back_with_corrections()
    {
        var file = ExcelTexts.Export("Deutsch", [("Mreža", "Network", "Netz"), (" h", " h", " Std."), ("Prekid {0}", "Outage {0}", "Unterbrechung {0}")]);
        using var book = new XLWorkbook(new MemoryStream(file));
        var sheet = book.Worksheets.First(s => s.Name != book.Worksheets.First().Name);
        sheet.Cell(2, 3).Value = "Stromnetz";
        var changed = new MemoryStream();
        book.SaveAs(changed);
        changed.Position = 0;
        var (lines, messages) = ExcelTexts.Import(changed);
        Assert.Empty(messages);
        Assert.Equal([("Mreža", "Stromnetz"), (" h", " Std."), ("Prekid {0}", "Unterbrechung {0}")], lines!.Select(l => (l.Key, l.Text)));
    }

    [Fact]
    public async Task An_administrator_corrects_translations_and_they_win_until_cleared()
    {
        var app = Start();
        var key = TextCorrectionDesk.Keys().First(k => Lang.Holes(k).Count == 1 && Lang.Translate("de", k) != k);
        var plain = TextCorrectionDesk.Keys().First(k => Lang.Holes(k).Count == 0 && k.Length > 20);
        var original = Lang.Translate("de", key);
        TextCorrectionDesk Desk(AccessGuard guard) => new(guard, Get<IDbContextFactory<DmsDb>>(app), Get<IAuditLog>(app));
        var dispatcher = Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.Null(await dispatcher.ExportAsync("de"));

        var admin = Desk(await WebTests.SignInAsync(app, "admin", Roles.Administrator));
        var file = await admin.ExportAsync("de");
        Assert.NotNull(file);
        using var book = new XLWorkbook(new MemoryStream(file));
        var sheet = book.Worksheets.First(s => s.RowsUsed().Count() > 100);
        Assert.Equal(TextCorrectionDesk.Keys().Count() + 1, sheet.LastRowUsed()!.RowNumber());
        int RowOf(string text) => sheet.Column(1).CellsUsed().First(c => c.GetString() == text).Address.RowNumber;
        sheet.Cell(RowOf(key), 3).Value = "KORRIGIERT {0}";
        sheet.Cell(RowOf(plain), 3).Value = "Korrigiert ohne Werte";
        // Wrong places are refused, the rest is taken.
        var broken = TextCorrectionDesk.Keys().First(k => Lang.Holes(k).Count == 2);
        sheet.Cell(RowOf(broken), 3).Value = "nur {0}";
        var upload = new MemoryStream();
        book.SaveAs(upload);
        upload.Position = 0;
        try
        {
            var result = await admin.ImportAsync("de", upload);
            Assert.Equal((2, 0), (result.Corrected, result.Restored));
            Assert.Contains(result.Problems, p => p.Level == MessageLevel.Error && p.Place.Contains(RowOf(broken).ToString()));
            Assert.Equal("KORRIGIERT {0}", Lang.Translate("de", key));
            Assert.Equal("Korrigiert ohne Werte", Lang.Translate("de", plain));
            Assert.Equal(2, await admin.CountAsync("de"));
            Assert.Equal(Lang.Original("de", broken), Lang.Translate("de", broken));

            // Kept in the database: a new start reads them again.
            Lang.Correct("de", new Dictionary<string, string>());
            Assert.Equal(original, Lang.Translate("de", key));
            await TextCorrectionDesk.ApplyAsync(app.Services);
            Assert.Equal("KORRIGIERT {0}", Lang.Translate("de", key));

            var cleared = await admin.ClearAsync("de");
            Assert.True(cleared.Ok);
            Assert.Equal(original, Lang.Translate("de", key));
            Assert.Equal(0, await admin.CountAsync("de"));
        }
        finally { Lang.Correct("de", new Dictionary<string, string>()); }
    }
}
