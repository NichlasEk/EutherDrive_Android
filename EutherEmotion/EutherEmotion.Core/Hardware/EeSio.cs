namespace EutherEmotion.Core.Hardware;

/// <summary>
/// Emotion Engine Serial I/O (0x1000_F100 .. 0x1000_F1FF).
/// The PS2 BIOS writes its kernel boot log as ASCII bytes to TXFIFO (0x1000_F180).
/// </summary>
public sealed class EeSio
{
    public uint Lcr { get; private set; }
    public uint Lsr { get; private set; }
    public uint Ier { get; private set; }
    public uint Isr { get; private set; }
    public uint Fcr { get; private set; }
    public uint Bgr { get; private set; }

    public Action<char>? OnTxChar { get; set; }

    public void Reset()
    {
        Lcr = 0;
        Lsr = 0;
        Ier = 0;
        Isr = 0;
        Fcr = 0;
        Bgr = 0;
    }

    public uint Read32(uint paddr) => (paddr & 0xFFu) switch
    {
        0x00 => Lcr,
        0x10 => Lsr,
        0x20 => Ier,
        0x30 => Isr, // Bit 15 = TX FIFO full (0 = ready)
        0x40 => Fcr,
        0x50 => Bgr,
        _ => 0
    };

    public void Write32(uint paddr, uint value)
    {
        switch (paddr & 0xFFu)
        {
            case 0x00: Lcr = value; break;
            case 0x10: Lsr = value; break;
            case 0x20: Ier = value; break;
            case 0x30: Isr &= ~value; break;
            case 0x40: Fcr = value; break;
            case 0x50: Bgr = value; break;
            case 0x80: // TXFIFO
                OnTxChar?.Invoke((char)(value & 0xFFu));
                break;
        }
    }
}
