using SmartGrid.Core;
using static SmartGrid.Import.Readiness;

namespace SmartGrid.Import;

public static partial class DataCheck
{
    private sealed partial class Check
    {
        public DataReport Report(DateTime at)
        {
            if (!Has(DataKind.Network)) Add(DataKind.Network, MessageLevel.Error, "Datoteke", "Nema datoteke mreže. Bez nje ostali podaci nemaju na šta da se povežu.");
            return new(at, _rows?.Name ?? "", [.. _files.OrderBy(f => f.Kind)], [.. Capabilities()], [.. _findings.OrderBy(f => f.Level).ThenBy(f => f.Kind)]);
        }

        private bool Has(DataKind kind) => _files.Any(f => f.Kind == kind);
        private bool Valid(DataKind kind) => _files.Any(f => f.Kind == kind && f.Valid);

        private const string Diagram = "Šema i uklopno stanje", Flow = "Proračun tokova snaga i napona", Watching = "Nadzor opreme", Comparing = "Poređenje sa postojećim sistemom",
            Faults = "Nalaženje kvara i predlog manipulacija", Outages = "Prekidi i prijave po potrošaču", Forecast = "Prognoza potrošnje", Protecting = "Zaštita i struje kvara",
            Above = "Mreža 110 i 35 kV", Equipment = "Evidencija opreme";

        private IEnumerable<Capability> Capabilities()
        {
            if (_model is not { } model)
            {
                yield return new(Diagram, No, Has(DataKind.Network) ? "Datoteka mreže ima greške." : "Nema datoteke mreže.", "Datoteka mreže bez grešaka");
                foreach (var title in (string[])[Flow, Watching, Comparing, Faults, Outages, Forecast, Protecting, Above, Equipment])
                    yield return new(title, No, "Čeka ispravnu datoteku mreže.");
                yield break;
            }
            yield return new(Diagram, Ready, "Mreža može da se uveze.");
            yield return _placeholders
                ? new(Flow, Partial, "Radi, ali neki podaci liče na zamenu za nepoznate, pa rezultat nije merodavan.", "Stvarne vršne snage, broj potrošača i dužine")
                : new(Flow, Ready, "Svi potrebni podaci su upisani. Tačnost se vidi tek u poređenju sa merenjima.");
            yield return Watch(model);
            yield return Compare();
            yield return Fault(model);
            yield return Outage(model);
            yield return Demand();
            yield return Protect(model);
            yield return model.Supply is null
                ? new(Above, No, "Nije opisana. Napojne TS se računaju kao da uvek imaju napon.", "Listovi VN sabirnice, VN vodovi, VN transformatori i Napajanje")
                : new(Above, Ready, "Opisana je u datoteci mreže.");
            yield return _assets == 0 ? new(Equipment, No, "Nema spiska opreme.", "Spisak opreme")
                : Valid(DataKind.Assets) ? new(Equipment, Ready, $"U spisku je {_assets:N0} komada.")
                : new(Equipment, Partial, $"U spisku je {_assets:N0} komada, ali ima grešaka.", "Ispravke u spisku opreme");
        }

        private Capability Watch(GridModel model)
        {
            if (_map is not { } map) return new(Watching, No, Has(DataKind.Signals) ? "Spisak signala ima greške." : "Nema spiska signala.", "Spisak signala bez grešaka");
            var remote = Enumerable.Range(0, model.SwitchCount).Where(sw => model.IsOperable(sw) && model.IsRemote(sw)).ToList();
            var seen = remote.Count(sw => map.Setup.Telemetered[sw]);
            var missing = new List<string>();
            if (seen < remote.Count) missing.Add("Položaji ostalih daljinskih aparata");
            if (map.Config.Connections.Any(c => c.Host == "")) missing.Add("Adrese uređaja");
            return new(Watching, seen == 0 ? No : missing.Count == 0 ? Ready : Partial, $"Položaj ima {seen:N0} od {remote.Count:N0} daljinskih aparata.", string.Join(". ", missing));
        }

        private Capability Compare()
        {
            if (_state is not { } state) return new(Comparing, No, Has(DataKind.State) ? "Datoteka sa stanjem ima greške." : "Nema izvoza stanja aparata.", "Izvoz oznaka i stanja svih aparata");
            var share = state.Total == 0 ? 0 : (double)state.Compared / state.Total;
            return new(Comparing, share >= EnoughPositions ? Ready : share > 0 ? Partial : No, $"Prepoznato je {state.Compared:N0} od {state.Total:N0} aparata.",
                share >= EnoughPositions ? "" : _ownNames ? "Iste oznake aparata na obe strane" : "Oznake aparata iz postojećeg sistema u datoteci mreže");
        }

        private Capability Fault(GridModel model)
        {
            const string missing = "Položaj i signal zaštite za prekidače izvoda";
            if (_map is not { } map) return new(Faults, Partial, "Samo u simulaciji, bez signala sa opreme.", missing);
            var heads = model.Feeders.Select(f => f.HeadSwitch).Distinct().ToList();
            var found = heads.Count(sw => map.Setup.Trip[sw] && map.Setup.Telemetered[sw]);
            return new(Faults, found == heads.Count ? Ready : Partial,
                $"Ispad se prepoznaje na {found} od {heads.Count} izvoda.{(map.Setup.Indicator.Any(i => i) ? "" : " Nema signala indikatora kvara, pa se mesto kvara teže određuje.")}", found == heads.Count ? "" : missing);
        }

        private Capability Outage(GridModel model) =>
            model.TotalCustomers == 0 ? new(Outages, No, "Nijedna stanica nema upisan broj potrošača.", "Broj potrošača po stanici")
            : _metered is not { } share ? new(Outages, Partial, "Broj potrošača po stanici je poznat, a merna mesta nisu, pa se prijava vezuje samo za stanicu.", "Spisak mernih mesta")
            : new(Outages, share >= EnoughPositions && Valid(DataKind.MeteringPoints) ? Ready : Partial, $"Merna mesta ima {share * 100:0}% stanica sa potrošačima.",
                share >= EnoughPositions ? "" : "Merna mesta ostalih stanica");

        private Capability Demand() => _demand is { Usable: > 0 } d
            ? new(Forecast, d.Usable == d.Feeders ? Ready : Partial, $"Dovoljno dana ima {d.Usable} od {d.Feeders} izvoda.", d.Usable == d.Feeders ? "" : "Merenja za ostale izvode")
            : new(Forecast, No, Has(DataKind.Demand) ? "Nijedan izvod nema dovoljno dana." : "Nema merenja potrošnje.", $"Potrošnja izvoda po satu za najmanje {NeededDays} dan, i temperatura");

        private static Capability Protect(GridModel model)
        {
            var heads = model.Feeders.Select(f => f.HeadSwitch).Distinct().ToList();
            var set = heads.Count(sw => model.ProtectionOf(sw) is not null);
            if (set == 0) return new(Protecting, No, "Podešenja zaštite nisu upisana.", "List Zaštita");
            var missing = new List<string>();
            if (set < heads.Count) missing.Add("Podešenja ostalih prekidača");
            if (model.Substations.Any(s => s.SupplyMva <= 0 && !(model.Supply?.ElementOf(s.Index) >= 0))) missing.Add("Snaga kratkog spoja na VN strani");
            return new(Protecting, missing.Count == 0 ? Ready : Partial, $"Podešenja ima {set} od {heads.Count} prekidača izvoda.", string.Join(". ", missing));
        }
    }
}
