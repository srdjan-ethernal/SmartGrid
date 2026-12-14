# Smart Grid DMS

Sistem za upravljanje distributivnom mrežom 10 kV: nadzor, proračun tokova snaga, regulacija napona,
alarmi, daljinsko i ručno upravljanje, automatska obnova napajanja posle kvara (FLISR), evidencija prekida i
prijava potrošača (OMS), radni nalozi sa ekipama (WOM) i evidencija opreme sa održavanjem (Asset Management).

Mreža se uvozi iz Excela. Sa opremom se povezuje preko protokola IEC 60870-5-104, a može da radi i kao
simulacija. Veza je do sada isprobana samo sa sopstvenim simulatorom, ne i sa stvarnim uređajem.

## Pokretanje

```
dotnet run --project src/SmartGrid.Web --launch-profile http
dotnet test
```

Aplikacija je na http://localhost:5340. Potreban je .NET 10 SDK. Pri prvom pokretanju otvara se strana
za prvi administratorski nalog, dostupna samo sa računara na kome radi server. Podrazumevane lozinke nema.

## Korisnici

| Uloga | Prava |
|---|---|
| Pregled | Gleda sve ekrane |
| Dispečer | Uz to upravlja aparatima, alarmima, regulacijom napona i planovima, vodi prekide, prijave, naloge, ekipe i opremu |
| Administrator | Uz to uvozi mrežu, spisak signala i spisak opreme, zadaje periodične poslove, menja režim rada, uključuje upravljanje opremom, vodi naloge i simulaciju |

Svaka komanda ide kroz `OperatorConsole`, koja ulogu proverava u bazi i upisuje ko je komandu dao.
Deaktivacija, promena uloge i nova lozinka odmah prekidaju pravo na komande na već otvorenim ekranima.

## Uvoz mreže

Administrator na strani Uvoz preuzima popunjen primer, unosi svoju mrežu i šalje datoteku. Primer sadrži
list Uputstvo, a listovi sa podacima su Mreža, Napojne TS, Stanice, Vodovi i Deonice.

- Podatak koji nedostaje je greška sa brojem reda. Sistem ništa ne pretpostavlja umesto korisnika.
- Greške su i petlja ili paralelno napajanje u osnovnom stanju, kao i izvod bez prekidača u napojnoj TS.
- Stanice koje u osnovnom stanju nemaju napajanje ostaju van mreže i navedene su u upozorenju.
- Bez koordinata šema se crta automatski. Sa njima je geografska ili crtana.

Provera ništa ne menja. Pri aktiviranju se stara mreža zaustavlja, a obe se čuvaju u jednoj transakciji.
Ako čuvanje ne uspe, nastavlja da radi stara. Kada je nova datoteka ispravka iste mreže, položaji aparata i
zabrane manipulacije prenose se po oznaci aparata. Zamena se odbija dok traje kvar, manipulacija ili plan,
i ako bi neka zabrana nestala. Ranije uvezene mreže mogu ponovo da se aktiviraju.

Na izmišljenoj mreži od 1.257 stanica i 64 izvoda provera datoteke traje oko 1,5 s, a najsporija komanda 0,3 s.
Granica je 5.000 stanica, ali tolika mreža nije isprobana.

## Veza sa opremom (SCADA)

Na strani SCADA administrator bira režim rada. Svaki režim ima svoje stanje, pa se simulirani podaci nikada
ne mešaju sa stvarnim, a dnevnik za svaki događaj pamti u kom je režimu nastao.

| Režim | Šta radi |
|---|---|
| Simulacija | Mreža i potrošnja su izmišljene, ništa se ne šalje |
| Proba sa simulatorom opreme | Sve ide preko istog protokola, ali do simulatora na istom računaru |
| Rad sa opremom | Sistem se povezuje sa daljinskim stanicama sa spiska signala |

Spisak signala je Excel datoteka koja povezuje adrese u uređajima sa aparatima u mreži. Predlog za aktivnu
mrežu preuzima se na istoj strani, a u njega se upisuju adrese uređaja i signala. Bez ispravnih adresa rad sa
opremom ne može da se uključi. Ista strana prikazuje stanje veza, poslednju vrednost svakog signala i poruke
koje se ne slažu sa spiskom.

Pravila kojih se sistem drži:

- Položaj se menja tek kada ga oprema javi ili ga dispečer upiše. Slanje komande nije dokaz da je izvršena.
- Komanda se nikada ne ponavlja sama. Ako je uređaj odbije ili potvrda ne stigne, plan staje.
- Kada veza pukne, položaji postaju nepouzdani i komande se odbijaju.
- Upravljanje je na početku isključeno. Uključuje ga administrator, a isključiti može svaki dispečer.
- Kvar se prijavljuje samo uz signal zaštite, posle isteka vremena za automatsko ponovno uključenje. Dotle
  izvod ne može da se uključi iz sistema.
- FLISR počinje kao savetodavni. Ako se indikatori ne slažu, plan se ne izvršava automatski.
- Rad ekipe potvrđuje dispečer. Ako manipulacija prekida napajanje dok ekipa ne uključi drugi aparat, plan
  prvo čeka potvrdu da je ekipa na mestu.
- Posle restarta nijedan započet plan se ne nastavlja.

U probi se kvar zadaje na šemi, a pre zaključenja popravlja u simulatoru na strani SCADA. Tamo mogu da se
prekinu veze i da se zada da oprema odbija komande.

- Komanda se upisuje u bazu pre slanja. Ako upis ne uspe, komanda se ne šalje.

## Više kvarova istovremeno

Za svaki deo mreže bez napona pravi se poseban plan, a planovi u različitim delovima rade uporedo.

- Plan koji se izvršava drži izvode na koje računa. Drugi plan i dispečer tu ne mogu da manipulišu dok traje.
- Ako plan računa na rezervu koju drži drugi plan, traži se druga rezerva ili se čeka da prvi plan završi.
- Planovi se računaju uporedo sa komandama. Ako se mreža u međuvremenu promeni, plan se računa ponovo.
- Ako se predlog promeni pre odobrenja, dispečer dobija novi i odobrava ga ponovo.
- Svaki deo mreže vraća se u osnovno stanje zasebno, bez čekanja da se otkloni kvar na drugom kraju.

Izmereno na veštačkoj mreži od 37.280 stanica sa 100 kvarova, na prenosnom računaru: komanda najčešće do 60 ms,
najsporija 0,5 s u simulaciji i 0,9 s u radu sa opremom, bez vremena za upis u bazu i prikaz.

## Prekidi i prijave

Prekid se otvara i zatvara sam, prema tome ko ima napon. Niko ne može da ga zaboravi ni da mu ručno promeni
vreme. Kvar i svi potrošači prekinuti tokom obnove napajanja čine jedan prekid. Dispečer dodaje uzrok, višu
silu, očekivan povratak napajanja i napomenu.

- Prijava iz stanice bez napona sama se vezuje za prekid, a dispečer odmah vidi šta da kaže potrošaču.
- Tri prijave iz stanice koja ima napon ukazuju na kvar u niskom naponu. Taj prekid se upisuje i završava ručno.
- Prijave iz više stanica istog izvoda ukazuju na poslednji aparat koji im je zajednički.
- SAIDI, SAIFI, CAIDI i MAIFI računaju se za izabrani period, po vrsti, uzroku i izvodu. Izveštaj je u Excelu.
- Prekid do 3 minuta je kratak i ulazi samo u MAIFI. Prekid pripada periodu u kome je počeo.
- Podatke o potrošačima vide samo dispečer i administrator.

Prekidi, prijave i nalozi se vode odvojeno za simulaciju, probu i rad sa opremom. Ekipe su zajedničke.

## Radni nalozi

Nalog ima mesto, hitnost, plan, ekipu, korake, materijal, radne sate i istoriju. Može da se otvori iz prekida,
iz prijave ili sa šeme, i da se odštampa. Za rad u beznaponskom stanju važi:

- Sistem sam određuje aparate koji odvajaju mesto rada i pokazuje ko bi ostao bez napona.
- Zabrane se postavljaju tek kada su svi ti aparati isključeni. Može da ih ukine samo isti nalog.
- Dozvola za rad se izdaje samo ako je mesto odvojeno, bez napona i pod zabranom tog naloga.
- Dok ekipa radi, zabrane ne mogu da se ukinu. Ako neko aparat uključi na licu mesta, javlja se kritičan alarm.
- Nalog se završava kada su svi koraci potvrđeni. Zabrane i tada ostaju dok ih dispečer ne ukine.
- Nalog nikada ne pokreće aparate i ne zaključuje kvar u mreži.
- Dok zabrane važe, povratak u osnovno stanje ne isključuje rezervni pravac od koga zavise potrošači.
- Odštampan nalog nosi vreme štampe i stanja mreže. Nalog iz simulacije ili probe na papiru je tako i označen.

Isključenje u vreme planiranog naloga, na njegovom aparatu, upisuje se kao planirani prekid.

## Oprema

Svaki komad opreme ima inventarski broj, vrstu, status, mesto u mreži ili lokaciju, proizvođača, tip, godine i
istoriju. Vodovi, aparati, stanice i energetski transformatori mogu da se upišu iz modela mreže jednim dugmetom.
Podaci kojih u modelu nema ostaju prazni. Ostalo se unosi ručno ili preko Excela: preuzmi spisak, dopuni ga i uvezi.
Uvoz prepoznaje opremu po inventarskom broju, prvo pokazuje šta bi se promenilo i ništa ne briše.

Stanje se izvodi iz tri činjenice, a odlučuje najlošija:

| Činjenica | Dobro | Zadovoljava | Loše | Kritično |
|---|---|---|---|---|
| Ocena sa pregleda, važi 5 godina | 4 i 5 | 3 | 2 | 1 |
| Starost prema očekivanom veku | ispod 75% | od 75% | od 100% | – |
| Kvarovi u poslednjih 5 godina | – | 1 | 2 | 3 i više |

- Bez ijedne činjenice stanje je „Nije poznato“, nikada „Dobro“. Strana opreme pokazuje iz čega je stanje izvedeno.
- Kada postoji važeća ocena, sama starost ne spušta stanje ispod „Zadovoljava“.
- Za vodove se broje i prekidi zbog kvara na deonici od ugradnje, osim onih koje su izazvali vreme, rastinje,
  životinje, treća lica, greška u radu ili viša sila. Prekid i popravka po njemu su jedan kvar.
- Rizik spaja stanje i broj potrošača koji se preko elementa napajaju u osnovnom stanju. Granice su 100 i 1.000.

Administrator zadaje periodične poslove po vrsti opreme i očekivani vek. Iz spiska rokova dispečer otvara naloge,
do 100 odjednom. Kada se nalog završi, posao i ocena ulaze u istoriju opreme i rok se pomera. Pogrešan zapis se
povlači, ali ostaje vidljiv. Zamena rashoduje staru opremu i povezuje je sa novom.

Oprema se vodi odvojeno za simulaciju, probu i rad sa opremom, a prenosi se preko Excela. Periodični poslovi i
očekivani vek su zajednički.

## Podaci

Baza je SQLite, podrazumevano `src/SmartGrid.Web/storage/dms.db`. Putanja se menja podešavanjem
`Database:Path` (ili promenljivom `Database__Path`). Migracije se primenjuju pri pokretanju:

```
dotnet tool restore
dotnet ef migrations add Naziv --project src/SmartGrid.Web -o Data/Migrations
```

Stanje mreže, dnevnik i trendovi čuvaju se u jednoj transakciji, za manje od sekunde posle svake komande.
Posle restarta sistem nastavlja od poslednjeg sačuvanog trenutka. Ako čuvanje ne uspe, svi ekrani to
prikazuju, a zapisi čekaju u memoriji. Uvezene mreže su u istoj bazi.

## Struktura

Predlog arhitekture za distribuciju sa 37.237 stanica je u [docs/arhitektura.md](docs/arhitektura.md), sa Word verzijom u istom folderu.

| Projekat | Sadržaj |
|---|---|
| `src/SmartGrid.Core` | Model mreže i svi proračuni, bez zavisnosti od weba |
| `src/SmartGrid.Scada` | Protokol IEC 60870-5-104, spisak signala, veza sa jezgrom, simulator opreme |
| `src/SmartGrid.Import` | Čitanje i pisanje Excela, provera podataka o mreži i spiska signala |
| `src/SmartGrid.Web` | Blazor Server ekrani, baza, korisnici i uloge |
| `tests/SmartGrid.Tests` | Testovi proračuna, brava, celog ciklusa kvara na svakoj deonici, uloga i restarta |

Najvažniji fajlovi u jezgru:

- `SampleGrid.cs`: izmišljena mreža, 2 TS 35/10 kV, 4 izvoda, 28 stanica, 5 normalno otvorenih mesta
- `Topology.cs`: ko se odakle napaja
- `PowerFlow.cs`: backward/forward sweep za radijalnu mrežu i automatska regulacija transformatora
- `Interlock.cs`: pravila koja važe za svaku manipulaciju, i operatersku i automatsku
- `SwitchingPlan.cs`: lociranje kvara, izolacija, obnova napajanja, povratak u osnovno stanje
- `NetworkChange.cs`: šta se prenosi u novu mrežu i šta sprečava zamenu
- `DiagramLayout.cs`: raspored šeme za proizvoljnu mrežu
- `GridEngine.cs`: simulacija procesa, alarmi, dnevnik
- `GridEngine.Plans.cs`: više planova istovremeno, računanje u pozadini, izvršavanje
- `Outages.cs`, `GridEngine.Outages.cs`: prekidi, pokazatelji, analiza prijava, mesto rada i zabrane naloga
- `Assets.cs`: stanje, rizik i rokovi opreme, predlog opreme iz modela mreže
- `GridEngine.Live.cs`: rad sa opremom, od prijema signala do potvrde komande

U `SmartGrid.Web/Data`: `OutageDesk.cs` (prekidi i prijave), `WorkOrders.cs` (nalozi i ekipe), `OutageReports.cs`,
`AssetDesk.cs` (oprema, zapisi, poslovi, uvoz), `AssetReports.cs` (stanje, rizik, rokovi, Excel).

## Tok kvara u simulaciji

1. Zaštita isključuje prekidač izvoda. Indikatori kvara daju zonu, ne tačno mesto.
2. FLISR daljinskim aparatima izoluje zonu i vraća napon ostalima. U savetodavnom režimu čeka odobrenje.
3. Posle 45 minuta ekipa nalazi deonicu. Predlog sa ručnim manipulacijama uvek odobrava operater.
4. Popravka traje 3 sata i počinje tek kada su oba kraja deonice isključena.
5. Operater odobrava povratak u osnovno uklopno stanje.

Svaki plan se pre predloga proverava proračunom za najveće opterećenje u naredna 4 sata, bez solarne
proizvodnje. Granice su 100% opterećenja i 0,92 nazivnog napona.

## Poznata ograničenja

- Protokol je proveren na poznatim porukama i sa sopstvenim simulatorom. Pre rada sa opremom potrebno je
  ispitivanje sa nezavisnim IEC 104 alatom i sa stvarnim uređajem.
- IEC 104 nema šifrovanje ni prijavu, a sistem ne podržava IEC 62351. Veza sa opremom mora da ide kroz
  odvojenu mrežu ili VPN.
- Sistem ne sinhronizuje sat u uređajima, ne šalje komande sa vremenskom oznakom i u radu sa opremom ne
  upravlja regulatorom transformatora.
- Jedna veza je jedan uređaj, bez rezervne adrese.
- Računar na kome radi server ne sme da prelazi u mirovanje. Veze se posle toga same vraćaju, ali dotle
  nema nadzora.
- Proračun je simetričan i trofazan, samo za radijalan pogon. Petlje i paralelan rad brave odbijaju.
- Jedan naponski nivo. Sabirnice u stanici su jedan čvor, bez sekcija i spojnih polja.
- Uvoz je samo iz Excela. CIM nije podržan, jer ga svaki sistem izvozi drugačije i potreban je stvaran primer.
- Uvoz još nije isproban na podacima stvarne distribucije.
- Planer pri obnovi radi najviše jedno prebacivanje opterećenja po ostrvu. U večernjem vrhu kvar na
  `TSI-I21` zato ostavlja stanicu I21 (9 potrošača) bez napona do popravke, što plan i prijavi.
- Server radi na jednom računaru, bez rezervnog servera i bez automatske rezervne kopije baze.
- Za pristup preko mreže potreban je HTTPS ispred aplikacije. On još nije podešen.
- Potrošači nisu povezani sa stanicama po imenu ili brojilu. Dispečer stanicu bira sam.
- Potrošač koji je već u prekidu niskog napona broji se dvaput ako i cela stanica ostane bez napona.
- Lični podaci iz prijava se ne brišu sami. Rok čuvanja treba dogovoriti sa distribucijom.
- Ekipa nema svoj ekran. Potvrde sa terena upisuje dispečer. Fotografije i magacin nisu podržani.
- Pravila za rad u beznaponskom stanju i podela uzroka prekida nisu usklađeni sa propisima konkretne distribucije.
- Granice za stanje i rizik i početni očekivani vek su uobičajene procene, a ne metodologija konkretne distribucije.
- Merenja u istoriji opreme su tekst, bez posebnih polja i trendova. Nema dokumenata, fotografija, nabavne vrednosti
  ni amortizacije. Opterećenje opreme ne ulazi u stanje.
- Uz opremu se iz Excela prenosi samo poslednja ocena. Ostatak istorije ostaje u bazi.
- Na mreži sa 1.257 stanica i 4.988 komada opreme Excel sa spiskom se pravi oko 6 s.
- Popravka u simulaciji traje 3 sata i ne zavisi od radnog naloga.
- Svi dispečeri upravljaju celom mrežom. Nema podele po oblastima ni predaje smene.
