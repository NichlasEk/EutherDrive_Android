# EutherEmotion på Linux, 2026-12-11

## Jämförbara körningar

Utgångspunkt `58f5caa9`. Release, .NET 8, mjukvaru-GS och EE-tolk.
Lokal amerikansk BIOS 0160a från 2001-04-27. Gradius V, SLUS_207.12,
ISO med 2048 byte per sektor. Samma skivavbild i alla spelproven.

| Prov | VU1 XGKICK | GS-primitiver | Bild vid stopp |
|---|---:|---:|---|
| Ursprunglig version, 2 miljarder instruktioner | 0 | 0 | svart |
| Enbart ny GS-layout och pixelhantering, 2 miljarder | 0 | 0 | svart |
| GS och CD-läsning, 600 miljoner | 884 | 112 | svart |
| GS, CD, VU1 och VIF, 2 miljarder | 2 290 | 1 806 | svart |

Skivläsaren placerade data tolv byte för tidigt vid läsning av 2340 byte.
Efter korrigeringen gick spelet vidare från EE 0x0010E45C och satte PMODE
till 0x8067. Mode 2 Form 1-huvudet är syntetiskt för 2048-avbilder.
Ursprungliga XA-fält och paritetsdata saknas. EDC och ECC fylls med nollor.
Råa 2352-avbilder använder fortfarande skivans egna data.

BIOS-provet utan ISO gav samma bild efter 750 miljoner instruktioner fram till
ändringen av gemensamma triangelkanter. SHA-256 för PPM var
`5eacb038ff99693b35fb8345bb73432798fb555e69bec8245ff541e989194c32`.
Körningarna överlappade delvis. Tiderna duger inte för en prestandajämförelse.

## Reproduktion från EutherEmotion

Sätt BIOS och ISO till lokala sökvägar. Testsviten är ett konsolprogram.

```sh
dotnet build -c Release
dotnet run -c Release --no-build --project EutherEmotion.Tests
dotnet run -c Release --no-build --project EutherEmotion.Headless -- --bios "$BIOS" --iso "$ISO" --no-jit --steps 2000000000 --dump-ppm /tmp/ee-game.ppm
dotnet run -c Release --no-build --project EutherEmotion.Headless -- --bios "$BIOS" --no-jit --steps 750000000 --dump-ppm /tmp/ee-bios.ppm
```

## Referenskontroller

En separat lokal kontroll jämförde 34 816 adresser i fem hela GS-sidor
med [PCSX2:s block- och kolumntabeller](https://raw.githubusercontent.com/PCSX2/pcsx2/master/pcsx2/GS/GSTables.cpp).
Samtliga stämde. Detta testar adressberäkning inom sidor.
För övriga ändringar användes [ps2tek om VIF](https://israpps.github.io/ps2tek/),
[format för CD-sektorer](https://psx-spx.consoledev.net/dev/ps1/cdr/cdromformat/)
och [VU-instruktionstabeller](https://raw.githubusercontent.com/PCSX2/pcsx2/master/pcsx2/VUops.cpp).

## Spårning av svart bild

Med `--hotspots --steps 3200000000` före PRMODE-ändringen blev resultatet
8 146 XGKICK, 38 245 qword data, 6 686 GS-primitiver och 364 FINISH.
Ingen av VU1-körningarna nådde steggränsen. Slutbilden var svart.
Profileringsläget delar upp körningen i mindre tidssteg och kan påverka
fördelningen mellan EE och IOP.

En separat spårning visade att spelet väljer PRMODECONT.AC=0 och PRMODE=0x58
med PRIM=4. Den gamla renderaren tappade därmed texturering och blandning.
De första två trianglarna hade dessutom felaktiga koordinater.

## Första läsbara spelbilden

PRMODECONT, ERCPR och MFP gav korrekta hörn i VU1-minnet.
Ett spår vid överföringen till GIF visade två separata Y-värden
(32468 och 33083) med Z-fältet 1572480. Vid ingången till GS hade bägge
Y-värdena blivit 65152, samma som nedre 16 bitarna av Z-fältet.
Trianglarna blev därmed platta. Att packa XYZF2 från de två 64-bitars
halvorna gav läsbar text om minneskortskontroll vid 1 650 000 000 instruktioner.
Det syntetiska XYZF-testet går även igenom med tidigare kod vid separat
körning utan nivåindelad kompilering. Den bakomliggande orsaken till
skillnaden i den långa körningen är inte fastställd.

Den lokala skärmbilden ligger i `artifacts/ee-ps2/gradius-memory-check.png`
under projektroten. Bilden ingår inte i Git.

## Grafik och styrning efter ändringarna

Vid två miljarder instruktioner innehöll bilden frågan om att fortsätta
utan minneskort med No markerat. Samma antal XGKICK och GS-primitiver
som i den svarta körningen före XYZF-ändringen, men 12 491 färgade ord
i första bildbufferten. Se `artifacts/ee-ps2/gradius-2b.png`.
Utan vänstertryck fick ett simulerat kryss på No spelet att kontrollera
minneskortet igen.

För att mata in knappar i headless används upprepade `--pad`. Tiderna
räknas i EE-instruktioner från slutet av snabbstarten. Varje händelse
ersätter hela knappläget. Prova följande argument med samma BIOS och ISO.

```sh
dotnet run -c Release --no-build --project EutherEmotion.Headless -- \
  --bios "$BIOS" --iso "$ISO" --no-jit --steps 2600000000 \
  --pad 2100000000 left --pad 2150000000 release \
  --pad 2250000000 cross --pad 2300000000 release --dump-ppm /tmp/ee-pad.ppm
```

Första Linuxbygget av EutherDrive.UI gav 504 varningar och 0 fel.
Det inkrementella slutbygget gav 0 fel och en NU1902-varning för SharpCompress 0.36.0.
Med `dotnet build -c Release -p:N64LiveGpu=true` i EutherEmotion fick
testerna, Headless och UI identisk EutherEmotion.Core.dll med SHA-256
`720616a63817f876199df86fcdeff556e85e4baa096ead56964e2fda07c3218c`.
28 av 28 tester gick igenom. UI-fönstret har inte provspelats i detta pass.

Vänster flyttade markeringen från No till Yes. Kryss bekräftade valet.
En separat provkörning med bilder var 200:e miljon instruktioner visade
först Yes vid 2,2 miljarder och därefter Konami-loggan vid 2,6 miljarder.
Vid 3,2 miljarder syntes fortfarande loggan. Dessa prov gäller simulerade
knapptryck via SIO2. Ljud, fysisk kontroll, spelstart och realtid återstår.

## Gemensamma triangelkanter

Vid 2,6 miljarder instruktioner syntes ett rutnät över intoningen av
Konami-loggan. Två trianglar kunde båda blanda in färg på samma kant.
Den nya täckningsregeln ger den övre och vänstra kanten till en enda
triangel och lämnar interpoleringsvikterna oförändrade.

Omkörningen med samma knappsekvens och 2,6 miljarder instruktioner gav
9 308 XGKICK och 8 416 primitiver i båda fallen. Rutnätet försvann.
Lokala jämförelsebilder finns i `artifacts/ee-ps2/gradius-grid.png` och
`artifacts/ee-ps2/gradius-logo.png`. Slutbildens PPM har SHA-256
`6f591e56a28a4c30982b70ecbedc73ccbf8e2aa3db082e539a889100f0b1e9a4`.

Slutligt BIOS-prov vid 750 miljoner instruktioner gav 393 147 primitiver
och samma EE- och IOP-adresser som tidigare. Kantändringen påverkade
12 292 av 286 720 pixlar. Texten är fortfarande läsbar och tidigare
linjer i bakgrunden har försvunnit. Slutbildens SHA-256 för PPM var
`f8f1b419025caee2e5d397ce561180f909253b26b845d047b971afe3b8784ab6`.

## 2026-12-11, titelskärm och huvudmeny

Utgångspunkt `79c52f65`. Körningen nedan använder ett nytt argument
`--capture STEP PATH` som sparar flera PPM-filer i samma process.
Stegen räknas efter snabbstart. Använd samma gränser vid jämförelser,
eftersom ett avbrott mitt i en CPU-skiva kan påverka schemaläggningen.

```sh
dotnet run -c Release --no-build --project EutherEmotion.Headless -- \
  --bios "$BIOS" --iso "$ISO" --no-jit --steps 10000000000 \
  --pad 2100000000 left --pad 2150000000 release \
  --pad 2250000000 cross --pad 2300000000 release \
  --pad 4300000000 start --pad 4340000000 release \
  --pad 5500000000 start --pad 5540000000 release \
  --pad 6800000000 start --pad 6840000000 release \
  --pad 7900000000 cross --pad 7940000000 release \
  --pad 9000000000 cross --pad 9040000000 release \
  --capture 3000000000 /tmp/ee3.ppm --capture 4000000000 /tmp/ee4.ppm \
  --capture 5000000000 /tmp/ee5.ppm --capture 6000000000 /tmp/ee6.ppm \
  --capture 7000000000 /tmp/ee7.ppm --capture 8000000000 /tmp/ee8.ppm \
  --capture 9000000000 /tmp/ee9.ppm --capture 10000000000 /tmp/ee10.ppm
```

Vid fem miljarder visas PRESS START BUTTON. Vid sex miljarder är GAME START
markerat. Vid sju miljarder tonas menyn ut och antalet krediter har sjunkit
från tre till två. Vid åtta till tio miljarder syns SELECT PLAYER svagt.
Räknaren stannar på 152 051 XGKICK. VU1 nådde aldrig steggränsen.
Ingen spelbar bana har verifierats.

| Ändring | Tid för 3 miljarder instruktioner |
|---|---:|
| Före optimering | 101,30 s |
| Tomma EE-loopar | 37,96 s |
| Även GS-blockfyllning och konstant färg/djup | 30,27 s |
| Även IOP:s tomma hopp | 29,13 s |

Samma bildhashar vid 2,6 och 3 miljarder i alla fyra fallen. EE och GS
tillsammans sänkte tiden för 10 miljarder från 408,89 till 189,67 s.
Alla åtta PPM-filer var bytevis identiska och slutvärdena för PC, EPC,
IOP-PC och primitivantal stämde. Enstaka delvis överlappande körningar
ger ungefärliga tider. Detta mäter simulerade instruktioner, inklusive
väntan, och säger inte hur snabbt en spelbar bana renderas.

CPU-optimeringarna räknar endast hela tomma varv inom aktuellt tidssteg.
De jämförs mot enkelstegning i testsviten. Blockfyllning jämförs mot
pixelvis rendering av hela VRAM med mask, klippning och adressomslag.
31 av 31 tester passerade i Release.

## 2026-12-11 — Gradius V passerar spelarvalet

Före ändringen stannade VU1 på 152 051 XGKICK från 8 till 14 miljarder
EE-instruktioner. IOP väntade vid 0x9B320 på att ENVX för röst 0
(0xBF90000A) skulle lämna noll. SPU2 läste tidigare ett lagrat registervärde
och mixern kördes bara från RunFrame.

SPU2 uppdaterar nu ljud och ADSR en gång per 6 144 emulerade EE-cykler.
Ljudutgången läser de senaste 800 stereoparen. Sista ADPCM-blocket spelas
klart och ett tonhöjdssteg som passerar blockgränsen behåller sitt överskott.
Tidsförloppet är en approximation, särskilt vid de långsammaste hastigheterna.
Referenser för register och volymkurvor är [PCSX2:s registerkarta](https://raw.githubusercontent.com/PCSX2/pcsx2/master/pcsx2/SPU2/regs.h),
[PCSX2:s ADSR](https://raw.githubusercontent.com/PCSX2/pcsx2/master/pcsx2/SPU2/ADSR.cpp)
och [PSX-SPX](https://psx-spx.consoledev.net/soundprocessingunitspu/).

Kör kommandot ovan med `--steps 11000000000` och lägg till
`--capture 11000000000 /tmp/ee11.ppm`. Med ordinarie mjukvarurenderare
och EE-tolken gav det följande resultat.

| Miljarder EE-instruktioner | XGKICK | Bild |
|---|---:|---|
| 8 | 172 970 | Spelarval med fyra alternativ |
| 9 | 219 917 | NOW LOADING |
| 10 | 266 307 | Poängräknare och utrustningsrad över stora färgfält |
| 11 | 809 812 | Felritade polygoner och ränder över spelplanen |

VU1 nådde aldrig instruktionsgränsen vid mätpunkterna. Körningen tog
184,27 s och slutade med Halted=0. Spelbarhet och realtid återstår att visa.

34 av 34 tester passerade i Release, inklusive oberoende SPU-kärnor,
ENVX mellan bildrutor, en enda ljudklocka i RunFrame och sista ADPCM-blocket.
EutherDrive.UI byggde med 504 varningar och 0 fel. UI och headless hade
identiska EutherEmotion.Core.dll. En separat körning via Ps2Adapter visade
spelarvalet vid bildruta 1 600 och gav 1 600 PCM-värden per bildruta
(48 kHz stereo) med mätbar signal. Ljudkvalitet och fysisk handkontroll
har inte testats.

### Förlängt bantest

Samma körning till 16 miljarder med extra kryss vid 10,10–10,14,
11,10–11,14, 12,10–12,14, 13,10–13,25 och 14,80–15,30 miljarder samt
upp vid 14,10–14,20 miljarder. Bilderna vid 8, 9, 10 och 11 miljarder
var bytevis identiska med föregående körning. Poängen steg från 0 till
240 vid 12 miljarder och 720 vid 14 miljarder. Vid 16 miljarder täcktes
spelplanen fortfarande av färgfält. Slutvärden efter 325,33 s var
2 927 950 XGKICK, 19 489 024 GS-primitiver och Halted=0. Resultatet visar
att spelets logik fortsätter. Det går ännu inte att bedöma styrningen visuellt.

## 2026-12-11 — Första banans geometri i Gradius V

### Spårning

Vid XGKICK 300 000 syntes felaktiga hörn redan i GIF-paketen. Flera
koordinater låg på (-1728, -1824) efter XYOFFSET och texturkoordinaterna
innehöll NaN. En separat diagnostikkörning utan rasterisering visade
orimliga tal i matrisen som VU1 skrev till qword 4–7. EE-rutinen vid
0x001D87A0 läste in matrisdata med LQ och QFSRV före överföring till VU0.

EE-tolken utförde PPACB på platsen för QFSRV i MMI1. Därmed försvann
varannan byte även när förskjutningen var noll. QFSRV läser nu ett
16-bytefönster ur rt följt av rs. PPACB ligger i MMI0. MTSAB och MTSAH
anger förskjutningen i byte. Kontroll mot
[PCSX2:s avkodningstabeller](https://raw.githubusercontent.com/PCSX2/pcsx2/master/pcsx2/R5900OpcodeTables.cpp),
[SA-instruktionerna](https://raw.githubusercontent.com/PCSX2/pcsx2/master/pcsx2/R5900OpcodeImpl.cpp)
och [MMI-implementationen](https://raw.githubusercontent.com/PCSX2/pcsx2/master/pcsx2/MMI.cpp).

I diagnostikbygget gav EE-ändringen rimliga matrisvärden igen. Bland
trianglar från XGKICK 300 000 till 302 999 hade tidigare 6 672 av 25 680
NaN i det sista hörnets S eller T. Efter ändringen var det 0 av 25 067.
Körningarna når olika scener vid samma antal XGKICK. Mätningen är därför
en kontroll av numeriska fel, inte en jämförelse av enskilda trianglar.

### Grafik och kontrollbilder

VU1 kör nu CLIPw, FCGET, FCSET, FCEQ, FCAND, FCOR och min/max-varianter.
GIF sparar Q från PACKED STQ till RGBAQ. GS interpolerar S, T och Q
före division för trianglar och håller dimvärdet i XYZF skilt från Z.
Dessa ändringar i GS och VU1:s min/max, CLIPw och FCGET räckte ensamma
inte för att få fram banan.

Med ordinarie mjukvaru-GS och alla ändringar gav samma knappsekvens
som i det förlängda bantestet följande bilder.

| Miljarder EE-instruktioner | XGKICK | Bild |
|---|---:|---|
| 5 | 79 587 | Oförändrad titelskärm, verifierad med SHA-256 |
| 8 | 206 636 | Spelarval med planet och stjärnhimmel |
| 10 | 342 550 | Skepp, motorljus och detaljerad bakgrund |
| 11 | 620 546 | Skepp och första gruppen fiender |
| 12 | 894 032 | Fiender längre ned i bilden och 240 poäng |

Första provet till 12 miljarder tog 185,20 s med andra tester igång.
Det motsvarar cirka 40,7 s emulerad tid. VU1 rapporterade noll träffar
på instruktionsgränsen. Denna körning föregick en justering så att MFSA
läser tillbaka hela värdet från MTSA. QFSRV använder de fyra lägsta bitarna.

38 av 38 tester passerade i Release, inklusive alla byteförskjutningar,
överlappande register, klippflaggor, perspektiv och Z32. PS2-lösningen
byggde utan varningar. UI och headless fick identiska kärnbibliotek.

### Styrning och längre körning

Det förlängda provet ovan tog 300,02 s till 16 miljarder EE-instruktioner
(cirka 54,25 s emulerad tid). Vid 14 miljarder syntes 720 poäng. Vid 15
miljarder syntes skeppet högre upp, skott och flera motståndare. Vid 16
miljarder fortsatte banan med två rader fiender. Slutvärdena var 2 350 283
XGKICK, 9 734 825 GS-primitiver och Halted=0. Kontrollbilderna vid 8, 10,
11 och 12 miljarder matchade det kortare provet byte för byte.

Med `bfab9932` kördes även en variant till 12 miljarder. Efter kryss vid
11,10–11,14 miljarder lades följande argument till.

```sh
--pad 11400000000 down --pad 11600000000 release \
--capture 11400000000 /tmp/before.ppm --capture 11600000000 /tmp/after.ppm \
--capture 12000000000 /tmp/down.ppm
```

Bilden vid 11 miljarder var bytevis identisk med kontrollen. Vid 12
miljarder låg skeppet ungefär 104 pixlar längre ned. Medianraden för
motorljuset (x 118–155, y 35–399, blått >170 och grönt >150) flyttade
från 151 till 255. Båda bilderna visade 240 poäng. Detta testar den
skriptade PS2-kontrollen. Fysisk handkontroll, ljudkvalitet och en hel
bana återstår. En ren export av committen byggde med 0 varningar och
0 fel och klarade alla 38 tester.

## 2026-12-11 – CPU-vänteloopar och parallell mjukvarurendering

Jag körde Gradius V med samma BIOS och knappsekvens som i det förlängda
bantestet fram till och med släppet vid 11,14 miljarder instruktioner.
Använd `--no-jit --steps 12000000000` och `--capture` vid 3, 5, 7, 8, 9,
10, 11 och 12 miljarder. Slutproven använde också
`--fixed-rtc 2026-12-11T22:33:40` för att ge samma svar på CDVD ReadRTC.
Värden var Linux x64 med Xeon E5-2697 v3 och .NET 8.

| Körning | Sekunder | Miljoner EE-instruktioner/s |
|---|---:|---:|
| cefabd24 med perf | 177,65 | 67,55 |
| Ny kärna med synkron GS | 109,81 | 109,28 |
| Ny kärna med `--threaded-gs` | 82,27 | 145,85 |

Alla nådde 894 032 XGKICK och 2 719 582 GS-primitiver med Halted=0.
Mätningen inkluderar tömning av renderingskön. Proverna kördes delvis
samtidigt och bara baslinjen profilerades. Tiderna är därför ungefärliga.
Sekvensen omfattar uppstart, menyer och början av banan. 40,7 emulerade
sekunder på 82,27 s motsvarar cirka 49 % av realtid för hela sekvensen.

Av 44 867 perf-sampel låg 23,1 % i DrawTriangle och 16,6 % i CommitPixel.
GS stegar nu längs triangelkanterna, återanvänder läst färg vid blandning
och maskning och rensar hela block när färg- och djupytorna tillåter det.
EE och IOP kan hoppa över verifierade vänteloopar även när ett tidssteg
börjar mitt i loopen. Koden läses om vid varje tidssteg.

Med separat GS-tråd ritas kommandona i ordning. Kön rymmer åtta grupper
om 2 048 kommandon. Bildläsning, VRAM-läsning, återställning och avslut
väntar in ritningen. SIGNAL, FINISH och LABEL hanteras på emuleringstråden.

### Kontroll av färgkanaler

När jag jämförde körlägena fick jag olika färger i fyra bilder. Vid
XGKICK var RGBA-värdet (0, 0, 255, 255) men GIF lämnade ibland vidare
(0, 255, 255, 255). GIF läser nu alla fyra orden från samma två
64-bitarsvärden. Ett regressionstest kontrollerar 16 384 färgpaket i
vardera läget. Efter ändringen var alla åtta PPM-filer bytevis identiska
mellan körlägena. Detta kontrollerar överensstämmelse mellan körningarna.
Jämförelse med fysisk PS2 återstår.

### Bild och ljud per bildruta

Ett lokalt test anropade Ps2Adapter från UI-bygget utan att öppna ett
fönster. Kontrollen använde en kopia av samma adapter med synkron GS.
Båda körde 2 500 RunFrame med skriptad handkontroll, läste bild och
ljud varje gång och sparade var hundrade bild som BGRA.

| Intervall | Synkron GS | Separat GS-tråd |
|---|---:|---:|
| Bildruta 1–2 000 | 72,61 s | 81,63 s |
| Bildruta 2 001–2 500 | 38,37 s | 28,54 s |
| Hela körningen | 110,98 s | 110,17 s |

Samtliga 25 bilder matchade bytevis. Antal XGKICK, antal ljudvärden
skilda från noll och toppnivå matchade för varje hundratal bildrutor.
Ljudbufferten vid varje mätpunkt hade 1 600 värden i 48 kHz stereo.
Ljudkvalitet och presentation i ett öppet UI återstår att kontrollera.
Ps2Adapter använder separat GS-tråd för vinsten på banan. Headless
behåller synkron GS som standard för jämförelser.

Efter tidsmätningarna fick färginterpoleringen en reservväg för trianglar
med dubbla arean över 2²⁴. Om XYOFFSET ändras mellan hörnen kan spannet
överstiga 4 096 pixlar. Testet gav först 255 i stället för 254 i röd kanal
vid (1, 1). Med vanlig heltalsdivision för dessa trianglar passerade
44 av 44 tester med både aktiverad och avstängd tiered compilation.

Ett nytt prov med slutbygget och `--threaded-gs` tog 76,83 s till
12 miljarder instruktioner. Alla åtta bilder matchade den synkrona
referenskörningen. En ren export av PS2-projektet byggde med noll
varningar och noll fel och klarade alla 44 tester.

## 2026-12-11 – Bildtider på första banan i Gradius V

Jag mätte samma adaptersekvens på Linux x64 med `perf record -e cycles:u
-F 249` och `DOTNET_PerfMapEnabled=1`. I baslinjen från `03ecf4b0` stod
DrawTriangle för 30,2 %, CommitPixel för 15,0 % och SampleTexture32 för
8,1 % av proverna efter bildruta 2 000, räknat över båda trådarna.

För att upprepa adaptertestet, ladda ISO:n i Ps2Adapter och starta
tidtagningen direkt efter LoadRom. Använd följande knappintervall med
nollbaserat bildindex, inklusive första och exklusive sista index.

| Knapp | Intervall |
|---|---|
| Vänster | 427–437 |
| Start | 875–883, 1 119–1 127, 1 383–1 391 |
| Kryss | 458–468, 1 607–1 615, 1 831–1 839, 2 055–2 063, 2 258–2 266 |

Sätt knappstatus före varje RunFrame. Läs hela ljudbufferten och anropa
GetFrameBuffer efter varje bildruta. Spara BGRA, antal XGKICK, antal
ljudvärden skilda från noll och maximal absolut amplitud var hundrade
bildruta. Jämför bilderna bytevis. Bildnumren i resultattabellen räknar
antal avslutade RunFrame från 1.

Första ändringen begränsar varje triangelrad till pixlarna innanför
kanterna. Den förenklar uppslag för PSMT8 och PSMT4, använder SSE2 för
RGBA-modulering där det stöds och läser grupper om åtta pixlar vid
justerad 32-bitars bildutläsning. Andra ändringen flyttar avkodningen
av vissa EE-instruktionsfält till de instruktioner som använder dem
och använder heltalsmultiplikation för exakt djupinterpolering när
triangelns dubbla area ligger mellan 2 och 65 536.

| Adapter i Release | Bildruta 1–2 000 | Bildruta 2 001–2 500 | Totalt |
|---|---:|---:|---:|
| 03ecf4b0 | 84,59 s | 29,84 s | 114,43 s |
| Första ändringen | 77,70 s | 24,90 s | 102,60 s |
| Båda ändringarna | 77,68 s | 24,60 s | 102,28 s |

De sista 500 bildrutorna tog cirka 18 % kortare tid än i baslinjen.
Det motsvarar 20,3 emulerade bildrutor per sekund, cirka 34 % av
60 Hz. Skillnaden mellan de två nya versionerna är liten. Andra
tester kördes delvis samtidigt och varje variant mättes en gång,
så det går inte att särskilja den andra ändringens effekt från
normal variation. Alla 25 kontrollbilder, XGKICK och ljudmätvärden
matchade baslinjen i båda fallen. Det är ingen kontroll av varje
ljudsample eller av hur bilden presenteras i UI-fönstret.

Det separata headless-provet med fast klocka och separat GS-tråd tog
67,96 s till 12 miljarder instruktioner, cirka 60 % av realtid över
hela sekvensen. Alla åtta PPM-filer matchade förra slutbygget bytevis.
Slutvärdena var 894 032 XGKICK, 2 719 582 GS-primitiver och Halted=0.

En ren export av EutherEmotion byggde utan varningar eller fel.
Alla 48 tester passerade även i separata körningar med
`DOTNET_EnableHWIntrinsic=0` respektive `1`. Nya tester jämför
triangeltäckning med kanttester per pixel, Z32 med heltalsdivision,
palettfärger med skalär modulering och bildutläsning över VRAM-gränsen.

## 2026-12-11 – Adaptiv EE-JIT och parallella bildrader

### JIT och schemaläggning

Den gamla kompilatorn kunde köra ett helt block även om bara en
instruktion återstod i tidssteget. Nu får båda körlägena högst 256
instruktioner per steg. Tolken tar korta rester, spårning och kalla
block. JIT kompilerar först efter 32 observationer vid en blockingång.
En tabell med 16 384 räknare begränsar minnet för observationer. Högst
8 192 kompilerade block sparas per system.

Varje kompilerat block ryms på en sida. Vid återanvändning jämförs
alla instruktionsord med den aktuella minnesmappningen. Det gör att
CACHE kan behålla oförändrad kod. Loopar med skrivningar lämnar den
kompilerade koden direkt efter en skrivning till samma fysiska sida,
MMIO eller en möjlig sidgräns. Testet för kodändring skriver om nästa
instruktion genom ett KSEG0-alias. Andra tester jämför hela EE-tillståndet
efter 1–257 instruktioner inklusive övergångar i hoppens delay slots.

### Försök med Gradius V

Jag körde 12 miljarder instruktioner med samma knappsekvens, klocka
och bilder som tidigare. Använd `--fixed-rtc 2026-12-11T22:33:40` och
`--threaded-gs`. Utelämna `--no-jit` för att testa kompilatorn.

| Variant | Sekunder | Instruktioner i kompilerad kod |
|---|---:|---:|
| Föregående version e1084edc med tolk | 67,96 | 0 |
| Adaptiv JIT som tömde cachen vid CACHE | 146,66 | 30 214 859 |
| JIT med kontroll av instruktionsord | 59,44 | 30 508 232 |
| Även loopar med kontrollerade skrivningar | 57,45 | 126 443 513 |

Under fem sekunder av det långsamma försöket låg cirka 48 % av
perf-proverna i libclrjit.so. Slutprovet genererade 1 439 kodblock,
ritade 10 291 grupper parallellt och nådde 894 032 XGKICK och
2 719 582 GS-primitiver med Halted=0. Alla åtta PPM-filer matchade
e1084edc bytevis i samtliga JIT-försök. Majoriteten av instruktionerna
hanteras fortfarande av tolken och dess genväg för vänteloopar.

### Parallell ritning

Med trådad GS och minst fyra logiska processorer samlas upp till 128
trianglar med samma ritläge. Vid minst 16 384 uppskattade pixlar och
32 rader kan upp till fyra trådar rita band om 16 rader. Varje band
behåller ritordningen. Alla band slutförs före nästa ändring av ritläget
eller överföring. Om färg, djup eller textur kan dela minne, eller om
en yta kan slå runt i VRAM, ritar GS trianglarna i följd.

I adaptertestet med tolk tog separat uppdelning av enskilda stora
trianglar 102,51 s till bildruta 2 500. Grupperade trianglar tog
97,05 s. Största vinsten var vid spelarvalet. De sista 500 bildrutorna
tog 25,13 s med grupper, mot 24,60 s i förra versionen. Försöket
visar ingen säker vinst för enbart parallell ritning under själva spelet.

### Slutkontroll

Jag upprepade det förlängda bantestet till 16 miljarder instruktioner
med trådad GS, fast klocka och samma knappsekvens i båda lägena.
JIT tog 123,27 s och tolken 126,52 s. Alla tio kontrollbilder från
7 till 16 miljarder var bytevis identiska. Bilden vid 14 miljarder
visade 720 poäng. Båda körningarna slutade med 2 350 283 XGKICK,
9 734 825 GS-primitiver, 24 031 parallella grupper och Halted=0.
Långtestet omfattar en större andel spel än provet till 12 miljarder.

Adaptertestet med slutbygget kördes samtidigt som långtesten. Det tog
97,04 s totalt och 26,21 s för bildruta 2 001–2 500. I den delen stod
DrawRows för cirka 58 % av CPU-proverna över alla trådar. Mätningen
inkluderar arbete som körs samtidigt på olika kärnor. Den andelen anger
därför inte hur stor del av väggtiden som kan sparas.

Ps2Adapter aktiverar nu JIT på värdar med dynamisk kompilering utanför
Android. Jag verifierade att `EUTHERDRIVE_PS2_DISABLE_JIT=1` aktiverar
tolken i samma bygge. UI, headless och adapterprovet använde identiska
EutherEmotion.Core.dll. En ren export av EutherEmotion byggde utan
varningar och klarade 52 av 52 tester. Alla 52 passerade även med
`DOTNET_PROCESSOR_COUNT=2 DOTNET_EnableHWIntrinsic=0`. UI-projektet
byggde med 504 varningar och 0 fel. Testet körde adaptern utan att
öppna ett UI-fönster. Android och fysisk handkontroll återstår.

En separat upprepning med perf avslutades med signal 15 efter 2 300
bildrutor. Vid nästa försök, utan perf och utan parallella långtester,
tog 2 500 bildrutor 91,02 s. De sista 500 tog 22,99 s, cirka 21,7
emulerade bildrutor/s. I båda fullständiga slutproven matchade alla
25 BGRA-bilder och ljudmätvärdena e1084edc. Referensen på 102,28 s
totalt och 24,60 s på banan kördes med perf. Skillnader i profilering
och samtidig CPU-belastning gör att tiderna bör ses som ungefärliga.

## 2026-12-12 – Mjukvarurendering på första banan

### Mätning av GS separat från resten av emulatorn

Jag körde adaptersekvensen ovan med baslinjen `e93584b8`. I en lokal
testkopia sparade jag VRAM efter bildruta 2 080 och anropen till
WriteInternalRegister under följande 70 bildrutor. Testet spelade upp
dem från samma VRAM med PRMODECONT=0 som vid inspelningen. Efter varje
bildruta tömdes kön och alla 4 MiB VRAM lades till i ett löpande
SHA-256-värde. Tidtagningen omfattar kommandon och köväntan. Inläsning
av loggen, kontrollsummor, CPU-emulering och bildutläsning ingår inte.

Spåret innehöll 372 052 primitiver. Startminnet och kommandona stannar
lokalt. Jag kontrollerade slutminnet mot den ursprungliga körningen.
Kontrollsumman över de 70 minnesbilderna var
`DB1863A92D31887717E3971E6A97AFDCA268B130717668796E19011F1D943032`.

### Ändringar

- Vid perspektivkorrigerade PSMT8- och PSMT4-texturer med Z16 eller
  Z16S kan ett underkänt djuptest hoppa över texturläsningen. Vägen
  används bara för GEQUAL, alfavillkoret större än noll med KEEP,
  modulering med hörnalfa 128 och maskerad alfa i PSMCT32. Alla
  skrivningar sker efter texturläsningen så att överlappande ytor
  fortfarande läses i samma ordning.
- Färg och djup stegas med heltal längs bildraden. S, T och Q
  interpoleras tillsammans med Vector128. Andra ritlägen använder
  den allmänna pixelberäkningen.
- Enfärgade trianglar med vanlig källalfa kan blanda två pixlar i
  ett 64-bitarsord. Enstaka pixlar vid kanterna går genom den vanliga
  vägen. Det här ritläget täckte 20 070 400 pixlar i inspelningen,
  motsvarande hela bilden en gång per bildruta.

### Kontroller

Två nya tester jämför hela VRAM mot den allmänna pixelberäkningen.
De använder de likvärdiga alfavillkoren större än noll respektive
skilt från noll. Fallen omfattar bland annat färgmasker, udda gränser,
VRAM som slår runt, varierande djup, Q som passerar noll och texturer
som delar minne med färg eller djup.

### Resultat

Varje variant kördes fyra gånger i en egen process. Första omgången
värmde upp .NET. Tabellen visar medianen av följande tre omgångar
för de 70 bildrutorna. Alla 16 omgångar gav samma kontrollsumma och
samma slutminne som inspelningen.

| Ritläge | e93584b8 | Ny version | Kortare tid |
|---|---:|---:|---:|
| Synkront | 2 572 ms | 1 659 ms | 35 % |
| Separat GS-tråd | 2 772 ms | 1 871 ms | 33 % |

Den separata GS-tråden har en kostnad för kö och synkronisering i
återspelningen. Under spel kan emuleringen av processorerna fortsätta
medan tråden ritar. GS-provet mäter bara renderingen, så procentsatserna
gäller inte hela emulatorn.

En ren export av EutherEmotion byggde utan varningar eller fel.
Alla 54 tester passerade med normala inställningar och med
`DOTNET_PROCESSOR_COUNT=2 DOTNET_EnableHWIntrinsic=0`. UI-bygget hade
504 varningar och 0 fel. Adapterprovet körde samma kärnbibliotek som UI.

Det förlängda bantestet med JIT, trådad GS och fast klocka tog
106,09 s till 16 miljarder instruktioner. Alla tio bilder matchade
e93584b8 bytevis. Slutvärdena var 2 350 283 XGKICK, 9 734 825
GS-primitiver och Halted=0. Adapterprovet tog 87,41 s till bildruta
2 500 och 21,51 s för de sista 500 bildrutorna. De här mätningarna
och GS-provet överlappade delvis.

En separat körning av adaptern utan de andra proven tog 86,41 s
totalt och 20,18 s för bildruta 2 001–2 500, cirka 24,8 emulerade
bildrutor/s. Motsvarande tider i e93584b8 var 91,02 och 22,99 s.
I båda slutproven matchade samtliga 25 BGRA-bilder, ljudmätvärden och
XGKICK-räknare den tidigare versionen. Tiderna är ungefärliga och
avser adaptern på Linux x64 utan öppet UI-fönster. Presentation och
ljudkvalitet på en fysisk Android-enhet har inte kontrollerats.

## 2026-12-12 – Palettgrafik och bildutläsning i Gradius V

Jag mätte väntan i `Flush()` separat från `GetFrameBuffer()` i
adaptersekvensen ovan. Mellan bildruta 501 och 1 000 tog väntan på
GS-kön över 10 s i `0bee7f7e`. I menyn ritas många rätvinkliga
trianglar med 4-bitars palett, konstant färg och Q=1.

### Ändringar och kontroller

- För skärmaxelparallella texturrutor med S och T i hörnen 0 eller 1
  beräknas U per kolumn, V per rad och färgen för de 16 palettvärdena
  per triangel eller radband. Texturindex läses i ritordning så att
  överlappande ytor fungerar. Den allmänna vägen hanterar bland annat
  perspektiv, djupskrivningar och utsnitt bredare än 256 pixlar.
- Den vanliga källalfablandningen kan kompileras direkt i pixelloopen.
  Övriga blandningslägen behåller den generella beräkningen.
- Vid utläsning av justerade PSMCT32-block byter SSSE3 plats på rött
  och blått med en bytepermutation. JIT-utskriften visade två
  `vpshufb` per åtta pixlar. Övriga processorer har kvar reservvägen.
- En ren Release-kopia klarade 55/55 tester med standardinställningar,
  med `DOTNET_EnableSSSE3=0` samt med `DOTNET_EnableHWIntrinsic=0`
  och två logiska processorer. Testerna jämför bland annat spegling,
  klippning, palettval, skrivmask och överlapp med den allmänna
  renderingen. Bildutläsningen jämförs även vid sista pixeln på varje rad.

### Mätningar på Linux x64

Samma lokala GS-metod som ovan användes för bildruta 721–790.
Tre trådade körningar med 10 360 primitiver gav en median på 1 548 ms
före och 696 ms efter ändringen. Slutminnet stämde och SHA-256 över
alla 70 VRAM-bilder var i båda fallen
`EA7E820EB7A5D4EBCD08E14EFC90F58E49452737A645DF992659BACD0DF74070`.
Även spåret med 372 052 primitiver på första banan behöll kontrollsumman
och samma slutminne.

| Mätning i Ps2Adapter | 0bee7f7e | Ny version |
| --- | ---: | ---: |
| Hela körningen, 2 500 bildrutor | 87,46 s | 75,36 s |
| Bildutläsning totalt | 5,88 s | 1,09 s |
| Väntan på GS, bildruta 501–1 000 | 10,67 s | 4,94 s |
| Första banan, bildruta 2 001–2 500 | 22,70 s | 20,07 s |

Alla 25 BGRA-stickprov matchade bytevis. SHA-256 över PCM-ljudet
stämde för samtliga 25 intervall om 100 bildrutor. Även XGKICK-talen
stämde. Tiderna är enskilda mätningar med varierande bakgrundslast.
Baslinjen kördes med perf och en tidigare separat mätning av samma
version tog 20,18 s på första banan. Hastigheten under spel ligger
alltså fortfarande runt 25 bildrutor/s. Öppet UI och fysisk Android
ingick inte i dessa mätningar.

Långprovet med fast klocka och 16 miljarder instruktioner gav samma
tio bilder som `0bee7f7e` vid 7–16 miljarder instruktioner, med
2 350 283 XGKICK, 9 734 825 GS-primitiver och Halted=0. Körningen
tog 114,51 s mot tidigare 106,09 s och överlappade UI-bygget och
andra tester. UI-byggets PS2-kärna matchade adapterprovets SHA-256.

## 2026-12-12 – EE-register, 128-bitars minnesåtkomst och längre JIT-block

LQ och SQ stod tillsammans för ungefär 10 % av de tolkade
instruktionerna i ett stickprov från första banan i Gradius V.
Stickprovet omfattade var 151:a tolkade körsekvens utanför tomgång
mellan 10 och 12 miljarder instruktioner.

- JIT lägger till den teckenutökade förskjutningen innan adressen
  avrundas nedåt till ett 16-bytesblock. LQ och SQ använder hela
  128-bitarsregistret. Minnesmappad I/O går via EeBus även för läsning
  till nollregistret.
- Raka block kan fortsätta efter en skrivning till en annan minnessida.
  Vid I/O, möjlig sidövergång eller skrivning till samma fysiska sida
  som koden hämtas nästa instruktion på nytt.
- Tolken använder direkta referenser till register i EeState. .NET kan
  lägga Step direkt i körslingan och nollställa hela nollregistret med
  en vektorskrivning. Detta gäller även när EE-JIT är avstängd.

Två nya testfall kontrollerar bland annat en kopieringsslinga med LQ
efter en förgrening, delade instruktionsbudgetar, en ändrad instruktion
via KSEG0 och antal I/O-anrop. Slingan jämför 512 kopierade värden
och hela EE-tillståndet med enkelstegning. En ren Release-kopia
byggde utan varningar. Alla 57 tester gick igenom med standardvärden
och med DOTNET_EnableHWIntrinsic=0 samt DOTNET_PROCESSOR_COUNT=2.

### Adapterprov

Testet använder Ps2Adapter, trådad mjukvaru-GS och EE-JIT på Linux
x64. Med första RunFrame numrerad 0 hålls vänster nere 427–436,
Start 875–882, 1119–1126 och 1383–1390 samt kryss 458–467,
1607–1614, 1831–1838, 2055–2062 och 2258–2265. Varje anrop följs
av GetAudioBuffer, Flush och GetFrameBuffer. Var hundrade bild sparas
lokalt och SHA-256 beräknas över alla PCM-värden i varje intervall.

| Första jämförelsen | 10836711 | Enbart ändrad EE-JIT | Även ändrad tolk |
|---|---:|---:|---:|
| Kompilerade instruktioner | 126 626 272 | 144 671 171 | 144 671 171 |
| Tid för 2 500 bilder | 75,36 s | 73,99 s | 64,79 s |
| Bild 2 001–2 500 | 20,07 s | 20,41 s | 17,37 s |

Alla 25 bilder, 25 PCM-kontrollsummor och XGKICK-räknare matchade
baslinjen i båda försöken. Bakgrundslasten varierade. Enbart ökad
JIT-täckning gav ingen tydlig tidsvinst på första banan.

### Långprov och integration

Med fast klocka och 16 miljarder instruktioner matchade alla tio
PPM-bilder från 7 till 16 miljarder instruktioner version 10836711
bytevis. Slutvärdena var 2 350 283 XGKICK, 9 734 825 GS-primitiver
och Halted=0. EE-JIT genererade 3 276 block som tillsammans körde
150 010 100 instruktioner. Långprovet överlappade byggen och tester.

UI-bygget hade 504 varningar och 0 fel. SHA-256 för PS2-kärnan i UI
var samma som i adapterprovet. Ps2Adapter använder fortfarande tolken
på Android. Mätningarna gäller Linux x64 utan öppet UI-fönster.

### Omtest utan samtidiga byggen eller andra testkörningar

Jag körde 10836711 och den nya kärnan i följd med samma adapter.
Hela provet tog 74,06 respektive 67,71 s. Bild 2 001–2 500 tog
19,72 respektive 17,32 s, cirka 25,4 och 28,9 emulerade bildrutor/s.
Samtliga 25 BGRA-bilder, PCM-kontrollsummor och XGKICK-tal matchade
även i omtestet. Väntan på GS i menyn under bild 501–1 000 ökade
från 4,31 till 5,05 s. Väntan mäter hur länge CPU-tråden står still
vid Flush och beror även på när den når anropet.

## 2026-12-12 – Synligt fönster och senare delen av första banan

### Fönstertest med ed24e8c4

Jag startade Release-bygget av EutherDrive.UI på Linux med sökvägen
till Gradius V som argument. OpenGL var aktivt för presentationen.
I första försöket blev spelbilden svart efter Konami-loggan. Processen
levde fortfarande. I andra försöket valde jag Yes med vänster och X,
tryckte Enter upprepade gånger under introt och bekräftade med X.
Huvudmenyn, spelarvalet och första banan syntes i fönstret. Skeppet,
fienderna och den rullande bakgrunden syntes även i senare bilder.

Med `EUTHERDRIVE_SPEEDLOCK_LOG=1` var medelvärdet av 16 mätvärden
i början av banan 30,0 emulerade bildrutor/s. I scener med många
fiender visade loggen periodvis 10–15. Andra lokala prov pågick
under delar av körningen. Värdena avser emulatorns takt. Antalet
unika bilder som nådde skärmen mättes inte.

### Separat diagnos av introt

Med samma handkontrollsekvens som i adapterprovet men utan tidiga
Start-tryckningar låg XGKICK kvar på 78 104 från bildruta 1 000 till
1 100 med Halted=0 och helsvart bild. Under bildruta 1 001–1 050
loggades 2 408 718 skrivningar till 0x10002000 och lika många läsningar
vardera från 0x10002010, 0x10002000 och 0x10002004. EeBus saknar
hantering för dessa adresser och returnerar noll. Kommandona
0x40000000 och upprepade 0x40000008 motsvarar FDEC i
[PS2tek, IPU I/O Registers och IPU Commands](https://psi-rockin.github.io/ps2tek/).
Videodekodningen återstår. Tidiga Start-tryckningar gör att det går
att testa spelgrafiken separat.

### Grafik efter bildruta 3 700

Jag spelade in GS-kommandon för bildruta 3 701–3 770 i en lokal
testkopia av ed24e8c4. Två ritlägen med konstant hörnfärg, 4-bitars
palett och skrivskyddat djup stod för cirka 40 miljoner täckta pixlar.
Det ena adderar källfärgen multiplicerad med alfa till målfärgen.

- GS förbereder dessa 16 palettbidrag före pixelberäkningen. Djuptestet
  kan hoppa över dolda pixlar och texturindex läses i ritordning.
  Additiv blandning använder mättad addition med bibehållen målalfakanal.
- U och V begränsas tillsammans med vektorinstruktioner. Konstant
  djup kan användas direkt utan division.
- Trådad GS kan samla 512 trianglar och dela oberoende rader mellan
  högst sex trådar vid minst 8 192 uppskattade pixlar och 32 rader.

Tre trådade återspelningar per variant med 701 600 primitiver gav
följande medianer. Alla omgångar matchade slutminnet och SHA-256 över
de 70 VRAM-bilderna var
`238216C5C71F1D59595C0F54A4DFFC3C23BF2E2F2D4FCCA381362C6673A0D7D0`.

| Variant | Tid för GS |
|---|---:|
| ed24e8c4 | 4 455 ms |
| Vektorberäkningar och ändrad arbetsfördelning | 4 097 ms |
| Även palettberäkning med skrivskyddat djup | 3 060 ms |

### Kontroll med hela emulatorn

I två längre adapterkörningar tog bildruta 3 401–3 700 först 24,08 s
och sedan 19,36 s, motsvarande cirka 12,5 respektive 15,5 emulerade
bildrutor/s. Till bildruta 3 700 tog det totalt 134,93 respektive
134,76 s. För bildruta 2 001–2 500 tog det 15,62 respektive 21,94 s.
Körningarna överlappade andra prov och byggen i olika grad och hade
olika mätkod. Det går därför inte att fastställa en vinst för hela
spelet utifrån dessa tider.

Alla 37 BGRA-stickprov samt mätvärden för ljud och XGKICK matchade
den tidigare körningen. De första 25 PCM-kontrollsummorna matchade
också det separata adapterprovet i ed24e8c4. Den slutliga PS2-kärnan
gav samma SHA-256 över VRAM och samma slutminne för samtliga tre
GS-spår (meny, tidig och senare del av banan). En ren Release-kopia
klarade 58/58 tester i normalt läge och med hårdvaruinstruktioner
avstängda samt två logiska processorer. UI-bygget hade 504 varningar
och 0 fel. Kärnans SHA-256 matchade adapterprovets.

Jag öppnade även det nya UI-bygget med samma startsekvens. Första
banan syntes med skepp och fiender. Tre tidiga mätvärden var 32,7,
35,6 och 34,0 emulerade bildrutor/s. Det är ögonblicksvärden under
spel och ingen mätning av hela banan.

## 2026-12-12 – VU1 och fördelning av bildrader

Målet 60 emulerade bildrutor/s ger cirka 16,67 ms per bildruta.
Jag profilerade trådarna separat med perf vid 499 Hz under bildruta
3 001–3 800 i Gradius V. Med 7b1494a2 låg ungefär 40 % av proverna
på emuleringstråden i VU1:s mikrokod, 16 % i EeJit.RunBlock och
15 % i EeInterpreter.ExecuteInstruction. På övriga trådar låg cirka
60 % i DrawIndexedSpan. Procenttalen avser samplad CPU-tid per
trådgrupp. Trådarna kan arbeta samtidigt.

### Ändringar

- VU1 använder 16 förberäknade masker för VF, ACC och SQ. Klippningen
  jämför XYZ parallellt och flätar ihop de sex teckenbitarna.
  Instruktionspar med NOP behåller tidsräkning och fördröjda hopp.
  Hoppmålet returneras direkt från ExecuteLower. Adress noll är
  fortsatt giltig och JALR läser målet före eventuell överskrivning.
- Trådad GS delar oberoende ytor i band om åtta rader. Gränsen för
  parallellt arbete är 4 096 uppskattade pixlar och 16 rader. Högst
  tio trådar får delta, begränsat av antalet logiska processorer.
  Bandhöjden styr både uppdelningen och vilka rader som ritas.

### Isolerade prov på Linux x64

Ett lokalt prov körde 100 000 omgångar av 256 VU1-par med bland annat
maskerade beräkningar, lagring, läsning och klippning. Efter uppvärmning
var medianen av tre mätningar 658 ms i 7b1494a2, 491 ms med vektormasker,
klippning och NOP-hantering samt 440 ms även med ändrad hoppbehandling.
Tiderna gäller just detta syntetiska arbetsprov.

GS-spåret från bildruta 3 701–3 770 tog 2 817 ms i median med tidigare
bandindelning och 2 593 ms med den nya, tre trådade körningar vardera.
En tidig försöksversion hade olika bandhöjd i uppdelning och ritning.
Kontrollen av VRAM upptäckte avvikelsen och resultatet förkastades.
Efter korrigering matchade alla tre kontrollsummor och slutminnen.
En separat specialisering av DrawIndexedSpan gav liten skillnad och
utelämnades.

En ren Release-kopia byggde utan varningar. Samtliga 60 testfall
passerade både med standardinställningarna och med två logiska
processorer och DOTNET_EnableHWIntrinsic=0. Testerna jämför alla
16 skrivmasker bitvis, även för bevarade NaN-värden och negativ nolla,
samt förgrening över slutet av mikrominnet och JALR med samma käll-
och länkregister.

### Profilering av hela adaptern

Med perf under de sista 800 bildrutorna tog det första paret 142,28
respektive 119,51 s till bildruta 3 800. Det öppna spelfönstret var
fortfarande igång under den första mätningen och stängdes innan
den andra. Dessa tider har därför olika bakgrundslast.

Med den nya koden stod VU1:s tre exekveringsmetoder för cirka 34 %
av proverna på emuleringstråden. DrawIndexedSpan stod för cirka 50 %
av proverna på övriga trådar. Antalet prover utanför emuleringstråden
ökade från cirka 46 000 till 67 000 vid samma samplingsfrekvens.
Fler samtidiga arbetstrådar kostar CPU-tid. Resultaten på värden med
28 logiska processorer behöver följas upp på maskiner med färre kärnor.

### Omtest med en körning i taget

Samma adapter och knappsekvens kördes i följd utan perf, öppet
spelfönster eller samtidiga byggen. Endast EutherEmotion.Core.dll
byttes mellan versionerna. Tiderna omfattar ljud och bildutläsning.

| Bildrutor | 7b1494a2 | Ny version | Emulerade bilder/s före och efter |
|---|---:|---:|---:|
| 1–3 800 | 134,70 s | 113,74 s | 28,2 → 33,4 |
| 2 001–2 500 | 16,10 s | 14,39 s | 31,1 → 34,7 |
| 3 001–3 800 | 44,44 s | 38,75 s | 18,0 → 20,6 |
| 3 401–3 700 | 19,14 s | 16,55 s | 15,7 → 18,1 |

I samtliga fyra körningar matchade alla 38 BGRA-stickprov bytevis,
liksom SHA-256 för hela PCM-strömmen uppdelad i 100-bildsintervall
samt XGKICK-räknarna. Det är en tidmätning per version i omtestet.
Den tunga sekvensen tog cirka 55 ms per bildruta även efter ändringen.
60 bilder/s skulle kräva att den går ungefär 3,3 gånger så snabbt.

Testet för bandgränser jämför seriell och trådad ritning med klippta
ytor på 15–33 rader. Menyn och båda banspåren behöll kontrollsummorna
för hela VRAM och samma slutminne. UI-bygget hade 504 varningar och
0 fel. PS2-kärnans SHA-256 matchade den testade versionen. Ingen ny
mätning i öppet UI eller på Android ingår i omtestet.

## 2026-12-12 – OpenCL för bakgrunder och snabbare VU1-minnesåtkomst

På Linux med trådad GS, SIMD och minst fyra tillgängliga processorer
kan `EUTHEREMOTION_GPU=1` aktivera OpenCL. UI använder redan trådad GS för
PS2. I EutherEmotion.Headless behövs även `--threaded-gs`. Fältet `gpu`
visar hur många av de parallella grupperna som slutfördes på grafikkortet.

Första versionen hanterar stora triangellistor med PSMT4, STQ, jämn färg
per triangel, PSMCT32 med skyddad alfa, skrivskyddat Z16 eller Z16S,
GEQUAL och transparenta texlar som kastas. Den klarar även additiv
blandning med ALPHA 0x48. Varje GPU-tråd följer ritordningen för en
pixel. CPU och GPU använder samma sidtabeller och förberäknade palett.
Överlappande ytor, andra ritlägen och små grupper går till CPU:n.
Kärnan kopierar in bildyta, djup och textur för varje grupp och hämtar
tillbaka bildytan före nästa grupp. Först efter lyckad läsning ändras
emulatorns grafikminne. OpenCL-fel stänger av GPU-vägen för den instansen.

VU1 hanterar LQ och SQ i huvudslingan och håller programräknaren lokal.
XGKICK publicerar räknarna innan GIF kan utlösa ett avbrott. Testerna
täcker negativ adress, maskerad laddning, avbrott och E-bitens
fördröjningsplats vid steggränsen.

Kör från EutherEmotion med OpenCL-drivrutin och ett kompatibelt grafikkort
för att kräva att palettestet verkligen använder GPU:n.

```sh
dotnet build -c Release -p:N64LiveGpu=true
EUTHEREMOTION_GPU=1 EUTHEREMOTION_REQUIRE_GPU=1 dotnet EutherEmotion.Tests/bin/Release/net8.0/EutherEmotion.Tests.dll
```

### Gradius V på Linux x64 med RTX 4090

Samma skriptade inmatning via Ps2Adapter utan öppet fönster, en körning
per version. Jämförelsen använder den tidigare mätningen av a45d53bc.

| Version | Bildruta 2 001–2 500 | Bildruta 3 401–3 700 | Totalt 3 800 bildrutor |
| --- | ---: | ---: | ---: |
| a45d53bc | 14,39 s (34,7/s) | 16,55 s (18,1/s) | 113,74 s |
| Ny VU1 och OpenCL | 16,84 s (29,7/s) | 15,09 s (19,9/s) | 114,16 s |

GPU:n slutförde 1 537 grupper. Alla 38 BGRA-stickprov stämde bytevis.
SHA-256 för ljudet i samtliga 38 intervall och XGKICK-räknarna matchade.
Tre separata GS-spår om 70 bildrutor vardera behöll samma sammanlagda
SHA-256 för hela VRAM efter varje bildruta samt identiskt slutminne.
Menyspåret och det tidiga banspåret använde CPU. Det sena banspåret
körde 210 grupper på GPU. Det går därför inte att tillskriva skillnaden
vid banstarten GPU:n utifrån tidsprovet. CPU är fortsatt standard.
Nästa mätning bör separera kopiering, väntan på GPU och beräkningstid
innan fler ritlägen flyttas över.

Ett separat VU1-prov med 25,6 miljoner blandade instruktionspar tog
454,05 ms före och 357,37 ms efter ändringen, median av tre varma
körningar. De observerade registren och räknarna stämde överens.

61 av 61 tester gick igenom i vart och ett av fyra lägen med standardval,
krav på GPU, två processorer utan hårdvaruintrinsics samt OpenCL aktiverat
med saknad drivrutin. PS2-bygget gav noll varningar och fel. UI-bygget gav
504 varningar och noll fel. PS2-kärnans SHA-256 var identisk i UI och
adapterprovet. Ingen ny körning i öppet fönster eller på Android ingår.

## 2026-12-12 – Färre överföringar och delad PSMT8-palett

Jag instrumenterade OpenCL-anropen lokalt i f7459729 och lade till
`clFinish` före återläsningen för att mäta väntan separat. På det sena
GS-spåret från Gradius V, bildruta 3 701–3 770, fick jag följande
medianer för 210 grupper på RTX 4090.

| Moment | Tid per grupp |
| --- | ---: |
| Ladda upp ytor och trianglar | 535 µs |
| Starta GPU-beräkningen och vänta tills den är klar | 43 µs |
| Läs tillbaka bildytan | 328 µs |
| Kopiera resultatet till emulerat VRAM | 206 µs |

Tiderna inkluderar värdprogrammets anrop och väntan. Den extra
synkroniseringen användes bara i mätbygget.

Alla tre PSMT4-grupper per bildruta läste samma ytor. Den första gränsen
uppstod när spelet slog på additiv blandning, den andra när kön fyllde
ett block med 2 048 kommandon. Nu följer blandningsflaggan med varje
triangel. När ALPHA ändras avslutas gruppen om tidigare trianglar skulle
påverkas. Fulla köblock kan fortsätta samma grupp tills ritläget ändras,
triangellistan fylls eller VBlank eller Flush avslutar den. En explicit
avslutning fungerar även när sista blocket är precis fullt.

På de 70 bildrutorna minskade antalet PSMT4-körningar från 210 till 70.
Per bildruta gick överföringen av bildyta i båda riktningarna, djup och
textur från 8,30 till 2,77 MiB för det lagret, exklusive triangeldata.

En andra grupp med PSMT8 kan nu använda grafikkortet när alla hörn har
samma färg och alla trianglar använder samma blandningsläge. Då skuggas
256 palettvärden en gång med rätt indexordning för CSM1 eller CSM2.
CPU:ns parallella ritning använder också den förberedda paletten.
På det sena spåret tillkom 70 sådana GPU-körningar, totalt 140.

### Hela spelet med samma skriptade inmatning

Ps2Adapter med OpenCL på Linux x64 utan öppet fönster, en körning per
version. Referensen kördes först.

| Version | Bildruta 2 001–2 500 | Bildruta 3 401–3 700 | Totalt 3 800 bildrutor | GPU-grupper |
| --- | ---: | ---: | ---: | ---: |
| f7459729 | 15,50 s (32,3/s) | 15,70 s (19,1/s) | 114,75 s | 1 537 |
| Samlad ritning och PSMT8 | 14,76 s (33,9/s) | 17,66 s (17,0/s) | 118,98 s | 942 |

Båda körningarna matchade samtliga 38 tidigare BGRA-stickprov bytevis,
SHA-256 för alla PCM-intervall och XGKICK-räknarna. Under slutet av
den andra körningen belastade en annan länkning ungefär 14 logiska
processorer. Tidsprovet kan därför inte isolera ändringens effekt på
hela spelet.

62 av 62 tester gick igenom med standardval, krav på GPU, två processorer
utan SIMD samt med OpenCL aktiverat och drivrutinen dold. Nya tester täcker
PRIM och PRMODE, ALPHA-byte efter blandning, exakt fulla köblock vid
VBlank och Flush samt PSMT8 med båda palettordningarna och Z16-varianterna.

### Upprepade grafikprov

Det sena GS-spåret kördes med OpenCL i ordningen gammal, ny, ny, gammal.
Varje process ritade samma 70 bildrutor tre gånger. Samtliga tolv prov
gav identisk SHA-256 över samtliga VRAM-avläsningar och identiskt slutminne.
Tid för att beräkna kontrollsumman ingår inte.

| Version | Första provet per process | Fyra varma prov | Median varm |
| --- | --- | --- | ---: |
| f7459729 | 2 654 och 2 573 ms | 2 345, 2 372, 2 387, 2 486 ms | 2 379 ms |
| Samlad ritning och PSMT8 | 2 391 och 2 443 ms | 2 083, 2 133, 2 025, 2 039 ms | 2 061 ms |

Tiden för GS-kommandona minskade med 13,4 procent i median efter
uppvärmning. Testet omfattar enbart grafiken. PS2-lösningen byggde utan
varningar och fel. UI-bygget hade 504 varningar och noll fel. SHA-256 för
PS2-kärnan i UI matchade den som användes i adapterprovet.

Efter att länkningen var klar kördes samma nya binär och inmatning igen.
Banstarten tog 15,39 s (32,5 bilder/s), den tunga delen 14,34 s
(20,9 bilder/s) och hela körningen 110,63 s. Även omtestet gav 942
GPU-grupper, samma 38 bildstickprov, ljud och XGKICK-räknare.
Menyspåret och det tidiga GS-spåret stämde också för hela VRAM och
slutminnet. Spridningen mellan körningarna gör att grafikprovet ger
säkrare stöd för en tidsvinst än de enskilda mätningarna av hela spelet.

## 2026-12-12 – Adaptiv VU1-kompilering och skrivbart Z16 i OpenCL

VU1 räknar anrop till varje startadress. Efter 128 träffar kan ett
block med 4–32 instruktionspar kompileras till en .NET DynamicMethod.
Minnesoperationer får konstanta operander och tomma instruktioner kan
utelämnas. Övriga beräkningar använder samma funktioner som tolken.
En avslutande gren lämnar sitt mål till tolken. E-biten, fördröjda hopp
och XGKICK hanteras där så att GIF-avbrott ser rätt PC och antal par.

EE och VIF kan byta mikrokod. Därför jämförs hela blocket bytevis med
aktuellt kodminne innan det används, och blocket måste rymmas inom den
återstående stegbudgeten. Högst 1 024 block genereras mellan återställningar.
På plattformar utan stöd för dynamisk kompilering används tolken.
`--no-jit` i EutherEmotion.Headless stänger av både EE- och VU1-kompilering.
VU1-raden visar antalet kompilerade par och genererade block.

I det syntetiska VU1-provet med 25,6 miljoner par per omgång sjönk
mediantiden för tre varma omgångar från 376 till 268 ms med JIT.
Registervärden och räknare i provet stämde överens.

OpenCL kan nu rita PSMT4 och PSMT8 med interpolerad RGB, modulerad
texturfärg och skrivbart Z16 eller Z16S. För detta krävs bland annat
GEQUAL, alfa 128 vid hörnen och avstängd blandning. Transparenta texlar
lämnar djupet orört. Varje pixel behåller sitt senaste godkända djup
under hela gruppen. Bildyta och djup publiceras tillsammans först när
båda återläsningarna har lyckats. Hela sidrader ovanför gruppens första
skärmrad undantas från överföringarna.

### Gradius V med OpenCL på RTX 4090

Samma inmatning via Ps2Adapter under 3 800 bildrutor på Linux x64 utan
öppet fönster. Första raden är föregående omtest med 7233f6ad. Varje
rad avser en körning.

| Version | Bildruta 2 001–2 500 | Bildruta 3 401–3 700 | Totalt | GPU-grupper |
| --- | ---: | ---: | ---: | ---: |
| 7233f6ad | 15,39 s (32,5/s) | 14,34 s (20,9/s) | 110,63 s | 942 |
| VU1-JIT med tidigare OpenCL | 14,13 s (35,4/s) | 13,62 s (22,0/s) | 106,03 s | 942 |
| VU1-JIT med skrivbart Z16 från 65 536 pixlar | 14,80 s (33,8/s) | 14,61 s (20,5/s) | 109,38 s | 3 103 |
| VU1-JIT med skrivbart Z16 från 131 072 pixlar | 14,55 s (34,4/s) | 14,26 s (21,0/s) | 110,20 s | 1 316 |

Alla tre nya versioner körde 836 911 209 av 962 144 169 par i 57
kompilerade block (87,0 procent) utan träff på steggränsen. Alla 38
bildstickprov matchade bytevis. SHA-256 för hela PCM-strömmen uppdelad
i 100-bildsintervall och räknarna för XGKICK matchade också. Skillnaden
mellan två enskilda körningar kan påverkas av annan belastning.

### Val av gräns för skrivbart djup

Jag jämförde ritningen separat med det sena GS-spåret i ordningen
tidigare OpenCL, utökat, utökat, tidigare. Varje process ritade tre
omgångar om 70 bildrutor. Alla tolv körningar matchade kontrollsumman
för hela VRAM och slutminnet. Medianen av de fyra varma omgångarna
var 2 004 ms med 140 GPU-grupper och 2 139 ms med 286 GPU-grupper.
Gränsen på 65 536 uppskattade pixlar var alltså för låg för skrivbart
djup på den här sekvensen. Den extra återläsningen av djupytan kostar
tid även när få pixlar ändras.

Slutversionen kräver minst 131 072 uppskattade pixlar för skrivbart
djup. Gränsen är en försiktig avvägning utifrån de testade grupperna.
Den exakta brytpunkten för olika grafikkort är okänd. Större grupper
testas med syntetiska överlappande trianglar för både PSMT4 och PSMT8,
med och utan bortklippta sidrader.

Med den högre gränsen gick 140 grupper till GPU:n i det sena spåret.
Alla tre GS-spår om 70 bildrutor matchade tidigare VRAM-kontrollsummor
och slutminne. I hela spelet gav ändringen ingen säker total tidsvinst.
CPU är fortsatt standard för GS.

63 av 63 tester passerade med standardval, GPU-krav, två processorer
utan SIMD samt dold OpenCL-drivrutin. Testerna jämför bland annat
kompilerad VU1 med tolk vid kodbyte, hopp, stegbudget och GIF-avbrott.
PS2-lösningen byggde utan varningar eller fel. Slutligt inkrementellt
UI-bygge hade noll fel och en NU1902-varning för SharpCompress 0.36.0.
SHA-256 för PS2-kärnan i UI matchade slutprovet. Ingen ny körning i
öppet fönster eller på Android ingår.

## 2026-12-12 – Direkt SIMD-kod för VU1 och köade OpenCL-överföringar

I VU1-provet med 256 instruktionspar visade .NET:s maskinkodsutskrift
211 anrop till ExecuteUpper och 63 till ExecuteLower i de åtta genererade
blocken från ce2c3417. Ett första försök att få värdens JIT att infoga
hela instruktionsvalet i blocket ökade antalet anrop till andra hjälpfunktioner
och försämrade provtiden. Det försöket togs bort.

Nu väljer kompilatorn vektoroperation, register och komponent när den
bygger blocket. Den skickar separata multiplikationer och additioner till
.NET för att bevara avrundningen. Konvertering och CLIP delar kod med
tolken. ILW, ISW, IADDIU och ISUBIU använder en mindre gemensam funktion.
VI0 återställs efter första paret, sedan när heltalsregistret kan ha ändrats.

Samma åtta block saknade anrop tillbaka till Vu1Unit i den nya
maskinkodsutskriften på x64. Det syntetiska provet med 25,6 miljoner par
per omgång gick från cirka 270 till 105 ms i median av tre varma omgångar.
Ett nytt test jämför 64 funktionsfält och 128 specialkoder med tolken,
inklusive reservvägen för okända operationer. Testet kontrollerar även
heltalsöverföring vid minnesgränsen och VI0 efter adressökning.

OpenCL använder en ordnad kommandokö. Uppladdning av färger, bildyta,
djup, textur och trianglar samt eventuell återläsning av djup köas utan
blockering. GS-tråden väntar vid den sista läsningen av bildytan. Alla
minnesadresser hålls fasta under hela gruppen. Vid fel töms kön innan
minnet frigörs för flytt och CPU:n tar över med oförändrat VRAM.

### Gradius V, kontroll och ändringar var för sig

Samma inmatning via Ps2Adapter under 3 800 bildrutor på Linux x64 med
RTX 4090 och OpenCL. En körning per version, utan öppet fönster.

| Version | Bildruta 2 001–2 500 | Bildruta 3 401–3 700 | Totalt |
| --- | ---: | ---: | ---: |
| ce2c3417 | 14,86 s (33,6/s) | 13,91 s (21,6/s) | 108,60 s |
| Direkt SIMD-kod | 14,42 s (34,7/s) | 14,42 s (20,8/s) | 108,90 s |
| Direkt SIMD-kod och köade överföringar | 13,58 s (36,8/s) | 14,13 s (21,2/s) | 106,73 s |

Alla tre körningar matchade 38 tidigare BGRA-stickprov bytevis, SHA-256
för samtliga ljudintervall och räknarna för XGKICK. De körde 836 911 209
av 962 144 169 par i 57 kompilerade block, utan träff på steggränsen.
Antalet GPU-grupper var 1 316 i alla tre fallen. Skillnaden i totaltid
är liten jämfört med vinsten i det syntetiska VU1-provet.

I ordningen gammal, ny, ny, gammal med tre omgångar per process tog det
sena GS-spåret i median 2 079 ms före och 2 111 ms efter ändringen för de
fyra varma omgångarna per version. Samtliga tolv omgångar gav samma
SHA-256 för hela VRAM över 70 bildrutor och samma slutminne.

Ett separat instrumenterat bygge växlade mellan blockerande och köade
överföringar i samma ordning. Medianer i µs för 140 varma grupper per
kombination. Tiden börjar vid första uppladdningen och slutar vid sista
återläsningen. Den sista kolumnen beräknas per grupp före medianen.

| Yta och köläge | Uppladdningsanrop | Starta beräkning och läsa tillbaka | Totalt |
| --- | ---: | ---: | ---: |
| PSMT4 blockerande | 635 | 471 | 1 105 |
| PSMT4 köat | 120 | 981 | 1 099 |
| PSMT8 blockerande | 572 | 420 | 1 001 |
| PSMT8 köat | 113 | 884 | 1 003 |

Alla åtta instrumenterade prov behöll samma grafikminne. Antalet explicita
väntetillfällen minskade till ett per grupp. Den sammanlagda väntan
flyttade i huvudsak till återläsningen. De två serierna med grafikprov
visar ingen säker tidsvinst. För fortsatt arbete är det värt att undersöka
vilka ytor som kan ligga kvar på grafikkortet mellan ritgrupper.

Menyspåret och det tidiga banspåret matchade också tidigare VRAM-kontroller.
64 av 64 tester passerade i fyra lägen med standardval, krav på GPU,
två processorer utan SIMD samt dold OpenCL-drivrutin. PS2-lösningen byggde
utan varningar eller fel. UI-bygget hade 504 varningar och noll fel.
PS2-kärnans SHA-256 i UI matchade slutprovet. Ingen ny mätning i öppet
fönster eller på Android ingår.

## 2026-12-12 – Återanvändning av GS-ytor och kompilerade EE-anrop

OpenCL behåller innehållet i grafikminnet mellan ritgrupper. För varje yta
jämför kärnan aktuella byte med en lokal kopia av grafikkortets innehåll.
En giltighetsmarkering per 256 byte täcker även texturer som börjar mitt
på en sida. Vid en direkt ändring genom VRAM-vyn laddas ytan upp igen
eller fylls på kortet om alla 32-bitarsord är lika. Skrivna ytor läses
fortfarande tillbaka efter varje grupp så att CPU-renderaren kan ta över.

I grafikspåret för bildruta 3 701–3 770 kördes 140 grupper på RTX 4090.
Av 236 257 280 byte för färg, djup och texturer laddades 109 051 904 upp,
120 422 400 fylldes på grafikkortet och 6 782 976 återanvändes direkt.
Det minskade uppladdningen av dessa ytor med 54 procent. Räknarna i
`--threaded-gs` omfattar varken paletter, trianglar eller återläsning.
Alla tre grafikspår gav samma VRAM-hash som tidigare.

EE-profilen visade återkommande anrop och returer i tolkad kod. JIT
hanterar nu J, JAL, JR, JALR samt BEQ och BNE till andra block. Målet
läses före instruktionen i fördröjningsplatsen. En skrivning där tvingar
fram ny kodkontroll även vid hopp tillbaka till samma block.

Ett syntetiskt anropsprov körde 100 000 omgångar à 256 instruktioner.
Slingan innehöll JAL, JR, BNE, fyra ADDIU och en SW i returens
fördröjningsplats. Körordningen var gammal, ny, ny, gammal med fyra
mätningar per process. Efter första uppvärmningen i varje process blev
medianerna 311 respektive 189 ms för gammal och ny kod. Slutadress och
lagrat värde stämde. Det här provet isolerar korta anrop.

Gradius V med samma styrsekvens, Ps2Adapter utan fönster, OpenCL på.
En körning per version utan profilerare, ny följd av gammal. DLL-filerna
verifierades med SHA-256. En felaktigt startad kontroll avbröts och uteslöts.

| Mätning | bff35f1e | Ny kärna |
| --- | ---: | ---: |
| 3 800 bildrutor | 110,14 s | 113,38 s |
| 2 001–2 500 | 33,9 bilder/s | 33,3 bilder/s |
| 3 401–3 700 | 20,7 bilder/s | 20,9 bilder/s |
| Kompilerade EE-instruktioner | 154 894 454 | 308 215 924 |

Samtliga 38 sparade BGRA-bilder och ljudhashar för 38 block om 100
bildrutor matchade. Båda körde 1 316 GPU-grupper och 962 144 169 VU1-par
utan träff på steggränsen. Totaltiden ökade 2,9 procent i detta prov.
Bakgrundslasten varierade. Ingen säker vinst för spelet kan utläsas.
Nästa jämförelse bör mäta EE- och GS-ändringarna separat.

66 av 66 tester godkända i standardläge, med obligatorisk GPU, med två
processorer utan SIMD samt med dold OpenCL-drivrutin. PS2-lösningen byggde
utan varningar eller fel. UI byggde med 504 varningar och noll fel och
innehöll samma PS2-kärna som spelprovet. Android har inte provats här.

## 2026-12-12 – Kolumnadresser för indexerade trianglar

### Kontroll av föregående ändringar

Två separata Release-byggen utgick från `ef9170ad`. Det första använde
OpenCL-koden från `bff35f1e` och det andra använde EE-JIT från samma
äldre version. Samma styrsekvens i Ps2Adapter med OpenCL aktiverat kördes
utan fönster. Kärnans SHA-256 kontrollerades i respektive testkatalog.

| Ändring sedan bff35f1e | 3 800 bildrutor | 2 001–2 500 | 3 401–3 700 |
| --- | ---: | ---: | ---: |
| Enbart EE-JIT | 114,78 s | 13,94 s | 16,49 s |
| Enbart OpenCL | 129,37 s | 19,42 s | 14,31 s |

Båda matchade alla 38 BGRA-kontroller och samtliga ljudblock i kontrollen
från föregående försök. Andra byggen belastade datorn olika mycket under
körningarna. Tiderna räcker därför inte för att fördela den tidigare
skillnaden på EE och OpenCL.

### Isolerad rendering av bildruta 3 701–3 770

För PSMCT32, Z16 och Z16S använder X och Y skilda bitar i adressen inom
en sida. Tre tabeller med 2 048 kolumnförskjutningar vardera kostar totalt
24 KiB. Den indexerade pixelrutinen tar fram radadressen en gång, lägger
till kolumnens förskjutning och sköter Z-blockordning och omslag vid 4 MiB.
PSMT4 och PSMT8 behåller sin ordinarie texturadressering.

Spåret innehåller 3 203 097 registerskrivningar och 701 600 primitiver.
OpenCL var avstängt. Varje process körde spåret två gånger. Med trådad
GS var ordningen A, B, C, C, B, A. Tabellen visar medelvärdet för andra
varvet i respektive process. En separat serie med seriell GS på logisk
CPU 10 mätte användarlägets instruktioner för hela processen inklusive
start, båda varven och hashning med `perf stat`.

| Variant | Trådad GS | Seriell GS, andra varvet | Instruktioner, miljarder |
| --- | ---: | ---: | ---: |
| A, ef9170ad | 2 235 ms | 3 432 ms | 73,02 |
| B, kolumntabeller | 1 993 ms | 2 888 ms | 64,01 |
| C, även separata kodvägar för skrivbart och låst Z | 2 056 ms | 2 808 ms | 64,13 |

B minskade instruktionerna med 12,3 procent och tiden i det trådade
provet med 10,9 procent. C gav blandade resultat och lämnades utanför.
Alla 18 varv hade samma samlade SHA-256 för grafikminnet vid varje
bildgräns och samma slutminne som referensen.

### Gradius V med OpenCL och trådad GS

Ps2Adapter kördes först med B och direkt därefter med A, båda utan
fönster. SHA-256 för respektive laddad kärnfil kontrollerades.

| Mätning | ef9170ad | Kolumntabeller |
| --- | ---: | ---: |
| 3 800 bildrutor | 111,52 s | 109,23 s |
| 2 001–2 500 | 34,1 bilder/s | 34,8 bilder/s |
| 3 401–3 700 | 20,7 bilder/s | 22,9 bilder/s |

Tiden för de 300 tunga bildrutorna sjönk från 14,49 till 13,12 s,
motsvarande 10,4 procent högre bildfrekvens. Totaltiden sjönk 2,1 procent.
Det är en körning per version på delad maskin. Samtliga 38 sparade bilder
och ljudhashar för 38 block om 100 bildrutor matchade. Båda körde 1 316
GPU-grupper och 962 144 169 VU1-par utan träff på steggränsen.

67 av 67 tester passerade i standardläge, med obligatorisk GPU, med två
processorer utan SIMD samt med dold OpenCL-drivrutin. Det nya testet
kontrollerar både färg och djup över VRAM-gränsen för Z16 och Z16S mot
den generella pixelrutinen. PS2-lösningen byggde utan varningar eller fel.
UI-bygget hade 504 varningar och noll fel. Kärnfilen i UI matchade
spelprovet med SHA-256. Android och öppet fönster ingick inte.

## 2026-12-12 – Åtta perspektivprojektioner samtidigt

I mjukvaru-GS för PSMT4 och PSMT8 med Z16 eller Z16S beräknas nu
texturkoordinater för åtta pixlar per vektor när raden har minst 16 täckta
pixlar och värden har hårdvarustöd för Vector256. Kortare rader och
maskiner utan detta stöd fortsätter på den tidigare kodvägen. Varje
vikt summeras i samma ordning som tidigare och Q lika med noll använder
triangelns area. Den sista vektorns extra koordinater ignoreras. Själva
texturläsningen ligger kvar efter djuptestet, i pixelordning, så att
överlappande ytor kan se föregående skrivningar. Raden använder högst
8 KiB tillfälligt stackutrymme.

### Grafikspår utan OpenCL

Samma 70 bildrutor från 3 701 till 3 770 som i föregående prov med
3 203 097 registerskrivningar. A är `862363c0`, B beräknar U och V i
vektorer och C beräknar även textursida och index i vektorer. Den
seriella mätningen körde två varv per process på logisk CPU 10 med
`perf stat`. Instruktionerna gäller hela processen inklusive hashning.
Tiden gäller andra varvet utan hashning. Trådad GS kördes i ordningen
A, B, C, C, B, A. Båda tiderna för andra varvet redovisas per variant.

| Variant | Seriell GS | Instruktioner, miljarder | Trådad GS |
| --- | ---: | ---: | ---: |
| A | 3 167 ms | 63,78 | 1 955 och 1 717 ms |
| B | 2 647 ms | 60,71 | 1 615 och 1 802 ms |
| C | 2 522 ms | 59,35 | 1 766 och 1 706 ms |

B hade lägst medeltid med trådad GS och återanvänder texturadresseringen.
Medeltiden sjönk 6,9 procent från A till B, med märkbar variation mellan
körningarna. C var snabbast i det seriella provet och behölls enbart som
experiment. Alla 18 varv gav samma sammanlagda hash av grafikminnet vid
bildgränserna samt samma slutminne som referensen.

### Gradius V, Ps2Adapter utan fönster med OpenCL på RTX 4090

Körordningen var A, B, A med samma knappsekvens. I första kontrollen
tog bildrutorna 3 401–3 500 och 3 501–3 600 hela 10,88 och 14,30 s.
I andra kontrollen tog de 5,01 och 4,75 s. Orsaken till avvikelsen är
okänd. Båda kontrollerna laddade samma kärnfil enligt SHA-256.

| Version | 3 800 bildrutor | 2 001–2 500 | 3 401–3 700 |
| --- | ---: | ---: | ---: |
| Första kontroll A | 133,70 s | 33,5 bilder/s | 9,7 bilder/s |
| SIMD B | 108,94 s | 34,6 bilder/s | 22,4 bilder/s |
| Andra kontroll A | 109,53 s | 35,7 bilder/s | 21,9 bilder/s |

B var 0,59 s snabbare totalt än den andra kontrollen. Den skillnaden
är för liten för en säker slutsats om hela spelet. Samtliga tre körningar
matchade 38 sparade BGRA-bilder och ljudhasharna för 38 block om 100
bildrutor. Varje körning hade 1 316 GPU-grupper och 962 144 169 VU1-par
utan träff på steggränsen.

68 av 68 tester passerade i fem lägen med standardval, krav på GPU,
AVX och AVX2 avstängda, två processorer utan hårdvaruintrinsics samt
dold OpenCL-drivrutin. Det nya testet jämför hela VRAM mot den generella
pixelrutinen med bredderna 15, 16, 17, 127, 257 och 2 048 samt två
texturformat med extra avstånd mellan sidraderna. PS2-lösningen byggde
utan varningar eller fel. UI byggde med 504 varningar och noll fel.
Kärnans SHA-256 matchade spelprovet. Android ingick inte i försöket.

## 2026-12-12 – Återgång från EE-tolken till kompilerade block

I en separat instrumenterad körning av `1d9c4f37` fylldes EE-JIT:s
8 192 platser för kompilerade block mellan bildruta 3 500 och 3 600.
Mellan 3 201 och 3 300 körde tolken 64,9 miljoner instruktioner. Av dessa
låg 57,2 miljoner i återstoden av tidsintervall där en startadress ännu
inte nått tröskeln för kompilering. Startadressen avgjorde alltså även hur
senare hoppmål inom samma intervall kördes.

Nu kan tolken lämna tillbaka kontrollen efter ett taget hopp och
instruktionen i dess fördröjningsplats. Korta rester under 32 instruktioner
slutförs i tolken vid en kall ingång. Räknaren för kompilerade instruktioner
ökar bara med det antal som faktiskt körs i genererad kod. En direkt
uppslagstabell på 65 536 platser rymmer adress, poäng och blockreferens.
Vid kollision finns blocken kvar i den ordinarie cachen. Koden jämförs
med de mappade minnesbytena före varje körning, även vid direktträff.

En ny ingång i början av ett tidsintervall får 64 poäng. Vid återkommande
start på samma adress ges också 64 poäng. Övriga besök ger en poäng.
Tröskeln är 2 048. Det behåller uppvärmning på 32 anrop för stabila
loopar och minskar kompilering av kortlivade rutiner. Den tillfälliga
gränsen på 16 384 block i försöken återställdes till 8 192 i slutbygget.

### Gradius V, 3 800 bildrutor utan fönster

Ps2Adapter med samma styrsekvens, trådad GS och OpenCL på RTX 4090.
De tre första varianterna var utvecklingsprov. Det första överlappade
delvis med profileringen. Tabellen visar en körning per variant på en
delad maskin. Tiden för det instrumenterade provet ingår inte.

| Variant | Sekunder | Skapade block | Miljoner kompilerade EE-instruktioner |
| --- | ---: | ---: | ---: |
| Nytt försök efter varje taget hopp, samma vikt | 127,56 | 16 179 | 1 339 |
| Direktuppslag och större vikt vid varje intervallstart | 110,76 | 12 577 | 1 302 |
| Högre vikt vid stabila loopar | 98,75 | 3 287 | 1 186 |
| Kontroll 1d9c4f37 | 102,99 | 8 192 | 308 |
| Slutbygge med 8 192 platser | 96,85 | 3 287 | 1 186 |

Kontroll och slutbygge kördes efter varandra utan instrumenteringen.
Tiden minskade med 6,14 s eller 6,0 procent. Banstarten (2 001–2 500)
tog 13,25 respektive 12,02 s, vilket ger 37,7 respektive 41,6 bilder/s.
Det tunga avsnittet (3 401–3 700) tog 12,87 respektive 13,02 s, alltså
23,3 respektive 23,0 bilder/s. Ingen mätbar förbättring där.

Samtliga varianter matchade alla 38 sparade BGRA-bilder och ljudhasharna
för 38 block om 100 bildrutor. Kontroll och slutbygge körde 1 316 grupper
på GPU och 962 144 169 VU1-par utan träff på steggränsen. Antalet
kompilerade EE-instruktioner steg från 308 215 924 till 1 185 609 554.
Antalet räknar körda instruktioner inklusive upprepningar.

Ett separat syntetiskt prov startade 100 000 intervall om 256 instruktioner
i en fördröjningsplats på väg in i en uppvärmd treinstruktionsloop. Den
tidigare versionen tolkade allt. Den nya körde 25 500 000 instruktioner
kompilerat per varv och tolkade de 100 000 fördröjningsplatserna.
Slutvärdena för båda ändrade register stämde. Detta är ett specialfall.

69 av 69 tester passerade i fem lägen med standardval, krav på GPU,
AVX och AVX2 avstängda, två processorer utan hårdvaruintrinsics samt
dold OpenCL-drivrutin. Det nya testet jämför hela EE-tillståndet med
enkelstegning vid hopp, delad fördröjningsplats, kodändring via alias,
tömning av cachen och kolliderande adresser.
PS2-lösningen byggde utan varningar eller fel. UI byggde med 504
varningar och noll fel. Kärnans SHA-256 i UI matchade spelprovet.
Android och öppet fönster ingick inte i denna mätning.

## 2026-12-12 – Kortare paket i den trådade grafikkön

Gradius V kördes från start i Ps2Adapter utan fönster med samma knappsekvens,
trådad GS och OpenCL på RTX 4090. I ett separat grafikspår över bildruta
3 701–3 770 förekom 3 203 097 registerskrivningar, cirka 45 800 per bildruta.
Den tidigare kön hade åtta paket med 2 048 kommandon. Om kön fylldes fick
emuleringstråden vänta på att renderaren skulle lämna tillbaka ett paket.

### Väntetid under bildruta 3 401–3 700

Tillfällig mätkod tog tid runt `Monitor.Wait` på emuleringstråden vid
full kö och vid `Flush`. Väntan inkluderar schemaläggning och återtagning
av låset. I första körningen var även perf aktivt under den senare delen.
Övrig CPU-belastning varierade. En körning per variant.

| Paket × kommandon | Lagring | Full kö | Flush | 300 bildrutor |
| --- | --- | ---: | ---: | ---: |
| 8 × 2 048 | Register och värde i tuppel | 3,030 s | 0,514 s | 13,24 s |
| 64 × 512 | Register och värde i tuppel | 0,150 s | 0,230 s | 10,24 s |
| 128 × 256 | Separata arrayer | 0,154 s | 0,176 s | 11,49 s |

Båda försöken minskade väntan även när tömningen räknades med.
Slutbygget kombinerar paket om 512 kommandon med separata arrayer för
registernummer och 64-bitarsvärden. På den här x64-värden ryms då 32 768
kommandon i 288 KiB elementdata, jämfört med 256 KiB för 16 384 kommandon
tidigare. Objekt och arrayhuvuden tillkommer. Publicering av ett fullt
paket avslutar fortfarande inte pågående triangelritning. VBlank och
Flush avslutar den även när det sista paketet blev exakt fullt.

### Slutprov utan mätkod i kön

A är `f40b2c00` och B är slutbygget med 64 paket om 512 kommandon
och separata arrayer. Kärnfilens SHA-256 kontrollerades för varje
körning. Ordningen var A, B, A, B.

| Version | 3 800 bildrutor | 2 001–2 500 | 3 401–3 700 |
| --- | ---: | ---: | ---: |
| A1 | 152,34 s | 28,6 bilder/s | 9,2 bilder/s |
| B1 | 95,90 s | 41,6 bilder/s | 17,94 bilder/s |
| A2 | 111,21 s | 35,3 bilder/s | 19,9 bilder/s |
| B2 | 100,35 s | 40,4 bilder/s | 21,85 bilder/s |

Båda slutproven hade kortare totaltid än kontrollerna i den här serien.
Andra byggen och emulatorer belastade värden olika mycket, särskilt i
första kontrollen. Den gamla versionen tog 96,85 s i föregående omgång.
Det går inte att tillskriva kön en bestämd FPS-vinst. Försöket med
512 kommandon och tuppellagring nådde 29,3 bilder/s i det tunga
avsnittet, vilket slutproven inte upprepade.

Alla sju adapterkörningar matchade 38 sparade BGRA-bilder och ljudhasharna
för 38 block om 100 bildrutor från föregående omgång. Varje slutprov
körde 1 316 GPU-grupper och 962 144 169 VU1-par utan träff på steggränsen.

Samtliga tre grafikspår om 70 bildrutor matchade tidigare VRAM-hashar
och slutminnen. 70 av 70 tester passerade med standardval, krav på GPU,
AVX och AVX2 avstängda, två processorer utan hårdvaruintrinsics samt
dold OpenCL-drivrutin. Det nya testet skickar 98 305 kommandon över tre
varv i kön med färg och position på varsin sida om paketgränserna.
PS2-lösningen byggde utan varningar eller fel. UI byggde med 504
varningar och noll fel. Kärnans SHA-256 i UI matchade slutproven.
Android och öppet fönster ingick inte i denna mätning.

## 2026-12-12 – VU1, hopp och korta loopar i Gradius V

I en instrumenterad körning av `fc000443` var 125 232 960 av
962 144 169 VU1-par tolkade. 62 087 623 av dem kördes direkt efter
ett taget hopp. Av 46 776 001 tagna hopp från kompilerade block gick
26 351 641 tillbaka till samma block.

JIT-kompilatorn tar nu med paret efter hoppet när det ryms och kan
köras säkert. Hoppmålet beräknas före detta par. Ett block som hoppar
till sin egen början kan köras igen direkt eftersom det bara kan skriva
i dataminnet och saknar anrop till GIF. Vid nästa inträde från annan
kod kontrolleras hela blocket inklusive paret efter hoppet. E-biten,
XGKICK och hopp i fördröjningsplatsen hanteras fortfarande av tolken.
Minsta blockstorlek är två par och JIT-koden anropar specialiserade
funktioner för hopp, heltalsoperationer och klippflaggor.

Första provet tappade kompilering av samtliga 192 vektorfall där
stegbudgeten tog slut exakt vid hoppet. Blocket får därför sluta vid
hoppet i detta fall. Testerna jämför även ändrad mikrokod, räknare,
register, programräknare och delvis körda varv med tolken. Ett
grafikavbrott i paret efter ett hopp kontrollerar synligt tillstånd.

### Gradius V med OpenCL utan fönster

Samma inmatning och 3 800 bildrutor som i föregående prov. Kontrollens
kärna hade samma SHA-256 som det tidigare slutbygget av `fc000443`.

| Version | Totalt | 2 001–2 500 | 3 401–3 700 | Kompilerade par |
| --- | ---: | ---: | ---: | ---: |
| Kontroll | 97,34 s | 39,4 bilder/s | 21,2 bilder/s | 836 911 209 |
| Slutbygge | 91,95 s | 45,2 bilder/s | 30,0 bilder/s | 954 989 109 |

Antalet tolkade par minskade med 94,3 procent till 7 155 060.
Båda körningarna gav 1 316 GPU-grupper och noll träffar på steggränsen.
Samtliga 38 sparade BGRA-bilder var byteidentiska och SHA-256 för
ljudet matchade i alla 38 block om 100 bildrutor.

Två mellanbyggen med minst fyra par per block körde 898 332 855 par
kompilerat och tog 86,53 respektive 119,50 s. Andra byggen och
emulatorer belastade värden under serien. Väntan i GS Flush under de
300 tunga bildrutorna varierade också från 1,43 s i kontrollen till
0,60 s i slutprovet. En enskild jämförelse visar därför ingen säker
storlek på FPS-vinsten från VU1.

### Isolerad CPU-tid för en sexparsloop

Med tråden bunden till CPU 10 mättes trådens CPU-tid på Linux
(`CLOCK_THREAD_CPUTIME_ID`). Ett varv består av FCOR, IADD, FCGET,
IADD, IBGTZ och IADDI med ADDi i övre halvan av båda IADD-paren.
Varje anrop körde 42 varv och två avslutande par. En mätning omfattade
100 000 anrop, totalt 25,4 miljoner par. Ordningen var kontroll,
slutbygge, slutbygge, kontroll med sex mätningar per process.
Medianen för de tre sista mätningarna från vardera processen per
version blev 277,4 ms för kontrollen och 43,9 ms för slutbygget.
Båda gav samma vi4 och PC utan träffar på steggränsen. Detta prov
gynnar korta återkommande hopp och saknar grafiklast.

71 av 71 tester passerade med standardval, krav på GPU, avstängda
AVX och AVX2, två processorer utan hårdvaruintrinsics samt dold
OpenCL-drivrutin. PS2-lösningen byggde utan varningar eller fel.
UI byggde med 504 varningar och noll fel. Kärnans SHA-256 i UI
matchade slutprovet. Android och öppet fönster ingick inte.

## 2026-12-12 – Texturadresser och palettordning för trianglar

I grafikspåret från Gradius V, bildruta 3 701–3 770, stod
`DrawIndexedSpan` för 4 250 av 6 891 profileringsprov som kunde kopplas
till .NET-kod med perf. Med OpenCL påslaget låg fortfarande många
djupskrivande PSMT8-trianglar på CPU.

Mjukvaru-GS förbereder nu färgerna i texturindexordning för PSMT4
och PSMT8 före uppdelningen i parallella bildrader. Tabellen med
256 färger förnyas vid CLUT-laddning, reset eller byte av offset,
indexbredd eller permutation. Själva texturdatan läses fortfarande
från VRAM i pixelordning efter djuptestet.

För rader med minst åtta pixlar och hårdvarustöd för Vector256
beräknas både textursidan och positionen inom sidan för åtta pixlar
åt gången. Sidnumret lagras ovanför de 14 bitarna för positionen.
Den skalära vägen använder samma tabeller för pixelordningen på sidan.

### Återspelning av 70 bildrutor

Kontrollen var `b819e75c`. Seriell körning på logisk CPU 10 med
`perf stat` räknade instruktioner för två varv inklusive hashning.
Tiden är andra varvet utan hashning. En separat specialiserad
PSMT8-loop gav liten tidsvinst och togs bort.

| Variant | Instruktioner, miljarder | Tid |
| --- | ---: | ---: |
| Kontroll | 60,69 | 2 613 ms |
| Separat PSMT8-loop | 59,28 | 2 584 ms |
| Vektoriserade adresser från 16 pixlar | 59,13 | 2 524 ms |
| Även förberedd palett | 58,42 | 2 309 ms |
| Slutbygge med gemensam texturläsning och gräns vid 8 pixlar | 58,55 | 2 265 ms |

Med trådad GS och OpenCL i ordningen A, B, B, A tog andra varvet
1 995, 1 829, 1 875 och 1 836 ms. Medeltiden sjönk 3,3 procent.
Spridningen mellan kontrollerna var större än medelskillnaden.
Alla dessa mätvärden avser samma 3 203 097 registerskrivningar
och samma sammanlagda hash av VRAM vid bildgränserna samt identiskt
slutminne.

### Gradius V, OpenCL utan fönster

Slutbygget kördes först, sedan en ny kontroll med samma knappsekvens.

| Version | 3 800 bildrutor | 2 001–2 500 | 3 401–3 700 |
| --- | ---: | ---: | ---: |
| Slutbygge | 80,65 s | 45,9 bilder/s | 31,1 bilder/s |
| Kontroll | 79,94 s | 47,9 bilder/s | 30,9 bilder/s |

Båda körningarna matchade samtliga 38 sparade BGRA-bilder och alla
38 ljudhashar från förra slutprovet. Båda körde 1 316 GPU-grupper
och 962 144 169 VU1-par utan träff på steggränsen. Tiden för GS Flush
i det tunga avsnittet var 526 respektive 533 ms. Resultatet visar en
lokal förbättring i det seriella grafikprovet. Hela spelprovet tog
0,71 s längre med ändringen, så någon generell FPS-vinst är inte visad.

72 av 72 tester passerade med standardval, krav på GPU, avstängda
AVX och AVX2, två processorer utan hårdvaruintrinsics samt dold
OpenCL-drivrutin. Nya fall täcker radlängder 7–9, palettbyte, offset,
omslag och omladdning med oförändrade inställningar.

PS2-lösningen byggde utan varningar eller fel. UI byggde med 504
varningar och noll fel. UI och tester använde samma kärnfil. Det
fristående spelprovet hade annan filhash än lösningsbygget med
`N64LiveGpu=true`. SHA-256 över samtliga 812 metodkroppar i IL
matchade. Även UI-kärnan körde grafikspåret med identisk VRAM-hash
och identiskt slutminne. Android och öppet fönster ingick inte.

## 2026-12-12 – EE-flyttal och klockdelning för EE och IOP

Med `143816f6` och perf på huvudtråden gick 54 203 stickprov att
koppla till .NET-kod i en körning av Gradius V. Av dessa låg 12 666
i EeJit.RunBlock, 6 172 i EeInterpreter.ExecuteInstruction, 3 801
i EeTimers.Step och 1 645 i IopTimers.Step. Inlinad kod kan räknas
till anroparen.

EE-JIT kan nu fortsätta genom COP1-beräkningar med enkel precision,
jämförelser, konverteringar, MFC1, MTC1, LWC1 och SWC1. Tolken och
kompilatorn använder samma funktion för FMT.S. COP1-förgreningar och
okända funktioner går till tolken. FPR 0 kan skrivas och överföringar
bevarar flyttalets råa bitar. SWC1 följer samma kontroll för ändrad kod
som andra skrivningar, även via virtuella alias och i fördröjningsplatsen.

EE-timrarna delar antalet cykler med bitförskjutningar för BUSCLK och
dess två långsammare lägen. IOP avkodar klockvalet vid skrivning av
lägesregistret. HBlank behåller de tidigare delarna 18 752 och 2 350.
Testerna kontrollerar bland annat restcykler vid klockbyte, tidpunkten
för avbrott och återställning vid jämförelse.

### Isolerade prov på logisk CPU 10

Release, Linux x64, `DOTNET_TieredCompilation=0`. Varje variant kördes
i två processer i ordningen A, B, B, A. Medianen beräknades för de
sista tre av fyra mätningar per process. A är `143816f6`.

I timerprovet stegades alla fyra EE-kanaler i olika klocklägen och
sex IOP-kanaler med blandade klockval sex miljoner gånger per mätning
med 256 EE-cykler och 32 IOP-cykler per steg. Medianen gick från
784,1 till 286,9 ms. De avlästa räknarna matchade vid varje mätning.

En åttainstruktionsloop med LWC1, MTC1, MULA.S, MADD.S, SUB.S,
SWC1, BEQ och MFC1 i fördröjningsplatsen körde 100 000 intervall
om 256 instruktioner per mätning. Medianen gick från 477,0 till
22,5 ms i slutbygget. Register och minne gav samma bitmönster.
Kontrollen tolkade hela loopen. Denna skillnad gäller en gynnsam
syntetisk loop och kan inte överföras till spelets bildfrekvens.

### Gradius V, 3 800 bildrutor utan fönster

Ps2Adapter med samma inmatning som tidigare, trådad GS och OpenCL.
Profileringen är separat från tiderna nedan. Mellanbygget använde
båda optimeringarna. Slutbygget delar dessutom kod för återföring
av lästa värden från RAM och MMIO och för val av källregister vid
skrivning. En körning per variant i tabellordning.

| Version | Totalt | 2 001–2 500 | 3 401–3 700 |
| --- | ---: | ---: | ---: |
| Enbart COP1 | 81,22 s | 46,3 bilder/s | 30,3 bilder/s |
| Mellanbygge | 75,99 s | 49,3 bilder/s | 31,9 bilder/s |
| Kontroll | 80,82 s | 45,3 bilder/s | 31,1 bilder/s |
| Slutbygge | 75,57 s | 50,3 bilder/s | 32,0 bilder/s |

Slutbygget tog 6,5 procent kortare tid än kontrollen. Vinsten var
störst tidigt på banan. Skillnaden i det tyngre avsnittet var 0,28 s
på 300 bilder. Bakgrundsbelastningen varierade, så en bestämd FPS-vinst
i det avsnittet är osäker. COP1 ensamt gav ingen tydlig tidsvinst i
spelet. Antalet kompilerade EE-instruktioner steg från 1 185 609 554
till 1 260 833 086 och antalet skapade EE-block från 3 287 till 3 498.

Samtliga fyra körningar matchade alla 38 sparade BGRA-bilder och
ljudhasharna för 38 block om 100 bildrutor från föregående slutprov.
Både kontroll och slutbygge körde 1 316 GPU-grupper och 962 144 169
VU1-par utan träff på steggränsen. Android och öppet fönster ingick inte.

74 av 74 tester passerade med standardval, krav på GPU, avstängda
AVX och AVX2, två processorer utan hårdvaruintrinsics samt dold
OpenCL-drivrutin. PS2-lösningen byggde utan varningar eller fel.
UI byggde med 504 varningar och noll fel. Kärnans SHA-256 var
identisk i UI, PS2-lösningen och det sista adapterprovet.

## 2026-12-12 – Villkorliga EE-hopp och kontroll av korta kodblock

En instrumenterad körning av `83d9986b` gav 19 892 102 anrop till
kompilerade EE-block under bildruta 3 401–3 700 i Gradius V. Av dessa
hade 9 834 192 högst fyra instruktioner. I perf låg 14 445 av 50 663
identifierade .NET-stickprov på huvudtråden i EeJit.RunBlock och
1 453 i SequenceEqual. Instrumenteringen bidrar till kostnaden.

EE-JIT kompilerar nu BLEZ, BGTZ, de villkorliga REGIMM-hoppen,
BC1F och BC1T samt varianter där instruktionen efter hoppet hoppas
över om villkoret är falskt. Villkoret läses före eventuell skrivning
av returadressen. Ett uteblivet hopp med annullerad fördröjningsplats
räknas som en instruktion. Kvarvarande budget kan användas direkt
vid adressen efter fördröjningsplatsen.

Block om två till fyra ord jämförs med två 64-bitarsläsningar.
Vid fem till åtta ord används två 128-bitarsläsningar om det finns
hårdvarustöd. De två läsningarna täcker hela blocket och kan överlappa.
Längre block använder fortfarande SequenceEqual. Nya tester ändrar
varje ord i block om två till nio instruktioner via en annan mappning
vid en sidgräns. De jämför även CPU-tillståndet med enkelstegning vid
tagna och uteblivna hopp, skrivning av länkregistret och delade budgetar.

### Isolerad kontroll av korta block

En ring med 32 block med direkt hopp och räknarökning efter hoppet
kördes på logisk CPU 10 med `DOTNET_TieredCompilation=0`. Varje
mätvarv om 250 000 intervall körde fyra miljoner block. Tabellen visar
medeltiden för andra varvet i två processer per variant, i ordningen
A, B, B, A. A har de nya hoppinstruktionerna, B är slutbygget.

| Ord per block | A | B |
| --- | ---: | ---: |
| 2 | 90,8 ms | 69,5 ms |
| 3 | 90,7 ms | 74,1 ms |
| 4 | 100,8 ms | 76,2 ms |
| 5 | 83,3 ms | 79,5 ms |
| 8 | 91,7 ms | 77,5 ms |
| 9 | 116,0 ms | 103,4 ms |
| 16 | 111,2 ms | 98,7 ms |

Även de längre blocken med oförändrad jämförelse varierade i tid.
Mätningarna avser enbart dessa syntetiska loopar.

### Gradius V, 3 800 bildrutor utan fönster

Samma inmatning som tidigare i Ps2Adapter, OpenCL på RTX 4090 och
trådad GS. Varianterna kördes i tabellordning. Profileringen ovan
ingår inte. Försöket med tidigare kompilering ändrade poängtröskeln
för hoppmål från 2 048 till 512 med bibehållna 32 anrop för stabila
loopar. Det skapade nästan dubbelt så många kodblock som kontrollen
och tog längre tid. Slutbygget behåller den ursprungliga tröskeln.

| Variant | Totalt | 2 001–2 500 | 3 401–3 700 | EE-block |
| --- | ---: | ---: | ---: | ---: |
| Tidigare kompilering | 77,70 s | 49,5 bilder/s | 31,4 bilder/s | 6 886 |
| Utökat hoppstöd | 74,60 s | 49,8 bilder/s | 34,0 bilder/s | 3 696 |
| Kontroll | 74,89 s | 51,9 bilder/s | 32,9 bilder/s | 3 498 |
| Hoppstöd och kortare kodkontroll | 72,62 s | 52,9 bilder/s | 34,6 bilder/s | 3 696 |

Slutbygget tog 3,0 procent kortare tid än kontrollen i denna serie.
Antalet kompilerade EE-instruktioner steg från 1 260 833 086 till
1 338 618 763. GS Flush tog 504 ms under de 300 tunga bildrutorna
mot 547 ms i kontrollen. En körning per variant på en delad värd ger
ingen säker storlek på FPS-vinsten.

Alla fyra varianter matchade tidigare 38 BGRA-bilder byte för byte
och alla 38 ljudhashar för block om 100 bildrutor. Slutbygget körde
1 316 GPU-grupper och 962 144 169 VU1-par utan träff på steggränsen.
Android och öppet fönster ingick inte.

76 av 76 tester passerade med standardval, krav på GPU, avstängda
AVX och AVX2, två processorer utan hårdvaruintrinsics samt dold
OpenCL-drivrutin. PS2-lösningen byggde utan varningar eller fel.
UI byggde med 504 varningar och noll fel. Kärnans SHA-256 var
identisk i UI, PS2-lösningen och det sista adapterprovet.

## 2026-12-12 – Snabbare instruktionskörning i IOP

I en separat instrumenterad körning av `5760d4aa` i Gradius V under
bildruta 3 401–3 700 hanterade den befintliga vänteloopen 160 233 216
IOP-instruktioner. Tolken körde resterande 24 086 784. Av dessa var
3 994 859 LW, 3 795 529 SLL inklusive NOP, 2 706 746 SW, 2 298 036
ADDIU och 1 945 469 ADDU.

IOP-tolken håller nu vanliga minnesoperationer, heltalsoperationer
och hopp i en mindre funktion som värdens JIT kan lägga direkt i
körslingan. Övriga instruktioner går vidare till separat avkodning.
En NOP går förbi avkodningen. Varje steg läser fortfarande aktuell
instruktion och kontrollerar avbrott. Cacheisolering kontrolleras
vid skrivning och samma buss hanterar RAM och minnesmappad I/O.

### Isolerat IOP-prov

En syntetisk loop med 12 ord körde en miljon intervall om 32 steg
per mätning. Loopen använde bland annat LW, SW, ADDU, ADDIU,
ANDI, BEQ och J med fördröjningsplatser. Release på logisk CPU 10
med `DOTNET_TieredCompilation=0`. Ordningen var A, B, C, C, B, A.
Tiden är medianen av de sista tre av fyra mätningar per process.
Värdinstruktionerna enligt perf gäller en hel process inklusive
start och alla fyra mätningar, sista processen för varje variant.

| Variant | 32 miljoner steg | Värdinstruktioner, miljarder |
| --- | ---: | ---: |
| A, kontroll | 519,4 ms | 19,64 |
| B, snabbare minne och enkla heltalsoperationer | 354,4 ms | 15,01 |
| C, även hopp och registeraddition | 310,3 ms | 13,03 |

PC, instruktionsräknare och de två skrivna orden matchade efter varje
mätning. Tidsvinsten på cirka 40 procent gäller denna loop. I ett
separat jämförelseprov med 1 024 genererade program om 256 ord och
slumpfrö 53987 matchade SHA-256 över register, CPU-tillstånd vid
intervallgränser och berört RAM mellan kontroll och slutbygge.

Ett nytt enhetstest delar en instruktionsekvens vid alla elva möjliga
gränser, testar ändrad cacheisolering inom ett intervall och aktiverar
ett avbrott genom en skrivning till I_CTRL i fördröjningsplatsen.

### Gradius V med OpenCL utan fönster

Samma inmatning som tidigare i Ps2Adapter på Linux x64 med trådad
GS och OpenCL. Först kördes kontrollen och slutbygget. Sedan kördes
samma kärnfiler i omvänd ordning med `perf stat --no-inherit` för
att räkna värdinstruktioner och CPU-tid på huvudtråden. Den mätningen
omfattar hela processen från start, inklusive inläsning, men utesluter
övriga trådar, däribland den separata GS-tråden.

| Variant | 3 800 bildrutor | 2 001–2 500 | 3 401–3 700 |
| --- | ---: | ---: | ---: |
| Kontroll | 74,02 s | 52,0 bilder/s | 34,8 bilder/s |
| Slutbygge | 74,21 s | 51,4 bilder/s | 32,9 bilder/s |
| Slutbygge med perf | 73,80 s | 51,1 bilder/s | 33,9 bilder/s |
| Kontroll med perf | 74,02 s | 51,4 bilder/s | 33,2 bilder/s |

Huvudtråden körde 335,49 miljarder värdinstruktioner med ändringen
mot 352,37 miljarder i kontrollen, en minskning med 4,8 procent.
Uppmätt CPU-tid för tråden var 64,28 mot 64,72 s. Totaltiden i
medeltal var 74,01 mot 74,02 s. Ingen tydlig FPS-vinst i spelet.

Samtliga fyra körningar matchade alla 38 sparade BGRA-bilder och
ljudhasharna för 38 block om 100 bildrutor från föregående slutprov.
Båda slutproven körde 1 316 GPU-grupper och 962 144 169 VU1-par
utan träff på steggränsen. Android och öppet fönster ingick inte.

77 av 77 tester passerade med standardval, krav på GPU, avstängda
AVX och AVX2, två processorer utan hårdvaruintrinsics samt dold
OpenCL-drivrutin. PS2-lösningen byggde utan varningar eller fel.
UI byggde med 504 varningar och noll fel. Kärnans SHA-256 var
identisk i UI, PS2-lösningen och båda slutproven.

## 2026-12-12 – God of War II, start från DVD

Med amerikansk BIOS 1.60 och snabbstart från ISO gav 4 000 bildrutor
noll GS-primitiver och inga CDVD-läskommandon efter ELF-inläsningen.
Spelet fick tomma startargument. Med cdrom0-sökvägen i argv efter
SetupThread laddade spelet om IOP och läste skivan, men drivrutinen
upprepade läsningar av sektor 16, 48 och 32.

Med 2 064 byte per ReadDVD-sektor och nyttodata vid offset 12 nådde
500 bildrutor 413 läskommandon och 327 362 GS-primitiver. Sony-introt
syntes i UI. Därefter syntes stora färgfält. Spelbarhet och ljud är
obekräftade. DVD-ramen har ett förenklat sektor-ID och nollade
kontrollfält. Läsning på andra lagret har inte verifierats.

Gradius V nådde 3 694 GS-primitiver och 242 läskommandon på 500
bildrutor med CD-sektorer på 2 340 byte. Release gav 78 godkända
tester och inga fel.

## 2026-12-12 – God of War II, från färgfält till huvudmeny

I bildruta 301 fick 694 texturerade hörn samma Z och många koordinater
hamnade utanför bildytan. VU1-programmet använde bland annat MSUBz för
att bygga transformationsmatrisen. Med MSUB, MSUBbc, MSUBAbc och SUBA i
både tolk och JIT blev meddelandet om saknad DualShock 2 läsbart.

SIO2 svarade med nollor på frågan om tillgängliga lägen. Efter svar för
lägen och motorer gick spelet vidare till 0x4F och sedan 0x40. Med
tryckläge och kvittens läser spelet 21 byte per kontrollfråga. Digitala
knappar ger tryck 0 eller 255. Huvudmenyn syntes i både UI och separat
körning. Vid bildruta 300 registrerades 1 912 962 primitiver, 87 779
XGKICK och 429 skivläsningar. Ljudbufferten innehöll signal.

Menybakgrunden är blockig. Bildruta 270 till 279 tog cirka 37 sekunder
med samtidiga körningar. Varje steg gav 50 328 primitiver och 2 348
XGKICK. Mät rasterisering och kontrollera projektion före optimering.
Inget speltest efter menyn eller lyssningstest. Gradius V visade bild
i ett kort startprov på 288 bildrutor. Release gav 79 godkända tester
både med och utan hårdvaruintrinsics.

## 2026-12-12 – God of War II, VU1-flaggor och tidigt djuptest

Spelets VU1-program jämför MAC-flaggor fyra instruktionspar efter
aritmetik med VF0 som mål. Tolken och JIT sparar nu tecken och nollor
även när vektorn kastas. FMEQ, FMAND och FMOR läser det fördröjda
resultatet. Underflöde och överflöde återstår. I huvudmenyn syns
nu en sammanhängande bakgrund med tyg och pelare. Bilden har kvar
kantiga detaljer och 3D-scenen behöver granskas vidare.

Bildruta 300 gav 241 430 ackumulerade primitiver mot 1 912 962 före
ändringen. Steget 299–300 gav 6 034. För Z24 med GEQUAL och RGB_ONLY
vid misslyckat alfatest kan dolda fragment förkastas före texturläsning.
Genomsnittlig tid inklusive bilduttag i separat adapter för bildrutorna
270–300 var 402 ms med flaggor och 314 ms med tidigt djuptest.
Samtidiga processer varierade så tiderna är ungefärliga. Vid 270, 280,
290 och 300 var bildbuffertarna byteidentiska före och efter djuptestet
och mellan VU1-tolk och JIT. Huvudmenyn verifierades i öppet UI.
Inget speltest efter menyn. Release gav 81 godkända tester med och utan
hårdvaruintrinsics.
Gradius V matchade tidigare bildbuffertar vid 300, 400 och 500.

## 2026-12-12 – God of War II, kopiering och rensning av bildytor

För bildrutorna 299 och 300 sparades GS-kommandon och grafikminne
lokalt. Uppspelningen av 550 084 registerskrivningar gav exakt samma
4 MiB grafikminne som den ordinarie körningen. Profileringen visade
att många rektanglar med aktiverad blandning kopierar källfärgen
oförändrad. Renderaren känner nu igen dessa fall, återanvänder
kolumnadresser vid RGB-kopiering och rensar hela block även för Z24
och Z32 när ytornas sidor är separata. En extra variant för UV och
alfakanalen gav ingen tydlig ytterligare vinst och togs bort.

I adapterprovet tog 31 menybilder (270–300) i snitt 197 ms per bild
mot tidigare 314 ms. En andra körning med optimeringen gav 206 ms.
Arbetsbelastningen på värddatorn varierade. Bildbuffertarna matchade
vid 270, 280, 290 och 300. Gradius V matchade vid 300, 400 och 500.
83 tester passerade med och utan hårdvaruintrinsics. Huvudmenyn
verifierades i UI. Hastighet under spel återstår att mäta.

Vid växelvis uppspelning av samma två bilder (gammal, ny, gammal,
ny) sjönk mediantiden för bildparet från 711 till 396,5 ms. Varje
omgång hade två uppvärmningar och sex mätningar. Alla 32 uppspelningar
matchade grafikminnet byte för byte.

## 2026-12-12 – God of War II, OpenCL med Z24 och alfakanal i PSMT8H

Vid återspelning av menybilderna 299–300 gick en stor del av tiden åt
till texturerade trianglar med 24-bitars djup och ett pass som bara
ändrar alfakanalen. Ett försök med åtta projicerade pixlar åt gången
på CPU gav ingen tydlig ytterligare vinst och togs bort.

Med EUTHEREMOTION_GPU=1 kan OpenCL nu behandla separata färg-, djup-
och texturytor med Z24, GEQUAL och RGB_ONLY vid underkänt alfatest.
Varje pixel följer triangelordningen och bevarar djupordets övre byte.
PSMT8H med återkoppling till samma yta körs på CPU i ursprunglig ordning.
Det nya alfapasset läser varje palettindex direkt innan pixeln ändras.

På RTX 4090 kördes 36 grupper på GPU per återspelat bildpar. Alla åtta
slutkörningar matchade hela referensminnet på 4 MiB. Mediantiden efter
två uppvärmningar var 173 ms för bildparet mot 274 ms före ändringarna.
I adapterkörningen tog menybilderna 270–300 i snitt 147 ms per bild
med GPU och 215 ms med CPU. Tidigare bygge gav 197 ms. Belastningen
varierade mellan körningarna. Vid 270, 280, 290 och 300 var bilderna
byteidentiska med föregående bygge i båda lägena.

Gradius V matchade vid 300, 400 och 500. Alla 85 tester passerade med
obligatorisk GPU, med CPU och med DOTNET_EnableHWIntrinsic=0. Release
byggde utan varningar. UI visade menyn med samma kärna och en aktiv
GPU-process. UI-provet hade 5 GiB processgräns och 2 GiB hanterad heap.
Mätningarna gäller huvudmenyn. Spel efter menyn återstår att verifiera.

## 2026-12-12 – God of War II efter val av svårighetsgrad

Release med GPU och Ps2Adapter. Cross hölls i åtta bildrutor från 390,
510, 630 och 750. New Game följt av Spartan (Normal). Med d082a31a
stannade CDVD vid 888 läsningar och GS vid 836 FINISH till och med
bildruta 1640. EE upprepade FDEC med åtta bitars förflyttning mot
oimplementerade IPU-register. Kontrollinmatningen fortsatte att pollas.

IPU tar nu emot data via FIFO och DMA, kan flytta bitpekaren, läsa
32 bitar över en quadword-gräns och ta emot tabeller. När kön fylls
pausar DMA med återstående QWC. Vid avkodningskommandon som saknar
implementation rapporteras ECD. Detta är en tillfällig begränsning.
VDEC, BDEC och färgkonvertering återstår för att visa MPEG-filmen.

Vid bildruta 1640 hade spelet nu gjort 2397 läsningar. Med Start i åtta
bildrutor var 120:e bildruta från 600 ökade GS FINISH från 836 vid 2800
till 867 vid 2820. Kameran hade flyttats vid 3000 och 3200.
Utan Start gav bildruta 2820 samma 4007 läsningar och 867 FINISH.
Mellan 600 och 2800 gick 69 sekunder i provet med Start. Under den
tiden syns den gamla bilden. Vid 3400 syns en större del av tronsalen
med grafikfel. Spelbarhet är fortfarande oprövad.

88 tester passerade med obligatorisk GPU. Gradius V matchade tidigare
bildbuffertar byte för byte vid 300, 400 och 500.

## 2026-12-12 – God of War II efter tronsalen, DVD9 och styrning

Med f01cb1ce och full grafik tonade tronsalen till svart vid bildruta
3640. Sex läsningar på sammanlagt 88 sektorer från LSN 86213 följdes
av oförändrad läsräknare vid 4017. GS fortsatte rita svarta bilder.
Även en separat körning med upprepade tryck på kryss stannade där.

Spelet skickade GetTOC (N-kommando 09) vid bildruta 15. Tidigare gav
kommandot ett avbrott utan DVD-information. Den lokala ISO-avbilden har
en andra volymbeskrivning vid sektor 2083888. Nu kontrolleras signaturen
där den första volymen slutar. DVD-informationen överförs via DMA och
anger parallella spår (PTP). Lager 1 har egen fysisk sektoradress medan
ISO-läsningen fortfarande använder den logiska sektorn.
Referens för [DVD-format och lagergräns i ISO](https://github.com/PCSX2/pcsx2/blob/master/pcsx2/CDVD/CDVDisoReader.cpp).

DualShock 2 skickar nu båda spakarnas positioner. Den fysiska handkontrollens
styrkors är separat. Tangentbordets mappade riktningar driver även vänster
spak. L2 och R2 hämtas från PlayStation-mappningen och spakklick ger L3
och R3. Befintliga PS2-knappar behåller sina mappningar.

89 tester passerade med obligatorisk GPU och med CPU utan hårdvaruintrinsics.
Testerna täcker bland annat TOC via DMA, volymgränsen, spakordning,
mittläge, spakklick och avtryckarnas tryckvärden. Ingen fysisk handkontroll
testades.

Med TOC flyttades läsningen av 88 sektorer till LSN 116003. Spelet
fortsatte sedan till 129918 och vidare. Med full grafik syntes färg igen
vid 3680. Bildruta 4080 visade livmätaren och instruktioner för lätta och
tunga attacker. Scenen var mycket mörk med trasig geometri. Tid från
3600 till 4080 var 107 sekunder med parallella prov på värddatorn.

Två diagnostiska körningar med begränsad rastrering hade samma antal
primitiver och VU1 XGKICK till och med 3840. Ett prov hade neutral
spak och det andra högerutslag från 3840. Vid 3860 var antalet
primitiver 19186328 respektive 19186580. Styrningen påverkar körningen,
men korrekt rörelse och träffar har ännu inte bekräftats visuellt.

## 2026-12-12 – VU1 i första striden i God of War II

Baslinje 300bdbd4. I en lokal återspelning kring bildruta 4080 kördes
2213 sparade VU1-anrop. Det sista ofullständiga anropets GS-kommandon
behölls från originalkörningen. Före ändringarna matchade samtliga
419115 registerskrivningar baslinjen byte för byte. Bland de körda
instruktionerna fanns 53986 övre och 9719 undre instruktioner vars
operationer saknade implementation.

Ändringen lägger till skalära operationer med I och Q, ackumulatorformer,
ABS samt ERLENG, ERSQRT och EEXP. Vid överlappande register läser
lagringar och skalära beräkningar det tidigare vektorvärdet. EEXP är en
approximation med MathF.Exp. Fördröjningen innan resultatet i P blir
tillgängligt återstår att modellera. Referens för
[VU-instruktionerna och EFU-tabellerna](https://github.com/PCSX2/pcsx2/blob/master/pcsx2/VUops.cpp).

Den fullständiga GPU-körningen kom förbi menyn och in i striden.
Vid 4080 syntes livmätaren och instruktionerna. I scenen syntes mer
ljus och fler färger, men utdragna trianglar täckte fortfarande figuren.
Ett separat diagnostiskt prov med fördröjd start av rastreringen gav
samma bild vid 4080. Att filtrera stora trianglar tog även bort giltig
grafik och ingår inte. Nästa prov bör spåra positionerna före projektion
och kontrollera när VU1 läser flaggor och divisionsresultat.

90 tester passerade med obligatorisk GPU samt med CPU och
DOTNET_EnableHWIntrinsic=0. Den nya kontrollen kör både tolken och
kompilerade instruktionspar. Gradius V matchade tidigare bildbuffertar
vid 300, 400 och 500.

## 2026-12-12 – SPR_FROM och matriser i God of War II

Baslinje 043e37e7. I återspelningen av första striden gav ändrad
fördröjning för Q, P och CLIP samma GS-kommandon. Sex misstänkta
matrisblock i VU1 matchade VIF1-indata byte för byte. Spårning av
EE under bildrutorna 4074–4080 visade två starter av SPR_FROM per
bildruta med CHCR 0x104 och QWC 0. Den tidigare kopieringsloopen
avslutade överföringen direkt. Därmed kunde gamla data ligga kvar
på de adresser som VIF1 hämtade matriser från.

SPR_FROM läser nu taggar och tillhörande data ur snabbminnet i
kedjeläge. Testet täcker skilda måladresser, omslag vid 16 KiB,
tomma block, avbrott och sista blockets data. Kontroll av register
och kedjeläge mot [PS2tek](https://israpps.github.io/ps2tek/).

I ett separat prov började rastreringen vid 4060. Med enbart DMA-fixen
matchade båda bilderna körningen med full rastrering från start byte
för byte. För PRIM 0x5C och TEST 0x5360B räknades trianglar med
bredd över 512 eller höjd över 448 bildpunkter. Vid 4079–4080 sjönk
antalet från 6660 till 0 och vid 4199–4200 från 6758 till 0.
Figurerna var ändå svåra att se.

## 2026-12-12 – GS HIGHLIGHT och HIGHLIGHT2

I första striden använde många trianglar HIGHLIGHT2 med noll i
hörnens alfakanal. MODULATE multiplicerade då bort texturens alfa.
Renderaren följer nu [PS2teks tabell för texturfunktioner](https://israpps.github.io/ps2tek/).
Båda lägena använder hörnets alfa för att öka RGB. Med RGBA-textur
behåller HIGHLIGHT2 texturens alfa medan HIGHLIGHT summerar de två
alfavärdena. Vid återspelning av samma GS-kommandon blev Kratos och
soldaterna synliga. Bakgrunden är fortfarande mörk.

Release byggdes utan varningar. Alla 92 tester passerade både med
obligatorisk GPU och med CPU och DOTNET_EnableHWIntrinsic=0.
Gradius V matchade tidigare bildbuffertar byte för byte vid 300,
400 och 500.
Med samma testprogram mot 043e37e7 misslyckades just de två
nya testerna. Övriga 90 passerade.

Körningen med båda ändringarna och GPU aktiverad nådde 4200 från
spelstart. Vid 4080 och 4200 syntes Kratos, soldater och instruktioner.
Vid 4080 skiljer sig den fullständiga bilden bytevis från den isolerade
återspelningen som använder en äldre VRAM-startbild. Båda visar
figurerna. Stickprov var 20:e bildruta från 4000 till 4200 tog ungefär
200–250 ms per RunFrame. Med neutral spak och rastrering från 4060
sågs en annan pose vid 4080. Fri rörelse och träffar är ännu obekräftade.

## 2026-12-12 – Destinationsalfa och bildeffekter i God of War II

Baslinje e409a6b6. Profilering av två sparade GS-sekvenser från första
striden pekade på rektanglar med subtraktiv blandning och kopiering i
RGB5551. En av effekterna använde TEST 0x3C000. När GS ignorerade
testet av destinationsalfa mörknade även delar av bakgrunden som
skulle ha lämnats orörda.

Renderaren jämför nu alfans högsta bit med DATM före färg- och
djupskrivning. PSMCT24 passerar oavsett bitvärde enligt
[PS2tek om destination alpha test](https://israpps.github.io/ps2tek/).
RGB-kopior går genom texturfunktionen när HIGHLIGHT eller HIGHLIGHT2
är aktivt. För subtraktion med skalfaktor ett bearbetar SSE2 fyra
bildpunkter åt gången i hela 8×8-block. DECAL kan arbeta direkt med
RGB5551. Läsordningen behålls när ytorna överlappar.

Lokalt återspelades 425487 respektive 476750 registerskrivningar
från 4079–4080 och 4199–4200. Varje repetition återställde startminnet
och mätte från första skrivning till Flush. Median för de sista sju av
fjorton repetitioner, i millisekunder per sekvens.

| Sekvens | e409a6b6 | Med destinationsalfa | Med alla ändringar |
| --- | ---: | ---: | ---: |
| 4079–4080 | 227 | 206 | 99 |
| 4199–4200 | 208 | 235 | 95 |

Samtliga 4 MiB VRAM efter respektive sekvens matchade den långsamma
versionen med destinationsalfa byte för byte. Tiderna påverkas av
samtidig belastning. Återspelningen omfattar bara GS.

Hela emulatorn kördes från spelstart till 4200 med samma skriptade
inmatning och GPU aktiverad, utan UI. Tiden mellan de sparade
bildbuffertarna vid 3960 och 4200 var 50,63 s i den tidigare körningen
och 25,73 s i slutversionen. Det motsvarar 4,74 respektive 9,33
RunFrame-anrop per sekund. En mellanversion gav 8,79 och matchade
slutversionens bildbuffertar vid 4080 och 4200 byte för byte. Murarna
och porten syns nu. Stora delar av bakgrunden är fortfarande mörka.

94 tester passerade med obligatorisk GPU och med CPU utan SIMD.
Mot e409a6b6 misslyckades testen för destinationsalfa och maskerad
RGB-kopiering. Gradius V matchade tidigare bilder vid 300, 400 och 500.

## 2026-12-12 – Återkommande VU1-program och texturadressering

Baslinje b28fa72b. Tre körningar startade God of War II med samma
skriptade inmatning, GPU aktiverad och utan UI. Ett monotont tidtagarur
mätte hela intervallet från bildruta 3960 till 4200, inklusive
inmatning och uttag av ljud och bilder. Körningarna överlappade
delvis på värddatorn. Små tidsskillnader kan därför bero på belastning.

Baslinjen nådde gränsen på 1024 kompilerade block senast vid 360.
I stridsintervallet kördes 26,39 procent av VU1-paren kompilerat.
Med upp till 16 versioner per startadress räckte 585 block fram till
4200. Andelen kompilerade par i samma intervall blev 99,75 procent.
Hela blocket valideras fortfarande före återanvändning. Samtliga 33
sparade bildbuffertar matchade baslinjen byte för byte med enbart
denna ändring. Tiden för 240 bildrutor sjönk från 26,321 s till
24,530 s (9,12 respektive 9,78 bildrutor/s).

GS använder CLAMP_1 och CLAMP_2 separat. Innan spelet skriver registret
behålls tidigare kantbegränsning. Repeat och clamp fungerar i både
CPU- och OpenCL-renderaren. Regionlägen kan nå sidor utanför den
deklarerade texturstorleken och går därför genom den sekventiella
CPU-vägen. Registerfält jämfördes med [OpenKh](https://openkh.dev/kh2/file/raw-texture.html)
och regionlägen med [GSRendererSW](https://github.com/PCSX2/pcsx2/blob/master/pcsx2/GS/Renderers/SW/GSRendererSW.cpp).

Både med obligatorisk GPU och med CPU utan SIMD passerade 96 tester.
På baslinjen fångade de nya testerna förlorade VU1-block och
felaktig adressering. Gradius V matchade tidigare bilder byte för
byte vid 300, 400 och 500. Ett separat försök med COLCLAMP i
blandningssteget gav felaktiga färger i gränssnittet och ingår inte.

Med både VU1- och GS-ändringarna tog 3960–4200 23,655 s
(10,15 bildrutor/s). Andelen kompilerade par var 99,75 procent.
Vid 4080 och 4200 syntes mer struktur på statyn. Stora delar av
bakgrunden var fortfarande mörka. Ingen träff på VU1:s steggräns.
