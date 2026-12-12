# EutherEmotion (PS2 Emulator for EutherDrive) — Status

**Senast uppdaterad:** 2026-12-12<br>
**Branch:** `main`  
**Bygge & tester:** `EutherEmotion.sln` bygger med **0 varningar, 0 fel** (`net8.0`) — **77/77** enhetstester gröna.

---

## Verifierade milstolpar

- **PS2 BIOS (`ps2-0160a-20010427.bin`):** Bootar hela Sony-kerneln, initierar 32 MB RDRAM, TLB/KSEG3, IOP, SIF, SPU2, CDVD och startar `OSDSYS` med **ren, korrekt 4:3-bild live i `EutherDrive.UI`** ("Sony Computer Entertainment" + glödande ljuspunkter med korrekt interlace-scanout och `ALPHA_1/2`-blending).
- **Gradius V (SLUS_207.12)** visar minneskortsdialogen i 640×448 med EE-tolken. Med Enter upprepade gånger under Konami-loggan och X för att bekräfta går det att passera titelskärmen, huvudmenyn och spelarvalet. Försenad Start kan ge svart bild när introt använder IPU. Första banan visar nu skeppet, fiender och en rullande bakgrund. Skriptad styrning flyttar skeppet och långtestet når 720 poäng. Spelet går fortfarande långsammare än realtid. Testet använder en ISO med 2048 byte per sektor och amerikansk BIOS 0160a från 2001-04-27. Se [körprotokollet](EXPERIMENT.md) för begränsningar och reproduktion.
- **Prestanda i Gradius V** med adaptiv JIT och trådad mjukvaru-GS på Linux x64 nådde 34,7 emulerade bildrutor/s i början av banan och 18,1 i det tyngre avsnittet vid bildruta 3 401–3 700. Adapterprovet utan öppet fönster tog 113,74 s för 3 800 bildrutor. Se [mätningarna](EXPERIMENT.md).
- **VU1-JIT** kompilerar nu även korta loopar och instruktionsparet efter ett hopp. I Gradius V kördes 99,3 procent av paren kompilerat. Med OpenCL utan fönster tog 3 800 bildrutor 91,95 s. Början av banan nådde 45,2 bilder/s och det tyngre avsnittet 30,0 bilder/s i detta prov. Se [mätningarna](EXPERIMENT.md) för variationen mellan körningar.
- **Valbar OpenCL-rendering på Linux** med `EUTHEREMOTION_GPU=1` återanvänder oförändrade ytor. Uppladdning av ytdata minskade 54 procent i det tunga grafikspåret. CPU är standard för GS.
- **Indexerade trianglar med Z16 och Z16S** använder förberäknade kolumnadresser på CPU. Mjukvaru-GS förbereder palettordningen när paletten eller dess inställningar ändras. Med Vector256 beräknas textursida och position för åtta pixlar samtidigt på rader med minst åtta pixlar.
- **EE-JIT** kompilerar nu även COP1-flyttal, registeröverföringar och läsning och skrivning av flyttal i minnet. Den hanterar även teckentester, villkorliga hopp med länk, branch-likely och COP1-hopp. Korta kodblock valideras med överlappande läsningar.
- **Gradius V med OpenCL och utökat hoppstöd** nådde 52,9 bilder/s vid banstarten och 34,6 i det tunga avsnittet. Adapterprovet utan fönster tog 72,62 s för 3 800 bildrutor. Se [kontrollkörningen](EXPERIMENT.md).
- **Trådad grafikkö** skickar paket om 512 kommandon och rymmer 32 768 skrivningar. Med OpenCL på RTX 4090 utan fönster tog 3 800 bildrutor i Gradius V 95,90 och 100,35 s i två slutprov. Bakgrundslasten varierade kraftigt. Se [mätningarna](EXPERIMENT.md).
- **EutherDrive-integration:** `Ps2Adapter` är kopplad i `EutherDrive.Core` och `EutherDrive.UI` med stöd för `.elf`, `.iso` (med automatisk BIOS-detektering) och 4 MB PS2 BIOS `.bin`.

---

## Implementerade delsystem

| Komponent | Status | Nyckelfiler |
|---|---|---|
| **EE CPU (R5900 Interpreter)** | Fungerande | `EutherEmotion.Core/Cpu/EeInterpreter.cs`, `EeState.cs` — 32/64-bit MIPS, 128-bit `LQ`/`SQ`, MMI SIMD inklusive QFSRV och PPACB, `MULT`/`MADD`/`MULT1`/`DIV1`/`PLZCW`, COP0 (`TLBWI`/`TLBWR`/`TLBR`/`TLBP`, dedikerad Interrupt-vektor `0x8000_0200`, `ERET`), COP1 FPU. |
| **EE IL-JIT (Dynarec)** | Adaptiv | Efter 32 observationer kan återkommande block kompileras. LQ och SQ flyttar hela 128-bitarsregister. Koden valideras mot minnet vid varje anrop. Ps2Adapter använder JIT där .NET stöder dynamisk kompilering, med undantag för Android. Sätt `EUTHERDRIVE_PS2_DISABLE_JIT=1` före start för att köra tolken i appen. Headless har `--no-jit`. |
| **VU0 (COP2) & VU1** | Fungerande | `EutherEmotion.Core/Cpu/Vu0State.cs` (komplett 3D-matte: `VMULA`/`VMADDA`/`VMSUBA`, `VFTOI`/`VITOF`, `VDIV`/`VSQRT`/`VRSQRT`, `VOPMULA`/`VOPMSUB`, `VCLIPw`), `Vu1Unit.cs` och `Vu1Unit.Jit.cs` (adaptiv kompilering av VLIW-par och `XGKICK` till GIF PATH1). |
| **Minne, Bus, DMAC, VIF, SIF** | Fungerande | `EeMemory.cs` (32 MB RDRAM, 16 KB Scratchpad, 4 MB BIOS, 2 MB IOP RAM, 4 KB fastmem + TLB KSEG3-mappning), `EeBus.cs`, `EeDmac.cs` (10 kanaler, chain mode, 64-bit `TTE=1`), `VifUnit.cs`, `SifController.cs`, `MchController.cs`. |
| **GIF & GS (Software + Hardware-gränssnitt)** | Fungerande | `GifController.cs` (`PACKED`/`REGLIST`/`IMAGE`), `SoftwareGsRenderer.cs` (4 MB VRAM, `SMODE2`/`DISPLAY`/`DISPFB` interlace-scanout, `FBMSK`, `ALPHA_1/2`, `TEST_1/2` alpha- & Z-test, `ZBUF_1/2`, `PSMT8`/`PSMT4` CLUT-paletter, `PSMCT16`/`24`/`32`, `BITBLTBUF`/`HWREG`, `ST`/`UV`-texturer, `OnVBlank` `VSINT`/`FIELD` + `FINISH`/`SIGNAL` IRQ), `HardwareGsRenderer.cs` (GPU-batcher förberedd för OpenGL/Vulkan). |
| **IOP, CDVD, SIO2, SPU2** | Fungerande | `IopCpu.cs` (R3000A), `IopBus.cs` (INTC, DMAC CDVD/SPU2/SIF0/SIF1), `IopTimers.cs`, `IopCdvd.cs` (`ReadCD`/`ReadDVD` + DMA ch3 + `ReadRTC`), `IopSio2.cs` (DualShock 2 Port 0), `IopSpu2.cs` (2 MB Sound RAM, 48-rösters PS-ADPCM, klockstyrd ADSR/ENVX och 48 kHz stereomixer). |
| **Loaders & CLI** | Fungerande | `ElfLoader.cs`, `Iso9660Disc.cs` (2048/2352-byte sektorer + `SYSTEM.CNF`), `EutherEmotion.Headless` (`--bios`, `--iso`, `--elf`, `--steps`, `--no-jit`, `--dump-ppm`, `--pad`, `--capture`, `--fixed-rtc`, `--threaded-gs`, `--bench`). |

---

## Nästa steg (när vi fortsätter)

1. **Gradius V och GS**
   Mät tiden mellan presenterade bilder i de tyngre scenerna och kontrollera återstående texturfel på första banan. Se [senaste körningarna](EXPERIMENT.md).
   Sidlayouten för PSMCT32, PSMCT16, PSMCT16S, PSMT8 och PSMT4 har kontrollerats.
   Trianglar använder perspektivkorrekta texturkoordinater. Kontroll av paletter och noggrann VU-timing återstår.
2. **Prestanda & JIT:**
   - Profilera kvarvarande tolkad kod under spel och jämför fler titlar med och utan JIT.
   - Utöka `EeJit` med branch-linking samt inlining av FPU/VU0/MMI för högre FPS i riktiga spel.
3. **GPU-acceleration i `EutherDrive.UI`:**
   - Koppla `HardwareGsRenderer.OnFlushTriangles` till `EutherDrive.UI`:s OpenGL/Vulkan-yta för hårdvaruaccelererad PS2-rendering.
4. **Spelkompatibilitet (*Gradius V* m.fl.):**
   - Verifiera DualShock 2-input och ljud (SPU2 48 kHz) in-game, samt IPU (MPEG2-video) för mellansekvenser.
