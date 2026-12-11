using EutherEmotion.Core.Loader;

namespace EutherEmotion.Core.Iop;

/// <summary>
/// PS2 IOP CD/DVD Controller (0x1F40_2000 .. 0x1F40_201F).
/// Implements S-commands (RTC, Mechacon version, Config, iLink) and N-command status
/// required for PS2 BIOS / OSDSYS boot.
/// </summary>
public sealed class IopCdvd
{
    private readonly Action<int> _raiseIrq;
    private readonly Queue<byte> _sParams = new(32);
    private readonly Queue<byte> _sResult = new(32);
    private readonly Queue<byte> _nParams = new(32);

    private byte _nCmd;
    private byte _nStatus = 0x40; // Ready
    private byte _iStat;
    private byte _sCmd;

    private uint _readLsn;
    private uint _readSectorsLeft;
    private readonly byte[] _sectorBuf = new byte[2048];

    public Iso9660Disc? Disc { get; set; }
    public bool HasPendingRead => _readSectorsLeft > 0;

    public IopCdvd(Action<int> raiseIrq)
    {
        _raiseIrq = raiseIrq;
    }

    public void Reset()
    {
        _sParams.Clear();
        _sResult.Clear();
        _nParams.Clear();
        _nCmd = 0;
        _nStatus = 0x40;
        _iStat = 0;
        _sCmd = 0;
    }

    public byte Read8(uint paddr)
    {
        switch (paddr & 0xFFu)
        {
            case 0x04: return _nCmd;
            case 0x05: return _nStatus;                  // Ready (bit 6 = 1)
            case 0x06: return 0x00;                      // Error
            case 0x08: return _iStat;
            case 0x0A: return 0x02;                      // Drive status: Pause/Ready
            case 0x0F: return Disc == null ? (byte)0x00 : (Disc.Info.IsDvd ? (byte)0x14 : (byte)0x12); // PS2 DVD (0x14) or PS2 CD (0x12)
            case 0x16: return _sCmd;
            case 0x17: return _sResult.Count == 0 ? (byte)0x40 : (byte)0x00; // S-status: bit 6 = result FIFO empty
            case 0x18: return _sResult.Count > 0 ? _sResult.Dequeue() : (byte)0;
            default: return 0;
        }
    }

    public void Write8(uint paddr, byte value)
    {
        switch (paddr & 0xFFu)
        {
            case 0x04: // N-command
                _nCmd = value;
                ExecuteNCommand(value);
                break;
            case 0x05: // N-param
                _nParams.Enqueue(value);
                break;
            case 0x08: // I_STAT clear
                _iStat &= (byte)~value;
                break;
            case 0x16: // S-command
                _sCmd = value;
                ExecuteSCommand(value);
                break;
            case 0x17: // S-param
                _sParams.Enqueue(value);
                break;
        }
    }

    private void ExecuteNCommand(byte cmd)
    {
        if ((cmd == 0x06 || cmd == 0x08) && _nParams.Count >= 8) // ReadCD / ReadDVD
        {
            byte[] p = _nParams.ToArray();
            _readLsn = (uint)(p[0] | (p[1] << 8) | (p[2] << 16) | (p[3] << 24));
            _readSectorsLeft = (uint)(p[4] | (p[5] << 8) | (p[6] << 16) | (p[7] << 24));
        }

        _nParams.Clear();
        _nStatus = 0x40; // Ready
        _iStat |= 0x01;  // Data ready / command done
        _raiseIrq(2);    // CDVD IRQ
    }

    public bool ReadNextSector(Span<byte> dest2048)
    {
        if (Disc == null || _readSectorsLeft == 0)
            return false;

        bool ok = Disc.ReadSector(_readLsn, dest2048);
        _readLsn++;
        _readSectorsLeft--;
        return ok;
    }

    private void ExecuteSCommand(byte cmd)
    {
        _sResult.Clear();
        switch (cmd)
        {
            case 0x03: // Subcommand (e.g. Mechacon version)
            {
                byte sub = _sParams.Count > 0 ? _sParams.Dequeue() : (byte)0;
                if (sub == 0x00)
                {
                    // Mechacon version (v2.02)
                    _sResult.Enqueue(0x00);
                    _sResult.Enqueue(0x02);
                    _sResult.Enqueue(0x02);
                    _sResult.Enqueue(0x00);
                }
                else
                {
                    _sResult.Enqueue(0x00);
                }
                break;
            }

            case 0x08: // ReadRTC
            {
                var now = DateTime.Now;
                _sResult.Enqueue(0x00); // status OK
                _sResult.Enqueue(ToBcd(now.Second));
                _sResult.Enqueue(ToBcd(now.Minute));
                _sResult.Enqueue(ToBcd(now.Hour));
                _sResult.Enqueue(0x00);
                _sResult.Enqueue(ToBcd(now.Day));
                _sResult.Enqueue(ToBcd(now.Month));
                _sResult.Enqueue(ToBcd(now.Year % 100));
                break;
            }

            case 0x15: // ForbidDVD
                _sResult.Enqueue(0x05);
                break;

            case 0x17: // ReadILinkId
                for (int i = 0; i < 9; i++) _sResult.Enqueue(0x00);
                break;

            case 0x40: // OpenConfig
            case 0x42: // WriteConfig
            case 0x43: // CloseConfig
                _sResult.Enqueue(0x00);
                break;

            case 0x41: // ReadConfig (16 bytes)
                for (int i = 0; i < 16; i++) _sResult.Enqueue(0x00);
                break;

            default:
                _sResult.Enqueue(0x00);
                break;
        }
        _sParams.Clear();
    }

    private static byte ToBcd(int v) => (byte)(((v / 10) << 4) | (v % 10));
}
