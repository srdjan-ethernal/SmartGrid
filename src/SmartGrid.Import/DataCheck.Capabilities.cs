using SmartGrid.Core;
using static SmartGrid.Import.Readiness;

namespace SmartGrid.Import;

public static partial class DataCheck
{
    private sealed partial class Check
    {
        public DataReport Report(DateTime at)
        {
            if (!Has(DataKind.Network)) Add(DataKind.Network, MessageLevel.Error, L("Datoteke"), L("Nema datoteke mreže. Bez nje ostali podaci nemaju na šta da se povežu."));
            return new(at, _rows?.Name ?? "", [.. _files.OrderBy(f => f.Kind)], [.. Capabilities()], [.. _findings.OrderBy(f => f.Level).ThenBy(f => f.Kind)]);
        }

        private bool Has(DataKind kind) => _files.Any(f => f.Kind == kind);
        private bool Valid(DataKind kind) => _files.Any(f => f.Kind == kind && f.Valid);

        private static string Diagram => L("Šema i uklopno stanje");
        private static string Flow => L("Proračun tokova snaga i napona");
        private static string Watching => L("Nadzor opreme");
        private static string Comparing => L("Poređenje sa postojećim sistemom");
        private static string Faults => L("Nalaženje kvara i predlog manipulacija");
        private static string Outages => L("Prekidi i prijave po potrošaču");
        private static string Forecast => L("Prognoza potrošnje");
        private static string Protecting => L("Zaštita i struje kvara");
        private static string Above => L("Mreža 110 i 35 kV");
        private static string Equipment => L("Evidencija opreme");

        private IEnumerable<Capability> Capabilities()
        {
            if (_model is not { } model)
            {
                yield return new(Diagram, No, Has(DataKind.Network) ? L("Datoteka mreže ima greške.") : L("Nema datoteke mreže."), L("Datoteka mreže bez grešaka"));
                foreach (var title in (string[])[Flow, Watching, Comparing, Faults, Outages, Forecast, Protecting, Above, Equipment])
                    yield return new(title, No, L("Čeka ispravnu datoteku mreže."));
                yield break;
            }
            yield return new(Diagram, Ready, L("Mreža može da se uveze."));
            yield return _placeholders
                ? new(Flow, Partial, L("Radi, ali neki podaci liče na zamenu za nepoznate, pa rezultat nije merodavan."), L("Stvarne vršne snage, broj potrošača i dužine"))
                : new(Flow, Ready, L("Svi potrebni podaci su upisani. Tačnost se vidi tek u poređenju sa merenjima."));
            yield return Watch(model);
            yield return Compare();
            yield return Fault(model);
            yield return Outage(model);
            yield return Demand();
            yield return Protect(model);
            yield return model.Supply is null
                ? new(Above, No, L("Nije opisana. Napojne TS se računaju kao da uvek imaju napon."), L("Listovi VN sabirnice, VN vodovi, VN transformatori i Napajanje"))
                : new(Above, Ready, L("Opisana je u datoteci mreže."));
            yield return _assets == 0 ? new(Equipment, No, L("Nema spiska opreme."), L("Spisak opreme"))
                : Valid(DataKind.Assets) ? new(Equipment, Ready, L($"U spisku je {_assets:N0} komada."))
                : new(Equipment, Partial, L($"U spisku je {_assets:N0} komada, ali ima grešaka."), L("Ispravke u spisku opreme"));
        }

        private Capability Watch(GridModel model)
        {
            if (_map is not { } map) return new(Watching, No, Has(DataKind.Signals) ? L("Spisak signala ima greške.") : L("Nema spiska signala."), L("Spisak signala bez grešaka"));
            var remote = Enumerable.Range(0, model.SwitchCount).Where(sw => model.IsOperable(sw) && model.IsRemote(sw)).ToList();
            var seen = remote.Count(sw => map.Setup.Telemetered[sw]);
            var missing = new List<string>();
            if (seen < remote.Count) missing.Add(L("Položaji ostalih daljinskih aparata"));
            if (map.Config.Connections.Any(c => c.Host == "")) missing.Add(L("Adrese uređaja"));
            return new(Watching, seen == 0 ? No : missing.Count == 0 ? Ready : Partial, L($"Položaj ima {seen:N0} od {remote.Count:N0} daljinskih aparata."), string.Join(". ", missing));
        }

        private Capability Compare()
        {
            if (_state is not { } state) return new(Comparing, No, Has(DataKind.State) ? L("Datoteka sa stanjem ima greške.") : L("Nema izvoza stanja aparata."), L("Izvoz oznaka i stanja svih aparata"));
            var share = state.Total == 0 ? 0 : (double)state.Compared / state.Total;
            return new(Comparing, share >= EnoughPositions ? Ready : share > 0 ? Partial : No, L($"Prepoznato je {state.Compared:N0} od {state.Total:N0} aparata."),
                share >= EnoughPositions ? "" : _ownNames ? L("Iste oznake aparata na obe strane") : L("Oznake aparata iz postojećeg sistema u datoteci mreže"));
        }

        private Capability Fault(GridModel model)
        {
            var missing = L("Položaj i signal zaštite za prekidače izvoda");
            if (_map is not { } map) return new(Faults, Partial, L("Samo u simulaciji, bez signala sa opreme."), missing);
            var heads = model.Feeders.Select(f => f.HeadSwitch).Distinct().ToList();
            var found = heads.Count(sw => map.Setup.Trip[sw] && map.Setup.Telemetered[sw]);
            return new(Faults, found == heads.Count ? Ready : Partial,
                L($"Ispad se prepoznaje na {found} od {heads.Count} izvoda.{(map.Setup.Indicator.Any(i => i) ? "" : L(" Nema signala indikatora kvara, pa se mesto kvara teže određuje."))}"), found == heads.Count ? "" : missing);
        }

        private Capability Outage(GridModel model) =>
            model.TotalCustomers == 0 ? new(Outages, No, L("Nijedna stanica nema upisan broj potrošača."), L("Broj potrošača po stanici"))
            : _metered is not { } share ? new(Outages, Partial, L("Broj potrošača po stanici je poznat, a merna mesta nisu, pa se prijava vezuje samo za stanicu."), L("Spisak mernih mesta"))
            : new(Outages, share >= EnoughPositions && Valid(DataKind.MeteringPoints) ? Ready : Partial, L($"Merna mesta ima {share * 100:0}% stanica sa potrošačima."),
                share >= EnoughPositions ? "" : L("Merna mesta ostalih stanica"));

        private Capability Demand() => _demand is { Usable: > 0 } d
            ? new(Forecast, d.Usable == d.Feeders ? Ready : Partial, L($"Dovoljno dana ima {d.Usable} od {d.Feeders} izvoda."), d.Usable == d.Feeders ? "" : L("Merenja za ostale izvode"))
            : new(Forecast, No, Has(DataKind.Demand) ? L("Nijedan izvod nema dovoljno dana.") : L("Nema merenja potrošnje."), L($"Potrošnja izvoda po satu za najmanje {NeededDays} dan, i temperatura"));

        private static Capability Protect(GridModel model)
        {
            var heads = model.Feeders.Select(f => f.HeadSwitch).Distinct().ToList();
            var set = heads.Count(sw => model.ProtectionOf(sw) is not null);
            if (set == 0) return new(Protecting, No, L("Podešenja zaštite nisu upisana."), L("List Zaštita"));
            var missing = new List<string>();
            if (set < heads.Count) missing.Add(L("Podešenja ostalih prekidača"));
            if (model.Substations.Any(s => s.SupplyMva <= 0 && !(model.Supply?.ElementOf(s.Index) >= 0))) missing.Add(L("Snaga kratkog spoja na VN strani"));
            return new(Protecting, missing.Count == 0 ? Ready : Partial, L($"Podešenja ima {set} od {heads.Count} prekidača izvoda."), string.Join(". ", missing));
        }
    }
}
