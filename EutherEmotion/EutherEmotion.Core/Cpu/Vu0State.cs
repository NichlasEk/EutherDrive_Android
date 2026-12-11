using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Vector Unit 0 (VU0 / COP2) register file and macro-mode execution.
/// VF0 is hardwired to (0.0, 0.0, 0.0, 1.0); VI0 is hardwired to 0.
/// </summary>
public sealed class Vu0Unit
{
    public readonly Vector128<float>[] Vf = new Vector128<float>[32];
    public readonly uint[] Vi = new uint[32]; // VI0..15 + Status(16), MAC(17), Clip(18), R(20), I(21), Q(22), TPC(26), CMSAR0(27), FBRST(28), VPU_STAT(29), CMSAR1(31)
    public Vector128<float> Acc;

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
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<float> ReadVf(int reg) => reg == 0 ? Vector128.Create(0f, 0f, 0f, 1f) : Vf[reg & 31];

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
            case 0x01: // QMFC2
                ee.WriteGpr128(rt, ReadVf(rd).AsUInt32());
                return;
            case 0x02: // CFC2
                ee.WriteGprS32(rt, (int)ReadVi(rd));
                return;
            case 0x05: // QMTC2
                WriteVf(rd, ee.ReadGpr128(rt).AsSingle());
                return;
            case 0x06: // CTC2
                WriteVi(rd, ee.ReadGprU32(rt));
                return;
            case 0x08: // BC2 (handled by caller if branch)
                return;
        }

        if (rs < 0x10)
            return;

        // COP2 Special1 / Special2 vector macro instructions (bit 25 = 1)
        uint dest = (instr >> 21) & 0xFu;
        int ft = rt;
        int fs = rd;
        int fd = (int)((instr >> 6) & 0x1F);
        uint funct = instr & 0x3Fu;

        var s = ReadVf(fs);
        var t = ReadVf(ft);

        switch (funct)
        {
            case 0x00: WriteVf(fd, s + Vector128.Create(t.GetElement(0)), dest); break; // VADDx
            case 0x01: WriteVf(fd, s + Vector128.Create(t.GetElement(1)), dest); break; // VADDy
            case 0x02: WriteVf(fd, s + Vector128.Create(t.GetElement(2)), dest); break; // VADDz
            case 0x03: WriteVf(fd, s + Vector128.Create(t.GetElement(3)), dest); break; // VADDw
            case 0x04: WriteVf(fd, s - Vector128.Create(t.GetElement(0)), dest); break; // VSUBx
            case 0x05: WriteVf(fd, s - Vector128.Create(t.GetElement(1)), dest); break; // VSUBy
            case 0x06: WriteVf(fd, s - Vector128.Create(t.GetElement(2)), dest); break; // VSUBz
            case 0x07: WriteVf(fd, s - Vector128.Create(t.GetElement(3)), dest); break; // VSUBw
            case 0x08: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(0)), dest); break; // VMADDx
            case 0x09: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(1)), dest); break; // VMADDy
            case 0x0A: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(2)), dest); break; // VMADDz
            case 0x0B: WriteVf(fd, Acc + s * Vector128.Create(t.GetElement(3)), dest); break; // VMADDw
            case 0x18: WriteVf(fd, s * Vector128.Create(t.GetElement(0)), dest); break; // VMULx
            case 0x19: WriteVf(fd, s * Vector128.Create(t.GetElement(1)), dest); break; // VMULy
            case 0x1A: WriteVf(fd, s * Vector128.Create(t.GetElement(2)), dest); break; // VMULz
            case 0x1B: WriteVf(fd, s * Vector128.Create(t.GetElement(3)), dest); break; // VMULw
            case 0x28: WriteVf(fd, s + t, dest); break; // VADD
            case 0x29: WriteVf(fd, Acc + s * t, dest); break; // VMADD
            case 0x2A: WriteVf(fd, s * t, dest); break; // VMUL
            case 0x2B: WriteVf(fd, Vector128.Max(s, t), dest); break; // VMAX
            case 0x2C: WriteVf(fd, s - t, dest); break; // VSUB
            case 0x2D: WriteVf(fd, Acc - s * t, dest); break; // VMSUB
            case 0x2F: WriteVf(fd, Vector128.Min(s, t), dest); break; // VMINI
            case 0x3C:
            case 0x3D:
            case 0x3E:
            case 0x3F:
                ExecuteSpecial2(instr, dest, fs, ft, fd, s, t);
                break;
        }
    }

    private void ExecuteSpecial2(uint instr, uint dest, int fs, int ft, int fd, Vector128<float> s, Vector128<float> t)
    {
        uint op2 = ((instr >> 4) & 0x7Cu) | (instr & 3u);
        switch (op2)
        {
            case 0x07: // VABS
                WriteVf(ft, Vector128.Abs(s), dest);
                break;
            case 0x2F: // VNOP
                break;
            case 0x30: // VMOVE
                WriteVf(ft, s, dest);
                break;
            case 0x31: // VMR32 (rotate right by 32 bits: x=y, y=z, z=w, w=x)
                WriteVf(ft, Vector128.Create(s.GetElement(1), s.GetElement(2), s.GetElement(3), s.GetElement(0)), dest);
                break;
            case 0x38: // VCALLMS (micro mode stub)
            case 0x39: // VCALLMSR
                break;
        }
    }
}
