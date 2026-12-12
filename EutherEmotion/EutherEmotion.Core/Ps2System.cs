using System.Text;
using EutherEmotion.Core.Cpu;
using EutherEmotion.Core.Hardware;
using EutherEmotion.Core.Iop;
using EutherEmotion.Core.Loader;
using EutherEmotion.Core.Memory;
using EutherEmotion.Core.Scheduler;
using EutherEmotion.Core.Video;

namespace EutherEmotion.Core;

/// <summary>
/// Top-level PlayStation 2 system orchestrator for EutherEmotion.
/// Wires EE, IOP, Memory, Bus, Timers, INTC, DMAC, GIF, GS, SIF, SIO, and MCH.
/// </summary>
public sealed class Ps2System : IDisposable
{
    public EeMemory Memory { get; }
    public IGsRenderer Gs { get; }
    public GifController Gif { get; }
    public VifUnit Vif0 { get; }
    public VifUnit Vif1 { get; }
    public Vu1Unit Vu1 { get; }
    public EeIntc Intc { get; }
    public EeTimers Timers { get; }
    public EeSio Sio { get; }
    public MchController Mch { get; }
    public SifController Sif { get; }
    public EeDmac Dmac { get; }
    public EeBus Bus { get; }
    public EventScheduler Scheduler { get; }
    public EeInterpreter Ee { get; }
    public EeJit Jit { get; }
    public IopBus IopBus { get; }
    public IopCpu Iop { get; }

    private bool _useJit = true;
    public bool UseJit
    {
        get => _useJit;
        set => _useJit = Vu1.UseJit = value;
    }

    public bool HleElfMode { get; private set; }
    public bool IopEnabled { get; private set; }
    public Iso9660Disc? MountedDisc { get; private set; }
    public Action<string>? OnConsoleOutput { get; set; }
    public Action<string>? OnIopConsoleOutput { get; set; }

    private long _iopCycleDebt;
    private bool _disposed;

    public unsafe Ps2System(IGsRenderer? gsRenderer = null)
    {
        Memory = new EeMemory();
        Gs = gsRenderer ?? new SoftwareGsRenderer();
        Gif = new GifController(Gs);
        Vif0 = new VifUnit(0, Memory.Vu0Code, EeMemory.Vu0CodeSize, Memory.Vu0Data, EeMemory.Vu0DataSize, null);
        Vif1 = new VifUnit(1, Memory.Vu1Code, EeMemory.Vu1CodeSize, Memory.Vu1Data, EeMemory.Vu1DataSize, Gif);
        Vu1 = new Vu1Unit(Memory.Vu1Code, Memory.Vu1Data, Gif);
        Vif1.OnMscal = (addr, top, itop) =>
            Vu1.ExecuteMicro(addr == 0xFFFF_FFFFu ? (Vu1.Pc >> 3) : addr, top, itop);
        Intc = new EeIntc();
        if (Gs is SoftwareGsRenderer swGs)
            swGs.OnGsIrq = () => Intc.Raise(EeIrq.Gs);
        Timers = new EeTimers(Intc);
        Sio = new EeSio();
        Mch = new MchController();
        Sif = new SifController();
        Dmac = new EeDmac(Memory, Gif, Vif0, Vif1);
        Bus = new EeBus(Memory, Gs, Gif, Vif0, Vif1, Intc, Timers, Sio, Mch, Sif, Dmac);
        Scheduler = new EventScheduler();
        Ee = new EeInterpreter(Bus);
        Jit = new EeJit(Ee);
        // The JIT compares the mapped instructions on every block entry.
        // CACHE need not evict unchanged code, even when a game flushes
        // the instruction cache repeatedly during a frame.
        IopBus = new IopBus(Memory, Sif, Dmac);
        Iop = new IopCpu(IopBus);

        // Wire SIF FIFOs between EE DMAC and IOP Bus
        Dmac.OnSif1Qword = q =>
        {
            Sif.PushSif1Qword(q);
            IopBus.PumpIopSif1Dma();
        };
        Dmac.OnSif0ReadQword = () => Sif.TryPopSif0Qword();

        // Wire EE SIO & IOP TTY serial console output
        Sio.OnTxChar = ch => OnConsoleOutput?.Invoke(ch.ToString());
        IopBus.OnTtyChar = ch => OnIopConsoleOutput?.Invoke(ch.ToString());
    }

    public void Reset()
    {
        Memory.ClearRam();
        Gs.Reset();
        Bus.Reset();
        Vu1.Reset();
        Scheduler.Reset();
        Ee.Reset(0xBFC0_0000u);
        Jit.Reset();
        IopBus.Reset();
        Iop.Reset();
        _iopCycleDebt = 0;
        HleElfMode = false;
        IopEnabled = false;
        Ee.HleSyscallHandler = null;
        Ee.OnExceptionReturn = null;
    }

    public void LoadBios(string path) => LoadBios(File.ReadAllBytes(path));

    public void LoadBios(ReadOnlySpan<byte> biosData)
    {
        Reset();
        Memory.LoadBios(biosData);
        Ee.Reset(0xBFC0_0000u);
        Iop.Reset();
        HleElfMode = false;
        IopEnabled = true;
        Ee.HleSyscallHandler = null;
        ScheduleNextVBlank();
    }

    private void ScheduleNextVBlank()
    {
        Scheduler.ScheduleRelative(EventScheduler.CyclesPerFrameNtsc, ScheduledEventKind.VBlankStart, (_, _) =>
        {
            Gs.OnVBlank();
            Intc.Raise(EeIrq.VBlankStart);
            if (IopEnabled) IopBus.IStat |= 1u << 0; // IOP VBlank Start
            Scheduler.ScheduleRelative(EventScheduler.CyclesPerFrameNtsc / 12, ScheduledEventKind.VBlankEnd, (_, _) =>
            {
                Intc.Raise(EeIrq.VBlankEnd);
                if (IopEnabled) IopBus.IStat |= 1u << 11; // IOP VBlank End
            });
            ScheduleNextVBlank();
        });
    }

    public ElfLoadResult LoadElf(string path) => LoadElf(File.ReadAllBytes(path));

    public ElfLoadResult LoadElf(ReadOnlySpan<byte> elfBytes)
    {
        Reset();
        var result = ElfLoader.Load(elfBytes, Bus);
        Ee.Reset(result.EntryPoint);
        Ee.State.WriteGprS32(29, 0x01FF_FFF0);
        HleElfMode = true;
        IopEnabled = false;
        Ee.HleSyscallHandler = HandleElfHleSyscall;
        return result;
    }

    public (Ps2DiscInfo Disc, ElfLoadResult Elf) LoadIso(string isoPath)
    {
        MountedDisc?.Dispose();
        MountedDisc = Iso9660Disc.Open(isoPath);
        IopBus.Cdvd.Disc = MountedDisc;

        if (string.IsNullOrWhiteSpace(MountedDisc.Info.BootElfPath) ||
            !MountedDisc.TryReadFile(MountedDisc.Info.BootElfPath, out byte[]? elfBytes) ||
            elfBytes == null)
        {
            throw new InvalidDataException($"Could not locate BOOT2 ELF '{MountedDisc.Info.BootElfPath}' inside '{isoPath}'.");
        }

        var elfRes = LoadElf(elfBytes);
        IopBus.Cdvd.Disc = MountedDisc;
        return (MountedDisc.Info, elfRes);
    }

    /// <summary>
    /// Fast-Boot: boots the real PS2 BIOS kernel (setting up real Sony EE SYSCALLs, TLB,
    /// INTC, DMAC, Timers, and IOP), then loads the disc's BOOT2 ELF into EE RAM and jumps to it.
    /// </summary>
    public unsafe (Ps2DiscInfo Disc, ElfLoadResult Elf, int BiosBootSteps) LoadIsoWithBios(string isoPath, string biosPath)
    {
        LoadBios(biosPath);
        MountedDisc?.Dispose();
        MountedDisc = Iso9660Disc.Open(isoPath);
        IopBus.Cdvd.Disc = MountedDisc;

        if (string.IsNullOrWhiteSpace(MountedDisc.Info.BootElfPath) ||
            !MountedDisc.TryReadFile(MountedDisc.Info.BootElfPath, out byte[]? elfBytes) ||
            elfBytes == null)
        {
            throw new InvalidDataException($"Could not locate BOOT2 ELF '{MountedDisc.Info.BootElfPath}' inside '{isoPath}'.");
        }

        // Run real PS2 BIOS until EE kernel has initialized (BEV=0 and entered EELOAD at 0x0008_xxxx)
        int bootSteps = 0;
        const int maxBootSteps = 50_000_000;
        while (bootSteps < maxBootSteps && Ee.State.Halted == 0)
        {
            bootSteps += RunInstructions(4096);
            bool bevCleared = (Ee.State.Cop0[Cop0Reg.Status] & (1u << 22)) == 0;
            if (bevCleared && Ee.State.Pc >= 0x0008_0000u && Ee.State.Pc < 0x0009_0000u)
                break;
        }

        // Load game's BOOT2 ELF into EE RAM while keeping the real Sony kernel & IOP alive
        var elfRes = ElfLoader.Load(elfBytes, Bus);
        Jit.Reset();

        Ee.State.Pc = elfRes.EntryPoint;
        Ee.State.NextPc = elfRes.EntryPoint + 4;
        Ee.State.BranchPending = 0;
        Ee.State.InDelaySlot = 0;
        Ee.State.WriteGprS32(29, 0x01FF_FFF0); // $sp
        Ee.State.WriteGprS32(4, 0);            // argc = 0
        Ee.State.WriteGprS32(5, 0);            // argv = null

        // Fast boot bypasses ExecPS2. The CRT clears registers and obtains
        // argc/argv from the buffer filled by the kernel's SetupThread.
        string executable = @"cdrom0:\" + MountedDisc.Info.BootElfPath.Replace('/', '\\');
        Ee.HleSyscallHandler = id =>
        {
            if (id != 60) return false;
            uint address = Ee.State.ReadGprU32(7);
            uint resume = Ee.State.Pc;
            Ee.HleSyscallHandler = null;
            Ee.OnExceptionReturn = pc =>
            {
                if (pc != resume) return;
                Ee.OnExceptionReturn = null;
                WriteBootArguments(Memory.GetMainRamSpan(), address, executable);
            };
            return false;
        };

        return (MountedDisc.Info, elfRes, bootSteps);
    }

    internal static void WriteBootArguments(Span<byte> ram, uint address, string executable)
    {
        const int offset = 4 + 16 * 4;
        if (address == 0 || (address & 3) != 0 || executable.Length >= 256 ||
            (long)address + offset + executable.Length + 1 > ram.Length) return;
        var args = ram[(int)address..];
        if (BitConverter.ToUInt32(args) != 0) return;
        BitConverter.TryWriteBytes(args, 1);
        BitConverter.TryWriteBytes(args[4..], address + offset);
        BitConverter.TryWriteBytes(args[8..], 0);
        int size = Encoding.ASCII.GetBytes(executable, args[offset..]);
        args[offset + size] = 0;
    }

    public int RunInstructions(int count)
    {
        int total = 0;
        while (total < count && Ee.State.Halted == 0)
        {
            int slice = Math.Min(count - total, 256);
            int ran = UseJit ? Jit.RunBlock(slice) : Ee.RunBlock(slice);
            if (ran <= 0) break;

            total += ran;
            Timers.Step(ran);
            Scheduler.Advance(ran);
            Scheduler.DispatchDueEvents();

            // Run IOP at 1/8th EE clock (36.864 MHz vs 294.912 MHz)
            if (IopEnabled)
            {
                _iopCycleDebt += ran;
                int iopSteps = (int)(_iopCycleDebt >> 3);
                if (iopSteps > 0)
                {
                    _iopCycleDebt -= iopSteps << 3;
                    Iop.RunBlock(iopSteps);
                    IopBus.Timers.Step(iopSteps);
                }
            }

            IopBus.Spu2.AdvanceCycles(ran);
            CheckEeInterrupts();
        }
        return total;
    }

    public void RunFrame()
    {
        long targetCycle = Scheduler.CurrentCycle + EventScheduler.CyclesPerFrameNtsc;
        while (Scheduler.CurrentCycle < targetCycle && Ee.State.Halted == 0)
        {
            long remaining = targetCycle - Scheduler.CurrentCycle;
            int slice = (int)Math.Min(remaining, 256);
            if (slice <= 0) slice = 1;
            RunInstructions(slice);
        }
    }

    private unsafe void CheckEeInterrupts()
    {
        uint cause = Ee.State.Cop0[Cop0Reg.Cause];
        if (Intc.IsInterruptPending) cause |= 1u << 10; else cause &= ~(1u << 10);
        if (Dmac.IsInterruptPending) cause |= 1u << 11; else cause &= ~(1u << 11);
        Ee.State.Cop0[Cop0Reg.Cause] = cause;

        uint status = Ee.State.Cop0[Cop0Reg.Status];
        // EE requires IE (bit 0), EIE (bit 16), and neither EXL (bit 1) nor ERL (bit 2)
        if ((status & 0x0001_0007u) == 0x0001_0001u && (status & cause & 0xFF00u) != 0)
        {
            // If we stopped right on a branch delay slot (e.g. an 8-instr idle loop), finish the delay slot first!
            if (Ee.State.BranchPending != 0)
                Ee.Step();

            status = Ee.State.Cop0[Cop0Reg.Status];
            if ((status & 0x0001_0007u) == 0x0001_0001u && (status & cause & 0xFF00u) != 0)
                Ee.RaiseException(EeExceptionCode.Interrupt, Ee.State.Pc, false);
        }
    }

    private bool HandleElfHleSyscall(int syscallNum)
    {
        switch (syscallNum)
        {
            case 0x04: // Exit
            case 0x05: // LoadExecPS2
                Ee.State.Halted = 1;
                return true;

            case 0x70: // GsPutIMR
            case 0x71: // GsGetIMR
            case 0x02: // SetGsCrt
            case 0x64: // FlushCache
                Ee.State.WriteGprS32(2, 0);
                return true;

            case 0x7F: // Custom EutherEmotion debug print
            {
                uint ptr = Ee.State.ReadGprU32(4);
                var sb = new StringBuilder();
                for (int i = 0; i < 4096; i++)
                {
                    byte b = Bus.Read8(ptr + (uint)i);
                    if (b == 0) break;
                    sb.Append((char)b);
                }
                OnConsoleOutput?.Invoke(sb.ToString());
                return true;
            }

            default:
                return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MountedDisc?.Dispose();
        MountedDisc = null;
        Gs.Dispose();
        Memory.Dispose();
    }
}
