using System.Buffers.Binary;
using System.Runtime.Intrinsics;

namespace EutherEmotion.Core.Hardware;

// IPU input path. Two internal quadwords precede the eight-entry input FIFO.
internal sealed class Ipu
{
    private readonly byte[] _data = new byte[160];
    private readonly byte[][] _matrix = { new byte[64], new byte[64] };
    private readonly byte[] _palette = new byte[32];
    internal uint Thresholds { get; private set; }
    private int _count, _bit;
    private uint _control, _command, _result;
    private bool _busy;
    internal Action? Interrupt;
    internal Action? Refill;
    internal bool Full => _count == 10;
    private uint Ifc => (uint)Math.Max(0, _count - 2);
    private int Available => _count * 128 - _bit;

    internal void Reset()
    {
        _count = _bit = 0;
        _control = _command = _result = 0;
        _busy = false;
        Thresholds = 0;
        Array.Clear(_palette);
        foreach (var matrix in _matrix) Array.Clear(matrix);
    }

    private uint Peek()
    {
        if (Available < 32) return 0;
        int offset = _bit >> 3;
        int shift = _bit & 7;
        uint word = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(offset));
        return shift == 0 ? word : (word << shift) | ((uint)_data[offset + 4] >> (8 - shift));
    }

    internal uint Read(uint address) => (address & 0x3f) switch
    {
        0 => _result,
        4 => _busy ? 0x80000000u : 0,
        0x10 => _control | Ifc | (_busy ? 0x80000000u : 0),
        0x20 => (uint)_bit | (Ifc << 8) | ((uint)Math.Min(2, _count) << 16),
        0x30 => Peek(),
        0x34 => Available < 32 ? 0x80000000u : 0,
        _ => 0
    };

    internal void Push(Vector128<uint> value)
    {
        if (Full) return;
        value.AsByte().CopyTo(_data.AsSpan(_count++ * 16));
        if (_busy) Process();
        else if (_command == 0) _result = Peek();
    }

    internal void Write(uint address, uint value)
    {
        if ((address & 0x3f) == 0x10)
        {
            if ((value & 0x40000000) != 0)
            {
                bool interrupted = _busy;
                Reset();
                if (interrupted) Interrupt?.Invoke();
            }
            _control = (_control & 0xc000) | (value & 0x07f30000);
            return;
        }
        if ((address & 0x3f) != 0 || _busy) return;
        _command = value;
        _control &= ~0xc000u;
        _busy = true;
        Process();
        Refill?.Invoke();
    }

    private void Process()
    {
        int skip = (int)(_command & 63);
        switch (_command >> 28)
        {
            case 0: // BCLR
                _count = 0;
                _bit = (int)(_command & 127);
                _result = 0;
                break;
            case 4: // FDEC skips FB bits and previews the next 32 without consuming them.
                if (Available < skip + 32) return;
                Advance(skip);
                _result = Peek();
                break;
            case 6: // SETVQ
                if (Available < 256) return;
                ReadTable(_palette);
                break;
            case 9: // SETTH
                Thresholds = _command & 0x01ff01ff;
                break;
            case 5: // SETIQ
                if (Available < skip + 512) return;
                Advance(skip);
                ReadTable(_matrix[(_command >> 27) & 1]);
                break;
            default:
                // Report a decode error instead of leaving the EE polling for output.
                _control |= 1u << 14;
                _result = 0;
                break;
        }
        _busy = false;
        Interrupt?.Invoke();
    }

    private void ReadTable(Span<byte> table)
    {
        foreach (ref byte entry in table)
        {
            int offset = _bit >> 3;
            int shift = _bit & 7;
            entry = shift == 0 ? _data[offset]
                : (byte)((_data[offset] << shift) | (_data[offset + 1] >> (8 - shift)));
            Advance(8);
        }
    }

    private void Advance(int bits)
    {
        _bit += bits;
        if (_bit < 128) return;
        _bit -= 128;
        Array.Copy(_data, 16, _data, 0, --_count * 16);
    }
}
