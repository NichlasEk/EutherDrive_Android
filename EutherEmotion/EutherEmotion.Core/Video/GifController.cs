using System.Runtime.Intrinsics;

namespace EutherEmotion.Core.Video;

/// <summary>
/// Graphics Interface (GIF, 0x1000_3000 &amp; FIFO 0x1000_6000).
/// Parses 128-bit GIFtags and dispatches PACKED, REGLIST, and IMAGE data to IGsRenderer.
/// </summary>
public sealed class GifController
{
    private readonly IGsRenderer _gs;

    private uint _ctrl;
    private uint _mode;
    private uint _stat;

    // Active GIFtag state
    private int _nloop;
    private int _flg;      // 0=PACKED, 1=REGLIST, 2/3=IMAGE
    private int _nreg;
    private int _regIndex;
    private ulong _regs;
    private uint _packedQ;

    public GifController(IGsRenderer gs)
    {
        _gs = gs;
    }

    public void Reset()
    {
        _ctrl = 0;
        _mode = 0;
        _stat = 0;
        _nloop = 0;
        _flg = 0;
        _nreg = 0;
        _regIndex = 0;
        _regs = 0;
    }

    public uint Read32(uint paddr) => (paddr & 0xFFu) switch
    {
        0x20 => _stat,
        _ => 0u
    };

    public void Write32(uint paddr, uint value)
    {
        switch (paddr & 0xFFu)
        {
            case 0x00: // GIF_CTRL
                _ctrl = value;
                if ((value & 1u) != 0)
                    Reset();
                break;
            case 0x10: // GIF_MODE
                _mode = value;
                break;
        }
    }

    public void WriteQword(Vector128<uint> q)
    {
        var u64 = q.AsUInt64();
        ulong lo = u64.GetElement(0);
        ulong hi = u64.GetElement(1);

        if (_nloop == 0)
        {
            // Parse 128-bit GIFtag
            _nloop = (int)(lo & 0x7FFFu);
            bool pre = ((lo >> 46) & 1ul) != 0;
            uint prim = (uint)((lo >> 47) & 0x7FFu);
            _flg = (int)((lo >> 58) & 3ul);
            _nreg = (int)((lo >> 60) & 0xFul);
            if (_nreg == 0) _nreg = 16;
            _regs = hi;
            _packedQ = 0x3F800000; // Each tag starts with Q = 1.
            _regIndex = 0;

            if (pre && _flg == 0)
                _gs.WriteInternalRegister(0x00, prim); // PRIM
            return;
        }

        switch (_flg)
        {
            case 0: // PACKED (exact 128-bit PS2 GIF PACKED unpacking!)
            {
                byte reg = (byte)((_regs >> (_regIndex * 4)) & 0xFul);
                // Decode every lane from the same two halves as XYZF and A+D.
                // Keep lane 1 (high word of lo) distinct from lane 2 (low word of hi).
                uint w0 = (uint)lo;
                uint w1 = (uint)(lo >> 32);
                uint w2 = (uint)hi;
                uint w3 = (uint)(hi >> 32);

                switch (reg)
                {
                    case 0x00: // PRIM
                        _gs.WriteInternalRegister(0x00, lo & 0x7FFul);
                        break;
                    case 0x01: // RGBAQ: 4 x 32-bit lanes -> R, G, B, A
                    {
                        ulong rgba = (w0 & 0xFFul) | ((w1 & 0xFFul) << 8) | ((w2 & 0xFFul) << 16) | ((w3 & 0xFFul) << 24);
                        _gs.WriteInternalRegister(0x01, rgba | ((ulong)_packedQ << 32));
                        break;
                    }
                    case 0x02: // ST
                        _packedQ = w2; // STQ latches Q for the next packed RGBA.
                        _gs.WriteInternalRegister(0x02, lo);
                        break;
                    case 0x03: // UV
                        _gs.WriteInternalRegister(0x03, (w0 & 0x3FFFul) | ((w1 & 0x3FFFul) << 16));
                        break;
                    case 0x04: // XYZF2 (or XYZF3 if ADC bit w3[15] is set)
                    {
                        bool adc = (w3 & 0x8000u) != 0;
                        ulong xy = (lo & 0xFFFFul) | ((lo >> 16) & 0xFFFF0000ul);
                        ulong xyzf = xy | (((hi >> 4) & 0xFFFFFFul) << 32) | (((hi >> 36) & 0xFFul) << 56);
                        _gs.WriteInternalRegister(adc ? (byte)0x0C : (byte)0x04, xyzf);
                        break;
                    }
                    case 0x05: // XYZ2 (or XYZ3 if ADC bit w3[15] is set)
                    {
                        bool adc = (w3 & 0x8000u) != 0;
                        ulong xyz = (w0 & 0xFFFFul) | ((w1 & 0xFFFFul) << 16) | ((ulong)w2 << 32);
                        _gs.WriteInternalRegister(adc ? (byte)0x0D : (byte)0x05, xyz);
                        break;
                    }
                    case 0x0E: // A+D: register in hi[7:0], 64-bit data in lo
                        _gs.WriteInternalRegister((byte)(hi & 0xFFu), lo);
                        break;
                    case 0x0F: // NOP
                        break;
                    default:
                        _gs.WriteInternalRegister(reg, lo);
                        break;
                }

                _regIndex++;
                if (_regIndex >= _nreg)
                {
                    _regIndex = 0;
                    _nloop--;
                }
                break;
            }

            case 1: // REGLIST (two 64-bit register writes per qword)
            {
                for (int half = 0; half < 2 && _nloop > 0; half++)
                {
                    byte reg = (byte)((_regs >> (_regIndex * 4)) & 0xFul);
                    ulong data = half == 0 ? lo : hi;
                    if (reg != 0x0F)
                        _gs.WriteInternalRegister(reg, data);

                    _regIndex++;
                    if (_regIndex >= _nreg)
                    {
                        _regIndex = 0;
                        _nloop--;
                    }
                }
                break;
            }

            default: // IMAGE (host -> GS local VRAM transfer)
                _gs.WriteInternalRegister(0x54, lo); // HWREG
                _gs.WriteInternalRegister(0x54, hi); // HWREG
                _nloop--;
                break;
        }
    }
}
