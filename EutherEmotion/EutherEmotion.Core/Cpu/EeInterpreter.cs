using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using EutherEmotion.Core.Memory;

namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Emotion Engine R5900 interpreter.
/// Supports MIPS-I/II/III/IV 32/64-bit ISA, R5900 128-bit LQ/SQ &amp; MMI SIMD,
/// COP0 exceptions/control, and COP1 single-precision FPU.
/// </summary>
public sealed unsafe class EeInterpreter
{
    public EeState State;
    public EeBus Bus { get; }
    public Vu0Unit Vu0 { get; } = new();

    /// <summary>
    /// Optional HLE syscall hook (used when running standalone ELFs without a PS2 BIOS).
    /// Receives the syscall number in $v1 (reg 3). Return true if handled by HLE.
    /// </summary>
    public Func<int, bool>? HleSyscallHandler { get; set; }
    internal Action<uint>? OnExceptionReturn { get; set; }

    /// <summary>Optional trace callback invoked before each executed instruction (pc, opcode).</summary>
    public Action<uint, uint>? TraceHook { get; set; }

    /// <summary>Optional warning callback for unimplemented instructions.</summary>
    public Action<uint, uint, string>? UnimplementedHook { get; set; }

    /// <summary>Invoked on R5900 CACHE instruction (used to invalidate JIT code cache).</summary>
    public Action? OnCacheFlush { get; set; }

    private readonly TlbEntry[] _tlb = new TlbEntry[48];
    private bool _pcOverridden;

    public EeInterpreter(EeBus bus)
    {
        Bus = bus;
        Reset();
    }

    public void Reset(uint entryPc = 0xBFC0_0000u)
    {
        State.Reset(entryPc);
        Vu0.Reset();
        Array.Clear(_tlb);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int RunBlock(int maxInstructions)
    {
        if (maxInstructions >= 32 && State.Halted == 0 && TraceHook == null &&
            TryRunIdleLoop(maxInstructions))
            return maxInstructions;

        int executed = 0;
        while (executed < maxInstructions && State.Halted == 0)
        {
            Step();
            executed++;
        }
        return executed;
    }

    internal bool TryRunIdleLoop(int budget)
    {
        // The last branch target is a hint only. Revalidate the entire loop on
        // every slice, including the delay slot, to observe DMA and code edits.
        uint target = State.BranchTarget;
        uint position = State.Pc - target;
        if (position > 60 || ((State.Pc | target) & 3) != 0) return false;
        byte* page = Bus.Memory.ReadPages[target >> EeMemory.PageShift];
        if (page == null) return false;

        int offset = (int)(target & EeMemory.PageMask);
        int limit = Math.Min(16, (EeMemory.PageSize - offset) / 4);
        uint* code = (uint*)(page + offset);
        int branch = 0;
        while (branch < limit && code[branch] == 0) branch++;
        if (branch + 1 >= limit || code[branch] != (0x10000000u | (ushort)(-branch - 1)) ||
            code[branch + 1] != 0) return false;

        int index = (int)(position >> 2);
        int delay = branch + 1;
        if (index > delay || (index == delay) != (State.BranchPending != 0)) return false;

        // A slice may end anywhere in NOP* / BEQ zero,zero,target / NOP.
        // Match Step even when the next instruction is the delay slot.
        int next = (int)((position / 4 + (uint)budget) % (uint)(delay + 1));
        State.Pc = target + (uint)(next * 4);
        State.NextPc = State.Pc + 4;
        State.BranchPending = (byte)(next == delay ? 1 : 0);
        State.InDelaySlot = 0;
        State.Gpr[0] = State.Gpr[1] = State.Gpr[2] = State.Gpr[3] = 0;
        State.InstructionsExecuted += (uint)budget;
        State.Cop0[Cop0Reg.Count] += (uint)budget;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Step()
    {
        if (State.Halted != 0)
            return;

        uint pc = State.Pc;
        uint instr = Bus.Read32(pc);

        TraceHook?.Invoke(pc, instr);

        bool wasBranchPending = State.BranchPending != 0;
        uint branchTarget = State.BranchTarget;

        State.InDelaySlot = wasBranchPending ? (byte)1 : (byte)0;
        State.BranchPending = 0;
        State.Pc = pc + 4;
        State.NextPc = pc + 8;
        _pcOverridden = false;

        if (instr != 0) ExecuteInstruction(pc, instr);

        // Enforce $zero == 0
        Vector128<uint>.Zero.StoreUnsafe(ref State.Gpr[0]);

        if (wasBranchPending && !_pcOverridden)
        {
            State.Pc = branchTarget;
            State.NextPc = branchTarget + 4;
        }

        State.InDelaySlot = 0;
        State.InstructionsExecuted++;
        State.Cop0[Cop0Reg.Count]++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ScheduleBranch(uint target)
    {
        State.BranchPending = 1;
        State.BranchTarget = target;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NullifyDelaySlot()
    {
        // Branch-likely not taken: skip the delay-slot instruction
        State.Pc += 4;
        State.NextPc = State.Pc + 4;
    }

    public void RaiseException(EeExceptionCode code, uint faultingPc, bool inDelaySlot)
    {
        uint status = State.Cop0[Cop0Reg.Status];
        bool exl = (status & 2u) != 0;

        if (!exl)
        {
            State.Cop0[Cop0Reg.Epc] = inDelaySlot ? faultingPc - 4 : faultingPc;
            uint cause = State.Cop0[Cop0Reg.Cause] & ~0x8000_007Cu;
            if (inDelaySlot) cause |= 0x8000_0000u;
            cause |= ((uint)code & 0x1Fu) << 2;
            State.Cop0[Cop0Reg.Cause] = cause;
            State.Cop0[Cop0Reg.Status] = status | 2u; // Set EXL
        }
        else
        {
            uint cause = State.Cop0[Cop0Reg.Cause] & ~0x0000_007Cu;
            cause |= ((uint)code & 0x1Fu) << 2;
            State.Cop0[Cop0Reg.Cause] = cause;
        }

        bool bev = (status & (1u << 22)) != 0;
        uint vector = code == EeExceptionCode.Interrupt
            ? (bev ? 0xBFC0_0400u : 0x8000_0200u)  // R5900 dedicated Interrupt vector
            : (bev ? 0xBFC0_0380u : 0x8000_0180u); // R5900 Common Exception vector
        State.BranchPending = 0;
        State.Pc = vector;
        State.NextPc = vector + 4;
        _pcOverridden = true;
    }

    private void ExecuteInstruction(uint pc, uint instr)
    {
        uint op = instr >> 26;
        int rs = (int)((instr >> 21) & 0x1F);
        int rt = (int)((instr >> 16) & 0x1F);
        short simm = (short)(instr & 0xFFFF);
        uint uimm = instr & 0xFFFF;

        switch (op)
        {
            case 0x00: ExecuteSpecial(pc, instr, rs, rt); break;
            case 0x01: ExecuteRegImm(pc, rs, rt, simm); break;

            case 0x02: // J
                ScheduleBranch(((pc + 4) & 0xF000_0000u) | ((instr & 0x03FF_FFFFu) << 2));
                break;
            case 0x03: // JAL
                State.WriteGprS32(31, (int)(pc + 8));
                ScheduleBranch(((pc + 4) & 0xF000_0000u) | ((instr & 0x03FF_FFFFu) << 2));
                break;

            case 0x04: // BEQ
                if (State.ReadGprU64(rs) == State.ReadGprU64(rt))
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                break;
            case 0x05: // BNE
                if (State.ReadGprU64(rs) != State.ReadGprU64(rt))
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                break;
            case 0x06: // BLEZ
                if (State.ReadGprS64(rs) <= 0)
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                break;
            case 0x07: // BGTZ
                if (State.ReadGprS64(rs) > 0)
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                break;

            case 0x08: // ADDI
            {
                int a = State.ReadGprS32(rs);
                int res = a + simm;
                if (((a ^ res) & (simm ^ res)) < 0)
                    RaiseException(EeExceptionCode.Overflow, pc, State.InDelaySlot != 0);
                else
                    State.WriteGprS32(rt, res);
                break;
            }
            case 0x09: // ADDIU
                State.WriteGprS32(rt, State.ReadGprS32(rs) + simm);
                break;
            case 0x0A: // SLTI
                State.WriteGprU64(rt, State.ReadGprS64(rs) < simm ? 1ul : 0ul);
                break;
            case 0x0B: // SLTIU
                State.WriteGprU64(rt, State.ReadGprU64(rs) < (ulong)(long)simm ? 1ul : 0ul);
                break;
            case 0x0C: // ANDI
                State.WriteGprU64(rt, State.ReadGprU64(rs) & uimm);
                break;
            case 0x0D: // ORI
                State.WriteGprU64(rt, State.ReadGprU64(rs) | uimm);
                break;
            case 0x0E: // XORI
                State.WriteGprU64(rt, State.ReadGprU64(rs) ^ uimm);
                break;
            case 0x0F: // LUI
                State.WriteGprS32(rt, (int)(uimm << 16));
                break;

            case 0x10: ExecuteCop0(pc, instr, rs, rt); break;
            case 0x11: ExecuteCop1(pc, instr, rs, rt); break;
            case 0x12: // COP2 (VU0 macro mode)
                Vu0.ExecuteMacro(instr, ref State);
                break;

            case 0x14: // BEQL
                if (State.ReadGprU64(rs) == State.ReadGprU64(rt))
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                else
                    NullifyDelaySlot();
                break;
            case 0x15: // BNEL
                if (State.ReadGprU64(rs) != State.ReadGprU64(rt))
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                else
                    NullifyDelaySlot();
                break;
            case 0x16: // BLEZL
                if (State.ReadGprS64(rs) <= 0)
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                else
                    NullifyDelaySlot();
                break;
            case 0x17: // BGTZL
                if (State.ReadGprS64(rs) > 0)
                    ScheduleBranch((uint)(pc + 4 + (simm << 2)));
                else
                    NullifyDelaySlot();
                break;

            case 0x18: // DADDI
            {
                long a = State.ReadGprS64(rs);
                long res = a + simm;
                if (((a ^ res) & ((long)simm ^ res)) < 0)
                    RaiseException(EeExceptionCode.Overflow, pc, State.InDelaySlot != 0);
                else
                    State.WriteGprS64(rt, res);
                break;
            }
            case 0x19: // DADDIU
                State.WriteGprS64(rt, State.ReadGprS64(rs) + simm);
                break;

            case 0x1A: // LDL
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 7u) * 8);
                ulong mem = Bus.Read64(addr & ~7u);
                ulong cur = State.ReadGprU64(rt);
                ulong mask = (1ul << (56 - shift)) - 1ul;
                if (shift == 56) mask = 0;
                State.WriteGprU64(rt, (cur & mask) | (mem << (56 - shift)));
                break;
            }
            case 0x1B: // LDR
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 7u) * 8);
                ulong mem = Bus.Read64(addr & ~7u);
                ulong cur = State.ReadGprU64(rt);
                ulong mask = shift == 0 ? 0ul : ~((1ul << (64 - shift)) - 1ul);
                State.WriteGprU64(rt, (cur & mask) | (mem >> shift));
                break;
            }

            case 0x1C: ExecuteMmi(pc, instr, rs, rt); break;

            case 0x1E: // LQ (128-bit load)
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                State.WriteGpr128(rt, Bus.Read128(addr));
                break;
            }
            case 0x1F: // SQ (128-bit store)
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                Bus.Write128(addr, State.ReadGpr128(rt));
                break;
            }

            // Standard Loads
            case 0x20: State.WriteGprS32(rt, (sbyte)Bus.Read8((uint)(State.ReadGprU32(rs) + simm))); break;       // LB
            case 0x21: State.WriteGprS32(rt, (short)Bus.Read16((uint)(State.ReadGprU32(rs) + simm))); break;      // LH
            case 0x22: // LWL
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 3u) * 8);
                uint mem = Bus.Read32(addr & ~3u);
                uint cur = State.ReadGprU32(rt);
                uint mask = (1u << (24 - shift)) - 1u;
                State.WriteGprS32(rt, (int)((cur & mask) | (mem << (24 - shift))));
                break;
            }
            case 0x23: State.WriteGprS32(rt, (int)Bus.Read32((uint)(State.ReadGprU32(rs) + simm))); break;        // LW
            case 0x24: State.WriteGprU64(rt, Bus.Read8((uint)(State.ReadGprU32(rs) + simm))); break;              // LBU
            case 0x25: State.WriteGprU64(rt, Bus.Read16((uint)(State.ReadGprU32(rs) + simm))); break;             // LHU
            case 0x26: // LWR
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 3u) * 8);
                uint mem = Bus.Read32(addr & ~3u);
                uint cur = State.ReadGprU32(rt);
                uint mask = shift == 0 ? 0u : ~((1u << (32 - shift)) - 1u);
                State.WriteGprS32(rt, (int)((cur & mask) | (mem >> shift)));
                break;
            }
            case 0x27: State.WriteGprU64(rt, Bus.Read32((uint)(State.ReadGprU32(rs) + simm))); break;             // LWU

            // Standard Stores
            case 0x28: Bus.Write8((uint)(State.ReadGprU32(rs) + simm), (byte)State.ReadGprU32(rt)); break;        // SB
            case 0x29: Bus.Write16((uint)(State.ReadGprU32(rs) + simm), (ushort)State.ReadGprU32(rt)); break;     // SH
            case 0x2A: // SWL
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 3u) * 8);
                uint mem = Bus.Read32(addr & ~3u);
                uint val = State.ReadGprU32(rt);
                uint mask = shift == 24 ? 0u : ~((1u << (shift + 8)) - 1u);
                Bus.Write32(addr & ~3u, (mem & mask) | (val >> (24 - shift)));
                break;
            }
            case 0x2B: Bus.Write32((uint)(State.ReadGprU32(rs) + simm), State.ReadGprU32(rt)); break;             // SW
            case 0x2C: // SDL
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 7u) * 8);
                ulong mem = Bus.Read64(addr & ~7u);
                ulong val = State.ReadGprU64(rt);
                ulong mask = shift == 56 ? 0ul : ~((1ul << (shift + 8)) - 1ul);
                Bus.Write64(addr & ~7u, (mem & mask) | (val >> (56 - shift)));
                break;
            }
            case 0x2D: // SDR
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 7u) * 8);
                ulong mem = Bus.Read64(addr & ~7u);
                ulong val = State.ReadGprU64(rt);
                ulong mask = shift == 0 ? 0ul : (1ul << shift) - 1ul;
                Bus.Write64(addr & ~7u, (mem & mask) | (val << shift));
                break;
            }
            case 0x2E: // SWR
            {
                uint addr = (uint)(State.ReadGprU32(rs) + simm);
                int shift = (int)((addr & 3u) * 8);
                uint mem = Bus.Read32(addr & ~3u);
                uint val = State.ReadGprU32(rt);
                uint mask = shift == 0 ? 0u : (1u << shift) - 1u;
                Bus.Write32(addr & ~3u, (mem & mask) | (val << shift));
                break;
            }
            case 0x2F: // CACHE (invalidate JIT code cache on I-cache flush)
                OnCacheFlush?.Invoke();
                break;

            case 0x31: // LWC1
                State.WriteFprU32(rt, Bus.Read32((uint)(State.ReadGprU32(rs) + simm)));
                break;
            case 0x33: break; // PREF (no-op)
            case 0x36: // LQC2 (128-bit load to VU0 VF)
                Vu0.WriteVf(rt, Bus.Read128((uint)(State.ReadGprU32(rs) + simm)).AsSingle());
                break;
            case 0x37: State.WriteGprU64(rt, Bus.Read64((uint)(State.ReadGprU32(rs) + simm))); break;             // LD
            case 0x39: // SWC1
                Bus.Write32((uint)(State.ReadGprU32(rs) + simm), State.ReadFprU32(rt));
                break;
            case 0x3E: // SQC2 (128-bit store from VU0 VF)
                Bus.Write128((uint)(State.ReadGprU32(rs) + simm), Vu0.ReadVf(rt).AsUInt32());
                break;
            case 0x3F: Bus.Write64((uint)(State.ReadGprU32(rs) + simm), State.ReadGprU64(rt)); break;             // SD

            default:
                UnimplementedHook?.Invoke(pc, instr, $"OP 0x{op:X2}");
                break;
        }
    }

    private void ExecuteSpecial(uint pc, uint instr, int rs, int rt)
    {
        int rd = (int)((instr >> 11) & 0x1F);
        int shamt = (int)((instr >> 6) & 0x1F);
        uint funct = instr & 0x3F;
        switch (funct)
        {
            case 0x00: State.WriteGprS32(rd, (int)(State.ReadGprU32(rt) << shamt)); break;                         // SLL
            case 0x02: State.WriteGprS32(rd, (int)(State.ReadGprU32(rt) >> shamt)); break;                         // SRL
            case 0x03: State.WriteGprS32(rd, State.ReadGprS32(rt) >> shamt); break;                                // SRA
            case 0x04: State.WriteGprS32(rd, (int)(State.ReadGprU32(rt) << (int)(State.ReadGprU32(rs) & 31))); break;  // SLLV
            case 0x06: State.WriteGprS32(rd, (int)(State.ReadGprU32(rt) >> (int)(State.ReadGprU32(rs) & 31))); break;  // SRLV
            case 0x07: State.WriteGprS32(rd, State.ReadGprS32(rt) >> (int)(State.ReadGprU32(rs) & 31)); break;         // SRAV

            case 0x08: // JR
                ScheduleBranch(State.ReadGprU32(rs));
                break;
            case 0x09: // JALR
            {
                uint target = State.ReadGprU32(rs);
                State.WriteGprS32(rd, (int)(pc + 8));
                ScheduleBranch(target);
                break;
            }
            case 0x0A: // MOVZ
                if (State.ReadGprU64(rt) == 0) State.WriteGprU64(rd, State.ReadGprU64(rs));
                break;
            case 0x0B: // MOVN
                if (State.ReadGprU64(rt) != 0) State.WriteGprU64(rd, State.ReadGprU64(rs));
                break;

            case 0x0C: // SYSCALL
            {
                int syscallNum = State.ReadGprS32(3); // $v1
                if (HleSyscallHandler == null || !HleSyscallHandler(syscallNum))
                    RaiseException(EeExceptionCode.Syscall, pc, State.InDelaySlot != 0);
                break;
            }
            case 0x0D: // BREAK
                RaiseException(EeExceptionCode.Break, pc, State.InDelaySlot != 0);
                break;
            case 0x0F: break; // SYNC

            case 0x10: State.WriteGprU64(rd, State.Hi); break;  // MFHI
            case 0x11: State.Hi = State.ReadGprU64(rs); break;  // MTHI
            case 0x12: State.WriteGprU64(rd, State.Lo); break;  // MFLO
            case 0x13: State.Lo = State.ReadGprU64(rs); break;  // MTLO

            case 0x14: State.WriteGprU64(rd, State.ReadGprU64(rt) << (int)(State.ReadGprU32(rs) & 63)); break;  // DSLLV
            case 0x16: State.WriteGprU64(rd, State.ReadGprU64(rt) >> (int)(State.ReadGprU32(rs) & 63)); break;  // DSRLV
            case 0x17: State.WriteGprS64(rd, State.ReadGprS64(rt) >> (int)(State.ReadGprU32(rs) & 63)); break;  // DSRAV

            case 0x18: // MULT (R5900 also writes lo to rd if rd != 0!)
            {
                long prod = (long)State.ReadGprS32(rs) * State.ReadGprS32(rt);
                State.Lo = (ulong)(long)(int)prod;
                State.Hi = (ulong)(long)(int)(prod >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)prod);
                break;
            }
            case 0x19: // MULTU (R5900 also writes lo to rd if rd != 0!)
            {
                ulong prod = (ulong)State.ReadGprU32(rs) * State.ReadGprU32(rt);
                State.Lo = (ulong)(long)(int)(uint)prod;
                State.Hi = (ulong)(long)(int)(uint)(prod >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)(uint)prod);
                break;
            }
            case 0x1A: // DIV
            {
                int n = State.ReadGprS32(rs);
                int d = State.ReadGprS32(rt);
                if (d == 0)
                {
                    State.Lo = (ulong)(long)(n < 0 ? 1 : -1);
                    State.Hi = (ulong)(long)n;
                }
                else if (n == int.MinValue && d == -1)
                {
                    State.Lo = unchecked((ulong)(long)int.MinValue);
                    State.Hi = 0;
                }
                else
                {
                    State.Lo = (ulong)(long)(n / d);
                    State.Hi = (ulong)(long)(n % d);
                }
                break;
            }
            case 0x1B: // DIVU
            {
                uint n = State.ReadGprU32(rs);
                uint d = State.ReadGprU32(rt);
                if (d == 0)
                {
                    State.Lo = unchecked((ulong)-1L);
                    State.Hi = (ulong)(long)(int)n;
                }
                else
                {
                    State.Lo = (ulong)(long)(int)(n / d);
                    State.Hi = (ulong)(long)(int)(n % d);
                }
                break;
            }

            case 0x20: // ADD
            {
                int a = State.ReadGprS32(rs);
                int b = State.ReadGprS32(rt);
                int res = a + b;
                if (((a ^ res) & (b ^ res)) < 0)
                    RaiseException(EeExceptionCode.Overflow, pc, State.InDelaySlot != 0);
                else
                    State.WriteGprS32(rd, res);
                break;
            }
            case 0x21: State.WriteGprS32(rd, State.ReadGprS32(rs) + State.ReadGprS32(rt)); break;                  // ADDU
            case 0x22: // SUB
            {
                int a = State.ReadGprS32(rs);
                int b = State.ReadGprS32(rt);
                int res = a - b;
                if (((a ^ b) & (a ^ res)) < 0)
                    RaiseException(EeExceptionCode.Overflow, pc, State.InDelaySlot != 0);
                else
                    State.WriteGprS32(rd, res);
                break;
            }
            case 0x23: State.WriteGprS32(rd, State.ReadGprS32(rs) - State.ReadGprS32(rt)); break;                  // SUBU
            case 0x24: State.WriteGprU64(rd, State.ReadGprU64(rs) & State.ReadGprU64(rt)); break;                  // AND
            case 0x25: State.WriteGprU64(rd, State.ReadGprU64(rs) | State.ReadGprU64(rt)); break;                  // OR
            case 0x26: State.WriteGprU64(rd, State.ReadGprU64(rs) ^ State.ReadGprU64(rt)); break;                  // XOR
            case 0x27: State.WriteGprU64(rd, ~(State.ReadGprU64(rs) | State.ReadGprU64(rt))); break;               // NOR
            case 0x28: State.WriteGprU64(rd, State.Sa); break;                                                     // MFSA
            case 0x29: State.Sa = State.ReadGprU32(rs); break;                                                    // MTSA
            case 0x2A: State.WriteGprU64(rd, State.ReadGprS64(rs) < State.ReadGprS64(rt) ? 1ul : 0ul); break;      // SLT
            case 0x2B: State.WriteGprU64(rd, State.ReadGprU64(rs) < State.ReadGprU64(rt) ? 1ul : 0ul); break;      // SLTU

            case 0x2C: // DADD
            {
                long a = State.ReadGprS64(rs);
                long b = State.ReadGprS64(rt);
                long res = a + b;
                if (((a ^ res) & (b ^ res)) < 0)
                    RaiseException(EeExceptionCode.Overflow, pc, State.InDelaySlot != 0);
                else
                    State.WriteGprS64(rd, res);
                break;
            }
            case 0x2D: State.WriteGprS64(rd, State.ReadGprS64(rs) + State.ReadGprS64(rt)); break;                  // DADDU
            case 0x2E: // DSUB
            {
                long a = State.ReadGprS64(rs);
                long b = State.ReadGprS64(rt);
                long res = a - b;
                if (((a ^ b) & (a ^ res)) < 0)
                    RaiseException(EeExceptionCode.Overflow, pc, State.InDelaySlot != 0);
                else
                    State.WriteGprS64(rd, res);
                break;
            }
            case 0x2F: State.WriteGprS64(rd, State.ReadGprS64(rs) - State.ReadGprS64(rt)); break;                  // DSUBU

            // Traps
            case 0x30: if (State.ReadGprS64(rs) >= State.ReadGprS64(rt)) RaiseException(EeExceptionCode.Trap, pc, State.InDelaySlot != 0); break; // TGE
            case 0x31: if (State.ReadGprU64(rs) >= State.ReadGprU64(rt)) RaiseException(EeExceptionCode.Trap, pc, State.InDelaySlot != 0); break; // TGEU
            case 0x32: if (State.ReadGprS64(rs) < State.ReadGprS64(rt)) RaiseException(EeExceptionCode.Trap, pc, State.InDelaySlot != 0); break;  // TLT
            case 0x33: if (State.ReadGprU64(rs) < State.ReadGprU64(rt)) RaiseException(EeExceptionCode.Trap, pc, State.InDelaySlot != 0); break;  // TLTU
            case 0x34: if (State.ReadGprU64(rs) == State.ReadGprU64(rt)) RaiseException(EeExceptionCode.Trap, pc, State.InDelaySlot != 0); break; // TEQ
            case 0x36: if (State.ReadGprU64(rs) != State.ReadGprU64(rt)) RaiseException(EeExceptionCode.Trap, pc, State.InDelaySlot != 0); break; // TNE

            case 0x38: State.WriteGprU64(rd, State.ReadGprU64(rt) << shamt); break;                                // DSLL
            case 0x3A: State.WriteGprU64(rd, State.ReadGprU64(rt) >> shamt); break;                                // DSRL
            case 0x3B: State.WriteGprS64(rd, State.ReadGprS64(rt) >> shamt); break;                                // DSRA
            case 0x3C: State.WriteGprU64(rd, State.ReadGprU64(rt) << (shamt + 32)); break;                         // DSLL32
            case 0x3E: State.WriteGprU64(rd, State.ReadGprU64(rt) >> (shamt + 32)); break;                         // DSRL32
            case 0x3F: State.WriteGprS64(rd, State.ReadGprS64(rt) >> (shamt + 32)); break;                         // DSRA32

            default:
                UnimplementedHook?.Invoke(pc, instr, $"SPECIAL 0x{funct:X2}");
                break;
        }
    }

    private void ExecuteRegImm(uint pc, int rs, int rt, short simm)
    {
        uint target = (uint)(pc + 4 + (simm << 2));
        long val = State.ReadGprS64(rs);

        switch (rt)
        {
            case 0x00: if (val < 0) ScheduleBranch(target); break;                                          // BLTZ
            case 0x01: if (val >= 0) ScheduleBranch(target); break;                                         // BGEZ
            case 0x02: if (val < 0) ScheduleBranch(target); else NullifyDelaySlot(); break;                 // BLTZL
            case 0x03: if (val >= 0) ScheduleBranch(target); else NullifyDelaySlot(); break;                // BGEZL
            case 0x10: State.WriteGprS32(31, (int)(pc + 8)); if (val < 0) ScheduleBranch(target); break;    // BLTZAL
            case 0x11: State.WriteGprS32(31, (int)(pc + 8)); if (val >= 0) ScheduleBranch(target); break;   // BGEZAL
            case 0x12: State.WriteGprS32(31, (int)(pc + 8)); if (val < 0) ScheduleBranch(target); else NullifyDelaySlot(); break;  // BLTZALL
            case 0x13: State.WriteGprS32(31, (int)(pc + 8)); if (val >= 0) ScheduleBranch(target); else NullifyDelaySlot(); break; // BGEZALL
            case 0x18: State.Sa = (uint)((State.ReadGprU32(rs) ^ (uint)simm) & 0xF); break;                 // MTSAB
            case 0x19: State.Sa = (uint)((State.ReadGprU32(rs) ^ (uint)simm) & 0x7) * 2; break;             // MTSAH
            default:
                UnimplementedHook?.Invoke(pc, (uint)rt, $"REGIMM 0x{rt:X2}");
                break;
        }
    }

    private void ExecuteCop0(uint pc, uint instr, int rs, int rt)
    {
        int rd = (int)((instr >> 11) & 0x1F);
        uint funct = instr & 0x3F;
        switch (rs)
        {
            case 0x00: // MFC0
                State.WriteGprS32(rt, (int)State.Cop0[rd]);
                break;
            case 0x04: // MTC0
                State.Cop0[rd] = State.ReadGprU32(rt);
                break;
            case 0x10: // CO
                switch (funct)
                {
                    case 0x01: // TLBR
                    {
                        uint idx = State.Cop0[Cop0Reg.Index] % 48;
                        ref var e = ref _tlb[idx];
                        State.Cop0[Cop0Reg.PageMask] = e.PageMask;
                        State.Cop0[Cop0Reg.EntryHi] = e.EntryHi;
                        State.Cop0[Cop0Reg.EntryLo0] = e.EntryLo0;
                        State.Cop0[Cop0Reg.EntryLo1] = e.EntryLo1;
                        break;
                    }
                    case 0x02: // TLBWI
                    {
                        uint idx = State.Cop0[Cop0Reg.Index] % 48;
                        WriteTlbEntry(idx);
                        break;
                    }
                    case 0x06: // TLBWR
                    {
                        uint wired = State.Cop0[Cop0Reg.Wired] % 48;
                        uint idx = State.Cop0[Cop0Reg.Random] % 48;
                        if (idx < wired) idx = wired;
                        WriteTlbEntry(idx);
                        break;
                    }
                    case 0x08: // TLBP
                    {
                        uint hi = State.Cop0[Cop0Reg.EntryHi];
                        uint found = 0x8000_0000u;
                        for (uint i = 0; i < 48; i++)
                        {
                            uint mask = ~(_tlb[i].PageMask | 0x1FFFu);
                            if (((_tlb[i].EntryHi ^ hi) & mask) == 0 &&
                                (_tlb[i].Global || ((_tlb[i].EntryHi & 0xFFu) == (hi & 0xFFu))))
                            {
                                found = i;
                                break;
                            }
                        }
                        State.Cop0[Cop0Reg.Index] = found;
                        break;
                    }
                    case 0x18: // ERET
                    {
                        uint status = State.Cop0[Cop0Reg.Status];
                        if ((status & 4u) != 0) // ERL
                        {
                            State.Pc = State.Cop0[Cop0Reg.ErrorEpc];
                            State.Cop0[Cop0Reg.Status] = status & ~4u;
                        }
                        else
                        {
                            State.Pc = State.Cop0[Cop0Reg.Epc];
                            State.Cop0[Cop0Reg.Status] = status & ~2u;
                        }
                        State.NextPc = State.Pc + 4;
                        State.BranchPending = 0;
                        OnExceptionReturn?.Invoke(State.Pc);
                        _pcOverridden = true;
                        break;
                    }
                    case 0x38: // EI
                    {
                        uint st = State.Cop0[Cop0Reg.Status];
                        if ((st & 0x0002_0006u) != 0 || ((st >> 3) & 3u) == 0)
                            State.Cop0[Cop0Reg.Status] = st | (1u << 16);
                        break;
                    }
                    case 0x39: // DI
                    {
                        uint st = State.Cop0[Cop0Reg.Status];
                        if ((st & 0x0002_0006u) != 0 || ((st >> 3) & 3u) == 0)
                            State.Cop0[Cop0Reg.Status] = st & ~(1u << 16);
                        break;
                    }
                    default:
                        UnimplementedHook?.Invoke(pc, instr, $"COP0 CO 0x{funct:X2}");
                        break;
                }
                break;
            default:
                UnimplementedHook?.Invoke(pc, instr, $"COP0 rs=0x{rs:X2}");
                break;
        }
    }

    private void WriteTlbEntry(uint idx)
    {
        uint pageMask = State.Cop0[Cop0Reg.PageMask];
        uint entryHi = State.Cop0[Cop0Reg.EntryHi];
        uint entryLo0 = State.Cop0[Cop0Reg.EntryLo0];
        uint entryLo1 = State.Cop0[Cop0Reg.EntryLo1];

        _tlb[idx] = new TlbEntry
        {
            PageMask = pageMask,
            EntryHi = entryHi,
            EntryLo0 = entryLo0,
            EntryLo1 = entryLo1,
            Global = (entryLo0 & entryLo1 & 1u) != 0,
            Scratchpad = (entryLo0 & 0x8000_0000u) != 0
        };

        Bus.Memory.ApplyTlbEntry(pageMask, entryHi, entryLo0, entryLo1);
    }

    // The JIT passes a constant instruction so the host can fold the
    // register indices and operation while sharing the interpreter's FP rules.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ExecuteSingle(ref EeState state, uint instr)
    {
        int ft = (int)(instr >> 16) & 31;
        int fs = (int)(instr >> 11) & 31;
        int fd = (int)(instr >> 6) & 31;
        uint funct = instr & 63;
        float s = state.Fpr[fs];
        float t = state.Fpr[ft];
        switch (funct)
        {
            case 0x00: state.Fpr[fd] = s + t; break;                                     // ADD.S
            case 0x01: state.Fpr[fd] = s - t; break;                                     // SUB.S
            case 0x02: state.Fpr[fd] = s * t; break;                                     // MUL.S
            case 0x03: state.Fpr[fd] = s / t; break;                                     // DIV.S
            case 0x04: state.Fpr[fd] = MathF.Sqrt(MathF.Abs(t)); break;                  // SQRT.S
            case 0x05: state.Fpr[fd] = MathF.Abs(s); break;                              // ABS.S
            case 0x06: state.Fpr[fd] = s; break;                                         // MOV.S
            case 0x07: state.Fpr[fd] = -s; break;                                        // NEG.S
            case 0x16: state.Fpr[fd] = s / MathF.Sqrt(MathF.Abs(t)); break;              // RSQRT.S
            case 0x18: state.FpuAcc = s + t; break;                                      // ADDA.S
            case 0x19: state.FpuAcc = s - t; break;                                      // SUBA.S
            case 0x1A: state.FpuAcc = s * t; break;                                      // MULA.S
            case 0x1C: state.Fpr[fd] = state.FpuAcc + s * t; break;                      // MADD.S
            case 0x1D: state.Fpr[fd] = state.FpuAcc - s * t; break;                      // MSUB.S
            case 0x1E: state.FpuAcc += s * t; break;                                     // MADDA.S
            case 0x1F: state.FpuAcc -= s * t; break;                                     // MSUBA.S
            case 0x24: // CVT.W.S
                state.WriteFprU32(fd, (uint)(int)s);
                break;
            case 0x28: state.Fpr[fd] = s >= t ? s : t; break;                            // MAX.S
            case 0x29: state.Fpr[fd] = s <= t ? s : t; break;                            // MIN.S
            case 0x30: state.SetFpuCondition(false); break;                              // C.F.S
            case 0x32: state.SetFpuCondition(s == t); break;                             // C.EQ.S
            case 0x34: state.SetFpuCondition(s < t); break;                              // C.LT.S
            case 0x36: state.SetFpuCondition(s <= t); break;                             // C.LE.S
            default: return false;
        }
        return true;
    }

    private void ExecuteCop1(uint pc, uint instr, int rs, int ft)
    {
        int fs = (int)((instr >> 11) & 0x1F);
        int fd = (int)((instr >> 6) & 0x1F);
        uint funct = instr & 0x3F;
        short simm = (short)instr;
        switch (rs)
        {
            case 0x00: // MFC1
                State.WriteGprS32(ft, (int)State.ReadFprU32(fs));
                break;
            case 0x02: // CFC1
                State.WriteGprS32(ft, (int)(fs == 0 ? State.Fcr0 : fs == 31 ? State.Fcr31 : 0u));
                break;
            case 0x04: // MTC1
                State.WriteFprU32(fs, State.ReadGprU32(ft));
                break;
            case 0x06: // CTC1
                if (fs == 31) State.Fcr31 = State.ReadGprU32(ft);
                break;
            case 0x08: // BC1
            {
                bool cond = State.GetFpuCondition();
                uint target = (uint)(pc + 4 + (simm << 2));
                switch (ft)
                {
                    case 0x00: if (!cond) ScheduleBranch(target); break;                         // BC1F
                    case 0x01: if (cond) ScheduleBranch(target); break;                          // BC1T
                    case 0x02: if (!cond) ScheduleBranch(target); else NullifyDelaySlot(); break;// BC1FL
                    case 0x03: if (cond) ScheduleBranch(target); else NullifyDelaySlot(); break; // BC1TL
                }
                break;
            }
            case 0x10: // FMT.S
                if (!ExecuteSingle(ref State, instr))
                    UnimplementedHook?.Invoke(pc, instr, $"COP1.S 0x{funct:X2}");
                break;
            case 0x14: // FMT.W
                if (funct == 0x20) // CVT.S.W
                    State.Fpr[fd] = (int)State.ReadFprU32(fs);
                else
                    UnimplementedHook?.Invoke(pc, instr, $"COP1.W 0x{funct:X2}");
                break;
            default:
                UnimplementedHook?.Invoke(pc, instr, $"COP1 rs=0x{rs:X2}");
                break;
        }
    }

    private void ExecuteMmi(uint pc, uint instr, int rs, int rt)
    {
        int rd = (int)((instr >> 11) & 0x1F);
        int shamt = (int)((instr >> 6) & 0x1F);
        uint funct = instr & 0x3F;
        switch (funct)
        {
            case 0x00: // MADD
            {
                long acc = ((long)(int)State.Hi << 32) | (uint)State.Lo;
                long res = acc + (long)State.ReadGprS32(rs) * State.ReadGprS32(rt);
                State.Lo = (ulong)(long)(int)res;
                State.Hi = (ulong)(long)(int)(res >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)res);
                break;
            }
            case 0x01: // MADDU
            {
                ulong acc = ((ulong)(uint)State.Hi << 32) | (uint)State.Lo;
                ulong res = acc + (ulong)State.ReadGprU32(rs) * State.ReadGprU32(rt);
                State.Lo = (ulong)(long)(int)(uint)res;
                State.Hi = (ulong)(long)(int)(uint)(res >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)(uint)res);
                break;
            }
            case 0x04: // PLZCW (count leading sign bits - 1, per 32-bit lane in lower 64 bits)
            {
                ulong src = State.ReadGprU64(rs);
                uint lo = CountLeadingSignBits((uint)src);
                uint hi = CountLeadingSignBits((uint)(src >> 32));
                State.WriteGprU64(rd, lo | ((ulong)hi << 32));
                break;
            }
            case 0x08: ExecuteMmi0(pc, instr, rs, rt, rd, shamt); break;
            case 0x09: ExecuteMmi2(pc, instr, rs, rt, rd, shamt); break;

            case 0x10: State.WriteGprU64(rd, State.Hi1); break;  // MFHI1
            case 0x11: State.Hi1 = State.ReadGprU64(rs); break;  // MTHI1
            case 0x12: State.WriteGprU64(rd, State.Lo1); break;  // MFLO1
            case 0x13: State.Lo1 = State.ReadGprU64(rs); break;  // MTLO1

            case 0x18: // MULT1
            {
                long prod = (long)State.ReadGprS32(rs) * State.ReadGprS32(rt);
                State.Lo1 = (ulong)(long)(int)prod;
                State.Hi1 = (ulong)(long)(int)(prod >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)prod);
                break;
            }
            case 0x19: // MULTU1
            {
                ulong prod = (ulong)State.ReadGprU32(rs) * State.ReadGprU32(rt);
                State.Lo1 = (ulong)(long)(int)(uint)prod;
                State.Hi1 = (ulong)(long)(int)(uint)(prod >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)(uint)prod);
                break;
            }
            case 0x1A: // DIV1
            {
                int n = State.ReadGprS32(rs);
                int d = State.ReadGprS32(rt);
                if (d == 0)
                {
                    State.Lo1 = (ulong)(long)(n < 0 ? 1 : -1);
                    State.Hi1 = (ulong)(long)n;
                }
                else if (n == int.MinValue && d == -1)
                {
                    State.Lo1 = unchecked((ulong)(long)int.MinValue);
                    State.Hi1 = 0;
                }
                else
                {
                    State.Lo1 = (ulong)(long)(n / d);
                    State.Hi1 = (ulong)(long)(n % d);
                }
                break;
            }
            case 0x1B: // DIVU1
            {
                uint n = State.ReadGprU32(rs);
                uint d = State.ReadGprU32(rt);
                if (d == 0)
                {
                    State.Lo1 = unchecked((ulong)-1L);
                    State.Hi1 = (ulong)(long)(int)n;
                }
                else
                {
                    State.Lo1 = (ulong)(long)(int)(n / d);
                    State.Hi1 = (ulong)(long)(int)(n % d);
                }
                break;
            }
            case 0x20: // MADD1
            {
                long acc = ((long)(int)State.Hi1 << 32) | (uint)State.Lo1;
                long res = acc + (long)State.ReadGprS32(rs) * State.ReadGprS32(rt);
                State.Lo1 = (ulong)(long)(int)res;
                State.Hi1 = (ulong)(long)(int)(res >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)res);
                break;
            }
            case 0x21: // MADDU1
            {
                ulong acc = ((ulong)(uint)State.Hi1 << 32) | (uint)State.Lo1;
                ulong res = acc + (ulong)State.ReadGprU32(rs) * State.ReadGprU32(rt);
                State.Lo1 = (ulong)(long)(int)(uint)res;
                State.Hi1 = (ulong)(long)(int)(uint)(res >> 32);
                if (rd != 0) State.WriteGprS32(rd, (int)(uint)res);
                break;
            }

            case 0x28: ExecuteMmi1(pc, instr, rs, rt, rd, shamt); break;
            case 0x29: ExecuteMmi3(pc, instr, rs, rt, rd, shamt); break;

            case 0x34: // PSLLH
            {
                int s = shamt & 0xF;
                var v = State.ReadGpr128(rt).AsUInt16();
                State.WriteGpr128(rd, Vector128.ShiftLeft(v, s).AsUInt32());
                break;
            }
            case 0x36: // PSRLH
            {
                int s = shamt & 0xF;
                var v = State.ReadGpr128(rt).AsUInt16();
                State.WriteGpr128(rd, Vector128.ShiftRightLogical(v, s).AsUInt32());
                break;
            }
            case 0x37: // PSRAH
            {
                int s = shamt & 0xF;
                var v = State.ReadGpr128(rt).AsInt16();
                State.WriteGpr128(rd, Vector128.ShiftRightArithmetic(v, s).AsUInt32());
                break;
            }
            case 0x3C: // PSLLW
                State.WriteGpr128(rd, Vector128.ShiftLeft(State.ReadGpr128(rt), shamt));
                break;
            case 0x3E: // PSRLW
                State.WriteGpr128(rd, Vector128.ShiftRightLogical(State.ReadGpr128(rt), shamt));
                break;
            case 0x3F: // PSRAW
                State.WriteGpr128(rd, Vector128.ShiftRightArithmetic(State.ReadGpr128(rt).AsInt32(), shamt).AsUInt32());
                break;

            default:
                UnimplementedHook?.Invoke(pc, instr, $"MMI 0x{funct:X2}");
                break;
        }
    }

    private void ExecuteMmi0(uint pc, uint instr, int rs, int rt, int rd, int sub)
    {
        var a = State.ReadGpr128(rs);
        var b = State.ReadGpr128(rt);
        switch (sub)
        {
            case 0x00: State.WriteGpr128(rd, Vector128.Add(a, b)); break;                                                  // PADDW
            case 0x01: State.WriteGpr128(rd, Vector128.Subtract(a, b)); break;                                             // PSUBW
            case 0x02: State.WriteGpr128(rd, Vector128.GreaterThan(a.AsInt32(), b.AsInt32()).AsUInt32()); break;           // PCGTW
            case 0x03: State.WriteGpr128(rd, Vector128.Max(a.AsInt32(), b.AsInt32()).AsUInt32()); break;                   // PMAXW
            case 0x04: State.WriteGpr128(rd, Vector128.Add(a.AsUInt16(), b.AsUInt16()).AsUInt32()); break;                 // PADDH
            case 0x05: State.WriteGpr128(rd, Vector128.Subtract(a.AsUInt16(), b.AsUInt16()).AsUInt32()); break;            // PSUBH
            case 0x06: State.WriteGpr128(rd, Vector128.GreaterThan(a.AsInt16(), b.AsInt16()).AsUInt32()); break;           // PCGTH
            case 0x07: State.WriteGpr128(rd, Vector128.Max(a.AsInt16(), b.AsInt16()).AsUInt32()); break;                   // PMAXH
            case 0x08: State.WriteGpr128(rd, Vector128.Add(a.AsByte(), b.AsByte()).AsUInt32()); break;                     // PADDB
            case 0x09: State.WriteGpr128(rd, Vector128.Subtract(a.AsByte(), b.AsByte()).AsUInt32()); break;                // PSUBB
            case 0x0A: State.WriteGpr128(rd, Vector128.GreaterThan(a.AsSByte(), b.AsSByte()).AsUInt32()); break;           // PCGTB
            case 0x12: // PEXTLW
                State.WriteGpr128(rd, Vector128.Create(b.GetElement(0), a.GetElement(0), b.GetElement(1), a.GetElement(1)));
                break;
            case 0x13: // PPACW
                State.WriteGpr128(rd, Vector128.Create(b.GetElement(0), b.GetElement(2), a.GetElement(0), a.GetElement(2)));
                break;
            case 0x1B: // PPACB (pack low byte of each halfword in rt -> 0..7, rs -> 8..15)
            {
                var ah = a.AsUInt16(); var bh = b.AsUInt16();
                byte* tmp = stackalloc byte[16];
                for (int i = 0; i < 8; i++)
                {
                    tmp[i] = (byte)(bh.GetElement(i) & 0xFFu);
                    tmp[8 + i] = (byte)(ah.GetElement(i) & 0xFFu);
                }
                State.WriteGpr128(rd, Vector128.Load((uint*)tmp));
                break;
            }
            default:
                UnimplementedHook?.Invoke(pc, instr, $"MMI0 0x{sub:X2}");
                break;
        }
    }

    private void ExecuteMmi1(uint pc, uint instr, int rs, int rt, int rd, int sub)
    {
        var a = State.ReadGpr128(rs);
        var b = State.ReadGpr128(rt);
        switch (sub)
        {
            case 0x02: State.WriteGpr128(rd, Vector128.Equals(a, b)); break;                                               // PCEQW
            case 0x03: State.WriteGpr128(rd, Vector128.Min(a.AsInt32(), b.AsInt32()).AsUInt32()); break;                   // PMINW
            case 0x06: State.WriteGpr128(rd, Vector128.Equals(a.AsUInt16(), b.AsUInt16()).AsUInt32()); break;              // PCEQH
            case 0x07: State.WriteGpr128(rd, Vector128.Min(a.AsInt16(), b.AsInt16()).AsUInt32()); break;                   // PMINH
            case 0x0A: State.WriteGpr128(rd, Vector128.Equals(a.AsByte(), b.AsByte()).AsUInt32()); break;                  // PCEQB
            case 0x10: // PADDUW (unsigned saturating 32-bit add)
                State.WriteGpr128(rd, Vector128.Create(
                    SatAddU32(a.GetElement(0), b.GetElement(0)),
                    SatAddU32(a.GetElement(1), b.GetElement(1)),
                    SatAddU32(a.GetElement(2), b.GetElement(2)),
                    SatAddU32(a.GetElement(3), b.GetElement(3))));
                break;
            case 0x11: // PSUBUW (unsigned saturating 32-bit sub)
                State.WriteGpr128(rd, Vector128.Create(
                    a.GetElement(0) > b.GetElement(0) ? a.GetElement(0) - b.GetElement(0) : 0u,
                    a.GetElement(1) > b.GetElement(1) ? a.GetElement(1) - b.GetElement(1) : 0u,
                    a.GetElement(2) > b.GetElement(2) ? a.GetElement(2) - b.GetElement(2) : 0u,
                    a.GetElement(3) > b.GetElement(3) ? a.GetElement(3) - b.GetElement(3) : 0u));
                break;
            case 0x12: // PEXTUW
                State.WriteGpr128(rd, Vector128.Create(b.GetElement(2), a.GetElement(2), b.GetElement(3), a.GetElement(3)));
                break;
            case 0x14: // PADDUH (unsigned saturating 16-bit add)
            {
                var ah = a.AsUInt16(); var bh = b.AsUInt16();
                State.WriteGpr128(rd, Vector128.Create(
                    SatAddU16(ah.GetElement(0), bh.GetElement(0)), SatAddU16(ah.GetElement(1), bh.GetElement(1)),
                    SatAddU16(ah.GetElement(2), bh.GetElement(2)), SatAddU16(ah.GetElement(3), bh.GetElement(3)),
                    SatAddU16(ah.GetElement(4), bh.GetElement(4)), SatAddU16(ah.GetElement(5), bh.GetElement(5)),
                    SatAddU16(ah.GetElement(6), bh.GetElement(6)), SatAddU16(ah.GetElement(7), bh.GetElement(7))).AsUInt32());
                break;
            }
            case 0x15: // PSUBUH (unsigned saturating 16-bit sub)
            {
                var ah = a.AsUInt16(); var bh = b.AsUInt16();
                State.WriteGpr128(rd, Vector128.Create(
                    SatSubU16(ah.GetElement(0), bh.GetElement(0)), SatSubU16(ah.GetElement(1), bh.GetElement(1)),
                    SatSubU16(ah.GetElement(2), bh.GetElement(2)), SatSubU16(ah.GetElement(3), bh.GetElement(3)),
                    SatSubU16(ah.GetElement(4), bh.GetElement(4)), SatSubU16(ah.GetElement(5), bh.GetElement(5)),
                    SatSubU16(ah.GetElement(6), bh.GetElement(6)), SatSubU16(ah.GetElement(7), bh.GetElement(7))).AsUInt32());
                break;
            }
            case 0x16: // PEXTUH (interleave upper 4 halfwords of rt and rs)
            {
                var ah = a.AsUInt16(); var bh = b.AsUInt16();
                State.WriteGpr128(rd, Vector128.Create(
                    bh.GetElement(4), ah.GetElement(4), bh.GetElement(5), ah.GetElement(5),
                    bh.GetElement(6), ah.GetElement(6), bh.GetElement(7), ah.GetElement(7)).AsUInt32());
                break;
            }
            case 0x18: // PADDUB (unsigned saturating 8-bit add)
            {
                var ab = a.AsByte(); var bb = b.AsByte();
                byte* tmp = stackalloc byte[16];
                for (int i = 0; i < 16; i++)
                {
                    int s = ab.GetElement(i) + bb.GetElement(i);
                    tmp[i] = (byte)(s > 255 ? 255 : s);
                }
                State.WriteGpr128(rd, Vector128.Load((uint*)tmp));
                break;
            }
            case 0x19: // PSUBUB (unsigned saturating 8-bit sub)
            {
                var ab = a.AsByte(); var bb = b.AsByte();
                byte* tmp = stackalloc byte[16];
                for (int i = 0; i < 16; i++)
                {
                    int s = ab.GetElement(i) - bb.GetElement(i);
                    tmp[i] = (byte)(s < 0 ? 0 : s);
                }
                State.WriteGpr128(rd, Vector128.Load((uint*)tmp));
                break;
            }
            case 0x1A: // PEXTUB (interleave upper 8 bytes of rt and rs)
            {
                var ab = a.AsByte(); var bb = b.AsByte();
                byte* tmp = stackalloc byte[16];
                for (int i = 0; i < 8; i++)
                {
                    tmp[i * 2] = bb.GetElement(8 + i);
                    tmp[i * 2 + 1] = ab.GetElement(8 + i);
                }
                State.WriteGpr128(rd, Vector128.Load((uint*)tmp));
                break;
            }
            case 0x1B: // QFSRV: extract sixteen bytes from rt followed by rs.
            {
                byte* pair = stackalloc byte[32];
                b.AsByte().Store(pair);
                a.AsByte().Store(pair + 16);
                State.WriteGpr128(rd, Vector128.Load(pair + (State.Sa & 15)).AsUInt32());
                break;
            }
            default:
                UnimplementedHook?.Invoke(pc, instr, $"MMI1 0x{sub:X2}");
                break;
        }
    }

    private void ExecuteMmi2(uint pc, uint instr, int rs, int rt, int rd, int sub)
    {
        var a = State.ReadGpr128(rs);
        var b = State.ReadGpr128(rt);
        switch (sub)
        {
            case 0x08: // PMFHI (128-bit move from HI/HI1)
                State.WriteGpr128(rd, Vector128.Create(State.Hi, State.Hi1).AsUInt32());
                break;
            case 0x09: // PMFLO (128-bit move from LO/LO1)
                State.WriteGpr128(rd, Vector128.Create(State.Lo, State.Lo1).AsUInt32());
                break;
            case 0x0E: // PCPYLD (copy lower 64 bits of rs to upper 64, lower 64 of rt to lower 64)
                State.WriteGpr128(rd, Vector128.Create(b.AsUInt64().GetElement(0), a.AsUInt64().GetElement(0)).AsUInt32());
                break;
            case 0x12: State.WriteGpr128(rd, Vector128.BitwiseAnd(a, b)); break;                                           // PAND
            case 0x13: State.WriteGpr128(rd, Vector128.Xor(a, b)); break;                                                  // PXOR
            case 0x1E: // PEXEW (exchange even words: w0, w2, w1, w3 -> w2, w1, w0, w3)
                State.WriteGpr128(rd, Vector128.Create(b.GetElement(2), b.GetElement(1), b.GetElement(0), b.GetElement(3)));
                break;
            case 0x1F: // PROT3W (rotate lower 3 words)
                State.WriteGpr128(rd, Vector128.Create(b.GetElement(1), b.GetElement(2), b.GetElement(0), b.GetElement(3)));
                break;
            default:
                UnimplementedHook?.Invoke(pc, instr, $"MMI2 0x{sub:X2}");
                break;
        }
    }

    private void ExecuteMmi3(uint pc, uint instr, int rs, int rt, int rd, int sub)
    {
        var a = State.ReadGpr128(rs);
        var b = State.ReadGpr128(rt);
        switch (sub)
        {
            case 0x08: // PMTHI (128-bit move to HI/HI1)
                State.Hi = a.AsUInt64().GetElement(0);
                State.Hi1 = a.AsUInt64().GetElement(1);
                break;
            case 0x09: // PMTLO (128-bit move to LO/LO1)
                State.Lo = a.AsUInt64().GetElement(0);
                State.Lo1 = a.AsUInt64().GetElement(1);
                break;
            case 0x0E: // PCPYUD (copy upper 64 bits of rs to lower 64, upper 64 of rt to upper 64)
                State.WriteGpr128(rd, Vector128.Create(a.AsUInt64().GetElement(1), b.AsUInt64().GetElement(1)).AsUInt32());
                break;
            case 0x12: State.WriteGpr128(rd, Vector128.BitwiseOr(a, b)); break;                                            // POR
            case 0x13: State.WriteGpr128(rd, Vector128.OnesComplement(Vector128.BitwiseOr(a, b))); break;                  // PNOR
            case 0x1B: // PCPYH (broadcast halfwords 0 and 4 across lower/upper 64 bits)
            {
                var h = b.AsUInt16();
                ushort lo = h.GetElement(0);
                ushort hi = h.GetElement(4);
                State.WriteGpr128(rd, Vector128.Create(lo, lo, lo, lo, hi, hi, hi, hi).AsUInt32());
                break;
            }
            case 0x1E: // PEXCW (exchange center words: w0, w2, w1, w3)
                State.WriteGpr128(rd, Vector128.Create(b.GetElement(0), b.GetElement(2), b.GetElement(1), b.GetElement(3)));
                break;
            default:
                UnimplementedHook?.Invoke(pc, instr, $"MMI3 0x{sub:X2}");
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SatAddU32(uint x, uint y)
    {
        ulong sum = (ulong)x + y;
        return sum > uint.MaxValue ? uint.MaxValue : (uint)sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort SatAddU16(ushort x, ushort y) => (ushort)Math.Min(x + y, ushort.MaxValue);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort SatSubU16(ushort x, ushort y) => x > y ? (ushort)(x - y) : (ushort)0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CountLeadingSignBits(uint value)
    {
        if ((value & 0x8000_0000u) != 0)
            value = ~value;
        return (uint)BitOperations.LeadingZeroCount(value) - 1u;
    }
}
