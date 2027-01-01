using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>What people see of a model. A new model first answers in silence, until its answers have been compared with what really happened.</summary>
public enum ModelState { On, Shadow, Off }

public enum ModelVerdict { None, Confirmed, Corrected }

/// <summary>How a model is used. A model without a row is on.</summary>
public sealed class ModelSettingRow
{
    public string Model { get; set; } = "";
    public ModelState State { get; set; }
    public string User { get; set; } = "";
    /// <summary>UTC.</summary>
    public DateTime At { get; set; }
}

/// <summary>A network that has learned further from the corrections of people. The newest active one is used instead of the shipped one.</summary>
public sealed class ModelVersionRow
{
    public int Id { get; set; }
    public string Model { get; set; } = "";
    public int Version { get; set; }
    /// <summary>UTC.</summary>
    public DateTime At { get; set; }
    public string User { get; set; } = "";
    /// <summary>Real examples it has learned from.</summary>
    public int Real { get; set; }
    /// <summary>On real examples that were kept aside: how many it answered right, how many the one before it did, of how many.</summary>
    public int Right { get; set; }
    public int RightBefore { get; set; }
    public int Checked { get; set; }
    public bool Active { get; set; }
    public byte[] Data { get; set; } = [];
}

/// <summary>One answer of a model, and what people said about it. Everything a model has ever said to anybody can be found here.</summary>
public sealed class ModelAnswerRow
{
    public long Id { get; set; }
    public string Scope { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>"ask", "call", "note", "wave" or "meter".</summary>
    public string Task { get; set; } = "";
    /// <summary>What it is about, such as the number of the call. Empty for a question.</summary>
    public string Subject { get; set; } = "";
    /// <summary>UTC.</summary>
    public DateTime At { get; set; }
    /// <summary>Who asked. Empty when the system did it by itself.</summary>
    public string User { get; set; } = "";
    public string Input { get; set; } = "";
    /// <summary>What the network saw, to learn from later.</summary>
    public byte[]? Features { get; set; }
    /// <summary>JSON for a text, the name of the kind otherwise.</summary>
    public string Answer { get; set; } = "";
    public double Confidence { get; set; }
    /// <summary>Given by the lists of words, because the language model was not running.</summary>
    public bool ByRules { get; set; }
    public ModelVerdict Verdict { get; set; }
    /// <summary>The right answer, in the form of <see cref="Answer"/>.</summary>
    public string Correction { get; set; } = "";
    public string DecidedBy { get; set; } = "";
    public DateTime? DecidedAt { get; set; }

    /// <summary>What counts: the correction of a person when there is one.</summary>
    public string Final => Verdict == ModelVerdict.Corrected ? Correction : Answer;
}

/// <summary>The models in use, and everything they have answered.</summary>
public sealed class ModelBook(IDbContextFactory<DmsDb> factory, ILogger<ModelBook> logger, IConfiguration? configuration = null)
{
    /// <summary>Whether models may learn on this server. Off unless the installation says otherwise: until then examples are only gathered.</summary>
    public bool Learning { get; } = string.Equals(configuration?["Models:Learning"], "On", StringComparison.OrdinalIgnoreCase);

    public static readonly IReadOnlyList<string> Names = [LanguageTasks.Name, ForecastNetwork.Name, WaveModel.Name, MeterModel.Name];
    /// <summary>Texts of people that nobody has judged are kept only so long. Judged ones stay as examples, without a name.</summary>
    public const int KeptDays = 180;
    internal static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Lock _lock = new();
    private Dictionary<string, ModelState>? _states;
    private readonly Dictionary<string, NeuralNet> _nets = [];

    /// <summary>A model without a decision is on: all of them only propose. Without the database nothing is said to be off.</summary>
    public ModelState State(string model)
    {
        lock (_lock)
        {
            if (_states is null)
                try
                {
                    using var db = factory.CreateDbContext();
                    _states = db.ModelSettings.AsNoTracking().ToDictionary(s => s.Model, s => s.State);
                }
                catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex)) { return ModelState.On; }
            return _states.GetValueOrDefault(model, ModelState.On);
        }
    }

    public bool Shown(string model) => State(model) == ModelState.On;
    public bool Runs(string model) => State(model) != ModelState.Off;

    /// <summary>The network in use: the one that has learned here, or the one that came with the program.</summary>
    public NeuralNet Net(string model)
    {
        lock (_lock)
        {
            if (_nets.TryGetValue(model, out var net)) return net;
            try
            {
                using var db = factory.CreateDbContext();
                var own = db.ModelVersions.AsNoTracking().Where(v => v.Model == model && v.Active).OrderByDescending(v => v.Id).Select(v => v.Data).FirstOrDefault();
                net = own is null ? NeuralNet.Shipped(model) : NeuralNet.Load(own);
                // A newer program may have another shape. What was learned for the old one is of no use then.
                var shipped = NeuralNet.Shipped(model);
                if (!net.Layers.SequenceEqual(shipped.Layers)) net = shipped;
            }
            catch (Exception ex) when (ex is FormatException || DatabaseSetup.IsDatabaseFailure(ex))
            {
                logger.LogWarning(ex, "The own version of the model {Model} could not be read, the shipped one is used", model);
                return NeuralNet.Shipped(model);
            }
            return _nets[model] = net;
        }
    }

    public void Forget()
    {
        lock (_lock)
        {
            _states = null;
            _nets.Clear();
        }
    }

    /// <summary>Writes an answer down. An answer about the same thing that nobody has judged yet is replaced.</summary>
    public async Task<ModelAnswerRow> RecordAsync(ModelAnswerRow row, CancellationToken cancel = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        row.At = DateTime.UtcNow;
        row.Input = row.Input.Length > LanguageTasks.MaxText ? row.Input[..LanguageTasks.MaxText] : row.Input;
        if (row.Subject != "" && await db.ModelAnswers.FirstOrDefaultAsync(a => a.Scope == row.Scope && a.Task == row.Task && a.Subject == row.Subject, cancel) is { } old)
        {
            if (old.Verdict != ModelVerdict.None) return old;
            (old.At, old.Input, old.Answer, old.Confidence, old.ByRules, old.Features) = (row.At, row.Input, row.Answer, row.Confidence, row.ByRules, row.Features);
            row = old;
        }
        else db.ModelAnswers.Add(row);
        await db.SaveChangesAsync(cancel);
        return row;
    }

    public async Task<ModelAnswerRow?> FindAsync(string scope, string task, string subject)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.ModelAnswers.AsNoTracking().FirstOrDefaultAsync(a => a.Scope == scope && a.Task == task && a.Subject == subject);
    }

    public async Task<IReadOnlyDictionary<string, ModelAnswerRow>> OfAsync(string scope, string task, IReadOnlyCollection<string> subjects)
    {
        if (subjects.Count == 0) return new Dictionary<string, ModelAnswerRow>();
        await using var db = await factory.CreateDbContextAsync();
        return await db.ModelAnswers.AsNoTracking().Where(a => a.Scope == scope && a.Task == task && subjects.Contains(a.Subject)).ToDictionaryAsync(a => a.Subject);
    }

    public static byte[] Pack(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    public static float[] Unpack(byte[] data) => MemoryMarshal.Cast<byte, float>(data).ToArray();

    // ---- what was read from texts, waves and meters ---------------------------------------------------

    public static CallReading? Call(ModelAnswerRow? row) => Read<CallReading>(row);
    public static NoteReading? Note(ModelAnswerRow? row) => Read<NoteReading>(row);
    public static WaveKind? Wave(ModelAnswerRow? row) => row is not null && Enum.TryParse<WaveKind>(row.Final, out var kind) ? kind : null;
    public static MeterKind? Meter(ModelAnswerRow? row) => row is not null && Enum.TryParse<MeterKind>(row.Final, out var kind) ? kind : null;

    private static T? Read<T>(ModelAnswerRow? row) where T : class
    {
        if (row is null) return null;
        try { return JsonSerializer.Deserialize<T>(row.Final, Json); }
        catch (JsonException) { return null; }
    }
}

/// <param name="Accuracy">On examples kept aside when it was trained. Null for a model that has not said.</param>
/// <param name="Judged">Answers people have looked at in the last ninety days, and how many of them were right.</param>
public sealed record ModelCard(string Name, ModelState State, int Version, DateTime? TrainedAt, double? Accuracy, bool Own, int Answers, int Judged, int Right, int Waiting, IReadOnlyList<ModelVersionRow> Versions);

/// <summary>For the page of the models: what they are, how good they are, and who may turn them off or teach them.</summary>
public sealed class ModelDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, ModelBook book, WorkFeed feed, LoadForecaster forecaster, LanguageModel language, ModelReader reader, MeterCheckCache? meters = null)
{
    /// <summary>With fewer real cases of its own, a model would only learn chance.</summary>
    public const int LeastToLearn = 20;
    private const int SeenDays = 90;

    public static string Title(string model) => model switch
    {
        LanguageTasks.Name => L("Jezički model"),
        ForecastNetwork.Name => L("Prognoza potrošnje"),
        WaveModel.Name => L("Oblik struje kvara"),
        _ => L("Potrošnja brojila"),
    };

    public static string What(string model) => model switch
    {
        LanguageTasks.Name => L("Razume pitanja dispečera, prijave građana i beleške ekipa na devet jezika. Iz teksta izvlači šta je rečeno. Brojeve i odgovore daje program, ne model."),
        ForecastNetwork.Name => L("Uči potrošnju svih izvoda zajedno i daje raspon, ne samo jedan broj. Koristi se samo na izvodu gde je na poslednjim danima bila tačnija od jednostavne prognoze."),
        WaveModel.Name => L("Iz zapisa releja prepoznaje šta se desilo: kratak spoj, luk, granu na vodu, prekinut provodnik, ili kabl koji tek najavljuje kvar."),
        _ => L("Iz devedeset dana potrošnje razlikuje zaobiđeno brojilo od praznog stana, pokvarenog brojila i novih solarnih panela."),
    };

    public static string TaskText(string task) => task switch
    {
        "ask" => L("pitanje"), "call" => L("prijava potrošača"), "note" => L("beleška ekipe"), "wave" => L("zapis kvara"), "meter" => L("merno mesto"),
        "advice" => L("predlog šta uraditi"), "handover" => L("napomena za smenu"),
        "plan" => L("raspored naloga po ekipama"), "fill" => L("nalog popunjen iz rečenice"), "story" => L("opis prekida"), "look" => L("upozorenje pre komande"),
        "flisr" => L("plan manipulacija"), "search" => L("pretraga zapisa"), "summary" => L("pregled perioda"), "draft" => L("nov nalog iz rečenice"), "needs" => L("šta je za posao trebalo"), "when" => L("termin planiranog rada"), "site" => L("šta treba znati o mestu"), "reply" => L("odgovor na prigovor"), "near" => L("posao usput"), "length" => L("trajanje planiranog rada"), _ => task,
    };

    public static string StateText(ModelState state) => state switch { ModelState.On => L("Aktivan"), ModelState.Shadow => L("Samo beleži"), _ => L("Ugašen") };

    /// <summary>An answer in words.</summary>
    public static string Text(string task, string answer)
    {
        try
        {
            return task switch
            {
                "wave" => Enum.TryParse<WaveKind>(answer, out var w) ? w.Text() : answer,
                "meter" => Enum.TryParse<MeterKind>(answer, out var m) ? m.Text() : answer,
                "call" when JsonSerializer.Deserialize<CallReading>(answer, ModelBook.Json) is { } c => CallText(c),
                "note" when JsonSerializer.Deserialize<NoteReading>(answer, ModelBook.Json) is { } n => NoteText(n),
                "ask" when JsonSerializer.Deserialize<AskCommand>(answer, ModelBook.Json) is { } a => LanguageTasks.CommandText(a.Do) + (a.Place == "" ? "" : $", {a.Place}"),
                _ => answer,
            };
        }
        catch (JsonException) { return answer; }
    }

    public static string CallText(CallReading c) => LanguageTasks.KindText(c.Danger ? "danger" : c.Kind) + (c.Signs.Count == 0 ? "" : ": " + string.Join(", ", c.Signs.Select(LanguageTasks.SignText)));

    public static string NoteText(NoteReading n) => L($"uzrok: {CauseOf(n).Text()}; deo: {LanguageTasks.PartText(n.Part)}; {LanguageTasks.StateText(n.State)}") + (n.Follow ? L("; treba ponovo doći") : "");

    public static OutageCause CauseOf(NoteReading n) => n.Cause switch
    {
        "equipment" => OutageCause.Equipment, "weather" => OutageCause.Weather, "vegetation" => OutageCause.Vegetation, "animals" => OutageCause.Animals,
        "third_party" => OutageCause.ThirdParty, "overload" => OutageCause.Overload, "human_error" => OutageCause.HumanError, _ => OutageCause.Unknown,
    };

    public async Task<IReadOnlyList<ModelCard>?> CardsAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var since = DateTime.UtcNow.AddDays(-SeenDays);
        var counts = await db.ModelAnswers.AsNoTracking().Where(a => a.Scope == engine.Scope && a.At >= since).GroupBy(a => new { a.Model, a.Verdict }).Select(g => new { g.Key.Model, g.Key.Verdict, Count = g.Count() }).ToListAsync();
        var versions = await db.ModelVersions.AsNoTracking().OrderByDescending(v => v.Id)
            .Select(v => new ModelVersionRow { Id = v.Id, Model = v.Model, Version = v.Version, At = v.At, User = v.User, Real = v.Real, Right = v.Right, RightBefore = v.RightBefore, Checked = v.Checked, Active = v.Active }).ToListAsync();
        var learned = await db.ModelAnswers.AsNoTracking().Where(a => a.Verdict != ModelVerdict.None && a.Features != null).GroupBy(a => a.Model).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);
        return [.. ModelBook.Names.Select(name =>
        {
            int Count(ModelVerdict v) => counts.Where(c => c.Model == name && c.Verdict == v).Sum(c => c.Count);
            var info = name is WaveModel.Name or MeterModel.Name ? book.Net(name).Info : null;
            var own = versions.Where(v => v.Model == name).ToList();
            var (right, wrong) = (Count(ModelVerdict.Confirmed), Count(ModelVerdict.Corrected));
            var active = own.FirstOrDefault(v => v.Active);
            return new ModelCard(name, book.State(name), active?.Version ?? info?.Version ?? 1, active?.At ?? info?.TrainedAt, info?.Accuracy, active is not null, right + wrong + Count(ModelVerdict.None), right + wrong, right,
                learned.GetValueOrDefault(name) - (active?.Real ?? 0), own);
        })];
    }

    /// <summary>The last answers, those that nobody has judged first.</summary>
    /// <param name="waiting">Only those that nobody has judged, the least sure first: a mark there teaches the most.</param>
    public async Task<IReadOnlyList<ModelAnswerRow>> AnswersAsync(string? model, int count = 50, bool waiting = false)
    {
        // Texts of customers and crews are only for those who work with them.
        if (await guard.RequireAsync(Roles.Operators) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        var answers = db.ModelAnswers.AsNoTracking().Where(a => a.Scope == engine.Scope && (model == null || a.Model == model));
        answers = waiting ? answers.Where(a => a.Verdict == ModelVerdict.None).OrderBy(a => a.Confidence).ThenByDescending(a => a.Id) : answers.OrderByDescending(a => a.Id);
        return await answers.Take(count)
            .Select(a => new ModelAnswerRow { Id = a.Id, Model = a.Model, Task = a.Task, Subject = a.Subject, At = a.At, User = a.User, Input = a.Input, Answer = a.Answer, Confidence = a.Confidence, ByRules = a.ByRules, Verdict = a.Verdict, Correction = a.Correction, DecidedBy = a.DecidedBy })
            .ToListAsync();
    }

    /// <summary>What a model has read from calls, orders or recordings, by their number. Nothing when it only answers in silence.</summary>
    public async Task<IReadOnlyDictionary<string, ModelAnswerRow>> ReadingsAsync(string task, IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0 || !book.Shown(task == "wave" ? WaveModel.Name : LanguageTasks.Name) || await guard.RequireAsync(task == "call" ? Roles.Operators : Roles.All) is null) return new Dictionary<string, ModelAnswerRow>();
        return await book.OfAsync(engine.Scope, task, [.. ids.Select(i => i.ToString())]);
    }

    /// <summary>Reads what a caller says, to fill in the form. Nothing is written down: the dispatcher checks it and records the call.</summary>
    public async Task<Reading<CallReading>?> ReadCallAsync(string text) =>
        await guard.RequireAsync(Roles.Operators) is null ? null : book.Shown(LanguageTasks.Name) ? await language.CallAsync(text) : new(LanguageRules.Call(text), 0, true);

    /// <summary>What the model sees in a recording, and the three most likely kinds.</summary>
    public async Task<(ModelAnswerRow? Row, IReadOnlyList<(WaveKind Kind, double Share)> Shares)> WaveAsync(FaultRecordingRow recording)
    {
        if (!book.Shown(WaveModel.Name) || await guard.RequireAsync(Roles.All) is null) return (null, []);
        var row = await book.FindAsync(engine.Scope, "wave", recording.Id.ToString()) ?? await reader.WaveAsync(engine, recording);
        if (row?.Features is not { } seen) return (row, []);
        var shares = WaveModel.Ask(book.Net(WaveModel.Name), ModelBook.Unpack(seen)).Shares;
        return (row, [.. shares.Select((s, i) => ((WaveKind)i, s)).OrderByDescending(x => x.s).Take(3).Where((x, i) => i == 0 || x.s >= 0.01)]);
    }

    public async Task<IReadOnlyList<CableWarning>> CableWarningsAsync()
    {
        if (!book.Shown(WaveModel.Name) || await guard.RequireAsync(Roles.All) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await CableWarnings.FindAsync(db, engine.Scope, engine.Snapshot.Time);
    }

    /// <param name="correction">Null when the answer was right.</param>
    public async Task<CommandResult> JudgeAsync(long id, string? correction)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Odgovor modela ocenjuje dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.ModelAnswers.FirstOrDefaultAsync(a => a.Id == id && a.Scope == engine.Scope) is not { } row) return new(false, L("Taj odgovor ne postoji."));
        if (correction == row.Answer) correction = null;
        (row.Verdict, row.Correction, row.DecidedBy, row.DecidedAt) = (correction is null ? ModelVerdict.Confirmed : ModelVerdict.Corrected, correction ?? "", user.UserName!, DateTime.UtcNow);
        await db.SaveChangesAsync();
        if (row.Model == MeterModel.Name) meters?.Forget(engine);
        feed.Notify();
        return new(true, correction is null ? L("Zabeleženo da je odgovor tačan.") : L($"Ispravka je zabeležena: {Text(row.Task, correction)}. Ulazi u obučavajući skup."));
    }

    public async Task<CommandResult> SetStateAsync(string model, ModelState state)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return new(false, L("Modele uključuje i isključuje administrator."));
        if (!ModelBook.Names.Contains(model) || !Enum.IsDefined(state)) return new(false, L("Taj model ne postoji."));
        await using (var db = await factory.CreateDbContextAsync())
        {
            if (await db.ModelSettings.FirstOrDefaultAsync(s => s.Model == model) is not { } row) db.ModelSettings.Add(row = new() { Model = model });
            (row.State, row.User, row.At) = (state, user.UserName!, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
        book.Forget();
        host.Audit(user.UserName!, L($"Model „{Title(model)}“: {StateText(state)}"));
        if (model == ForecastNetwork.Name) await forecaster.RefreshAsync(force: true);
        else feed.Notify();
        return new(true, $"{Title(model)}: {StateText(state)}.");
    }

    /// <summary>
    /// Teaches a model further from the cases people have confirmed or corrected here. A third of them is kept aside; the new version is
    /// used only when it does better on those than the present one and has not forgotten the rest.
    /// </summary>
    public async Task<CommandResult> TeachAsync(string model, CancellationToken cancel = default)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return new(false, L("Učenje pokreće administrator."));
        if (model is not (WaveModel.Name or MeterModel.Name)) return new(false, L("Ovaj model ne uči na serveru."));
        if (!book.Learning) return new(false, L("Učenje modela je isključeno. Primeri se skupljaju za kasnije."));
        await using var db = await factory.CreateDbContextAsync(cancel);
        var rows = await db.ModelAnswers.AsNoTracking().Where(a => a.Model == model && a.Verdict != ModelVerdict.None && a.Features != null).OrderBy(a => a.Id).ToListAsync(cancel);
        int Label(ModelAnswerRow r) => model == WaveModel.Name ? ModelBook.Wave(r) is { } w ? (int)w : -1 : ModelBook.Meter(r) is { } m ? (int)m : -1;
        var real = rows.Select(r => new Example(ModelBook.Unpack(r.Features!), Label(r))).Where(e => e.Label >= 0).ToList();
        if (real.Count < LeastToLearn) return new(false, L($"Za učenje treba bar {LeastToLearn} potvrđenih ili ispravljenih slučajeva, a ima ih {real.Count}."));
        var before = book.Net(model);
        var result = await Task.Run(() => Learn(model, before, real, cancel), cancel);
        if (result.Net is not { } net) return new(false, L($"Nova verzija nije bolja: na slučajevima ostavljenim za proveru tačno je {result.Right} od {result.Checked}, a sadašnja {result.RightBefore}. Ostaje sadašnja."));
        var version = 1 + await db.ModelVersions.Where(v => v.Model == model).Select(v => (int?)v.Version).MaxAsync(cancel) ?? 2;
        await db.ModelVersions.Where(v => v.Model == model).ExecuteUpdateAsync(u => u.SetProperty(v => v.Active, false), cancel);
        var saved = new NeuralNet(net.Layers, net.Weights) { Info = new(model, version, DateTime.UtcNow, before.Info.Examples + real.Count, result.Accuracy, "own") };
        db.ModelVersions.Add(new() { Model = model, Version = version, At = DateTime.UtcNow, User = user.UserName!, Real = real.Count, Right = result.Right, RightBefore = result.RightBefore, Checked = result.Checked, Active = true, Data = saved.Save() });
        // What the old version has said and nobody has judged is asked again.
        await db.ModelAnswers.Where(a => a.Model == model && a.Verdict == ModelVerdict.None).ExecuteDeleteAsync(cancel);
        await db.SaveChangesAsync(cancel);
        book.Forget();
        host.Audit(user.UserName!, L($"Model „{Title(model)}“ je naučio iz {real.Count} slučajeva, verzija {version}"));
        feed.Notify();
        return new(true, L($"Model je naučio iz {real.Count} slučajeva. Na slučajevima ostavljenim za proveru tačno je {result.Right} od {result.Checked}, a pre učenja {result.RightBefore}. Od sada radi verzija {version}."));
    }

    internal sealed record Lesson(NeuralNet? Net, int Right, int RightBefore, int Checked, double Accuracy);

    /// <summary>What was learned from calculated examples must not be lost while a few real ones are added, so both are learned together.</summary>
    internal static Lesson Learn(string model, NeuralNet before, IReadOnlyList<Example> real, CancellationToken cancel = default)
    {
        var aside = real.Where((_, i) => i % 3 == 2).ToList();
        var own = real.Where((_, i) => i % 3 != 2).ToList();
        List<Example> Made(int count, int seed, bool hard) => model == WaveModel.Name ? WaveSimulator.Examples(count, seed, hard) : MeterSimulator.Examples(count, seed, hard);
        var usual = Made(3000, 501, true);
        var control = Made(1500, 502, true);
        // Real cases are few, so each of them counts as much as several calculated ones.
        var weight = (float)Math.Clamp(usual.Count / 3.0 / own.Count, 1, 12);
        List<Example> all = [.. usual, .. own.Select(e => e with { Weight = weight })];
        var net = before.Copy();
        Trainer.Classify(net, all, 4, 4e-4, 503, cancel: cancel);
        int Right(NeuralNet n, IReadOnlyList<Example> examples) { var t = Trainer.Score(n, examples); return Enumerable.Range(0, t.GetLength(0)).Sum(i => t[i, i]); }
        var (now, old) = (Right(net, aside), Right(before, aside));
        var (kept, had) = (Trainer.Accuracy(Trainer.Score(net, control)), Trainer.Accuracy(Trainer.Score(before, control)));
        return new(now > old && kept >= had - 0.03 ? net : null, now, old, aside.Count, Math.Round(kept, 4));
    }

    /// <summary>Back to the network that came with the program.</summary>
    public async Task<CommandResult> ResetAsync(string model)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return new(false, L("Verziju bira administrator."));
        await using var db = await factory.CreateDbContextAsync();
        await db.ModelVersions.Where(v => v.Model == model).ExecuteUpdateAsync(u => u.SetProperty(v => v.Active, false));
        book.Forget();
        host.Audit(user.UserName!, L($"Model „{Title(model)}“: vraćena početna verzija"));
        feed.Notify();
        return new(true, L("Vraćena je verzija koja je došla uz program."));
    }

    /// <summary>The examples gathered so far, by what they are about. Of all networks of this installation.</summary>
    /// <summary>What people have not written down, and would make the proposals better.</summary>
    public async Task<IReadOnlyList<DataGap>> GapsAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await DataGaps.FindAsync(db, engine);
    }

    public async Task<IReadOnlyList<ExampleGroup>> ExamplesAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await TrainingSet.CountAsync(db);
    }

    /// <summary>All examples, one a line, for a later training. They stay on the server until somebody carries them out.</summary>
    public async Task<string?> ExportAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return null;
        await using var db = await factory.CreateDbContextAsync();
        var (lines, count) = await TrainingSet.ExportAsync(db);
        host.Audit(user.UserName!, L($"Preuzet obučavajući skup: {count} primera"));
        return lines;
    }
}
