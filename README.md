# Ethernal Smart Grid

Sistem za upravljanje distributivnom mrežom srednjeg napona (10 i 20 kV) i mrežom 110 i 35 kV iznad nje:
nadzor, proračun tokova snaga, regulacija napona,
alarmi, daljinsko i ručno upravljanje, automatska obnova napajanja posle kvara (FLISR), evidencija prekida i
prijava potrošača (OMS), radni nalozi sa ekipama (WOM) i evidencija opreme sa održavanjem (Asset Management).

Distribucija se deli na oblasti. Svaka oblast je zaseban server sa svojom bazom i upravlja samo svojom mrežom.
Centar je ista aplikacija pokrenuta u drugoj ulozi: vodi korisnike i prava po oblastima, prikazuje stanje svih
oblasti i čuva kopiju njihovih dnevnika, ali ne može da pošalje komandu. Bez podešavanja aplikacija radi kao
jedna oblast bez centra, kao i ranije.

Mreža se uvozi iz Excela. Sa opremom se povezuje preko protokola IEC 60870-5-104, a može da radi i kao
simulacija. Veza je do sada isprobana samo sa sopstvenim simulatorom, ne i sa stvarnim uređajem.

## Pokretanje

```
dotnet run --project src/SmartGrid.Web --launch-profile http
dotnet test
```

Testovi rade na privremenim bazama SQLite. Ako je u promenljivoj `SMARTGRID_TEST_PG` veza ka serveru
PostgreSQL (na primer `Host=127.0.0.1;Port=5432;Username=dms;Database=postgres`), isti testovi rade na
PostgreSQL, sa posebnom bazom za svaki test, koja se posle briše. Korisnik mora da sme da pravi baze. Testovi druge
lokacije prave dva privremena PostgreSQL servera, pa traže i `SMARTGRID_TEST_PGBIN`, fasciklu sa programima
`initdb` i `pg_ctl`. Bez nje se preskaču.

Aplikacija je na http://localhost:5340. Potreban je .NET 10 SDK. Pri prvom pokretanju otvara se strana
za prvi administratorski nalog, dostupna samo sa računara na kome radi server. Podrazumevane lozinke nema.

## Paket za prvu probu

Paket za Windows sadrži aplikaciju, .NET, datoteke za instalaciju i dva dokumenta: [uputstvo za instalaciju](docs/uputstvo-za-instalaciju.md)
i [plan prve probe](docs/plan-prve-probe.md). Pravi se ovako, a nastaje u fascikli `paket`, koja nije u repozitorijumu:

```
dotnet publish src/SmartGrid.Web -p:PublishProfile=win-paket
```

Prvi put se sa nuget.org preuzima .NET za Windows. Word verzije dokumenata moraju da budu u `docs`.

| Datoteka | Šta radi |
|---|---|
| `napravi-obrasce.cmd` | Spisak potrebnih podataka, prazni obrasci i popunjeni primeri |
| `proveri-podatke.cmd` | Provera fascikle sa podacima, bez instalacije i baze. Izveštaj je u podfascikli `Izveštaj` |
| `instaliraj.cmd` | Fascikle, prava na njima, program i podešavanja za probu: samo nadzor, HTTPS, dnevna kopija |
| `pokreni.cmd`, `zaustavi.cmd` | Provera servera i pokretanje preko Windows Task Schedulera, odnosno uredno gašenje |
| `azuriraj.cmd`, `ukloni.cmd` | Nova verzija, uz čuvanje prethodne, i uklanjanje bez brisanja podataka |

Iste komande postoje i bez paketa, iza `dotnet run --project src/SmartGrid.Web --`:

- `--obrasci <fascikla>` i `--proveri-podatke <fascikla>`. Izlazni kod provere je 0 kada nema grešaka, 1 kada ih ima, a 2 kada provera nije ni počela.
- `--podesavanja <datoteka>` čita podešavanja iz te datoteke. Komandna linija ima prednost nad njom.
- `--proveri-server`, `--zaustavi` i `--sacekaj-pocetak` uz `--podesavanja`.

Podešavanje `Service:Folder` je fascikla u kojoj aplikacija drži datoteku dok radi. Preko nje se uredno gasi i sprečava
se druga kopija nad istim podacima.

Ista provera podataka je i na strani `/priprema`, za administratora. Provera ništa ne uvozi i ne čuva. Granice za
upozorenja su pretpostavke i navedene su u izveštaju.

## Korisnici

| Uloga | Prava |
|---|---|
| Pregled | Gleda sve ekrane |
| Dispečer | Uz to upravlja aparatima, alarmima, regulacijom napona i planovima, vodi prekide, prijave, naloge, ekipe i opremu, i odobrava verzije mreže |
| Ekipa | Na telefonu vidi i vodi samo radne naloge svoje ekipe. Mrežu i ostale ekrane ne vidi |
| Administrator | Uz to uvozi mrežu, spisak signala i spisak opreme, zadaje periodične poslove, menja režim rada, uključuje upravljanje opremom, vodi naloge i simulaciju |

Svaka komanda ide kroz `OperatorConsole`, koja ulogu proverava u bazi i upisuje ko je komandu dao.
Dispečer i administrator se prijavljuju lozinkom i kodom sa telefona (vidi „Bezbednost“).
Deaktivacija, promena uloge i nova lozinka odmah prekidaju pravo na komande na već otvorenim ekranima.
Kada baza ne odgovara, komande se odbijaju sa tim razlogom, a nadzor radi dalje i dispečer ostaje prijavljen.

## Oblasti i centar

Centar se pokreće sa `Node:Role=Center`. Oblast dobija oznaku, naziv, adresu centra i ključ:

| Podešavanje | Primer | Značenje |
|---|---|---|
| `Region:Code` | `NS` | Oznaka oblasti, 2 do 10 velikih slova ili cifara |
| `Region:Name` | `Novi Sad` | Naziv u gornjoj traci |
| `Region:Center` | `https://dms-centar.firma.rs` | Adresa centra. Mora `https`, osim na istom računaru |
| `Region:Key` | | Ključ koji centar prikaže jednom, pri dodavanju oblasti ili izdavanju novog |

Pogrešno podešavanje zaustavlja pokretanje. Administrator centra na strani Podešavanje dodaje oblast i
dobija njen ključ. Centar čuva samo otisak ključa.

Veza uvek ide od oblasti ka centru, na 2 s. Oblast šalje kratko stanje (potrošači bez napona, kvarovi, planovi,
alarmi, ko je u smeni) i nove zapise iz dnevnika, najviše 500 odjednom. Centar vraća do kog zapisa je sve
sačuvao i korisnike koji smeju da rade u toj oblasti, ako su se promenili. Ništa iz odgovora ne može da pomeri
aparat. Ako centar ne odgovara, oblast radi dalje sa korisnicima koje ima, na ekranu piše od kada je bez centra,
a zapisi čekaju u njenoj bazi i posle stižu redom, bez gubitka i bez ponavljanja. Centar odbija drugi server
koji se predstavi istom oznakom dok se prvi javlja.

Korisnici se vode u centru. Pravo u centru je „Samo oblasti“ (vidi samo oblasti u kojima radi), „Pregled“ (vidi sve)
ili „Administrator“. Pravo u svakoj oblasti zadaje se posebno: Pregled, Dispečer ili Administrator. Promena važi
u oblasti za nekoliko sekundi i odmah prekida već otvorene ekrane. Oblast dobija samo naloge koji u njoj smeju da
rade, i u njoj se oni ne mogu menjati. Nalog sa privremenom lozinkom ne važi u oblasti dok korisnik ne promeni
lozinku u centru. Lokalni nalozi oblasti ostaju i ne diraju se. Ako lokalni nalog ima isto ime kao nalog iz
centra, važi lokalni, a centar to prikazuje kod oblasti. Preporuka je da svaka oblast čuva bar jedan lokalni
administratorski nalog za slučaj da centar nije dostupan.

Uz stanje oblast šalje i prekide i naloge koji su se promenili, najviše 200 odjednom, i zbirove opreme. Prekid ide
bez napomena i prijava, a nalog bez opisa posla. Oblast pamti šta je centar potvrdio, a jednom dnevno šalje ponovo
sve iz poslednjih 400 dana. Centar na strani Prekidi prikazuje prekide u toku i SAIDI, SAIFI, CAIDI i MAIFI po
oblasti i za celu distribuciju, sa Excel izveštajem (`/centar/prekidi/izvestaj.xlsx?od=…&do=…`). Svaka oblast
računa sa svojim brojem potrošača i svojim vremenom, i to samo za režim u kome sada radi. Strana Nalozi prikazuje
otvorene naloge svih oblasti, sa zakasnelim i hitnim na vrhu. Korisnik sa pravom „Samo oblasti“ vidi samo svoje oblasti.

Svaki server ima svoj kolačić prijave, pa se prijava u centar ne prenosi u oblast, ni kada su na istom računaru.
Dva servera iste oblasti dele ključeve prijave preko baze, pa prijava ostaje i kada rezervni preuzme.

## Rezervni server

Na PostgreSQL oblast (i centar) može da ima dva servera na istoj bazi. Jedan upravlja, drugi čeka. Pravo na
upravljanje je jedan red u bazi sa rokom od 15 s, koje aktivni server obnavlja svake 3 s. Vreme se meri satom
baze, ne servera. Uz pravo ide broj koji samo raste pri svakom preuzimanju.

Rezervni server ne učitava ništa dok čeka. Na svojoj adresi prikazuje stranu „Rezervni server“ sa imenom
servera koji upravlja (odgovor 503, pa ga raspodeljivač opterećenja zaobilazi; stanje je i na `/stanje-cvora`).
Kada pravo istekne, preuzima ga, primenjuje migracije, učitava stanje iz baze i ponovo čita položaje sa opreme.
Komanda koja je bila poslata pre pada ne šalje se ponovo: ostaje „nije potvrđena“ dok oprema ne javi položaj.

Upis komande pre slanja i svako čuvanje stanja proveravaju pravo i njegov broj u istoj transakciji. Server koji
je izgubio pravo, a toga još nije svestan (na primer zastao je), zato ne može ni da pošalje komandu ni da
prepiše ono što je novi sačuvao. Kada sazna da je drugi preuzeo, sam se zaustavlja. Ako baza ne odgovara,
nadzor radi dalje, a komande se odbijaju.

| Podešavanje | Podrazumevano | Značenje |
|---|---|---|
| `Node:Name` | ime računara | Ime servera na strani rezervnog servera i u dnevniku |
| `Node:Location` | prazno | Lokacija servera, na primer `Beograd` |
| `Failover:Standby` | `true` | Sa `false` drugi server na istoj bazi odbija da se pokrene, kao ranije |
| `Failover:Automatic` | `true` | Sa `false` server ne preuzima sam od servera na drugoj lokaciji, već čeka odobrenje |
| `Failover:Key` | prazno | Ključ (najmanje 12 znakova) koji dežurni upisuje na strani rezervnog servera da odobri preuzimanje |
| `Failover:LeaseSeconds` | `15` | Rok prava na upravljanje, od 3 do 300 s |

Dve lokacije ne mogu same da odluče koja je ispravna kada se veza između njih prekine, pa server na drugoj
lokaciji, ako koristi istu bazu, treba pokrenuti sa `Failover:Automatic=false`. Preuzimanje tada odobrava dežurni, imenom i ključem, a
odobrenje se upisuje u dnevnik. Na istoj lokaciji preuzimanje je automatsko. Server se planski gasi tako što
odmah predaje pravo, pa rezervni preuzima za oko 2 s.

Izmereno na jednom računaru, sa dva procesa i PostgreSQL 18: posle nasilnog gašenja aktivnog servera rezervni
je otvorio stranu za 16,0 s (15 s roka i oko 1 s pokretanja). Cilj iz arhitekture je manje od 60 s.

Ako se koristi rezervna kopija (`Backup:Folder`), oba servera treba da imaju istu fasciklu, jer kopije pravi samo
server koji upravlja.

Za novu verziju oba servera treba zaustaviti, jer rezervni sa novom verzijom menja bazu tek kada preuzme.
Kada se server gasi, za zatvaranje otvorenih strana ima 5 s, a poslednje čuvanje i predaja prava imaju svoje vreme posle toga.

### Druga lokacija

Druga lokacija ima svoj server i svoju bazu, koja je stalna kopija baze prve lokacije. Kopiranje radi sam PostgreSQL.
Aplikacija prati koliko kopija kasni, odlučuje kada druga lokacija sme da preuzme i tada kopiju proglašava glavnom bazom.

| Podešavanje | Značenje |
|---|---|
| `Database:Connection` | Baza na lokaciji ovog servera |
| `Node:Location` | Lokacija ovog servera, obavezno. Ne menjati kasnije, jer bi izgledalo kao preuzimanje |
| `Failover:Peer` | Veza ka bazi na drugoj lokaciji. Na svakoj lokaciji pokazuje na onu drugu |
| `Failover:Witness` | Treći glas: mala PostgreSQL baza na trećem mestu. Jedna može da služi za sve oblasti |
| `Failover:Key` | Obavezno, najmanje 12 znakova |
| `Failover:Automatic` | Sa `true` i trećim glasom druga lokacija preuzima sama. Bez trećeg glasa uvek odlučuje dežurni |

Kada druga lokacija preuzima (rokovi važe za `Failover:LeaseSeconds` od 15 s):

| Slučaj | Šta se dešava |
|---|---|
| Planirana predaja | Administrator je pokreće na strani „Održavanje“. Server sačuva sve, upiše kome predaje i stane. Druga lokacija preuzima čim ta ponuda stigne u kopiju, pa se ništa ne gubi |
| Gubitak lokacije, ima trećeg glasa | Kopija 20 s ne dobija nove podatke, a treći glas potvrđuje da prva lokacija ne upravlja. Druga preuzima sama |
| Gubitak lokacije, bez trećeg glasa | Posle 75 s druga lokacija traži odobrenje. Dežurni upisuje ime i ključ na njenoj strani |
| Kopija je kasnila više od 60 s | Odobrava dežurni i kada treći glas radi, jer bazi nedostaju podaci |
| Prva lokacija odsečena i od kopije i od trećeg glasa | Nadzor radi, a komande se odbijaju posle 15 s, jer je druga možda već preuzela |
| Stara lokacija se vrati | Njena baza je ostala iza. Server to vidi, ne preuzima i ne nudi odobrenje. Bazu treba ponovo napraviti kao kopiju. Ako se druga lokacija ne javlja, pita dežurnog |

Bez trećeg glasa sistem ne može da zna da li je prva lokacija zaista stala. Zato dežurni odobrava tek kada je
potvrđeno da je ugašena.

Posle preuzimanja zbog prekida poslednji zapisi sa izgubljene lokacije možda nisu stigli u kopiju. Upravljanje
opremom je zato isključeno dok administrator na strani „Održavanje“ ne potvrdi da su proverene zabrane, dozvole za rad i
položaji. U dnevniku ostaje do kog trenutka kopija ima podatke i ko je odobrio prelazak. Posle planirane predaje te
provere nema.

Aplikacija se posle predaje ugasi. Na serveru treba da je pokreće servis koji je sam ponovo podiže. Tada čeka kao
rezervna. Korisnici otvaraju adresu druge lokacije, ili se jedno ime prebaci na nju.

Priprema kopije je posao administratora baze. Uobičajen redosled za PostgreSQL 18 (**ove naredbe nisu isprobane**, vidi dole):

1. Na glavnoj bazi korisnik sa pravom `REPLICATION`, pristup u `pg_hba.conf` i mesto za kopiju (`pg_create_physical_replication_slot`).
2. Na drugoj lokaciji `pg_basebackup -h <glavna> -U <korisnik> -D <folder> -R -S <mesto> -X stream`, pa pokretanje servera.
3. Pravo da aplikacija proglasi kopiju: `GRANT EXECUTE ON FUNCTION pg_promote(boolean, integer) TO <korisnik aplikacije>`. Upisuje se na glavnoj bazi, u bazi aplikacije.
4. Isto važi i za drugi smer, jer posle preuzimanja nekadašnja glavna postaje kopija.

Izmereno na jednom računaru, sa dva PostgreSQL 18 servera, dva procesa i trećim glasom, uz rok od 15 s: planirana predaja
trajala je 14 s od naredbe do otvorene strane, a preuzimanje posle nasilnog gašenja i servera i baze 31 s. Promene su u
kopiju stizale kao datoteke kroz zajedničku fasciklu, na oko 1 s. **Strimovanje preko mreže i dva odvojena računara nisu isprobani.**

## Bezbednost

| Podešavanje | Podrazumevano | Značenje |
|---|---|---|
| `Security:TwoFactor` | `Operators` | Ko se prijavljuje i kodom sa telefona: `Operators` (dispečer i administrator), `All` ili `Off` |
| `Security:CommandNetworks` | prazno | Mreže iz kojih se daju komande, na primer `10.20.0.0/16; 10.30.5.0/24`. Prazno: iz svake |
| `Security:Proxies` | prazno | Adrese obrnutih posrednika (reverse proxy) kojima se veruje adresa klijenta |
| `Security:JournalKey` | prazno | Ključ (najmanje 16 znakova) za pečat dnevnika. Čuva se van baze |
| `Security:RequireHttps` | `false` | Sa `true` server radi samo preko HTTPS-a. Za rad preko mreže treba da bude uključeno |

**Prijava u dva koraka.** Posle lozinke korisnik upisuje šestocifreni kod iz aplikacije na telefonu (TOTP, RFC
6238). Ko još nema podešen kod, posle prve prijave može samo da ga podesi: ključ se prikazuje kao tekst i kao
adresa `otpauth://`, a posle potvrde dobija 8 rezervnih kodova koji važe po jednom. Administrator na strani
Korisnici poništava kod za izgubljen telefon, a korisnik ga posle podešava ponovo. Nalozi iz centra podešavaju
kod posebno u svakoj oblasti, jer ključ ne napušta bazu oblasti.

**Mreže za komande.** Ekrani se vide odasvud, a komande prolaze samo sa stranice otvorene iz navedenih mreža.
Adresa se uzima pri otvaranju stranice i ne može da je promeni pregledač.

**Pečat dnevnika.** Svaki zapis dnevnika nosi kod (SHA-256, sa ključem HMAC-SHA256) izračunat iz svog sadržaja i
koda prethodnog zapisa. Baza odbija izmenu i brisanje zapisa. Ko to isključi i promeni zapis, prekida lanac:
administrator na strani Dnevnik pokreće proveru, koja pokazuje prvi zapis koji ne odgovara. Bez ključa onaj ko
ima pristup bazi može da izračuna nove kodove, pa ključ treba podesiti i čuvati odvojeno od baze. Brisanje
poslednjih zapisa lanac ne otkriva, za to je potrebna kopija dnevnika na drugom mestu. Uz svaku rezervnu kopiju
upisan je i kod njenog poslednjeg zapisa, pa poređenje sa starijom kopijom pokazuje da li je kraj dnevnika odsečen.

**HTTPS.** Sertifikat izdaje distribucija. Upisuje se u podešavanja servera, na primer:

```
Kestrel__Endpoints__Https__Url=https://*:443
Kestrel__Endpoints__Https__Certificate__Path=/etc/dms/server.pem
Kestrel__Endpoints__Https__Certificate__KeyPath=/etc/dms/server.key
Security__RequireHttps=true
```

Može i `.pfx` datoteka sa `Certificate__Password`. Sa `Security:RequireHttps` strane otvorene bez zaštite prelaze
na HTTPS ako server ima i HTTP adresu, kolačići važe samo preko HTTPS-a, a drugi sistemi se odbijaju, jer je njihov
ključ već putovao nezaštićen. Isti sertifikat koristi i strana rezervnog servera, a ključ za preuzimanje prima se
samo preko HTTPS-a. Zamenjenu datoteku sertifikata server preuzima bez ponovnog pokretanja. Ako HTTPS završava na
posredniku ispred aplikacije, njegovu adresu treba upisati u `Security:Proxies`.

## Održavanje servera

Strana `/odrzavanje` je za administratora, u oblasti i u centru. Na vrhu piše da li je server spreman za rad:
rezervna kopija i proba vraćanja, prostor, zaštita veze i rok sertifikata, prijava u dva koraka, ključ dnevnika,
mreže za komande i rokovi čuvanja. Broj u navigaciji kaže koliko stvari treba odmah rešiti.

### Rezervna kopija

| Podešavanje | Podrazumevano | Značenje |
|---|---|---|
| `Backup:Folder` | prazno | Fascikla za kopije, na drugom disku ili serveru. Prazno: kopije se ne prave, a strana to javlja |
| `Backup:Time` | `02:30` | Vreme dnevne kopije. Ako je server tada bio ugašen, pravi je čim se pokrene |
| `Backup:KeepDays` | `14` | Posle koliko dana se kopija briše. Najnovija isprobana se ne briše nikada |
| `Backup:TestConnection` | prazno | Drugi PostgreSQL server za probu vraćanja. Prazno: isti server |

Kopija važi kao dobra tek kada se od nje stvarno napravi baza. SQLite kopija se otvara i proverava, a PostgreSQL
kopija se vraća u privremenu bazu, koja se posle briše. Upoređuju se broj redova u svakoj tabeli i pečat dnevnika.
Za to nalog baze treba pravo `CREATEDB` i na serveru mesta za još jednu bazu. Bez tog prava kopija se samo pročita, a
strana kaže da vraćanje nije isprobano. Kopija drži jedan trenutak i pravi se dok sistem radi. Aplikacija je pravi
sama, pa `pg_dump` nije potreban.

Kopija se pravi i pre nego što nova verzija programa promeni bazu. Ako tada ne uspe, baza se ne menja i aplikacija se
ne pokreće. Uz svaku kopiju stoji kontrolni zapis (`.json`) bez kojeg vraćanje nije moguće. U kopiji su i lični podaci i
kodovi lozinki, a datoteka nije šifrovana, pa pristup fascikli treba ograničiti.

Vraćanje, dok je aplikacija zaustavljena i sa istim podešavanjima:

```
SmartGrid.Web --vrati-kopiju "putanja do kopije"
```

Postojeći podaci se ne brišu. SQLite baza ostaje pod imenom `…-pre-vracanja-…`, a za PostgreSQL treba upisati novu ili
praznu bazu u `Database:Connection`. Posle vraćanja je upravljanje opremom isključeno. Svima piše da zabrane i dozvole
upisane posle kopije nisu na ekranu, dok administrator ne potvrdi da je to provereno. Centar vraćenu oblast prihvata
kao novu bazu i uklanja otvorene prekide i naloge koje ona više nema.

### Rokovi čuvanja

Administrator upisuje koliko dana se čuvaju lični podaci iz zatvorenih prijava, događaji brojila, slike uz završene
naloge i rezultati vežbi. Najkraći rok je 30 dana. Pre upisa se vidi koliko zapisa će odmah biti obrisano. Dok rok nije upisan, ništa se
ne briše. Od prijave ostaju vreme, vrsta, stanica i prekid, zbog izveštaja. Dnevnik, prekidi i nalozi se ne brišu.
Obrisani podaci postoje u rezervnim kopijama dok i one ne isteknu.

## Smena

Na strani Smena dispečer preuzima smenu ili joj se pridružuje. Predaja ide sa napomenom, a sistem sam dodaje
kvarove, prekide, planove, komande bez potvrde, naloge u radu, zabrane, aparate van osnovnog stanja,
nepotvrđene alarme i ručnu regulaciju. Dispečer koji predaje odgovara za mrežu dok drugi ne potvrdi da je
pročitao i preuzme. Stanje u trenutku preuzimanja čuva se uz predaju. Ako predaja nije moguća, smena se
preuzima bez predaje, uz razlog koji ostaje u dnevniku.

Administrator oblasti može da uvede pravilo da komande daje samo dispečer u smeni. Pravilo važi i za
administratora. Isključenje upravljanja opremom (prelazak na samo nadzor) ostaje dozvoljeno svakom dispečeru,
jer ne sme da čeka. Bez tog pravila smena je samo evidencija, kao pomoć pri predaji.

## Izveštaj centra

Strana Izveštaj centra (`/izvestaj`) pokazuje šta se desilo u danu ili smeni: prekide sa SAIDI i SAIFI za period,
upozorenja i kritične alarme, radnje dispečera i ekipa iz dnevnika, otvorene i zatvorene naloge i predaje smene.
Kad period ide do sada, na vrhu je „Preuzima sledeća smena“: prekidi u toku sa procenom povratka, poslovi koji su
zapeli, nepotvrđeni alarmi, nalozi bez ekipe ili koji kasne, ekipe na terenu i planirani radovi u narednih 24 sata.
Period je najviše 31 dan, a strana pokazuje po 300 alarma i radnji (ostalo je u dnevniku). Izveštaj se štampa ili
čuva kao PDF iz pregledača i preuzima kao Word. Link je i na strani Smena.

## Obuka

Strana Obuka služi za vežbanje dispečera. Vežba teče na kopiji mreže u memoriji, sa posebnim satom. Koristi iste
proračune, brave i planove kao stvarni rad, ali nema vezu sa opremom i ništa ne upisuje u dnevnik, prekide i prijave
stvarne mreže. Zato u njoj može da radi svako ko vidi ekrane oblasti, i korisnik sa ulogom Pregled.

- **Priprema.** Administrator je instruktor. Zadaje dan, sat, opterećenje, trajanje i događaje: kvar na deonici,
  aparat koji ne izvršava komande, prekid veze sa stanicom, promenu opterećenja i poziv potrošača. Sistem može sam da
  predloži do pet vežbi za mrežu koja je u radu.
- **Vežba.** Polaznik sam bira vežbu ili mu je instruktor zada. Vidi samo uputstvo, a događaje tek kada se dese. Vreme
  ubrzava do 60 puta, a kada se nešto desi ono se samo vraća na običnu brzinu. Instruktor može da gleda i da doda
  događaj. Kada polaznik zatvori stranu, vreme stoji, a duži prekid se upisuje u tok vežbe.
- **Ocena.** Ista vežba se računa još jednom, bez ljudi, tako da sistem odmah izvršava svaki svoj predlog. Polaznik se
  poredi sa tim, uz 5 minuta za razmišljanje po potrošaču. Poeni su: vraćanje napajanja 50, prva radnja 10, bez
  pokušaja uključenja na kvar 15, opterećenje i napon 10, zabrane oko mesta rada 10, prijave 5. Deo kog u vežbi nema ne
  ulazi u ocenu, a ostalo se preračunava na 100. Ko ranije završi, računa mu se kao da su preostali potrošači bez napona
  do planiranog kraja. Uz svaki deo piše kako je izračunat, a da li je vežba položena odlučuje instruktor.

Rezultat vide samo polaznik i administratori. Dispečer koji je u smeni nad stvarnom opremom ne može da počne vežbu. Na
jednom serveru teče najviše 5 vežbi odjednom (`Training:MaxRuns`), a `Training:Enabled=false` isključuje obuku.

## Uvoz mreže

Administrator na strani Verzije mreže preuzima popunjen primer, unosi svoju mrežu i šalje datoteku. Primer sadrži
list Uputstvo, a listovi sa podacima su Mreža, Napojne TS, Stanice, Vodovi i Deonice. Listovi Spojna polja,
VN sabirnice, VN vodovi, VN transformatori, Napajanje, Izvodi 0,4 kV, Elektrane i Zaštita nisu obavezni. Drugi primer na
istoj strani sadrži i mrežu 110 i 35 kV, treći velike solarne elektrane, a četvrti podešenja zaštite.

Umesto Excela može i CIM (vidi „CIM“ niže).

- Podatak koji nedostaje je greška sa brojem reda. Sistem ništa ne pretpostavlja umesto korisnika.
- Napojna TS od 20 kV ima „20“ u koloni Napon (kV). Stanica dobija napon napojne TS iz koje se napaja, a
  upisan napon koji se ne slaže sa njom je greška. Deonica koja spaja mreže različitog napona je upozorenje.
- Spojno polje spaja dve sekcije sabirnica istog postrojenja. Uključeno spojno polje između dve sekcije koje
  obe imaju napajanje je paralelan rad i greška.
- Greške su i petlja ili paralelno napajanje u osnovnom stanju, kao i izvod bez prekidača u napojnoj TS.
- Stanice koje u osnovnom stanju nemaju napajanje ostaju van mreže i navedene su u upozorenju.
- List Izvodi 0,4 kV ima kolone Stanica, Izvod, Naziv i Osigurač (A). Izvodi služe za prekide i prijave, a u
  proračun ne ulaze. Koji je potrošač na kom izvodu, kaže spisak mernih mesta (vidi „Veze sa drugim sistemima“).
- List Elektrane ima kolone Šifra, Naziv, Stanica, Instalisana snaga (kWp) i Odobrena snaga (kW). U njega idu elektrane
  sa kojima se dogovara ograničenje. Mali krovovi ostaju zbir po stanici, u koloni Solarna snaga (kWp) lista Stanice.
- List Zaštita ima kolone Prekidač, I> (A), t> (s), I>> (A), t>> (s) i Moć prekidanja (kA). Struje su primarne. Uz njega
  idu neobavezne kolone Snaga kratkog spoja VN (MVA) na listu Napojne TS i Kratkotrajna struja 1 s (kA) na listu
  Vodovi. Podešenje koje ne vidi kvar na svom izvodu je upozorenje, a ne greška.
- Bez koordinata šema se crta automatski. Sa njima je geografska ili crtana.
- Mesto na mapi: uz geografsku šemu to su njene koordinate. Uz automatsku ili crtanu šemu popunjavaju se kolone Mapa X (istok)
  i Mapa Y (sever) na listovima Napojne TS i Stanice, u stepenima (WGS 84) ili u metrima. Mapa se prikazuje samo kad ih imaju
  svi redovi; kad ih ima samo deo, uvoz to javlja kao upozorenje.

### CIM

Na istoj strani se bira i izvoz iz drugog sistema: CGMES 2.4.15 ili 3.0, ili CIM za distribuciju (IEC 61968-13), kao `.xml`, `.rdf` ili `.zip`,
ukupno do 100 MB. Ako je podeljen na više datoteka (EQ, SSH, TP, GL), biraju se sve odjednom.

- Jedinice (kV ili V, MW ili W, km ili m) prepoznaju se po vrednostima i ispisuju se iznad rezultata. Proveri ih.
- Aparati jednog polja svode se na jedan, a predstavlja ih onaj koji može da prekine najveću struju. Izostavljeni su navedeni.
- Osnovno stanje je `Switch.normalOpen`, a ako ga nema, položaj iz SSH. Daljinski je upravljan aparat koji ima komandu
  (`Control.PowerSystemResource`). Ako nijedan nema, svi su ručni.
- Napojna TS je transformator sa jednom stranom od 30 kV naviše i drugom od 1 do 30 kV. Mreža od 30 kV naviše uvozi se samo
  ako ima tačku napajanja (`ExternalNetworkInjection`).
- Potrošnja iza transformatora 10/0,4 kV sabira se po stanici. Solarna elektrana do 30 kW ulazi u zbir stanice.
- Kada nešto nedostaje, dugme „Preuzmi pročitano kao Excel“ daje sve što je pročitano, da se dopuni i uveze.

Mreža u radu i svaka verzija preuzimaju se i kao CIM: zip sa datotekama EQ, SSH i GL (kada mreža ima mesta na mapi) po CGMES 3.0, i
DIST sa onim čega tamo nema (broj potrošača, vrste vodova, izvodi, zaštita). Kada napojna TS nema opisanu mrežu iznad sebe, u
datoteku se upisuje pretpostavljeni viši napon od 110 kV. Izvodi 0,4 kV i raspored crtane šeme se ne izvoze.

Uvoz ne menja mrežu u radu. Verzija prolazi četiri koraka:

| Stanje | Ko | Šta se dešava |
|---|---|---|
| Uvezena | Administrator | Datoteka je proverena i sačuvana. Strana verzije pokazuje sve razlike prema mreži u radu |
| Čeka odobrenje | Administrator | Pregledao je razlike i napisao zašto se mreža menja |
| Odobrena | Dispečer ili drugi administrator | Pregledao je iste razlike. Onaj ko je verziju uvezao ili poslao ne može da je odobri |
| U radu | Administrator | Verzija zamenjuje mrežu u radu |

- Poređenje ide po oznaci elementa, pa redosled redova u datoteci nije važan. Navodi šta je novo, uklonjeno i
  izmenjeno, sa starom i novom vrednošću. Prvo su izmene važne za rad: veze, osnovno stanje, daljinsko
  upravljanje i granice opterećenja. Ispravka jedne vrste voda navodi se jednom, a ne za svaku deonicu. Uz to
  stoje zbirovi, najveće opterećenje i najniži napon obe mreže.
- Navodi i opremu, nezavršene naloge i merna mesta čiji element više ne postoji. To ne sprečava puštanje u rad.
- Verzija može da se vrati na doradu uz razlog, i posle odobrenja, dok nije u radu. Uvezen sadržaj se ne menja,
  pa se ispravljena datoteka uvozi kao nova verzija.
- Odobrenje važi samo prema mreži sa kojom je verzija upoređena. Ako se u međuvremenu pusti druga, verzija
  mora ponovo da se pošalje na odobravanje.
- Mrežu koja je bila u radu neposredno pre sadašnje administrator vraća odmah, bez novog odobravanja. Za starije
  mreže odobravanje je potrebno.
- Prvu mrežu u sistemu, dok radi simulacija, može da pripremi i odobri isti korisnik.
- Ugrađeni primer administrator može da uključi samo u simulaciji, bez odobravanja.
- Ko je šta uradio i zašto ostaje na strani verzije i u dnevniku.

Pri puštanju u rad se stara mreža zaustavlja, a obe se čuvaju u jednoj transakciji. Ako čuvanje ne uspe,
nastavlja da radi stara. Kada je to nova verzija iste mreže, položaji aparata i zabrane manipulacije prenose se
po oznaci aparata. Zamena se odbija dok traje kvar, manipulacija ili plan, i ako bi neka zabrana nestala. To
važi i za povratak prethodne mreže.

Na izmišljenoj mreži od 1.257 stanica i 64 izvoda provera datoteke traje oko 1,5 s, a najsporija komanda 0,3 s.
Granica je 40.000 stanica. Provera podataka bez čitanja Excela traje 0,4 s za oblast od 7.556 stanica i 3,4 s
za mrežu od 37.745 stanica. Poređenje dve verzije traje 0,2 s za istu oblast i oko 1,5 s za celu mrežu. Čitanje Excela te veličine trajalo je u ranijem merenju oko 8 s.

## Mapa

Strana Mapa (`/mapa`) pokazuje mrežu srednjeg napona na mestima gde stanice stvarno jesu, sa razmerom. Boje su iste kao na
šemi: po izvodima, ili po opterećenju i naponu. Vide se stanice bez napona, kvar i zona u kojoj se traži, i aparati koji su
isključeni, van osnovnog stanja ili sa zabranom. Klik bira element, a desno su njegovi podaci i komande, kao na šemi. Veza
„Prikaži na šemi“ i „Prikaži na mapi“ prelazi sa jednog prikaza na drugi sa istim izborom. Velika mreža se prvo vidi u celini,
a pojedinačni elementi kad se uveća deo.

Na mapi su i prekidi u toku i otvorene prijave potrošača (dugme „Prekidi i prijave“ ih skriva). Prekid je senka preko stanica
bez napona sa oznakom broja potrošača i trajanja, a prijave su brojevi na stanicama. Kad potrošači javljaju da nemaju napon
iz stanica za koje sistem misli da imaju napon, a nijedan prekid ni nalog to ne objašnjava, mapa crta „moguć kvar“: kod
aparata koji je zajednički tim stanicama, ili kod same stanice ako su sve prijave iz nje (tada je kvar verovatno u mreži
0,4 kV). To je isti nagoveštaj kao na strani Prijave, a ne nalaz: treba proveriti stvarni položaj aparata. Desno je spisak
prekida, prijava i mogućih mesta kvara, a klik na stavku bira mesto na mapi.

Dugme „Ekipe i nalozi“ prikazuje naloge u toku (oznaka „N“ i broj, hitni crveno) i ekipe. Program ne prati telefone ekipa, pa je
ekipa tamo gde je njen nalog: puna oznaka kad radi, isprekidana kad je na putu. Slobodna ekipa stoji na mestu naloga koji je
poslednji završila, ako je to bilo u poslednjih 12 sati, a inače se ne zna gde je. Kad se izabere mesto na mapi, desno piše
koje su slobodne ekipe najbliže, vazdušnom linijom, i nalog na tom mestu koji čeka ekipu može odmah da se dodeli najbližoj.

Na telefonu ekipe (`/teren`) nalog koji ima mesto u mreži prikazuje malu mapu oko mesta rada: okolne stanice, napon, isključene
aparate i aparate oko mesta rada. Mapa se crta na serveru jednom, bez stalne veze, jer signal na terenu ume da bude slab, pa
za novije stanje treba osvežiti stranu. Kad su koordinate u stepenima, dugme „Otvori u aplikaciji za mape“ otvara mesto u
aplikaciji za mape na telefonu (adresa `geo:`), a koordinate stoje i kao tekst. Za podlogu sa ulicama i na telefonu važi isto što i za mapu u centru.

Deonica se crta po svojoj trasi, ako je trasa u podacima, a inače kao prava linija između stanica. Trasa se uvozi sa lista
„Trase“ u Excelu (deonica, redni broj tačke, X i Y, u istim jedinicama kao mesta stanica) ili iz CIM-a, iz tačaka lokacije
voda (`Location`/`PositionPoint` uz `ACLineSegment`), i izvozi se na oba načina. Trasa daje i mesto rada na deonici (sredina
trase), pa su udaljenosti ekipa tačnije, a u detaljima deonice piše dužina trase na mapi. Uvoz upozorava kad se trasa i
dužina deonice mnogo razlikuju.

Mreža 110 i 35 kV je na mapi (dugme „110 i 35 kV“): vodovi 110 kV debljom, a 35 kV tanjom linijom, isključen vod isprekidano,
vod bez napona sivo. VN sabirnica uzima mesto napojne TS koju napaja, a ostale sabirnice iste stanice to isto mesto. Stanica
bez napojne TS (na primer TS 110/35 kV) dobija mesto kolonama „Mapa X“ i „Mapa Y“ na listu VN sabirnice, ili iz CIM-a.
Trasa VN voda se upisuje na isti list „Trase“, sa šifrom voda u koloni „Deonica“. Klik na vod ili stanicu otvara njene detalje.

Administrator može da ispravi trasu deonice na samoj mapi: izabere deonicu, klikne „Ispravi trasu“, pa povlači tačke
mišem (krug na sredini dela linije dodaje tačku, dvoklik je uklanja). Može da ispravi više deonica, pa ih sačuva odjednom
kao novu verziju mreže, koja ima samo te izmene i u rad ulazi kao uvezena mreža: šalje se na odobravanje, pa se pušta u
rad. Ako se trasa i dužina deonice mnogo razlikuju, verzija nosi upozorenje.

Dugme „Planirani radovi“ prikazuje radove sa isključenjem za danas, 7 ili 30 dana: mesto radova, stanice koje ostaju bez
napona i one koje su kratko bez napona zbog manipulacija (iz izračunatog programa isključenja), sa datumom i satom početka.
Desno je spisak radova sa vezom ka programu isključenja.

Dugme „Kvarovi kroz vreme“ boji deonice i stanice po broju kvarova u poslednjih 1, 3 ili 5 godina (jedan, dva, tri i više),
sa brojem kvarova pored mesta. Računaju se prekidi koji nisu planirani radovi: kvar ide na deonicu za koju je utvrđeno da je
u kvaru, a kvar u mreži 0,4 kV na stanicu iz koje je prijavljen. Ispad čije mesto nije nađeno nema mesto na mapi i samo se
broji. Desno je spisak mesta gde se kvarovi ponavljaju, a za izabrano mesto spisak njegovih prekida. Kvarovi se čitaju iz
baze tek kad se dugme uključi.

Boja „Pouzdanost“ boji izvode po minutima bez napona njihovih potrošača u poslednja 3 meseca, 1 ili 3 godine, u odnosu
na prosek mreže (SAIDI): bez dugih prekida, ispod proseka, iznad proseka i više od dvostrukog proseka. Desno su
najslabiji izvodi, a za izabrani deo mreže njegov izvod sa prekidima. Prekid pripada izvodu koji je na njemu upisan,
kao u izveštaju za regulatora, a potrošači izvoda se broje po sadašnjem uklopnom stanju.

Podloga sa ulicama je isključena, jer pregledač za svaki deo mape pita server sa podlogom i tako mu otkriva gde je mreža, a
serveri distribucije često nemaju internet. Uključuje se u `appsettings.json`, adresom servera sa podlogom, najbolje
sopstvenog:

```json
"Map": { "Tiles": "https://podloga.primer.rs/{z}/{x}/{y}.png", "Attribution": "© autori podloge" }
```

Podloga se prikazuje samo kad su koordinate u stepenima. „Attribution“ je tekst koji server podloge traži da piše na mapi.

## Napojna mreža 110 i 35 kV

Mreža 110 i 35 kV ima sabirnice, vodove, transformatore sa regulacijom pod opterećenjem, spojna polja i tačke
preuzimanja iz prenosne mreže. Može da ima petlje, pa se računa posebnim proračunom: čvorni naponi, retka
matrica i ponavljanje dok se snage ne slože. Mreža srednjeg napona i dalje se računa brzim proračunom za
radijalne izvode. Dva proračuna se spajaju preko napojnih TS. Potrošnja napojne TS je opterećenje mreže
110 i 35 kV, a napon njene VN sabirnice podiže ili spušta napon cele oblasti ispod nje.

- Na početnoj strani šema može da se prebaci na mrežu 110 i 35 kV. Crta se automatski: svaki napon u svom redu,
  vodovi iznad sabirnica, transformatori ispod višeg napona, a napojne TS vise sa sabirnica koje ih napajaju.
- Strana Napojna mreža prikazuje napone sabirnica, struje i tokove snage, položaj regulacije i koje napojne TS
  imaju napajanje. Aparati se i tu i na šemi uključuju i isključuju uz potvrdu, sa brojem potrošača koji
  ostaju bez napona.
- U radu sa opremom aparati ove mreže su u istom spisku signala kao i ostali. Šta to menja piše u poglavlju o vezi
  sa opremom.
- Napojna TS bez napajanja iz mreže 110 i 35 kV ne napaja ništa. Njena sekcija može da dobije napon preko
  spojnog polja od druge sekcije. Brave ne dozvoljavaju da se time napravi paralelan rad dva transformatora.
- Ispad napojne TS otvara prekid kao i ispad izvoda. Prekid koji zahvata više izvoda nema izvod u izveštaju.
- Alarmi: opterećenje elementa iznad 80% i 100%, napon sabirnice van 10% i 15% od nazivnog i napojna TS
  bez napajanja.
- Položaji aparata se čuvaju i posle ponovnog pokretanja i uvoza nove verzije mreže.

Merenje na izmišljenoj mreži (proračun, komande i uvoz bez čitanja Excela):

| Mreža | Stanica | Sabirnica 110 i 35 kV | Provera uvoza | Ciklus, srednji / najduži | Komanda |
|---|---|---|---|---|---|
| Jedna oblast | 7.556 | 96 | 0,3 s | 7 / 39 ms | 17–23 ms |
| Cela distribucija | 37.117 | 472 | 1,1 s | 25 / 121 ms | 45–58 ms |

## Solarne elektrane

Strana `/elektrane` pokazuje šta svaka elektrana daje, šta bi mogla da da i da li je ograničena.

- **Naredna 4 sata** i **Narednih 24 sata** računaju se za vedro nebo, očekivanu potrošnju i sadašnji položaj aparata.
  Ako se prelazi 108% napona ili 100% opterećenja, sistem predlaže ograničenja.
- **Ograniči** zadaje najveću snagu u procentima odobrene, ili isključenje, uz razlog. U simulaciji to odmah važi. Pri
  radu sa opremom sistem ne šalje komandu elektrani: dogovori ograničenje sa njom, pa ga upiši.
- **Planovi** se proveravaju i za sunčan dan sa malom potrošnjom (70% očekivane). Plan navodi koje elektrane treba
  ograničiti. U simulaciji ih ograničava pre prvog koraka, a po povratku u osnovno stanje ukida ograničenje. Pri radu sa
  opremom stiže alarm šta treba dogovoriti.
- **Rad u stanici sa elektranom** traži da elektrana bude isključena. Bez toga, ili ako merenje pokazuje više od 5 kW,
  dozvola za rad ne može da se izda. Elektrana ne može da se vrati dok zabrane naloga stoje.
- **Provera nove elektrane** računa napon i opterećenje za letnji dan i najveću snagu koja staje u upisane granice.
  Kratki spoj, zaštita i viši harmonici se ne proveravaju, pa to ne zamenjuje elaborat.
- **Evidencija** čuva svako ograničenje sa procenom nepredate energije i izvozi se u Excel.

Posle prekida elektrane se vraćaju 5 minuta po povratku napona. To je pretpostavka, kao i 70% potrošnje.

Merenje snage elektrane ima u spisku signala vrstu „Snaga elektrane“. U probi sa simulatorom opreme dugme „Elektrane
poštuju upisana ograničenja“ na strani SCADA menja snagu simuliranih elektrana.

## Prognoza potrošnje

Strana `/prognoza` pokazuje koliko se očekuje da će svaki izvod trošiti, i koliko je ta prognoza do sada grešila.
Planovi posle kvara i planirani radovi koriste je umesto uobičajenih krivih, ali samo za izvode kod kojih prođe proveru.

- **Merenja.** Sistem za svaki izvod beleži prosečnu potrošnju po satu. Preskače sate u kojima je deo izvoda bio bez
  napona, a pri radu sa opremom i one u kojima se izvod nije merio. Proizvodnja sa solarnih elektrana se dodaje merenju.
- **Uvoz ranijih merenja.** Administrator može iz Excela da uveze potrošnju po satu i temperaturu po danu. Primer
  popunjene datoteke se preuzima na istoj strani. Sate koje je sistem sam izmerio uvoz ne menja.
- **Temperatura.** Dispečer upisuje srednju temperaturu dana, za dane koji dolaze prognozu. Uz dan piše da li je radni,
  subota, nedelja ili praznik. Praznici se računaju po zakonu, sa Vaskrsom i prenetim neradnim danom. Bez temperature se
  računa kao da je kao poslednjih dana.
- **Izvodi.** Vidi se broj dana, greška, greška prognoze „isti dan prošle nedelje“, uticaj temperature i najveća
  potrošnja u naredna 24 sata. „Prikaži“ crta izmereno, prognozu i uobičajenu krivu.

| Pravilo | Vrednost |
|---|---|
| Iz čega se uči | Poslednjih 120 dana. Dan od pre 14 dana vredi upola manje od jučerašnjeg |
| Vrste dana | Radni dan, subota, nedelja i praznik |
| Temperatura | Uticaj ispod 16 °C i iznad 22 °C, kada ima bar 10 dana koji se razlikuju bar 4 °C |
| Kada se koristi | Bar 14 dana merenja, još bar 7 proverenih dana i greška do 25% |
| Dodatak u planu | Koliko je vrh dana prelazio prognozu u 9 od 10 slučajeva, najmanje 5%, najviše 50% |
| Dokle važi | 28 dana posle poslednjeg merenja. Posle toga važe uobičajene krive |

- **Neuronska mreža.** Kada je učenje uključeno (`Models:Learning`), uz jednostavnu prognozu svake noći uči i mala neuronska mreža, iz merenja svih izvoda zajedno. Kod
  svakog izvoda se koristi samo ako je na poslednjim danima bila tačnija, a obe greške se vide jedna pored druge. Ona daje i
  raspon: šta se očekuje u 8 od 10 sati. Raspon se širi prema greškama na danima koje nije videla.

Sve vrednosti iz tabele su naše pretpostavke. Greška je zbir odstupanja po satima podeljen potrošnjom, za poslednjih 28
dana. Svaki od njih je prognoziran samo iz dana pre njega, ali sa stvarnom temperaturom, pa je prognoza za dane koji dolaze
nešto lošija. Ako je sadašnja potrošnja veća od prognoze, plan za naredna 4 sata računa sa većom.

Prognoza se uči jednom dnevno i posle svakog upisa temperature ili uvoza. Komande na to ne čekaju. Merenja po satu i
temperature ostaju u bazi i ne brišu se.

## AI modeli

Sistem ima sopstvene modele. Rade na serveru preduzeća, podaci ne izlaze napolje, a nijedan ne upravlja mrežom: model
predloži, čovek potvrdi ili ispravi. Strana `/modeli` pokazuje svaki model, njegovu tačnost, šta je odgovarao i kako su ga ljudi
ocenili. Administrator svaki model može da isključi ili da pusti da „samo beleži“: tada se odgovori vide samo na toj strani.

| Model | Šta radi | Gde se vidi |
|---|---|---|
| Jezički | Razume pitanja, prijave i beleške ekipa na devet jezika | `/pomocnik`, `/prijave`, nalozi, prekidi |
| Oblik struje kvara | Iz zapisa releja razlikuje kratak spoj, luk, granu na vodu, prekinut provodnik, uključenje transformatora i kratak proboj koji se sam ugasio | `/kvar/zapisi`, `/rizik` |
| Potrošnja brojila | Razlikuje zaobiđeno brojilo od praznog stana, pokvarenog brojila i novih panela | `/brojila/kontrola` |
| Prognoza potrošnje | Prognoza po satu sa rasponom | `/prognoza` |

- **Pomoćnik** (`/pomocnik`). Pitaš svojim rečima, na primer „šta ako ispadne Z1“ ili „koliko će biti opterećenje sutra“. Model
  samo razume pitanje. Brojeve daje program, iste kao na stranama. Na zahtev da se nešto uključi ili isključi pomoćnik pokaže
  šta bi se desilo i uputi na šemu.
- **Prijave.** Iz teksta se čita vrsta, mesto, adresa i da li neko zavisi od medicinskog uređaja. Opasnost (žica na zemlji,
  varničenje, strujni udar) se izdvaja crveno. Uz model uvek radi i spisak reči: opasnost je ono što primeti bilo koji od njih.
- **Beleške ekipa.** Iz završenog naloga se čita uzrok, deo opreme i da li treba ponovo doći. Uzrok se jednim klikom prenosi u
  prekid.
- **Kabl koji popušta.** Kada su na istom izvodu za 90 dana bar dva kratka proboja koja su se sama ugasila, sistem upozorava
  da vredi ispitati kabl. Granica je naša pretpostavka.
- **Obučavajući skup.** Modeli na serveru ne uče dok se to ne uključi (`Models:Learning`). Do tada se skupljaju primeri: odgovori
  koje je čovek potvrdio ili ispravio, vrsta prijave koju je izabrao dispečer, uzrok kvara koji je upisala ekipa, odluke o
  predlozima, ispravljene beleške za predaju smene, izmene plana dana, naloga popunjenih iz rečenice i opisa prekida, i da li je
  dispečer odustao posle upozorenja pre komande. Strana
  `/modeli` pokazuje koliko primera ima, koje vrste još nedostaju i koje odgovore prvo vredi oceniti. Administrator skup preuzima
  kao jedan fajl (`.jsonl`). Primeri iz simulacije su označeni. Isti tekst iz
  rada ulazi jednom, a ne ulazi ako je uz njega upisivano više različitih odgovora. Brojevi telefona i mejl adrese se pri preuzimanju skrivaju, ali
  imena i ulice u tekstu mogu da ostanu. Neocenjeni tekstovi se brišu posle 180 dana; ocenjeni ostaju, bez imena korisnika.
- **Šta uraditi prvo** (`/predlozi`). Sistem čita prijave, beleške ekipa, zapise releja, opremu, magacin, vreme i prognozu, pa
  slaže spisak: odmah, danas, ove nedelje. Uz svaki predlog piše zašto i koliko potrošača zavisi od njega. Dispečer ga prihvati
  (otvara se nalog ili upisuje uzrok), odloži za 12 sati ili odbije uz razlog. Odbijen se ne vraća 30 dana, a ako je razlog
  „nema ljudi ili materijala“, 7 dana. Redosled određuju pravila, ne model.
- **Događaji umesto alarma** (`/alarmi`). Alarmi sa istog izvoda i iz istog vremena spoje se u jedan događaj sa sledećim
  korakom. Nijedan alarm se ne sakriva: ceo spisak je ispod. Spajanje je po pravilima i može da pogreši kad se dve stvari dese
  istovremeno na istom izvodu.
- **Slični kvarovi iz prošlosti.** Uz prekid i na telefonu ekipe piše šta je na tom mestu ranije bio uzrok, koliko je trajalo i
  koji materijal je trebalo. Gleda se 5 godina i do 15 najsličnijih prekida; uzrok i trajanje se pišu tek od tri slučaja.
- **Beleška za predaju smene** (`/smena`). Dugme napiše predlog iz podataka: prekidi u toku, šta je zapelo, šta je popravljeno
  privremeno i šta sledi. Dispečer ga ispravi pre nego što ga pošalje.
- **Neuobičajena potrošnja** (`/prognoza`). Poslednji dan svakog izvoda se poredi sa prognozom. Granica je 20% ili dva i po puta
  veća od uobičajene greške na tom izvodu. Prijavljuje se i merenje koje stoji: ista vrednost šest sati zaredom.
- **Plan dana za ekipe** (`/nalozi/plan`). Sistem deli naloge koji čekaju: hitno prvo, sa što manje vožnje, a dogovoreni termini
  se poštuju. Trajanje posla je iz ranijih naloga iste vrste (od pet slučajeva), inače naša pretpostavka, i to piše na strani. Put
  je vazdušna linija uvećana za 30%. Dispečer pomeri nalog drugoj ekipi ili ga skine za danas, pa prihvati. Dok ne prihvati,
  ekipe ništa ne vide. Nalog koji traži isključenje bez termina ne ulazi u plan.
- **Nalog iz jedne rečenice.** Ekipa na telefonu napiše „zamenjene 2 spojnice i 15 m kabla, trojica, 2 sata“ i pritisne „Popuni iz
  teksta“. Sistem popuni materijal, sate i uzrok, a ekipa proveri i pošalje. Materijal je samo onaj sa spiska magacina. Što može da
  znači dve stvari, sistem pita. Radi po spiskovima reči, na srpskom i engleskom, i traži signal; bez njega se polja pune ručno.
- **Alarmi koji stalno smetaju** (`/alarmi`). Isti alarm bar deset puta za 30 dana: koliko puta, koliko obično traje i šta uraditi.
  Na strani „Šta uraditi prvo“ može odmah da se otvori nalog za proveru. Nijedan alarm se zbog ovoga ne gasi.
- **Provera pre komande.** Kad dispečer izabere aparat, sistem pored računa kaže i ono što su ljudi zapisali: prijavljena žica
  tamo gde se vraća napon, ekipa koja radi, neko na medicinskom uređaju, privremena popravka, ponovljeni ispadi. Komandu ne
  zaustavlja. Ako takvog zapisa nema, to nije dokaz da je mesto bezbedno.
- **Opis prekida rečima.** Dugme na strani prekida napiše šta se desilo, samo iz zapisanih podataka. Čovek ga ispravi i sačuva.
- **Zašto baš ovaj plan.** Uz plan obnove piše preko čega stiže napon i zašto ne preko drugih rezervnih aparata: svaki se
  posebno proračuna (preopterećen, nizak napon, zabrana, ekipa mora do njega). Ko odbije plan, izabere razlog.
- **Provera završenih naloga.** Ako tekst ekipe pominje materijal ili sate kojih nema u podacima, sistem ponudi da ih dopuni.
  Materijal se tada skida iz magacina. Vidi se na strani naloga i u predlozima, za poslednjih 14 dana.
- **Pretraga zapisa** (`/trazi`). „Kad smo poslednji put menjali spojnicu na Z1?“ Traži po nalozima, prekidima, prijavama i napomenama
  smena, bez obzira na oblik reči, i na srpskom i na engleskom. Prijave i napomene smena vide samo dispečeri i administratori.
- **Pregled rečima** (`/uprava`). Poslednjih 7, 30 ili 90 dana prema istom broju dana pre toga. Čovek ga dopuni i sačuva.
- **Pomoćnik** razume i „Šta da uradim prvo?“ i „Kad smo poslednji put…“. Razume i nastavak: posle „Koliko je opterećenje Z1?“ dovoljno
  je „A sutra?“ ili „A na Z2?“.
- **Nalog iz jedne rečenice** (`/nalozi/novi`). „Zameni spojnicu kod Z14 sutra od 9 do 11, uz isključenje, hitno“ popuni ceo nalog.
  Razume srpski i engleski. Što nije jasno, pita. Ako je na istom mestu nalog već otvoren, to se odmah vidi.
- **Šta će trebati.** Po sličnim završenim nalozima (bar tri) piše koliko posao traje, šta poneti i da li toga ima u magacinu. Vidi se kod
  novog naloga, na strani naloga i na telefonu ekipe. Ako je planirano premalo vremena, sistem to kaže.
- **Spajanje radova.** Kad bi dva planirana rada isključila iste potrošače, sistem predloži jedno isključenje. Ako je mesto isto, posao jednog
  naloga postaje korak drugog, a prvi se zatvara. Inače se samo pomeri termin. Odobreno isključenje se nikad ne pomera.
- **Koliko predlozi pogađaju** (`/predlozi`). Broji se šta se pokazalo tačnim i šta je odbijeno, a posle se desio kvar. Vrsta koja često greši
  (bar 8 ocena, manje od 40% tačnih) prikazuje se jedan po jedan. Opasnost za ljude se nikad ne utišava. To je brojanje, ne učenje.
- **Šta je zajedničko kvarovima** (`/oprema/poslovi`). Poredi se proizvođač, tip i petogodište ugradnje opreme koja je otkazala sa ostalom
  opremom iste vrste, uz vreme u radu i dužinu. Broje se komadi koji su otkazali, ne kvarovi. Grupa se prikazuje samo kada je verovatnoća da
  je to slučajno manja od 5% (uračunato koliko je grupa probano) i kada otkazuje bar dvaput češće. To nije dokaz uzroka.
- **Brojila na pogrešnoj stanici** (`/brojila/kontrola`). Kada su brojila javila da nema napona poredi se sa tim kada su stanice stvarno ostale
  bez napona (180 dana). Spisak se ne menja sam: predlaže se nalog za proveru, a ispravka ide u sistem iz koga se spisak uvozi.
- **Procena povratka koja se sama proverava** (`/prekidi/{id}`). Za do 100 ranijih prekida procena se pravi ponovo samo iz onoga što se tada
  znalo i poredi sa stvarnim trajanjem. Kada je znatno promašivala, nova procena se popravlja za toliko. Uz polje za očekivani povratak piše
  koliko su ranije upisana vremena kasnila.
- **Odgovor potrošaču koji zove** (`/prijave`). Posle upisa prijave stoji tekst koji dispečer može da pročita ili kopira, na bilo kom od devet
  jezika. Jezik se predlaže po napomeni. Tekst se nikad ne šalje sam.
- **Vežba po meri** (`/obuka`). Iz poslednjih pet urađenih vežbi vidi se šta kome ide najslabije. Vežba se pravi za to, na mestu na kome ta
  osoba još nije vežbala. Svako može da je napravi sebi, administrator svima.
- **Zašto je pokazatelj gori ili bolji** (`/uprava`). Razlika u SAIDI između dva perioda deli se na broj prekida, broj potrošača po prekidu
  i dužinu prekida, tako da se delovi tačno sabiru. Kaže i koji su je izvodi napravili, da li je sve od jednog prekida i da li je razlika u
  broju prekida tako mala da može da bude slučajna. Ne piše se dok nema zapisa sa početka ranijeg perioda.
- **Šta naručiti** (`/magacin`, `/predlozi`). Iz materijala utrošenog na nalozima računa se koliko još traje i pri kojoj količini treba
  naručiti, sa rezervom za slučajnost (isporuka je pokrivena u 19 od 20 slučajeva). Traži bar 5 naloga i 60 dana. Trajanje isporuke se
  upisuje na strani, a dok se ne upiše računa se 30 dana. Minimum se menja samo kada ga čovek prihvati.
- **Termin koji najmanje smeta** (`/radovi/{id}`). Poredi naredne dve nedelje posle roka za obaveštenje: potrošače bez struje,
  neisporučenu energiju, opterećenje, prognozu za nadzemni vod, škole i zauzetost ekipa. Koliko vikend, nevreme ili škola kvare ocenu je
  naša pretpostavka (`WorkTimes.cs`). Izabrani termin se čuva kao primer.
- **Prijave koje se vraćaju** (`/prijave`). Isti potrošač (merno mesto, telefon ili adresa) javlja isto bar tri različita dana za 90 dana, a
  između je pisalo da je rešeno i poznatog prekida nije bilo. Predlaže se provera celog puta do potrošača.
- **Obećano u belešci** (`/predlozi`). U beleškama ekipa, napomenama za smenu i zatvorenim prijavama traže se rečenice sa rokom
  („vraćamo se u petak“). Predlog se javlja dan ranije, ako na tom mestu nema novijeg naloga. Čita srpski i engleski, po spisku reči.
- **Kratki prekidi koji najavljuju kvar** (`/rizik#kratki`, `/predlozi`). Javlja izvod na kome je za 30 dana bilo mnogo više dana sa
  kratkim prekidima (do 3 minuta) nego obično, i kaže koliko se ranijih takvih nizova zaista završilo dugim prekidom.
- **Da li održavanje pomaže** (`/oprema/poslovi#pomaze`). Kvarovi pre i posle rada porede se sa sličnim mestima koja su imala isto
  toliko kvarova, a na kojima se nije radilo. Traži bar 5 istih radova i tri meseca posle njih.
- **Šta treba znati o mestu** (nalog i `/teren`). Iz starih beležaka izdvaja rečenice o prilazu i opasnostima (ključ, kapija, pas,
  voda u kanalu), po spisku reči na srpskom i engleskom. Dispečer može da označi da nešto više ne važi.
- **Šta neće stići** (`/nalozi#nece-stici`, `/predlozi`). Poredi naloge koji čekaju sa tim koliko ekipe završe u dobroj nedelji. Brzina se
  meri samo u nedeljama posle kojih je ostalo još posla, a dok ih nema bar 4, ne javlja ništa.
- **Dva naloga za isti posao** (nalog i `/predlozi`). Isto mesto, ista vrsta i skoro iste reči. Kada se prihvati, drugi nalog se zatvara,
  a prijave, opis i veza sa prekidom ili opremom prelaze u prvi.
- **Zaboravljeno uklopno stanje** (`/predlozi`). Mreža je više od dana van osnovnog stanja, a nema kvara, plana, radova ni zabrane koji
  bi to objasnili. Iz dnevnika se vidi kada je i ko pomerio aparat. Predlog samo priprema plan povratka, a dispečer ga odobrava.
- **Daljinski aparati na koje se ne može računati** (`/oprema/poslovi#daljinski`, `/predlozi`). Aparat koji ne izvrši komandu češće nego
  ostali dobija predlog naloga za proveru. Aparati bez ijedne komande godinu dana skupljeni su u jedan predlog, prvo rezervne veze.
- **Kada se kvari** (`/prekidi/analiza#kada`). Doba dana, vikend i meseci sa više kvarova nego što bi bilo slučajno. Broje se dani, pa
  jedno nevreme ne menja sliku, a meseci se porede tek kada zapisi pokriju dve godine.
- **Koliko radovi stvarno traju** (`/radovi/{id}`). Kada se raniji radovi nisu uklapali u najavljeno vreme (bar 8), predlaže trajanje u
  koje bi stalo četiri od pet takvih radova. Dispečer ga prihvata jednim klikom ili ostavlja kako jeste.
- **Koji podaci najviše nedostaju** (`/modeli#nedostaje`). Broji prazna polja u nalozima, prekidima i opremi i kaže šta bi sa njima bilo
  bolje. Prvo je ono što često nedostaje, a koristi se na više mesta.
- **Da li da probaš ponovo** (`/prekidi/{id}`). Dok se posle ispada ne zna mesto kvara, kaže koliko puta je na tom izvodu napon ostao
  kada je vraćen bez popravke. Ako je prijavljena opasnost ili izvod ispada treći put za dan, savetuje da se napon ne vraća.
- **Prekidi kojih nema u evidenciji** (`/prekidi#nezabelezeni`, `/predlozi`). Brojila bar tri suseda zajedno jave nestanak duži od 3
  minuta, a prekid niko nije upisao. Gleda 7 dana unazad. Kada se prihvati, upisuju se samo potrošači čija su brojila to javila.
- **Odgovor na prigovor potrošača** (`/prijave#prigovor`). Od svih prekida, radova i najava za jedno merno mesto ili stanicu piše odgovor
  na jeziku potrošača. Dispečeru posebno kaže šta nije sigurno. Čovek ga ispravlja i šalje, a sistem ga samo čuva, bez broja mernog mesta.
- **Usput** (nalog sa ekipom). Nalozi bez ekipe i redovni poslovi na manje od 2 km, koji ne traže isključenje ni dogovoren termin. Jednim
  klikom se dodaju istoj ekipi. Radi samo kada mreža ima položaj na mapi.
- **Zaboravljene zabrane** (`/predlozi`). Ručna zabrana starija od 3 dana, a na tom mestu nema otvorenog naloga. Sistem je nikada ne
  skida: to radi čovek na šemi, kada proveri da na mestu nema ljudi ni uzemljenja.
- **Šta obično sledi posle alarma** (`/alarmi`). Uz alarm koji traje piše koliko puta je ranije, dok je izvod imao napon,
  u narednih šest sati došao dug prekid, i koliko bi ih bilo slučajno. Kada je to jasno češće, stoji i na „Šta uraditi
  prvo“. Ispod pet ranijih slučajeva ne piše ništa. Alarmi se zbog toga ne sakrivaju i ne menjaju.
- **Pritužbe na napon uz merenja** (`/napon/kvalitet`). Stanice sa kojih se za 30 dana žalilo bar tri različita
  potrošača. Uz zabeležene vrednosti napona stoji gde tražiti: u stanici i na srednjem naponu, ili iza nje na 0,4 kV.
  Nalog za pregled se otvara jednim pritiskom.
- **Kada nedostaje ekipa** (`/prekidi/analiza`). Koliko hitnih naloga je zateklo sve ekipe na poslu, koliko se
  tada čekalo i u koje doba nedelje se to ponavlja.
- **Ko zna ovaj posao.** Na nalogu koji čeka ekipu piše ko je već radio na tom mestu i ko je radio najsličnije poslove.
  To je iskustvo iz završenih naloga, a ne ocena ekipe.
- **Isti kapacitet se ne obećava dva puta** (`/prikljucenja`). Provera mreže za novo priključenje računa i zahteve koji su odobreni, a još
  nisu u mreži. Ako je posle provere odobren drugi zahtev iza istog transformatora, sistem traži novu proveru.
- **Umorna ekipa** (`/nalozi`, `/nalozi/plan`). Sistem sabira koliko je ekipa bila na putu i na poslu u poslednja 24 sata.
  Od 10 sati ide na kraj predloga, a od 12 se ne predlaže i traži se smena. Granica od 12 sati je naša pretpostavka,
  u `CrewHours`. Nalog koji je trajao duže od dana se ne broji, jer znači da nije zatvoren na vreme.
- **Kvar u mreži ili kod potrošača** (`/prijave`). Kada jedan potrošač javi da nema struje, a stanica ima napon, sistem gleda
  njegovo brojilo, komšije i kako su se ranije završile takve prijave. Kaže da li da se šalje ekipa. Kada se ne zna, ćuti.
- **Važni potrošači koji ostaju bez struje češće od ostalih** (`/prekidi/analiza#vazni`). Poredi ih sa prosekom stanica u mreži
  za godinu dana i kaže da li prekidi dolaze sa iste deonice.
- **Vreme prekida po brojilima** (`/prekidi/{id}`). Za prekid u niskom naponu koji je upisan rukom, brojila koja su zajedno
  ostala bez napona daju tačniji početak i kraj. Ispravka se upisuje tek na potvrdu i ostaje u dnevniku.
- **Nagli porast potrošnje** (`/brojila/kontrola#porast`). Merno mesto koje je počelo da troši mnogo više, a na stanici nema zahteva
  za priključenje: možda punjač ili toplotna pumpa za koju proračuni ne znaju.
- **Učenje iz ovdašnjih slučajeva.** Radi samo kada je `Models:Learning` uključen. Kada ljudi ocene bar 20 odgovora modela za
  struju ili brojila, administrator može da pokrene učenje. Nova verzija se prima samo ako je tačnija od stare na slučajevima koje nije videla, i može da se vrati početna.

**Koliko su tačni.** Modeli za struju i brojila su učeni samo na izračunatim primerima, ne na stvarnim. Na izračunatim primerima
koje nisu videli tačni su u 99,6% (struja) i 88,6% (brojila) slučajeva. Na stvarnim podacima nisu provereni i tamo očekuj
lošiji rezultat. Zato je razumno početi sa „samo beleži“.

**Jezički model još nije završen.** Treniranje je zaustavljeno, pa u programu sada nema gotovog fajla modela. Pitanja, prijave i
beleške čita spisak reči na devet jezika, a dispečer ih potvrđuje ili ispravlja.

### Podešavanje jezičkog modela

Fajl jezičkog modela (oko 1,8 GB) nije u ovom repozitorijumu. Bez njega sve radi, ali pitanja i prijave čita samo spisak reči.
Model pokreće `llama-server` iz projekta llama.cpp, na istom računaru ili u mreži preduzeća. Adresa van mreže se odbija.

| Podešavanje | Značenje |
|---|---|
| `Models:Language:Address` | Adresa servera, podrazumevano `http://127.0.0.1:5341` |
| `Models:Language:Program` | Putanja do `llama-server`. Kada su dati program i fajl, aplikacija ga sama pokreće i gasi |
| `Models:Language:File` | Putanja do fajla modela (`.gguf`) |
| `Models:Language:Device` | Grafička karta, kako je zove `llama-server`, na primer `Vulkan1`. Prazno znači procesor |
| `Models:Watch` | `Off` isključuje čitanje u pozadini |
| `Models:Learning` | `On` dozvoljava učenje na serveru, i noćno učenje mreže za prognozu. Podrazumevano je isključeno |

Jezički model je naš dodatak na Qwen3-1.7B (licenca Apache 2.0); tekst licence ide uz svaku kopiju fajla.

## Opterećenje i gubici

Strana `/opterecenje` pokazuje šta će u narednim satima preći granicu ako se ništa ne prebaci, i gde bi drugačije uklopno
stanje smanjilo gubitke.

**Rasterećenje bez kvara.** Na svakih 15 minuta, i posle svakog prebacivanja, sistem računa očekivanu potrošnju za naredna
4 sata. Ako bi vod ili transformator prešao 100%, ili bi napon pao ispod 92%, javlja upozorenje sa vremenom i predlaže
prebacivanje dela potrošnje na drugi izvod.

- Predlog čeka dispečera i kada je FLISR automatski. Prebacivanje kratko prekida potrošače koji sada imaju napon.
- Traži se najmanje prebacivanja, najviše tri, pa najmanje potrošača sa prekidom. Prvo samo daljinski, a ako to ne može, sa
  ekipom koja zauzme mesto pre prekida. Proveravaju se i izvod koji preuzima, zaštita i sunčan dan.
- Kada rešenja nema, uz upozorenje piše razlog, a sistem pokušava ponovo na svakih sat vremena. Odbijen predlog se ne
  ponavlja 4 sata, osim ako ga dispečer zatraži. Ako prekoračenje više ne preti, predlog se povlači.
- Povratak se predlaže kada opterećenje posle njega u naredna 24 sata ne bi prešlo 90%. Ranije može na zahtev.
- „Pogledaj naredna 24 sata“ pokazuje šta se dalje očekuje, ali bez predloga.

**Manji gubici.** Proračun traži druga mesta za normalno otvorene aparate, za potrošnju u narednih 7 dana. Ništa ne prebacuje.

| Pravilo | Vrednost |
|---|---|
| Najmanja ušteda po izmeni | 50 kWh nedeljno, može da se promeni |
| Opterećenje i napon posle izmene | Do 80% i bar 95%, ili bar ne gori nego sada |
| Posle kvara na početku oba izvoda | Ne ostaje više potrošača bez napona nego sada, u šest delova dana sa najvećom potrošnjom |
| Zaštita i sunčan dan | Ne smeju da budu gori |
| Daljinski aparat | Ne zamenjuje se ručnim, osim ako se to dozvoli. Tada se vidi koliko potrošača posle kvara čeka ekipu |

Administrator preuzima mrežu sa prvih nekoliko izmena kao Excel i uvozi je kao novu verziju, koju odobrava druga osoba. Kada
je nova verzija u radu, dispečer zatraži povratak u osnovno stanje i tako prebacuje i te aparate.

Sve granice u ovom poglavlju su naše pretpostavke.

## Zaštita i struje kvara

Posle prebacivanja izvod može da bude duži nego što je zaštita predviđena da pokrije. Kvar na njegovom kraju tada daje
toliko malu struju da ga zaštita ne vidi. Strana `/zastita` to računa, a planovi to proveravaju kada su podešenja upisana.

- **Pregled prekidača** pokazuje podešenje, najveće opterećenje u naredna 24 sata, najmanju i najveću struju kvara,
  osetljivost i nalaz, za sadašnje i za osnovno stanje mreže.
- **Detalji** navode struje kvara po mestima, vreme isključenja i opseg u kome I> može da bude. Drugo podešenje može da se
  proba. Proba ništa ne menja: podešenje se menja na uređaju, a ovde uvozom nove verzije mreže.
- **Rezervni pravci** pokazuju da li zaštita odgovara kada bi ceo izvod preuzeo njegov sused.
- **Planovi** posle kvara i planirani radovi ne prave deo mreže u kome zaštita ne bi videla kvar ili bi isključila zbog
  opterećenja. Ako zbog toga neko ostaje bez napona, plan to kaže. Povratak u osnovno stanje se nikad ne odbija zbog zaštite.
- **Ručno uključenje** dispečer sme da izvede, ali prethodno vidi upozorenje, a u dnevniku ostaje da je uključio uz njega.
  Dok takvo stanje traje, stoji alarm.
- Ono što ne valja već u osnovnom stanju vidi se na strani, ali ne sprečava planove koji to ne pogoršavaju.

| Provera | Granica | Posledica |
|---|---|---|
| Najmanja struja kvara prema I> | najmanje 1,5, a u planu najmanje 1,2 | Ispod 1,5 upozorenje, ispod 1,2 plan se ne pravi |
| I> prema opterećenju | najmanje 1,2 | Plan se ne pravi |
| Vreme između dva prekidača u nizu | najmanje 0,3 s | Nalaz na strani |
| Najveća struja kvara prema moći prekidanja | ne veća | Nalaz na strani |
| Zagrevanje voda dok kvar traje | kratkotrajna struja za 1 s | Nalaz na strani |

Struje se računaju po postupku iz standarda IEC 60909: najveća tropolna sa hladnim vodom i naponskim činiocem 1,10, a
najmanja dvopolna sa činiocem 1,00 i vodom zagrejanim na 90 °C. Granice iz tabele, temperatura voda i 0,1 s za rad prekidača su naše
pretpostavke, a merodavna su pravila distribucije. Ako snaga kratkog spoja iznad transformatora nije upisana, računa se
kao neograničena i strana to kaže. Bez upisanih podešenja planovi rade kao i ranije.

Na izmišljenoj mreži od 7.604 stanice pregled prekidača traje oko 0,03 s, a provera 1.424 rezervna pravca oko 2 s.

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

Mreža 110 i 35 kV koristi iste vrste signala: položaj, komandu, zaštitu, napon sabirnice, struju i snagu elementa.

- Napojna TS ostaje bez napajanja tek kada to pokažu i položaji i napon. Ako položaji kažu da ga nema, a na njenoj
  sabirnici je izmeren napon, računa se kao napojena. Posle 10 s stiže alarm da se položaji provere. Važi i obrnuto.
- Istovremeno čeka potvrdu najviše jedna komanda u mreži 110 i 35 kV. Komanda koja nekoj napojnoj TS daje ili oduzima
  napajanje čeka sama, pa dotle ni u srednjem naponu ništa ne može da se pokrene.
- Ispad prekidača otvara prekid, ako je neko ostao bez napona, i alarm. Pre ponovnog uključenja sistem upozorava da
  ga je isključila zaštita. Mesto kvara i plan obnove u ovoj mreži ne traži, to radi dispečer.
- Aparat bez komande ili još nepušten u rad zadaje se posadi, a položaj bez signala upisuje dispečer. Stari spiskovi,
  bez ove mreže, rade kao i do sada, uz upozorenje.
- Ako ista oznaka postoji i u srednjem naponu i u mreži 110 i 35 kV, signal se odnosi na srednji napon.

## Probni rad

Pre prvog upravljanja sistem radi pored postojećeg sistema distribucije i samo prati opremu. Server se za to
pokreće sa podešavanjem koje nijedna strana ne može da promeni:

```
--Scada:ReadOnly true
```

Tada server ne šalje komande ni u jednom režimu. Upravljanje ne može da se uključi, a veza sa opremom samo
čita položaje i merenja i traži opšte očitavanje. Na vrhu strane piše „probni rad, samo nadzor“.

Probni rad počinje administrator na strani Probni rad, sa dogovorenim brojem dana bez neslaganja. Za to sistem
mora da radi sa opremom.

- **Poređenje položaja.** Dispečer učitava izvoz stanja iz postojećeg sistema, u Excelu ili CSV-u, sa kolonama
  Oznaka, Stanje i opciono Vreme. Primer formata se preuzima na istoj strani. Ručni aparati preuzimaju položaj
  iz postojećeg sistema, jer ga tamo ljudi vode. Aparat sa signalom koji se ne slaže postaje neslaganje, osim
  ako je oprema javila promenu posle vremena izvoza. Izvoz stariji od 24 sata se odbija.
- **Merenja protiv položaja.** Na svakih 30 s sistem proverava struju na deonici bez napona (od 5 A), snagu
  izvoda čiji je početak bez napona (od 50 kW) i napon sabirnica koji ne odgovara položajima. Neslaganje se
  beleži tek kada se vidi dva puta zaredom.
- **Objašnjenje.** Svako neslaganje objašnjava dispečer, uz uzrok i napomenu. Greška ovog sistema, modela mreže
  ili spiska signala, kao i neobjašnjeno neslaganje, počinje brojanje dana iznova. Greška postojećeg sistema,
  opreme na terenu i promena posle izvoza ne prekidaju brojanje.
- **Brojanje dana.** Računa se svaki ceo dan sa bar jednim poređenjem. Dan bez poređenja se ne računa, ali ne
  vraća brojanje na nulu. Uslov je ispunjen kada ima dovoljno dana i nema neobjašnjenih neslaganja.
- **Izveštaj za prijem** je Excel sa pregledom, svim neslaganjima, poređenjima i danima bez poređenja.

## Puštanje u rad

Prava oprema se preuzima postepeno, na strani Puštanje u rad:

1. **Upravljanje** može da se uključi tek posle probnog rada koji je završen sa ispunjenim uslovom.
2. **Svaki aparat sa komandom** se ispituje u oba smera, dok ekipa na mestu gleda da li se pomera. Pre slanja
   strana kaže koliko potrošača ostaje bez napona. Aparat je pušten u rad kada je oprema javila novi položaj i
   ekipa potvrdila pomeranje, za isključivanje i za uključivanje. Do tada ga rukuju ekipe, i u planovima FLISR.
3. **Prijem oblasti** upisuje administrator, kada su svi aparati sa komandom pušteni u rad. Tek posle prijema
   FLISR može da radi automatski.

Ispitivanje važi dok se ne promeni ožičenje aparata u spisku signala: uređaj, adresa komande ili položaja,
obrnut signal. Posle promene aparat se ispituje ponovo. Administrator može aparat da vrati u ispitivanje, na
primer posle zamene pogona, i da poništi prijem. Zapisnik sa svim ispitivanjima preuzima se u Excelu. Centar
za svaku oblast prikazuje dokle je stigla.

Pravila važe za rad sa pravom opremom. Podešavanje `Scada:Rollout` ih menja: `Always` ih uvodi i u probu sa
simulatorom, za obuku, a `Off` ih isključuje, na primer kada je postojeća SCADA već ispitala svaki signal.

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

- Kada dispečer upiše broj mernog mesta sa računa, sistem sam nalazi stanicu i izvod 0,4 kV. Bez tog broja
  stanica se bira ručno.
- Prijava iz stanice bez napona sama se vezuje za prekid, a dispečer odmah vidi šta da kaže potrošaču. Prijava
  sa izvoda 0,4 kV koji je u prekidu vezuje se za taj prekid, a prijava sa drugog izvoda iste stanice ne.
- Tri prijave iz stanice koja ima napon ukazuju na kvar u niskom naponu. Sistem navodi koliko ih je sa kog izvoda
  i predlaže izvod i broj potrošača. Taj prekid se upisuje i završava ručno, za jedan izvod ili celu stanicu.
- Prijave iz više stanica istog izvoda ukazuju na poslednji aparat koji im je zajednički.
- SAIDI, SAIFI, CAIDI i MAIFI računaju se za izabrani period, po vrsti, uzroku i izvodu. Izveštaj je u Excelu.
- Prekid do 3 minuta je kratak i ulazi samo u MAIFI. Prekid pripada periodu u kome je počeo.
- Potrošač koji je istovremeno bez napona zbog kvara u niskom naponu i zbog cele stanice broji se jednom, uz
  prekid koji je počeo prvi. Tako računaju strana, Excel i centar.
- Podatke o potrošačima vide samo dispečer i administrator.
- Prijava dobija mesto na mapi iz spiska mernih mesta (kolone Mapa X i Mapa Y, ili `mapaX`/`mapaY` iz obračuna).
  Bez toga dispečer bira „Označi na mapi“ u spisku prijava, povlači oznaku do kuće i čuva. Na mapi isprekidana
  linija vodi do stanice koja napaja potrošača, a boja oznake kaže da li je stanica bez napona ili u planiranim radovima.
- Strana prekida ima „Pusti na mapi“: mapa pokazuje koje su stanice bile bez napona u svakom trenutku, a pored nje
  piše šta su u tom trenutku zabeležili dnevnik mreže i nalozi tog prekida. Mreža je nacrtana kakva je sada.
- Kada bar dve kuće iz istog mogućeg kvara imaju mesto na mapi, mapa ih zaokružuje. Kod stanice koja ima napon to je
  mreža 0,4 kV: panel navodi verovatan izvod i koliko je daleko najdalja kuća, jer je kvar između stanice i nje.
- „Izveštaj“ na strani prekida daje izveštaj za regulatora i upravu: podaci, posledice (SAIDI, SAIFI, neisporučena
  energija), tok, stanice, događaji i nalozi, bez ličnih podataka potrošača. Strana se štampa ili čuva kao PDF iz
  pregledača, a „Preuzmi Word“ daje isti sadržaj kao .docx.
- „Izveštaj za regulatora“ na strani Prekidi (`/prekidi/pouzdanost?od=…&do=…`) daje zbirni izveštaj o pouzdanosti
  za izabrani period: SAIDI, SAIFI, CAIDI, MAIFI i neisporučenu energiju uz poređenje sa prethodnim periodom iste
  dužine, pa po vrsti, uzroku, deset izvoda sa najvećim SAIDI i deset najvećih prekida. Štampa se kao PDF iz
  pregledača ili preuzima kao Word (`/prekidi/pouzdanost.docx`). Period može biti do deset godina.
- **Procena sistema.** Za prekid u toku sistem procenjuje povratak napajanja iz ranijih prekida (poslednje dve
  godine): iste vrste i uzroka ako ih ima bar pet, inače iste vrste, inače svih neplaniranih. Uzima samo prekide
  koji su trajali bar koliko i ovaj do sada, pa se procena pomera kako vreme prolazi. Kad ekipa radi, računa od
  početka popravke. Daje „oko HH:mm“ i raspon u kome je završena polovina sličnih prekida. Dispečer je može
  preuzeti jednim klikom. Bez dovoljno ranijih prekida sistem ne procenjuje. Procena se vidi na prekidu, u spisku
  prekida i na mapi, a kontakt centar je dobija kad dispečer nije upisao svoju.
- **Gde je otišlo vreme.** Strana prekida deli trajanje na korake: do otvaranja naloga, dodela ekipe, polazak, put
  do mesta, dozvola za rad, popravka i vraćanje napajanja. Korak čiji trenutak nije zabeležen pripada sledećem.
  „Gde odlazi vreme“ (`/prekidi/analiza?od=…&do=…`) daje isto za period: medijanu i udeo svakog koraka, po
  mesecima, izvodima i ekipama, i najduže prekide.

Strana **Pregled za upravu** (`/uprava`) na jednoj strani daje SAIDI i SAIFI od početka godine prema istom periodu
prošle godine, SAIDI po mesecima za poslednjih 12 meseci prema istim mesecima godinu ranije, prekide u toku,
otvorene naloge (koliko kasni i koliko je bez ekipe), planirane radove narednih 7 dana, opremu visokog rizika,
gde odlazi vreme prekida u poslednjih 90 dana i prvih pet mesta iz plana ulaganja. Štampa se kao PDF iz pregledača.

Strana **Nevreme** (`/nevreme`) je za dan sa mnogo kvarova odjednom. Prekidi u toku su poređani po tome koliko je
važno da se prvo reše: broj potrošača bez napona, koliko dugo traje i važni potrošači bez napona (zdravstvo pre
vodovoda i grejanja, pa nege, škola i industrije). Uz svaki prekid je nalog, ili dugme da se otvori. Sistem predlaže
raspored slobodnih ekipa po redu važnosti, svaku na najbliži nalog koji čeka, i ne daje jednoj ekipi dva naloga.
Dispečer dodeljuje jednu po jednu ili sve predložene odjednom. Spisak prekida upućuje na ovu stranu kad su u toku
tri ili više kvarova.

Prekidi, prijave i nalozi se vode odvojeno za simulaciju, probu i rad sa opremom. Ekipe su zajedničke.

## Veze sa drugim sistemima

Na strani Veze administrator upisuje spoljne sisteme. Svaki dobija svoj ključ, koji se prikazuje samo jednom i
važi samo za njegovu vrstu podataka. Sistem šalje JSON na `/api/v1`, sa ključem u zaglavlju `X-Kljuc`.

- **Obračun** šalje spisak mernih mesta sa stanicom iz koje se napajaju, bez ličnih podataka (`PUT /api/v1/merna-mesta`).
  Izvod 0,4 kV (`izvod`) nije obavezan. Izvod kog nema u mreži se čuva i navodi u odgovoru.
  Spisak može da se uveze i iz Excela. Strana pokazuje stanice u kojima se broj mernih mesta razlikuje od broja
  potrošača u modelu mreže.
- **Pametna brojila** šalju nestanak i povratak napona (`POST /api/v1/brojila/dogadjaji`). Tri brojila bez napona u
  stanici koja ima napon ukazuju na kvar u niskom naponu, kao i tri prijave, sa brojem po izvodu 0,4 kV. Brojila iz više stanica istog izvoda
  ukazuju na aparat čiji stvarni položaj treba proveriti. Brojila koja ostanu bez napona posle kraja prekida
  prikazuju se na prekidu, jer su to kvarovi skriveni iza njega.
- **Kontakt centar** upisuje prijave po broju mernog mesta i dobija odgovor za potrošača (`POST /api/v1/prijave`).
  Pita da li merno mesto ima napon (`GET /api/v1/napajanje`), koji su prekidi u toku (`GET /api/v1/prekidi`) i koji
  planirani radovi će ostaviti potrošače bez napona (`GET /api/v1/najave`). Isključenje koje čeka odobrenje se ne
  najavljuje. Kod odobrenog `stanice` su bez napona do kraja radova, a `kratkiPrekidi` samo dok traje prebacivanje.
  Uz `procena` dispečera prekid nosi i `procenaSistema` (`oko`, `od`, `do`, `prekidaUOsnovi`), ili `null` kad sistem
  nema dovoljno ranijih prekida.
- **Područja stanica i važni potrošači** se uvoze iz Excela na istoj strani: za svaku stanicu naselje i ulice, i
  ustanove koje treba posebno obavestiti (zdravstvo, vodovod, grejanje, škole, socijalna zaštita, privreda), sa
  kontaktom dežurne službe. Privatna lica i lični podaci se ne upisuju. Od toga se pravi najava isključenja.
  Kod prekida strana prekida navodi važne potrošače čija je stanica bez napona, sa kontaktom. Dispečer ih zove i
  upisuje „obavešten o prekidu“, a kad napon dođe „obavešten o povratku“, uz napomenu. Sistem ništa ne šalje sam.

Strana Veze za svaki sistem pokazuje kada se poslednji put javio i poslednju grešku. Ako se sistem ne javi duže
od dogovorenog, to se vidi na Vezama, a za brojila i na Prijavama. Ovaj sistem tada radi dalje sa poslednjim
podacima. Svaki odgovor kaže u kom režimu sistem radi, da podaci iz simulacije ne bi stigli do potrošača.

## Radni nalozi

Nalog ima mesto, hitnost, plan, ekipu, korake, materijal, radne sate i istoriju. Može da se otvori iz prekida,
iz prijave ili sa šeme, i da se odštampa. Za rad u beznaponskom stanju važi:

- Sistem sam određuje aparate koji odvajaju mesto rada i pokazuje ko bi ostao bez napona.
- Zabrane se postavljaju tek kada su svi ti aparati isključeni. Može da ih ukine samo isti nalog.
- Dozvola za rad se izdaje samo ako je mesto odvojeno, bez napona i pod zabranom tog naloga.

**Predlog ekipe.** Strana naloga predlaže ekipu koja može prva da bude na mestu i dodeljuje je jednim klikom.
Slobodna ekipa kreće odmah, sa mesta poslednjeg naloga iz poslednjih 12 sati. Ekipa koja radi kreće sa svog mesta
kad joj se završi planirano vreme. Za ekipu bez poznatog mesta ili bez planiranog kraja sistem ne računa dolazak.
Put se računa po vazdušnoj liniji uvećanoj za 30%, brzinom iz ranijih polazaka i dolazaka ekipa (medijana poslednjih
90 dana, najmanje pet), inače 30 km/h. Mesto ekipe se zna samo iz njenih naloga.

**Upozorenja kad nešto zapne.** Sistem podiže alarm (strana Alarmi i dnevnik) kad:

- prekid traje 15 minuta duže od procene dispečera, ili procene sistema kad dispečer nije upisao svoju;
- nalog za prekid ili nalog visoke hitnosti stoji bez ekipe 15 minuta (hitan nalog je kritičan alarm);
- ekipa čeka dozvolu za rad 10 minuta;
- planirani rad je 15 minuta posle najavljenog kraja, a još traje;
- važni potrošači bez napona kod neplaniranog prekida nisu obavešteni ni posle 15 minuta.

Alarm prestaje kad prestane uzrok. Granice se menjaju u `appsettings.json`, u minutima: `Escalation:OverEstimateMinutes`,
`WithoutCrewMinutes`, `PermissionWaitMinutes`, `PlannedOverrunMinutes` i `KeyCustomersMinutes`. Nula isključuje proveru.
- Dok ekipa radi, zabrane ne mogu da se ukinu. Ako neko aparat uključi na licu mesta, javlja se kritičan alarm.
- Nalog se završava kada su svi koraci potvrđeni. Zabrane i tada ostaju dok ih dispečer ne ukine.
- Nalog nikada ne pokreće aparate i ne zaključuje kvar u mreži.
- Dok zabrane važe, povratak u osnovno stanje ne isključuje rezervni pravac od koga zavise potrošači.
- Odštampan nalog nosi vreme štampe i stanja mreže. Nalog iz simulacije ili probe na papiru je tako i označen.

Isključenje u vreme planiranog naloga, na njegovom aparatu, upisuje se kao planirani prekid.

### Planirani radovi

Strana `/radovi` pokazuje naloge za rad u beznaponskom stanju po nedeljama. Za svaki nalog sa upisanim početkom i
krajem može da se napravi program isključenja:

1. „Izračunaj program“ daje korake, potrošače bez napona do kraja radova, one sa kratkim prekidom i povratak.
   „Uporedi termine“ računa svaki početak od 5 do 22 časa za izabrani dan.
2. „Pošalji na odobravanje“. Odobrava drugi korisnik, a program se tada računa ponovo. Ako se promenio, vraća se na
   doradu. Dok je poslat ili odobren, mesto i vreme u nalogu ne mogu da se menjaju.
3. „Najava“ (`/radovi/{id}/najava`) daje tekst za sajt i medije sa danom, vremenom, naseljima i ulicama stanica bez
   napona i stanica sa kratkim prekidom, spisak važnih potrošača sa kontaktom i stanice. Stanica bez upisanog područja
   navodi se po nazivu. Najava se kopira, štampa kao PDF ili preuzima kao Word. Dok program nije odobren, piše da
   može da se promeni. „Potrošači su obavešteni“ upisuje ko je i kada obavestio. Rok za upozorenje menja
   administrator (na početku 48 h).
4. „Pripremi isključenje“ na dan radova računa korake iz sadašnjeg stanja. Počinju tek kada ih odobriš na šemi, a
   zabrane se postavljaju same posle poslednjeg koraka. Razlog se upisuje ako isključenje počinje više od 15 minuta
   ranije, ako potrošači nisu obavešteni ili ako bi bez napona ostao neko ko nije najavljen.
5. Posle radova se na nalogu ukidaju zabrane, pa sistem predlaže povratak u osnovno stanje.

Radovi mogu da se produže. Sistem proverava da li mreža izdržava do novog kraja i traži potvrdu ako ne izdržava.

### Ekipa na terenu

Administrator na strani Korisnici otvara nalog sa ulogom Ekipa i bira kojoj ekipi pripada. Taj korisnik se
prijavljuje na istoj adresi i dobija stranu `/teren`, napravljenu za telefon.

1. „Krenuli smo“, pa „Na mestu smo, tražimo dozvolu za rad“. Dispečer zahtev vidi u meniju, u spisku i na nalogu.
2. Dispečer proverava mesto rada i izdaje dozvolu. Ekipa sama počinje samo nalog koji ne traži beznaponsko stanje.
3. Ekipa potvrđuje korake, upisuje materijal i beleške i šalje slike (najviše 20 po nalogu, do 5 MB).
4. „Završi radove“ traži šta je urađeno i broj sati. Uzrok kvara prelazi u prekid ako ga dispečer nije upisao.

Vrh strane pokazuje da li je mesto rada bezbedno i osvežava se na 10 s. Bez veze piše da se stanje ne zna. Uneti
tekst ostaje u telefonu dok server ne potvrdi upis, a ponovljena radnja se odbija. Slike se pre slanja smanjuju i
gube podatak o mestu snimanja. Vide ih ekipa, dispečer i administrator.

Nalog sa planiranim radovima pokazuje ekipi i program isključenja: vreme, korake pre i posle radova (ručno ekipa,
daljinski dispečer), zabrane i stanice bez napona. Na mapi su aparati obeleženi brojem koraka. Dok program nije
odobren, strana upozorava da može da se promeni.

U radu sa opremom ručne manipulacije čekaju ekipu. Ekipa ih vidi na nalogu („Manipulacije za ekipu“, sa brojem
koraka) i javlja „Urađeno, javi dispečeru“. To ništa ne pomera: dispečer vidi javljanje u dnevniku i kod manipulacije,
proverava i tek onda potvrđuje. Strana na telefonu se sama osveži kada dispečer potvrdi ili zada sledeći korak.

Kada su potrošači koji su prijavili kvar vezani za nalog i imaju mesto na mapi, mapa na telefonu pokazuje njihove kuće
sa istim brojevima kao u spisku „Potrošači koji su prijavili“, a dve ili više kuća zaokružuje. Dugme „Do najdalje
kuće“ otvara navigaciju u telefonu do kuće koja je najdalje od stanice, jer je kvar verovatno između stanice i nje.

#### Bez signala

Telefon čuva strane naloga koje je ekipa otvorila. Kad nema signala, nalog se otvara iz telefona, sa poslednjim
poznatim stanjem i upozorenjem od kada nema veze. Radnje, beleške, materijal i slike urađene bez signala ostaju na
telefonu, u spisku „Čeka slanje“. Kad se veza vrati, šalju se same, redom kojim su urađene. Svaka sledeća ide na
stanje naloga koje je napravila prethodna. Ako je dispečer u međuvremenu promenio nalog, radnja se ne upisuje preko
toga: ostaje u spisku kao neprihvaćena, a ni sledeće za isti nalog se ne šalju dok ekipa ne proveri nalog.

Javljanje manipulacije i traženje dozvole za rad ne čekaju u telefonu, jer dispečer mora da zna odmah. Bez signala
strana kaže da se dispečer pozove telefonom. Odjava briše sa telefona sačuvane strane i radnje koje čekaju, uz
pitanje ako nešto još nije poslato.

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

Na strani periodičnih poslova je i spisak „Ponovljeni kvarovi“: deonice i stanice na kojima je oprema otkazala bar
dva puta u poslednjih 5 godina. Kvarovi zbog vremena, rastinja, životinja, trećih lica, greške u radu, više sile i
planirani prekidi se ne broje, a kvar u niskom naponu pripada svojoj stanici. Predlog je pregled i merenje, a od tri
kvara, ili kada je oprema na tom mestu u kritičnom stanju, zamena ili rekonstrukcija. „Otvori nalog“ otvara nalog sa
spiskom kvarova i opremom najvećeg rizika. Za mesto koje već ima otvoren nalog drugi se ne otvara. Panel kvarova na
mapi vodi na ovaj spisak.

„Plan ulaganja“ (`/oprema/ulaganja`) rangira deonice i stanice sa sopstvenim kvarovima ili opremom u lošem stanju: po
riziku, pa po predlogu (praćenje, pregled i plan zamene, zamena ili rekonstrukcija), pa po minutima koje bi zamena
uštedela. Za svako mesto piše koliko su ga kvarovi koštali u godišnjem SAIDI mreže, a na vrhu koliki deo svih minuta
bez napona je izazvalo prvih 20 mesta. Cene sistem ne zna. Ceo spisak se preuzima u Excelu, a prvih 20 i pravilo u Wordu.

Oprema se vodi odvojeno za simulaciju, probu i rad sa opremom, a prenosi se preko Excela. Periodični poslovi i
očekivani vek su zajednički.

## Podaci

Bez podešavanja baza je SQLite, `src/SmartGrid.Web/storage/dms.db`. Putanja se menja podešavanjem
`Database:Path` (ili promenljivom `Database__Path`). Sa `Database:Connection` baza je PostgreSQL, na primer
`Host=db.firma.rs;Database=dms_ns;Username=dms_ns;Password=…`. Bazu pravi administrator baze, a tabele
aplikacija pri pokretanju. Server koji baza ne pusti posle 5 s javlja grešku, a upit čeka najviše 15 s, ako
veza ne kaže drukčije. Svaka oblast i centar imaju svoju bazu.

Migracije se primenjuju pri pokretanju. Za svaku bazu postoje posebne, pa se nova pravi dva puta:

```
dotnet tool restore
cd src/SmartGrid.Web
dotnet ef migrations add Naziv --context DmsDb -o Data/Migrations
dotnet ef migrations add Naziv --context PostgresDb -o Data/MigrationsPostgres -- --Database:Connection Host=design
```

Podaci iz postojeće baze SQLite ne prenose se sami u PostgreSQL.

Stanje mreže, dnevnik i trendovi čuvaju se u jednoj transakciji, za manje od sekunde posle svake komande.
Posle restarta sistem nastavlja od poslednjeg sačuvanog trenutka. Ako čuvanje ne uspe, svi ekrani to
prikazuju, a zapisi čekaju u memoriji. Uvezene mreže su u istoj bazi.

## Struktura

Predlog arhitekture za distribuciju sa 37.237 stanica je u [docs/arhitektura.md](docs/arhitektura.md), sa Word verzijom u istom folderu.

| Projekat | Sadržaj |
|---|---|
| `src/SmartGrid.Core` | Model mreže i svi proračuni, bez zavisnosti od weba |
| `src/SmartGrid.Scada` | Protokol IEC 60870-5-104, spisak signala, veza sa jezgrom, simulator opreme |
| `src/SmartGrid.Import` | Čitanje i pisanje Excela i CIM-a, provera podataka o mreži i spiska signala, obrasci i provera podataka za probu (`DataCheck.cs`, `DataForms.cs`) |
| `src/SmartGrid.Web` | Blazor Server ekrani, baza, korisnici i uloge |
| `tools/SmartGrid.ModelTrainer` | Uči male mreže za struju kvara i brojila na izračunatim primerima i upisuje ih u jezgro |
| `tests/SmartGrid.Tests` | Testovi proračuna, brava, celog ciklusa kvara na svakoj deonici, uloga i restarta |

Najvažniji fajlovi u jezgru:

- `SampleGrid.cs`: izmišljena mreža, 2 TS 35/10 kV, 4 izvoda, 28 stanica, 5 normalno otvorenih mesta
- `Topology.cs`: ko se odakle napaja
- `PowerFlow.cs`: backward/forward sweep za radijalnu mrežu i automatska regulacija transformatora
- `SupplyLayout.cs`, `SupplyView.cs`: jednopolna šema mreže 110 i 35 kV i njeno stanje, izmereno ili izračunato
- `SupplyNetwork.cs`, `SupplyFlow.cs`: mreža 110 i 35 kV i njen proračun sa petljama (retka LU razgradnja)
- `Interlock.cs`: pravila koja važe za svaku manipulaciju, i operatersku i automatsku
- `SwitchingPlan.cs`: lociranje kvara, izolacija, obnova napajanja, povratak u osnovno stanje
- `NetworkChange.cs`: šta se prenosi u novu mrežu i šta sprečava zamenu
- `NetworkComparison.cs`: razlike između dve verzije mreže, po elementima i u zbiru
- `DiagramLayout.cs`: raspored šeme za proizvoljnu mrežu
- `GridEngine.cs`: simulacija procesa, alarmi, dnevnik
- `GridEngine.Plans.cs`: više planova istovremeno, računanje u pozadini, izvršavanje
- `Outages.cs`, `GridEngine.Outages.cs`: prekidi, pokazatelji, analiza prijava, mesto rada i zabrane naloga
- `Assets.cs`: stanje, rizik i rokovi opreme, predlog opreme iz modela mreže
- `GridEngine.Live.cs`: rad sa opremom, od prijema signala do potvrde komande
- `Plants.cs`, `GridEngine.Plants.cs`: solarne elektrane, ograničenja, provera planova za sunčan dan i nove elektrane
- `LoadForecast.cs`, `GridEngine.Load.cs`: kalendar, učenje i provera prognoze, beleženje potrošnje po satu, potrošnja za planove
- `Learning`: neuronska mreža bez spoljnih biblioteka, modeli za struju kvara, brojila i prognozu, uputstva i oblik odgovora za jezički model, spisak reči koji radi i bez njega
- `LoadWatch.cs`, `GridEngine.Relief.cs`: očekivano preopterećenje, predlozi rasterećenja i povratka
- `LossStudy.cs`: uklopno stanje sa manjim gubicima
- `Protection.cs`, `GridEngine.Protection.cs`: struje kvara, provera zaštite, upozorenja, alarmi i rezervni pravci
- `WorkPlanner.cs`, `GridEngine.Works.cs`: program planiranog isključenja, njegovo izvršenje, produženje i povratak
- `GridEngine.Training.cs`, `Training.cs`: vežba, od događaja do zapisa, i poređenje sa radom bez ljudi
- `TrainingScore.cs`, `TrainingProposals.cs`: ocena i predlog vežbi za mrežu u radu
- `GridEngine.Supply.cs`: spajanje dva proračuna, napajanje napojnih TS, komande i alarmi mreže 110 i 35 kV

U `SmartGrid.Web/Data`: `OutageDesk.cs` (prekidi i prijave), `WorkOrders.cs` (nalozi i ekipe), `OutageReports.cs`,
`PlannedWorks.cs` (odobravanje, termini i obaveštavanje za planirana isključenja),
`AssetDesk.cs` (oprema, zapisi, poslovi, uvoz), `AssetReports.cs` (stanje, rizik, rokovi, Excel),
`PlantReports.cs` (evidencija ograničenja elektrana), `LoadForecasts.cs` (merenja po satu, temperature, uvoz i učenje prognoze).
AI modeli: `Models.cs` (stanje, verzije, ocene i učenje), `LanguageModel.cs` (veza sa jezičkim modelom), `ModelWatch.cs` (čitanje u
pozadini), `Assistant.cs` (odgovori pomoćnika).
Verzije mreže: `NetworkVersions.cs` (stanja i tok), `NetworkAdministration.cs` (uvoz, odobravanje, puštanje u rad).
Ekipe na terenu: `Data/WorkOrders.Field.cs` (pravila), `Components/Field` (strane), `Integrations/FieldApi.cs` (radnje i
pristup) i `wwwroot/teren.js` (slanje i praćenje stanja).
U `SmartGrid.Web/Regions`: `Node.cs` (uloga servera i podešavanja), `RegionLink.cs` (razmena na strani oblasti), `CenterExchange.cs` i
`CenterDesk.cs` (centar), `Duty.cs` (smena). `Data/DatabaseSetup.cs` bira bazu. `Data/ControlLease.cs` (pravo na
upravljanje i provera u transakciji), `Data/SecondSite.cs` (pravila
prelaska na drugu lokaciju, praćenje kopije, treći glas), `Failover.cs` (rezervni server i njegova strana), `Security/Hardening.cs`
(dvostruka prijava, mreže za komande, pečat dnevnika). `Data/TrialRun.cs` (probni rad, poređenja, neslaganja,
izveštaj), `SmartGrid.Core/ShadowCheck.cs` (poređenje položaja i merenja), `SmartGrid.Import/ExternalState.cs`
(izvoz stanja iz postojećeg sistema). `Data/Commissioning.cs` (pravila puštanja u rad, ispitivanja, prijem,
zapisnik). `Upkeep` (rezervne kopije, vraćanje, rokovi čuvanja, HTTPS, stanje
servera). `Data/Integrations.cs` (spoljni sistemi, merna mesta, brojila) i `Integrations/ExternalApi.cs` (poziv
drugih sistema, `/api/v1`). `Training` (vežbe u toku, mesto polaznika i instruktora, zadavanje i rezultati).

## Tok kvara u simulaciji

1. Zaštita isključuje prekidač izvoda. Indikatori kvara daju zonu, ne tačno mesto.
2. FLISR daljinskim aparatima izoluje zonu i vraća napon ostalima. U savetodavnom režimu čeka odobrenje.
3. Posle 45 minuta ekipa nalazi deonicu. Predlog sa ručnim manipulacijama uvek odobrava operater.
4. Popravka traje 3 sata i počinje tek kada su oba kraja deonice isključena.
5. Operater odobrava povratak u osnovno uklopno stanje.

Svaki plan se pre predloga proverava proračunom za najveće opterećenje u naredna 4 sata (vidi „Prognoza potrošnje“), bez solarne
proizvodnje, a zatim i za sunčan dan sa malom potrošnjom (vidi „Solarne elektrane“). Granice su 100% opterećenja i 0,92
nazivnog napona, odnosno 1,08 za sunčan dan. Računa se sa naponom koji napojna stanica
stvarno dobija iz mreže 110 i 35 kV, i plan ne sme da preoptereti ni tu mrežu. Ako su podešenja zaštite upisana,
proverava se i da zaštita vidi kvar na svakom mestu (vidi „Zaštita i struje kvara“).

Ako rezervni izvod nema mesta, planer prvo prebaci deo njegovog opterećenja na susedni izvod. Može da uradi do
tri takva prebacivanja zaredom, i samo daljinskim aparatima. Stanice koje pri tome kratko ostanu bez napona
broje se u planu kao „Potrošači sa kratkim prekidom“. Niko ko ima napon ne ostaje trajno bez njega zbog drugih.
`SmartGrid.Core/RestorationSearch.cs` je traženje, a `SupplyChecker.cs` i `PlanLimits.cs` provera granica.

## Poznata ograničenja

- Modeli za struju kvara i brojila nisu provereni na stvarnim zapisima i merenjima. Jezički model je učen na rečenicama koje smo
  sami sastavili, ne na stvarnim prijavama.
- Mapa crta deonice kao prave linije, bez trasa kablova, i ne prikazuje mrežu 110 i 35 kV. Ugrađeni primer ima izmišljena
  mesta na mapi. Podloga sa ulicama je isprobana samo lokalno, sa javnim serverom OpenStreetMap-a i oglednom mrežom; sa sopstvenim serverom podloge nije.

- Paket za probu je isproban na Windowsu 11, bez prava administratora i bez upisa zadatka u Task Scheduler. Na Windows
  Serveru nije. Program nije digitalno potpisan. Za Linux nema instalacije.
- Protokol je proveren na poznatim porukama i sa sopstvenim simulatorom. Pre rada sa opremom potrebno je
  ispitivanje sa nezavisnim IEC 104 alatom i sa stvarnim uređajem.
- IEC 104 nema šifrovanje ni prijavu, a sistem ne podržava IEC 62351. Veza sa opremom mora da ide kroz
  odvojenu mrežu ili VPN.
- Sistem ne sinhronizuje sat u uređajima, ne šalje komande sa vremenskom oznakom i u radu sa opremom ne
  upravlja regulatorom transformatora.
- Jedna veza je jedan uređaj, bez rezervne adrese. Rezervni server otvara vezu sa opremom tek kada preuzme, pa
  uređaj mora da primi novu vezu dok je stara možda još otvorena.
- Rezervni server i druga lokacija su isprobani na jednom računaru. Strimovanje baze preko mreže, dva odvojena
  servera i stvaran prekid veze između lokacija nisu.
- Sa jednom kopijom koja se puni u pozadini, posle iznenadnog gubitka lokacije mogu da nedostaju poslednji zapisi, pa i
  poslednja poslata komanda. Dnevnik se ne šalje na poseban server, a zapečaćeni rezervni nalozi nisu urađeni.
- Probni rad je isproban samo sa simulatorom opreme. Poređenje sa postojećim sistemom ide preko izvoza u
  datoteku, jer način direktnog čitanja zavisi od sistema koji distribucija koristi.
- Puštanje u rad je isprobano samo sa simulatorom opreme. Na stvarnom uređaju i sa stvarnom ekipom nije.
- Veze sa obračunom, brojilima i kontakt centrom isprobane su samo testovima. Oblik podataka treba uskladiti sa
  stvarnim sistemima distribucije.
- Računar na kome radi server ne sme da prelazi u mirovanje. Veze se posle toga same vraćaju, ali dotle
  nema nadzora.
- Prognoza potrošnje je isprobana samo na izmišljenim merenjima, pa se njena stvarna tačnost ne zna. Temperatura je jedna
  za celu oblast i unosi se ručno ili iz datoteke. Ne računa sunce, vlagu, školske raspuste ni spojene praznike, a
  prebacivanje dela izvoda na drugi izvod može da iskrivi merenje. Po oblačnom danu potrošnja izvoda sa mnogo solarnih
  elektrana zabeleži se kao veća nego što jeste. Centar prognozu ne vidi, a u vežbi važe uobičajene krive.
- Solarne elektrane su isprobane samo na izmišljenoj mreži. Sistem nema prognozu oblačnosti, pa računa vedro nebo, a pri
  radu sa opremom ne zna koliko je oblačno. Zato je nepredata energija po oblačnom danu precenjena. Elektrane računa bez
  reaktivne snage.
- Zaštita se proverava samo za kratke spojeve između faza i za podešenja sa stalnim vremenom. Ne računaju se zemljospoj,
  krive kod kojih vreme zavisi od struje, zaštita transformatora i rezervna zaštita, automatsko ponovno uključenje i
  doprinos solarnih elektrana. U simulaciji kvar uvek isključuje najbliži prekidač, bez obzira na upisano podešenje.
  Struje kvara nisu upoređene sa drugim programom ni sa stvarnim podešenjima, i ne zamenjuju proračun zaštite.
- Proračun tokova snaga je simetričan i trofazan. Srednji napon se računa samo u radijalnom pogonu, pa petlje i paralelan
  rad u njemu brave odbijaju. Petlje su dozvoljene samo u mreži 110 i 35 kV.
- Proračun mreže 110 i 35 kV proveren je samo na izmišljenim mrežama. Koliko odstupa od merenja, ne zna se dok
  se ne uveze stvarna oblast i ne uporedi sa SCADA.
- Regulacija napona transformatora nije povezana sa opremom, ni u mreži 110 i 35 kV ni u napojnim TS. Njen položaj je u
  radu sa opremom samo procena.
- Planovi posle kvara ne predlažu manipulacije u mreži 110 i 35 kV, a kvar u njoj se ne traži po indikatorima. Radni
  nalozi, oprema i dozvole za rad vode se samo za srednji i niski napon. Zabranu manipulacije postavlja dispečer.
- Brave u mreži 110 i 35 kV sprečavaju paralelan rad preko srednjeg napona i rad pod zabranom. Pravila polja sa
  rastavljačima i uzemljivačima nisu u modelu. Šema se uvek crta automatski, raspored ne može da se menja. Mreža velike
  oblasti je na njoj dugačka, pa se gleda deo po deo, uz pomeranje i pretragu.
- Mreža 0,4 kV ima samo spisak izvoda po stanici. Nema vodova, šeme, merenja ni proračuna, a prespajanje između
  izvoda se ne vodi. Za prekid u niskom naponu se ne računa neisporučena energija, a broj potrošača bez napona na
  početnoj strani obuhvata samo srednji napon. Ugrađeni primer nema izvode 0,4 kV.
- Granice oblasti još nisu u modelu.
- Program planiranog isključenja važi za jedan nalog i jedno mesto u srednjem naponu. Ne pravi se za celu napojnu
  TS, mrežu 110 i 35 kV i niski napon, a centar ga ne vidi. Ako se tokom radova pusti nova verzija mreže, povratak se
  posle ukidanja zabrana traži ručno na šemi. Rok od 48 h za obaveštavanje potrošača je predlog, a ne propis.
- Težine i granice u oceni vežbe su predlog, a ne pravilo distribucije. Ocenu treba uporediti sa ocenom iskusnog
  instruktora pre nego što se koristi za stvarnu proveru znanja. Instruktor je administrator, posebne uloge nema.
- U vežbi nema naloga, prekida u niskom naponu ni opreme, a veza sa stanicom se ne vraća do kraja vežbe. Svaka vežba
  počinje iz osnovnog uklopnog stanja. Vežbu radi jedna osoba, a posle ponovnog pokretanja servera ne može da se nastavi.
- Verziju mreže odobrava jedan korisnik, za celu oblast odjednom. Ne može da se odobri samo deo izmena, a
  centar ne vidi verzije oblasti. Šema nove verzije se ne vidi pre puštanja u rad.
- Uvoz još nije isproban na podacima stvarne distribucije. CIM je isproban na javnim primerima, a svaki sistem ga izvozi malo
  drugačije. Izvoz u CIM nije proveren nezavisnim programom niti uvezen u drugi sistem.
- Iz CIM-a se ne uvoze transformatori sa tri povezana namotaja, datoteke koje sadrže samo razlike, generatori koji nisu solarni i
  izvodi 0,4 kV. Oznake (mRID) iz tuđe datoteke se ne čuvaju.
- Plan važi za opterećenje u naredna 4 sata. Kada popravka traje duže, opterećenje posle toga može da pređe granicu. Sistem
  tada upozorava i predlaže rasterećenje, ali rešenje ne mora da postoji.
- Rasterećenje se predlaže samo kada rešava ceo problem. Prebacivanje koje bi ga samo ublažilo ne predlaže se. Ne proverava se
  opterećenje vodova i transformatora 35 i 110 kV.
- Gubici se računaju samo u vodovima i kablovima srednjeg napona, bez transformatora i bez uticaja solarne proizvodnje.
  Izmene se biraju jedna po jedna, pa zbir ne mora da bude najbolji mogući. Rezerva se poredi za dva izvoda koje izmena
  dodiruje, a ne i za njihove susede.
- Kada su skoro sve rezerve pune, traženje se prekida posle određenog broja proračuna. Na velikoj mreži zato
  ne mora da nađe najbolji plan. U večernjem vrhu kvar na `TSI-I21` i dalje ostavlja stanicu I21 (9 potrošača)
  bez napona do popravke, jer planer za nju ne nalazi rezervu koja bi izdržala.
- Rezervna kopija je jednom dnevno, pa se pri gubitku diska gubi ono što je upisano posle nje. Za manji gubitak
  potrebna je stalna kopija u PostgreSQL, koja se podešava van aplikacije. Kopije nisu šifrovane. Vraćanje je
  isprobano na istom računaru, ne na drugom serveru.
- HTTPS je isproban sa sertifikatom napravljenim za probu, ne sa onim koji izdaje distribucija. Bez
  `Security:RequireHttps` server prima i nezaštićen pristup, uz upozorenje administratoru.
- Potrošač se prepoznaje samo po broju mernog mesta, ne i po imenu ili adresi. Tačnost zavisi od spiska iz
  obračuna, a on još nije isproban na stvarnim podacima.
- Za prekid u niskom naponu pamti se broj potrošača, a ne koji su. Zato u istoj stanici može da bude otvoreno
  više takvih prekida samo ako je svaki na svom izvodu 0,4 kV.
- Rokove čuvanja određuje distribucija, a dok ih administrator ne upiše, ništa se ne briše. Tekst koji dispečer sam
  upiše u nalog ili prekid ne briše se ni posle roka. Centar nema rokove za svoje kopije prekida i naloga.
- Ekrani ekipe su provereni u pregledaču na veličini telefona, ne na stvarnom telefonu ni preko mobilne mreže.
  Upozorenje da mesto rada nije bezbedno radi samo dok je strana otvorena, pa dispečer i dalje mora da pozove
  ekipu. Bez veze se ništa ne šalje. Nalozi za uloge Ekipa otvaraju se samo u oblasti, ne u centru. Magacin
  nije podržan.
- Pravila za rad u beznaponskom stanju i podela uzroka prekida nisu usklađeni sa propisima konkretne distribucije.
- Granice za stanje i rizik i početni očekivani vek su uobičajene procene, a ne metodologija konkretne distribucije.
- Merenja u istoriji opreme su tekst, bez posebnih polja i trendova. Nema dokumenata, fotografija, nabavne vrednosti
  ni amortizacije. Opterećenje opreme ne ulazi u stanje.
- Uz opremu se iz Excela prenosi samo poslednja ocena. Ostatak istorije ostaje u bazi.
- Na mreži sa 1.257 stanica i 4.988 komada opreme Excel sa spiskom se pravi oko 6 s.
- Popravka u simulaciji traje 3 sata i ne zavisi od radnog naloga.
- Centar dobija kopije prekida i naloga i zbirove opreme. Ceo spisak opreme, opisi i prijave ostaju u oblasti.
- Prijava je preko naloga u centru, ne preko Active Directory ili drugog sistema distribucije. Lozinka se menja
  samo u centru.
- Dok baza ne odgovara, strane se otvaraju 2 do 4 s, jer svaka čeka bazu, a spiskovi prekida, naloga i opreme
  se ne prikazuju.
- Ključ oblasti i adresa centra su u podešavanjima servera. Treba ih čuvati kao lozinku.
- Rad pet oblasti od po 7.556 stanica i centra na jednom računaru, sa prekidom centra, oblasti i baze, isproban
  je samo na veštačkoj mreži i na istom računaru, bez stvarne mreže između servera.
