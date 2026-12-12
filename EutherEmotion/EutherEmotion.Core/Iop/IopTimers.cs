namespace EutherEmotion.Core.Iop;

/// <summary>
/// PS2 IOP 6x hardware timers:
/// Timers 0..2 (16-bit) at 0x1F80_1100..112F (IRQ bits 4, 5, 6),
/// Timers 3..5 (32-bit) at 0x1F80_1480..14AF (IRQ bits 14, 15, 16).
/// </summary>
public sealed class IopTimers
{
    private struct Channel
    {
        public ulong Count;
        public uint Mode;
        public uint Target;
        public long SubCycles;
        public bool Is32Bit;
        public int IrqBit;
        public int ClockShift; // -1 selects HBlank, otherwise divide by 2^ClockShift
    }

    private readonly Channel[] _ch = new Channel[6];
    private readonly Action<int> _raiseIrq;

    public IopTimers(Action<int> raiseIrq)
    {
        _raiseIrq = raiseIrq;
        Reset();
    }

    public void Reset()
    {
        for (int i = 0; i < 6; i++)
        {
            _ch[i] = new Channel
            {
                Is32Bit = i >= 3,
                IrqBit = i < 3 ? (4 + i) : (14 + (i - 3))
            };
        }
    }

    public void Step(long iopCycles)
    {
        for (int i = 0; i < 6; i++)
        {
            ref var c = ref _ch[i];
            long cycles = c.SubCycles + iopCycles;
            c.SubCycles = cycles;
            if (cycles <= 0) continue;
            int shift = c.ClockShift;
            long ticks = shift < 0 ? cycles / 2350 : cycles >> shift;
            if (ticks == 0) continue;
            c.SubCycles = shift < 0 ? cycles % 2350 : cycles - (ticks << shift);

            ulong prev = c.Count;
            ulong next = prev + (ulong)ticks;
            ulong max = c.Is32Bit ? 0x1_0000_0000ul : 0x1_0000ul;

            if (c.Target != 0 && prev < c.Target && next >= c.Target)
            {
                c.Mode |= 1u << 11; // Reached target
                if ((c.Mode & (1u << 4)) != 0)
                    _raiseIrq(c.IrqBit);
                if ((c.Mode & (1u << 3)) != 0) // Reset on target
                    next %= c.Target;
            }

            if (next >= max)
            {
                c.Mode |= 1u << 12; // Reached overflow
                if ((c.Mode & (1u << 5)) != 0)
                    _raiseIrq(c.IrqBit);
                next &= (max - 1);
            }

            c.Count = next;
        }
    }

    private static int GetClockShift(int idx, uint mode)
    {
        uint clk = (mode >> 8) & 3u;
        return idx switch
        {
            2 => (clk & 2) != 0 ? 3 : 0,
            4 or 5 => ((mode >> 13) & 3u) switch { 1 => 3, 2 => 4, 3 => 8, _ => 0 },
            _ => (clk & 1) != 0 ? -1 : 0 // HBlank approx or sysclk
        };
    }

    public uint Read32(uint paddr)
    {
        int idx = AddressToIndex(paddr);
        if (idx < 0) return 0;
        ref var c = ref _ch[idx];
        return (paddr & 0xFu) switch
        {
            0x0 => (uint)c.Count,
            0x4 => ReadModeAndClearFlags(ref c),
            0x8 => c.Target,
            _ => 0u
        };
    }

    public void Write32(uint paddr, uint value)
    {
        int idx = AddressToIndex(paddr);
        if (idx < 0) return;
        ref var c = ref _ch[idx];
        switch (paddr & 0xFu)
        {
            case 0x0:
                c.Count = c.Is32Bit ? value : (value & 0xFFFFu);
                c.SubCycles = 0;
                break;
            case 0x4:
                c.ClockShift = GetClockShift(idx, value);
                c.Mode = (value & ~0x1800u) | (1u << 10);
                c.Count = 0;
                c.SubCycles = 0;
                break;
            case 0x8:
                c.Target = c.Is32Bit ? value : (value & 0xFFFFu);
                break;
        }
    }

    private static uint ReadModeAndClearFlags(ref Channel c)
    {
        uint v = c.Mode;
        c.Mode &= ~0x1800u;
        return v;
    }

    private static int AddressToIndex(uint paddr)
    {
        if (paddr >= 0x1F80_1100u && paddr < 0x1F80_1130u)
            return (int)((paddr - 0x1F80_1100u) >> 4);
        if (paddr >= 0x1F80_1480u && paddr < 0x1F80_14B0u)
            return 3 + (int)((paddr - 0x1F80_1480u) >> 4);
        return -1;
    }
}
