using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

/// <summary>The forms for a trial are filled in in the language of the installation, so the check has to know them in all of them.</summary>
public class DataCheckLanguageTests
{
    public static TheoryData<string> Languages() => new(Lang.All.Select(l => l.Code));

    [Theory, MemberData(nameof(Languages))]
    public void The_filled_in_examples_are_recognised_and_in_order(string language) => Lang.In(language, () =>
    {
        var files = DataForms.Files().Where(f => f.Path.StartsWith(DataForms.Examples) && f.Path.EndsWith(".xlsx")).ToList();
        Assert.Equal(6, files.Count);
        var streams = files.Select(f => (Name: Path.GetFileName(f.Path), Content: (Stream)new MemoryStream(f.Content))).ToList();
        Assert.Equal(Enum.GetValues<DataKind>().Order(), streams.Select(f => Assert.NotNull(DataCheck.Recognise(f.Name, f.Content))).Order());
        var report = DataCheck.Run(streams, new DateTime(2026, 12, 31));
        Assert.DoesNotContain(report.Findings, f => f.Level == MessageLevel.Error);
        return true;
    });

    [Theory, MemberData(nameof(Languages))]
    public void Empty_forms_count_as_not_sent(string language) => Lang.In(language, () =>
    {
        var files = DataForms.Files().Where(f => f.Path.StartsWith(DataForms.Forms + "/") && f.Path.EndsWith(".xlsx"))
            .Select(f => (Name: Path.GetFileName(f.Path), Content: (Stream)new MemoryStream(f.Content))).ToList();
        var report = DataCheck.Run(files, new DateTime(2026, 12, 31));
        Assert.Equal(files.Count, report.Findings.Count(f => f.Text == Lang.L("Obrazac nije popunjen, pa se računa kao da ga nema.")));
        return true;
    });
}
