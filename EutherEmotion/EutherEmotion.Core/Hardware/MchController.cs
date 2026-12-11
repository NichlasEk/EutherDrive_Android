namespace EutherEmotion.Core.Hardware;

/// <summary>
/// RDRAM Memory Controller Hub (MCH_RICM 0x1000_F430 &amp; MCH_DRD 0x1000_F440).
/// Responds to the PS2 BIOS RDRAM initialization probe as 2 x 16 MB = 32 MB RDRAM.
/// </summary>
public sealed class MchController
{
    private uint _ricm;
    private uint _drd;
    private int _rdramSdevId;

    public void Reset()
    {
        _ricm = 0;
        _drd = 0;
        _rdramSdevId = 0;
    }

    public uint ReadRicm() => _ricm;

    public uint ReadDrd()
    {
        uint sop = (_ricm >> 6) & 0xFu;
        if (sop == 0)
        {
            uint sa = (_ricm >> 16) & 0xFFFu;
            switch (sa)
            {
                case 0x21: // INIT: probe RDRAM devices (2 x 16 MB = 32 MB)
                    if (_rdramSdevId < 2)
                    {
                        _rdramSdevId++;
                        return 0x1Fu;
                    }
                    return 0u;
                case 0x23: return 0x0D0Du;       // TEST34
                case 0x24: return 0x0090u;       // CNFGA
                case 0x40: return _ricm & 0x1Fu; // DEVID
                default: return 0u;
            }
        }
        return _drd;
    }

    public void WriteRicm(uint value)
    {
        if ((((value >> 16) & 0xFFFu) == 0x21u) && (((value >> 6) & 0xFu) == 1u) && (((_drd >> 7) & 1u) == 0u))
            _rdramSdevId = 0;

        // Clear busy bit (bit 31) immediately so BIOS sees command complete
        _ricm = value & ~0x8000_0000u;
    }

    public void WriteDrd(uint value)
    {
        _drd = value;
    }
}
