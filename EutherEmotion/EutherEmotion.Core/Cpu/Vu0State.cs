using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Vector Unit 0 (VU0 / COP2) register file and full 3D macro-mode execution.
/// Implements 4x4 matrix multiply (VMULAx..w, VMADDAx..w, VMADDx..w), perspective divide (VDIV, VMULq),
/// float/int conversions (VFTOI0/4/12/15, VITOF0/4/12/15), and outer product (VOPMULA/VOPMSUB).
/// </summary>
public sealed class Vu0Unit
{
    public readonly Vector128<float>[] Vf = new Vector128<float>[32];
    public readonly uint[] Vi = new uint[32]; // VI0..15 + Status(16), MAC(17), Clip(18), R(20), I(21), Q(22), TPC(26), CMSAR0(27), FBRST(28), VPU_STAT(29), CMSAR1(31)
    public Vector128<float> Acc;

    public float Q
    {
        get => BitConverter.UInt32BitsToSingle(Vi[22]);
        set => Vi[22] = BitConverter.SingleToUInt32Bits(value);
    }

    public float I
    {
        get => BitConverter.UInt32BitsToSingle(Vi[21]);
        set => Vi[21] = BitConverter.SingleToUInt32Bits(value);
    }

    public Vu0Unit()
    {
        Reset();
    }

    public void Reset()
    {
        Array.Clear(Vf);
        Array.Clear(Vi);
        Vf[0] = Vector128.Create(0f, 0f, 0f, 1f);
        Acc = Vector128<float>.Zero;
        Q = 1.0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<float> ReadVf(int reg) => (reg & 31) == 0 ? Vector128.Create(0f, 0f, 0f, 1f) : Vf[reg & 31];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteVf(int reg, Vector128<float> val, uint destMask = 0xFu)
    {
        reg &= 31;
        if (reg == 0) return;
        if (destMask == 0xFu)
        {
            Vf[reg] = val;
            return;
        }
        var cur = Vf[reg];
        Vf[reg] = Vector128.Create(
            (destMask & 8u) != 0 ? val.GetElement(0) : cur.GetElement(0),
            (destMask & 4u) != 0 ? val.GetElement(1) : cur.GetElement(1),
            (destMask & 2u) != 0 ? val.GetElement(2) : cur.GetElement(2),
            (destMask & 1u) != 0 ? val.GetElement(3) : cur.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteAcc(Vector128<float> val, uint destMask)
    {
        if (destMask == 0xFu) { Acc = val; return; }
        var cur = Acc;
        Acc = Vector128.Create(
            (destMask & 8u) != 0 ? val.GetElement(0) : cur.GetElement(0),
            (destMask & 4u) != 0 ? val.GetElement(1) : cur.GetElement(1),
            (destMask & 2u) != 0 ? val.GetElement(2) : cur.GetElement(2),
            (destMask & 1u) != 0 ? val.GetElement(3) : cur.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadVi(int reg) => (reg & 31) == 0 ? 0u : Vi[reg & 31];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteVi(int reg, uint val)
    {
        reg &= 31;
        if (reg == 0) return;
        Vi[reg] = reg < 16 ? (val & 0xFFFFu) : val;
    }

    public void ExecuteMacro(uint instr, ref EeState ee)
    {
        int rs = (int)((instr >> 21) & 0x1F);
        int rt = (int)((instr >> 16) & 0x1F);
        int rd = (int)((instr >> 11) & 0x1F);

        switch (rs)
        {
            case 0x01: ee.WriteGpr128(rt, ReadVf(rd).AsUInt32()); return;   // QMFC2
            case 0x02: ee.WriteGprS32(rt, (int)ReadVi(rd)); return;         // CFC2
            case 0x05: WriteVf(rd, ee.ReadGpr128(rt).AsSingle()); return;   // QMTC2
            case 0x06: WriteVi(rd, ee.ReadGprU32(rt)); return;              // CTC2
            case 0x08: return;                                              // BC2
        }

        if (rs < 0x10)
            return;

        uint dest = (instr >> 21) & 0xFu;
        int ft = rt;
        int fs = rd;
        int fd = (int)((instr >> 6) & 0x1F);
        uint funct = instr & 0x3Fu;

        var s = ReadVf(fs);
        var t = ReadVf(ft);

        switch (funct)
        {
            case 0x00: WriteVf(fd, s + Vector128.Create(t.GetElement(0)), dest); break;           // VADDx
            case 0x01: WriteVf(fd, s + Vector128.Create(t.GetElement(1)), dest); break;           // VADDy
            case 0x02: WriteVf(fd, s + Vector128.Create(t.GetElement(2)), dest); break;           // VADDz
            case 0x03: WriteVf(fd, s + Vector128.Create(t.GetElement(3)), dest); break;           // VADDw
            case 0x04: WriteVf(fd, s - Vector128.Create(t.GetElement(0)), dest); break;           // VSUBx
            case 0x05: WriteVf(fd, s - Vector128.Create(t.GetElement(1)), dest); break;           // VSUBy
            case 0x06: WriteVf(fd, s - Vector128.Create(t.GetElement(2)), dest); break;           // VSUBz
            case 0x07: WriteVf(fd, s - Vector128.Create(t.GetElement(3)), dest); break;           // VSUBw
            case 0x08: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(0)), dest); break;     // VMADDx
            case 0x09: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(1)), dest); break;     // VMADDy
            case 0x0A: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(2)), dest); break;     // VMADDz
            case 0x0B: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(3)), dest); break;     // VMADDw
            case 0x0C: WriteVf(fd, Acc - s * Vector128.Create(t.GetElement(0)), dest); break;     // VMSUBx
            case 0x0D: WriteVf(fd, Acc - s * Vector128.Create(t.GetElement(1)), dest); break;     // VMSUBy
            case 0x0E: WriteVf(fd, Acc - s * Vector128.Create(t.GetElement(2)), dest); break;     // VMSUBz
            case 0x0F: WriteVf(fd, Acc - s * Vector128.Create(t.GetElement(3)), dest); break;     // VMSUBw
            case 0x10: WriteVf(fd, Vector128.Max(s, Vector128.Create(t.GetElement(0))), dest); break; // VMAXx
            case 0x11: WriteVf(fd, Vector128.Max(s, Vector128.Create(t.GetElement(1))), dest); break; // VMAXy
            case 0x12: WriteVf(fd, Vector128.Max(s, Vector128.Create(t.GetElement(2))), dest); break; // VMAXz
            case 0x13: WriteVf(fd, Vector128.Max(s, Vector128.Create(t.GetElement(3))), dest); break; // VMAXw
            case 0x14: WriteVf(fd, Vector128.Min(s, Vector128.Create(t.GetElement(0))), dest); break; // VMINIx
            case 0x15: WriteVf(fd, Vector128.Min(s, Vector128.Create(t.GetElement(1))), dest); break; // VMINIy
            case 0x16: WriteVf(fd, Vector128.Min(s, Vector128.Create(t.GetElement(2))), dest); break; // VMINIz
            case 0x17: WriteVf(fd, Vector128.Min(s, Vector128.Create(t.GetElement(3))), dest); break; // VMINIw
            case 0x18: WriteVf(fd, s * Vector128.Create(t.GetElement(0)), dest); break;           // VMULx
            case 0x19: WriteVf(fd, s * Vector128.Create(t.GetElement(1)), dest); break;           // VMULy
            case 0x1A: WriteVf(fd, s * Vector128.Create(t.GetElement(2)), dest); break;           // VMULz
            case 0x1B: WriteVf(fd, s * Vector128.Create(t.GetElement(3)), dest); break;           // VMULw
            case 0x1C: WriteVf(fd, s * Vector128.Create(Q), dest); break;                         // VMULq
            case 0x1D: WriteVf(fd, Vector128.Max(s, Vector128.Create(I)), dest); break;           // VMAXi
            case 0x1E: WriteVf(fd, s * Vector128.Create(I), dest); break;                         // VMULi
            case 0x1F: WriteVf(fd, Vector128.Min(s, Vector128.Create(I)), dest); break;           // VMINIi
            case 0x20: WriteVf(fd, s + Vector128.Create(Q), dest); break;                         // VADDq
            case 0x21: WriteVf(fd, Acc + s * Vector128.Create(Q), dest); break;                   // VMADDq
            case 0x22: WriteVf(fd, s + Vector128.Create(I), dest); break;                         // VADDi
            case 0x23: WriteVf(fd, Acc + s * Vector128.Create(I), dest); break;                   // VMADDi
            case 0x24: WriteVf(fd, s - Vector128.Create(Q), dest); break;                         // VSUBq
            case 0x25: WriteVf(fd, Acc - s * Vector128.Create(Q), dest); break;                   // VMSUBq
            case 0x26: WriteVf(fd, s - Vector128.Create(I), dest); break;                         // VSUBi
            case 0x27: WriteVf(fd, Acc - s * Vector128.Create(I), dest); break;                   // VMSUBi
            case 0x28: WriteVf(fd, s + t, dest); break;                                           // VADD
            case 0x29: WriteVf(fd, Acc + s * t, dest); break;                                     // VMADD
            case 0x2A: WriteVf(fd, s * t, dest); break;                                           // VMUL
            case 0x2B: WriteVf(fd, Vector128.Max(s, t), dest); break;                             // VMAX
            case 0x2C: WriteVf(fd, s - t, dest); break;                                           // VSUB
            case 0x2D: WriteVf(fd, Acc - s * t, dest); break;                                     // VMSUB
            case 0x2E: // VOPMSUB (outer product subtract)
                WriteVf(fd, Vector128.Create(
                    Acc.GetElement(0) - s.GetElement(1) * t.GetElement(2),
                    Acc.GetElement(1) - s.GetElement(2) * t.GetElement(0),
                    Acc.GetElement(2) - s.GetElement(0) * t.GetElement(1),
                    0f), 0xEu);
                break;
            case 0x2F: WriteVf(fd, Vector128.Min(s, t), dest); break;                             // VMINI
            case 0x30: WriteVi(fd & 15, ReadVi(fs & 15) + ReadVi(ft & 15)); break;                // VIADD
            case 0x31: WriteVi(fd & 15, ReadVi(fs & 15) - ReadVi(ft & 15)); break;                // VISUB
            case 0x32: // VIADDI
            {
                int imm5 = (fd & 0x10) != 0 ? (fd | ~0x1F) : fd;
                WriteVi(ft & 15, (uint)((int)ReadVi(fs & 15) + imm5));
                break;
            }
            case 0x34: WriteVi(fd & 15, ReadVi(fs & 15) & ReadVi(ft & 15)); break;                // VIAND
            case 0x35: WriteVi(fd & 15, ReadVi(fs & 15) | ReadVi(ft & 15)); break;                // VIOR

            case 0x3C:
            case 0x3D:
            case 0x3E:
            case 0x3F:
                ExecuteSpecial2(instr, dest, fs, ft, s, t);
                break;
        }
    }

    private void ExecuteSpecial2(uint instr, uint dest, int fs, int ft, Vector128<float> s, Vector128<float> t)
    {
        uint op2 = ((instr >> 4) & 0x7Cu) | (instr & 3u);
        switch (op2)
        {
            case 0x00: WriteAcc(s + Vector128.Create(t.GetElement(0)), dest); break;              // VADDAx
            case 0x01: WriteAcc(s + Vector128.Create(t.GetElement(1)), dest); break;              // VADDAy
            case 0x02: WriteAcc(s + Vector128.Create(t.GetElement(2)), dest); break;              // VADDAz
            case 0x03: WriteAcc(s + Vector128.Create(t.GetElement(3)), dest); break;              // VADDAw
            case 0x04: WriteAcc(s - Vector128.Create(t.GetElement(0)), dest); break;              // VSUBAx
            case 0x05: WriteAcc(s - Vector128.Create(t.GetElement(1)), dest); break;              // VSUBAy
            case 0x06: WriteAcc(s - Vector128.Create(t.GetElement(2)), dest); break;              // VSUBAz
            case 0x07: WriteAcc(s - Vector128.Create(t.GetElement(3)), dest); break;              // VSUBAw
            case 0x08: WriteAcc(Acc + s * Vector128.Create(t.GetElement(0)), dest); break;        // VMADDAx
            case 0x09: WriteAcc(Acc + s * Vector128.Create(t.GetElement(1)), dest); break;        // VMADDAy
            case 0x0A: WriteAcc(Acc + s * Vector128.Create(t.GetElement(2)), dest); break;        // VMADDAz
            case 0x0B: WriteAcc(Acc + s * Vector128.Create(t.GetElement(3)), dest); break;        // VMADDAw
            case 0x0C: WriteAcc(Acc - s * Vector128.Create(t.GetElement(0)), dest); break;        // VMSUBAx
            case 0x0D: WriteAcc(Acc - s * Vector128.Create(t.GetElement(1)), dest); break;        // VMSUBAy
            case 0x0E: WriteAcc(Acc - s * Vector128.Create(t.GetElement(2)), dest); break;        // VMSUBAz
            case 0x0F: WriteAcc(Acc - s * Vector128.Create(t.GetElement(3)), dest); break;        // VMSUBAw

            case 0x10: WriteVf(ft, ItofScale(s, 1f), dest); break;                                // VITOF0
            case 0x11: WriteVf(ft, ItofScale(s, 1f / 16f), dest); break;                          // VITOF4
            case 0x12: WriteVf(ft, ItofScale(s, 1f / 4096f), dest); break;                        // VITOF12
            case 0x13: WriteVf(ft, ItofScale(s, 1f / 32768f), dest); break;                       // VITOF15
            case 0x14: WriteVf(ft, FtoiScale(s, 1f), dest); break;                                // VFTOI0
            case 0x15: WriteVf(ft, FtoiScale(s, 16f), dest); break;                               // VFTOI4
            case 0x16: WriteVf(ft, FtoiScale(s, 4096f), dest); break;                             // VFTOI12
            case 0x17: WriteVf(ft, FtoiScale(s, 32768f), dest); break;                            // VFTOI15

            case 0x18: WriteAcc(s * Vector128.Create(t.GetElement(0)), dest); break;              // VMULAx
            case 0x19: WriteAcc(s * Vector128.Create(t.GetElement(1)), dest); break;              // VMULAy
            case 0x1A: WriteAcc(s * Vector128.Create(t.GetElement(2)), dest); break;              // VMULAz
            case 0x1B: WriteAcc(s * Vector128.Create(t.GetElement(3)), dest); break;              // VMULAw
            case 0x1C: WriteAcc(s * Vector128.Create(Q), dest); break;                            // VMULAq
            case 0x1D: WriteVf(ft, Vector128.Abs(s), dest); break;                                // VABS
            case 0x1E: WriteAcc(s * Vector128.Create(I), dest); break;                            // VMULAi
            case 0x1F: // VCLIPw
            {
                float w = MathF.Abs(t.GetElement(3));
                uint flags = 0;
                if (s.GetElement(0) > w) flags |= 1u;
                if (s.GetElement(0) < -w) flags |= 2u;
                if (s.GetElement(1) > w) flags |= 4u;
                if (s.GetElement(1) < -w) flags |= 8u;
                if (s.GetElement(2) > w) flags |= 16u;
                if (s.GetElement(2) < -w) flags |= 32u;
                Vi[18] = ((Vi[18] << 6) | flags) & 0x00FF_FFFFu;
                break;
            }
            case 0x20: WriteAcc(s + Vector128.Create(Q), dest); break;                            // VADDAq
            case 0x21: WriteAcc(Acc + s * Vector128.Create(Q), dest); break;                      // VMADDAq
            case 0x22: WriteAcc(s + Vector128.Create(I), dest); break;                            // VADDAi
            case 0x23: WriteAcc(Acc + s * Vector128.Create(I), dest); break;                      // VMADDAi
            case 0x24: WriteAcc(s - Vector128.Create(Q), dest); break;                            // VSUBAq
            case 0x25: WriteAcc(Acc - s * Vector128.Create(Q), dest); break;                      // VMSUBAq
            case 0x26: WriteAcc(s - Vector128.Create(I), dest); break;                            // VSUBAi
            case 0x27: WriteAcc(Acc - s * Vector128.Create(I), dest); break;                      // VMSUBAi
            case 0x28: WriteAcc(s + t, dest); break;                                              // VADDA
            case 0x29: WriteAcc(Acc + s * t, dest); break;                                        // VMADDA
            case 0x2A: WriteAcc(s * t, dest); break;                                              // VMULA
            case 0x2C: WriteAcc(s - t, dest); break;                                              // VSUBA
            case 0x2D: WriteAcc(Acc - s * t, dest); break;                                        // VMSUBA
            case 0x2E: // VOPMULA
                WriteAcc(Vector128.Create(
                    s.GetElement(1) * t.GetElement(2),
                    s.GetElement(2) * t.GetElement(0),
                    s.GetElement(0) * t.GetElement(1),
                    0f), 0xEu);
                break;
            case 0x2F: break;                                                                     // VNOP
            case 0x30: WriteVf(ft, s, dest); break;                                               // VMOVE
            case 0x31: WriteVf(ft, Vector128.Create(s.GetElement(1), s.GetElement(2), s.GetElement(3), s.GetElement(0)), dest); break; // VMR32
            case 0x38: // VDIV
            {
                float num = s.GetElement((int)((instr >> 21) & 3u));
                float den = t.GetElement((int)((instr >> 23) & 3u));
                Q = den != 0f ? num / den : (num >= 0f ? float.MaxValue : float.MinValue);
                break;
            }
            case 0x39: // VSQRT
                Q = MathF.Sqrt(MathF.Abs(t.GetElement((int)((instr >> 23) & 3u))));
                break;
            case 0x3A: // VRSQRT
            {
                float num = s.GetElement((int)((instr >> 21) & 3u));
                float den = MathF.Sqrt(MathF.Abs(t.GetElement((int)((instr >> 23) & 3u))));
                Q = den != 0f ? num / den : float.MaxValue;
                break;
            }
            case 0x3B: break; // VWAITQ
        }
    }

    private static Vector128<float> ItofScale(Vector128<float> s, float scale) => Vector128.Create(
        BitConverter.SingleToInt32Bits(s.GetElement(0)) * scale,
        BitConverter.SingleToInt32Bits(s.GetElement(1)) * scale,
        BitConverter.SingleToInt32Bits(s.GetElement(2)) * scale,
        BitConverter.SingleToInt32Bits(s.GetElement(3)) * scale);

    private static Vector128<float> FtoiScale(Vector128<float> s, float scale) => Vector128.Create(
        BitConverter.Int32BitsToSingle((int)(s.GetElement(0) * scale)),
        BitConverter.Int32BitsToSingle((int)(s.GetElement(1) * scale)),
        BitConverter.Int32BitsToSingle((int)(s.GetElement(2) * scale)),
        BitConverter.Int32BitsToSingle((int)(s.GetElement(3) * scale)));
}
