using System.Runtime.Intrinsics;

namespace EutherEmotion.Core.Hardware;

/// <summary>
/// Subsystem Interface (SIF / SBUS) shared between EE (0x1000_F200) and IOP (0x1D00_0000).
/// </summary>
public sealed class SifController
{
    public uint MsCom { get; set; }
    public uint SmCom { get; set; }
    public uint MsFlg { get; set; }
    public uint SmFlg { get; set; }
    public uint Ctrl { get; set; }
    public uint Bd6 { get; set; }

    private readonly Queue<uint> _sif0Words = new(64); // IOP -> EE
    private readonly Queue<uint> _sif1Words = new(64); // EE -> IOP

    public int Sif0WordCount => _sif0Words.Count;
    public int Sif1WordCount => _sif1Words.Count;

    public void Reset()
    {
        MsCom = 0;
        SmCom = 0;
        MsFlg = 0;
        SmFlg = 0;
        Ctrl = 0;
        Bd6 = 0;
        _sif0Words.Clear();
        _sif1Words.Clear();
    }

    public void PushSif0Word(uint word) => _sif0Words.Enqueue(word);

    public Vector128<uint>? TryPopSif0Qword()
    {
        if (_sif0Words.Count < 4) return null;
        return Vector128.Create(
            _sif0Words.Dequeue(),
            _sif0Words.Dequeue(),
            _sif0Words.Dequeue(),
            _sif0Words.Dequeue());
    }

    public void PushSif1Qword(Vector128<uint> q)
    {
        _sif1Words.Enqueue(q.GetElement(0));
        _sif1Words.Enqueue(q.GetElement(1));
        _sif1Words.Enqueue(q.GetElement(2));
        _sif1Words.Enqueue(q.GetElement(3));
    }

    public bool TryPopSif1Word(out uint word) => _sif1Words.TryDequeue(out word);

    // EE side (0x1000_F200 .. 0x1000_F260)
    public uint EeRead32(uint paddr) => (paddr & 0xFFu) switch
    {
        0x00 => MsCom,
        0x10 => SmCom,
        0x20 => MsFlg,
        0x30 => SmFlg,
        0x40 => Ctrl,
        0x60 => Bd6,
        _ => 0u
    };

    public void EeWrite32(uint paddr, uint value)
    {
        switch (paddr & 0xFFu)
        {
            case 0x00: MsCom = value; break;
            case 0x10: SmCom = value; break;
            case 0x20: MsFlg |= value; break;
            case 0x30: SmFlg &= ~value; break;
            case 0x40:
                if ((value & 0x100u) == 0)
                    Ctrl &= ~0x100u;
                else
                    Ctrl |= 0x100u;
                break;
            case 0x60: Bd6 = value; break;
        }
    }

    // IOP side (0x1D00_0000 .. 0x1D00_0060)
    public uint IopRead32(uint paddr) => (paddr & 0xFFu) switch
    {
        0x00 => MsCom,
        0x10 => SmCom,
        0x20 => MsFlg,
        0x30 => SmFlg,
        0x40 => Ctrl | 0xF000_0002u,
        0x60 => Bd6,
        _ => 0u
    };

    public void IopWrite32(uint paddr, uint value)
    {
        switch (paddr & 0xFFu)
        {
            case 0x00: MsCom = value; break;
            case 0x10: SmCom = value; break;
            case 0x20: MsFlg &= ~value; break;
            case 0x30: SmFlg |= value; break;
            case 0x40:
                uint tmp = value & 0xF0u;
                if ((value & 0xA0u) != 0)
                {
                    Ctrl &= ~0xF000u;
                    Ctrl |= 0x2000u;
                }
                if ((Ctrl & tmp) != 0)
                    Ctrl &= ~tmp;
                else
                    Ctrl |= tmp;
                break;
            case 0x60: Bd6 = value; break;
        }
    }
}
