using System.Runtime.CompilerServices;

namespace EutherEmotion.Core.Iop;

/// <summary>
/// PlayStation 2 I/O Processor (MIPS R3000A @ ~36.864 MHz, PRId = 0x0000_001F).
/// Shares the 4 MB BIOS ROM with the EE and boots in parallel from 0xBFC0_0000.
/// </summary>
public sealed class IopCpu
{
    public readonly uint[] Gpr = new uint[32];
    public readonly uint[] Cop0 = new uint[32];
    public uint Hi;
    public uint Lo;
    public uint Pc;
    public uint BranchTarget;
    public bool BranchPending;
    public bool InDelaySlot;
    public ulong InstructionsExecuted;
    private bool _pcOverridden;

    public IopBus Bus { get; }

    public IopCpu(IopBus bus)
    {
        Bus = bus;
        Reset();
    }

    public void Reset()
    {
        Array.Clear(Gpr);
        Array.Clear(Cop0);
        Hi = 0;
        Lo = 0;
        Pc = 0xBFC0_0000u;
        BranchTarget = 0;
        BranchPending = false;
        InDelaySlot = false;
        InstructionsExecuted = 0;

        Cop0[12] = 0x0040_0000u; // Status: BEV=1
        Cop0[15] = 0x0000_001Fu; // PRId: PS2 IOP (distinct from PS1 0x0000_0002 & EE 0x0000_2E20)
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void RunBlock(int instructions)
    {
        // A self jump with a NOP delay slot alternates between two PCs.
        // Recheck both words in RAM and sample IP2 before skipping the slice.
        uint start = BranchPending ? BranchTarget : Pc;
        if (instructions >= 8 && (start & 3) == 0 && (!BranchPending || Pc == start + 4) &&
            (start & 0x1FFFFFFFu) <= Memory.EeMemory.IopRamSize - 8 &&
            !Bus.IsInterruptPending && (Cop0[12] & Cop0[13] & 0xFF00u) == 0 &&
            Bus.Read32(start) == (0x08000000u | ((start >> 2) & 0x03FFFFFFu)) &&
            Bus.Read32(start + 4) == 0)
        {
            Cop0[13] &= ~(1u << 10);
            BranchTarget = start;
            BranchPending ^= (instructions & 1) != 0;
            Pc = BranchPending ? start + 4 : start;
            InDelaySlot = false;
            Gpr[0] = 0;
            InstructionsExecuted += (uint)instructions;
            return;
        }
        for (int i = 0; i < instructions; i++)
            Step();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Step()
    {
        // Check external interrupt (IP2)
        if (Bus.IsInterruptPending)
            Cop0[13] |= 1u << 10;
        else
            Cop0[13] &= ~(1u << 10);

        uint status = Cop0[12];
        if (!BranchPending && (status & 1u) != 0 && (status & Cop0[13] & 0xFF00u) != 0)
        {
            RaiseException(0, Pc, false);
        }

        uint pc = Pc;
        uint instr = Bus.Read32(pc);

        bool wasBranch = BranchPending;
        uint target = BranchTarget;
        InDelaySlot = wasBranch;
        BranchPending = false;
        Pc = pc + 4;
        _pcOverridden = false;

        if (instr != 0) Execute(pc, instr);
        Gpr[0] = 0;

        if (wasBranch && !_pcOverridden)
            Pc = target;

        InDelaySlot = false;
        InstructionsExecuted++;
    }

    private void RaiseException(uint code, uint faultingPc, bool inDelaySlot)
    {
        uint status = Cop0[12];
        Cop0[12] = (status & ~0x3Fu) | ((status & 0x0Fu) << 2);
        Cop0[14] = inDelaySlot ? faultingPc - 4 : faultingPc;
        Cop0[13] = (Cop0[13] & ~0x8000_007Cu) | (inDelaySlot ? 0x8000_0000u : 0u) | ((code & 0x1Fu) << 2);
        BranchPending = false;
        Pc = (status & (1u << 22)) != 0 ? 0xBFC0_0180u : 0x8000_0080u;
        _pcOverridden = true;
    }

    // Status.IsC suppresses stores while the cache is isolated.
    private bool CacheIsolated => (Cop0[12] & (1u << 16)) != 0;

    // Keep common instruction paths small enough to inline in RunBlock.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Execute(uint pc, uint instr)
    {
        int rs = (int)(instr >> 21) & 31;
        int rt = (int)(instr >> 16) & 31;
        short simm = (short)instr;
        uint uimm = instr & 0xFFFF;
        switch (instr >> 26)
        {
            case 0:
                int rd = (int)(instr >> 11) & 31;
                uint funct = instr & 63;
                if (funct is 0x20 or 0x21) // ADD, ADDU
                    Gpr[rd] = Gpr[rs] + Gpr[rt];
                else if (funct == 8) // JR
                {
                    BranchPending = true;
                    BranchTarget = Gpr[rs];
                }
                else ExecuteSpecial(pc, rs, rt, rd, (int)(instr >> 6) & 31, funct);
                break;
            case 0x02: BranchPending = true; BranchTarget = ((pc + 4) & 0xF000_0000u) | ((instr & 0x03FF_FFFFu) << 2); break;
            case 0x03: Gpr[31] = pc + 8; BranchPending = true; BranchTarget = ((pc + 4) & 0xF000_0000u) | ((instr & 0x03FF_FFFFu) << 2); break;
            case 0x04: if (Gpr[rs] == Gpr[rt]) { BranchPending = true; BranchTarget = (uint)(pc + 4 + (simm << 2)); } break;
            case 0x05: if (Gpr[rs] != Gpr[rt]) { BranchPending = true; BranchTarget = (uint)(pc + 4 + (simm << 2)); } break;
            case 0x08: // ADDI
            case 0x09: Gpr[rt] = (uint)((int)Gpr[rs] + simm); break; // ADDIU
            case 0x0C: Gpr[rt] = Gpr[rs] & uimm; break;
            case 0x0F: Gpr[rt] = uimm << 16; break;
            case 0x23: Gpr[rt] = Bus.Read32((uint)(Gpr[rs] + simm)); break;
            case 0x2B: if (!CacheIsolated) Bus.Write32((uint)(Gpr[rs] + simm), Gpr[rt]); break;
            default: ExecuteOther(pc, instr, rs, rt); break;
        }
    }

    private void ExecuteOther(uint pc, uint instr, int rs, int rt)
    {
        uint op = instr >> 26;
        int rd = (int)((instr >> 11) & 0x1F);
        uint funct = instr & 0x3F;
        short simm = (short)(instr & 0xFFFF);
        uint uimm = instr & 0xFFFF;

        switch (op)
        {
            case 0x01: // REGIMM
            {
                bool bgez = (rt & 1) != 0;
                bool link = (rt & 0x1E) == 0x10;
                bool cond = bgez ? (int)Gpr[rs] >= 0 : (int)Gpr[rs] < 0;
                if (link) Gpr[31] = pc + 8;
                if (cond) { BranchPending = true; BranchTarget = (uint)(pc + 4 + (simm << 2)); }
                break;
            }
            case 0x06: if ((int)Gpr[rs] <= 0) { BranchPending = true; BranchTarget = (uint)(pc + 4 + (simm << 2)); } break;
            case 0x07: if ((int)Gpr[rs] > 0) { BranchPending = true; BranchTarget = (uint)(pc + 4 + (simm << 2)); } break;
            case 0x0A: Gpr[rt] = (int)Gpr[rs] < simm ? 1u : 0u; break; // SLTI
            case 0x0B: Gpr[rt] = Gpr[rs] < (uint)(int)simm ? 1u : 0u; break; // SLTIU
            case 0x0D: Gpr[rt] = Gpr[rs] | uimm; break;
            case 0x0E: Gpr[rt] = Gpr[rs] ^ uimm; break;
            case 0x10: // COP0
                if (rs == 0x00) Gpr[rt] = Cop0[rd];
                else if (rs == 0x04) Cop0[rd] = Gpr[rt];
                else if (rs == 0x10 && funct == 0x10) // RFE
                    Cop0[12] = (Cop0[12] & ~0xFu) | ((Cop0[12] >> 2) & 0xFu);
                break;
            case 0x20: Gpr[rt] = (uint)(sbyte)Bus.Read8((uint)(Gpr[rs] + simm)); break;
            case 0x21: Gpr[rt] = (uint)(short)Bus.Read16((uint)(Gpr[rs] + simm)); break;
            case 0x22: // LWL
            {
                uint addr = (uint)(Gpr[rs] + simm);
                int shift = (int)((addr & 3u) * 8);
                uint mem = Bus.Read32(addr & ~3u);
                uint mask = (1u << (24 - shift)) - 1u;
                Gpr[rt] = (Gpr[rt] & mask) | (mem << (24 - shift));
                break;
            }
            case 0x24: Gpr[rt] = Bus.Read8((uint)(Gpr[rs] + simm)); break;
            case 0x25: Gpr[rt] = Bus.Read16((uint)(Gpr[rs] + simm)); break;
            case 0x26: // LWR
            {
                uint addr = (uint)(Gpr[rs] + simm);
                int shift = (int)((addr & 3u) * 8);
                uint mem = Bus.Read32(addr & ~3u);
                uint mask = shift == 0 ? 0u : ~((1u << (32 - shift)) - 1u);
                Gpr[rt] = (Gpr[rt] & mask) | (mem >> shift);
                break;
            }
            case 0x28: if (!CacheIsolated) Bus.Write8((uint)(Gpr[rs] + simm), (byte)Gpr[rt]); break;
            case 0x29: if (!CacheIsolated) Bus.Write16((uint)(Gpr[rs] + simm), (ushort)Gpr[rt]); break;
            case 0x2A: // SWL
                if (!CacheIsolated)
                {
                    uint addr = (uint)(Gpr[rs] + simm);
                    int shift = (int)((addr & 3u) * 8);
                    uint mem = Bus.Read32(addr & ~3u);
                    uint mask = shift == 24 ? 0u : ~((1u << (shift + 8)) - 1u);
                    Bus.Write32(addr & ~3u, (mem & mask) | (Gpr[rt] >> (24 - shift)));
                }
                break;
            case 0x2E: // SWR
                if (!CacheIsolated)
                {
                    uint addr = (uint)(Gpr[rs] + simm);
                    int shift = (int)((addr & 3u) * 8);
                    uint mem = Bus.Read32(addr & ~3u);
                    uint mask = shift == 0 ? 0u : (1u << shift) - 1u;
                    Bus.Write32(addr & ~3u, (mem & mask) | (Gpr[rt] << shift));
                }
                break;
        }
    }

    private void ExecuteSpecial(uint pc, int rs, int rt, int rd, int shamt, uint funct)
    {
        switch (funct)
        {
            case 0x00: Gpr[rd] = Gpr[rt] << shamt; break;
            case 0x02: Gpr[rd] = Gpr[rt] >> shamt; break;
            case 0x03: Gpr[rd] = (uint)((int)Gpr[rt] >> shamt); break;
            case 0x04: Gpr[rd] = Gpr[rt] << (int)(Gpr[rs] & 31); break;
            case 0x06: Gpr[rd] = Gpr[rt] >> (int)(Gpr[rs] & 31); break;
            case 0x07: Gpr[rd] = (uint)((int)Gpr[rt] >> (int)(Gpr[rs] & 31)); break;
            case 0x09: { uint t = Gpr[rs]; Gpr[rd] = pc + 8; BranchPending = true; BranchTarget = t; break; }
            case 0x0C: RaiseException(8, pc, InDelaySlot); break; // SYSCALL
            case 0x0D: RaiseException(9, pc, InDelaySlot); break; // BREAK
            case 0x10: Gpr[rd] = Hi; break;
            case 0x11: Hi = Gpr[rs]; break;
            case 0x12: Gpr[rd] = Lo; break;
            case 0x13: Lo = Gpr[rs]; break;
            case 0x18: { long p = (long)(int)Gpr[rs] * (int)Gpr[rt]; Lo = (uint)p; Hi = (uint)(p >> 32); break; }
            case 0x19: { ulong p = (ulong)Gpr[rs] * Gpr[rt]; Lo = (uint)p; Hi = (uint)(p >> 32); break; }
            case 0x1A:
            {
                int n = (int)Gpr[rs], d = (int)Gpr[rt];
                if (d == 0) { Lo = (uint)(n < 0 ? 1 : -1); Hi = (uint)n; }
                else if (n == int.MinValue && d == -1) { Lo = unchecked((uint)int.MinValue); Hi = 0; }
                else { Lo = (uint)(n / d); Hi = (uint)(n % d); }
                break;
            }
            case 0x1B:
            {
                uint n = Gpr[rs], d = Gpr[rt];
                if (d == 0) { Lo = 0xFFFF_FFFFu; Hi = n; }
                else { Lo = n / d; Hi = n % d; }
                break;
            }
            case 0x22:
            case 0x23: Gpr[rd] = Gpr[rs] - Gpr[rt]; break;
            case 0x24: Gpr[rd] = Gpr[rs] & Gpr[rt]; break;
            case 0x25: Gpr[rd] = Gpr[rs] | Gpr[rt]; break;
            case 0x26: Gpr[rd] = Gpr[rs] ^ Gpr[rt]; break;
            case 0x27: Gpr[rd] = ~(Gpr[rs] | Gpr[rt]); break;
            case 0x2A: Gpr[rd] = (int)Gpr[rs] < (int)Gpr[rt] ? 1u : 0u; break;
            case 0x2B: Gpr[rd] = Gpr[rs] < Gpr[rt] ? 1u : 0u; break;
        }
    }
}
