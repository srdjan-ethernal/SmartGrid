using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Training;

/// <summary>Words used on more than one page about exercises.</summary>
public static class TrainingText
{
    public static string Text(this TrainingRunStatus status) => status switch
    {
        TrainingRunStatus.Assigned => "Zadata",
        TrainingRunStatus.Running => "U toku",
        TrainingRunStatus.Finished => "Završena",
        _ => "Prekinuta",
    };

    public static string Text(this TrainingEventKind kind) => kind switch
    {
        TrainingEventKind.Fault => "Kvar na deonici",
        TrainingEventKind.DriveFails => "Aparat ne izvršava komande",
        TrainingEventKind.LinkLost => "Prekid veze sa stanicom",
        TrainingEventKind.Load => "Promena opterećenja",
        _ => "Poziv potrošača",
    };

    public static string Text(this TrainingAnswer answer) => answer == TrainingAnswer.KnownOutage ? "Prekid je poznat" : "Kvar u niskom naponu";

    public static string Passed(TrainingRunStatus status, bool? passed) => (status, passed) switch
    {
        (_, true) => "Položeno",
        (_, false) => "Nije položeno",
        (TrainingRunStatus.Finished, _) => "Čeka instruktora",
        _ => "–",
    };

    public static string Duration(double minutes) => minutes < 60 ? $"{minutes:0} min" : minutes % 60 < 1 ? $"{(int)minutes / 60} h" : $"{(int)minutes / 60} h {(int)minutes % 60} min";
}

/// <summary>An event as it is typed, before anybody has checked it.</summary>
public sealed class TrainingEventInput
{
    public double Minute { get; set; }
    public TrainingEventKind Kind { get; set; }
    public string Element { get; set; } = "";
    public double Percent { get; set; } = 120;
    public string Text { get; set; } = "";

    public TrainingEvent Build() => Kind switch
    {
        TrainingEventKind.Load => new(Minute, Kind, Percent: Percent),
        TrainingEventKind.Call => new(Minute, Kind, Element.Trim(), Text: Text.Trim()),
        _ => new(Minute, Kind, Element.Trim()),
    };

    public static TrainingEventInput From(TrainingEvent e) => new() { Minute = e.Minute, Kind = e.Kind, Element = e.Element, Percent = e.Kind == TrainingEventKind.Load ? e.Percent : 120, Text = e.Text };
}
