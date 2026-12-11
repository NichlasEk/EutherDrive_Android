# EutherEmotion (PS2 Emulator for EutherDrive) — Status

**Senast uppdaterad:** 2026-12-11  
**Branch:** `main`  
**Bygge & tester:** `EutherEmotion.sln` bygger med **0 varningar, 0 fel** (`net8.0`) — **44/44** enhetstester gröna.

---

## Verifierade milstolpar

- **PS2 BIOS (`ps2-0160a-20010427.bin`):** Bootar hela Sony-kerneln, initierar 32 MB RDRAM, TLB/KSEG3, IOP, SIF, SPU2, CDVD och startar `OSDSYS` med **ren, korrekt 4:3-bild live i `EutherDrive.UI`** ("Sony Computer Entertainment" + glödande ljuspunkter med korrekt interlace-scanout och `ALPHA_1/2`-blending).
- **Gradius V (SLUS_207.12)** visar minneskortsdialogen i 640×448 med EE-tolken. Med skriptad handkontroll går det att passera titelskärmen, huvudmenyn och spelarvalet. Första banan visar nu skeppet, fiender och en rullande bakgrund. Skriptad styrning flyttar skeppet och långtestet når 720 poäng. Spelet går fortfarande långsammare än realtid. Testet använder en ISO med 2048 byte per sektor och amerikansk BIOS 0160a från 2001-04-27. Se [körprotokollet](EXPERIMENT.md) för begränsningar och reproduktion.
- **Prestanda i Gradius V** förbättrades från 178 till 82 sekunder för 12 miljarder EE-instruktioner med separat GS-tråd, cirka 49 % av realtid över hela testet. Ps2Adapter använder den nya tråden. I adaptertestet tog de sista 500 bildrutorna 28,54 s jämfört med 38,37 s med synkron GS. Alla 25 kontrollbilder matchade.
- **EutherDrive-integration:** `Ps2Adapter` är kopplad i `EutherDrive.Core` och `EutherDrive.UI` med stöd för `.elf`, `.iso` (med automatisk BIOS-detektering) och 4 MB PS2 BIOS `.bin`.

---

## Implementerade delsystem

| Komponent | Status | Nyckelfiler |
|---|---|---|
| **EE CPU (R5900 Interpreter)** | Fungerande | `EutherEmotion.Core/Cpu/EeInterpreter.cs`, `EeState.cs` — 32/64-bit MIPS, 128-bit `LQ`/`SQ`, MMI SIMD inklusive QFSRV och PPACB, `MULT`/`MADD`/`MULT1`/`DIV1`/`PLZCW`, COP0 (`TLBWI`/`TLBWR`/`TLBR`/`TLBP`, dedikerad Interrupt-vektor `0x8000_0200`, `ERET`), COP1 FPU. |
| **EE IL-JIT (Dynarec)** | Grund klar (616 MIPS på tät loop) | `EutherEmotion.Core/Cpu/EeJit.cs` — `DynamicMethod` med inlinad 4 KB fastmem page-table. Avstängd som default i `Ps2Adapter` tills hot-block-tröskel införs (undviker kall kompileringskostnad under boot). |
| **VU0 (COP2) & VU1** | Fungerande | `EutherEmotion.Core/Cpu/Vu0State.cs` (komplett 3D-matte: `VMULA`/`VMADDA`/`VMSUBA`, `VFTOI`/`VITOF`, `VDIV`/`VSQRT`/`VRSQRT`, `VOPMULA`/`VOPMSUB`, `VCLIPw`), `Vu1Unit.cs` (VLIW micro-mode + `XGKICK` -> GIF PATH1). |
| **Minne, Bus, DMAC, VIF, SIF** | Fungerande | `EeMemory.cs` (32 MB RDRAM, 16 KB Scratchpad, 4 MB BIOS, 2 MB IOP RAM, 4 KB fastmem + TLB KSEG3-mappning), `EeBus.cs`, `EeDmac.cs` (10 kanaler, chain mode, 64-bit `TTE=1`), `VifUnit.cs`, `SifController.cs`, `MchController.cs`. |
| **GIF & GS (Software + Hardware-gränssnitt)** | Fungerande | `GifController.cs` (`PACKED`/`REGLIST`/`IMAGE`), `SoftwareGsRenderer.cs` (4 MB VRAM, `SMODE2`/`DISPLAY`/`DISPFB` interlace-scanout, `FBMSK`, `ALPHA_1/2`, `TEST_1/2` alpha- & Z-test, `ZBUF_1/2`, `PSMT8`/`PSMT4` CLUT-paletter, `PSMCT16`/`24`/`32`, `BITBLTBUF`/`HWREG`, `ST`/`UV`-texturer, `OnVBlank` `VSINT`/`FIELD` + `FINISH`/`SIGNAL` IRQ), `HardwareGsRenderer.cs` (GPU-batcher förberedd för OpenGL/Vulkan). |
| **IOP, CDVD, SIO2, SPU2** | Fungerande | `IopCpu.cs` (R3000A), `IopBus.cs` (INTC, DMAC CDVD/SPU2/SIF0/SIF1), `IopTimers.cs`, `IopCdvd.cs` (`ReadCD`/`ReadDVD` + DMA ch3 + `ReadRTC`), `IopSio2.cs` (DualShock 2 Port 0), `IopSpu2.cs` (2 MB Sound RAM, 48-rösters PS-ADPCM, klockstyrd ADSR/ENVX och 48 kHz stereomixer). |
| **Loaders & CLI** | Fungerande | `ElfLoader.cs`, `Iso9660Disc.cs` (2048/2352-byte sektorer + `SYSTEM.CNF`), `EutherEmotion.Headless` (`--bios`, `--iso`, `--elf`, `--steps`, `--no-jit`, `--dump-ppm`, `--pad`, `--capture`, `--fixed-rtc`, `--threaded-gs`, `--bench`). |

---

## Nästa steg (när vi fortsätter)

1. **Gradius V och GS**
   Profilera bildtider under själva spelet på första banan och kontrollera återstående texturfel. Se [senaste körningarna](EXPERIMENT.md).
   Sidlayouten för PSMCT32, PSMCT16, PSMCT16S, PSMT8 och PSMT4 har kontrollerats.
   Trianglar använder perspektivkorrekta texturkoordinater. Kontroll av paletter och noggrann VU-timing återstår.
2. **Prestanda & JIT:**
   - Lägg till exekveringsräknare (hot-block-tröskel, t.ex. 32 körningar) i `EeJit` så kalla init-block tolkas medan varma spel- och loopblock JIT-kompileras.
   - Utöka `EeJit` med branch-linking samt inlining av FPU/VU0/MMI för högre FPS i riktiga spel.
3. **GPU-acceleration i `EutherDrive.UI`:**
   - Koppla `HardwareGsRenderer.OnFlushTriangles` till `EutherDrive.UI`:s OpenGL/Vulkan-yta för hårdvaruaccelererad PS2-rendering.
4. **Spelkompatibilitet (*Gradius V* m.fl.):**
   - Verifiera DualShock 2-input och ljud (SPU2 48 kHz) in-game, samt IPU (MPEG2-video) för mellansekvenser.
