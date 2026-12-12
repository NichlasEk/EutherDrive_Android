using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using EutherEmotion.Core.Hardware;
using EutherEmotion.Core.Video;

namespace EutherEmotion.Core.Memory;

/// <summary>
/// Emotion Engine memory bus: fast-path page-table RAM/ROM/SPR access
/// with MMIO dispatch to EE Timers, INTC, SIO, DMAC, GIF, GS, SIF, and MCH.
/// </summary>
public sealed unsafe class EeBus
{
    public EeMemory Memory { get; }
    public IGsRenderer Gs { get; }
    public GifController Gif { get; }
    public VifUnit Vif0 { get; }
    public VifUnit Vif1 { get; }
    public EeIntc Intc { get; }
    public EeTimers Timers { get; }
    public EeSio Sio { get; }
    public MchController Mch { get; }
    public SifController Sif { get; }
    public EeDmac Dmac { get; }

    public Action<string>? LogMmio { get; set; }

    public EeBus(
        EeMemory memory,
        IGsRenderer gs,
        GifController gif,
        VifUnit vif0,
        VifUnit vif1,
        EeIntc intc,
        EeTimers timers,
        EeSio sio,
        MchController mch,
        SifController sif,
        EeDmac dmac)
    {
        Memory = memory;
        Gs = gs;
        Gif = gif;
        Vif0 = vif0;
        Vif1 = vif1;
        Intc = intc;
        Timers = timers;
        Sio = sio;
        Mch = mch;
        Sif = sif;
        Dmac = dmac;
        Dmac.Ipu.Interrupt = () => Intc.Raise(EeIrq.Ipu);
    }

    public void Reset()
    {
        Intc.Reset();
        Timers.Reset();
        Sio.Reset();
        Mch.Reset();
        Sif.Reset();
        Gif.Reset();
        Vif0.Reset();
        Vif1.Reset();
        Dmac.Reset();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Read8(uint vaddr)
    {
        byte* page = Memory.ReadPages[vaddr >> EeMemory.PageShift];
        if (page != null)
            return page[vaddr & EeMemory.PageMask];
        return (byte)(ReadMmio32(vaddr & ~3u) >> (int)((vaddr & 3u) * 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort Read16(uint vaddr)
    {
        byte* page = Memory.ReadPages[vaddr >> EeMemory.PageShift];
        if (page != null)
            return *(ushort*)(page + (vaddr & EeMemory.PageMask));
        uint val = ReadMmio32(vaddr & ~3u);
        return (ushort)(val >> (int)((vaddr & 2u) * 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read32(uint vaddr)
    {
        byte* page = Memory.ReadPages[vaddr >> EeMemory.PageShift];
        if (page != null)
            return *(uint*)(page + (vaddr & EeMemory.PageMask));
        return ReadMmio32(vaddr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Read64(uint vaddr)
    {
        byte* page = Memory.ReadPages[vaddr >> EeMemory.PageShift];
        if (page != null)
            return *(ulong*)(page + (vaddr & EeMemory.PageMask));
        return ReadMmio64(vaddr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<uint> Read128(uint vaddr)
    {
        vaddr &= ~0xFu;
        byte* page = Memory.ReadPages[vaddr >> EeMemory.PageShift];
        if (page != null)
            return Vector128.Load((uint*)(page + (vaddr & EeMemory.PageMask)));

        ulong lo = ReadMmio64(vaddr);
        ulong hi = ReadMmio64(vaddr + 8);
        return Vector128.Create(lo, hi).AsUInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write8(uint vaddr, byte value)
    {
        byte* page = Memory.WritePages[vaddr >> EeMemory.PageShift];
        if (page != null)
        {
            page[vaddr & EeMemory.PageMask] = value;
            return;
        }
        WriteMmio32(vaddr & ~3u, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write16(uint vaddr, ushort value)
    {
        byte* page = Memory.WritePages[vaddr >> EeMemory.PageShift];
        if (page != null)
        {
            *(ushort*)(page + (vaddr & EeMemory.PageMask)) = value;
            return;
        }
        WriteMmio32(vaddr & ~3u, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write32(uint vaddr, uint value)
    {
        byte* page = Memory.WritePages[vaddr >> EeMemory.PageShift];
        if (page != null)
        {
            *(uint*)(page + (vaddr & EeMemory.PageMask)) = value;
            return;
        }
        WriteMmio32(vaddr, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write64(uint vaddr, ulong value)
    {
        byte* page = Memory.WritePages[vaddr >> EeMemory.PageShift];
        if (page != null)
        {
            *(ulong*)(page + (vaddr & EeMemory.PageMask)) = value;
            return;
        }
        WriteMmio64(vaddr, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write128(uint vaddr, Vector128<uint> value)
    {
        vaddr &= ~0xFu;
        byte* page = Memory.WritePages[vaddr >> EeMemory.PageShift];
        if (page != null)
        {
            value.Store((uint*)(page + (vaddr & EeMemory.PageMask)));
            return;
        }

        uint paddr = ToPhysical(vaddr);
        if (paddr >= 0x1000_4000u && paddr < 0x1000_5000u) { Vif0.WriteQword(value); return; }
        if (paddr >= 0x1000_5000u && paddr < 0x1000_6000u) { Vif1.WriteQword(value); return; }
        if (paddr >= 0x1000_6000u && paddr < 0x1000_7000u)
        {
            Gif.WriteQword(value);
            return;
        }

        if (paddr == 0x1000_7010u) { Dmac.Ipu.Push(value); return; }
        var asU64 = value.AsUInt64();
        WriteMmio64(vaddr, asU64.GetElement(0));
        WriteMmio64(vaddr + 8, asU64.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ToPhysical(uint vaddr) => vaddr & 0x1FFF_FFFFu;

    private uint ReadMmio32(uint vaddr)
    {
        uint paddr = ToPhysical(vaddr);

        if (paddr is >= 0x1000_2000 and < 0x1000_2040) return Dmac.Ipu.Read(paddr);
        // EE Timers (0x1000_0000 .. 0x1000_1FFF)
        if (paddr >= 0x1000_0000u && paddr < 0x1000_2000u)
            return Timers.Read32(paddr);

        // GIF registers (0x1000_3000 .. 0x1000_30FF)
        if (paddr >= 0x1000_3000u && paddr < 0x1000_3100u)
            return Gif.Read32(paddr);

        // VIF0 / VIF1 registers (0x1000_3800 .. 0x1000_3FFF)
        if (paddr >= 0x1000_3800u && paddr < 0x1000_3C00u)
            return Vif0.Read32(paddr);
        if (paddr >= 0x1000_3C00u && paddr < 0x1000_4000u)
            return Vif1.Read32(paddr);

        // DMAC channels (0x1000_8000 .. 0x1000_DFFF)
        if (paddr >= 0x1000_8000u && paddr < 0x1000_E000u)
            return Dmac.ReadChannel32(paddr);

        // DMAC global (0x1000_E000 .. 0x1000_E0FF, 0x1000_F520)
        if ((paddr >= 0x1000_E000u && paddr < 0x1000_E100u) || paddr == 0x1000_F520u)
            return Dmac.ReadGlobal32(paddr);

        // INTC
        if (paddr == 0x1000_F000u) return Intc.ReadStat();
        if (paddr == 0x1000_F010u) return Intc.ReadMask();

        // EE SIO (0x1000_F100 .. 0x1000_F1FF)
        if (paddr >= 0x1000_F100u && paddr < 0x1000_F200u)
            return Sio.Read32(paddr);

        // SIF / SBUS (0x1000_F200 .. 0x1000_F2FF)
        if (paddr >= 0x1000_F200u && paddr < 0x1000_F300u)
            return Sif.EeRead32(paddr);

        // MCH / RDRAM init
        if (paddr == 0x1000_F430u) return Mch.ReadRicm();
        if (paddr == 0x1000_F440u) return Mch.ReadDrd();

        // GS Privileged registers (0x1200_0000 .. 0x1200_1FFF)
        if (paddr >= 0x1200_0000u && paddr < 0x1200_2000u)
            return (uint)Gs.ReadPrivilegedRegister(paddr);

        // EE SetGsCrt / Video mode init handshake (0x1A00_0000 .. 0x1A00_000F)
        if (paddr >= 0x1A00_0000u && paddr < 0x1A00_0010u)
            return 0x0001_0001u;

        LogMmio?.Invoke($"[MMIO R32] Unhandled 0x{paddr:X8} (vaddr 0x{vaddr:X8})");
        return 0;
    }

    private ulong ReadMmio64(uint vaddr)
    {
        uint paddr = ToPhysical(vaddr);
        if (paddr >= 0x1200_0000u && paddr < 0x1200_2000u)
            return Gs.ReadPrivilegedRegister(paddr);

        uint lo = ReadMmio32(vaddr);
        uint hi = ReadMmio32(vaddr + 4);
        return lo | ((ulong)hi << 32);
    }

    private void WriteMmio32(uint vaddr, uint value)
    {
        uint paddr = ToPhysical(vaddr);
        if (paddr is >= 0x1000_2000 and < 0x1000_2040) { Dmac.Ipu.Write(paddr, value); return; }

        if (paddr >= 0x1000_0000u && paddr < 0x1000_2000u)
        {
            Timers.Write32(paddr, value);
            return;
        }

        if (paddr >= 0x1000_3000u && paddr < 0x1000_3100u)
        {
            Gif.Write32(paddr, value);
            return;
        }

        if (paddr >= 0x1000_3800u && paddr < 0x1000_3C00u) { Vif0.Write32(paddr, value); return; }
        if (paddr >= 0x1000_3C00u && paddr < 0x1000_4000u) { Vif1.Write32(paddr, value); return; }
        if (paddr >= 0x1000_4000u && paddr < 0x1000_5000u) { Vif0.WriteFifoWord(value); return; }
        if (paddr >= 0x1000_5000u && paddr < 0x1000_6000u) { Vif1.WriteFifoWord(value); return; }

        if (paddr >= 0x1000_8000u && paddr < 0x1000_E000u)
        {
            Dmac.WriteChannel32(paddr, value);
            return;
        }

        if ((paddr >= 0x1000_E000u && paddr < 0x1000_E100u) || paddr == 0x1000_F590u)
        {
            Dmac.WriteGlobal32(paddr, value);
            return;
        }

        if (paddr == 0x1000_F000u) { Intc.WriteStat(value); return; }
        if (paddr == 0x1000_F010u) { Intc.WriteMask(value); return; }

        if (paddr >= 0x1000_F100u && paddr < 0x1000_F200u)
        {
            Sio.Write32(paddr, value);
            return;
        }

        if (paddr >= 0x1000_F200u && paddr < 0x1000_F300u)
        {
            Sif.EeWrite32(paddr, value);
            return;
        }

        if (paddr == 0x1000_F430u) { Mch.WriteRicm(value); return; }
        if (paddr == 0x1000_F440u) { Mch.WriteDrd(value); return; }

        if (paddr >= 0x1200_0000u && paddr < 0x1200_2000u)
        {
            Gs.WritePrivilegedRegister(paddr, value);
            return;
        }

        LogMmio?.Invoke($"[MMIO W32] Unhandled 0x{paddr:X8} = 0x{value:X8}");
    }

    private void WriteMmio64(uint vaddr, ulong value)
    {
        uint paddr = ToPhysical(vaddr);
        if (paddr >= 0x1200_0000u && paddr < 0x1200_2000u)
        {
            Gs.WritePrivilegedRegister(paddr, value);
            return;
        }

        WriteMmio32(vaddr, (uint)value);
        WriteMmio32(vaddr + 4, (uint)(value >> 32));
    }
}
