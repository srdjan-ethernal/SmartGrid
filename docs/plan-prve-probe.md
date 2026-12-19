# Plan prve probe

Ethernal Smart Grid na jednoj oblasti distribucije, uz postojeći sistem.

## Cilj

Proba treba da odgovori na tri pitanja:

1. Da li sistem vidi mrežu isto kao postojeći sistem?
2. Da li su proračun i predlozi manipulacija dovoljno tačni da im dispečer veruje?
3. Šta nedostaje da bi sistem mogao da se koristi u radu?

Proba ne zamenjuje postojeći sistem. Dispečeri sve vreme rade kao i do sada, a novi sistem samo posmatra.

## Šta proba ne radi

- **Ne šalje komande opremi.** Server se podešava samo za nadzor, i to ne može da se promeni iz aplikacije.
- Ne koristi se za odluke u pogonu i ne služi kao dokaz da je deo mreže bez napona.
- Ne menja postojeći sistem. Iz njega se samo izvoze podaci.
- Ne sadrži imena i adrese potrošača.

## Izbor oblasti

Predlažemo deo mreže koji ispunjava ovo:

- jedna do tri napojne stanice, sa izvodima koji mogu međusobno da se napajaju
- bar nekoliko daljinskih aparata, jer se na njima vidi nadzor
- ažurna jednopolna šema i osoba koja tu mrežu dobro poznaje
- postojeći sistem može da izveze položaje aparata

Manja mreža sa tačnim podacima vredi više od velike sa procenjenim.

## Ko učestvuje

| Uloga | Ko | Šta radi |
|---|---|---|
| Vođa probe | Distribucija | Odlučuje o početku, prekidu i kraju |
| Osoba za podatke | Distribucija | Priprema datoteke i ispravlja ono što provera nađe |
| Dispečer | Distribucija | Svakog dana poredi dva sistema i upisuje objašnjenja |
| Osoba za opremu | Distribucija | Odobrava i otvara pristup signalima samo za čitanje |
| Osoba za računare | Distribucija | Server, mreža, sertifikat, kopije |
| Podrška | Mi | Pomoć oko podataka, ispravke, tumačenje rezultata |

Jedna osoba može da ima više uloga. Za svaku ulogu se pre početka upisuje ime i zamena.

## Koraci

Trajanje je naša pretpostavka. Najviše zavisi od toga kakvi su podaci, pa ga posle prvog koraka treba ponovo proceniti.

| Korak | Šta se radi | Uslov za sledeći korak | Trajanje |
|---|---|---|---|
| 1. Podaci | Priprema mreže po spisku, provera, ispravke | Provera nema grešaka u datoteci mreže, a osoba koja poznaje mrežu je pregledala šemu | 2 do 6 nedelja |
| 2. Instalacija | Server po uputstvu, nalozi, uvoz mreže, obuka u aplikaciji | Svi učesnici mogu da se prijave, a kopija baze je napravljena i isprobana | 1 nedelja |
| 3. Rad bez opreme | Poređenje uklopnog stanja sa izvozom, proračun, vežbe na izmišljenim kvarovima | Oznake su iste na obe strane, a razlike su objašnjene | 1 do 2 nedelje |
| 4. Nadzor opreme | Signali samo za čitanje, stanica po stanica | Svaki signal je proveren na terenu ili poređenjem sa postojećim sistemom | 2 do 4 nedelje |
| 5. Probni rad | Svakodnevno poređenje | 30 dana bez neobjašnjenog neslaganja | Najmanje 30 dana |
| 6. Ocena | Pregled rezultata i odluka | Potpisan zapisnik | 1 nedelja |

Ako za pristup opremi treba duže odobrenje, koraci 1 do 3 mogu da se urade bez njega.

## Korak po korak

### 1. Podaci

1. Iz paketa pokrenite `napravi-obrasce.cmd`. Dobijaju se spisak potrebnih podataka, prazni obrasci i popunjeni primeri.
2. Ako postoji CIM izvoz mreže, koristite njega. Ako ne, popunite obrazac za mrežu.
3. Stavite datoteke u jednu fasciklu i prevucite je na `proveri-podatke.cmd`. Provera radi na vašem računaru i ništa ne šalje.
4. U izveštaju pogledajte tabelu „Šta može da se isproba“, zatim greške, pa upozorenja. Ispravite i ponovite.
5. Osoba koja poznaje mrežu pregleda šemu u aplikaciji, izvod po izvod. Provera ne može da otkrije podatak koji je pogrešan, a izgleda moguće.

### 2. Instalacija

Po dokumentu „Uputstvo za instalaciju“. Posle toga na stranici Održavanje ne sme da bude nijedne crvene stavke.

### 3. Rad bez opreme

1. Uvezite mrežu na stranici Verzije mreže. Prvu verziju može da odobri ista osoba, a svaku sledeću neko drugi.
2. Na stranici Probni rad pokrenite probu i uporedite položaje sa izvozom iz postojećeg sistema.
3. Izaberite deset poznatih prekida iz prošlosti. Za svaki u Obuci zadajte isti kvar i uporedite predlog sistema sa onim što je tada urađeno.
4. Uporedite izračunate napone i struje sa poznatim merenjima za isti trenutak.

### 4. Nadzor opreme

1. Počnite od jedne napojne stanice, pa dodajte ostale.
2. Za svaki signal proverite da li položaj u sistemu odgovara stvarnom. Obratite pažnju na obrnute signale, kod kojih uključen aparat izgleda kao isključen.
3. Proverite i šta se vidi kada se veza sa uređajem prekine.

### 5. Probni rad

1. Svakog dana izvezite položaje iz postojećeg sistema i učitajte ih na stranici Probni rad.
2. Svako neslaganje dobija objašnjenje: pogrešan podatak, pogrešan signal, kašnjenje ili greška u našem sistemu.
3. Svaki stvarni kvar u toku probe posebno zapišite: šta je sistem pokazao, šta je predložio i šta je dispečer uradio.

## Kako se meri uspeh

| Šta se meri | Predlog uslova | Gde se vidi |
|---|---|---|
| Položaji aparata | 30 dana bez neobjašnjenog neslaganja | Probni rad, izveštaj |
| Naponi i struje | Razlika od merenja do 5% za napon i do 15% za struju izvoda | Tabela merenja, ručno poređenje |
| Mesto kvara | Prava deonica ili susedna, u bar 8 od 10 slučajeva | Zapis o kvarovima |
| Predlog manipulacija | Dispečer bi ga prihvatio u bar 8 od 10 slučajeva | Zapis o kvarovima |
| Rad servera | Nijedan prekid duži od 10 minuta koji nije najavljen | Zapisnik, Windows dnevnik |

Ovi uslovi su naš predlog. Distribucija ih potvrđuje ili menja pre početka, a ne posle prvih rezultata.

## Kada se proba prekida

Vođa probe može da je prekine u svakom trenutku, bez posledica po pogon: isključi se server ili se zatvori pristup opremi. Obavezno se prekida ako:

- postojeći sistem uspori ili izgubi vezu sa opremom od trenutka kada je novi povezan
- neko koristi novi sistem za odluku u pogonu
- podaci dospeju do nekoga ko nema pravo da ih vidi

## Rizici

| Rizik | Šta radimo |
|---|---|
| Podaci nisu potpuni ili nisu tačni | Provera pre uvoza, manja oblast, jedna odgovorna osoba |
| Oznake aparata nisu iste u dva sistema | Vidi se već u prvoj proveri. Ispravlja se u datoteci mreže |
| Uređaj ne dozvoljava drugu vezu | Proveriti pre koraka 4. Ako ne može, ostaje poređenje preko izvoza |
| Druga veza opterećuje opremu | Jedna stanica na početku i dogovoren brz način da se pristup zatvori |
| Dispečeri nemaju vremena | Dnevno poređenje treba da stane u 15 minuta. Ako traje duže, to je nalaz probe |
| Sistem se prvi put povezuje sa stvarnom opremom | Do sada je isproban samo sa našim simulatorom. Zato je nadzor poseban korak |

## Zapis o kvaru u toku probe

| Polje | Upis |
|---|---|
| Datum i vreme | |
| Izvod i deonica koja je stvarno bila u kvaru | |
| Šta je sistem pokazao i posle koliko vremena | |
| Predložene manipulacije | |
| Urađene manipulacije | |
| Da li bi dispečer prihvatio predlog, i zašto | |

## Zapisnik na kraju

| Pitanje | Odgovor |
|---|---|
| Da li je svaki uslov iz tabele ispunjen? | |
| Koji podaci su morali da se ispravljaju i koliko je to trajalo? | |
| Šta sistem nije umeo? | |
| Da li dispečeri žele da nastave? | |
| Odluka: nastavak, proširenje na celu oblast ili kraj | |
| Potpisi | |
