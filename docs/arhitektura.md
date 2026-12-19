# Arhitektura sistema Ethernal Smart Grid

Predlog za distribuciju sa 37.237 trafostanica. Nacrt za razgovor, 14.12.2026, dopunjen 17.12.2026. posle prve i druge faze i prvih delova faza od 3 do 22. Ostatak ciljne arhitekture još nije izgrađen. Šta danas postoji, a šta ne, piše u poglavlju „Današnje stanje i izmerene granice“.

## Zaključak

**Sistem delimo na oblasti upravljanja, a ne na mnogo malih servisa.** Svaka oblast dobija svoje ekrane, proračun, brave i vezu prema opremi. Prekidi, nalozi, oprema, korisnici i model mreže ostaju zajednički.

- **Brzina proračuna nije prepreka.** Jedan proces je na veštačkoj mreži od 37.237 stanica obavio ceo ciklus za 47 ms, a ciklus se pokreće jednom u sekundi.
- **Više kvarova istovremeno više nije prepreka.** Sistem je vodio samo jedan plan manipulacija, pa je novi kvar prekidao prethodni. Posle prve faze 100 kvarova na mreži te veličine obrađuje uporedo, a komanda za to vreme traje manje od 1 s.
- **Oblasti posle druge faze rade uporedo.** Centar i pet oblasti od po 7.556 stanica radili su kao zasebni procesi na PostgreSQL. Pad jedne oblasti, centra ili baze nije zaustavio ostale.
- **Model mreže je proširen, ali nije proveren na stvarnim podacima.** Posle prvog dela treće faze ima mrežu 110 i 35 kV sa petljama, napojne TS od 10 i 20 kV i spojna polja. Koliko proračun odstupa od merenja, ne zna se dok se ne uveze stvarna oblast.
- **Rad bez prekida je rešen na jednoj lokaciji.** Posle prvog dela četvrte faze oblast može da ima dva servera na istoj bazi. Kada je aktivni nasilno ugašen, rezervni je preuzeo za 16 s, a komanda poslata pre pada nije ponovljena.
- **Druga lokacija može da preuzme sa svojom kopijom baze.** U probi je planirana predaja trajala 14 s, a preuzimanje posle iznenadnog gubitka 31 s. Sve je isprobano na jednom računaru. Dva odvojena servera i stvarna veza između njih tek treba da se provere.
- **Probni rad je spreman, ali čeka pristup postojećem sistemu.** Server može da radi samo nadzorom, tako da ne pošalje nijednu komandu. Položaje poredi sa izvozom iz postojećeg sistema, merenja sa položajima, i broji dane bez neslaganja.
- **Postepeno preuzimanje opreme je spremno.** Upravljanje se uključuje tek posle uspešnog probnog rada. Svaki aparat se ispituje sa ekipom na mestu pre nego što mu sistem sam šalje komande. Automatski FLISR čeka prijem oblasti.
- **Veze sa obračunom, brojilima i kontakt centrom su spremne za usklađivanje.** Brojila otkrivaju kvarove u niskom naponu koje sistem inače ne vidi, a kontakt centar prijave i obaveštenja razmenjuje bez prepisivanja. Oblik podataka čeka stvarne sisteme distribucije.
- **Centar vidi prekide, naloge i opremu svih oblasti.** SAIDI i SAIFI za celu distribuciju računaju se iz kopija koje oblasti šalju posle svake promene. Oblast pri tome ne zavisi od centra, a centar i dalje nema put do opreme.
- **Ekipe na terenu vode svoje naloge sa telefona.** Vide samo ono što je dodeljeno njima, a dispečer njihov rad vidi odmah. Dozvolu za rad u beznaponskom stanju i dalje izdaje samo dispečer.
- **Izmenu mreže odobrava drugi korisnik.** Pre toga oba vide šta se tačno menja u odnosu na mrežu u radu. Prethodna mreža može odmah da se vrati.
- **Plan posle kvara ume da oslobodi mesto na punoj rezervi.** Prebaci deo njenog opterećenja dalje, pa tek onda vrati napon. Računa sa naponom koji stanice stvarno dobijaju iz mreže 110 i 35 kV.
- **Prekid u niskom naponu vezuje se za izvod 0,4 kV.** Broj mernog mesta sa računa sam nalazi stanicu i izvod. Potrošač koji je istovremeno u dva prekida broji se jednom.
- **Server može da se vrati iz kopije.** Svake noći pravi se kopija baze i odmah se proba vraćanje iz nje. Administrator na jednoj strani vidi šta još nedostaje pre stvarnog rada.
- **Dispečer može da vežba na svojoj mreži, bez rizika.** Instruktor zadaje kvarove i otkaze, a sistem beleži poteze i poredi ih sa onim što bi uradio sam. Ništa iz vežbe ne može da stigne do opreme.
- **Planirani radovi imaju program pre nego što ekipa krene.** Sistem računa redosled prebacivanja, ko ostaje bez napona i koji je termin povoljniji. Program odobrava druga osoba, a komande i dalje počinju tek kada ih dispečer odobri na dan radova.
- **Planovi računaju i sa solarnim elektranama.** Rezervni pravac koji izdržava potrošnju ne mora da izdrži proizvodnju po sunčanom danu. Sistem to proverava za svaki plan i kaže koju elektranu i koliko treba ograničiti.
- **Planovi proveravaju i zaštitu.** Posle prebacivanja izvod može da bude toliko dug da zaštita ne vidi kvar na njegovom kraju. Sistem računa struje kvara i takav plan ne pravi, čak i kada zbog toga deo potrošača duže čeka. Potrebna su stvarna podešenja zaštite.
- **Planovi računaju sa prognozom potrošnje iz merenja.** Sistem za svaki izvod uči iz vrste dana i temperature i sam proverava koliko greši. Gde greši previše, važe uobičajene krive. Tačnost na stvarnim izvodima još se ne zna.
- **Preopterećenje se vidi satima ranije.** Sistem tada predlaže prebacivanje, a dispečer odlučuje. Posebno računa gde bi drugačije uklopno stanje smanjilo gubitke. Kolika je ušteda na stvarnoj mreži još se ne zna.
- **Paket za prvu probu je spreman.** Distribucija dobija spisak potrebnih podataka sa obrascima, program koji dostavljene podatke sam proverava, instalaciju za svoj server i plan probe. Sledeći korak su podaci jedne oblasti.
- **Pre razvoja treba znati šta distribucija već koristi.** Od toga zavisi da li upravljamo opremom sami ili preko njihovog postojećeg sistema SCADA.

![Sistem podeljen na zone, centar i oblasti](slike/sistem.svg)

*Crveno je put komande, plavo podaci, žuto razmena sa poslovnom zonom, zeleno signali sa terena. Komande idu samo iz oblasti ka stanicama. Centar i poslovna zona ne mogu da ih pošalju.*

## Današnje stanje i izmerene granice

Današnji sistem je jedna aplikacija (.NET 10, Blazor Server) sa bazom SQLite ili PostgreSQL. Od druge faze ista aplikacija radi kao čvor oblasti ili kao centar. Proračun radi u memoriji. Komande se obavljaju jedna po jedna, a planovi se računaju uporedo sa njima. Radi sve što treba jednoj manjoj mreži: proračun, izolaciju kvara i obnovu napajanja (FLISR), vezu IEC 104, prekide, naloge i opremu.

Merenja su rađena na veštačkoj mreži i na prenosnom računaru, sa malo ponavljanja. Pokazuju red veličine, a ne garanciju. Prva tabela je stanje pre prve faze:

| Šta je mereno | 5.000 stanica | 37.237 stanica | Ocena za punu veličinu |
|---|---|---|---|
| Ciklus proračuna | 2,6 ms | 47 ms | Dobro |
| Komanda na aparatu | 3,7 ms | 53 ms | Dobro |
| Jedan kvar, sa predlogom plana | 38 ms | 232 ms | Dobro |
| Unos 100 kvarova odjednom | nije mereno | 117 s | Loše, komande za to vreme čekaju. Rešeno u fazi 1 |
| Puštanje mreže u rad | 2,2 s | 13,5 s | Prihvatljivo |
| Čitanje mreže iz Excela | 9,7 s | 8,4 s | Prihvatljivo |
| Upis opreme iz modela | 23 s (20.686 komada) | 144 s (154.068 komada) | Loše, mora u pozadini |
| Spisak opreme | 0,5 s | 2,9 s | Loše. Od faze 1 se prikazuje po stranama, nije ponovo mereno |
| Crtež cele mreže za pregled | 0,1 MB | 0,9 MB | Treba slati samo vidljivi deo |

Vremena za Excel i upis opreme na prvoj veličini uključuju i pokretanje programa, pa dve kolone u tim redovima nisu strogo uporedive.

Posle prve faze, na mreži od 37.280 stanica, sa 100 kvarova i dispečerom koji bez prestanka daje komande:

| Šta je mereno | Simulacija | Rad sa opremom |
|---|---|---|
| Komanda, srednja vrednost | 35 ms | 55 ms |
| Komanda, najsporija | 499 ms | 872 ms |
| Najduži ciklus proračuna | 400 ms | 1,2 s |
| Najviše planova istovremeno | 33 | 15 |
| Završeni svi planovi za daljinske aparate | 23 s | 26 s |

Ovo su brojevi iz poslednjeg merenja. U ranijim merenjima sa istim proračunom najsporija komanda je bila od 504 do 701 ms. Simulacija je ubrzana 10 puta. Oprema je u drugoj koloni zamenjena odgovorom posle 0,4 s, bez protokola IEC 104. Vreme komande je vreme u jezgru, bez upisa u bazu, mreže i ekrana. Pri 100 ispada u istom trenutku rezerva do 1 s je mala, pa podela po oblastima i dalje ima smisla.

Posle druge faze, na jednom računaru: centar i pet oblasti od po 7.556 stanica (ukupno 37.780), svaki proces sa svojom bazom na istom serveru PostgreSQL 18:

| Proba | Rezultat |
|---|---|
| Pokretanje svih šest procesa | Sve oblasti se javile centru, oko 230 MB memorije po oblasti, 165 MB centar |
| Gašenje jedne oblasti | Ostale četiri rade, prijava radi. Centar je posle 16 s prikazuje kao nedostupnu, uz poslednje poznato stanje |
| Gašenje centra | Oblasti rade i prijavljuju korisnike iz centra. Posle povratka dnevnici stižu do poslednjeg zapisa, bez ponavljanja |
| Gašenje PostgreSQL na 2 minuta | Procesi rade, strane se otvaraju za 2 do 4 s, dispečer ostaje prijavljen, komande se odbijaju. Posle povratka čuvanje se samo nastavlja |
| Drugi server na bazi oblasti koja radi | Odbija da se pokrene. Prva oblast radi dalje |
| Provera uvoza mreže | 0,4 s za 7.556 stanica, 3,4 s za 37.745 stanica |

Isti automatski testovi (437) prolaze na SQLite i na PostgreSQL. Među njima je i proba sa centrom i pet oblasti u jednom procesu, sa prekidom veze i 700 zapisa koji čekaju.

Posle prvog dela treće faze, sa mrežom 110 i 35 kV iznad srednjeg napona (jedna TS 110/35 kV na dve napojne TS, prsten 110 kV, mreža 35 kV sa petljama):

| Mreža | Stanica | Sabirnica 110 i 35 kV | Provera uvoza | Ciklus, srednji / najduži | Komanda |
|---|---|---|---|---|---|
| Jedna oblast | 7.556 | 96 | 0,3 s | 7 / 39 ms | 17–23 ms |
| Cela distribucija | 37.117 | 472 | 1,1 s | 25 / 121 ms | 45–58 ms |

Komande su isključenje voda 35 kV u petlji, isključenje i ponovno uključenje VN strane napojne TS i isključenje izvoda. Mreža je izmišljena, pa ovi brojevi govore o brzini, a ne o tačnosti. Automatskih testova je sada 830 i prolaze na SQLite i na PostgreSQL.

Šta u kodu danas sprečava rad u ovom obimu:

| Prepreka | Posledica | Rešenje |
|---|---|---|
| Model mreže proveren samo na izmišljenoj mreži | Ne zna se koliko proračun odstupa od merenja | Uvoz stvarne oblasti i poređenje sa SCADA |
| Jedan server po oblasti | Kvar računara znači gubitak nadzora te oblasti | Par servera po oblasti |
| Prekidi, nalozi i oprema u bazi oblasti | Nema pregleda i pokazatelja za celu distribuciju | Zajedničke službe u centru |
| Prijava preko sopstvenih naloga | Distribucija vodi korisnike na dva mesta | Prijava preko sistema distribucije |

Rešeno u drugoj fazi: komande jedne oblasti više ne čekaju na komande druge, uvoz prima do 40.000 stanica, baza može biti PostgreSQL, a prava se daju po oblasti, uz predaju smene. U prvom delu treće faze dodati su mreža 110 i 35 kV, više srednjih napona i spojna polja. U prvom delu četvrte faze dodati su rezervni server, provera prava na upravljanje pri svakoj komandi, prijava u dva koraka, mreže iz kojih se daju komande i pečat dnevnika.

## Načela

1. **Bezbednost ljudi ima prednost nad raspoloživošću.** Kada sistem nije siguran u stanje, odbija komandu.
2. **U svakom trenutku samo jedan čvor sme da upravlja jednom oblašću.**
3. **Komanda se nikada ne ponavlja sama**, ni posle prelaska na rezervni server.
4. **Oblast radi i kada je odsečena** od centra, od drugih oblasti i od poslovne mreže.
5. **Poslovna mreža nikada ne šalje komande opremi.**
6. **Što manje delova.** Nova komponenta se uvodi tek kada merenje pokaže da je potrebna.

## Delovi sistema

### Čvor oblasti

Srce sistema. Drži mrežu jedne oblasti u memoriji i jedini odlučuje o manipulacijama u njoj.

- Povezanost mreže, proračun tokova snaga, zabrane, alarmi i FLISR. Tu su i brave, pravila koja odbijaju opasnu manipulaciju.
- Više planova istovremeno. Plan zaključava aparate koje koristi i izvode na koje utiče. Drugi plan ne može da ih dira dok se prvi ne završi.
- Radi u paru: aktivan i rezervni, na dve lokacije.
- Nastaje iz današnjeg projekta `SmartGrid.Core`, koji već nema zavisnosti od ekrana i baze.

Pri pet jednakih oblasti prosek je oko 7.450 stanica po čvoru. Stvarna podela će biti nejednaka, ali je izmereno da čvor podnosi i celu mrežu.

### Veza sa opremom

Izdvaja se iz aplikacije u zaseban proces, da ponovno pokretanje ekrana ne bi prekidalo veze. Podržava dva načina rada:

| Način | Kada | Ko šalje komandu uređaju |
|---|---|---|
| Preko postojećeg sistema SCADA | Početak, tamo gde SCADA već radi | Postojeći sistem, na naš zahtev ili samo na zahtev njegovog dispečera |
| Neposredno, IEC 60870-5-104 | Oblasti i stanice bez postojećeg sistema | Naš čvor oblasti |

**Predlog je da se počne preko postojećeg sistema, i to samo čitanjem.** Isti aparat nikada ne sme da ima dva gospodara. Za svaki uređaj se u modelu upisuje ko njime upravlja.

### Zajedničke službe

Jedna aplikacija sa odvojenim celinama, u dva primerka iza raspodele opterećenja:

- **Prekidi i prijave (OMS):** evidencija, pokazatelji SAIDI i SAIFI za celu distribuciju.
- **Radni nalozi i ekipe (WOM).** Zabrane i dozvole za rad i dalje potvrđuje čvor oblasti.
- **Oprema i održavanje.** Dugi poslovi idu u pozadinu, spiskovi se čitaju po stranama.
- **Model mreže:** verzije, provera i puštanje u rad po oblasti.
- **Korisnici:** prijava preko sistema distribucije (Active Directory ili drugi OpenID Connect izvor), prava po oblasti, predaja smene.

### Ekrani

Blazor ostaje. Ekrani dispečera rade na serverima oblasti, da bi radili i bez centra, ali kao zaseban proces koji se čvoru obraća preko gRPC. Centar ima pregled cele mreže, bez komandi. Čvor šalje samo promene. Crtež mreže se čuva u pregledaču, a detalji se učitavaju za vidljivi deo.

### Baza

PostgreSQL zamenjuje SQLite, sa stalnom kopijom na drugoj lokaciji. Svaka oblast ima svoju bazu stanja uz čvor, a zajedničke službe svoju centralnu bazu. Tako oblast radi i bez veze sa centrom.

| Podaci | Gde su | Čuvanje |
|---|---|---|
| Položaji, zabrane, planovi | Baza oblasti | Trajno, uz istoriju promena |
| Dnevnik komandi i događaja | Baza oblasti, kopija u centru | Rok određuje distribucija. Zapis se ne menja |
| Merenja | Baza oblasti, po mesecima | Puna rezolucija ograničeno vreme, zatim proseci |
| Prekidi, nalozi, oprema | Centralna baza | Trajno |
| Lični podaci iz prijava | Centralna baza | Brisanje po isteku dogovorenog roka |

Primer obima merenja: ako 10% stanica ima daljinski nadzor sa po 20 signala, to je oko 74.500 signala. Uz zapis na 15 minuta to je oko 7,2 miliona redova dnevno. PostgreSQL to podnosi uz podelu tabele po mesecima. Procenat i broj signala su pretpostavke, stvarne treba dobiti od distribucije.

### Razmena između oblasti i centra

Čvor oblasti događaj upisuje u svoju bazu zajedno sa promenom, a poseban proces ga zatim šalje centru dok ne dobije potvrdu. Posle prekida veze događaji stižu redom i nijedan se ne gubi. Poseban sistem za poruke za početak nije potreban.

Tako je i izgrađeno u drugoj fazi. Oblast na 2 s šalje centru kratko stanje i nove zapise preko HTTPS, sa ključem oblasti. Centar u odgovoru vraća do kog zapisa je sve sačuvao i naloge korisnika te oblasti. Veza ide samo od oblasti ka centru, pa centar nema put do opreme. Odstupanje od ovog predloga: ekrani dispečera rade u istom procesu kao čvor, bez gRPC. Prekidi, nalozi i oprema ostaju u bazi oblasti, a centar od osme faze dobija njihove kopije (vidi Pregled cele distribucije).

## Put jedne komande

![Put jedne komande od dispečera do uređaja i nazad](slike/komanda.svg)

*Upis pre slanja daje trag i kada server padne usred komande.*

1. Dispečer bira aparat i potvrđuje manipulaciju.
2. Čvor proverava ulogu, oblast, brave, zabrane i da li aparat već koristi neki plan.
3. Namera se upisuje u bazu oblasti i na rezervnu lokaciju. Bez tog upisa komanda se ne šalje.
4. Komanda ide opremi jednom: prvo izbor aparata, zatim izvršenje.
5. Položaj na šemi se menja tek kada ga oprema javi.
6. Ako potvrda ne stigne, ishod je „nepoznat“. Odluku donosi dispečer, sistem ne ponavlja komandu.

Koraci 4, 5 i 6 već danas rade ovako, a od prve faze i upis pre slanja u koraku 3. Od četvrte faze taj upis proverava i da li čvor još ima pravo na upravljanje. Od sedamnaeste faze upis stiže i na drugu lokaciju, ali komanda ne čeka da tamo stigne. Da li treba da čeka, odlučuje distribucija (vidi Druga lokacija). Provera oblasti u koraku 2 tek treba da se uradi.

## Rad bez prekida

Aktivni čvor drži vremenski ograničeno pravo na upravljanje, koje stalno obnavlja u bazi oblasti. Uz svako pravo ide broj koji samo raste. Upis komande pre slanja proverava taj broj u istoj transakciji, pa čvor koji je izgubio pravo ne može da pošalje komandu ni ako toga još nije svestan. Isto važi za čuvanje stanja.

| Kvar | Šta se dešava | Cilj |
|---|---|---|
| Pad aktivnog čvora | Rezervni preuzima stanje iz baze i ponovo čita položaje sa opreme | Manje od 60 s |
| Komanda u toku pri padu | Ishod je „nepoznat“ dok oprema ne javi položaj. Plan staje | Nema ponavljanja |
| Pad ekrana | Dispečer se prijavljuje na drugi server oblasti, čvor radi dalje | Manje od 30 s |
| Prekid veze sa centrom | Oblast upravlja dalje. Nalozi i oprema se vide po poslednjem stanju | Bez prekida upravljanja |
| Pad baze oblasti | Nove komande se odbijaju dok kopija ne preuzme. Nadzor radi | Manje od 60 s |
| Gubitak cele lokacije | Druga lokacija preuzima, uz odluku dežurnog | Manje od 15 min |
| Prekid veze sa stanicom | Položaji postaju nepouzdani, komande se odbijaju | Odmah |

Ciljevi su predlog. Pad aktivnog čvora izmeren je u prvom delu četvrte faze, na jednom računaru: 16,0 s, od toga 15 s roka prava na upravljanje. Gubitak lokacije izmeren je u prvom delu sedamnaeste faze, takođe na jednom računaru: 31 s. Ostali prelazi još nisu mereni.

Za automatski izbor aktivnog čvora nisu dovoljne dve lokacije. Potreban je i treći glas, makar mali server na trećem mestu. Bez njega prelazak odobrava dežurni. Tako je i urađeno: server na drugoj lokaciji čeka da dežurni na njegovoj strani upiše ime i ključ, a odobrenje ide u dnevnik. Od sedamnaeste faze postoji i treći glas (vidi Druga lokacija).

## Model mreže

![Današnji i ciljni model mreže](slike/mreza.svg)

*Kružići su transformatori, kvadratići aparati na izvodu.*

Slika pokazuje model pre treće faze, kada je poznavao jedan napon i napojnu stanicu kao izvor. Ciljni model ima:

- **Naponske nivoe** 110, 35, 20, 10 i 0,4 kV i transformatore kao elemente mreže.
- **Sabirnice sa sekcijama i spojnim poljima**, umesto jedne tačke po stanici.
- **Proračun mreže sa petljama** za 110 i 35 kV. Postojeći proračun ostaje za radijalne izvode 20 i 10 kV, jer je brz.
- **Vezu kupca sa stanicom** i izvodom 0,4 kV preko mernog mesta. Mreža 0,4 kV se ne crta, ali se zna koju stanicu i koji izvod prekid pogađa. Ovo je urađeno u dvanaestoj fazi.
- **Vlasništvo:** svaki element pripada tačno jednoj oblasti. Aparat na granici vodi jedna oblast, a druga vidi njegov položaj i opterećenje. Prespajanje preko granice odobravaju oba dispečera.

Verzija modela ide kroz četiri stanja: uvezena, proverena, odobrena, u radu. Pušta se po oblasti. Pravilo da zabrana ne sme da nestane zbog datoteke ostaje. Kako to danas radi, piše u poglavlju „Izmene mreže“.

Uvoz iz geografskog sistema (GIS) ili iz drugog sistema za upravljanje ide preko formata CIM, ako ga distribucija izvozi, ili preko dogovorenih tabela. Čitanje i pisanje CIM-a su urađeni i opisani niže, u delu „Razmena u formatu CIM“. Excel ostaje za ručne ispravke i za dopunu onoga čega u izvozu nema.

### Urađeno u prvom delu treće faze

- **Mreža 110 i 35 kV** kao poseban model: sabirnice, vodovi, transformatori sa regulacijom pod opterećenjem, spojna polja i tačke preuzimanja iz prenosne mreže. Proračun dozvoljava petlje. Radi sa čvornim naponima i retkom LU razgradnjom matrice, koja se ponovo pravi samo kada se promeni uklopno stanje ili položaj regulacije.
- **Spajanje sa srednjim naponom** preko napojnih TS. Potrošnja napojne TS je opterećenje mreže 110 i 35 kV, a napon VN sabirnice ulazi u proračun izvoda. Dva proračuna se ponavljaju dok se ne slože, najviše tri puta po ciklusu.
- **Više srednjih napona:** svaka napojna TS ima svoj napon, 10 ili 20 kV, a stanice ga preuzimaju. Brave ne dozvoljavaju da se spoje mreže različitog napona.
- **Sekcije sabirnica i spojna polja** u napojnim TS. Sekcija bez napajanja iz mreže 110 i 35 kV dobija napon preko spojnog polja, a paralelan rad dva transformatora brave odbijaju.
- **Uvoz iz Excela** sa pet novih listova koji nisu obavezni, provera opsega i veza, i proračun pri proveri.
- **Strana Napojna mreža** sa komandama, alarmima, prekidima pri ispadu napojne TS i čuvanjem položaja posle ponovnog pokretanja i nove verzije mreže.

### Razmena u formatu CIM

CIM je međunarodni standard za opis elektroenergetske mreže. Sistem čita dve njegove primene: CGMES (IEC 61970-600), kojim razmenjuju modele operatori prenosnih sistema, i CIM za distribuciju (IEC 61968-13). Piše CGMES 3.0.

- **Čitanje više datoteka odjednom.** Oprema, stanje, veze i koordinate mogu da budu razdvojeni, spakovani ili ne. Verzija CIM-a i merne jedinice prepoznaju se iz datoteke i pokazuju korisniku.
- **Od polja do deonice.** CIM opisuje svaki rastavljač, prekidač i tačku između njih, a ovaj model jedan aparat na svakom kraju deonice. Sistem nalazi sabirnice, aparate jednog polja svodi na jedan i nabraja šta je izostavio.
- **Ništa se ne podrazumeva bez upozorenja.** Upozorenje postoji kada nije upisano osnovno stanje aparata, kada se ne zna šta je daljinski upravljano, kada je potrošnja zabeležena u jednom trenutku umesto vršne, i kada bi rastavljač ili osigurač bio predložen za prekidanje struje opterećenja.
- **Dopuna u Excelu.** Kada u izvozu nešto nedostaje, na primer dozvoljena struja, sve pročitano se preuzima kao Excel, dopuni i uveze.
- **Isti put do rada.** I mreža iz CIM-a je samo nova verzija, koju pre puštanja u rad odobrava drugi korisnik.
- **Izvoz.** Mreža u radu i svaka verzija preuzimaju se kao CIM. Isti element uvek ima istu oznaku, pa drugi sistem može da prati izmene. Ono čega u CGMES-u nema, kao što su broj potrošača, vrsta kabla i podešenja zaštite, ide u posebnu datoteku.

Provere na mrežama koje su nam bile dostupne:

| Provera | Rezultat |
|---|---|
| Naša mreža izvezena u CIM i ponovo uvezena, šest izmišljenih mreža | Nema razlike, osim rasporeda crtane šeme i vrste potrošnje u čvorištima bez potrošača |
| Osam javnih primera (CGMES 2.4.15, CGMES 3.0, CIM 17) | Svi pročitani. Pet sadrži mrežu srednjeg napona sa napojnom TS, a tri ne, i to je rečeno u poruci |
| SimBench, mreža od 380 do 20 kV | Posle isključenja spojnog polja između dva transformatora uvezena, sa 8 izvoda, 93 stanice i čvorišta i 108 sabirnica od 110 kV naviše |
| CIGRE, 14 čvorova 20 kV, prema naponima upisanim u istom primeru, uz isti napon na napojnim TS i dodat prekidač na početku izvoda | Najveća razlika napona 0,34%. Naš proračun izvoda ne računa kapacitivnost kablova, a primer je ima |
| Izmišljena mreža od 37.117 stanica, na prenosnom računaru | Izvoz 24 s i 51 MB, uvoz 27 s i oko 940 MB memorije |

Nijedan od pet primera ne ulazi u rad bez ispravki. U dva dva transformatora rade paralelno, dva nemaju aparate jer su napravljeni za proračune, a jedan nema stanice i deonice srednjeg napona. Slično treba očekivati i od prvog stvarnog izvoza.

Izvoz je napisan po standardu i proveren našim čitanjem, ali nije proveren nezavisnim programom za proveru CGMES-a niti uvezen u drugi sistem.

Još nisu podržani: transformator sa tri povezana namotaja, datoteka koja sadrži samo razlike, izvodi 0,4 kV, uklopna stanja različita po sezoni i čuvanje oznaka (mRID) iz tuđe datoteke.

### Šta ostaje u trećoj fazi

- Uvoz stvarne oblasti i poređenje proračuna sa merenjima. To je uslov za završetak faze i traži podatke distribucije.
- Uvoz stvarnog izvoza iz GIS-a ili postojećeg sistema. CIM je podržan i isproban na javnim primerima, ali svaki sistem ga izvozi malo drugačije, pa je za usklađivanje potreban izvoz jedne oblasti.
- Vlasništvo i granice oblasti, sa aparatom na granici koji vodi jedna oblast.
- Aparati 110 i 35 kV u spisku signala SCADA i na šemi dodati su u dvadeset prvoj fazi. Ostaje proba na stvarnoj opremi.

## Bezbednost

Podela prati IEC 62443: upravljačka zona, zona za razmenu i poslovna zona.

- Veze se otvaraju samo iz upravljačke zone prema zoni za razmenu, nikada obrnuto.
- Kontakt centar, kancelarija i ekipe na terenu rade preko zone za razmenu i ne mogu da pošalju komandu.
- IEC 104 nema šifrovanje ni prijavu. Veza do stanica ide kroz zatvorenu mrežu ili VPN, a IEC 62351 se dodaje gde ga uređaji podržavaju.
- Prijava dispečera u dva koraka (urađeno). Ako centralna prijava ne radi, oblast ima zapečaćene rezervne naloge.
- Dnevnik komandi se šalje i na poseban server koji administrator sistema ne može da menja.
- Nezavisno bezbednosno ispitivanje pre prve stvarne komande.

### Urađeno u prvom delu četvrte faze

- **Par servera po oblasti.** Pravo na upravljanje je red u bazi oblasti sa rokom od 15 s i brojem koji samo raste. Rezervni server čeka bez učitavanja i prikazuje ko upravlja. Kada pravo istekne, preuzima ga, učitava stanje i ponovo čita položaje sa opreme. Ključevi prijave su u bazi, pa dispečer ostaje prijavljen.
- **Bez dvostruke komande.** Upis komande i čuvanje stanja proveravaju pravo u istoj transakciji. Test sa simulatorom opreme gasi server dok je komanda na putu: oprema je primila tačno jednu komandu, a novi server je označio kao nepotvrđenu.
- **Dve lokacije.** Server na drugoj lokaciji ne preuzima sam, već uz odobrenje dežurnog.
- **Prijava u dva koraka** sa kodom sa telefona (TOTP) za dispečera i administratora, sa rezervnim kodovima i poništavanjem za izgubljen telefon.
- **Mreže za komande.** Komanda prolazi samo sa stranice otvorene iz navedenih mreža. Ekrani se vide i odatle.
- **Pečat dnevnika.** Svaki zapis nosi kod izveden iz prethodnog, sa ključem koji se ne čuva u bazi. Baza odbija izmenu i brisanje zapisa, a provera pokazuje prvi zapis koji ne odgovara.

### Šta ostaje u četvrtoj fazi

- Proba druge lokacije na odvojenim serverima. Praćenje kopije, prelazak i treći glas urađeni su u sedamnaestoj fazi.
- Slanje dnevnika na poseban server koji administrator sistema ne može da menja. Tek tada se vidi i brisanje poslednjih zapisa.
- Zapečaćeni rezervni nalozi za slučaj da centralna prijava ne radi.
- Podela mreže na zone, VPN do stanica i IEC 62351. To su poslovi mreže i opreme, ne aplikacije.
- Rezervna veza sa opremom: rezervni server otvara vezu tek kada preuzme, pa uređaj mora da primi novu vezu dok je stara možda još otvorena. Treba proveriti sa stvarnim uređajem.
- Nezavisno bezbednosno ispitivanje.

Obaveze operatora ključne infrastrukture po srpskim propisima treba potvrditi sa pravnom službom distribucije. Ovaj dokument ih ne tumači.

## Probni rad

Pre prve stvarne komande jedna oblast radi pored postojećeg sistema i samo prati opremu. Uslov za prelazak na upravljanje je dogovoreni broj dana bez neslaganja položaja.

### Urađeno u prvom delu pete faze

Bez pristupa postojećem sistemu urađen je deo koji od njega ne zavisi. Sve je isprobano sa simulatorom opreme.

- **Rad samo nadzorom.** Podešavanje servera `Scada:ReadOnly` zabranjuje komande na tri mesta: upravljanje ne može da se uključi, sesija odbija komandu, a veza sa opremom je ne šalje ni kada je dobije direktno. Nijedna strana ne može da ga isključi.
- **Poređenje položaja** sa izvozom iz postojećeg sistema, u Excelu ili CSV-u. Ručni aparati preuzimaju položaj odande. Aparat sa signalom koji se ne slaže je neslaganje, osim ako je oprema javila promenu posle izvoza. Aparat koji postoji samo u postojećem sistemu je greška modela.
- **Merenja protiv položaja.** Struja ili snaga tamo gde po položajima nema napona i napon koji ne odgovara položajima beleže se kada se vide dva puta zaredom.
- **Evidencija probnog rada.** Dispečer svako neslaganje objašnjava uzrokom. Greška ovog sistema, modela ili spiska signala vraća brojanje na početak, a greška postojećeg sistema ili opreme ne. Računaju se celi dani sa bar jednim poređenjem. Izveštaj za prijem je Excel.

### Šta ostaje u petoj fazi

- Čitanje stanja direktno iz postojećeg sistema, umesto izvoza u datoteku. Način zavisi od sistema koji distribucija koristi (ICCP, OPC UA, baza ili izvoz).
- Dogovor sa distribucijom o broju dana, učestalosti poređenja i ko objašnjava neslaganja.
- Sam probni rad na jednoj stvarnoj oblasti, sa stvarnim modelom mreže i spiskom signala.

## Upravljanje i širenje

Prve stvarne komande idu u jednoj oblasti, posle uspešnog probnog rada. Zatim se oprema preuzima aparat po aparat, a oblasti jedna po jedna. Uslov za završetak je prijem distribucije za svaku oblast.

### Urađeno u prvom delu šeste faze

Urađeno je i isprobano sa simulatorom opreme. Pravila važe za pravu opremu, a za obuku mogu da se uključe i u probi.

- **Upravljanje posle probnog rada.** Server ne dozvoljava upravljanje pravom opremom dok poslednji probni rad nije završen sa ispunjenim uslovom.
- **Puštanje u rad tačka po tačka.** Svaki aparat sa komandom ispituje se u oba smera, dok ekipa na mestu gleda da li se pomera. Pre slanja se vidi koliko potrošača ostaje bez napona. Do puštanja u rad aparat rukuju ekipe, i u planovima FLISR. Ispitivanje važi dok se ne promeni ožičenje u spisku signala.
- **Prijem oblasti.** Upisuje se kada su svi aparati pušteni u rad. Tek posle njega FLISR može da radi automatski. Zapisnik sa svim ispitivanjima je Excel.
- **Pregled u centru.** Za svaku oblast se vidi da li je u probnom radu, koliko je aparata pušteno u rad i da li je primljena.
- **Povlačenje.** Aparat se vraća u ispitivanje, a prijem se poništava. Sve što zavisi od toga staje odmah: upravljanje, automatski FLISR i planovi.

### Šta ostaje u šestoj fazi

- Prva stvarna komanda i ispitivanje sa pravim uređajem i ekipom, posle nezavisnog bezbednosnog ispitivanja iz četvrte faze.
- Prijem prve oblasti, pa redom ostalih. Svaka prolazi probni rad, puštanje u rad i prijem.
- Dogovor sa distribucijom o tome ko ispituje, ko potpisuje zapisnik i kada se ispitivanje ponavlja.

## Veze sa drugim sistemima

| Sistem | Šta razmenjujemo | Smer | Prednost |
|---|---|---|---|
| Postojeća SCADA | Položaji, merenja, kasnije komande | Oba | Prvo |
| GIS | Model mreže i koordinate | Ka nama | Prvo |
| Obračun i merna mesta | Kupac, merno mesto, stanica | Ka nama | Prvo |
| Pametna brojila | Nestanak i povratak napona, opterećenje | Ka nama | Drugo |
| Kontakt centar | Prijave i obaveštenja o prekidu | Oba | Drugo |
| Poslovni sistem i magacin | Nalozi, materijal, osnovna sredstva | Oba | Treće |
| Operator prenosnog sistema | Stanje na granici 110 kV | Oba | Treće |

Svaka veza je zaseban dodatak. Ako ona padne, sistem radi dalje sa poslednjim podacima i to jasno prikazuje.

### Urađeno u prvom delu sedme faze

Urađene su veze sa prednošću „Prvo“ i „Drugo“ koje ne zavise od izgleda stvarnog sistema. Isprobane su samo testovima.

- **Ključ za svaki sistem.** Administrator upisuje sistem i dobija ključ koji važi samo za njegovu vrstu podataka. Čuva se samo otisak ključa.
- **Merna mesta iz obračuna.** Spisak sa brojem mernog mesta i stanicom, bez ličnih podataka, stiže pozivom ili iz Excela. Strana Veze poredi broj mernih mesta sa brojem potrošača u modelu mreže.
- **Pametna brojila.** Nestanak i povratak napona po mernom mestu. Tri brojila bez napona u stanici sa naponom ukazuju na kvar u niskom naponu. Više stanica istog izvoda ukazuje na aparat čiji položaj treba proveriti. Brojila koja ostanu bez napona posle kraja prekida prikazuju se na prekidu.
- **Kontakt centar.** Upisuje prijave po mernom mestu i dobija odgovor za potrošača. Pita za napajanje mernog mesta, prekide u toku i najave planiranih radova. Najava sa programom šalje se tek kada je isključenje odobreno.
- **Stanje veza.** Za svaki sistem se vidi kada se poslednji put javio i poslednja greška. Sistem koji ćuti duže od dogovorenog označen je, a ovaj radi dalje sa poslednjim podacima.

### Šta ostaje u sedmoj fazi

- Usklađivanje oblika podataka sa stvarnim sistemima obračuna, brojila i kontakt centra. Možda i prevodilac za njihov oblik.
- Model mreže iz GIS-a, koji čeka stvarni izvoz (faza 3).
- Poslovni sistem i magacin, i operator prenosnog sistema (prednost „Treće“).
- Rok čuvanja događaja brojila i ličnih podataka iz prijava treba utvrditi sa distribucijom. Sistem od trinaeste faze briše po roku koji administrator upiše.
- Veze idu kroz zonu za razmenu. Mreža između zona se podešava van aplikacije.

## Pregled cele distribucije

Uprava distribucije gleda pokazatelje pouzdanosti za celu firmu, a ne po oblasti. Zato centar mora da ima prekide, naloge i stanje opreme svih oblasti. Izvor ostaje oblast: ona radi i kada centar ne odgovara, a centar čuva samo kopije za pregled i izveštaje.

### Urađeno u prvom delu osme faze

Faza nije bila u prvom planu. Prenos u centar ostao je iz druge faze, a urađen je sada jer ga traže zajedničke službe (OMS i WOM za celu distribuciju).

- **Kopije prekida i naloga.** Oblast uz redovno javljanje šalje prekide i naloge koji su se promenili, najviše 200 odjednom. Pamti šta je centar potvrdio, pa ne šalje dvaput isto. Jednom dnevno šalje ponovo sve iz poslednjih 400 dana, za slučaj da je centar nešto izgubio. Posle prekida veze promene stižu same.
- **Bez ličnih podataka i opisa.** Prekid ide sa stanicama i brojem potrošača, bez napomena i prijava. Nalog ide sa nazivom, ekipom i rokovima, bez opisa posla.
- **Pouzdanost za celu distribuciju.** Strana Prekidi u centru daje SAIDI, SAIFI, CAIDI, MAIFI i neisporučenu energiju po oblasti i zbirno, za izabrani period, i Excel izveštaj. Svaka oblast računa sa svojim brojem potrošača i svojim vremenom. Prikazuje se samo ono što pripada režimu u kome oblast sada radi, a centar upozori kada oblasti rade u različitim režimima.
- **Otvoreni nalozi svih oblasti** sa brojem zakasnelih, hitnih i onih bez ekipe, po oblasti.
- **Oprema po oblasti.** Pregled oblasti prikazuje koliko opreme radi, koliko je u lošem stanju ili sa visokim rizikom i koliko periodičnih poslova kasni.
- **Prava.** Korisnik sa pravom „Samo oblasti“ vidi samo prekide i naloge svojih oblasti. Veze sa spiskova vode na ekrane oblasti.

### Šta ostaje u osmoj fazi

- Ceo spisak opreme u centru, sa pretragom po tipu i proizvođaču za nabavku. Sada centar ima samo zbirove.
- Ekipe svih oblasti na jednom mestu i pomoć susednoj oblasti pri velikom nevremenu.
- Izveštaji za regulatora u obliku koji on traži, kada ga distribucija dostavi.
- Rok čuvanja kopija u centru.

## Ekipe na terenu

Do devete faze je sve sa terena upisivao dispečer, po telefonu. Sada ekipa to radi sama, a dispečer odlučuje o dozvoli za rad.

### Urađeno u prvom delu devete faze

- **Posebna uloga.** Korisnik sa ulogom Ekipa vezan je za jednu ekipu. Vidi samo njene naloge. Šema mreže, spiskovi i izveštaji su mu zatvoreni, kao i sve što se ubuduće doda, dok se izričito ne dozvoli.
- **Nalog na telefonu.** Ekipa javlja da je krenula i da je na mestu, potvrđuje korake, upisuje materijal, sate, beleške i uzrok kvara, i šalje slike. Brojeve potrošača koji su prijavili kvar vidi samo dok nalog traje.
- **Dozvola za rad ostaje kod dispečera.** Ekipa je traži, a dispečer je izdaje tek kada je mesto rada odvojeno, bez napona i pod zabranom. Ekipa ne može da pomeri aparat ni da ukine zabranu.
- **Stanje mesta rada na ekranu.** Telefon ga proverava na 10 s. Ako mesto rada više nije bezbedno, ekran poziva ekipu da ga odmah napusti. Kada veze nema 25 s, ekran kaže da se stanje ne zna i da treba pozvati dispečera.
- **Loša veza.** Uneti tekst ostaje u telefonu dok server ne potvrdi upis. Ista radnja poslata dvaput upisuje se jednom. Ništa se ne šalje kasnije samo od sebe, jer bi potvrda o bezbednosti mogla da stigne kada više ne važi.
- **Uzrok kvara** koji ekipa nađe prelazi u prekid samo ako ga dispečer nije već upisao.

### Šta ostaje u devetoj fazi

- Pristup sa mobilne mreže preko zone za razmenu, sa HTTPS-om iz trinaeste faze. Sada je proveren samo na istom računaru.
- Probe na stvarnim telefonima i sa stvarnom ekipom.
- Obaveštenje na zaključanom telefonu. Sada upozorenje radi samo dok je strana otvorena, pa ne zamenjuje poziv dispečera.
- Rad potpuno bez veze, na primer u podrumskoj stanici.
- Položaj ekipe na karti i magacin materijala.

## Izmene mreže

Pogrešna datoteka menja sliku po kojoj dispečer radi: ko se odakle napaja, koji je aparat daljinski i koliko vod sme da se optereti. Do desete faze je uvezena mreža važila čim je administrator potvrdi.

### Urađeno u prvom delu desete faze

- **Četiri koraka.** Administrator uvozi verziju, pregleda razlike i piše zašto se mreža menja. Dispečer ili drugi administrator je odobrava. Tek tada se pušta u rad. Onaj ko je verziju uvezao ili poslao ne može da je odobri.
- **Poređenje po elementima.** Navedeno je šta je novo, uklonjeno i izmenjeno, sa starom i novom vrednošću. Izmene važne za rad su prve: veze, osnovno stanje, daljinsko upravljanje i granice opterećenja. Uz njih stoje zbirovi, najveće opterećenje i najniži napon obe mreže, a sve izmene mogu da se preuzmu u Excelu.
- **Zapisi koji gube svoj element.** Oprema, nezavršeni nalozi i merna mesta čijeg elementa nema u novoj verziji navedeni su pre odobrenja.
- **Odobrenje važi za tačno određenu razliku.** Uvezen sadržaj se više ne menja. Ako se u međuvremenu pusti druga mreža, verzija mora ponovo na odobravanje.
- **Povratak prethodne mreže** ne čeka odobrenje. Zabrane i položaji se i tada prenose, a povratak se odbija ako bi neka zabrana nestala.
- **Trag.** Ko je uvezao, poslao, vratio, odobrio i pustio verziju, kada i zašto, ostaje uz verziju i u dnevniku.

### Šta ostaje u desetoj fazi

- Proba na stvarnim izmenama jedne oblasti i dogovor sa distribucijom ko odobrava koju vrstu izmene.
- Prikaz nove verzije na šemi pre puštanja u rad.
- Odobravanje dela izmena. Sada se verzija odobrava ili vraća cela.
- Pregled verzija svih oblasti u centru i odobrenje obe oblasti kada se menja aparat na granici.

## Obnova posle kvara

Do jedanaeste faze plan je umeo da uradi najviše jedno prebacivanje opterećenja po delu mreže i računao je sa nazivnim naponom mreže 110 i 35 kV. Kada su rezerve skoro pune, zbog prvog su neke stanice čekale popravku bez potrebe. Zbog drugog je plan mogao da računa na napon kog nema.

### Urađeno u prvom delu jedanaeste faze

- **Do tri prebacivanja zaredom.** Ako je rezervni izvod pun, planer prvo prebaci deo njegovog opterećenja na susedni. Ako je i taj pun, rasterećuje prvo njega. Sve ide daljinskim aparatima.
- **Niko ne gubi napon trajno zbog drugih.** Stanice koje se prebacuju ostaju kratko bez napona, a plan navodi koliko je to potrošača.
- **Stvaran napon i mreža 110 i 35 kV.** Plan računa sa naponom koji napojna stanica dobija i sa stvarnim položajem regulatora. Odbija prebacivanje koje bi preopteretilo vod ili transformator iznad nje.
- **Deo koji je ostao iza već napojene stanice** više se ne zaboravlja. Raniji plan za njega nije pravio novi predlog.
- **Povratak u osnovno stanje ne preopterećuje rezervu.** Raniji redosled je pri povećanom opterećenju na trenutak terao i do 147% kroz jedan izvod. Ekipa je na mestu pre svakog isključenja posle kog treba nešto ručno da uključi.

Na maloj mreži, za sva 33 moguća kvara i šest nivoa opterećenja od 100 do 160%, automatski plan je upoređen sa svim mogućim položajima daljinskih aparata. Svaki put je ostavio bez napona isti broj potrošača kao najbolji mogući. To poređenje ne računa rešenja koja bi nekome ko ima napon trajno oduzela napon.

Koliko se dobija zavisi od toga koliko su rezerve pune. Zbir potrošača bez napona posle svih manipulacija, za isti spisak kvarova:

| Mreža | Opterećenje | Raniji planer | Sadašnji planer |
|---|---|---|---|
| 33 kvara, mala mreža | uobičajeno | 601 | 601 |
| 33 kvara, mala mreža | 20% veće | 1.132 | 994 |
| 13 kvarova, 1.200 stanica | uobičajeno | 1.443 | 1.443 |
| 13 kvarova, 1.200 stanica | 20% veće | 8.455 | 7.030 |

Pri 30% većem opterećenju na mreži od 1.200 stanica novi planer ostavlja nešto više potrošača bez napona: 23.411 umesto 22.721. Razlika dolazi od toga što sada poštuje stvaran napon iznad napojnih stanica. Kada se taj deo mreže izostavi, oba planera daju isti broj.

Na mreži od 37.000 stanica, sa 100 kvarova zadatih u nekoliko sekundi, svi planovi su bili gotovi za 12 s, a pri 20% većem opterećenju za 35 s. Odobravanje plana trajalo je najviše 0,26 s. Pojedinačan plan na mreži od 1.200 stanica sa skoro punim rezervama računa se do 0,9 s, što je sporije nego ranije (0,5 s), ali se računa uporedo sa komandama.

### Šta ostaje u jedanaestoj fazi

- Proba na stvarnoj mreži, gde se vidi koliko su rezerve zaista pune.
- Predlog za rasterećenje i kada nema kvara, na primer kada opterećenje poraste dok traje popravka.
- Manipulacije u mreži 110 i 35 kV kao deo plana.

## Niski napon i potrošači

Kvar u niskom naponu ne vidi se iz mreže srednjeg napona, pa se za njega saznaje iz prijava i brojila. Do dvanaeste faze takav prekid je pripadao celoj stanici, a dispečer ju je birao sam. Potrošač se brojao dvaput ako bi za to vreme i cela stanica ostala bez napona.

### Urađeno u prvom delu dvanaeste faze

- **Izvodi 0,4 kV u modelu mreže.** Stižu sa uvozom mreže, sa nazivom i osiguračem. Pri odobravanju nove verzije vide se kao i ostale izmene.
- **Merno mesto zna svoj izvod.** Podatak stiže iz obračuna i nije obavezan. Strana Veze pokazuje koliko mernih mesta ga ima, a pri prijemu spiska navode se izvodi kojih nema u mreži.
- **Prijava sama nalazi mesto.** Dispečer ili kontakt centar upiše broj mernog mesta sa računa, a sistem nađe stanicu, izvod i prekid u toku. Potrošač sa drugog izvoda iste stanice ne dobija pogrešan odgovor.
- **Prekid za jedan izvod.** Kada se skupe tri prijave ili tri brojila bez napona, sistem predlaže izvod i broj potrošača. U podacima stanice vidi se stanje svakog izvoda.
- **Svaki potrošač se broji jednom.** Ako je istovremeno pogođen kvarom u niskom naponu i prekidom cele stanice, pripada prekidu koji je počeo prvi. Isto računaju oblast, izveštaj u Excelu i centar.

Brojanje je provereno na 300 slučajno napravljenih primera, poređenjem sa praćenjem svakog potrošača posebno. Na izmišljenoj mreži od 1.257 stanica sa oko 300.000 mernih mesta zamena celog spiska traje oko 13 s na bazi PostgreSQL, a pregled brojila po stanicama oko 0,25 s.

### Šta ostaje u dvanaestoj fazi

- Proba sa stvarnim spiskom mernih mesta. Korist zavisi od toga koliko je podatak o stanici i izvodu tačan.
- Vodovi, šema i merenja u mreži 0,4 kV. Zato nema proračuna ni neisporučene energije za prekide u niskom naponu.
- Prespajanje između izvoda 0,4 kV. Dok ga sistem ne vodi, potrošač ostaje upisan na svom redovnom izvodu.

## Priprema za stvarni rad

Do trinaeste faze baza nije imala rezervnu kopiju, pristup preko mreže nije bio zaštićen, a podaci o ljudima su se čuvali bez roka. Sa tim sistem ne može kod distribucije ni na probu.

### Urađeno u prvom delu trinaeste faze

- **Rezervna kopija koja je stvarno isprobana.** Pravi se jednom dnevno, dok sistem radi. Od svake kopije odmah se pravi probna baza i poredi sa zapisanim, pa se tek onda kopija računa kao dobra.
- **Kopija pre nove verzije.** Program je pravi pre nego što promeni bazu. Ako kopija ne uspe, baza ostaje kakva jeste.
- **Vraćanje bez brisanja.** Postojeća baza se nikada ne prepisuje. Posle vraćanja je upravljanje opremom isključeno, a svi vide da zabrane i dozvole treba proveriti.
- **Rokovi čuvanja.** Administrator ih upisuje za lične podatke iz prijava, događaje brojila i slike sa terena. Pre brisanja vidi broj zapisa. Dnevnik se ne briše.
- **HTTPS kao obaveza.** Strane bez zaštite prelaze na zaštićenu adresu, a drugi sistemi se odbijaju. Server prati rok sertifikata i novi preuzima bez prekida rada. Isto važi za rezervni server.
- **Jedna strana o stanju servera.** Kopija, prostor, sertifikat, prijava u dva koraka, ključ dnevnika, mreže za komande i rokovi. Ono što je hitno vidi se u navigaciji.

Na bazi PostgreSQL od 1,1 GB, sa tri miliona izmišljenih događaja brojila i 2.000 slika, kopija zajedno sa probom vraćanja trajala je oko 1 min 50 s i zauzela oko 680 MB. Mereno je dva puta, na prenosnom računaru. Dok proba traje, na serveru baze treba mesta za još jednu takvu bazu.

### Šta ostaje u trinaestoj fazi

- Stalna kopija baze na serverima distribucije. Dok je nema, uz kopiju jednom dnevno može da se izgubi rad od najviše jednog dana.
- Vraćanje na drugom serveru, sa ljudima koji će to raditi kod distribucije.
- Sertifikat koji izdaje distribucija i njegovo obnavljanje.
- Šifrovanje kopija. Dotle ih štiti samo pristup fascikli.
- Rokovi čuvanja po propisima, uz potvrdu lica za zaštitu podataka. Tekst koji dispečer sam upiše u nalog ne briše se po roku.

## Obuka dispečera

Veliki kvarovi su retki, pa dispečer najteže situacije upoznaje tek kada se dese. Vežba mu ih daje unapred, na mreži kojom stvarno upravlja.

### Urađeno u prvom delu četrnaeste faze

- **Posebna kopija mreže za svaku vežbu.** Koristi iste proračune, brave i planove kao stvarni rad. Nema vezu sa opremom i ne upisuje ništa u stvarni dnevnik, prekide i prijave.
- **Događaji koje zadaje instruktor.** Kvar, aparat koji ne izvršava komande, prekid veze sa stanicom, veće opterećenje i pozivi potrošača. Može da ih doda i usred vežbe.
- **Predlog vežbi iz same mreže.** Sistem nalazi kvarove posle kojih ima šta da se odluči i od njih pravi do pet vežbi. Za celu mrežu od 37.353 čvora to je trajalo 1,4 s.
- **Ocena koja može da se proveri.** Ista vežba računa se i bez ljudi, pa se polaznik poredi sa tim. Uz svaki deo ocene piše kako je dobijen. Ko ode ranije, ne prolazi bolje od onoga ko je posao završio.
- **Zaključak daje instruktor.** Sistem računa poene, a čovek odlučuje da li je vežba položena i piše komentar.
- **Dispečer u smeni ne vežba.** Dok prati stvarnu opremu, vežba ne može da počne.

Na istoj velikoj mreži jedan korak vežbe ubrzane 60 puta trajao je u proseku 10 ms, a računanje ocene 4 do 6 s, u pozadini. Mereno je na prenosnom računaru, sa jednom vežbom.

### Šta ostaje u četrnaestoj fazi

- Težine i granice ocene, usklađene sa instruktorima distribucije. Sadašnje su naš predlog.
- Posebna uloga instruktora. Sada je to administrator oblasti.
- Vežba iz stvarnog događaja, po zapisu iz dnevnika.
- Zajednička vežba za više ljudi, na primer dispečera i ekipe.
- Nalozi, niski napon i oprema u vežbi.

## Planirani radovi

Do petnaeste faze sistem je za nalog pokazivao samo koji aparati odvajaju mesto rada. Dispečer je redosled prebacivanja smišljao sam, a potrošači su najavljivani pre nego što je neko proverio da li isključenje može da se izvede.

### Urađeno u prvom delu petnaeste faze

- **Program isključenja za svaki nalog.** Delovi mreže iza mesta rada prvo se prebace na rezervni pravac, a tek onda se mesto rada odvoji. Redosled se proverava istim bravama i granicama kao svaka druga manipulacija, za opterećenje od početka do kraja radova.
- **Tačan spisak potrošača.** Program razdvaja one koji su bez napona do kraja radova od onih koji imaju samo kratak prekid. U primeru mreže isključenje stanice Z13 ostavlja bez napona njenih 120 potrošača, a preostalih 840 iza nje imaju prekid kraći od minuta.
- **Poređenje termina.** Za izabrani dan računa se svaki početak od 5 do 22 časa. Računaju se i drugi odobreni radovi u isto vreme.
- **Odobrava druga osoba.** Pri odobravanju se program računa ponovo. Ako se u međuvremenu promenio, vraća se na doradu.
- **Obaveštavanje potrošača.** Sistem upozorava kada se rok približi, a obaveštenje nije upisano. Kontakt centar dobija najavu tek kada je program odobren, sa posebnim spiskom kratkih prekida.
- **Izvršenje na dan radova.** Koraci se računaju iz stanja mreže u tom trenutku i čekaju odobrenje na šemi. Zabrane se postavljaju same posle poslednjeg koraka. Kada ih dispečer ukine, sistem predlaže povratak.
- **Produženje radova.** Pre upisa novog kraja proverava se da li mreža izdržava do tada. Ako ne izdržava, dispečer to mora izričito da potvrdi.

Na veštačkoj mreži od oko 1.200 stanica provereno je 50 nasumičnih mesta rada, stanica i deonica. Za svaki dobijeni program provereno je da svi koraci mogu da se izvedu, da je mesto rada odvojeno i da je spisak potrošača tačan. Na veštačkoj mreži od 39.004 čvora mereno je samo vreme: program je dobijen za svih 50 mesta, a najduži proračun trajao je 180 ms na prenosnom računaru.

### Šta ostaje u petnaestoj fazi

- Rok za obaveštavanje potrošača po pravilima distribucije. Sadašnjih 48 sati je naš predlog, a administrator može da ga promeni.
- Više naloga u jednom isključenju, da se ista stanica ne isključuje dva puta.
- Isključenje cele napojne TS i radovi u mreži 110 i 35 kV.
- Radovi u niskom naponu.
- Planirani radovi svih oblasti u centru.
- Samo slanje obaveštenja potrošačima. Sada sistem daje spisak, a šalje ga kontakt centar.

## Solarne elektrane

Do šesnaeste faze planovi su se računali kao da solarne proizvodnje nema. To je strožiji slučaj kada je potrošnja velika. Kada je potrošnja mala, a elektrana velika, energija ide u suprotnom smeru i može da preoptereti vod ili podigne napon baš na pravcu koji inače ima dovoljno mesta.

### Urađeno u prvom delu šesnaeste faze

- **Elektrane su deo modela mreže.** Uvoze se iz Excela sa stanicom, instalisanom i odobrenom snagom. Mali krovovi ostaju zbir po stanici, jer ih sistem ne vodi pojedinačno.
- **Druga provera svakog plana.** Pored najveće potrošnje proverava se i sunčan dan sa malom potrošnjom. Ako mreža ne može da primi svu proizvodnju, plan navodi koje elektrane i na koliko procenata treba ograničiti. U primeru mreže rad u stanici Z13 bi u junu doveo do 178% opterećenja, a sa obe elektrane na 55% ono je 98%.
- **Dogovor sa elektranom.** Pri radu sa opremom sistem ne šalje komandu elektrani. Javlja dispečeru šta treba da dogovori, a on upisuje dogovoreno. Posle povratka u osnovno stanje javlja da ograničenje više nije potrebno. U simulaciji to radi sam.
- **Bezbednost ekipe.** Za rad u stanici sa elektranom dozvola ne može da se izda dok elektrana nije upisana kao isključena. Ako merenje pokazuje da i dalje daje snagu, dozvola se odbija, a sistem javlja kritičan alarm.
- **Pregled naredna 4 sata i 24 sata.** Računa se vedro nebo i očekivana potrošnja, sa predlogom ograničenja ako se prelaze granice.
- **Provera nove elektrane.** Za izabranu stanicu i snagu računa se napon, promena napona i opterećenje za letnji dan, i najveća snaga koja još staje u granice.
- **Evidencija ograničenja.** Za svako ograničenje ostaju razlog, korisnik, trajanje i procena nepredate energije, sa izvozom u Excel.

Sve je provereno samo na izmišljenoj mreži i sa simulatorom opreme. Da je potrošnja po sunčanom danu mala 70% uobičajene i da se elektrana posle prekida vraća tek posle 5 minuta su naše pretpostavke, a ne podaci distribucije.

### Šta ostaje u šesnaestoj fazi

- Spisak elektrana distribucije, sa odobrenim snagama i uslovima iz ugovora o priključenju.
- Granice napona i dozvoljena promena napona po pravilima distribucije. Ponuđenih 105% i 2% su naš početni predlog.
- Prognoza oblačnosti. Bez nje sistem računa vedro nebo, pa je proizvodnja po oblačnom danu precenjena.
- Komanda elektrani i upravljanje reaktivnom snagom, ako ih ugovori dozvoljavaju.
- Doprinos elektrane struji kvara, njena zaštita i viši harmonici pri proveri nove elektrane. Dok toga nema, provera ne zamenjuje elaborat.
- Proizvodnja i ograničenja svih oblasti u centru.

## Druga lokacija

Od četvrte faze oblast ima rezervni server, ali oba rade na istoj bazi. Ako se izgubi zgrada u kojoj je baza, gubi se sve od poslednje noćne kopije. Druga lokacija zato ima i svoju bazu, koja stalno prati glavnu. Time nastaje nova opasnost: dve baze ne mogu jedna drugu da zaključaju, pa bi posle prekida veze obe lokacije mogle da upravljaju istom mrežom. Većina posla u ovoj fazi su pravila koja to sprečavaju.

### Urađeno u prvom delu sedamnaeste faze

- **Praćenje kopije.** Strana „Održavanje“ pokazuje da li se kopija javlja, koliko kasni, da li na drugoj lokaciji neki server čeka i da li treći glas radi.
- **Planirana predaja.** Administrator predaje upravljanje jednim dugmetom. Poslednji zapis je ponuda drugoj lokaciji, pa kopija koja je vidi sigurno ima i sve pre nje.
- **Preuzimanje posle gubitka lokacije.** Sa trećim glasom ide samo, posle 20 s tišine. Bez njega ga odobrava dežurni, imenom i ključem, posle 75 s. Kopija koja je kasnila više od 60 s nikada ne preuzima bez čoveka.
- **Treći glas** je mala baza na trećem mestu, koja zna samo koja lokacija upravlja. Jedna može da služi svim oblastima.
- **Odsečena lokacija prestaje da šalje komande.** Ako ne vidi ni kopiju ni treći glas, posle 15 s odbija komande, a nadzor nastavlja. Drugoj lokaciji treba više vremena da preuzme nego ovoj da stane. To važi samo kada je treći glas podešen.
- **Stara baza se ne vraća u rad.** Server na lokaciji koja se vratila vidi da je druga baza novija i ostaje po strani dok se njegova baza ponovo ne napravi kao kopija. Ako drugu lokaciju ne vidi, ne nastavlja sam, već pita dežurnog.
- **Provera pre komandi.** Posle iznenadnog prelaska upravljanje je isključeno dok se ne provere zabrane i dozvole za rad, jer poslednji zapisi možda nisu stigli.

Proba sa dva PostgreSQL servera, dva procesa i trećim glasom na jednom računaru, uz rok prava na upravljanje od 15 s:

| Prelazak | Do otvorene strane | Podaci |
|---|---|---|
| Planirana predaja | 14 s | Svi zapisi preneti |
| Nasilno ugašeni server i baza | 31 s | Poslednji podatak u kopiji star oko 2 s |

Proba je otkrila i dve greške, koje su ispravljene. Lokacija kojoj je pala samo baza i dalje je produžavala treći glas, pa druga ne bi nikada preuzela. Otvorena strana u pregledaču trošila je celo vreme predviđeno za gašenje servera, pa su poslednje čuvanje i predaja upravljanja bivali otkazani. Ta druga greška postojala je od ranije.

Promene su u ovoj probi stizale u kopiju kao datoteke kroz fasciklu, a ne stalnom vezom preko mreže. Proglašenje kopije glavnom bazom je isto, ali brzina i ponašanje pri prekidu veze nisu.

### Šta ostaje u sedamnaestoj fazi

- Dva odvojena servera sa stalnom vezom između baza, i treći glas na stvarno trećem mestu. Probati i prekid veze, ne samo gašenje.
- Odluka da li komanda čeka potvrdu upisa i sa druge lokacije. Tada se ništa ne gubi ni pri iznenadnom prekidu, ali bez druge lokacije komande staju.
- Veza sa opremom sa druge lokacije: uređaji moraju da prime vezu i sa njene adrese.
- Adresa za korisnike. Sada otvaraju adresu druge lokacije. Jedno ime koje se prebacuje pravi distribucija.
- Ista proba za centar. Koristi isti kod, ali za njega nije pokrenuta.
- Vežba prelaska sa dežurnima, najmanje jednom godišnje. Učestalost je naš predlog.

## Zaštita i struje kvara

Do osamnaeste faze plan je proveravao opterećenje i napon, ali ne i zaštitu. Kada izvod preuzme sused, kvar na novom kraju je mnogo dalje od napojne stanice i njegova struja je manja. Ako padne ispod podešene, prekidač ne isključuje i vod pod kvarom ostaje pod naponom. To je opasno za ljude i za opremu, a na šemi sve izgleda ispravno.

### Urađeno u prvom delu osamnaeste faze

- **Struje kvara na svakom mestu.** Računaju se najveća i najmanja, po postupku iz standarda IEC 60909, i za sadašnje i za osnovno stanje. Uračunata je i mreža 110 i 35 kV, sa petljama i sa onim što je u njoj trenutno isključeno.
- **Podešenja su deo modela mreže.** Uvoze se iz Excela po prekidaču. Promena podešenja prolazi isto odobravanje kao svaka druga izmena mreže i u poređenju stoji među važnim izmenama.
- **Pet provera za svaki prekidač.** Da li vidi najslabiji kvar, da li bi isključio zbog opterećenja, da li može da prekine najveću struju, da li čeka prekidač ispred sebe i da li vod izdržava zagrevanje.
- **Planovi poštuju zaštitu.** Plan posle kvara i program planiranih radova ne prave napajanje u kome zaštita ne bi radila. Kada zbog toga neko ostaje bez napona, u planu piše zašto.
- **Dispečer odlučuje o ručnom uključenju.** Vidi upozorenje pre komande, u dnevniku ostaje da je uključio uz njega, a alarm stoji dok takvo stanje traje. Povratak u osnovno stanje se nikada ne odbija zbog zaštite.
- **Rezervni pravci unapred.** Za svaki otvoren aparat između dva izvoda vidi se da li bi zaštita odgovarala kada bi sused preuzeo ceo izvod.

U primeru mreže sa dugim nadzemnim vodovima najslabiji kvar na izvodu B1 posle takvog preuzimanja daje 177 A, a zaštita suseda je podešena na 180 A. Bez provere plan bi vratio napon svim potrošačima iza kvara. Sa proverom 124 potrošača u dve stanice najbliže kvaru čekaju popravku. Sa podešenjem od 140 A napon bi dobili svi. Sistem to pokazuje, ali podešenje ne menja.

Na izmišljenoj mreži od 7.604 stanice pregled svih prekidača traje oko 0,03 s, a provera 1.424 rezervna pravca oko 2 s.

Struje kvara u testovima uporedili smo samo sa ručnim računom na malim mrežama. Osetljivost od 1,5 i najmanje 1,2 u planu, razmak 1,2 između opterećenja i podešenja, 0,3 s između dva prekidača i vod zagrejan na 90 °C su naše pretpostavke, a ne pravila distribucije.

### Šta ostaje u osamnaestoj fazi

- Stvarna podešenja zaštite, moć prekidanja i snaga kratkog spoja na visokonaponskoj strani. Bez poslednje sistem računa veće struje od stvarnih, a to je manje bezbedna strana.
- Poređenje sa programom kojim distribucija sada podešava zaštitu, na nekoliko stvarnih izvoda.
- Granice po pravilima distribucije umesto naših.
- Zemljospoj. Zavisi od načina uzemljenja neutralne tačke i računa se drugačije.
- Krive kod kojih vreme zavisi od struje, zaštita transformatora i automatsko ponovno uključenje.
- Doprinos solarnih elektrana struji kvara.
- Druga grupa podešenja na uređaju, koja bi se uključila pre prebacivanja. Tada bi i duži izvod mogao bezbedno da se napaja.

## Prognoza potrošnje

Do devetnaeste faze sistem je potrošnju računao iz tri uobičajene krive, za domaćinstva, poslovne potrošače i industriju. One su iste svakog dana u godini. Pri radu sa opremom su se popravljale prema trenutnom merenju, ali to ne pomaže za rad zakazan za sledeću nedelju, za nedelju umesto radnog dana ili za naglo zahlađenje.

### Urađeno u prvom delu devetnaeste faze

- **Potrošnja svakog izvoda po satu.** Sistem je beleži dok je ceo izvod pod naponom i dok se meri. Zapis prati izvod po šifri, pa ostaje i kada se mreža izmeni.
- **Prognoza koju svako može da proveri.** Uzima prosečan dan iste vrste, popravljen za temperaturu, a noviji dani vrede više. Praznici se računaju po zakonu, sa Vaskrsom.
- **Provera unazad.** Svaki od poslednjih 28 dana prognozira se samo iz dana pre njega. Greška se vidi na ekranu, pored greške najjednostavnije prognoze, „isti dan prošle nedelje“.
- **Planovi je koriste samo kada je dobra.** Potrebne su bar tri nedelje merenja i greška do 25%. Plan tada dodaje i onoliko koliko je potrošnja ranije prelazila prognozu. Za ostale izvode važi dosadašnji račun, a u planu piše šta je korišćeno.
- **Radovi se računaju za svoj dan.** Za rad u nedelju uzima se nedeljna potrošnja, a za rad od više dana najteži od njih.
- **Temperatura i ranija merenja.** Srednja temperatura dana upisuje se na ekranu ili uvozi iz Excela. Na isti način mogu da se uvezu ranija merenja, pa prognoza ne mora da čeka tri nedelje.

Sve je isprobano samo na merenjima koja smo sami izmislili, po istim pravilima po kojima prognoza i radi. To dokazuje da je račun ispravan, a ne da je tačan na stvarnoj mreži. Na prenosnom računaru učenje prognoze za 600 izvoda iz 120 dana traje oko 3 s. Na izmišljenoj mreži od 7.604 stanice potrošnja za plan od 4 sata dobija se za oko 0,04 s, a za radove od dve nedelje za oko 1,6 s.

Granice od 16 i 22 °C, 120 dana, tri vrste dana i dozvoljena greška od 25% su naše pretpostavke.

### Šta ostaje u devetnaestoj fazi

- Merenja po satu za nekoliko stvarnih izvoda, bar za jednu zimu i jedno leto, i stvarna temperatura. Tek tada može da se kaže kolika je greška.
- Temperatura iz meteorološke službe, umesto unosa rukom. Za veliku oblast i više mesta merenja umesto jednog.
- Oblačnost, zbog izvoda sa mnogo solarnih elektrana. Sada sistem merenju dodaje proizvodnju po vedrom nebu.
- Potrošnja po stanici iz pametnih brojila. Sada se prognoza izvoda deli na stanice po uobičajenim krivama.
- Posebni dani koje zna samo distribucija: spojeni praznici, raspusti i rad velikih potrošača.
- Prognoza cele distribucije u centru.

## Opterećenje i gubici

Do dvadesete faze sistem je za preopterećenje bez kvara samo javljao alarm, i to tek kada do njega dođe. Uklopno stanje je uzimao kao zadato i nije umeo da kaže da li bi drugo bilo bolje.

### Urađeno u prvom delu dvadesete faze

- **Upozorenje satima ranije.** Na svakih 15 minuta računa se očekivana potrošnja za naredna 4 sata. Upozorenje kaže koji će vod, transformator ili napon preći granicu i oko koliko sati.
- **Predlog rasterećenja.** Planer koji posle kvara pravi mesta na rezervnim izvodima sada to radi i bez kvara. Traži najmanje prebacivanja i najmanje potrošača sa kratkim prekidom. Ručni aparat koristi samo ako daljinski nisu dovoljni.
- **Odlučuje dispečer.** Rasterećenje nikada ne počinje samo, ni kada je FLISR automatski, jer prekida potrošače koji imaju napon. Odbijen predlog se ne ponavlja 4 sata.
- **Povratak kada ima mesta.** Predlaže se tek kada opterećenje posle njega u naredna 24 sata ne bi prešlo 90%, da se isti potrošači ne bi prebacivali svakog dana.
- **Uklopno stanje sa manjim gubicima.** Proračun premešta normalno otvorene aparate, jedan po jedan, dok ima uštede. Svaka izmena mora da sačuva opterećenje, napon, zaštitu, mesto za solarne elektrane i napajanje posle kvara na početku oba izvoda.
- **Predlog ide kroz odobravanje.** Izmene se preuzimaju kao nova verzija mreže, koju odobrava druga osoba. Sistem sam ne menja osnovno stanje.

Proračun je proveren na primeru mreže tako što je upoređen sa svim mogućim uklopnim stanjima. U četiri probe sa nasumičnom potrošnjom njegovi gubici nisu bili više od 2% iznad najmanjih mogućih. Na izmišljenoj mreži od 7.556 stanica, na prenosnom računaru, redovna provera opterećenja traje od 0,2 do 0,5 s. Predlozi za devet prekoračenja odjednom računali su se 17 s, u radu to ide u pozadini. Proračun gubitaka sa deset izmena traje oko 10 s.

U probi u pregledaču sistem je u 4 sata ujutru najavio preopterećenje transformatora oko 8 sati. Posle odobrenog prebacivanja nijedan transformator u 8:30 nije bio iznad 96%, a 591 potrošač je imao samo kratak prekid.

Na našim izmišljenim mrežama ušteda je mala, oko 0,1% gubitaka kada se daljinski aparati ne zamenjuju ručnim. To ne govori koliko bi se uštedelo na stvarnoj mreži.

Granice od 80%, 90% i 95%, rok od 4 sata i najmanja ušteda od 50 kWh nedeljno su naše pretpostavke.

### Šta ostaje u dvadesetoj fazi

- Stvarna mreža i stvarna potrošnja po izvodu. Tek tada se vidi koliko su upozorenja tačna i kolika je ušteda.
- Opterećenje i gubici u mreži 35 i 110 kV i u transformatorima. Model nema podatke o gubicima transformatora.
- Uticaj solarne proizvodnje na gubitke.
- Delimično rasterećenje, kada potpuno nije moguće, i smanjenje potrošnje po dogovoru sa velikim potrošačima.
- Različito uklopno stanje za zimu i leto. Sada se računa za narednih sedam dana.
- Cena prebacivanja: vreme ekipe i trošenje aparata prema vrednosti uštede. O tome odlučuje distribucija.

## Upravljanje mrežom 110 i 35 kV

Do dvadeset prve faze aparatima 110 i 35 kV upravljalo se samo u simulaciji. Sa pravom opremom dispečer ih ne bi ni video ni vodio, a napojne TS bi se uvek računale kao napojene.

### Urađeno u prvom delu dvadeset prve faze

- **Jedan spisak signala za obe mreže.** Položaj, komanda, zaštita, napon, struja i snaga upisuju se isto kao za srednji napon. Predlog spiska za aktivnu mrežu sadrži i te aparate, a spiskovi bez njih rade i dalje.
- **Ista pravila za komande.** Komanda je izvršena tek kada oprema javi položaj. Važe i zabrane, ispitivanje aparata pre puštanja u rad, poređenje sa postojećim sistemom i rad preko posade kada komande nema.
- **Napajanje se ne gubi zbog jednog signala.** Napojna TS je bez napajanja tek kada to pokažu i položaji i izmeren napon. Ako se ne slažu, posle 10 sekundi stiže alarm, a potrošači se ne vode kao da su bez napona.
- **Komanda koja dira celu napojnu TS čeka sama.** Dok se ne potvrdi, u oblasti ne može da se pokrene nijedna druga. Tako se ne dešava da dve ispravne komande zajedno naprave paralelan rad ili nepotreban prekid.
- **Ispad prekidača.** Sistem ga beleži, otvara prekid i upozorava pre ponovnog uključenja, i na drugom kraju istog voda.
- **Šema 110 i 35 kV** crta se sama iz modela, sa istim aparatima, oznakama i komandama kao šema srednjeg napona.

U probi u pregledaču, sa simulatorom opreme, kvar na vodu 35 kV isključio je prekidače na oba kraja, a nijedan potrošač nije ostao bez napona jer je druga strana prstena preuzela napajanje. Kada je zatim komandom isključen i drugi vod, sistem je pre slanja najavio 2.803 potrošača bez napona, i toliko ih je i bilo. Po uključenju voda napon se vratio svima.

Na izmišljenoj mreži od 37.353 stanice, sa 472 sabirnice 110 i 35 kV, sistem je jednu promenu obradio za najviše 0,3 s, a komanda aparatom napojne TS krenula je za 0,12 s. Mreža velike oblasti na šemi je dugačka, pa se gleda deo po deo, uz pomeranje i pretragu.

Rok od 10 sekundi i prag od pola nazivnog napona su naše pretpostavke.

### Šta ostaje u dvadeset prvoj fazi

- Proba sa stvarnom opremom jedne napojne TS. Simulator i sistem pisali smo mi, pa se slažu i tamo gde se uređaj ne bi složio.
- Regulacija napona transformatora: položaj i komanda regulatora. Do tada je položaj samo procena.
- Pravila polja: rastavljači, uzemljivači i redosled manipulacija. Za to su potrebne jednopolne šeme napojnih TS.
- Predlog manipulacija u mreži 110 i 35 kV posle ispada, i određivanje mesta kvara.
- Radni nalozi, dozvole za rad i evidencija opreme za mrežu 110 i 35 kV.
- Granica nadležnosti prema operatoru prenosnog sistema. Ona određuje koje aparate 110 kV distribucija uopšte sme da vodi.

## Paket za prvu probu

Završetak većine ranijih faza čeka isto: podatke i server jedne stvarne oblasti. Do dvadeset druge faze distribucija nije imala spisak toga što treba da pripremi, ni način da to sama proveri, a instalacija je tražila razvojne alate.

### Urađeno u prvom delu dvadeset druge faze

- **Spisak potrebnih podataka.** Za svaku vrstu podataka piše kada je potrebna, šta omogućava i gde se obično nalazi, a za mrežu i šta ne radi ako podatak nedostaje. Uz spisak idu prazni obrasci i isti obrasci popunjeni za izmišljenu mrežu.
- **Provera pre uvoza.** Sve datoteke čitaju se zajedno: mreža iz Excela ili u formatu CIM, signali, stanje aparata, merna mesta, merenja potrošnje i oprema. Traže se greške u svakoj, neslaganja između njih i podaci koji izgledaju kao zamena za nepoznate.
- **Izveštaj o kvalitetu podataka.** Za deset mogućnosti sistema piše da li mogu da se isprobaju, delimično ili ne, zašto, i šta nedostaje. Izveštaj je u Wordu, a svi nalazi u Excelu.
- **Provera kod distribucije.** Ista provera radi na običnom računaru, bez instalacije, baze i interneta. Podaci zato mogu da se isprave pre nego što ih iko pošalje.
- **Instalacija na Windows server.** Paket sadrži sve što je potrebno, i .NET. Pre pokretanja se proveravaju podešavanja, sertifikat, port, fascikle i kopije, a uz svaku stavku koja ne valja piše šta treba uraditi.
- **Početak samo nadzorom.** Podešavanja koja instalacija napravi zabranjuju komande opremi i traže HTTPS.
- **Nova verzija i povratak.** Podešavanja i podaci ostaju, a prethodni program se čuva. Ugašena aplikacija prvo sačuva stanje, a druga kopija nad istim podacima ne može da se pokrene.
- **Plan prve probe.** Uloge, koraci, uslovi za prelazak na sledeći korak, merenje uspeha, rizici i zapisnik.

Instalacija, pokretanje, nasilan prekid, nova verzija i uklanjanje isprobani su na jednom računaru sa Windowsom 11, u probnoj fascikli i bez prava administratora. Zadatak u programu Task Scheduler, koji aplikaciju pokreće uz računar, proverio je Windows, ali nije upisan, pa pokretanje sa pravim nalogom i pravima na fasciklama još nije isprobano.

Trajanje koraka, uslovi uspeha i granice za upozorenja u proveri podataka su naše pretpostavke. Distribucija ih potvrđuje ili menja pre početka.

### Šta ostaje u dvadeset drugoj fazi

- Instalacija na pravom Windows serveru, sa pravima administratora, zadatkom i sertifikatom distribucije.
- Provera i ispravka podataka prve stvarne oblasti. Tek tada će se videti da li su obrasci razumljivi i da li provera traži prave stvari.
- Instalacija za Linux, ako je distribucija traži. Baza PostgreSQL, rezervni server i druga lokacija nisu deo paketa za probu.
- Potpisivanje programa, da Windows i služba za računare distribucije mogu da provere od koga je.

## Početni hardver

Procena za pet oblasti i dve lokacije, namerno sa rezervom. Na merenju je cela mreža zauzela oko 380 MB memorije.

| Namena | Broj | Po serveru |
|---|---|---|
| Čvor oblasti, ekrani i veza prema opremi | 10 (5 parova) | 8 jezgara, 32 GB |
| Baza oblasti | 10 (5 parova) | 4 jezgra, 16 GB, brz disk |
| Zajedničke službe i pregled cele mreže | 2 (1 po lokaciji) | 8 jezgara, 32 GB |
| Centralna baza | 2 | 8 jezgara, 64 GB, brz disk |
| Zona za razmenu | 2 | 4 jezgra, 16 GB |
| Treći glas | 1 | 2 jezgra, 4 GB |
| Probno okruženje i obuka | 3 | 8 jezgara, 32 GB |

Svi mogu da budu virtuelni, ako parovi nisu na istom fizičkom računaru.

## Redosled izgradnje

Svaka faza daje sistem koji radi. Sledeća počinje tek kada prethodna ispuni uslov.

| Faza | Šta se radi | Uslov za završetak | Obim |
|---|---|---|---|
| 1. Jezgro (završeno 15.12.2026) | Više planova istovremeno, računanje planova bez zaustavljanja komandi, upis pre komande, spiskovi po stranama | 100 kvarova na 37.237 stanica, a komanda i dalje kraća od 1 s | Srednji |
| 2. Baza i oblasti (završeno 15.12.2026) | PostgreSQL, oblasti, prava po oblasti, predaja smene | Pet oblasti rade uporedo. Pad jedne ne utiče na ostale | Veliki |
| 3. Model mreže (u toku: urađen deo koji ne traži stvarne podatke) | Više napona, transformatori, sekcije, proračun petlji, razmena u formatu CIM, uvoz iz GIS-a | Stvarna oblast uvezena, a proračun uporediv sa merenjima | Veliki |
| 4. Rezerva i bezbednost (u toku: uslov ispunjen u probi na jednom računaru) | Parovi čvorova, dve lokacije, zone, dvostruka prijava | Isključenje servera usred komande ne pravi dvostruku komandu | Veliki |
| 5. Probni rad (u toku: urađen deo koji ne traži postojeći sistem) | Jedna oblast, samo čitanje uz postojeći sistem | Dogovoreno vreme bez neslaganja položaja | Srednji |
| 6. Upravljanje i širenje (u toku: urađen deo koji ne traži opremu) | Stvarne komande, zatim oblast po oblast | Prijem distribucije po oblasti | Veliki |
| 7. Veze sa drugim sistemima (u toku: urađen deo koji ne traži stvarne sisteme) | Obračun i merna mesta, pametna brojila, kontakt centar, zatim poslovni sistem i operator prenosnog sistema | Prijave i obaveštenja idu kroz kontakt centar bez prepisivanja, a brojila otkrivaju kvarove u niskom naponu na stvarnoj oblasti | Srednji |
| 8. Pregled cele distribucije (u toku: urađen prenos prekida i naloga i zbirovi opreme) | Prekidi, nalozi i oprema svih oblasti u centru, pokazatelji pouzdanosti za celu distribuciju | Pokazatelji iz centra jednaki zbiru izveštaja oblasti na stvarnim podacima | Srednji |
| 9. Ekipe na terenu (u toku: urađen deo koji ne traži mobilnu mrežu) | Nalozi na telefonu, zahtev za dozvolu za rad, materijal, uzrok i slike sa terena | Ekipa jedne oblasti vodi naloge bez prepisivanja kod dispečera | Srednji |
| 10. Izmene mreže (u toku: urađen deo koji ne traži stvarne podatke) | Provera i odobravanje verzije, poređenje sa mrežom u radu, povratak prethodne | Stvarna izmena jedne oblasti prošla kroz odobravanje kod distribucije | Mali |
| 11. Bolja obnova posle kvara (u toku: urađen deo koji ne traži stvarne podatke) | Više prebacivanja opterećenja u jednom planu, stvaran napon mreže 110 i 35 kV, povratak bez preopterećenja | Planovi za kvarove na stvarnoj oblasti nisu lošiji od odluka njenih dispečera | Srednji |
| 12. Niski napon i potrošači (u toku: urađen deo koji ne traži stvarne podatke) | Izvodi 0,4 kV, merno mesto vezano za izvod, prekid za jedan izvod, brojanje bez ponavljanja | Prijave jedne stvarne oblasti same nalaze tačnu stanicu i izvod | Srednji |
| 13. Priprema za stvarni rad (u toku: urađen deo koji ne traži servere distribucije) | Rezervna kopija sa probom vraćanja, rokovi čuvanja podataka, HTTPS, strana o stanju servera | Baza jedne oblasti vraćena iz kopije na serveru distribucije, a rokove potvrdila distribucija | Srednji |
| 14. Obuka dispečera (u toku: urađen deo koji ne traži distribuciju) | Vežbe na kopiji mreže, događaji koje zadaje instruktor, ocena u poređenju sa radom sistema | Dispečeri jedne oblasti uradili vežbe, a instruktor potvrdio da ocena odgovara njegovoj | Srednji |
| 15. Planirani radovi (u toku: urađen deo koji ne traži stvarne podatke) | Program isključenja, poređenje termina, odobravanje, najava potrošačima, izvršenje i povratak | Programi za stvarne radove jedne oblasti izvedeni bez izmena koje nisu najavljene | Srednji |
| 16. Solarne elektrane (u toku: urađen deo koji ne traži stvarne podatke) | Elektrane u modelu, provera planova za sunčan dan, ograničenja, provera nove elektrane | Izračunat napon i opterećenje na izvodu sa stvarnom elektranom uporedivi sa merenjima | Srednji |
| 17. Druga lokacija (u toku: isprobano na jednom računaru) | Stalna kopija baze, planirana predaja, preuzimanje posle gubitka lokacije, treći glas | Prelazak izveden između dva servera distribucije, sa prekidom veze i gubitkom servera | Srednji |
| 18. Zaštita i struje kvara (u toku: urađen deo koji ne traži stvarne podatke) | Proračun struja kvara, provera podešenja, planovi koji poštuju zaštitu, rezervni pravci | Struje i nalazi za stvarne izvode slažu se sa proračunom službe zaštite | Srednji |
| 19. Prognoza potrošnje (u toku: urađen deo koji ne traži stvarne podatke) | Potrošnja izvoda po satu, prognoza po vrsti dana i temperaturi, provera greške, planovi koji je koriste | Na stvarnim izvodima greška je manja nego kod prognoze „isti dan prošle nedelje“ | Srednji |
| 20. Opterećenje i gubici (u toku: urađen deo koji ne traži stvarne podatke) | Upozorenje pre preopterećenja, predlog rasterećenja i povratka, uklopno stanje sa manjim gubicima | Na stvarnom izvodu najavljeno preopterećenje se poklapa sa merenjem, a ušteda posle izmene je izmerena | Srednji |
| 21. Upravljanje mrežom 110 i 35 kV (u toku: urađen deo koji ne traži stvarnu opremu) | Aparati i merenja 110 i 35 kV u spisku signala, komande, ispadi, šema | Jedna stvarna napojna TS vođena iz sistema, bez neslaganja sa postojećim | Srednji |
| 22. Paket za prvu probu (u toku: urađen deo koji ne traži podatke i server distribucije) | Spisak podataka sa obrascima, provera i izveštaj o podacima, instalacija, plan probe | Podaci jedne oblasti prošli proveru, a sistem radi na serveru distribucije | Srednji |

Faze 1 i 2 su završene. Od faze 3 je urađeno sve što može bez stvarnih podataka: mreža 110 i 35 kV, više srednjih napona, sekcije i spojna polja, i razmena u formatu CIM. Za njen završetak potrebni su stvarni podaci. Od faze 4 urađen je prvi deo: par servera, provera prava pri komandi, dve lokacije uz odobrenje dežurnog, prijava u dva koraka, mreže za komande i pečat dnevnika. Uslov faze ispunjen je u probi na jednom računaru: server ugašen usred komande nije napravio dvostruku komandu. Od faze 5 urađen je rad samo nadzorom, poređenje položaja sa izvozom iz postojećeg sistema, provera merenja protiv položaja i evidencija probnog rada sa izveštajem. Sam probni rad traži pristup postojećem sistemu i stvarnu oblast. Od faze 6 urađeno je postepeno preuzimanje opreme: upravljanje tek posle uspešnog probnog rada, puštanje u rad aparat po aparat sa ekipom na mestu, prijem oblasti pre automatskog FLISR-a i pregled u centru. Prve stvarne komande traže opremu i prijem distribucije. Faza 7 je dodata posle prvih šest. Urađene su veze sa obračunom, pametnim brojilima i kontakt centrom, uz stanje svake veze. Usklađivanje sa stvarnim sistemima traži njihove podatke. Faza 8 je dodata posle sedme. Centar sada dobija prekide i naloge svih oblasti i zbirove opreme, i računa pokazatelje pouzdanosti za celu distribuciju. Faza 9 je dodata posle osme. Ekipa na telefonu vodi svoje naloge i traži dozvolu za rad, a dispečer to vidi odmah. Ostaje pristup sa mobilne mreže i proba sa stvarnom ekipom. Faza 10 je dodata posle devete. Nova verzija mreže ide u rad tek kada je odobri drugi korisnik, koji vidi sve razlike. Ostaje proba na stvarnim izmenama. Faza 11 je dodata posle desete. Plan posle kvara može više puta da prebaci opterećenje i računa sa stvarnim naponom mreže 110 i 35 kV. Ostaje proba na stvarnoj mreži. Faza 12 je dodata posle jedanaeste. Prijava po broju mernog mesta nalazi stanicu i izvod 0,4 kV, a potrošač u dva istovremena prekida broji se jednom. Ostaje proba sa stvarnim spiskom mernih mesta. Faza 13 je dodata posle dvanaeste. Baza dobija rezervnu kopiju iz koje je vraćanje odmah isprobano, podaci o ljudima rok čuvanja, a pristup zaštitu preko HTTPS-a. Ostaje proba na serverima distribucije. Faza 14 je dodata posle trinaeste. Dispečer vežba na kopiji svoje mreže, a sistem ga poredi sa onim što bi uradio sam. Ostaje proba sa stvarnim dispečerima i usklađivanje ocene. Faza 15 je dodata posle četrnaeste. Planirano isključenje ima program, termin i spisak potrošača koje odobrava druga osoba. Ostaje proba na stvarnim radovima. Faza 16 je dodata posle petnaeste. Svaki plan se proverava i za sunčan dan, a ograničenja elektrana vode se od predloga do evidencije. Ostaje poređenje sa merenjima na izvodu sa stvarnom elektranom. Faza 17 je dodata posle šesnaeste. Druga lokacija ima svoju kopiju baze i preuzima uz pravila koja sprečavaju da obe upravljaju istovremeno. Ostaje proba na dva odvojena servera. Faza 18 je dodata posle sedamnaeste. Plan više ne pravi napajanje u kome zaštita ne bi videla kvar. Ostaju stvarna podešenja i poređenje sa proračunom službe zaštite. Faza 19 je dodata posle osamnaeste. Planovi i radovi računaju sa prognozom iz merenja umesto sa istom krivom svakog dana. Ostaje provera na stvarnim merenjima. Faza 20 je dodata posle devetnaeste. Sistem najavljuje preopterećenje i predlaže rasterećenje, a uklopno stanje sa manjim gubicima ide kroz odobravanje nove verzije mreže. Ostaje provera na stvarnoj mreži. Faza 21 je dodata posle dvadesete. Aparati 110 i 35 kV vode se preko iste veze sa opremom i imaju svoju šemu. Ostaje proba na stvarnoj napojnoj TS. Faza 22 je dodata posle dvadeset prve. Distribucija dobija sve što joj treba da proba počne: spisak podataka, proveru, instalaciju i plan. Ostaju njeni podaci i server.

## Glavne odluke

| Odluka | Zašto | Odbačeno | Kada je menjamo |
|---|---|---|---|
| Podela po oblastima | Kvar, oluja ili održavanje ostaju u jednoj oblasti | Jedan čvor za celu zemlju, iako bi brzinom izdržao | Ako distribucija upravlja iz jednog centra |
| Zajedničke službe u jednoj aplikaciji | Manje delova za održavanje i nadzor | Poseban servis za svaku celinu | Ako neka celina traži poseban ritam isporuke |
| Proračun u memoriji | Izmereno 47 ms za celu mrežu | Proračun u bazi | Nema razloga |
| PostgreSQL | Pouzdana kopija, bez licence, isti EF Core | SQL Server, SQLite | Ako distribucija propisuje drugu bazu |
| Događaji preko baze | Ne gube se i nema novog sistema | Kafka, RabbitMQ | Ako broj primalaca naraste |
| Početak samo čitanjem | Bez rizika po postojeći rad | Zamena sistema SCADA odjednom | Posle uspešnog probnog rada |

## Šta treba saznati od distribucije

Ova pitanja menjaju arhitekturu, pa idu pre faze 2:

1. Koje sisteme SCADA, DMS, OMS i GIS već koriste ili nabavljaju, i od koga? U javnim objavama se pominju i [proširenje postojećeg sistema SCADA](https://biznis.rs/vesti/srbija/eds-automatizuje-srednjenaponsku-distributivnu-mrezu-u-zemlji/) i [saradnja sa kompanijom Schneider Electric](https://blog.se.com/energy-management-energy-efficiency/2025/12/23/modernizing-serbias-grid-how-eds-is-building-a-resilient-renewable-future-with-schneider-electric/). Drugi tekst nismo mogli da otvorimo, poznat nam je samo naslov.
2. Koliko ima oblasti i dispečerskih centara i ko sme čime da upravlja?
3. Kako se 37.237 stanica deli po naponu i oblasti? Koliko ih ima daljinski nadzor?
4. Da li GIS ili postojeći sistem može da izveze povezanu mrežu i u kom formatu? Ako je to CIM: koja verzija i profil, da li sadrži aparate po poljima, osnovno stanje, dozvoljene struje i broj potrošača?
5. Da li merna mesta imaju upisanu stanicu i izvod 0,4 kV i koliko je taj podatak tačan?
6. Koji propisi, rokovi čuvanja i zahtevi za raspoloživost važe?
7. Ko vodi podešenja zaštite, u kom su obliku i po kojim pravilima se određuju?
8. Da li postoje merenja izvoda po satu, za koji period, i odakle se uzima temperatura?
9. Po kojim pravilima se danas bira uklopno stanje i da li se razlikuje zimi i leti?

Dovoljan početak su podaci jedne oblasti, bez ličnih podataka. Šta tačno treba pripremiti piše u spisku potrebnih podataka iz paketa za prvu probu, a kako proba teče u dokumentu „Plan prve probe“.

## Rizici

| Rizik | Kako ga smanjujemo |
|---|---|
| Distribucija već ima ili nabavlja sličan sistem | Pitanje 1 pre svega. Moguća uloga su prekidi, nalozi i oprema uz postojeći sistem |
| Podaci o mreži su nepotpuni ili zastareli | Provera pri uvozu, jedna oblast, poređenje sa stanjem na terenu |
| Dva sistema upravljaju istim aparatom | Jedan gospodar po uređaju, početak samo čitanjem |
| Protokol je isproban samo sa našim simulatorom | Nezavisni alat i stvaran uređaj pre probnog rada |
| Merenja su sa veštačke mreže | Ponoviti ih na stvarnoj oblasti i na serverskom hardveru |
| Tim je mali za sistem koji radi stalno | Dežurstvo i podrška se ugovaraju pre faze 5 |
