namespace EutherEmotion.Core.Hardware;

/// <summary>
/// Emotion Engine 4x 16-bit hardware timers (0x1000_0000, 0x1000_0800, 0x1000_1000, 0x1000_1800).
/// </summary>
public sealed class EeTimers
{
    private struct TimerChannel
    {
        public uint Count;
        public uint Mode;
        public uint Compare;
        public uint Hold;
        public long SubCycles;

        public bool Enabled => (Mode & (1u << 7)) != 0;
        public int ClockSelect => (int)(Mode & 3u);
        public bool ZeroReturn => (Mode & (1u << 6)) != 0;
        public bool CompareIrqEnable => (Mode & (1u << 8)) != 0;
        public bool OverflowIrqEnable => (Mode & (1u << 9)) != 0;
    }

    private readonly TimerChannel[] _channels = new TimerChannel[4];
    private readonly EeIntc _intc;

    public EeTimers(EeIntc intc)
    {
        _intc = intc;
    }

    public void Reset()
    {
        Array.Clear(_channels);
    }

    public void Step(long eeCycles)
    {
        // EE BUSCLK = EE_CLOCK / 2
        for (int i = 0; i < 4; i++)
        {
            ref var ch = ref _channels[i];
            if (!ch.Enabled) continue;

            int divider = ch.ClockSelect switch
            {
                0 => 2,      // BUSCLK (EE / 2)
                1 => 32,     // BUSCLK / 16 (EE / 32)
                2 => 512,    // BUSCLK / 256 (EE / 512)
                _ => 18752   // HBLNK (~15.7 kHz)
            };

            ch.SubCycles += eeCycles;
            long ticks = divider == 2 ? ch.SubCycles / 2 : ch.SubCycles / divider;
            if (ticks <= 0) continue;
            ch.SubCycles -= ticks * divider;

            uint prev = ch.Count;
            uint next = prev + (uint)ticks;

            // Compare match check
            if (ch.Compare != 0 && prev < ch.Compare && next >= ch.Compare)
            {
                ch.Mode |= 1u << 10; // EQUF
                if (ch.CompareIrqEnable)
                    _intc.Raise((EeIrq)((int)EeIrq.Timer0 + i));

                if (ch.ZeroReturn)
                    next %= ch.Compare;
            }

            // 16-bit overflow check
            if (next >= 0x10000u)
            {
                ch.Mode |= 1u << 11; // OVFF
                if (ch.OverflowIrqEnable)
                    _intc.Raise((EeIrq)((int)EeIrq.Timer0 + i));
                next &= 0xFFFFu;
            }

            ch.Count = next;
        }
    }

    public uint Read32(uint paddr)
    {
        int ch = (int)((paddr >> 11) & 3u);
        uint reg = paddr & 0x30u;
        return reg switch
        {
            0x00 => _channels[ch].Count & 0xFFFFu,
            0x10 => _channels[ch].Mode,
            0x20 => _channels[ch].Compare & 0xFFFFu,
            0x30 => ch < 2 ? _channels[ch].Hold & 0xFFFFu : 0u,
            _ => 0u
        };
    }

    public void Write32(uint paddr, uint value)
    {
        int ch = (int)((paddr >> 11) & 3u);
        uint reg = paddr & 0x30u;
        ref var c = ref _channels[ch];
        switch (reg)
        {
            case 0x00:
                c.Count = value & 0xFFFFu;
                c.SubCycles = 0;
                break;
            case 0x10:
                // Bits 10 (EQUF) and 11 (OVFF) are write-1-to-clear
                uint flags = c.Mode & 0xC00u;
                flags &= ~(value & 0xC00u);
                c.Mode = (value & 0x3FFu) | flags;
                break;
            case 0x20:
                c.Compare = value & 0xFFFFu;
                break;
            case 0x30:
                if (ch < 2) c.Hold = value & 0xFFFFu;
                break;
        }
    }
}
