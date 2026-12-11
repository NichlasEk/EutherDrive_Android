using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Compact, blittable EE R5900 CPU state designed to be shared directly
/// between the interpreter and a future JIT/dynarec via raw pointers.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct EeState
{
    // 32 x 128-bit GPRs (4 uints each = 512 bytes)
    public fixed uint Gpr[32 * 4];

    // Multiply/Divide registers (Pipeline 0 & R5900 Pipeline 1)
    public ulong Lo;
    public ulong Hi;
    public ulong Lo1;
    public ulong Hi1;

    // R5900 Shift Amount register (SA)
    public uint Sa;

    // Program counter & branch delay-slot tracking
    public uint Pc;
    public uint NextPc;
    public uint BranchTarget;
    public byte BranchPending;
    public byte InDelaySlot;
    public byte Halted;
    public byte _pad0;

    // COP0 (32 x 32-bit registers)
    public fixed uint Cop0[32];

    // COP1 (FPU): 32 x single-precision float + Accumulator + FCR0 / FCR31
    public fixed float Fpr[32];
    public float FpuAcc;
    public uint Fcr0;
    public uint Fcr31;

    // Performance / debugging counters
    public ulong InstructionsExecuted;

    public void Reset(uint entryPc = 0xBFC0_0000u)
    {
        this = default;
        Pc = entryPc;
        NextPc = entryPc + 4;

        // R5900 reset defaults
        Cop0[Cop0Reg.Status] = 0x0040_0004u; // BEV=1, ERL=1
        Cop0[Cop0Reg.PrId] = 0x0000_2E20u;   // EE R5900 rev 2.0
        Cop0[Cop0Reg.Config] = 0x0000_0440u;
        Cop0[Cop0Reg.Random] = 47;
        Fcr0 = 0x0000_2E00u;                 // EE FPU rev 0.0
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadGprU32(int reg) => Gpr[reg * 4];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadGprS32(int reg) => (int)Gpr[reg * 4];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ReadGprU64(int reg)
    {
        fixed (uint* p = Gpr)
            return *(ulong*)(p + reg * 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadGprS64(int reg) => (long)ReadGprU64(reg);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<uint> ReadGpr128(int reg)
    {
        fixed (uint* p = Gpr)
            return Vector128.Load(p + reg * 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteGprS32(int reg, int value)
    {
        if (reg == 0) return;
        // 32-bit operations sign-extend into the lower 64 bits on MIPS64/R5900; upper 64 bits are preserved.
        fixed (uint* p = Gpr)
            *(long*)(p + reg * 4) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteGprU64(int reg, ulong value)
    {
        if (reg == 0) return;
        fixed (uint* p = Gpr)
            *(ulong*)(p + reg * 4) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteGprS64(int reg, long value)
    {
        if (reg == 0) return;
        fixed (uint* p = Gpr)
            *(long*)(p + reg * 4) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteGpr128(int reg, Vector128<uint> value)
    {
        if (reg == 0) return;
        fixed (uint* p = Gpr)
            value.Store(p + reg * 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadFprU32(int reg)
    {
        fixed (float* p = Fpr)
            return *(uint*)(p + reg);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteFprU32(int reg, uint value)
    {
        fixed (float* p = Fpr)
            *(uint*)(p + reg) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool GetFpuCondition() => (Fcr31 & (1u << 23)) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetFpuCondition(bool value)
    {
        if (value)
            Fcr31 |= 1u << 23;
        else
            Fcr31 &= ~(1u << 23);
    }
}
