# Uputstvo za instalaciju

Ethernal Smart Grid na Windows serveru, za probu na jednoj oblasti.

Uputstvo je za osobu koja vodi računare u distribuciji. Server ne mora da ima internet, a .NET ne treba posebno instalirati jer je u paketu.

## Šta je potrebno

| Stavka | Za probu |
|---|---|
| Operativni sistem | 64-bitni Windows: Windows Server 2019 ili noviji, ili Windows 11 |
| Računar | Najmanje 4 jezgra, 8 GB memorije i 20 GB slobodnog prostora. Može da bude virtuelni |
| Prava | Administrator na tom računaru |
| Mreža | Jedan port za preglednik (443) od računara dispečera do servera. Od servera do uređaja, samo kada se povezuje oprema: port 2404 (IEC 60870-5-104), 20000 (DNP3) ili 102 (IEC 61850 i ICCP/TASE.2 prema EMS-u), kako je upisano za svaku vezu. Za senzore u trafostanicama port 1883 (MQTT) ili 8883 (MQTT sa TLS-om) do brokera distribucije. Operator prenosnog sistema (EMS) šalje zahteve za redukciju na isti port 443 |
| Sertifikat | Datoteka .pfx za ime servera, od vaše službe koja izdaje sertifikate |
| Pregledač | Edge, Chrome ili Firefox na računarima korisnika |

Veličina računara je naša pretpostavka za jednu oblast, a ne rezultat merenja na vašoj mreži. Instalacija je isprobana na Windowsu 11, ali bez samog zadatka u Task Scheduleru. Na Windows Serveru još nije isprobana.

## Prva instalacija

1. Iskopirajte ceo paket na server, na primer u `C:\paket`.
2. Otvorite komandnu liniju kao administrator i pokrenite `C:\paket\instaliraj.cmd`. Za drugo mesto dodajte fasciklu: `C:\paket\instaliraj.cmd D:\SmartGridDms`. Fascikla mora da bude nova ili prazna.
3. Stavite sertifikat u `C:\SmartGridDms\podesavanja\sertifikat.pfx`.
4. Otvorite `C:\SmartGridDms\podesavanja\podesavanja.json` i upišite lozinku sertifikata u polje `Password`. U putanjama se kosa crta piše dvaput, na primer `D:\\kopije`.
5. Prepišite vrednost `JournalKey` na sigurno mesto van servera. Bez nje se posle gubitka servera ne može proveriti da li je neko menjao dnevnik.
6. Pokrenite `C:\SmartGridDms\pokreni.cmd` kao administrator. Prvo se proverava server, a aplikacija se pokreće samo ako nema ničega što piše „NE VALJA“.
7. Na samom serveru otvorite `https://localhost` i odmah napravite nalog prvog administratora. Sa drugog računara to nije moguće. Pregledač će upozoriti na sertifikat, jer nije izdat za ime „localhost“.
8. Na zaštitnom zidu dozvolite port 443 samo sa računara korisnika. Instalacija zaštitni zid ne menja.
9. Sa računara korisnika otvorite adresu servera, prijavite se i pogledajte stranicu Održavanje.

## Šta instalacija pravi

| Fascikla | Sadržaj | Ko ima pristup |
|---|---|---|
| `program` | Aplikacija | Administratori. Aplikacija samo čita |
| `podesavanja` | Podešavanja, sertifikat i opis zadatka | Administratori. Aplikacija samo čita |
| `podaci` | Baza | Administratori i aplikacija |
| `kopije` | Dnevne kopije baze | Administratori i aplikacija |

Aplikacija radi pod nalogom NETWORK SERVICE. To je ugrađeni Windows nalog bez lozinke i sa malim pravima. Pokreće je Windows Task Scheduler, zadatak „Ethernal Smart Grid“: uz računar, a ako aplikacija padne, ponovo u roku od jednog minuta.

Za kopije je najbolje da fascikla bude na drugom disku ili serveru. Na drugom serveru aplikacija se predstavlja nalogom svog računara, na primer `DOMEN\SERVER$`, pa taj nalog mora da ima pravo da upisuje u fasciklu. Kod drugog diska to pravo treba dati nalogu NETWORK SERVICE.

## Svakodnevni rad

| Šta | Kako |
|---|---|
| Zaustavljanje | `zaustavi.cmd`. Aplikacija sačuva stanje i završi, a zadatak se isključi |
| Pokretanje | `pokreni.cmd` |
| Promena podešavanja | `zaustavi.cmd`, izmena, `pokreni.cmd` |
| Greške u radu | Event Viewer, Windows Logs, Application, izvor .NET Runtime |
| Stanje sistema | Stranica Održavanje u aplikaciji |

Aplikaciju nemojte zaustavljati kroz Task Scheduler ni Task Manager. Tada se prekida usred posla, a Task Scheduler je posle minuta ponovo pokrene.

## Zapisi kvara sa releja (IEC 61850)

Sa uređaja povezanih preko IEC 61850 aplikacija svakog minuta gleda fasciklu sa zapisima kvara i preuzima nove COMTRADE zapise (.cfg sa .dat, ili .cff) iz poslednjih 7 dana. Fascikla se menja u podešavanjima, na primer `"Recordings": { "Folder": "COMTRADE/" }`; isključuje se sa `"Recordings": { "Watch": "Off" }`. Preuzimanje je isprobano samo sa probnim uređajem; nazive fascikle i fajlova treba proveriti sa proizvođačem releja.

## Senzori u trafostanicama (MQTT)

Jeftini senzori (temperatura transformatora, vrata, indikator kvara, napon 0,4 kV, struja) šalju vrednosti brokeru MQTT distribucije, a aplikacija je pretplaćena na njihove teme. Broker se upisuje u podešavanja:

```json
"Mqtt": { "Host": "broker.distribucija.local", "Port": 8883, "Tls": true, "Topic": "dms/#", "User": "smartgrid-dms", "Password": "…" }
```

Bez `Host` aplikacija ne otvara vezu, ali u simulaciji mogu da rade probni senzori (uključuju se na stranici Senzori u stanicama). `Topic` može da ima više tema odvojenih zarezom. Senzori se zatim vezuju za stanice na stranici Senzori u stanicama. Aplikacija sa MQTT-om je isprobana samo sa sopstvenim probnim brokerom; pre rada proverite je sa brokerom distribucije.

## PostgreSQL: podela velikih tabela po mesecima

Kod velike mreže (EDS, 1,6 miliona brojila) tri tabele rastu bez kraja: istorija stanja na 5 minuta (`History`), dnevna potrošnja po brojilu (`MeterDays`) i energija stanica po satu (`StationEnergy`). Na PostgreSQL-u ih je bolje podeliti po mesecima: upit za jedan period čita samo svoje mesece, a stari mesec se briše za trenutak.

1. Napravite rezervnu kopiju baze.
2. Pokrenite `zaustavi.cmd`.
3. Pokrenite skriptu iz paketa: `psql -d dms -v ON_ERROR_STOP=1 -f program\Data\Partitions.sql`. Svaka tabela se prebacuje u svojoj transakciji, a već podeljena se preskače.
4. Pokrenite `pokreni.cmd`.

Posle toga aplikacija svakih 6 sati sama dodaje mesece tri meseca unapred. Na SQLite-u se ništa ne radi. Skripta je napisana za PostgreSQL 13 ili noviji i još nije isprobana na stvarnom serveru: prvi put je pokrenite na kopiji baze.

## Izvoz iz GIS-a

Mreža se poredi sa GIS-om na strani Usklađivanje sa GIS-om. Da bi poređenje išlo samo, upišite u podešavanja fasciklu u koju GIS ostavlja izvoz: `"Gis": { "Folder": "D:\\GIS\\izvoz" }`. Sistem svakog sata uzima najnoviju `.geojson` datoteku, ako je novija od poslednje upoređene. Nalog NETWORK SERVICE mora da ima pravo da čita tu fasciklu.

## Nova verzija

1. Iskopirajte novi paket u novu fasciklu na serveru.
2. Iz te fascikle pokrenite `azuriraj.cmd` kao administrator. Ako instalacija nije u `C:\SmartGridDms`, dodajte njenu fasciklu.

Podešavanja i podaci ostaju isti. Prethodna verzija se čuva u fascikli `program-prethodni`. Ako nova verzija menja bazu, aplikacija pre toga sama napravi kopiju.

Povratak na prethodnu verziju:

1. Pokrenite `zaustavi.cmd`.
2. Fasciklu `program` preimenujte u `program-novi`, a `program-prethodni` u `program`.
3. Ako je nova verzija menjala bazu, u fascikli `kopije` nađite kopiju napravljenu pre nove verzije i vratite je. Komanda je: `program\SmartGrid.Web.exe --podesavanja podesavanja\podesavanja.json --vrati-kopiju kopije\naziv-kopije`. Sve upisano posle te kopije se gubi.
4. Pokrenite `pokreni.cmd`.

## Uklanjanje

Pokrenite `ukloni.cmd` kao administrator. Aplikacija se zaustavlja, a zadatak briše. Baza, kopije i podešavanja ostaju dok fasciklu sami ne obrišete.

## Ako nešto ne radi

| Poruka | Šta uraditi |
|---|---|
| Port ne može da se koristi | Drugi program već koristi port. Promenite `Url` u podešavanjima, na primer `https://*:8443`, ili zaustavite taj program |
| Sertifikat ne može da se otvori | Proverite lozinku i da li je datoteka .pfx sa privatnim ključem |
| Aplikacija se nije pokrenula za 60 s | Razlog je u Event Vieweru, izvor .NET Runtime |
| Fascikla nije prazna | Instalacija menja prava na fascikli, pa traži novu ili praznu |
| Podešavanja ne mogu da se pročitaju | Proverite zareze i navodnike, i da li je svaka kosa crta u putanji napisana dvaput |

## Bezbednost

- Podešavanja sadrže lozinku sertifikata i ključ dnevnika. Nemojte ih slati i nemojte im širiti pristup.
- Dok je `ReadOnly` na `true`, sistem opremi ne može da pošalje komandu. To ne može da se promeni iz aplikacije, već samo u ovoj datoteci.
- Paket sadrži .NET. Kada izađe njegova bezbednosna ispravka, dobija se novi paket i pokreće `azuriraj.cmd`.
