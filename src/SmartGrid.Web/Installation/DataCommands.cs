using SmartGrid.Import;

namespace SmartGrid.Web.Installation;

/// <summary>Work with the data for a trial without a database and without a browser, so that a utility can do it before it gets the system.</summary>
public static class DataCommands
{
    public const string Check = "proveri-podatke", Forms = "obrasci";
    public const string ReportFolder = "Izveštaj", ReportName = "Provera podataka";

    private static readonly string[] Extensions = [".xlsx", ".csv", ".txt", ".xml", ".rdf", ".zip"];

    /// <returns>0 when everything can be imported, 1 when something cannot, 2 when nothing was checked.</returns>
    public static int CheckFolder(string folder, TextWriter output, TimeProvider clock)
    {
        var copies = new List<(string Name, Stream Content)>();
        try
        {
            folder = Path.GetFullPath(folder);
            if (!Directory.Exists(folder))
            {
                output.WriteLine(L($"Fascikla {folder} ne postoji."));
                return 2;
            }
            // Excel keeps a small hidden file next to every open workbook.
            var files = Directory.GetFiles(folder).Where(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && !Path.GetFileName(f).StartsWith("~$")).Order().ToList();
            if (files.Count == 0)
            {
                output.WriteLine(L($"U fascikli {folder} nema datoteka sa podacima ({string.Join(", ", Extensions)}). Podfascikle se ne čitaju."));
                return 2;
            }
            output.WriteLine(L($"Proveravam {files.Count} datoteka…"));
            foreach (var file in files)
            {
                // Also when somebody has it open in Excel.
                using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var copy = new MemoryStream();
                copies.Add((Path.GetFileName(file), copy));
                source.CopyTo(copy);
                copy.Position = 0;
            }
            var report = DataCheck.Run(copies, clock.GetLocalNow().DateTime);

            output.WriteLine();
            output.WriteLine(DataReportFiles.Summary(report) + L($" Grešaka: {report.Errors}, upozorenja: {report.Warnings}."));
            output.WriteLine();
            foreach (var c in report.Capabilities) output.WriteLine($"  {DataReportFiles.Name(c.State),-10} {c.Title}. {c.Reason}");
            var target = Directory.CreateDirectory(Path.Combine(folder, ReportFolder)).FullName;
            File.WriteAllBytes(Path.Combine(target, ReportName + ".docx"), DataReportFiles.Word(report));
            File.WriteAllBytes(Path.Combine(target, ReportName + ".xlsx"), DataReportFiles.Excel(report));
            output.WriteLine();
            output.WriteLine(L($"Izveštaj je u fascikli {target}."));
            return report.Errors > 0 ? 1 : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine(L("Provera nije završena.") + " " + ex.Message);
            return 2;
        }
        finally
        {
            foreach (var (_, content) in copies) content.Dispose();
        }
    }

    /// <summary>Files that exist are left alone, because somebody may have filled them in.</summary>
    public static int WriteForms(string folder, TextWriter output)
    {
        try
        {
            folder = Path.GetFullPath(folder);
            var (written, kept) = (0, 0);
            foreach (var (path, content) in DataForms.Files())
            {
                var target = Path.Combine([folder, .. path.Split('/')]);
                if (File.Exists(target)) { kept++; continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, content);
                written++;
            }
            var unchanged = kept > 0 ? L($", postojećih koje nisu menjane: {kept}") : "";
            output.WriteLine(L($"Obrasci su u fascikli {folder}. Novih datoteka: {written}{unchanged}."));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine(L("Obrasci nisu napravljeni.") + " " + ex.Message);
            return 2;
        }
    }
}
