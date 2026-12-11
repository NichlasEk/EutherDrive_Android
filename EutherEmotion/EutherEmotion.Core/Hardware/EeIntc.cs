namespace EutherEmotion.Core.Hardware;

public enum EeIrq : int
{
    Gs = 0,
    Sbus = 1,
    VBlankStart = 2,
    VBlankEnd = 3,
    Vif0 = 4,
    Vif1 = 5,
    Vu0 = 6,
    Vu1 = 7,
    Ipu = 8,
    Timer0 = 9,
    Timer1 = 10,
    Timer2 = 11,
    Timer3 = 12,
    Sfifo = 13,
    Vu0Watchdog = 14
}

/// <summary>
/// Emotion Engine Interrupt Controller (INTC_STAT 0x1000_F000, INTC_MASK 0x1000_F010).
/// </summary>
public sealed class EeIntc
{
    public uint Stat { get; set; }
    public uint Mask { get; set; }

    public bool IsInterruptPending => (Stat & Mask) != 0;

    public void Reset()
    {
        Stat = 0;
        Mask = 0;
    }

    public void Raise(EeIrq irq)
    {
        Stat |= 1u << (int)irq;
    }

    public uint ReadStat() => Stat;
    public uint ReadMask() => Mask;

    public void WriteStat(uint value)
    {
        // Writing 1 clears the corresponding interrupt bit
        Stat &= ~value;
    }

    public void WriteMask(uint value)
    {
        // Writing 1 toggles the corresponding mask bit
        Mask ^= value;
    }
}
