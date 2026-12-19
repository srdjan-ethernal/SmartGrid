using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Import;

public static partial class DataCheck
{
    /// <summary>One run. The network is read first, because the other files are compared with it.</summary>
    private sealed partial class Check
    {
        private readonly List<DataFinding> _findings = [];
        private readonly List<DataFile> _files = [];
        private GridModel? _model;
        private NetworkFile? _rows;
        private KnownNames? _names;
        private FieldMap? _map;
        private (int Compared, int Total)? _state;
        /// <summary>Share of the stations with customers that have metering points.</summary>
        private double? _metered;
        private (int Usable, int Feeders)? _demand;
        private bool _placeholders, _ownNames;
        private int _assets;

        public void Add(DataKind? kind, MessageLevel level, string place, string text, List<string>? items = null) =>
            _findings.Add(new(kind, level, place, text, items?.Count > 15 ? items[..Math.Min(items.Count, ManyItems)] : null));

        private void Warn(DataKind kind, string place, string text, List<string>? items = null) => Add(kind, MessageLevel.Warning, place, text, items);

        private bool Add(DataKind kind, IEnumerable<ImportMessage> messages)
        {
            var valid = true;
            foreach (var m in messages)
            {
                valid &= m.Level != MessageLevel.Error;
                Add(kind, m.Level, m.Place, m.Text);
            }
            return valid;
        }

        public void Read(DataKind kind, IReadOnlyList<(string Name, Stream Content)> files)
        {
            var (name, content) = files[0];
            var facts = new List<string>();
            var valid = kind switch
            {
                DataKind.Network => ReadNetwork(files, facts),
                DataKind.Signals => ReadSignals(content, facts),
                DataKind.State => ReadState(content, name, facts),
                DataKind.MeteringPoints => ReadPoints(content, facts),
                DataKind.Demand => ReadDemand(content, facts),
                _ => ReadAssets(content, facts),
            };
            _files.Add(new(kind, files.Count == 1 ? name : L($"{name} i još {files.Count - 1}"), valid, facts));
        }

        // ---- network -----------------------------------------------------------------------------

        private bool ReadNetwork(IReadOnlyList<(string Name, Stream Content)> files, List<string> facts)
        {
            ImportResult result;
            var name = Path.GetFileNameWithoutExtension(files[0].Name);
            if (IsExcel(files[0].Name)) (result, _rows) = ExcelNetwork.ImportRows(files[0].Content, name);
            else
            {
                var cim = CimNetwork.Import(files, name);
                (result, _rows) = (cim.Result, cim.File);
                facts.AddRange(cim.Facts);
            }
            _model = result.Model;
            var valid = Add(DataKind.Network, result.Messages);
            if (_rows is not { } rows) return valid;

            _names = NetworkBuilder.NamesIn(rows);
            facts.Add(L($"Napojnih TS: {rows.Sources.Count}, stanica: {rows.Stations.Count:N0}, deonica: {rows.Sections.Count:N0}, potrošača: {rows.Stations.Sum(s => s.Customers ?? 0):N0}"));
            if (rows.Supply is { } supply) facts.Add(L($"Mreža 110 i 35 kV: sabirnica {supply.Buses.Count}, vodova {supply.Lines.Count}, transformatora {supply.Transformers.Count}"));
            if (_model is { } model)
                facts.Add(L($"Izvoda: {model.Feeders.Count}, daljinskih aparata: {Enumerable.Range(0, model.SwitchCount).Count(sw => model.IsOperable(sw) && model.IsRemote(sw)):N0} od {Enumerable.Range(0, model.SwitchCount).Count(model.IsOperable):N0}"));
            CheckStations(rows);
            CheckSections(rows);
            return valid;
        }

        private void CheckStations(NetworkFile rows)
        {
            const DataKind kind = DataKind.Network;
            var sheet = L("Stanice");
            var loaded = rows.Stations.Where(s => s.PeakKw > 0 || s.Customers > 0).ToList();
            Same(sheet, L("Ista vršna snaga"), " kW", loaded.Select(s => s.PeakKw), false);
            Same(sheet, L("Isti broj potrošača"), "", loaded.Select(s => s.Customers), true);

            var idle = loaded.Where(s => s.Customers > 0 && s.PeakKw == 0).Select(s => s.Id ?? "?").ToList();
            if (idle.Count > 0) Warn(kind, sheet, L($"Imaju potrošače, a vršna snaga je 0 ({idle.Count:N0}): {List(idle)}."), idle);
            var nobody = loaded.Where(s => s.PeakKw > 0 && s.Customers == 0).Select(s => s.Id ?? "?").ToList();
            if (nobody.Count > 0) Warn(kind, sheet, L($"Imaju potrošnju, a nemaju potrošače ({nobody.Count:N0}): {List(nobody)}. Njihov prekid se ne bi video u broju potrošača bez napona."), nobody);
            var odd = loaded.Where(s => s is { Profile: LoadProfile.Residential, PeakKw: > 0, Customers: > 0 } && s.PeakKw / s.Customers is < MinKwPerCustomer or > MaxKwPerCustomer)
                .Select(s => $"{s.Id} {s.PeakKw / s.Customers:0.##} kW").ToList();
            if (odd.Count > 0) Warn(kind, sheet, L($"Neuobičajena vršna snaga po domaćinstvu ({odd.Count:N0}): {List(odd)}. Proveri broj potrošača, snagu i tip potrošnje."), odd);

            var (peak, rated) = (rows.Stations.Sum(s => s.PeakKw ?? 0) / 1000, rows.Sources.Sum(s => s.RatedMva ?? 0));
            if (rated <= 0 || peak >= rated * LittleLoad) return;
            _placeholders = true;
            Warn(kind, sheet, L($"Zbir vršnih snaga je {peak:0.##} MW, a transformatora u napojnim TS ima {rated:0.#} MVA. Proveri da li su snage upisane u kW."));
        }

        private void CheckSections(NetworkFile rows)
        {
            const DataKind kind = DataKind.Network;
            var sheet = L("Deonice");
            Same(sheet, L("Ista dužina"), " km", rows.Sections.Select(s => s.LengthKm), false);
            var zero = rows.Sections.Where(s => s.LengthKm == 0).Select(NetworkBuilder.SectionId).ToList();
            if (zero.Count > 0) Warn(kind, sheet, L($"Dužina 0 km je upisana za {zero.Count:N0} deonica: {List(zero)}."), zero);

            var ends = rows.Sections.SelectMany(s => new[] { s.Start, s.End }).Where(e => e.Kind is SwitchKind.CircuitBreaker or SwitchKind.LoadBreak).ToList();
            var named = ends.Count(e => e.Id is not null);
            _ownNames = named == ends.Count;
            if (!_ownNames)
                Warn(kind, sheet, L($"Oznaka aparata je upisana za {named:N0} od {ends.Count:N0}. Za ostale se pravi od šifara stanica, pa se neće poklopiti sa oznakama u postojećem sistemu."));
        }

        private void Same(string sheet, string what, string unit, IEnumerable<double?> values, bool masculine)
        {
            var all = values.OfType<double>().Where(v => v > 0).ToList();
            if (all.Count < SameFrom || all.GroupBy(v => v).MaxBy(g => g.Count()) is not { } most || most.Count() <= all.Count * SameShare) return;
            _placeholders = true;
            Warn(DataKind.Network, sheet, (masculine ? L($"{what} ({most.Key:0.###}{unit}) upisan je kod {most.Count():N0} od {all.Count:N0}. To liči na zamenu za nepoznat podatak.")
                : L($"{what} ({most.Key:0.###}{unit}) upisana je kod {most.Count():N0} od {all.Count:N0}. To liči na zamenu za nepoznat podatak.")));
        }

        // ---- signals -----------------------------------------------------------------------------

        private bool ReadSignals(Stream content, List<string> facts)
        {
            const DataKind kind = DataKind.Signals;
            var (config, messages) = ExcelSignals.Import(content);
            var valid = Add(kind, messages);
            if (config is null) return valid;
            facts.Add(L($"Uređaja: {config.Connections.Count}, signala: {config.Signals.Count:N0}"));
            facts.Add(string.Join(", ", config.Signals.GroupBy(s => s.Kind).OrderBy(g => g.Key).Select(g => $"{FieldMap.Name(g.Key)} {g.Count():N0}")));
            var nowhere = config.Connections.Where(c => c.Host == "").Select(c => c.Name).ToList();
            if (nowhere.Count > 0) Warn(kind, L("Veze"), L($"Bez adrese uređaja: {List(nowhere)}. Bez nje veza ne može da se otvori."));

            if (_model is { } model)
            {
                // Addresses are already spoken of above, and everything else can be checked without them.
                (_map, var problems) = FieldMap.Create(config, model, trial: true);
                valid &= Add(kind, problems.Select(p => new ImportMessage(p.Error ? MessageLevel.Error : MessageLevel.Warning, p.Place, p.Text)));
                if (_map is { } map)
                {
                    var operable = Enumerable.Range(0, model.SwitchCount).Where(model.IsOperable).ToList();
                    facts.Add(L($"Aparata sa položajem: {operable.Count(sw => map.Setup.Telemetered[sw]):N0} od {operable.Count:N0}, sa komandom: {map.Commands.Count:N0}"));
                }
                return valid;
            }
            if (_names is not { } names) return valid;
            var unknown = config.Signals.Where(s => !(s.Kind switch
            {
                SignalKind.Plant => names.Plants.Contains(s.Element),
                SignalKind.Current => names.Elements.Contains(s.Element),
                SignalKind.Power => names.Feeders.Contains(s.Element) || names.Above.Contains(s.Element),
                SignalKind.Voltage => names.Stations.Contains(s.Element) || names.Substations.Contains(s.Element) || names.SupplyBuses.Contains(s.Element),
                _ => names.Switches.Contains(s.Element),
            })).Select(s => L($"{s.Element} ({FieldMap.Name(s.Kind)}, red {s.Row})")).ToList();
            if (unknown.Count == 0) return valid;
            Add(kind, MessageLevel.Error, L("Signali"), L($"Elementi koji ne postoje u datoteci mreže ({unknown.Count:N0}): {List(unknown)}."), unknown);
            return false;
        }

        // ---- positions from the existing system --------------------------------------------------

        private bool ReadState(Stream content, string name, List<string> facts)
        {
            const DataKind kind = DataKind.State;
            var (state, messages) = ExternalStateFile.Read(content, name);
            var valid = Add(kind, messages);
            if (state is null) return valid;
            facts.Add(L($"Aparata: {state.Positions.Count:N0}{(state.Time is { } at ? L($", stanje od {ShowDayTime(at)}") : "")}"));
            if (_names is not { } names) return valid;
            var unknown = state.Positions.Where(p => !names.Switches.Contains(p.Switch.Trim())).Select(p => L($"{p.Switch} (red {p.Row})")).ToList();
            if (unknown.Count > 0)
                Warn(kind, L("Oznaka"), L($"Aparati kojih nema u datoteci mreže ({unknown.Count:N0}): {List(unknown)}. Oznake moraju da budu iste na obe strane."), unknown);
            if (_model is not { } model) return valid;

            bool[] normal = [.. model.NormalState(), .. model.Supply?.NormalState() ?? []];
            var result = ShadowCheck.Compare(model, normal, null, state.Positions);
            _state = (result.Compared, Enumerable.Range(0, model.SwitchCount).Count(model.IsOperable));
            facts.Add(L($"Prepoznato aparata: {result.Compared:N0} od {_state.Value.Total:N0} iz mreže"));
            if (result.Missing > 0) Warn(kind, L("Oznaka"), L($"Za {result.Missing:N0} aparata mreže u datoteci nema stanja."));
            var different = result.Mismatches.Select(m => L($"{m.Id} {(m.Theirs ? L("uključen") : L("isključen"))}")).ToList();
            if (different.Count > 0)
                Warn(kind, L("Stanje"), L($"Nisu u osnovnom uklopnom stanju iz datoteke mreže ({different.Count:N0}): {List(different)}. Ako to nije privremeno, osnovno stanje u mreži nije tačno."), different);
            return valid;
        }

        // ---- metering points ---------------------------------------------------------------------

        private bool ReadPoints(Stream content, List<string> facts)
        {
            const DataKind kind = DataKind.MeteringPoints;
            var (lines, messages) = ExcelMeteringPoints.Import(content);
            var valid = Add(kind, messages);
            if (lines is null) return valid;
            var ignoreCase = StringComparer.OrdinalIgnoreCase;
            var count = lines.GroupBy(l => l.Station, ignoreCase).ToDictionary(g => g.Key, g => g.Count(), ignoreCase);
            facts.Add(L($"Mernih mesta: {lines.Count:N0}, stanica: {count.Count:N0}, sa upisanim izvodom 0,4 kV: {lines.Count(l => l.Feeder != ""):N0}"));
            if (_names is not { } names || _rows is not { } rows) return valid;

            var lost = count.Where(c => !names.Stations.Contains(c.Key)).ToList();
            if (lost.Count > 0)
                Warn(kind, L("Stanica"), L($"Stanice kojih nema u datoteci mreže ({lost.Count:N0}): {List(lost.Select(c => c.Key))}. Njihovih {lost.Sum(c => c.Value):N0} mernih mesta ne može da se uveze."), [.. lost.Select(c => c.Key)]);
            var stations = rows.Stations.Where(s => s is { Id: not null, Customers: > 0 }).ToList();
            var without = stations.Where(s => !count.ContainsKey(s.Id!)).Select(s => s.Id!).ToList();
            if (without.Count > 0) Warn(kind, L("Stanica"), L($"Imaju potrošače, a nijedno merno mesto ({without.Count:N0}): {List(without)}."), without);
            var apart = stations.Where(s => count.TryGetValue(s.Id!, out var n) && Math.Abs(n - s.Customers!.Value) > Math.Max(5, s.Customers.Value * CustomerDifference))
                .Select(s => L($"{s.Id} {s.Customers:0} i {count[s.Id!]}")).ToList();
            if (apart.Count > 0) Warn(kind, L("Stanica"), L($"Broj potrošača iz mreže i broj mernih mesta se razlikuju ({apart.Count:N0} stanica): {List(apart)}."), apart);
            if (rows.LowFeeders is { Count: > 0 } low)
            {
                var feeders = low.Select(f => $"{f.Station}\n{f.Id}").ToHashSet(ignoreCase);
                var unknown = lines.Where(l => l.Feeder != "" && names.Stations.Contains(l.Station) && !feeders.Contains($"{l.Station}\n{l.Feeder}"))
                    .Select(l => L($"{l.Feeder} u {l.Station}")).Distinct(ignoreCase).ToList();
                if (unknown.Count > 0) Warn(kind, L("Izvod 0,4 kV"), L($"Izvodi kojih nema u datoteci mreže ({unknown.Count:N0}): {List(unknown)}."), unknown);
            }
            _metered = stations.Count == 0 ? 0 : 1 - (double)without.Count / stations.Count;
            return valid;
        }

        // ---- demand ------------------------------------------------------------------------------

        private bool ReadDemand(Stream content, List<string> facts)
        {
            const DataKind kind = DataKind.Demand;
            var (file, messages) = ExcelDemand.Import(content);
            var valid = Add(kind, messages);
            if (file is null) return valid;
            var feeders = file.Days.GroupBy(d => d.Feeder, StringComparer.OrdinalIgnoreCase).ToList();
            facts.Add(feeders.Count == 0 ? L("Potrošnja nije upisana") : L($"Izvoda: {feeders.Count}, od {ShowDay(file.Days.Min(d => d.Day.Day))} do {ShowDay(file.Days.Max(d => d.Day.Day))}"));
            facts.Add(L($"Dana sa temperaturom: {file.Temperatures.Count:N0}"));

            var few = feeders.Where(g => !Enough(g)).Select(g => $"{g.Key} ({g.Count(d => d.Day.Complete)})").ToList();
            if (few.Count > 0) Warn(kind, L("Potrošnja"), L($"Izvodi sa manje od {NeededDays} potpunih dana, pa za njih nema prognoze ({few.Count}): {List(few)}."), few);
            var cold = file.Days.Select(d => d.Day.Day).Distinct().Where(d => !file.Temperatures.ContainsKey(d)).Order().Select(d => $"{ShowDay(d)}").ToList();
            if (cold.Count > 0) Warn(kind, L("Temperatura"), L($"Dani merenja bez temperature ({cold.Count:N0}): {List(cold)}."), cold);
            if (_names is not { } names) return valid;
            var unknown = feeders.Where(g => !names.Feeders.Contains(g.Key)).Select(g => g.Key).ToList();
            if (unknown.Count > 0) Warn(kind, L("Izvod"), L($"Izvodi kojih nema u datoteci mreže ({unknown.Count:N0}): {List(unknown)}."), unknown);
            if (_model is not { } model) return valid;

            var trace = Topology.Trace(model, model.NormalState());
            var peaks = model.Buses.Where(b => trace.NodeFeeder[b.Index] >= 0).GroupBy(b => trace.NodeFeeder[b.Index])
                .ToDictionary(g => model.Feeders[g.Key].Id, g => g.Sum(b => b.PeakKw), StringComparer.OrdinalIgnoreCase);
            var odd = feeders.Where(g => peaks.GetValueOrDefault(g.Key) > 0).Select(g => (g.Key, Measured: g.Max(d => d.Day.Kw.Max() ?? 0), Sum: peaks[g.Key]))
                .Where(x => x.Measured / x.Sum is < MinPeakShare or > MaxPeakShare).Select(x => L($"{x.Key} {x.Measured:N0} i {x.Sum:N0} kW")).ToList();
            if (odd.Count > 0) Warn(kind, L("Potrošnja"), L($"Izmereni vrh izvoda se ne slaže sa zbirom vršnih snaga njegovih stanica ({odd.Count:N0}): {List(odd)}."), odd);
            _demand = (feeders.Count(g => names.Feeders.Contains(g.Key) && Enough(g)), model.Feeders.Count);
            return valid;

            static bool Enough(IEnumerable<DemandLine> days) => days.Count(d => d.Day.Complete) >= NeededDays;
        }

        private const int NeededDays = FeederForecast.MinDays + FeederForecast.MinChecked;

        // ---- equipment ---------------------------------------------------------------------------

        private bool ReadAssets(Stream content, List<string> facts)
        {
            const DataKind kind = DataKind.Assets;
            var (lines, messages) = ExcelAssets.Import(content);
            var valid = Add(kind, messages);
            if (lines is null) return valid;
            _assets = lines.Count;
            facts.Add(string.Join(", ", lines.Where(l => l.Kind is not null).GroupBy(l => l.Kind!.Value).OrderBy(g => g.Key).Select(g => $"{g.Key.Text()} {g.Count():N0}")));
            var age = lines.Count(l => l.YearMade is null && l.InstalledOn is null);
            if (age > 0) Warn(kind, L("Oprema"), L($"Bez godine proizvodnje i bez datuma ulaska u pogon: {age:N0} od {lines.Count:N0}. Za njih starost i rizik ne mogu da se izračunaju."));
            if (_names is not { } names) return valid;
            var unknown = lines.Where(l => l.Element is { } e && !names.Stations.Contains(e) && !names.Substations.Contains(e) && !names.Elements.Contains(e) && !names.Switches.Contains(e))
                .Select(l => L($"{l.Element} (red {l.Row})")).ToList();
            if (unknown.Count == 0) return valid;
            Add(kind, MessageLevel.Error, L("Element"), L($"Elementi koji ne postoje u datoteci mreže ({unknown.Count:N0}): {List(unknown)}."), unknown);
            return false;
        }
    }
}
