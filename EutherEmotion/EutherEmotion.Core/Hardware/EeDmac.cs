using System.Runtime.Intrinsics;
using EutherEmotion.Core.Memory;
using EutherEmotion.Core.Video;

namespace EutherEmotion.Core.Hardware;

public enum DmaChannelId : int
{
    Vif0 = 0,
    Vif1 = 1,
    Gif = 2,
    IpuFrom = 3,
    IpuTo = 4,
    Sif0 = 5,
    Sif1 = 6,
    Sif2 = 7,
    SprFrom = 8,
    SprTo = 9
}

/// <summary>
/// Emotion Engine 10-channel DMA Controller (0x1000_8000 .. 0x1000_EFFF).
/// Supports Normal mode, Source Chain mode (REFE/CNT/NEXT/REF/REFS/CALL/RET/END),
/// Scratchpad transfers, GIF PATH3, and SIF0/SIF1 hooks.
/// </summary>
public sealed class EeDmac
{
    public struct Channel
    {
        public uint Chcr;
        public uint Madr;
        public uint Qwc;
        public uint Tadr;
        public uint Asr0;
        public uint Asr1;
        public uint Sadr;

        public bool Running => (Chcr & 0x100u) != 0;
        public int Mode => (int)((Chcr >> 2) & 3u); // 0=Normal, 1=Chain, 2=Interleave
        public bool Tte => (Chcr & (1u << 6)) != 0;
        public int Asp => (int)((Chcr >> 4) & 3u);
    }

    private readonly Channel[] _channels = new Channel[10];
    private readonly EeMemory _memory;
    private readonly GifController _gif;
    private readonly VifUnit _vif0;
    private readonly VifUnit _vif1;

    internal Ipu Ipu { get; } = new();
    public uint Ctrl { get; private set; }
    public uint Stat { get; private set; }
    public uint Pcr { get; private set; }
    public uint Sqwc { get; private set; }
    public uint Rbsr { get; private set; }
    public uint Rbor { get; private set; }
    public uint Stadr { get; private set; }
    public uint Enable { get; private set; } = 0x1201u;

    public Action<Vector128<uint>>? OnSif1Qword { get; set; }
    public Func<Vector128<uint>?>? OnSif0ReadQword { get; set; }

    public bool IsInterruptPending => ((Stat & 0xFFFFu) & ((Stat >> 16) & 0xFFFFu)) != 0;

    public EeDmac(EeMemory memory, GifController gif, VifUnit vif0, VifUnit vif1)
    {
        Ipu.Refill = () =>
        {
            if (GetChannel(DmaChannelId.IpuTo).Running)
                ExecuteChannel(DmaChannelId.IpuTo);
        };
        _memory = memory;
        _gif = gif;
        _vif0 = vif0;
        _vif1 = vif1;
    }

    public void Reset()
    {
        Ipu.Reset();
        Array.Clear(_channels);
        Ctrl = 0;
        Stat = 0;
        Pcr = 0;
        Sqwc = 0;
        Rbsr = 0;
        Rbor = 0;
        Stadr = 0;
        Enable = 0x1201u;
    }

    public ref Channel GetChannel(DmaChannelId id) => ref _channels[(int)id];

    public static int AddressToChannel(uint paddr) => (paddr & 0xFC00u) switch
    {
        0x8000 => (int)DmaChannelId.Vif0,
        0x9000 => (int)DmaChannelId.Vif1,
        0xA000 => (int)DmaChannelId.Gif,
        0xB000 => (int)DmaChannelId.IpuFrom,
        0xB400 => (int)DmaChannelId.IpuTo,
        0xC000 => (int)DmaChannelId.Sif0,
        0xC400 => (int)DmaChannelId.Sif1,
        0xC800 => (int)DmaChannelId.Sif2,
        0xD000 => (int)DmaChannelId.SprFrom,
        0xD400 => (int)DmaChannelId.SprTo,
        _ => -1
    };

    public uint ReadChannel32(uint paddr)
    {
        int ch = AddressToChannel(paddr);
        if (ch < 0) return 0;
        ref var c = ref _channels[ch];
        return (paddr & 0xFFu) switch
        {
            0x00 => c.Chcr,
            0x10 => c.Madr,
            0x20 => c.Qwc,
            0x30 => c.Tadr,
            0x40 => c.Asr0,
            0x50 => c.Asr1,
            0x80 => c.Sadr,
            _ => 0u
        };
    }

    public void WriteChannel32(uint paddr, uint value)
    {
        int ch = AddressToChannel(paddr);
        if (ch < 0) return;
        ref var c = ref _channels[ch];
        switch (paddr & 0xFFu)
        {
            case 0x00:
                c.Chcr = value;
                if (c.Running)
                    ExecuteChannel((DmaChannelId)ch);
                break;
            case 0x10: c.Madr = value & 0xFFFF_FFF0u; break;
            case 0x20: c.Qwc = value & 0xFFFFu; break;
            case 0x30: c.Tadr = value & 0xFFFF_FFF0u; break;
            case 0x40: c.Asr0 = value & 0xFFFF_FFF0u; break;
            case 0x50: c.Asr1 = value & 0xFFFF_FFF0u; break;
            case 0x80: c.Sadr = value & 0x3FF0u; break;
        }
    }

    public uint ReadGlobal32(uint paddr) => paddr switch
    {
        0x1000_E000 => Ctrl,
        0x1000_E010 => Stat,
        0x1000_E020 => Pcr,
        0x1000_E030 => Sqwc,
        0x1000_E040 => Rbsr,
        0x1000_E050 => Rbor,
        0x1000_E060 => Stadr,
        0x1000_F520 => Enable,
        _ => 0u
    };

    public void WriteGlobal32(uint paddr, uint value)
    {
        switch (paddr)
        {
            case 0x1000_E000: Ctrl = value; break;
            case 0x1000_E010:
                Stat &= ~(value & 0xFFFFu);
                Stat ^= value & 0xFFFF_0000u;
                break;
            case 0x1000_E020: Pcr = value; break;
            case 0x1000_E030: Sqwc = value; break;
            case 0x1000_E040: Rbsr = value; break;
            case 0x1000_E050: Rbor = value; break;
            case 0x1000_E060: Stadr = value; break;
            case 0x1000_F590: Enable = value; break;
        }
    }

    /// <summary>Triggers SIF0 (IOP -> EE) transfer if the channel is running and data is available.</summary>
    public void PumpSif0()
    {
        if (_channels[(int)DmaChannelId.Sif0].Running)
            ExecuteChannel(DmaChannelId.Sif0);
    }

    private void ExecuteChannel(DmaChannelId id)
    {
        if ((Ctrl & 1u) == 0)
            return; // DMAC globally disabled

        switch (id)
        {
            case DmaChannelId.Vif0:
                ExecuteSourceChannel(id, q => _vif0.WriteQword(q));
                break;
            case DmaChannelId.Vif1:
                ExecuteSourceChannel(id, q => _vif1.WriteQword(q));
                break;
            case DmaChannelId.Gif:
                ExecuteSourceChannel(id, q => _gif.WriteQword(q));
                break;
            case DmaChannelId.IpuFrom:
                // No output is available until the decoder produces a macroblock.
                if (GetChannel(id).Qwc == 0) CompleteChannel(id);
                break;
            case DmaChannelId.IpuTo:
                ExecuteSourceChannel(id, Ipu.Push);
                break;
            case DmaChannelId.Sif1:
                ExecuteSourceChannel(id, q => OnSif1Qword?.Invoke(q));
                break;
            case DmaChannelId.Sif0:
                ExecuteSif0();
                break;
            case DmaChannelId.SprFrom:
                ExecuteSprFrom();
                break;
            case DmaChannelId.SprTo:
                ExecuteSprTo();
                break;
            default:
                // SIF2: complete cleanly for early BIOS bring-up
                CompleteChannel(id);
                break;
        }
    }

    private void ExecuteSourceChannel(DmaChannelId id, Action<Vector128<uint>> sink)
    {
        ref var ch = ref _channels[(int)id];
        bool ipu = id == DmaChannelId.IpuTo;
        bool end = ch.Mode == 0;
        if (ipu && ch.Qwc != 0 && !end)
        {
            // Resume the current tag after the input FIFO stalled.
            uint tagId = (ch.Chcr >> 28) & 7;
            end = tagId is 0 or 7 || (ch.Chcr & 0x80000080u) == 0x80000080u;
        }
        if (end || ipu)
        {
            while (ch.Qwc > 0)
            {
                if (ipu && Ipu.Full) return;
                sink(ReadRamOrSpr128(ch.Madr));
                ch.Madr += 16;
                ch.Qwc--;
            }
        }

        // Source Chain mode
        int guard = 0;
        while (!end && guard++ < 65536)
        {
            Vector128<uint> tag = ReadRamOrSpr128(ch.Tadr);
            ulong tagLo = tag.AsUInt64().GetElement(0);
            uint qwc = (uint)(tagLo & 0xFFFFu);
            uint tagId = (uint)((tagLo >> 28) & 7u);
            bool irq = (tagLo & (1ul << 31)) != 0;
            uint addr = (uint)((tagLo >> 32) & 0xFFFF_FFF0u);

            ch.Chcr = (ch.Chcr & 0x0000_FFFFu) | ((uint)(tagLo & 0xFFFF_0000u));
            ch.Qwc = qwc;

            if (ch.Tte)
            {
                // Transfer ONLY the upper 64 bits (2 words) of DMAtag to VIF0/VIF1!
                if (id == DmaChannelId.Vif0)
                {
                    _vif0.WriteFifoWord(tag.GetElement(2));
                    _vif0.WriteFifoWord(tag.GetElement(3));
                }
                else if (id == DmaChannelId.Vif1)
                {
                    _vif1.WriteFifoWord(tag.GetElement(2));
                    _vif1.WriteFifoWord(tag.GetElement(3));
                }
                else
                {
                    sink(Vector128.Create(tag.GetElement(2), tag.GetElement(3), 0u, 0u));
                }
            }

            switch (tagId)
            {
                case 0: // REFE
                    ch.Madr = addr;
                    ch.Tadr += 16;
                    end = true;
                    break;
                case 1: // CNT
                    ch.Madr = ch.Tadr + 16;
                    ch.Tadr = ch.Madr + qwc * 16;
                    break;
                case 2: // NEXT
                    ch.Madr = ch.Tadr + 16;
                    ch.Tadr = addr;
                    break;
                case 3: // REF
                case 4: // REFS
                    ch.Madr = addr;
                    ch.Tadr += 16;
                    break;
                case 5: // CALL
                    ch.Madr = ch.Tadr + 16;
                    int asp = ch.Asp;
                    if (asp == 0) ch.Asr0 = ch.Madr + qwc * 16;
                    else if (asp == 1) ch.Asr1 = ch.Madr + qwc * 16;
                    ch.Chcr = (ch.Chcr & ~(3u << 4)) | ((uint)((asp + 1) & 3) << 4);
                    ch.Tadr = addr;
                    break;
                case 6: // RET
                    ch.Madr = ch.Tadr + 16;
                    int aspRet = ch.Asp;
                    if (aspRet == 2)
                    {
                        ch.Tadr = ch.Asr1;
                        ch.Chcr = (ch.Chcr & ~(3u << 4)) | (1u << 4);
                    }
                    else if (aspRet == 1)
                    {
                        ch.Tadr = ch.Asr0;
                        ch.Chcr &= ~(3u << 4);
                    }
                    else
                    {
                        end = true;
                    }
                    break;
                case 7: // END
                    ch.Madr = ch.Tadr + 16;
                    end = true;
                    break;
            }

            while (ch.Qwc > 0)
            {
                if (ipu && Ipu.Full) return;
                sink(ReadRamOrSpr128(ch.Madr));
                ch.Madr += 16;
                ch.Qwc--;
            }

            if (irq && (ch.Chcr & (1u << 7)) != 0)
                end = true;
        }

        CompleteChannel(id);
    }

    private void ExecuteSif0()
    {
        if (OnSif0ReadQword == null) return;
        ref var ch = ref _channels[(int)DmaChannelId.Sif0];

        // Destination Chain mode for SIF0 (IOP -> EE)
        while (ch.Running)
        {
            if (ch.Qwc == 0)
            {
                var maybeTag = OnSif0ReadQword();
                if (maybeTag == null)
                    return; // Wait for IOP to push more data

                ulong tagLo = maybeTag.Value.AsUInt64().GetElement(0);
                ch.Qwc = (uint)(tagLo & 0xFFFFu);
                ch.Madr = (uint)((tagLo >> 32) & 0x7FFF_FFF0u);
                uint tagId = (uint)((tagLo >> 28) & 7u);
                bool irq = (tagLo & (1ul << 31)) != 0;
                ch.Chcr = (ch.Chcr & 0x0000_FFFFu) | (uint)(tagLo & 0xFFFF_0000u);

                if (ch.Qwc == 0 && (tagId == 7 || (irq && (ch.Chcr & (1u << 7)) != 0)))
                {
                    CompleteChannel(DmaChannelId.Sif0);
                    return;
                }
            }

            while (ch.Qwc > 0)
            {
                var maybeData = OnSif0ReadQword();
                if (maybeData == null)
                    return;

                WriteRamOrSpr128(ch.Madr, maybeData.Value);
                ch.Madr += 16;
                ch.Qwc--;
            }

            uint lastTagId = (ch.Chcr >> 28) & 7u;
            bool lastIrq = (ch.Chcr & (1u << 31)) != 0;
            if (lastTagId == 7 || (lastIrq && (ch.Chcr & (1u << 7)) != 0))
            {
                CompleteChannel(DmaChannelId.Sif0);
                return;
            }
        }
    }

    private void ExecuteSprFrom()
    {
        ref var ch = ref _channels[(int)DmaChannelId.SprFrom];
        CopyFromSpr(ref ch);
        if (ch.Mode == 1)
        {
            // Destination chains keep each tag immediately before its payload.
            // A chain with no END or enabled IRQ can wrap around the 16 KiB SPR.
            for (int tags = 0; tags < 1024; tags++)
            {
                var tag = ReadSpr128(ch.Sadr);
                ch.Sadr = (ch.Sadr + 16) & 0x3FF0u;
                uint control = tag.GetElement(0);
                uint id = (control >> 28) & 7;
                if (id is not (0 or 1 or 7)) break;

                ch.Chcr = (ch.Chcr & 0xFFFFu) | (control & 0xFFFF_0000u);
                ch.Madr = tag.GetElement(1) & 0x7FFF_FFF0u;
                ch.Qwc = control & 0xFFFFu;
                CopyFromSpr(ref ch);
                if (id == 0 && ((Ctrl >> 4) & 3) == 2) Stadr = ch.Madr;
                if (id == 7 || (ch.Chcr & 0x8000_0080u) == 0x8000_0080u) break;
            }
        }
        CompleteChannel(DmaChannelId.SprFrom);
    }

    private void CopyFromSpr(ref Channel ch)
    {
        while (ch.Qwc > 0)
        {
            WriteRam128(ch.Madr, ReadSpr128(ch.Sadr));
            ch.Madr += 16;
            ch.Sadr = (ch.Sadr + 16) & 0x3FF0u;
            ch.Qwc--;
        }
    }

    private void ExecuteSprTo()
    {
        ref var ch = ref _channels[(int)DmaChannelId.SprTo];
        while (ch.Qwc > 0)
        {
            WriteSpr128(ch.Sadr, ReadRam128(ch.Madr));
            ch.Madr += 16;
            ch.Sadr = (ch.Sadr + 16) & 0x3FF0u;
            ch.Qwc--;
        }
        CompleteChannel(DmaChannelId.SprTo);
    }

    private void CompleteChannel(DmaChannelId id)
    {
        _channels[(int)id].Chcr &= ~0x100u;
        Stat |= 1u << (int)id;
    }

    private unsafe Vector128<uint> ReadRamOrSpr128(uint addr)
    {
        if ((addr & 0x8000_0000u) != 0)
            return ReadSpr128(addr & 0x3FF0u);
        return ReadRam128(addr);
    }

    private unsafe void WriteRamOrSpr128(uint addr, Vector128<uint> value)
    {
        if ((addr & 0x8000_0000u) != 0)
            WriteSpr128(addr & 0x3FF0u, value);
        else
            WriteRam128(addr, value);
    }

    private unsafe Vector128<uint> ReadRam128(uint addr)
    {
        uint off = addr & 0x01FF_FFF0u;
        return Vector128.Load((uint*)(_memory.MainRam + off));
    }

    private unsafe void WriteRam128(uint addr, Vector128<uint> value)
    {
        uint off = addr & 0x01FF_FFF0u;
        value.Store((uint*)(_memory.MainRam + off));
    }

    private unsafe Vector128<uint> ReadSpr128(uint addr)
    {
        uint off = addr & 0x3FF0u;
        return Vector128.Load((uint*)(_memory.Scratchpad + off));
    }

    private unsafe void WriteSpr128(uint addr, Vector128<uint> value)
    {
        uint off = addr & 0x3FF0u;
        value.Store((uint*)(_memory.Scratchpad + off));
    }
}
