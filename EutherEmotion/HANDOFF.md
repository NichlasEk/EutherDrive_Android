# EutherEmotion – paus 12 december 2026

Vi gick från svart bild och en låsning efter menyn till första striden
i God of War II. Nu syns Kratos, soldaterna, porten och statyn. Det är
en milstolpe att vara stolt över.

Arbetet är pausat. Vänta med nya körningar tills användaren vill fortsätta.

## Här står vi

I EutherDrive_Android på `main` är `c339d2e8` senaste kodändringen vid
pausen. Den är pushad och den lokala Release-versionen av gränssnittet
har fått samma PS2-kärna som i slutprovet. Andra lokala ändringar i
bland annat N64 och UI finns kvar. Låt dem och ospårade filer ligga.
Håll spel, BIOS och bildfångster lokala.

| Kodversion | Resultat i första striden |
| --- | --- |
| `e409a6b6` | Kedjad DMA och HIGHLIGHT gjorde figurerna synliga. De utdragna trianglarna försvann i båda mätbilderna. |
| `b28fa72b` | Destinationsalfa och snabbare bildeffekter gjorde porten synlig och nästan fördubblade hastigheten. |
| `c339d2e8` | VU1 återanvänder kompilerade program. GS följer spelets texturlägen. Statyn har fler detaljer. |

Senaste körningen med GPU utan UI tog 23,655 sekunder för 240 bildrutor
mellan 3960 och 4200, cirka **10,15 bildrutor/s**. Målet är 60.
VU1 körde 99,75 procent av instruktionsparen kompilerat i intervallet.
Alla 96 tester passerade både med GPU och med CPU utan SIMD.
Gradius V matchade referensbilderna byte för byte vid 300, 400 och 500.

## När vi fortsätter

1. Börja med den mörka bakgrunden. Följ samma pixel på muren genom
   ritstegen vid 4080 och 4200. Jämför färg och alfa före och efter
   blandning. Det tidigare COLCLAMP-provet gav fel färger i gränssnittet.
2. Mät sedan hela stridsintervallet igen med samma inmatning. Kör proven
   ett i taget för att minska påverkan från annan belastning.
3. Prova i öppet fönster. Spakutslag påverkar posen, men fri rörelse,
   träffar och hastighet i fönstret återstår att bekräfta.

Se [experimentloggen](EXPERIMENT.md) för mätmetod och tidigare försök.
Om de tillfälliga filerna finns kvar pekar `/tmp/eefps-current` på
testmappen. Där finns körprogrammet i `wrapgame/Program.cs`, slutprovet
i `wrapgame/run.log` och jämförelserna i `vuold/` och `vunew/`.
