using System.Diagnostics;
using EutherEmotion.Core;
using EutherEmotion.Core.Cpu;
using EutherEmotion.Core.Video;

namespace EutherEmotion.Headless;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return 0;
        }

        string? elfPath = null;
        string? biosPath = null;
        string? isoPath = null;
        string? dumpPpm = null;
        var captures = new Queue<(long Step, string Path)>();
        long maxSteps = 1_000_000;
        bool trace = false;
        bool logMmio = false;
        bool noJit = false;
        bool threadedGs = false;
        DateTime? fixedRtc = null;
        bool bench = false;
        bool hotspots = false;
        var pad = new Queue<(long Step, string Button)>();
        long previousStep = -1;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--elf" when i + 1 < args.Length:
                    elfPath = args[++i];
                    break;
                case "--bios" when i + 1 < args.Length:
                    biosPath = args[++i];
                    break;
                case "--iso" when i + 1 < args.Length:
                    isoPath = args[++i];
                    break;
                case "--dump-ppm" when i + 1 < args.Length:
                    dumpPpm = args[++i];
                    break;
                case "--capture":
                    if (i + 2 >= args.Length || !long.TryParse(args[++i], out long at) ||
                        at <= 0 || (captures.Count > 0 && at <= captures.Last().Step))
                    {
                        Console.Error.WriteLine("Expected --capture STEP PATH with increasing positive steps.");
                        return 1;
                    }
                    captures.Enqueue((at, args[++i]));
                    break;
                case "--steps" when i + 1 < args.Length:
                    maxSteps = long.Parse(args[++i]);
                    break;
                case "--pad":
                    if (i + 2 >= args.Length || !long.TryParse(args[++i], out long step) ||
                        step <= previousStep || args[i + 1] is not ("up" or "down" or "left" or "right" or "cross" or "circle" or "start" or "release"))
                    {
                        Console.Error.WriteLine("Expected --pad STEP BUTTON with increasing nonnegative steps.");
                        return 1;
                    }
                    previousStep = step;
                    pad.Enqueue((step, args[++i]));
                    break;
                case "--trace":
                    trace = true;
                    break;
                case "--mmio":
                    logMmio = true;
                    break;
                case "--fixed-rtc":
                    if (++i >= args.Length || !DateTime.TryParseExact(args[i], "yyyy-MM-ddTHH:mm:ss",
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None,
                        out var clock) || clock.Year is < 2000 or > 2099)
                    {
                        Console.Error.WriteLine("Expected --fixed-rtc YYYY-MM-DDTHH:mm:ss (2000-2099).");
                        return 1;
                    }
                    fixedRtc = clock;
                    break;
                case "--threaded-gs":
                    threadedGs = true;
                    break;
                case "--no-jit":
                    noJit = true;
                    break;
                case "--bench":
                    bench = true;
                    break;
                case "--hotspots":
                    hotspots = true;
                    break;
            }
        }

        if (bench)
        {
            RunBenchmark();
            return 0;
        }

        var renderer = new SoftwareGsRenderer(threadedGs);
        using var ps2 = new Ps2System(renderer);
        ps2.IopBus.Cdvd.FixedRtc = fixedRtc;
        ps2.UseJit = !noJit;
        ps2.OnConsoleOutput = msg => Console.Write(msg);
        ps2.OnIopConsoleOutput = msg => Console.Write(msg);

        if (logMmio)
        {
            var seenEeMmio = new HashSet<string>();
            ps2.Bus.LogMmio = msg =>
            {
                if (seenEeMmio.Add(msg))
                    Console.WriteLine(msg);
            };
            int iopMmioCount = 0;
            ps2.IopBus.LogMmio = msg =>
            {
                if (msg.Contains("CDVD") || msg.Contains("SIF1 PKT") || iopMmioCount < 20)
                    Console.WriteLine(msg);
                iopMmioCount++;
            };
            ps2.IopBus.Cdvd.Log = msg => Console.WriteLine(msg);
            ps2.IopBus.Sio2.Log = msg => Console.WriteLine(msg);
        }

        if (trace)
            ps2.Ee.TraceHook = (pc, instr) => Console.WriteLine($"{pc:X8}: {instr:X8}  {EeDisassembler.Disassemble(pc, instr)}");

        ps2.Ee.UnimplementedHook = (pc, instr, name) =>
            Console.WriteLine($"[WARN] Unimplemented {name} at 0x{pc:X8} (0x{instr:X8})");

        if (elfPath != null)
        {
            var info = ps2.LoadElf(elfPath);
            Console.WriteLine($"Loaded ELF '{elfPath}': entry=0x{info.EntryPoint:X8}, segments={info.SegmentsLoaded}, bytes={info.TotalBytesLoaded}");
        }
        else if (isoPath != null && biosPath != null)
        {
            var (disc, elf, bootSteps) = ps2.LoadIsoWithBios(isoPath, biosPath);
            Console.WriteLine($"Fast-Booted ISO '{isoPath}' with BIOS (kernel ready in {bootSteps:N0} steps): vol='{disc.VolumeId}', boot='{disc.BootElfPath}', entry=0x{elf.EntryPoint:X8}, bytes={elf.TotalBytesLoaded:N0}");
        }
        else if (isoPath != null)
        {
            var (disc, elf) = ps2.LoadIso(isoPath);
            Console.WriteLine($"Loaded ISO '{isoPath}': vol='{disc.VolumeId}', boot='{disc.BootElfPath}', vmode={disc.VideoMode}, sector={disc.SectorSize}, entry=0x{elf.EntryPoint:X8}, bytes={elf.TotalBytesLoaded:N0}");
        }
        else if (biosPath != null)
        {
            ps2.LoadBios(biosPath);
            Console.WriteLine($"Loaded BIOS '{biosPath}': entry=0x{ps2.Ee.State.Pc:X8}");
        }
        else
        {
            PrintUsage();
            return 1;
        }

        var sw = Stopwatch.StartNew();
        long executed = 0;
        var eeSamples = hotspots ? new Dictionary<uint, int>() : null;
        var iopSamples = hotspots ? new Dictionary<uint, int>() : null;
        var lastSyscalls = hotspots ? new Queue<string>(20) : null;
        if (hotspots)
        {
            ps2.Ee.HleSyscallHandler = num =>
            {
                if (lastSyscalls!.Count >= 16) lastSyscalls.Dequeue();
                lastSyscalls.Enqueue($"  syscall 0x{num:X2} pc=0x{ps2.Ee.State.Pc:X8} ra=0x{ps2.Ee.State.ReadGprU32(31):X8} a0=0x{ps2.Ee.State.ReadGprU32(4):X8}");
                return false;
            };
        }

        while (executed < maxSteps && ps2.Ee.State.Halted == 0)
        {
            while (pad.TryPeek(out var change) && change.Step <= executed)
            {
                string key = pad.Dequeue().Button;
                ps2.IopBus.Sio2.SetPadButtons(
                    select: false, start: key == "start", up: key == "up", right: key == "right",
                    down: key == "down", left: key == "left", l2: false, r2: false, l1: false, r1: false,
                    triangle: false, circle: key == "circle", cross: key == "cross", square: false);
                Console.WriteLine($"Pad at {executed} instructions: {key}");
            }
            long stop = pad.TryPeek(out var next) ? Math.Min(maxSteps, next.Step) : maxSteps;
            if (captures.TryPeek(out var capture)) stop = Math.Min(stop, capture.Step);
            int ran = ps2.RunInstructions((int)Math.Min(hotspots ? 10000 : 1 << 30, stop - executed));
            if (ran <= 0) break;
            executed += ran;
            while (captures.TryPeek(out capture) && capture.Step <= executed)
            {
                captures.Dequeue();
                Console.WriteLine($"Capture at {executed} PC={ps2.Ee.State.Pc:X8} kicks={ps2.Vu1.XgKicks} limits={ps2.Vu1.StepLimitHits}");
                DumpFrame(ps2, capture.Path);
            }
            if (hotspots && executed > maxSteps - maxSteps / 3)
            {
                uint ep = ps2.Ee.State.Pc & ~0xFu;
                uint ip = ps2.Iop.Pc & ~0xFu;
                eeSamples![ep] = eeSamples.GetValueOrDefault(ep) + 1;
                iopSamples![ip] = iopSamples.GetValueOrDefault(ip) + 1;
            }
        }
        renderer.Flush();
        sw.Stop();

        double mips = sw.Elapsed.TotalSeconds > 0 ? (executed / sw.Elapsed.TotalSeconds) / 1_000_000.0 : 0;
        uint epc;
        unsafe { epc = ps2.Ee.State.Cop0[Cop0Reg.Epc]; }
        if (threadedGs) Console.WriteLine($"GS parallel batches={renderer.ParallelBatchCount} gpu={renderer.GpuBatchCount} uploadedBytes={renderer.GpuUploadedBytes} reusedBytes={renderer.GpuReusedBytes} filledBytes={renderer.GpuFilledBytes}");
        if (ps2.UseJit) Console.WriteLine($"EE JIT blocks={ps2.Jit.CompiledBlockCount} generated={ps2.Jit.BlocksGenerated} instructions={ps2.Jit.CompiledInstructions}");
        Console.WriteLine($"Stopped: executed={executed:N0} instructions in {sw.Elapsed.TotalMilliseconds:F2} ms ({mips:F2} MIPS), EE_PC=0x{ps2.Ee.State.Pc:X8}, EPC=0x{epc:X8}, IOP_PC=0x{ps2.Iop.Pc:X8}, SIF(msflg=0x{ps2.Sif.MsFlg:X}, smflg=0x{ps2.Sif.SmFlg:X}, ctrl=0x{ps2.Sif.Ctrl:X}), VU1_Kicks={ps2.Vu1.XgKicks}, GS_Prims={(ps2.Gs as EutherEmotion.Core.Video.SoftwareGsRenderer)?.PrimitivesDrawn ?? 0}, Halted={ps2.Ee.State.Halted}");
        if (logMmio)
        {
            Console.WriteLine($"  EE  INTC(stat=0x{ps2.Intc.Stat:X}, mask=0x{ps2.Intc.Mask:X}) DMAC(ctrl=0x{ps2.Dmac.Ctrl:X}, stat=0x{ps2.Dmac.Stat:X}) SIF0(chcr=0x{ps2.Dmac.GetChannel(EutherEmotion.Core.Hardware.DmaChannelId.Sif0).Chcr:X}, qwc=0x{ps2.Dmac.GetChannel(EutherEmotion.Core.Hardware.DmaChannelId.Sif0).Qwc:X}) SIF1(chcr=0x{ps2.Dmac.GetChannel(EutherEmotion.Core.Hardware.DmaChannelId.Sif1).Chcr:X})");
            Console.WriteLine($"  IOP INTC(stat=0x{ps2.IopBus.IStat:X}, mask=0x{ps2.IopBus.IMask:X}, ctrl=0x{ps2.IopBus.ICtrl:X}) SIF0_words={ps2.Sif.Sif0WordCount} SIF1_words={ps2.Sif.Sif1WordCount} $v1=0x{ps2.Iop.Gpr[3]:X8} $a0=0x{ps2.Iop.Gpr[4]:X8} COP0_SR=0x{ps2.Iop.Cop0[12]:X8}");
            Console.WriteLine("  EE code:");
            for (int off = -16; off <= 20; off += 4)
            {
                uint a = (uint)(ps2.Ee.State.Pc + off);
                Console.WriteLine($"    {(off == 0 ? ">" : " ")} {a:X8}: {ps2.Bus.Read32(a):X8}  {EeDisassembler.Disassemble(a, ps2.Bus.Read32(a))}");
            }
            Console.WriteLine("  IOP code:");
            for (int off = -48; off <= 20; off += 4)
            {
                uint a = (uint)(ps2.Iop.Pc + off);
                Console.WriteLine($"    {(off == 0 ? ">" : " ")} {a:X8}: {ps2.IopBus.Read32(a):X8}  {EeDisassembler.Disassemble(a, ps2.IopBus.Read32(a))}");
            }
        }
        if (hotspots)
        {
            Console.WriteLine("  Top EE PCs (final third):");
            foreach (var kv in eeSamples!.OrderByDescending(k => k.Value).Take(8))
                Console.WriteLine($"    0x{kv.Key:X8}: {kv.Value} samples");
            Console.WriteLine("  Top IOP PCs (final third):");
            foreach (var kv in iopSamples!.OrderByDescending(k => k.Value).Take(8))
                Console.WriteLine($"    0x{kv.Key:X8}: {kv.Value} samples");
            var swGs = ps2.Gs as EutherEmotion.Core.Video.SoftwareGsRenderer;
            Console.WriteLine($"  GS CSR=0x{swGs?.Csr:X} IMR=0x{swGs?.Imr:X} SIGLBLID=0x{swGs?.SigLblId:X} Signals={swGs?.SignalCount} Finishes={swGs?.FinishCount}");
            Console.WriteLine($"  VU1 pairs={ps2.Vu1.MicroInstructionsExecuted} compiled={ps2.Vu1.CompiledPairs} blocks={ps2.Vu1.BlocksGenerated} limits={ps2.Vu1.StepLimitHits} tags={ps2.Vu1.GifTags} payloadQwords={ps2.Vu1.GifPayloadQwords}");
            Console.WriteLine($"  VIF1: {ps2.Vif1.DebugState}");
            Console.WriteLine($"  GV_STATE: 499620=0x{ps2.Bus.Read32(0x499620):X} 499630=0x{ps2.Bus.Read64(0x499630):X} 499638=0x{ps2.Bus.Read64(0x499638):X} 499688=0x{ps2.Bus.Read32(0x499688):X} 4996D0=0x{ps2.Bus.Read32(0x4996D0):X} 4996D8=0x{ps2.Bus.Read32(0x4996D8):X}");
            Console.WriteLine("  Last EE Syscalls:");
            foreach (var s in lastSyscalls!)
                Console.WriteLine(s);
        }
        if (dumpPpm != null) DumpFrame(ps2, dumpPpm);
        if (captures.Count > 0)
        {
            Console.Error.WriteLine($"Stopped before capture at {captures.Peek().Step}.");
            return 1;
        }
        return 0;
    }

    private static void DumpFrame(Ps2System ps2, string dumpPpm)
    {
        var fb = ps2.Gs.GetFrameBufferBgra32(out int w, out int h, out int stride);
        using var fs = File.Create(dumpPpm);
        var header = System.Text.Encoding.ASCII.GetBytes($"P6\n{w} {h}\n255\n");
        fs.Write(header);
        byte[] row = new byte[w * 3];
        for (int y = 0; y < h; y++)
        {
            int srcRow = y * stride;
            for (int x = 0; x < w; x++)
            {
                row[x * 3 + 0] = fb[srcRow + x * 4 + 2]; // R
                row[x * 3 + 1] = fb[srcRow + x * 4 + 1]; // G
                row[x * 3 + 2] = fb[srcRow + x * 4 + 0]; // B
            }
            fs.Write(row);
        }
        Console.WriteLine($"Dumped GS framebuffer ({w}x{h}) to '{dumpPpm}'.");
        if (ps2.Gs is EutherEmotion.Core.Video.SoftwareGsRenderer swGs)
            Console.WriteLine($"  GS Debug: {swGs.GetDebugSummary()}");
    }

    private static void RunBenchmark()
    {
        RunBenchmarkMode(useJit: false, "EE Interpreter");
        RunBenchmarkMode(useJit: true, "EE IL-JIT     ");
    }

    private static void RunBenchmarkMode(bool useJit, string label)
    {
        using var ps2 = new Ps2System();
        ps2.Reset();
        ps2.UseJit = useJit;

        const uint entry = 0x0010_0000u;
        ps2.Bus.Write32(entry + 0, 0x2508_0001u); // addiu $t0, $t0, 1
        ps2.Bus.Write32(entry + 4, 0x1509_FFFEu); // bne $t0, $t1, -2
        ps2.Bus.Write32(entry + 8, 0x0148_5021u); // addu $t2, $t2, $t0
        ps2.Bus.Write32(entry + 12, 0x0000_000Cu); // syscall

        ps2.Ee.Reset(entry);
        ps2.Ee.State.WriteGprS32(9, 10_000_000); // $t1 = 10M iterations (~30M instructions)
        ps2.Ee.HleSyscallHandler = _ => { ps2.Ee.State.Halted = 1; return true; };

        var sw = Stopwatch.StartNew();
        int ran = ps2.RunInstructions(40_000_000);
        sw.Stop();

        double mips = (ran / sw.Elapsed.TotalSeconds) / 1_000_000.0;
        Console.WriteLine($"{label} Benchmark: {ran:N0} instr in {sw.Elapsed.TotalMilliseconds:F1} ms => {mips:F2} MIPS ($t0={ps2.Ee.State.ReadGprU32(8)}, $t2=0x{ps2.Ee.State.ReadGprU32(10):X8})");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("EutherEmotion.Headless - PS2 Emulator CLI");
        Console.WriteLine("Usage:");
        Console.WriteLine("  --elf <path>   [--steps N] [--trace]");
        Console.WriteLine("  --bios <path>  [--steps N] [--trace]");
        Console.WriteLine("  --iso <path> [--bios <path>] [--no-jit] [--hotspots] [--dump-ppm <path>]");
        Console.WriteLine("  --fixed-rtc YYYY-MM-DDTHH:mm:ss  Freeze CDVD clock reads for repeatable runs.");
        Console.WriteLine("  --threaded-gs  Experimental software rendering on a dedicated thread.");
        Console.WriteLine("  --capture STEP PATH  Save a PPM at a given instruction count, repeat in order.");
        Console.WriteLine("  --pad STEP BUTTON  Replace pad state after STEP instructions, repeat in order.");
        Console.WriteLine("                     up, down, left, right, cross, circle, start, release");
        Console.WriteLine("  --bench        Run EE interpreter speed benchmark");
    }
}
