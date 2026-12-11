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
            _regIndex = 0;

            if (pre && _flg == 0)
                _gs.WriteInternalRegister(0x00, prim); // PRIM
            return;
        }

        switch (_flg)
        {
            case 0: // PACKED
            {
                byte reg = (byte)((_regs >> (_regIndex * 4)) & 0xFul);
                if (reg == 0x0E) // A+D: address in hi[7:0], data in lo
                {
                    _gs.WriteInternalRegister((byte)(hi & 0xFFu), lo);
                }
                else if (reg != 0x0F) // 0x0F = NOP
                {
                    _gs.WriteInternalRegister(reg, lo);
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
