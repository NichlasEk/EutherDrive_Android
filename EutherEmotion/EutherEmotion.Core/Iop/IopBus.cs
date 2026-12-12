using System.Runtime.CompilerServices;
using EutherEmotion.Core.Hardware;
using EutherEmotion.Core.Memory;

namespace EutherEmotion.Core.Iop;

/// <summary>
/// PlayStation 2 I/O Processor (IOP) memory bus.
/// Owns 1 KB IOP scratchpad, INTC, minimal IOP DMAC (SIF0/SIF1), and SIF bridge access,
/// sharing the 2 MB IOP RAM and 4 MB BIOS ROM with EeMemory.
/// </summary>
public sealed unsafe class IopBus
{
    private readonly EeMemory _memory;
    private readonly SifController _sif;
    private readonly EeDmac _eeDmac;
    private readonly byte[] _scratchpad = new byte[1024];

    // IOP INTC (0x1F80_1070 / 1074 / 1078)
    public uint IStat { get; set; }
    public uint IMask { get; set; }
    public uint ICtrl { get; set; }
    public IopTimers Timers { get; }
    public IopCdvd Cdvd { get; }
    public IopSio2 Sio2 { get; }
    public IopSpu2 Spu2 { get; }

    // IOP DMAC state for CDVD (ch3), SPU2 Core0 (ch4), SPU2 Core1 (ch7), SIF0 (ch9), SIF1 (ch10)
    private uint _cdvdMadr, _cdvdBcr, _cdvdChcr;
    private uint _spu0Madr, _spu0Bcr, _spu0Chcr;
    private uint _spu1Madr, _spu1Bcr, _spu1Chcr;
    private uint _sif0Madr, _sif0Bcr, _sif0Chcr, _sif0Tadr;
    private uint _sif1Madr, _sif1Bcr, _sif1Chcr;
    private uint _sio2InMadr, _sio2InBcr, _sio2InChcr;
    private uint _sio2OutMadr, _sio2OutBcr, _sio2OutChcr;
    private uint _sif1Addr, _sif1WordsRemaining;
    private bool _sif1End, _sif1Irq;
    private uint _dpcr, _dpcr2, _dicr, _dicr2, _dmacEn;
    private uint _iopBootFlag, _post2, _cacheCtrl;

    public Action<char>? OnTtyChar { get; set; }
    public Action<string>? LogMmio { get; set; }

    public bool IsInterruptPending => ICtrl != 0 && (IStat & IMask) != 0;

    public IopBus(EeMemory memory, SifController sif, EeDmac eeDmac)
    {
        _memory = memory;
        _sif = sif;
        _eeDmac = eeDmac;
        Timers = new IopTimers(bit => IStat |= 1u << bit);
        Cdvd = new IopCdvd(bit => IStat |= 1u << bit);
        Cdvd.OnReadReady = () => { if ((_cdvdChcr & (1u << 24)) != 0) RunIopCdvdDma(); };
        Sio2 = new IopSio2(bit => IStat |= 1u << bit);
        Sio2.OnTransferComplete = () => { if ((_sio2OutChcr & (1u << 24)) != 0) RunIopSio2OutDma(); };
        Spu2 = new IopSpu2();
    }

    public void Reset()
    {
        Array.Clear(_scratchpad);
        IStat = 0;
        IMask = 0;
        ICtrl = 0;
        Timers.Reset();
        Cdvd.Reset();
        Sio2.Reset();
        Spu2.Reset();
        _cdvdMadr = _cdvdBcr = _cdvdChcr = 0;
        _spu0Madr = _spu0Bcr = _spu0Chcr = 0;
        _spu1Madr = _spu1Bcr = _spu1Chcr = 0;
        _sif0Madr = _sif0Bcr = _sif0Chcr = _sif0Tadr = 0;
        _sif1Madr = _sif1Bcr = _sif1Chcr = 0;
        _sio2InMadr = _sio2InBcr = _sio2InChcr = 0;
        _sio2OutMadr = _sio2OutBcr = _sio2OutChcr = 0;
        _sif1Addr = _sif1WordsRemaining = 0;
        _sif1End = _sif1Irq = false;
        _dpcr = _dpcr2 = _dicr = _dicr2 = _dmacEn = 0;
        _iopBootFlag = _post2 = _cacheCtrl = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ToPhysical(uint vaddr) => vaddr & 0x1FFF_FFFFu;

    public byte Read8(uint vaddr)
    {
        uint p = ToPhysical(vaddr);
        if (p < EeMemory.IopRamSize) return _memory.IopRam[p];
        if (p >= 0x1FC0_0000u && p < 0x2000_0000u) return _memory.Bios[p - 0x1FC0_0000u];
        if (p >= 0x1F80_0000u && p < 0x1F80_0400u) return _scratchpad[p & 0x3FFu];
        if (p >= 0x1F40_2000u && p < 0x1F40_2020u) return Cdvd.Read8(p);
        if (p == 0x1F80_8264u) return (byte)Sio2.Read32(p);
        return (byte)(ReadMmio32(p & ~3u) >> (int)((p & 3u) * 8));
    }

    public ushort Read16(uint vaddr)
    {
        uint p = ToPhysical(vaddr);
        if (p < EeMemory.IopRamSize) return *(ushort*)(_memory.IopRam + p);
        if (p >= 0x1FC0_0000u && p < 0x2000_0000u) return *(ushort*)(_memory.Bios + (p - 0x1FC0_0000u));
        if (p >= 0x1F80_0000u && p < 0x1F80_0400u) return BitConverter.ToUInt16(_scratchpad, (int)(p & 0x3FEu));
        if (p >= 0x1F90_0000u && p < 0x1F90_0800u) return Spu2.Read16(p);
        return (ushort)(ReadMmio32(p & ~3u) >> (int)((p & 2u) * 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read32(uint vaddr)
    {
        uint p = ToPhysical(vaddr);
        if (p < EeMemory.IopRamSize) return *(uint*)(_memory.IopRam + p);
        if (p >= 0x1FC0_0000u && p < 0x2000_0000u) return *(uint*)(_memory.Bios + (p - 0x1FC0_0000u));
        if (p >= 0x1F80_0000u && p < 0x1F80_0400u) return BitConverter.ToUInt32(_scratchpad, (int)(p & 0x3FCu));
        return ReadMmio32(p);
    }

    public void Write8(uint vaddr, byte value)
    {
        uint p = ToPhysical(vaddr);
        if (p < EeMemory.IopRamSize) { _memory.IopRam[p] = value; return; }
        if (p >= 0x1F80_0000u && p < 0x1F80_0400u) { _scratchpad[p & 0x3FFu] = value; return; }
        if (p >= 0x1F40_2000u && p < 0x1F40_2020u) { Cdvd.Write8(p, value); return; }
        if (p == 0x1F80_8260u) { Sio2.Write32(p, value); return; }
        if (p == 0x1F80_3800u) { OnTtyChar?.Invoke((char)value); return; }
        WriteMmio32(p & ~3u, value);
    }

    public void Write16(uint vaddr, ushort value)
    {
        uint p = ToPhysical(vaddr);
        if (p < EeMemory.IopRamSize) { *(ushort*)(_memory.IopRam + p) = value; return; }
        if (p >= 0x1F80_0000u && p < 0x1F80_0400u)
        {
            _scratchpad[p & 0x3FEu] = (byte)value;
            _scratchpad[(p & 0x3FEu) + 1] = (byte)(value >> 8);
            return;
        }
        if (p >= 0x1F90_0000u && p < 0x1F90_0800u) { Spu2.Write16(p, value); return; }
        WriteMmio32(p & ~3u, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write32(uint vaddr, uint value)
    {
        uint p = ToPhysical(vaddr);
        if (p < EeMemory.IopRamSize) { *(uint*)(_memory.IopRam + p) = value; return; }
        if (p >= 0x1F80_0000u && p < 0x1F80_0400u)
        {
            int o = (int)(p & 0x3FCu);
            _scratchpad[o] = (byte)value;
            _scratchpad[o + 1] = (byte)(value >> 8);
            _scratchpad[o + 2] = (byte)(value >> 16);
            _scratchpad[o + 3] = (byte)(value >> 24);
            return;
        }
        WriteMmio32(p, value);
    }

    private uint ReadMmio32(uint p)
    {
        // SIF bridge (0x1D00_0000..0x1D00_006F)
        if (p >= 0x1D00_0000u && p < 0x1D00_0070u)
            return _sif.IopRead32(p);

        // IOP Timers
        if ((p >= 0x1F80_1100u && p < 0x1F80_1130u) || (p >= 0x1F80_1480u && p < 0x1F80_14B0u))
            return Timers.Read32(p);

        // SIO2
        if (p >= 0x1F80_8200u && p < 0x1F80_8280u)
            return Sio2.Read32(p);

        return p switch
        {
            0x1F80_1070 => IStat,
            0x1F80_1074 => IMask,
            0x1F80_1078 => ReadAndClearICtrl(),
            0x1F80_10B0 => _cdvdMadr,
            0x1F80_10B4 => _cdvdBcr,
            0x1F80_10B8 => _cdvdChcr,
            0x1F80_10C0 => _spu0Madr,
            0x1F80_10C4 => _spu0Bcr,
            0x1F80_10C8 => _spu0Chcr,
            0x1F80_1500 => _spu1Madr,
            0x1F80_1504 => _spu1Bcr,
            0x1F80_1508 => _spu1Chcr,
            0x1F80_10F0 => _dpcr,
            0x1F80_10F4 => ReadDicr(),
            0x1F80_1570 => _dpcr2,
            0x1F80_1574 => _dicr2,
            0x1F80_1578 => _dmacEn,
            0x1F80_1450 => _iopBootFlag,
            0x1F80_2070 => _post2,
            0x1FFE_0130 => _cacheCtrl,
            0x1F80_1520 => _sif0Madr,
            0x1F80_1524 => _sif0Bcr,
            0x1F80_1528 => _sif0Chcr,
            0x1F80_152C => _sif0Tadr,
            0x1F80_1530 => _sif1Madr,
            0x1F80_1534 => _sif1Bcr,
            0x1F80_1538 => _sif1Chcr,
            0x1F80_1540 => _sio2InMadr,
            0x1F80_1544 => _sio2InBcr,
            0x1F80_1548 => _sio2InChcr,
            0x1F80_1550 => _sio2OutMadr,
            0x1F80_1554 => _sio2OutBcr,
            0x1F80_1558 => _sio2OutChcr,
            _ => LogUnhandledRead(p)
        };
    }

    private uint LogUnhandledRead(uint p)
    {
        LogMmio?.Invoke($"[IOP R32] 0x{p:X8}");
        return 0u;
    }

    private uint ReadDicr()
    {
        bool masterFlag = ((_dicr & 0x8000u) != 0) ||
            (((_dicr & 0x0080_0000u) != 0) &&
             ((((_dicr >> 16) & (_dicr >> 24) & 0x7Fu) != 0) ||
              (((_dicr2 >> 16) & (_dicr2 >> 24) & 0x3Fu) != 0)));
        return (_dicr & 0x7FFF_FFFFu) | (masterFlag ? 0x8000_0000u : 0u);
    }

    private uint ReadAndClearICtrl()
    {
        uint v = ICtrl;
        ICtrl = 0;
        return v;
    }

    private void WriteMmio32(uint p, uint value)
    {
        if (p >= 0x1D00_0000u && p < 0x1D00_0070u)
        {
            _sif.IopWrite32(p, value);
            return;
        }

        if ((p >= 0x1F80_1100u && p < 0x1F80_1130u) || (p >= 0x1F80_1480u && p < 0x1F80_14B0u))
        {
            Timers.Write32(p, value);
            return;
        }

        if (p >= 0x1F80_8200u && p < 0x1F80_8280u)
        {
            Sio2.Write32(p, value);
            return;
        }

        switch (p)
        {
            case 0x1F80_1070: IStat &= value; break;
            case 0x1F80_1074: IMask = value; break;
            case 0x1F80_1078: ICtrl = value & 1u; break;
            // IOP CDVD DMA (ch3)
            case 0x1F80_10B0: _cdvdMadr = value; break;
            case 0x1F80_10B4: _cdvdBcr = value; break;
            case 0x1F80_10B8:
                _cdvdChcr = value;
                if ((value & (1u << 24)) != 0)
                    RunIopCdvdDma();
                break;

            // IOP SPU2 Core 0 DMA (ch4)
            case 0x1F80_10C0: _spu0Madr = value; break;
            case 0x1F80_10C4: _spu0Bcr = value; break;
            case 0x1F80_10C8:
                _spu0Chcr = value;
                if ((value & (1u << 24)) != 0)
                    RunIopSpu2Dma(0, ref _spu0Madr, _spu0Bcr, ref _spu0Chcr, 4);
                break;

            // IOP SPU2 Core 1 DMA (ch7)
            case 0x1F80_1500: _spu1Madr = value; break;
            case 0x1F80_1504: _spu1Bcr = value; break;
            case 0x1F80_1508:
                _spu1Chcr = value;
                if ((value & (1u << 24)) != 0)
                    RunIopSpu2Dma(1, ref _spu1Madr, _spu1Bcr, ref _spu1Chcr, 7);
                break;

            case 0x1F80_10F0: _dpcr = value; break;
            case 0x1F80_10F4: _dicr = (value & 0x00FF_FFFFu) | ((_dicr & 0x7F00_0000u) & ~(value & 0x7F00_0000u)); break;
            case 0x1F80_1570: _dpcr2 = value; break;
            case 0x1F80_1574: _dicr2 = (value & 0x00FF_FFFFu) | ((_dicr2 & 0x7F00_0000u) & ~(value & 0x7F00_0000u)); break;
            case 0x1F80_1578: _dmacEn = value; break;
            case 0x1F80_1450: _iopBootFlag = value; break;
            case 0x1F80_2070: _post2 = value; break;
            case 0x1FFE_0130: _cacheCtrl = value; break;

            // IOP SIF0 DMA (ch9: IOP -> EE)
            case 0x1F80_1520: _sif0Madr = value; break;
            case 0x1F80_1524: _sif0Bcr = value; break;
            case 0x1F80_1528:
                _sif0Chcr = value;
                LogMmio?.Invoke($"[IOP SIF0 CHCR] val=0x{value:X8} tadr=0x{_sif0Tadr:X8} madr=0x{_sif0Madr:X8}");
                if ((value & (1u << 24)) != 0)
                    RunIopSif0Dma();
                break;
            case 0x1F80_152C: _sif0Tadr = value; break;

            // IOP SIF1 DMA (ch10: EE -> IOP)
            case 0x1F80_1530: _sif1Madr = value; break;
            case 0x1F80_1534: _sif1Bcr = value; break;
            case 0x1F80_1538:
                _sif1Chcr = value;
                LogMmio?.Invoke($"[IOP SIF1 CHCR] val=0x{value:X8} madr=0x{_sif1Madr:X8} bcr=0x{_sif1Bcr:X8} sif1_words={_sif.Sif1WordCount}");
                if ((value & (1u << 24)) != 0)
                    PumpIopSif1Dma();
                break;

            // IOP SIO2in DMA (ch11: IOP RAM -> SIO2 FIFO_IN)
            case 0x1F80_1540: _sio2InMadr = value; break;
            case 0x1F80_1544: _sio2InBcr = value; break;
            case 0x1F80_1548:
                _sio2InChcr = value;
                if ((value & (1u << 24)) != 0)
                    RunIopSio2InDma();
                break;

            // IOP SIO2out DMA (ch12: SIO2 FIFO_OUT -> IOP RAM)
            case 0x1F80_1550: _sio2OutMadr = value; break;
            case 0x1F80_1554: _sio2OutBcr = value; break;
            case 0x1F80_1558:
                _sio2OutChcr = value;
                if ((value & (1u << 24)) != 0 && Sio2.HasOutput)
                    RunIopSio2OutDma();
                break;

            case 0x1F80_3800:
                OnTtyChar?.Invoke((char)(value & 0xFFu));
                break;

            default:
                LogMmio?.Invoke($"[IOP W32] 0x{p:X8} = 0x{value:X8}");
                break;
        }
    }

    private void RunIopSpu2Dma(int core, ref uint madr, uint bcr, ref uint chcr, int channel)
    {
        uint blockSize = bcr & 0xFFFFu;
        uint blockCount = (bcr >> 16) & 0xFFFFu;
        int totalBytes = (int)(blockSize * 4u * Math.Max(1u, blockCount));
        uint addr = madr & 0x001F_FFFFu;
        if (addr + (uint)totalBytes <= EeMemory.IopRamSize)
        {
            var ramSpan = new Span<byte>(_memory.IopRam + addr, totalBytes);
            if ((chcr & 1u) != 0) // RAM -> SPU2
                Spu2.DmaWriteFromIop(core, ramSpan);
            else // SPU2 -> RAM
                Spu2.DmaReadToIop(core, ramSpan);
        }
        madr = (addr + (uint)totalBytes) & 0x001F_FFFFu;
        chcr &= ~(1u << 24);
        RaiseDmaIrq(channel);
    }

    private void RunIopCdvdDma()
    {
        if (!Cdvd.HasPendingRead)
            return; // Wait for N-command ReadCD/ReadDVD

        uint blockSize = _cdvdBcr & 0xFFFFu;
        uint blockCount = (_cdvdBcr >> 16) & 0xFFFFu;
        uint totalBytes = blockSize * 4u * Math.Max(1u, blockCount);
        uint addr = _cdvdMadr & 0x001F_FFFFu;
        int secSize = Cdvd.ReadSectorSize;
        byte[] sector = new byte[secSize];

        uint transferred = 0;
        while (transferred < totalBytes && Cdvd.ReadNextSector(sector))
        {
            uint chunk = Math.Min((uint)secSize, totalBytes - transferred);
            for (uint i = 0; i < chunk; i++)
                _memory.IopRam[(addr + transferred + i) & (EeMemory.IopRamSize - 1)] = sector[i];
            transferred += chunk;
        }

        _cdvdMadr = (addr + transferred) & 0x001F_FFFFu;
        _cdvdChcr &= ~(1u << 24);
        RaiseDmaIrq(3);
    }

    private void RunIopSio2InDma()
    {
        uint blockSize = _sio2InBcr & 0xFFFFu;
        uint blockCount = (_sio2InBcr >> 16) & 0xFFFFu;
        uint totalBytes = blockSize * 4u * Math.Max(1u, blockCount);
        uint addr = _sio2InMadr & 0x001F_FFFFu;
        for (uint i = 0; i < totalBytes; i++)
            Sio2.Write32(0x1F80_8260u, _memory.IopRam[(addr + i) & (EeMemory.IopRamSize - 1)]);
        _sio2InMadr = (addr + totalBytes) & 0x001F_FFFFu;
        _sio2InChcr &= ~(1u << 24);
        RaiseDmaIrq(11);
        Sio2.NotifyDmaInComplete();
    }

    private void RunIopSio2OutDma()
    {
        uint blockSize = _sio2OutBcr & 0xFFFFu;
        uint blockCount = (_sio2OutBcr >> 16) & 0xFFFFu;
        uint totalBytes = blockSize * 4u * Math.Max(1u, blockCount);
        uint addr = _sio2OutMadr & 0x001F_FFFFu;
        for (uint i = 0; i < totalBytes; i++)
            _memory.IopRam[(addr + i) & (EeMemory.IopRamSize - 1)] = (byte)Sio2.Read32(0x1F80_8264u);
        _sio2OutMadr = (addr + totalBytes) & 0x001F_FFFFu;
        _sio2OutChcr &= ~(1u << 24);
        RaiseDmaIrq(12);
    }

    private void RunIopSif0Dma()
    {
        // IOP SIF0 chain mode: reads 4-word DMAtag from _sif0Tadr
        bool done = false;
        int guard = 0;
        while (!done && guard++ < 4096)
        {
            uint tag0 = Read32(_sif0Tadr);
            uint tag1 = Read32(_sif0Tadr + 4);
            uint tag2 = Read32(_sif0Tadr + 8);
            uint tag3 = Read32(_sif0Tadr + 12);
            _sif0Tadr += 16;

            uint addr = tag0 & 0x00FF_FFFFu;
            bool end = (tag0 & 0x8000_0000u) != 0;
            bool irq = (tag0 & 0x4000_0000u) != 0;
            uint words = tag1 & 0x00FF_FFFFu;
            words = (words + 3u) & ~3u;

            // Push upper 2 words as EE DMAtag (padded to 4 words)
            _sif.PushSif0Word(tag2);
            _sif.PushSif0Word(tag3);
            _sif.PushSif0Word(0);
            _sif.PushSif0Word(0);

            for (uint i = 0; i < words; i++)
            {
                _sif.PushSif0Word(Read32(addr));
                addr += 4;
            }

            if (end || irq) done = true;
        }

        _sif0Chcr &= ~(1u << 24);
        RaiseDmaIrq(9);
        _eeDmac.PumpSif0();
    }

    private void RaiseDmaIrq(int channel)
    {
        if (channel < 7)
        {
            if ((_dicr & (1u << (16 + channel))) != 0)
            {
                _dicr |= 1u << (24 + channel);
                IStat |= 1u << 3;
            }
        }
        else
        {
            int bit = channel - 7;
            if ((_dicr2 & (1u << (16 + bit))) != 0)
            {
                _dicr2 |= 1u << (24 + bit);
                IStat |= 1u << 3; // IOP DMA IRQ
            }
        }
    }

    public void PumpIopSif1Dma()
    {
        if ((_sif1Chcr & (1u << 24)) == 0) return;

        while ((_sif1Chcr & (1u << 24)) != 0)
        {
            if (_sif1WordsRemaining == 0)
            {
                if (_sif.Sif1WordCount < 4)
                    return;

                _sif.TryPopSif1Word(out uint tag0);
                _sif.TryPopSif1Word(out uint tag1);
                _sif.TryPopSif1Word(out _);
                _sif.TryPopSif1Word(out _);

                _sif1Addr = tag0 & 0x00FF_FFFFu;
                _sif1End = (tag0 & 0x8000_0000u) != 0;
                _sif1Irq = (tag0 & 0x4000_0000u) != 0;
                uint words = tag1 & 0x00FF_FFFFu;
                _sif1WordsRemaining = (words + 3u) & ~3u;
            }

            uint startAddr = _sif1Addr;
            uint startWords = _sif1WordsRemaining;
            while (_sif1WordsRemaining > 0 && _sif.TryPopSif1Word(out uint w))
            {
                Write32(_sif1Addr, w);
                _sif1Addr += 4;
                _sif1WordsRemaining--;
            }

            if (_sif1WordsRemaining > 0)
                return; // Wait for EE to push remaining words of this packet

            if (LogMmio != null && startWords >= 4)
            {
                uint cid = Read32(startAddr + 8);
                LogMmio($"[SIF1 PKT] addr=0x{startAddr:X6} words={startWords} w0=0x{Read32(startAddr):X8} cid=0x{cid:X8} w4=0x{Read32(startAddr + 16):X8} w5=0x{Read32(startAddr + 20):X8}");
            }

            if (_sif1End || (_sif1Irq && (_sif1Chcr & 0x4000_0000u) != 0))
            {
                _sif1Chcr &= ~(1u << 24);
                RaiseDmaIrq(10);
                break;
            }
        }
    }
}
