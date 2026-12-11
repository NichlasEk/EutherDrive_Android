using System.Runtime.Intrinsics;
using EutherEmotion.Core.Video;

namespace EutherEmotion.Core.Hardware;

/// <summary>
/// Vector Interface (VIF0 @ 0x1000_3800 / FIFO 0x1000_4000, VIF1 @ 0x1000_3C00 / FIFO 0x1000_5000).
/// Parses VIFcodes, handles MPG (VU microcode upload), UNPACK (VU data upload), and DIRECT/DIRECTHL (GIF PATH2).
/// </summary>
public sealed unsafe class VifUnit
{
    private readonly int _id; // 0 = VIF0, 1 = VIF1
    private readonly byte* _vuCode;
    private readonly int _vuCodeMask;
    private readonly byte* _vuData;
    private readonly int _vuDataMask;
    private readonly GifController? _gif; // PATH2 (VIF1 only)
    public Action<uint, uint, uint>? OnMscal { get; set; }
    public Action<string>? Log { get; set; }

    public uint Stat { get; private set; }
    public uint Err { get; private set; }
    public uint Mark { get; private set; }
    public uint Cycle { get; private set; }
    public uint Mode { get; private set; }
    public uint Mask { get; private set; }
    public uint Code { get; private set; }
    public uint Itops { get; private set; }
    public uint Base { get; private set; }
    public uint Ofst { get; private set; }
    public uint Top { get; private set; }
    public string DebugState => $"state={_state} rem={_wordsRemaining} code=0x{Code:X8} words={TotalWords}";
    public long TotalWords { get; private set; }
    public uint Itop { get; private set; }
    public uint Tops { get; private set; }
    public readonly uint[] Row = new uint[4];
    public readonly uint[] Col = new uint[4];

    // Multi-word VIFcode state machine
    private enum State { Command, StMask, StRow, StCol, Mpg, Direct, Unpack }
    private State _state = State.Command;
    private int _wordsRemaining;
    private int _subIndex;
    private uint _mpgAddr;
    private uint _directBuf0, _directBuf1, _directBuf2;
    private uint _unpackAddr;
    private int _unpackVn;
    private int _unpackVl;
    private readonly uint[] _vector = new uint[4];
    private int _vectorsLeft, _component, _cycleIndex, _cl, _wl;

    public VifUnit(int id, byte* vuCode, int vuCodeSize, byte* vuData, int vuDataSize, GifController? gif)
    {
        _id = id;
        _vuCode = vuCode;
        _vuCodeMask = vuCodeSize - 1;
        _vuData = vuData;
        _vuDataMask = vuDataSize - 1;
        _gif = gif;
    }

    public void Reset()
    {
        Stat = 0;
        Err = 0;
        Mark = 0;
        Cycle = 0;
        Mode = 0;
        Mask = 0;
        Code = 0;
        Itops = 0;
        Base = 0;
        Ofst = 0;
        Top = 0;
        Itop = 0;
        Tops = 0;
        Array.Clear(Row);
        Array.Clear(Col);
        _state = State.Command;
        _wordsRemaining = 0;
        _subIndex = 0;
    }

    public uint Read32(uint paddr) => (paddr & 0xFFu) switch
    {
        0x00 => Stat,
        0x20 => Err,
        0x30 => Mark,
        0x40 => Cycle,
        0x50 => Mode,
        0x60 => (uint)_wordsRemaining,
        0x70 => Mask,
        0x80 => Code,
        0x90 => Itops,
        0xA0 => _id == 1 ? Base : 0u,
        0xB0 => _id == 1 ? Ofst : 0u,
        0xC0 => _id == 1 ? Tops : 0u,
        0xD0 => Itop,
        0xE0 => _id == 1 ? Top : 0u,
        _ => 0u
    };

    public void Write32(uint paddr, uint value)
    {
        switch (paddr & 0xFFu)
        {
            case 0x10: // FBRST
                if ((value & 1u) != 0) Reset();
                break;
            case 0x20: Err = value; break;
            case 0x30: Mark = value; break;
        }
    }

    public void WriteQword(Vector128<uint> q)
    {
        WriteFifoWord(q.GetElement(0));
        WriteFifoWord(q.GetElement(1));
        WriteFifoWord(q.GetElement(2));
        WriteFifoWord(q.GetElement(3));
    }

    public void WriteFifoWord(uint word)
    {
        TotalWords++;
        switch (_state)
        {
            case State.Command:
                ProcessCommand(word);
                break;

            case State.StMask:
                Mask = word;
                _state = State.Command;
                break;

            case State.StRow:
                Row[_subIndex++] = word;
                if (_subIndex >= 4) _state = State.Command;
                break;

            case State.StCol:
                Col[_subIndex++] = word;
                if (_subIndex >= 4) _state = State.Command;
                break;

            case State.Mpg:
                *(uint*)(_vuCode + (_mpgAddr & (uint)_vuCodeMask)) = word;
                _mpgAddr += 4;
                if (--_wordsRemaining <= 0) _state = State.Command;
                break;

            case State.Direct:
                switch (_subIndex++)
                {
                    case 0: _directBuf0 = word; break;
                    case 1: _directBuf1 = word; break;
                    case 2: _directBuf2 = word; break;
                    case 3:
                        _gif?.WriteQword(Vector128.Create(_directBuf0, _directBuf1, _directBuf2, word));
                        _subIndex = 0;
                        break;
                }
                if (--_wordsRemaining <= 0) _state = State.Command;
                break;

            case State.Unpack:
                UnpackWord(word);
                if (--_wordsRemaining <= 0) _state = State.Command;
                break;
        }
    }

    private void UnpackWord(uint word)
    {
        int bits = _unpackVl == 3 ? 16 : 32 >> _unpackVl;
        for (int shift = 0; shift < 32 && _vectorsLeft > 0; shift += bits)
        {
            uint value = word >> shift;
            if (_unpackVl == 3) // V4-5 RGB5551
            {
                _vector[0] = (value & 31) << 3;
                _vector[1] = (value >> 2) & 248;
                _vector[2] = (value >> 7) & 248;
                _vector[3] = (value >> 8) & 128;
            }
            else
            {
                if (bits < 32)
                    value = (Code & 0x4000) != 0 ? value & ((1u << bits) - 1)
                        : (uint)((int)(value << (32 - bits)) >> (32 - bits));
                _vector[_component++] = value;
                if (_component < _unpackVn) continue;
                _component = 0;
                // Broadcast scalar and XY. Choose zero for undefined V3.W.
                if (_unpackVn == 1) _vector[1] = _vector[2] = _vector[3] = value;
                if (_unpackVn == 2) { _vector[2] = _vector[0]; _vector[3] = value; }
                if (_unpackVn == 3) _vector[3] = 0;
            }
            WriteVector(false);
            while (_vectorsLeft > 0 && _cycleIndex >= _cl)
                WriteVector(true);
        }
    }

    private void WriteVector(bool fill)
    {
        int column = Math.Min(3, _cycleIndex);
        uint mask = (Code & 0x10000000) != 0 ? Mask >> (column * 8) : 0;
        uint* dst = (uint*)(_vuData + (_unpackAddr & (uint)_vuDataMask));
        for (int lane = 0; lane < 4; lane++, mask >>= 2)
        {
            switch (mask & 3)
            {
                case 1: dst[lane] = Row[lane]; break;
                case 2: dst[lane] = Col[column]; break;
                case 3: break; // protected
                default:
                    uint data = fill ? Row[lane] : _vector[lane];
                    if (!fill && _unpackVl != 3)
                    {
                        if (Mode is 1 or 2) data += Row[lane];
                        if (Mode is 2 or 3) Row[lane] = data;
                    }
                    dst[lane] = data;
                    break;
            }
        }
        _vectorsLeft--;
        _unpackAddr += 16;
        if (++_cycleIndex == _wl)
        {
            _cycleIndex = 0;
            if (_cl > _wl) _unpackAddr += (uint)(_cl - _wl) * 16;
        }
    }

    private void ProcessCommand(uint word)
    {
        Code = word;
        uint cmd = (word >> 24) & 0x7Fu;
        uint num = (word >> 16) & 0xFFu;
        uint imm = word & 0xFFFFu;
        if (cmd != 0)
            Log?.Invoke($"[VIF{_id}] cmd=0x{cmd:X2} num=0x{num:X2} imm=0x{imm:X4} raw=0x{word:X8}");

        if ((cmd & 0x60u) == 0x60u) // UNPACK
        {
            _unpackVn = (int)((cmd >> 2) & 3u) + 1;
            _unpackVl = (int)(cmd & 3u);
            int count = num == 0 ? 256 : (int)num;
            _component = _cycleIndex = 0;
            _vectorsLeft = count;
            _cl = (int)(Cycle & 255);
            _wl = (int)((Cycle >> 8) & 255);
            if (_wl == 0) _wl = 256;
            if (_cl == 0) _cl = 256;
            int inputs = _wl <= _cl ? count : count / _wl * _cl + Math.Min(count % _wl, _cl);
            int totalBits = inputs * (_unpackVl == 3 ? 16 : _unpackVn * (32 >> _unpackVl));
            _wordsRemaining = (totalBits + 31) / 32;
            _unpackAddr = (imm & 0x3FFu) * 16u;
            if ((imm & 0x8000u) != 0 && _id == 1)
                _unpackAddr += Tops * 16u;
            if (_wordsRemaining > 0)
                _state = State.Unpack;
            return;
        }

        switch (cmd)
        {
            case 0x00: break; // NOP
            case 0x01: Cycle = imm; break; // STCYCL
            case 0x02: Ofst = imm & 0x3FFu; Tops = Base; break; // OFFSET
            case 0x03: Base = imm & 0x3FFu; break; // BASE
            case 0x04: Itops = imm & 0x3FFu; break; // ITOP
            case 0x05: Mode = imm & 3u; break; // STMOD
            case 0x06: break; // MSKPATH3
            case 0x07: Mark = imm; break; // MARK
            case 0x10: // FLUSHE
            case 0x11: // FLUSH
            case 0x13: // FLUSHA
                break;
            case 0x14: // MSCAL
            case 0x15: // MSCALF
            case 0x17: // MSCNT
                Itop = Itops;
                if (_id == 1)
                {
                    Top = Tops;
                    Tops = Tops == Base ? Base + Ofst : Base;
                    OnMscal?.Invoke(cmd == 0x17 ? 0xFFFF_FFFFu : imm, Top, Itop);
                }
                break;
            case 0x20: _state = State.StMask; break;
            case 0x30: _state = State.StRow; _subIndex = 0; break;
            case 0x31: _state = State.StCol; _subIndex = 0; break;
            case 0x4A: // MPG (upload num 64-bit instructions to VU code mem)
            {
                int qCount = num == 0 ? 256 : (int)num;
                _mpgAddr = (imm & 0xFFFFu) * 8u;
                _wordsRemaining = qCount * 2;
                _state = State.Mpg;
                break;
            }
            case 0x50: // DIRECT
            case 0x51: // DIRECTHL
            {
                int qwc = imm == 0 ? 65536 : (int)imm;
                _wordsRemaining = qwc * 4;
                _subIndex = 0;
                _state = State.Direct;
                break;
            }
        }
    }
}
