using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using EutherEmotion.Core.Video;

namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Vector Unit 1 (VU1) VLIW micro-mode interpreter and adaptive compiler.
/// Executes 64-bit instruction pairs (Upper float SIMD + Lower integer/memory/branch/XGKICK)
/// from 16 KB VU1 Code Memory and feeds XGKICK GIF packets to GIF PATH1.
/// </summary>
public sealed unsafe partial class Vu1Unit
{
    private readonly byte* _codeMem; // 16 KB (2048 x 64-bit instructions)
    private readonly byte* _dataMem; // 16 KB (1024 x 128-bit qwords)
    private readonly GifController _gif;

    public readonly Vector128<float>[] Vf = new Vector128<float>[32];
    public readonly ushort[] Vi = new ushort[16];
    public Vector128<float> Acc;
    private ulong _macPipeline;
    private ushort _mac;
    public uint ClipFlags { get; private set; }
    public float Q = 1.0f;
    public float P = 0.0f;
    public float I = 0.0f;
    public uint Pc;
    public uint XTop;
    public uint XItop;

    public long MicroInstructionsExecuted { get; private set; }
    public long XgKicks { get; private set; }
    public long StepLimitHits { get; private set; }
    public long GifTags { get; private set; }
    public long GifPayloadQwords { get; private set; }
    public Action<string>? Log { get; set; }

    public Vu1Unit(byte* codeMem, byte* dataMem, GifController gif)
    {
        _codeMem = codeMem;
        _dataMem = dataMem;
        _gif = gif;
        Reset();
    }

    public void Reset()
    {
        ResetCompiler();
        Array.Clear(Vf);
        Array.Clear(Vi);
        Vf[0] = Vector128.Create(0f, 0f, 0f, 1f);
        Acc = Vector128<float>.Zero;
        ClipFlags = 0;
        _macPipeline = 0;
        _mac = 0;
        Q = 1.0f;
        P = 0.0f;
        I = 0.0f;
        Pc = 0;
        XTop = 0;
        XItop = 0;
        MicroInstructionsExecuted = 0;
        XgKicks = 0;
        StepLimitHits = GifTags = GifPayloadQwords = 0;
    }

    // All branch addresses are multiples of eight, even before wrapping.
    private const uint NoBranch = uint.MaxValue;

    public void ExecuteMicro(uint startAddrWords, uint xtop, uint xitop, int maxSteps = 65536)
    {
        uint pc = (startAddrWords * 8u) & 0x3FF8u;
        XTop = xtop;
        XItop = xitop;

        uint branchTarget = NoBranch;
        bool endPending = false, ended = false;

        // Keep the cursor local between dispatches. All VF writes go through
        // WriteVf, so the constant vector needs initializing only once.
        Vf[0] = Vector128.Create(0f, 0f, 0f, 1f);
        long initialCount = MicroInstructionsExecuted;
        int executed = 0;
        bool jit = UseJit && BitConverter.IsLittleEndian && RuntimeFeature.IsDynamicCodeCompiled;
        bool entry = jit;
        while (executed < maxSteps)
        {
            if (entry && maxSteps - executed >= MinimumPairs &&
                GetBlock(pc, maxSteps - executed) is { } block)
            {
                // A compiled block cannot write microcode or call the GIF.
                // A branch back to this same block can reuse its validation
                // until the remaining budget requires a partial iteration.
                int length = block.Code.Length;
                uint fallthrough = (pc + (uint)length * 8) & 0x3FF8;
                do
                {
                    branchTarget = block.Run(this);
                    executed += length;
                    CompiledPairs += length;
                    if (!block.IncludesDelay || branchTarget == NoBranch)
                    {
                        pc = fallthrough;
                        break;
                    }
                    uint target = branchTarget & 0x3FF8;
                    branchTarget = NoBranch;
                    if (target != pc)
                    {
                        pc = target;
                        break;
                    }
                } while (maxSteps - executed >= length);
                entry = branchTarget == NoBranch;
                continue;
            }
            // Taken branches re-enter compiled code after their delay pair.
            entry = jit && branchTarget != NoBranch;
            uint* pair = (uint*)(_codeMem + pc);
            uint lower = pair[0], upper = pair[1];

            bool eBit = (upper & 0x4000_0000u) != 0; // E-bit: end after next (delay slot) instruction
            bool iBit = (upper & 0x8000_0000u) != 0; // I-bit: lower word is immediate float I

            uint nextPc = (pc + 8u) & 0x3FF8u;

            // Only a branch from the preceding pair redirects this pair's successor.
            uint successor = branchTarget != NoBranch ? branchTarget & 0x3FF8u : nextPc;
            branchTarget = NoBranch;
            AdvanceMac();
            int shared = SharedSource(upper, lower);
            if (shared != 0)
                ExecuteSharedPair(upper, lower, shared);
            else if ((upper & 0x7FF) != 0x2FF)
                ExecuteUpper(upper);
            if (iBit)
            {
                I = BitConverter.UInt32BitsToSingle(lower);
            }
            else if (shared == 0 && lower < 0x04000000u) // LQ and SQ
            {
                ExecuteQuad(lower);
            }
            else if (shared == 0 && lower != 0x8000033C) // MOVE vf0, vf0
            {
                if ((lower & 0xFE0007FFu) == 0x800006FCu) // XGKICK
                {
                    // GIF callbacks can observe VU state during this pair.
                    Pc = pc;
                    MicroInstructionsExecuted = initialCount + executed;
                    ExecuteXgKick(Vi[(lower >> 11) & 15]);
                    entry = jit;
                }
                else
                    branchTarget = ExecuteLower(lower, nextPc);
            }

            Vi[0] = 0;
            executed++;
            pc = successor;
            if (endPending) { ended = true; break; }
            endPending = eBit;
            if (eBit || branchTarget != NoBranch) entry = false;
        }
        Pc = pc; // MSCNT resumes after the E delay pair.
        MicroInstructionsExecuted = initialCount + executed;
        if (!ended) StepLimitHits++;
    }

    // Both halves read the register file before either writes. Detect lower
    // stores and scalar operations that consume the upper destination.
    private static int SharedSource(uint upper, uint lower)
    {
        if ((upper & 0x80000000) != 0 || (upper & 0x01E00000) == 0) return 0;
        uint op = lower & 0xFE0007FF;
        bool store = (lower >> 25) == 1;
        if (!store && op is not (0x8000037D or 0x8000037F or 0x800003FC
            or 0x800003BC or 0x800003BD or 0x800003BE
            or 0x8000073F or 0x800007BD or 0x800007BE or 0x800007FE)) return 0;

        int dest = (int)(upper >> 6) & 31;
        if ((upper & 63) >= 60)
        {
            uint special = ((upper >> 4) & 0x7C) | (upper & 3);
            if (special is not (>= 0x10 and <= 0x17 or 0x1D)) return 0;
            dest = (int)(upper >> 16) & 31;
        }
        if (op != 0x800003BD && dest == ((lower >> 11) & 31)) return dest;
        return op is 0x800003BC or 0x800003BD or 0x800003BE && dest == ((lower >> 16) & 31) ? dest : 0;
    }

    private void ExecuteSharedPair(uint upper, uint lower, int dest)
    {
        var before = Vf[dest];
        ExecuteUpper(upper);
        var after = Vf[dest];
        Vf[dest] = before;
        if ((lower >> 25) == 1) ExecuteQuad(lower);
        else ExecuteLower(lower, 0);
        Vf[dest] = after;
    }

    // VU destination bits run from X (bit 3) to W (bit 0).
    private static readonly Vector128<float>[] LaneMasks = CreateLaneMasks();

    private static Vector128<float>[] CreateLaneMasks()
    {
        var masks = new Vector128<float>[16];
        var bits = Vector128.Create(8, 4, 2, 1);
        for (int i = 0; i < masks.Length; i++)
            masks[i] = Vector128.Equals(Vector128.Create(i) & bits, bits).AsSingle();
        return masks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteVf(int reg, Vector128<float> val, uint dest)
    {
        if (reg == 0) return;
        Vf[reg] = dest == 15 ? val : Vector128.ConditionalSelect(LaneMasks[dest], val, Vf[reg]);
    }

    // Each instruction pair sees the flags produced four pairs earlier.
    // NOPs and loads advance time without replacing the newest result.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AdvanceMac()
    {
        _mac = (ushort)(_macPipeline >> 48);
        _macPipeline = (_macPipeline << 16) | (ushort)_macPipeline;
    }

    private static ReadOnlySpan<byte> ReverseLanes => [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordMac(Vector128<float> value, uint dest)
    {
        // The VU uses bit 3 for X. Host movemasks use bit 0 for X.
        uint signs = Vector128.ExtractMostSignificantBits(value);
        uint zeros = Vector128.ExtractMostSignificantBits(Vector128.Equals(value, Vector128<float>.Zero));
        uint flags = ((uint)ReverseLanes[(int)signs] << 4) | ReverseLanes[(int)zeros];
        _macPipeline = (_macPipeline & ~0xFFFFul) | (flags & (dest * 0x11));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteArithmetic(int reg, Vector128<float> value, uint dest)
    {
        RecordMac(value, dest); // VF0 discards the vector but still sets flags.
        WriteVf(reg, value, dest);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteAcc(Vector128<float> val, uint dest)
    {
        RecordMac(val, dest);
        Acc = dest == 15 ? val : Vector128.ConditionalSelect(LaneMasks[dest], val, Acc);
    }

    // Spread XYZ into alternate bits so the positive and negative tests interleave.
    private static ReadOnlySpan<byte> ClipBits => [0, 1, 4, 5, 16, 17, 20, 21];

    private void ExecuteUpper(uint upper)
    {
        uint dest = (upper >> 21) & 0xFu;
        int ft = (int)((upper >> 16) & 0x1F);
        int fs = (int)((upper >> 11) & 0x1F);
        int fd = (int)((upper >> 6) & 0x1F);
        uint funct = upper & 0x3Fu;

        var s = Vf[fs];
        var t = Vf[ft];

        switch (funct)
        {
            case 0x00: WriteArithmetic(fd, s + Vector128.Create(t.GetElement(0)), dest); break;
            case 0x01: WriteArithmetic(fd, s + Vector128.Create(t.GetElement(1)), dest); break;
            case 0x02: WriteArithmetic(fd, s + Vector128.Create(t.GetElement(2)), dest); break;
            case 0x03: WriteArithmetic(fd, s + Vector128.Create(t.GetElement(3)), dest); break;
            case 0x04: WriteArithmetic(fd, s - Vector128.Create(t.GetElement(0)), dest); break;
            case 0x05: WriteArithmetic(fd, s - Vector128.Create(t.GetElement(1)), dest); break;
            case 0x06: WriteArithmetic(fd, s - Vector128.Create(t.GetElement(2)), dest); break;
            case 0x07: WriteArithmetic(fd, s - Vector128.Create(t.GetElement(3)), dest); break;
            case 0x08: WriteArithmetic(fd, Acc + s * Vector128.Create(t.GetElement(0)), dest); break;
            case 0x09: WriteArithmetic(fd, Acc + s * Vector128.Create(t.GetElement(1)), dest); break;
            case 0x0A: WriteArithmetic(fd, Acc + s * Vector128.Create(t.GetElement(2)), dest); break;
            case 0x0B: WriteArithmetic(fd, Acc + s * Vector128.Create(t.GetElement(3)), dest); break;
            case >= 0x0C and <= 0x0F: // MSUBbc
                WriteArithmetic(fd, Acc - s * Vector128.Create(t.GetElement((int)funct & 3)), dest);
                break;
            case >= 0x10 and <= 0x13:
                WriteVf(fd, Vector128.Max(s, Vector128.Create(t.GetElement((int)funct & 3))), dest);
                break;
            case >= 0x14 and <= 0x17:
                WriteVf(fd, Vector128.Min(s, Vector128.Create(t.GetElement((int)funct & 3))), dest);
                break;
            case 0x1D: WriteVf(fd, Vector128.Max(s, Vector128.Create(I)), dest); break;
            case 0x1F: WriteVf(fd, Vector128.Min(s, Vector128.Create(I)), dest); break;
            case 0x2B: WriteVf(fd, Vector128.Max(s, t), dest); break;
            case 0x2F: WriteVf(fd, Vector128.Min(s, t), dest); break;
            case 0x18: WriteArithmetic(fd, s * Vector128.Create(t.GetElement(0)), dest); break;
            case 0x19: WriteArithmetic(fd, s * Vector128.Create(t.GetElement(1)), dest); break;
            case 0x1A: WriteArithmetic(fd, s * Vector128.Create(t.GetElement(2)), dest); break;
            case 0x1B: WriteArithmetic(fd, s * Vector128.Create(t.GetElement(3)), dest); break;
            case 0x1C: WriteArithmetic(fd, s * Vector128.Create(Q), dest); break; // MULq
            case 0x1E: WriteArithmetic(fd, s * Vector128.Create(I), dest); break; // MULi
            case 0x20: WriteArithmetic(fd, s + Vector128.Create(Q), dest); break; // ADDq
            case 0x22: WriteArithmetic(fd, s + Vector128.Create(I), dest); break; // ADDi
            case 0x21: WriteArithmetic(fd, Acc + s * Vector128.Create(Q), dest); break;
            case 0x23: WriteArithmetic(fd, Acc + s * Vector128.Create(I), dest); break;
            case 0x24: WriteArithmetic(fd, s - Vector128.Create(Q), dest); break;
            case 0x25: WriteArithmetic(fd, Acc - s * Vector128.Create(Q), dest); break;
            case 0x26: WriteArithmetic(fd, s - Vector128.Create(I), dest); break;
            case 0x27: WriteArithmetic(fd, Acc - s * Vector128.Create(I), dest); break;
            case 0x28: WriteArithmetic(fd, s + t, dest); break;
            case 0x29: WriteArithmetic(fd, Acc + s * t, dest); break;
            case 0x2A: WriteArithmetic(fd, s * t, dest); break;
            case 0x2D: WriteArithmetic(fd, Acc - s * t, dest); break;
            case 0x2C: WriteArithmetic(fd, s - t, dest); break;
            case 0x3C:
            case 0x3D:
            case 0x3E:
            case 0x3F:
            {
                uint op2 = ((upper >> 4) & 0x7Cu) | (upper & 3u);
                switch (op2)
                {
                    case >= 0x10 and <= 0x17:
                    {
                        ConvertVector(op2, s, ft, dest);
                        break;
                    }
                    case 0x1F: // CLIPw shifts in the six plane tests for this vertex.
                    {
                        Clip(s, t);
                        break;
                    }
                    case 0x18: WriteAcc(s * Vector128.Create(t.GetElement(0)), dest); break; // MULAx
                    case 0x19: WriteAcc(s * Vector128.Create(t.GetElement(1)), dest); break; // MULAy
                    case 0x1A: WriteAcc(s * Vector128.Create(t.GetElement(2)), dest); break; // MULAz
                    case 0x1B: WriteAcc(s * Vector128.Create(t.GetElement(3)), dest); break; // MULAw
                    case >= 0x00 and <= 0x03: WriteAcc(s + Vector128.Create(t.GetElement((int)op2)), dest); break;
                    case >= 0x04 and <= 0x07: WriteAcc(s - Vector128.Create(t.GetElement((int)op2 & 3)), dest); break;
                    case 0x08: WriteAcc(Acc + s * Vector128.Create(t.GetElement(0)), dest); break; // MADDAx
                    case 0x09: WriteAcc(Acc + s * Vector128.Create(t.GetElement(1)), dest); break; // MADDAy
                    case 0x0A: WriteAcc(Acc + s * Vector128.Create(t.GetElement(2)), dest); break; // MADDAz
                    case 0x0B: WriteAcc(Acc + s * Vector128.Create(t.GetElement(3)), dest); break; // MADDAw
                    case >= 0x0C and <= 0x0F: // MSUBAbc
                        WriteAcc(Acc - s * Vector128.Create(t.GetElement((int)op2 & 3)), dest);
                        break;
                    case 0x1C: WriteAcc(s * Vector128.Create(Q), dest); break;
                    case 0x1D: WriteVf(ft, Vector128.Abs(s), dest); break;
                    case 0x1E: WriteAcc(s * Vector128.Create(I), dest); break;
                    case 0x20: WriteAcc(s + Vector128.Create(Q), dest); break;
                    case 0x21: WriteAcc(Acc + s * Vector128.Create(Q), dest); break;
                    case 0x22: WriteAcc(s + Vector128.Create(I), dest); break;
                    case 0x23: WriteAcc(Acc + s * Vector128.Create(I), dest); break;
                    case 0x24: WriteAcc(s - Vector128.Create(Q), dest); break;
                    case 0x25: WriteAcc(Acc - s * Vector128.Create(Q), dest); break;
                    case 0x26: WriteAcc(s - Vector128.Create(I), dest); break;
                    case 0x27: WriteAcc(Acc - s * Vector128.Create(I), dest); break;
                    case 0x29: WriteAcc(Acc + s * t, dest); break;
                    case 0x2D: WriteAcc(Acc - s * t, dest); break;
                    case 0x2C: WriteAcc(s - t, dest); break;
                    case 0x28: WriteAcc(s + t, dest); break;
                    case 0x2A: WriteAcc(s * t, dest); break;
                }
                break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ConvertVector(uint op2, Vector128<float> s, int ft, uint dest)
    {
        int fractionalBits = (op2 & 3) switch { 0 => 0, 1 => 4, 2 => 12, _ => 15 };
        float scale = 1 << fractionalBits;
        if (op2 < 0x14)
            WriteVf(ft, Vector128.ConvertToSingle(s.AsInt32()) / scale, dest);
        else
        {
            var scaled = s * scale;
            var result = Vector128.ConvertToInt32(scaled);
            var overflow = Vector128.GreaterThanOrEqual(scaled, Vector128.Create(2147483648f));
            WriteVf(ft, Vector128.ConditionalSelect(overflow.AsInt32(), Vector128.Create(int.MaxValue), result).AsSingle(), dest);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Clip(Vector128<float> s, Vector128<float> t)
    {
        float w = MathF.Abs(t.GetElement(3));
        var bounds = Vector128.Create(w);
        uint positive = Vector128.GreaterThan(s, bounds).ExtractMostSignificantBits() & 7;
        uint negative = Vector128.LessThan(s, -bounds).ExtractMostSignificantBits() & 7;
        uint flags = ClipBits[(int)positive] | ((uint)ClipBits[(int)negative] << 1);
        ClipFlags = ((ClipFlags << 6) | flags) & 0xFFFFFF;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteQuad(uint lower)
    {
        uint mask = (lower >> 21) & 15;
        int ft = (int)(lower >> 16) & 31, fs = (int)(lower >> 11) & 31;
        int offset = (int)(lower << 21) >> 21;
        if ((lower & 0x02000000u) == 0)
        {
            int addr = (Vi[fs & 15] + offset) & 1023;
            WriteVf(ft, Vector128.Load((float*)(_dataMem + addr * 16)), mask);
        }
        else
        {
            int addr = (Vi[ft & 15] + offset) & 1023;
            StoreVf(_dataMem + addr * 16, Vf[fs], mask);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteIncrement(uint lower)
    {
        int fs = (int)(lower >> 11) & 31, ft = (int)(lower >> 16) & 31;
        uint mask = (lower >> 21) & 15;
        bool load = (lower & 1) == 0;
        int index = (load ? fs : ft) & 15;
        byte* address = _dataMem + (Vi[index] & 1023) * 16;
        if (load) WriteVf(ft, Vector128.Load((float*)address), mask);
        else StoreVf(address, Vf[fs], mask);
        Vi[index]++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteInteger(uint lower)
    {
        int ft = (int)(lower >> 16) & 15;
        int fs = (int)(lower >> 11) & 15;
        uint dest = (lower >> 21) & 15;
        int imm = (int)(lower & 0x7FF);
        uint op = lower >> 25;
        if (op is 8 or 9) // IADDIU, ISUBIU
        {
            imm |= (int)dest << 11;
            Vi[ft] = (ushort)(Vi[fs] + (op == 8 ? imm : -imm));
            return;
        }
        int addr = (Vi[fs] + SignExtend11(imm)) & 1023;
        uint* words = (uint*)(_dataMem + addr * 16);
        if (op == 4) // ILW
            Vi[ft] = (ushort)words[DestToLane(dest)];
        else // ISW
            for (int lane = 0; lane < 4; lane++)
                if ((dest & (8u >> lane)) != 0) words[lane] = Vi[ft];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ExecuteBranch(uint lower, uint nextPc)
    {
        int ft = (int)(lower >> 16) & 15, fs = (int)(lower >> 11) & 15;
        int imm11 = SignExtend11((int)(lower & 0x7FFu));
        switch (lower >> 25)
        {
            case 0x20: // B
                return (uint)(nextPc + imm11 * 8);
            case 0x21: // BAL
                Vi[ft] = (ushort)(((nextPc + 8) & 0x3FF8) >> 3);
                return (uint)(nextPc + imm11 * 8);
            case 0x24: // JR
                return (uint)(Vi[fs] << 3);
            case 0x25: // JALR
            {
                uint target = (uint)(Vi[fs] << 3);
                Vi[ft] = (ushort)(((nextPc + 8) & 0x3FF8) >> 3);
                return target;
            }
            case 0x28: if (Vi[fs] == Vi[ft]) return (uint)(nextPc + imm11 * 8); break; // IBEQ
            case 0x29: if (Vi[fs] != Vi[ft]) return (uint)(nextPc + imm11 * 8); break; // IBNE
            case 0x2C: if ((short)Vi[fs] < 0) return (uint)(nextPc + imm11 * 8); break; // IBLTZ
            case 0x2D: if ((short)Vi[fs] > 0) return (uint)(nextPc + imm11 * 8); break; // IBGTZ
            case 0x2E: if ((short)Vi[fs] <= 0) return (uint)(nextPc + imm11 * 8); break; // IBLEZ
            case 0x2F: if ((short)Vi[fs] >= 0) return (uint)(nextPc + imm11 * 8); break; // IBGEZ
        }
        return NoBranch;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteClipFlags(uint lower)
    {
        switch (lower >> 25)
        {
            case 0x10: // FCEQ
                Vi[1] = (ushort)(ClipFlags == (lower & 0xFFFFFF) ? 1 : 0);
                break;
            case 0x11: // FCSET
                ClipFlags = lower & 0xFFFFFF;
                break;
            case 0x12: // FCAND
                Vi[1] = (ushort)((ClipFlags & lower) != 0 ? 1 : 0);
                break;
            case 0x13: // FCOR
                Vi[1] = (ushort)(((ClipFlags | lower) & 0xFFFFFF) == 0xFFFFFF ? 1 : 0);
                break;
            case 0x1C: // FCGET
                Vi[(lower >> 16) & 15] = (ushort)(ClipFlags & 0xFFF);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteIntegerAlu(uint lower)
    {
        int ft = (int)(lower >> 16) & 15, fs = (int)(lower >> 11) & 15;
        int fd = (int)(lower >> 6) & 31;
        switch (lower & 63)
        {
            case 0x30: Vi[fd & 15] = (ushort)(Vi[fs] + Vi[ft]); break; // IADD
            case 0x31: Vi[fd & 15] = (ushort)(Vi[fs] - Vi[ft]); break; // ISUB
            case 0x32: // IADDI
            {
                int imm5 = (fd & 0x10) != 0 ? (fd | ~0x1F) : fd;
                Vi[ft] = (ushort)(Vi[fs] + imm5);
                break;
            }
            case 0x34: Vi[fd & 15] = (ushort)(Vi[fs] & Vi[ft]); break; // IAND
            case 0x35: Vi[fd & 15] = (ushort)(Vi[fs] | Vi[ft]); break; // IOR
        }
    }

    private uint ExecuteLower(uint lower, uint nextPc)
    {
        uint op = lower >> 25;
        uint dest = (lower >> 21) & 0xFu;
        int ft = (int)((lower >> 16) & 0x1F);
        int fs = (int)((lower >> 11) & 0x1F);

        switch (op)
        {
            case 0x18: // FMEQ
                Vi[ft & 15] = (ushort)(_mac == Vi[fs & 15] ? 1 : 0);
                break;
            case 0x1A: // FMAND
                Vi[ft & 15] = (ushort)(_mac & Vi[fs & 15]);
                break;
            case 0x1B: // FMOR
                Vi[ft & 15] = (ushort)(_mac | Vi[fs & 15]);
                break;
            case 4 or 5 or 8 or 9:
                ExecuteInteger(lower);
                break;
            case >= 0x10 and <= 0x13 or 0x1C:
                ExecuteClipFlags(lower);
                break;
            case >= 0x20 and <= 0x2F:
                return ExecuteBranch(lower, nextPc);

            case 0x40: // Lower Special
            {
                uint funct = lower & 0x3Fu;
                switch (funct)
                {
                    case 0x30 or 0x31 or 0x32 or 0x34 or 0x35:
                        ExecuteIntegerAlu(lower);
                        break;
                    case 0x3C:
                    case 0x3D:
                    case 0x3E:
                    case 0x3F:
                    {
                        uint op2 = ((lower >> 4) & 0x7Cu) | (lower & 3u);
                        switch (op2)
                        {
                            case 0x30: WriteVf(ft, Vf[fs], dest); break; // MOVE
                            case 0x31: // MR32
                            {
                                var src = Vf[fs];
                                WriteVf(ft, Vector128.Create(src.GetElement(1), src.GetElement(2), src.GetElement(3), src.GetElement(0)), dest);
                                break;
                            }
                            case 0x3C: // MTIR
                                Vi[ft & 15] = (ushort)Vf[fs].AsInt32().GetElement((int)(dest & 3));
                                break;
                            case 0x3D: // MFIR
                                WriteVf(ft, Vector128.Create((int)(short)Vi[fs & 15]).AsSingle(), dest);
                                break;
                            case 0x36: // LQD
                                if ((fs & 15) != 0) Vi[fs & 15]--;
                                WriteVf(ft, Vector128.Load((float*)(_dataMem + (Vi[fs & 15] & 1023) * 16)), dest);
                                break;
                            case 0x37: // SQD
                                if ((ft & 15) != 0) Vi[ft & 15]--;
                                StoreVf(_dataMem + (Vi[ft & 15] & 1023) * 16, Vf[fs], dest);
                                break;
                            case 0x34: // LQI
                            case 0x35: // SQI
                                ExecuteIncrement(lower);
                                break;
                            case 0x38: // DIV
                            {
                                float num = Vf[fs].GetElement((int)((lower >> 21) & 3u));
                                float den = Vf[ft].GetElement((int)((lower >> 23) & 3u));
                                Q = den != 0f ? num / den : 0f;
                                break;
                            }
                            case 0x39: // SQRT
                                Q = MathF.Sqrt(MathF.Abs(Vf[ft].GetElement((int)((lower >> 23) & 3u))));
                                break;
                            case 0x3A: // RSQRT
                            {
                                float num = Vf[fs].GetElement((int)((lower >> 21) & 3u));
                                float den = MathF.Sqrt(MathF.Abs(Vf[ft].GetElement((int)((lower >> 23) & 3u))));
                                Q = den != 0f ? num / den : 0f;
                                break;
                            }
                            case 0x64: // MFP
                                WriteVf(ft, Vector128.Create(P), dest);
                                break;
                            case 0x73: // ERLENG
                            {
                                var squared = Vf[fs] * Vf[fs];
                                float length = MathF.Sqrt(squared.GetElement(0) + squared.GetElement(1) + squared.GetElement(2));
                                P = length == 0 ? 0 : 1f / length;
                                break;
                            }
                            case 0x79: // ERSQRT
                            {
                                float input = Vf[fs].GetElement((int)(dest & 3));
                                P = input > 0 ? 1f / MathF.Sqrt(input) : input;
                                break;
                            }
                            case 0x7E: // EEXP
                                P = MathF.Exp(-Vf[fs].GetElement((int)(dest & 3)));
                                break;
                            case 0x7A: // ERCPR
                            {
                                float input = Vf[fs].GetElement((int)(dest & 3));
                                P = input == 0 ? 0 : 1f / input;
                                break;
                            }
                            case 0x68: Vi[ft & 15] = (ushort)XTop; break;  // XTOP  (11010_111100)
                            case 0x69: Vi[ft & 15] = (ushort)XItop; break; // XITOP (11010_111101)
                        }
                        break;
                    }
                }
                break;
            }
        }
        return NoBranch;
    }

    private void ExecuteXgKick(ushort qwordAddr)
    {
        XgKicks++;
        uint addr = (uint)(qwordAddr & 0x3FFu);
        for (int guard = 0; guard < 1024; guard++)
        {
            var tag = Vector128.Load((uint*)(_dataMem + (addr * 16u)));
            ulong lo = tag.AsUInt64().GetElement(0);
            int nloop = (int)(lo & 0x7FFFu);
            bool eop = (lo & (1ul << 15)) != 0;
            int flg = (int)((lo >> 58) & 3ul);
            int nreg = (int)((lo >> 60) & 0xFul);
            if (nreg == 0) nreg = 16;

            _gif.WriteQword(tag);
            addr = (addr + 1u) & 0x3FFu;

            int qwords = flg == 0 ? nloop * nreg : flg == 1 ? (nloop * nreg + 1) / 2 : nloop;
            GifTags++;
            GifPayloadQwords += qwords;
            for (int i = 0; i < qwords; i++)
            {
                _gif.WriteQword(Vector128.Load((uint*)(_dataMem + (addr * 16u))));
                addr = (addr + 1u) & 0x3FFu;
            }

            if (eop) break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreVf(byte* dst, Vector128<float> val, uint dest)
    {
        if (dest != 15)
            val = Vector128.ConditionalSelect(LaneMasks[dest], val, Vector128.Load((float*)dst));
        val.Store((float*)dst);
    }

    private static int DestToLane(uint dest)
    {
        if ((dest & 8u) != 0) return 0;
        if ((dest & 4u) != 0) return 1;
        if ((dest & 2u) != 0) return 2;
        return 3;
    }

    private static int SignExtend11(int v) => (v & 0x400) != 0 ? (v | ~0x7FF) : v;
}
