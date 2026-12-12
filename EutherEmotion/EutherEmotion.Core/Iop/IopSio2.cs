namespace EutherEmotion.Core.Iop;

/// <summary>
/// PS2 IOP SIO2 Serial Controller (0x1F80_8200 .. 0x1F80_8280) with built-in
/// DualShock 2 (Port 0) protocol support for BIOS/OSDSYS and commercial games.
/// </summary>
public sealed class IopSio2
{
    private readonly Action<int> _raiseIrq;
    private readonly uint[] _send3 = new uint[16];
    private readonly uint[] _send1 = new uint[4];
    private readonly uint[] _send2 = new uint[4];
    private readonly Queue<byte> _fifoIn = new(256);
    private readonly Queue<byte> _fifoOut = new(256);

    private uint _ctrl;
    private bool _transferPending;
    private uint _recv1 = 0x1D100u;
    private uint _recv2 = 0x0000Fu;
    private uint _recv3;

    // DualShock 2 Port 0 state (active-low button bitmask: 1 = released, 0 = pressed)
    private ushort _buttons = 0xFFFF;
    private byte _rx = 0x80, _ry = 0x80, _lx = 0x80, _ly = 0x80;
    private bool _configMode;
    private bool _analogMode = true;

    private bool _pressureMode;

    public bool HasOutput => _fifoOut.Count > 0;
    public Action? OnTransferComplete { get; set; }
    public Action<string>? Log { get; set; }

    public IopSio2(Action<int> raiseIrq)
    {
        _raiseIrq = raiseIrq;
    }

    public void Reset()
    {
        Array.Clear(_send3);
        Array.Clear(_send1);
        Array.Clear(_send2);
        _fifoIn.Clear();
        _fifoOut.Clear();
        _ctrl = 0;
        _transferPending = false;
        _recv1 = 0x1D100u;
        _recv2 = 0x0000Fu;
        _recv3 = 0;
        _buttons = 0xFFFF;
        _rx = _ry = _lx = _ly = 0x80;
        _configMode = false;
        _analogMode = true;
        _pressureMode = false;
    }

    // Signed host axes, positive right/down. Preserve the exact DS2 centre and endpoints.
    public void SetPadSticks(short leftX, short leftY, short rightX, short rightY)
    {
        static byte ConvertAxis(short value) => (byte)((value - short.MinValue) >> 8);
        _lx = ConvertAxis(leftX);
        _ly = ConvertAxis(leftY);
        _rx = ConvertAxis(rightX);
        _ry = ConvertAxis(rightY);
    }

    /// <summary>
    /// Updates DualShock 2 Port 0 digital buttons (active-high bools, converted to PS2 active-low bitmask).
    /// Bit layout: 0=Select, 1=L3, 2=R3, 3=Start, 4=Up, 5=Right, 6=Down, 7=Left,
    ///             8=L2, 9=R2, 10=L1, 11=R1, 12=Triangle, 13=Circle, 14=Cross, 15=Square.
    /// </summary>
    public void SetPadButtons(
        bool select, bool start,
        bool up, bool right, bool down, bool left,
        bool l2, bool r2, bool l1, bool r1,
        bool triangle, bool circle, bool cross, bool square)
    {
        uint mask = 0xFFFFu;
        if (select) mask &= ~(1u << 0);
        if (start) mask &= ~(1u << 3);
        if (up) mask &= ~(1u << 4);
        if (right) mask &= ~(1u << 5);
        if (down) mask &= ~(1u << 6);
        if (left) mask &= ~(1u << 7);
        if (l2) mask &= ~(1u << 8);
        if (r2) mask &= ~(1u << 9);
        if (l1) mask &= ~(1u << 10);
        if (r1) mask &= ~(1u << 11);
        if (triangle) mask &= ~(1u << 12);
        if (circle) mask &= ~(1u << 13);
        if (cross) mask &= ~(1u << 14);
        if (square) mask &= ~(1u << 15);
        _buttons = (ushort)mask;
    }

    // Apply buttons absent from the shared emulator input interface after SetPadButtons.
    public void SetPadExtraButtons(bool l2, bool r2, bool l3, bool r3)
    {
        const int extras = (1 << 8) | (1 << 9) | (1 << 1) | (1 << 2);
        int pressed = (l2 ? 1 << 8 : 0) | (r2 ? 1 << 9 : 0)
                    | (l3 ? 1 << 1 : 0) | (r3 ? 1 << 2 : 0);
        _buttons = (ushort)((_buttons | extras) & ~pressed);
    }

    public uint Read32(uint paddr)
    {
        uint off = paddr & 0xFFu;
        if (off < 0x40) return _send3[off >> 2];
        if (off < 0x60)
        {
            int idx = (int)((off - 0x40) >> 3);
            return (off & 4) == 0 ? _send1[idx] : _send2[idx];
        }

        return off switch
        {
            0x64 => _fifoOut.Count > 0 ? _fifoOut.Dequeue() : 0xFFu,
            0x68 => _ctrl,
            0x6C => _recv1,
            0x70 => _recv2,
            0x74 => _recv3,
            _ => 0u
        };
    }

    public void Write32(uint paddr, uint value)
    {
        uint off = paddr & 0xFFu;
        if (off < 0x40) { _send3[off >> 2] = value; return; }
        if (off < 0x60)
        {
            int idx = (int)((off - 0x40) >> 3);
            if ((off & 4) == 0) _send1[idx] = value;
            else _send2[idx] = value;
            return;
        }

        switch (off)
        {
            case 0x60: // FIFO_IN
                _fifoIn.Enqueue((byte)value);
                break;
            case 0x68: // CTRL
                _ctrl = value & ~1u;
                if ((value & 1u) == 0 && (value & 0x0Cu) != 0)
                {
                    _fifoIn.Clear();
                    _fifoOut.Clear();
                    _transferPending = false;
                }
                if ((value & 1u) != 0) // Start transfer
                {
                    if (_fifoIn.Count > 0)
                    {
                        _transferPending = false;
                        ProcessTransfer();
                        OnTransferComplete?.Invoke();
                        _raiseIrq(17);
                    }
                    else
                    {
                        // Wait for SIO2in DMA (ch11) to fill FIFO_IN
                        _transferPending = true;
                    }
                }
                break;
        }
    }

    public void NotifyDmaInComplete()
    {
        if (_transferPending)
        {
            _transferPending = false;
            ProcessTransfer();
            OnTransferComplete?.Invoke();
            _raiseIrq(17);
        }
    }

    private void ProcessTransfer()
    {
        byte[] input = _fifoIn.ToArray();
        _fifoIn.Clear();
        _fifoOut.Clear();
        Log?.Invoke($"[SIO2] len={input.Length} port={_send3[0] & 3u} b0={(input.Length > 0 ? input[0] : 0):X2} b1={(input.Length > 1 ? input[1] : 0):X2} send3[0]=0x{_send3[0]:X8}");

        if (input.Length < 2)
        {
            _recv1 = 0x1D100u;
            _fifoOut.Enqueue(0xFF);
            return;
        }

        uint port = _send3[0] & 3u;
        byte deviceAddr = input[0];
        byte cmd = input[1];

        // Respond as DualShock 2 on Port 0 (device address 0x01)
        if (port == 0 && deviceAddr == 0x01)
        {
            _recv1 = 0x1100u; // Connected!
            byte modeId = _configMode ? (byte)0xF3 : _pressureMode ? (byte)0x79 : _analogMode ? (byte)0x73 : (byte)0x41;
            byte[] reply = new byte[input.Length];
            Array.Fill(reply, (byte)0xFF);
            reply[0] = 0xFF;
            if (reply.Length > 1) reply[1] = modeId;
            if (reply.Length > 2) reply[2] = 0x5A;

            switch (cmd)
            {
                case 0x41: // Query available buttons
                    if (reply.Length >= 9)
                    {
                        ReadOnlySpan<byte> capabilities = _analogMode
                            ? [0xFF, 0xFF, 3, 0, 0, 0x5A] : [0, 0, 0, 0, 0, 0];
                        capabilities.CopyTo(reply.AsSpan(3));
                    }
                    break;
                case 0x4F: // Select native pressure mode
                    if (input.Length >= 9 && _configMode)
                    {
                        _analogMode = (input[3] & 1) != 0;
                        _pressureMode = _analogMode && (input[3] & 2) != 0;
                        reply.AsSpan(3, 5).Clear();
                        reply[8] = 0x5A;
                    }
                    break;
                case 0x42: // Read Data
                    if (reply.Length > 3) reply[3] = (byte)(_buttons & 0xFF);
                    if (reply.Length > 4) reply[4] = (byte)(_buttons >> 8);
                    if (reply.Length > 5) reply[5] = _rx;
                    if (reply.Length > 6) reply[6] = _ry;
                    if (reply.Length > 7) reply[7] = _lx;
                    if (reply.Length > 8) reply[8] = _ly;
                    if (_pressureMode)
                    {
                        // Right, left, up, down, face buttons, L1/R1, L2/R2.
                        ReadOnlySpan<byte> bits = [5, 7, 4, 6, 12, 13, 14, 15, 10, 11, 8, 9];
                        for (int i = 0; i < bits.Length && i + 9 < reply.Length; i++)
                            reply[9 + i] = (_buttons & (1 << bits[i])) == 0 ? (byte)255 : (byte)0;
                    }
                    break;
                case 0x43: // Enter/Exit Config Mode
                    if (input.Length > 3) _configMode = input[3] != 0;
                    if (reply.Length > 3) reply[3] = (byte)(_buttons & 0xFF);
                    if (reply.Length > 4) reply[4] = (byte)(_buttons >> 8);
                    break;
                case 0x44: // Set Analog/Digital Mode
                    if (input.Length > 3)
                    {
                        _analogMode = input[3] != 0;
                        _pressureMode = false;
                        reply.AsSpan(3).Clear();
                    }
                    break;
                case 0x45: // Query Model
                    if (reply.Length >= 9)
                    {
                        reply[3] = 0x03; // DualShock 2
                        reply[4] = 0x02;
                        reply[5] = _analogMode ? (byte)0x01 : (byte)0x00;
                        reply[6] = 0x02;
                        reply[7] = 0x01;
                        reply[8] = 0x00;
                    }
                    break;
                case 0x40: // Set pressure configuration
                case 0x46: // Query actuator
                case 0x47: // Query combination
                case 0x4C: // Query mode table
                {
                    bool second = input.Length > 3 && input[3] == 1;
                    ReadOnlySpan<byte> data = cmd switch
                    {
                        0x40 => [0, 0, 2, 0, 0, 0x5A],
                        0x46 when second => [0, 0, 1, 1, 1, 0x14],
                        0x46 => [0, 0, 1, 2, 0, 0x0A],
                        0x47 => [0, 0, 2, 0, 1, 0],
                        _ when second => [0, 0, 0, 7, 0, 0],
                        _ => [0, 0, 0, 4, 0, 0]
                    };
                    if (reply.Length > 3)
                        data[..Math.Min(data.Length, reply.Length - 3)].CopyTo(reply.AsSpan(3));
                    break;
                }
                case 0x4D:
                    for (int i = 3; i < reply.Length; i++) reply[i] = 0x00;
                    break;
            }

            foreach (byte b in reply)
                _fifoOut.Enqueue(b);
        }
        else
        {
            _recv1 = 0x1D100u; // Not connected
            for (int i = 0; i < input.Length; i++)
                _fifoOut.Enqueue(0xFF);
        }
    }
}
