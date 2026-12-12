using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace EutherEmotion.Core.Video;

/// <summary>
/// Software Graphics Synthesizer (GS) backend with 4 MB VRAM,
/// host-to-local transfers (HWREG), 2D/3D primitive rasterization (Points, Lines,
/// Triangles, Sprites), and BGRA32 scanout for EutherDrive.
/// </summary>
public sealed partial class SoftwareGsRenderer : IGsRenderer
{
    public const int VramSize = 4 * 1024 * 1024;
    public const int DefaultWidth = 640;
    public const int DefaultHeight = 448;

    private readonly byte[] _vram = new byte[VramSize];
    private readonly byte[] _frameBuffer = new byte[DefaultWidth * DefaultHeight * 4];

    // Privileged registers
    public ulong Pmode { get; private set; }
    public ulong Smode2 { get; private set; }
    public ulong DispFb1 { get; private set; }
    public ulong Display1 { get; private set; }
    public ulong DispFb2 { get; private set; }
    public ulong Display2 { get; private set; }
    public ulong BgColor { get; private set; }
    public ulong Csr { get; private set; }
    public ulong Imr { get; private set; }
    public ulong BusDir { get; private set; }
    public ulong SigLblId { get; private set; }

    // Internal GS drawing state (contexts 0 & 1)
    private uint _primRegister, _primMode;
    private bool _usePrimAttributes = true;
    private uint EffectivePrim => _usePrimAttributes ? _primRegister : (_primRegister & 7) | _primMode;
    private byte _curR, _curG, _curB, _curA;
    private int _curU, _curV; // 12.4 fixed-point UV
    private float _curS, _curT, _curQ = 1.0f;

    private readonly uint[] _fbBase = new uint[2];
    private readonly int[] _fbWidth = [640, 640];
    private readonly uint[] _fbPsm = new uint[2];
    private readonly uint[] _fbMask = new uint[2];
    private readonly uint[] _texBase = new uint[2];
    // Retain edge clamping until the guest configures CLAMP for each context.
    private readonly ulong[] _clamp = [5, 5];
    private readonly int[] _texWidth = [64, 64];
    private readonly int[] _texHeight = [64, 64];
    private readonly int[] _texBufWidth = [64, 64];
    private readonly uint[] _texPsm = new uint[2];
    private readonly uint[] _texTfx = new uint[2];
    private readonly uint[] _texTcc = new uint[2];
    private readonly uint[] _texCbp = new uint[2];
    private readonly uint[] _texCpsm = new uint[2];
    private readonly uint[] _texCsm = new uint[2];
    private readonly uint[] _texCsa = new uint[2];
    private readonly uint[] _clutCache = new uint[256];
    private readonly uint[] _indexedClut = new uint[256];
    private int _indexedClutKey = -1;
    private readonly ulong[] _alphaReg = [0x44, 0x44];
    private readonly ulong[] _testReg = new ulong[2];
    private readonly uint[] _zbufBase = new uint[2];
    private readonly bool[] _zbufMask = new bool[2];
    private readonly int[] _xyOffX = new int[2];     // 12.4 fixed point
    private readonly int[] _xyOffY = new int[2];
    private readonly int[] _scax0 = [0, 0];
    private readonly int[] _scax1 = [639, 639];
    private readonly int[] _scay0 = [0, 0];
    private readonly int[] _scay1 = [447, 447];

    // Vertex queue (up to 3 vertices for triangles/strips)
    private struct Vertex
    {
        public int X, Y;
        public uint Z;
        public int U, V;
        public float S, T, Q;
        public byte R, G, B, A;
    }

    public Action? OnGsIrq { get; set; }

    private readonly Vertex[] _vQueue = new Vertex[3];
    private int _vCount;

    // Host-to-local transfer state (BITBLTBUF / TRXPOS / TRXREG / TRXDIR / HWREG)
    private uint _dbp;   // Destination base pointer (in 64-word blocks -> *256 bytes)
    private int _dbw;    // Destination buffer width (in pixels)
    private uint _dpsm;
    private int _dsax, _dsay;
    private int _rrw, _rrh;
    private int _trxX, _trxY;
    private bool _trxActive;
    private uint _pendingRgb;
    private int _pendingBits;
    private readonly uint[] _zFormat = [0x30, 0x30];

    private readonly Triangle[]? _triangles;
    private int _triangleCount, _top, _bottom, _right, _estimatedPixels, _drawContext;
    private bool _batchBlends;
    private readonly uint[] _palette8 = new uint[256];
    private bool _usePalette8;
    private readonly record struct Triangle(Vertex A, Vertex B, Vertex C,
        int Left, int Right, int Top, int Bottom, long Area, bool Flip, bool Blend);

    private GsCommandQueue? _queue;
    private long _primitivesDrawn, _parallelBatches;

    public SoftwareGsRenderer() { }

    public SoftwareGsRenderer(bool threaded)
    {
        if (threaded && Environment.ProcessorCount >= 4) _triangles = new Triangle[512];
        if (threaded) _queue = new GsCommandQueue(ApplyQueuedRegister, FinishTriangles);
    }

    public void Flush() => _queue?.Flush();

    public long PrimitivesDrawn { get { Flush(); return _primitivesDrawn; } }
    public long ParallelBatchCount { get { Flush(); return _parallelBatches; } }
    public long SignalCount { get; private set; }
    public long FinishCount { get; private set; }
    public Span<byte> Vram { get { Flush(); return _vram; } }

    public void Reset()
    {
        Flush();
        Array.Clear(_vram);
        Array.Clear(_frameBuffer);
        Pmode = 0;
        Smode2 = 0;
        DispFb1 = 0;
        Display1 = 0;
        DispFb2 = 0;
        Display2 = 0;
        BgColor = 0;
        Csr = 0x551B_4000u;
        Imr = 0x0000_7F00u;
        BusDir = 0;
        SigLblId = 0;

        _primRegister = _primMode = 0;
        _usePrimAttributes = true;
        _curS = _curT = 0;
        _curQ = 1;
        _curR = _curG = _curB = _curA = 0x80;
        _fbBase[0] = _fbBase[1] = 0;
        _fbWidth[0] = _fbWidth[1] = 640;
        _fbPsm[0] = _fbPsm[1] = 0;
        _fbMask[0] = _fbMask[1] = 0;
        _alphaReg[0] = _alphaReg[1] = 0x44; // Default (Cs - Cd) * As + Cd
        _testReg[0] = _testReg[1] = 0;
        _zFormat[0] = _zFormat[1] = 0x30;
        _zbufBase[0] = _zbufBase[1] = 0;
        _zbufMask[0] = _zbufMask[1] = true; // Disabled until ZBUF is configured
        _clamp[0] = _clamp[1] = 5;
        Array.Clear(_clutCache);
        _indexedClutKey = -1;
        _xyOffX[0] = _xyOffX[1] = 0;
        _xyOffY[0] = _xyOffY[1] = 0;
        _scax0[0] = _scax0[1] = 0;
        _scax1[0] = _scax1[1] = 639;
        _scay0[0] = _scay0[1] = 0;
        _scay1[0] = _scay1[1] = 447;
        _vCount = 0;
        _trxActive = false;
        _primitivesDrawn = _parallelBatches = _gpuBatches = 0;
        _gpu?.Reset();
        SignalCount = 0;
        FinishCount = 0;
    }

    public void OnVBlank()
    {
        _queue?.Publish();
        // Set VSINT (bit 3) and toggle FIELD (bit 13) so sceGsSyncV() sees VSync & alternating fields!
        Csr = (Csr | (1ul << 3)) ^ (1ul << 13);
        if ((Imr & (1ul << 11)) == 0)
            OnGsIrq?.Invoke();
    }

    private void CheckPendingGsIrq()
    {
        // CSR bits 0..4 (SIGNAL, FINISH, HSINT, VSINT, EDWINT) vs IMR mask bits 8..12 (0 = unmasked)
        ulong active = (Csr & 0x1Ful) & (~(Imr >> 8) & 0x1Ful);
        if (active != 0)
            OnGsIrq?.Invoke();
    }

    public ulong ReadPrivilegedRegister(uint paddr) => paddr switch
    {
        0x1200_0000 => Pmode,
        0x1200_0020 => Smode2,
        0x1200_0070 => DispFb1,
        0x1200_0080 => Display1,
        0x1200_0090 => DispFb2,
        0x1200_00A0 => Display2,
        0x1200_00E0 => BgColor,
        0x1200_1000 => Csr,
        0x1200_1010 => Imr,
        0x1200_1040 => BusDir,
        0x1200_1080 => SigLblId,
        _ => 0
    };

    public void WritePrivilegedRegister(uint paddr, ulong value)
    {
        switch (paddr)
        {
            case 0x1200_0000: Pmode = value; break;
            case 0x1200_0020: Smode2 = value; break;
            case 0x1200_0070: DispFb1 = value; break;
            case 0x1200_0080: Display1 = value; break;
            case 0x1200_0090: DispFb2 = value; break;
            case 0x1200_00A0: Display2 = value; break;
            case 0x1200_00E0: BgColor = value; break;
            case 0x1200_1000:
                Csr &= ~(value & 0x1Ful);
                if ((value & (1ul << 9)) != 0)
                    Reset();
                break;
            case 0x1200_1010:
                Imr = value;
                CheckPendingGsIrq();
                break;
            case 0x1200_1040: BusDir = value; break;
            case 0x1200_1080: SigLblId = value; break;
        }
    }

    public void WriteInternalRegister(byte reg, ulong value)
    {
        // SIGNAL, FINISH and LABEL affect EE-visible registers and IRQs
        // synchronously. All VRAM accesses stay ordered on the GS worker.
        if (_queue != null && reg is not (0x60 or 0x61 or 0x62))
            _queue.Add(reg, value);
        else
            ApplyRegister(reg, value);
    }

    private void ApplyQueuedRegister(byte reg, ulong value)
    {
        // ABE travels with the triangle. An ALPHA write can only affect
        // earlier triangles if at least one of them uses blending.
        if (_triangleCount != 0 && reg is not (1 or 2 or 3 or 4 or 5 or 0xC or 0xD))
        {
            bool compatible = reg switch
            {
                0 => ((value ^ _primRegister) & 0x7BF) == 0,
                0x1B => _usePrimAttributes || ((value ^ _primMode) & 0x7B8) == 0,
                0x42 or 0x43 => !_batchBlends || reg - 0x42 != _drawContext || value == _alphaReg[_drawContext],
                _ => false
            };
            if (!compatible) FinishTriangles();
        }
        ApplyRegister(reg, value);
    }

    private void ApplyRegister(byte reg, ulong value)
    {
        switch (reg)
        {
            case 0x00: // PRIM
                _primRegister = (uint)(value & 0x7FFu);
                _vCount = 0;
                break;

            case 0x1A: // PRMODECONT.AC selects the attribute source
                _usePrimAttributes = (value & 1) != 0;
                break;
            case 0x1B: // PRMODE leaves the primitive topology in PRIM
                _primMode = (uint)value & 0x7F8;
                break;
            case 0x01: // RGBAQ
                _curR = (byte)(value & 0xFFu);
                _curG = (byte)((value >> 8) & 0xFFu);
                _curB = (byte)((value >> 16) & 0xFFu);
                _curA = (byte)((value >> 24) & 0xFFu);
                uint qBits = (uint)(value >> 32);
                _curQ = qBits == 0 ? 1f : BitConverter.UInt32BitsToSingle(qBits);
                break;

            case 0x02: // ST (2x float32)
                _curS = BitConverter.UInt32BitsToSingle((uint)value);
                _curT = BitConverter.UInt32BitsToSingle((uint)(value >> 32));
                break;

            case 0x03: // UV (14-bit 10.4 fixed point)
                _curU = (int)(value & 0x3FFFu);
                _curV = (int)((value >> 16) & 0x3FFFu);
                break;

            case 0x08: // CLAMP_1
            case 0x09: // CLAMP_2
                _clamp[reg - 0x08] = value;
                break;
            case 0x06: // TEX0_1
            case 0x07: // TEX0_2
            {
                int ctx = reg - 0x06;
                _texBase[ctx] = (uint)(value & 0x3FFFu) * 256u;
                _texBufWidth[ctx] = Math.Max(64, (int)((value >> 14) & 0x3Fu) * 64);
                _texPsm[ctx] = (uint)((value >> 20) & 0x3Fu);
                int tw = (int)((value >> 26) & 0xFu);
                int th = (int)((value >> 30) & 0xFu);
                _texWidth[ctx] = 1 << Math.Min(tw, 10);
                _texHeight[ctx] = 1 << Math.Min(th, 10);
                _texTcc[ctx] = (uint)((value >> 34) & 1u);
                _texTfx[ctx] = (uint)((value >> 35) & 3u);
                _texCbp[ctx] = (uint)((value >> 37) & 0x3FFFu) * 256u;
                _texCpsm[ctx] = (uint)((value >> 51) & 0xFu);
                _texCsm[ctx] = (uint)((value >> 55) & 1u);
                _texCsa[ctx] = (uint)((value >> 56) & 0x1Fu);
                uint cld = (uint)((value >> 61) & 7u);
                if (cld != 0)
                    LoadClut(ctx);
                break;
            }

            case 0x42: // ALPHA_1
            case 0x43: // ALPHA_2
                _alphaReg[reg - 0x42] = value;
                break;

            case 0x47: // TEST_1
            case 0x48: // TEST_2
                _testReg[reg - 0x47] = value;
                break;

            case 0x4E: // ZBUF_1
            case 0x4F: // ZBUF_2
            {
                int ctx = reg - 0x4E;
                _zFormat[ctx] = 0x30 | (uint)((value >> 24) & 0xF);
                _zbufBase[ctx] = (uint)(value & 0x1FFu) * 8192u;
                _zbufMask[ctx] = ((value >> 32) & 1ul) != 0;
                break;
            }

            case 0x60: // SIGNAL (bits 0..31 = ID, bits 32..63 = IDMSK)
            {
                uint id = (uint)value;
                uint mask = (uint)(value >> 32);
                uint curId = (uint)SigLblId;
                uint newId = (curId & ~mask) | (id & mask);
                SigLblId = (SigLblId & 0xFFFF_FFFF_0000_0000ul) | newId;
                Csr |= 1ul << 0;
                SignalCount++;
                if ((Imr & (1ul << 8)) == 0) OnGsIrq?.Invoke();
                break;
            }

            case 0x61: // FINISH
                Csr |= 1ul << 1;
                FinishCount++;
                if ((Imr & (1ul << 9)) == 0) OnGsIrq?.Invoke();
                break;

            case 0x62: // LABEL (bits 0..31 = ID, bits 32..63 = IDMSK)
            {
                uint id = (uint)value;
                uint mask = (uint)(value >> 32);
                uint curLbl = (uint)(SigLblId >> 32);
                uint newLbl = (curLbl & ~mask) | (id & mask);
                SigLblId = (SigLblId & 0x0000_0000_FFFF_FFFFul) | ((ulong)newLbl << 32);
                break;
            }

            case 0x04: // XYZF2
                value &= 0x00FFFFFFFFFFFFFFul; // F is separate from the 24-bit depth.
                goto case 0x05;
            case 0x05: // XYZ2
                PushVertex(value, kick: true);
                break;

            case 0x0C: // XYZF3 (no kick)
                value &= 0x00FFFFFFFFFFFFFFul;
                goto case 0x0D;
            case 0x0D: // XYZ3 (no kick)
                PushVertex(value, kick: false);
                break;

            case 0x18: // XYOFFSET_1
            case 0x19: // XYOFFSET_2
            {
                int ctx = reg - 0x18;
                _xyOffX[ctx] = (int)(value & 0xFFFFu);
                _xyOffY[ctx] = (int)((value >> 32) & 0xFFFFu);
                break;
            }

            case 0x40: // SCISSOR_1
            case 0x41: // SCISSOR_2
            {
                int ctx = reg - 0x40;
                _scax0[ctx] = (int)(value & 0x7FFu);
                _scax1[ctx] = (int)((value >> 16) & 0x7FFu);
                _scay0[ctx] = (int)((value >> 32) & 0x7FFu);
                _scay1[ctx] = (int)((value >> 48) & 0x7FFu);
                break;
            }

            case 0x4C: // FRAME_1
            case 0x4D: // FRAME_2
            {
                int ctx = reg - 0x4C;
                _fbBase[ctx] = (uint)(value & 0x1FFu) * 8192u;
                int fbw = (int)((value >> 16) & 0x3Fu) * 64;
                _fbWidth[ctx] = fbw > 0 ? fbw : 640;
                _fbPsm[ctx] = (uint)((value >> 24) & 0x3Fu);
                _fbMask[ctx] = (uint)(value >> 32);
                break;
            }

            case 0x50: // BITBLTBUF
                _dbp = (uint)((value >> 32) & 0x3FFFu) * 256u;
                _dbw = Math.Max(64, (int)((value >> 48) & 0x3Fu) * 64);
                _dpsm = (uint)((value >> 56) & 0x3Fu);
                break;

            case 0x51: // TRXPOS
                _dsax = (int)((value >> 32) & 0x7FFu);
                _dsay = (int)((value >> 48) & 0x7FFu);
                break;

            case 0x52: // TRXREG
                _rrw = (int)(value & 0xFFFu);
                _rrh = (int)((value >> 32) & 0xFFFu);
                break;

            case 0x53: // TRXDIR
                if ((value & 3u) == 0) // Host -> Local
                {
                    _trxX = 0;
                    _trxY = 0;
                    _pendingRgb = 0;
                    _pendingBits = 0;
                    _trxActive = _rrw > 0 && _rrh > 0;
                }
                else
                {
                    _trxActive = false;
                }
                break;

            case 0x54: // HWREG (64-bit host-to-local pixel data)
                if (_trxActive)
                    WriteHostToLocal64(value);
                break;
        }
    }

    private void WriteHostToLocal64(ulong data)
    {
        int bits = _dpsm switch
        {
            1 or 0x31 => 24,
            2 or 10 or 0x32 or 0x3A => 16,
            0x13 or 0x1B => 8,
            0x14 or 0x24 or 0x2C => 4,
            _ => 32
        };

        // RGB24 is a continuous bit stream, even across rows and HWREG writes.
        int remaining = 64;
        while (_trxActive && remaining + _pendingBits >= bits)
        {
            int take = bits - _pendingBits;
            uint pixel = _pendingRgb | ((uint)(data & ((1ul << take) - 1)) << _pendingBits);
            data >>= take;
            remaining -= take;
            _pendingBits = 0;
            _pendingRgb = 0;
            int x = (_dsax + _trxX) & 2047, y = (_dsay + _trxY) & 2047;
            switch (_dpsm)
            {
                case 0x13: WriteVramPixel8(_dbp, _dbw, x, y, (byte)pixel); break;
                case 0x14: WriteVramPixel4(_dbp, _dbw, x, y, (byte)pixel); break;
                case 0x1B:
                case 0x24:
                case 0x2C:
                    int shift = _dpsm == 0x2C ? 28 : 24;
                    uint mask = ((1u << bits) - 1) << shift;
                    uint old = ReadVramPixel32(_dbp, _dbw, x, y);
                    WriteVramPixel32(_dbp, _dbw, x, y, (old & ~mask) | (pixel << shift));
                    break;
                default:
                    WriteSurface(_dbp, _dbw, x, y, _dpsm, pixel);
                    break;
            }
            AdvanceTrx();
        }
        _pendingBits = remaining;
        _pendingRgb = (uint)data;
    }

    private void LoadClut(int ctx)
    {
        _indexedClutKey = -1;
        uint cbp = _texCbp[ctx];
        uint cpsm = _texCpsm[ctx];
        uint csa = _texCsa[ctx];
        int count = _texPsm[ctx] is 0x14 or 0x24 or 0x2C ? 16 : 256;
        int offsetEntries = (int)(csa * 16u);

        for (int i = 0; i < count; i++)
        {
            int x = i & 15, y = i >> 4;
            if (count == 16 && _texCsm[ctx] == 0)
            {
                x = i & 7;
                y = i >> 3;
            }
            _clutCache[(offsetEntries + i) & 255] = cpsm is 2 or 10
                ? ExpandRgb5551(ReadVramPixel16(cbp, 64, x, y, cpsm))
                : ReadVramPixel32(cbp, 64, x, y);
        }
    }

    private void AdvanceTrx()
    {
        _trxX++;
        if (_trxX >= _rrw)
        {
            _trxX = 0;
            _trxY++;
            if (_trxY >= _rrh)
                _trxActive = false;
        }
    }

    private void PushVertex(ulong xyz, bool kick)
    {
        int ctx = (int)((EffectivePrim >> 9) & 1u);
        int rawX = (int)(xyz & 0xFFFFu);
        int rawY = (int)((xyz >> 16) & 0xFFFFu);

        var v = new Vertex
        {
            X = (rawX - _xyOffX[ctx]) >> 4,
            Y = (rawY - _xyOffY[ctx]) >> 4,
            Z = (uint)(xyz >> 32),
            U = _curU,
            V = _curV,
            S = _curS, T = _curT, Q = _curQ,
            R = _curR,
            G = _curG,
            B = _curB,
            A = _curA
        };

        uint primType = EffectivePrim & 7u;
        if (_vCount < 3)
        {
            _vQueue[_vCount++] = v;
        }
        else
        {
            _vQueue[0] = _vQueue[1];
            _vQueue[1] = _vQueue[2];
            _vQueue[2] = v;
        }

        if (!kick) return;

        switch (primType)
        {
            case 0: // Point
                PlotPixel(ctx, v.X, v.Y, v.R, v.G, v.B, v.A);
                _vCount = 0;
                _primitivesDrawn++;
                break;

            case 1: // Line
            case 2: // Line Strip
                if (_vCount >= 2)
                {
                    DrawLine(ctx, _vQueue[0], _vQueue[1]);
                    _primitivesDrawn++;
                    if (primType == 1) _vCount = 0;
                    else { _vQueue[0] = _vQueue[1]; _vCount = 1; }
                }
                break;

            case 3: // Triangle
            case 4: // Triangle Strip
            case 5: // Triangle Fan
                if (_vCount >= 3)
                {
                    DrawTriangle(ctx, _vQueue[0], _vQueue[1], _vQueue[2]);
                    _primitivesDrawn++;
                    if (primType == 3) _vCount = 0;
                    else if (primType == 4) { _vQueue[0] = _vQueue[1]; _vQueue[1] = _vQueue[2]; _vCount = 2; }
                    else { _vQueue[1] = _vQueue[2]; _vCount = 2; }
                }
                break;

            case 6: // Sprite (axis-aligned rectangle)
                if (_vCount >= 2)
                {
                    DrawSprite(ctx, _vQueue[0], _vQueue[1]);
                    _vCount = 0;
                    _primitivesDrawn++;
                }
                break;
        }
    }

    private void DrawSprite(int ctx, Vertex v0, Vertex v1)
    {
        int x0 = Math.Max(Math.Min(v0.X, v1.X), _scax0[ctx]);
        int x1 = Math.Min(Math.Max(v0.X, v1.X), _scax1[ctx] + 1);
        int y0 = Math.Max(Math.Min(v0.Y, v1.Y), _scay0[ctx]);
        int y1 = Math.Min(Math.Max(v0.Y, v1.Y), _scay1[ctx] + 1);

        uint rgba = PackRgba(v1.R, v1.G, v1.B, v1.A);
        uint baseAddr = _fbBase[ctx];
        int width = _fbWidth[ctx];
        bool textured = (EffectivePrim & (1u << 4)) != 0;
        bool alphaBlend = (EffectivePrim & (1u << 6)) != 0;

        if (x1 <= x0 || y1 <= y0) return;
        ulong test = _testReg[ctx];
        // (Cs - Cs) * As + Cs and the two FIX=128 forms below all
        // reproduce the source exactly, even when blending is enabled.
        byte blend = (byte)_alphaReg[ctx];
        bool replace = !alphaBlend || blend == 0 ||
            (blend is 0x64 or 0xA8 && (byte)(_alphaReg[ctx] >> 32) == 128);
        uint format = _fbPsm[ctx];
        bool solidBlend = alphaBlend && format == 0 && blend == 0x44 && v1.A <= 128;
        if (!textured && (replace || solidBlend) && format is 0 or 1 or 0x30 or 0x31 && (test & 0x4001) == 0 &&
            ((x0 | y0 | x1 | y1) & 7) == 0 && BitConverter.IsLittleEndian)
        {
            bool depthEnabled = (test & 0x10000) != 0;
            if (!depthEnabled || (test & 0x70000) == 0x30000) // disabled or ALWAYS
            {
                if (!depthEnabled || _zbufMask[ctx] || TryClearDepth(ctx, width, x0, y0, x1, y1, v1.Z))
                {
                    if (solidBlend && v1.A < 128)
                    {
                        if (_fbMask[ctx] != uint.MaxValue)
                            for (int y = y0; y < y1; y++)
                                BlendSolidSpan(ctx, baseAddr, width, x0, x1 - 1, y, rgba);
                    }
                    else
                        FillBlocks(baseAddr, width, x0, y0, x1, y1, rgba, _fbMask[ctx] | ~SurfaceMask(format), format);
                    return;
                }
            }
        }

        bool fixedOne = (byte)(_alphaReg[ctx] >> 32) == 128;
        if (!textured && alphaBlend && format <= 1 && _zbufMask[ctx] &&
            (test & ~0xC000ul) == 0x30000 && ((x0 | y0 | x1 | y1) & 7) == 0 &&
            ((blend == 0xA4 && fixedOne) || (blend == 0x42 && v1.A == 128)) && Sse2.IsSupported)
        {
            SubtractBlocks(ctx, x0, y0, x1, y1, rgba, blend == 0xA4);
            return;
        }

        int spanX = x1 - x0;
        int spanY = y1 - y0;

        if (textured && format == 2 && _texPsm[ctx] == 2 && _texTfx[ctx] == 1 &&
            _texTcc[ctx] == 1 && _zbufMask[ctx] && test == 0x30000 &&
            (replace || (blend == 0xA4 && fixedOne)) && BitConverter.IsLittleEndian)
        {
            DrawDecal16(ctx, v0, v1, x0, y0, spanX, spanY, !replace);
            return;
        }

        // Neutral modulation and FB_ONLY on an always-failing alpha test
        // reduce to a masked RGB copy. Preserve raster order for self-copies.
        if (textured && replace && format == 1 && _texPsm[ctx] <= 1 && _texTfx[ctx] <= 1 &&
            rgba == 0x80808080 && _zbufMask[ctx] && test is 0x31001 or 0x30000 &&
            BitConverter.IsLittleEndian)
        {
            CopySpriteRgb(ctx, v0, v1, x0, y0, spanX, spanY);
            return;
        }

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                uint srcRgba = rgba;
                if (textured)
                {
                    int u = (v0.U + (v1.U - v0.U) * (x - x0) / spanX) >> 4;
                    int v = (v0.V + (v1.V - v0.V) * (y - y0) / spanY) >> 4;
                    uint tex = SampleTexture32(ctx, u, v);
                    srcRgba = ApplyTextureFunction(ctx, tex, v1.R, v1.G, v1.B, v1.A);
                }

                CommitPixel(ctx, baseAddr, width, x, y, v1.Z, srcRgba, alphaBlend);
            }
        }
    }

    // With unit scale, ALPHA 0xA4 gives source - destination and 0x42
    // gives destination - source. Only RGB participates in subtraction.
    private void SubtractBlocks(int ctx, int x0, int y0, int x1, int y1, uint color, bool sourceFirst)
    {
        bool rgb24 = _fbPsm[ctx] == 1;
        ulong test = _testReg[ctx];
        bool date = !rgb24 && (test & 0x4000) != 0;
        var match = Vector128.Create((test & 0x8000) != 0 ? -1 : 0);
        var keep = Vector128.Create(_fbMask[ctx] | (rgb24 ? 0xFF000000u : 0));
        var src = Vector128.Create(color).AsByte();
        var alpha = Vector128.Create(color & 0xFF000000u);
        for (int y = y0; y < y1; y += 8)
        for (int x = x0; x < x1; x += 8)
        {
            int offset = (int)GsLayout.Address(_fbBase[ctx], _fbWidth[ctx], x, y);
            foreach (ref var dst in MemoryMarshal.Cast<byte, Vector128<uint>>(_vram.AsSpan(offset, 256)))
            {
                var rgb = sourceFirst ? Sse2.SubtractSaturate(src, dst.AsByte())
                                      : Sse2.SubtractSaturate(dst.AsByte(), src);
                var result = (rgb.AsUInt32() & Vector128.Create(0xFFFFFFu)) | alpha;
                var mask = keep;
                if (date) mask |= ((dst.AsInt32() >> 31) ^ match).AsUInt32();
                dst = (mask & dst) | (~mask & result);
            }
        }
    }

    // DECAL with TCC reads native RGB5551. Keep reads in raster order because
    // the source and target can be different halves of the same swizzled block.
    private void DrawDecal16(int ctx, Vertex a, Vertex b, int x0, int y0, int width, int height, bool subtract)
    {
        uint mask = Pack5551(_fbMask[ctx]);
        Span<int> source = stackalloc int[width];
        var columns = GsLayout.DepthColumns(2);
        for (int x = 0; x < width; x++)
        {
            int u = (a.U + (b.U - a.U) * x / width) >> 4;
            source[x] = columns[WrapU(ctx, u)];
        }
        var pixels = MemoryMarshal.Cast<byte, ushort>(_vram);
        const int wrap = VramSize / 2 - 1;
        for (int y = 0; y < height; y++)
        {
            int v = (a.V + (b.V - a.V) * y / height) >> 4;
            v = WrapV(ctx, v);
            int src = (int)GsLayout.Address(_texBase[ctx], _texBufWidth[ctx], 0, v, 2) >> 1;
            int dst = (int)GsLayout.Address(_fbBase[ctx], _fbWidth[ctx], 0, y0 + y, 2) >> 1;
            for (int x = 0; x < width; x++)
            {
                int texel = pixels[(src + source[x]) & wrap];
                ref ushort target = ref pixels[(dst + columns[x0 + x]) & wrap];
                if (subtract)
                {
                    int r = Math.Max(0, (texel & 31) - (target & 31));
                    int g = Math.Max(0, (texel & 0x3E0) - (target & 0x3E0));
                    int b5 = Math.Max(0, (texel & 0x7C00) - (target & 0x7C00));
                    texel = (texel & 0x8000) | r | g | b5;
                }
                target = (ushort)((target & mask) | ((uint)texel & ~mask));
            }
        }
    }

    private void CopySpriteRgb(int ctx, Vertex a, Vertex b, int x0, int y0, int width, int height)
    {
        uint mask = _fbMask[ctx] | 0xFF000000;
        Span<int> source = stackalloc int[width];
        var columns = GsLayout.FrameColumns;
        for (int x = 0; x < width; x++)
        {
            int u = (a.U + (b.U - a.U) * x / width) >> 4;
            source[x] = columns[WrapU(ctx, u)];
        }
        var pixels = MemoryMarshal.Cast<byte, uint>(_vram);
        const int wrap = VramSize / 4 - 1;
        for (int y = 0; y < height; y++)
        {
            int v = (a.V + (b.V - a.V) * y / height) >> 4;
            v = WrapV(ctx, v);
            int src = (int)GsLayout.Address(_texBase[ctx], _texBufWidth[ctx], 0, v) >> 2;
            int dst = (int)GsLayout.Address(_fbBase[ctx], _fbWidth[ctx], 0, y0 + y) >> 2;
            for (int x = 0; x < width; x++)
            {
                uint rgb = pixels[(src + source[x]) & wrap];
                ref uint target = ref pixels[(dst + columns[x0 + x]) & wrap];
                target = (target & mask) | (rgb & ~mask);
            }
        }
    }

    private bool TryClearDepth(int ctx, int width, int x0, int y0, int x1, int y1, uint z)
    {
        uint format = _zFormat[ctx];
        bool half = format is 0x32 or 0x3A;
        if (half ? ((x0 | x1) & 15) != 0 : format is not (0x30 or 0x31)) return false;

        // Z16 and Z16S blocks are 16x8. Reorder depth before color only when
        // their page ranges cannot alias, including across the VRAM boundary.
        uint fb = _fbBase[ctx], zb = _zbufBase[ctx];
        uint pagesWide = (uint)width >> 6;
        uint columns = (uint)(x1 + 63) >> 6;
        uint fbEnd = fb + (((uint)(y1 - 1) >> 5) * pagesWide + columns) * 8192;
        uint zbEnd = zb + (((uint)(y1 - 1) >> (half ? 6 : 5)) * pagesWide + columns) * 8192;
        if (fbEnd > VramSize || zbEnd > VramSize || (fb < zbEnd && zb < fbEnd)) return false;

        if (!half)
        {
            FillBlocks(zb, width, x0, y0, x1, y1, z, ~SurfaceMask(format), format);
            return true;
        }

        for (int y = y0; y < y1; y += 8)
        for (int x = x0; x < x1; x += 16)
        {
            int offset = (int)GsLayout.Address(zb, width, x, y, format);
            MemoryMarshal.Cast<byte, ushort>(_vram.AsSpan(offset, 256)).Fill((ushort)z);
        }
        return true;
    }

    private void FillBlocks(uint start, int stride, int x0, int y0, int x1, int y1, uint color, uint mask, uint format)
    {
        if (mask == uint.MaxValue) return;
        var keep = new Vector<uint>(mask);
        var fill = new Vector<uint>(color & ~mask);
        for (int y = y0; y < y1; y += 8)
        for (int x = x0; x < x1; x += 8)
        {
            int offset = (int)GsLayout.Address(start, stride, x, y, format);
            var block = _vram.AsSpan(offset, 256);
            if (mask == 0)
                MemoryMarshal.Cast<byte, uint>(block).Fill(color);
            else
                foreach (ref var pixels in MemoryMarshal.Cast<byte, Vector<uint>>(block))
                    pixels = (pixels & keep) | fill;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Modulate(uint tex, byte r, byte g, byte b, byte a)
    {
        if (Sse2.IsSupported)
        {
            var source = Vector128.CreateScalar(tex).AsByte();
            var color = Vector128.CreateScalar(PackRgba(r, g, b, a)).AsByte();
            var product = Vector128.WidenLower(source) * Vector128.WidenLower(color);
            var scaled = (product >> 7).AsInt16();
            return Sse2.PackUnsignedSaturate(scaled, scaled).AsUInt32().ToScalar();
        }
        return PackRgba((byte)Math.Min(255, ((byte)tex * r) >> 7),
            (byte)Math.Min(255, ((byte)(tex >> 8) * g) >> 7),
            (byte)Math.Min(255, ((byte)(tex >> 16) * b) >> 7),
            (byte)Math.Min(255, ((byte)(tex >> 24) * a) >> 7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ApplyTextureFunction(int ctx, uint tex, byte r, byte g, byte b, byte a)
    {
        bool useAlpha = _texTcc[ctx] != 0;
        if (_texTfx[ctx] == 1) // DECAL
            return useAlpha ? tex : (tex & 0xFFFFFF) | ((uint)a << 24);

        if (_texTfx[ctx] >= 2) // HIGHLIGHT and HIGHLIGHT2
        {
            // Vertex alpha brightens RGB even when texture alpha controls blending.
            uint alpha = !useAlpha ? a : _texTfx[ctx] == 3 ? tex >> 24
                : Math.Min(255u, (tex >> 24) + a);
            uint rgb = Modulate(tex, r, g, b, 0);
            return AddRgb(rgb | (alpha << 24), a * 0x010101u);
        }

        // A texture without alpha leaves vertex alpha unchanged (0x80 = 1).
        if (!useAlpha) tex = (tex & 0xFFFFFF) | 0x80000000;
        return Modulate(tex, r, g, b, a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TextureCoordinate(int value, int size, int mode, int region)
    {
        int min = region & 1023, max = (region >> 10) & 1023;
        return mode switch
        {
            0 => value & (size - 1),
            1 => Math.Clamp(value, 0, size - 1),
            2 => Math.Min(Math.Max(value, min), max),
            _ => (value & min) | max
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int WrapU(int ctx, int u) =>
        TextureCoordinate(u, _texWidth[ctx], (int)_clamp[ctx] & 3, (int)(_clamp[ctx] >> 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int WrapV(int ctx, int v) =>
        TextureCoordinate(v, _texHeight[ctx], (int)(_clamp[ctx] >> 2) & 3, (int)(_clamp[ctx] >> 24));

    private uint SampleTexture32(int ctx, int u, int v)
    {
        u = WrapU(ctx, u);
        v = WrapV(ctx, v);

        uint baseAddr = _texBase[ctx];
        int bw = _texBufWidth[ctx];
        uint psm = _texPsm[ctx];

        switch (psm)
        {
            case 0x00: // PSMCT32
                return ReadVramPixel32(baseAddr, bw, u, v);
            case 0x01: // PSMCT24
                return (ReadVramPixel32(baseAddr, bw, u, v) & 0x00FF_FFFFu) | 0x8000_0000u;
            case 0x02: // PSMCT16
            case 0x0A: // PSMCT16S
                return ExpandRgb5551(ReadVramPixel16(baseAddr, bw, u, v, psm));
            case 0x13: // PSMT8 (8-bit paletted)
            {
                int idx = ReadVramPixel8(baseAddr, bw, u, v);
                if (_texCsm[ctx] == 0)
                    idx = (idx & ~0x18) | ((idx & 0x08) << 1) | ((idx & 0x10) >> 1);
                return _clutCache[(idx + (int)(_texCsa[ctx] * 16u)) & 0xFF];
            }
            case 0x14: // PSMT4 (4-bit paletted)
            {
                int idx = ReadVramPixel4(baseAddr, bw, u, v);
                return _clutCache[(idx + (int)(_texCsa[ctx] * 16u)) & 0xFF];
            }
            case 0x1B: // PSMT8H (upper 8 bits of 32-bit VRAM pixel)
            {
                int idx = (int)((ReadVramPixel32(baseAddr, bw, u, v) >> 24) & 0xFFu);
                if (_texCsm[ctx] == 0)
                    idx = (idx & ~0x18) | ((idx & 0x08) << 1) | ((idx & 0x10) >> 1);
                return _clutCache[(idx + (int)(_texCsa[ctx] * 16u)) & 0xFF];
            }
            case 0x24: // PSMT4HL (bits 24..27 of 32-bit VRAM pixel)
            {
                int idx = (int)((ReadVramPixel32(baseAddr, bw, u, v) >> 24) & 0xFu);
                return _clutCache[(idx + (int)(_texCsa[ctx] * 16u)) & 0xFF];
            }
            case 0x2C: // PSMT4HH (bits 28..31 of 32-bit VRAM pixel)
            {
                int idx = (int)((ReadVramPixel32(baseAddr, bw, u, v) >> 28) & 0xFu);
                return _clutCache[(idx + (int)(_texCsa[ctx] * 16u)) & 0xFF];
            }
            default:
                return ReadVramPixel32(baseAddr, bw, u, v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CommitPixel(int ctx, uint baseAddr, int width, int x, int y, uint z, uint srcRgba, bool alphaBlend)
    {
        ulong test = _testReg[ctx];
        // AREF=0, GREATER, KEEP. Reject transparent texels before touching Z.
        // For 16-bit depth use the same swizzled address for test and update.
        if (test is 0x3000D or 0x5000D && _zFormat[ctx] is 0x32 or 0x3A && _fbPsm[ctx] == 0)
        {
            if (srcRgba < 0x01000000) return;
            if (test == 0x5000D || !_zbufMask[ctx])
            {
                int offset = (int)GsLayout.Address(_zbufBase[ctx], width, x, y, _zFormat[ctx]);
                var depth = _vram.AsSpan(offset, 2);
                if (test == 0x5000D && (ushort)z < BinaryPrimitives.ReadUInt16LittleEndian(depth)) return;
                if (!_zbufMask[ctx]) BinaryPrimitives.WriteUInt16LittleEndian(depth, (ushort)z);
            }
            CommitColor32(ctx, baseAddr, width, x, y, srcRgba, alphaBlend, _fbMask[ctx]);
            return;
        }

        CommitPixelGeneral(ctx, baseAddr, width, x, y, z, srcRgba, alphaBlend, test);
    }

    private void CommitPixelGeneral(int ctx, uint baseAddr, int width, int x, int y, uint z,
        uint srcRgba, bool alphaBlend, ulong test)
    {
        // Test the stored alpha bit before either color or Z is written.
        if (!PassesDestinationAlpha(ctx, x, y, test)) return;

        bool writeFb = true;
        bool writeZb = (test & (1ul << 16)) != 0 && !_zbufMask[ctx];
        uint zFormat = _zFormat[ctx];
        z &= SurfaceMask(zFormat);
        bool rgbOnly = false;

        // Alpha Test (ATE bit 0, ATST bits 1..3, AREF bits 4..11, AFAIL bits 12..13)
        if ((test & 1ul) != 0)
        {
            byte alpha = (byte)((srcRgba >> 24) & 0xFFu);
            byte aref = (byte)((test >> 4) & 0xFFu);
            int atst = (int)((test >> 1) & 7ul);
            bool pass = atst switch
            {
                0 => false,
                1 => true,
                2 => alpha < aref,
                3 => alpha <= aref,
                4 => alpha == aref,
                5 => alpha >= aref,
                6 => alpha > aref,
                7 => alpha != aref,
                _ => true
            };

            if (!pass)
            {
                int afail = (int)((test >> 12) & 3ul);
                if (afail == 0) return;          // KEEP (discard)
                if (afail == 1) writeZb = false; // FB_ONLY
                else if (afail == 2) writeFb = false; // ZB_ONLY
                else { rgbOnly = true; writeZb = false; }
            }
        }

        // Depth Test (ZTE bit 16, ZTST bits 17..18)
        if ((test & (1ul << 16)) != 0)
        {
            int ztst = (int)((test >> 17) & 3ul);
            if (ztst == 0) return; // NEVER
            if (ztst != 1) // 1 = ALWAYS
            {
                uint dstZ = ReadSurface(_zbufBase[ctx], width, x, y, zFormat);
                bool zPass = ztst == 2 ? (z >= dstZ) : (z > dstZ);
                if (!zPass) return;
            }
        }

        if (writeZb)
            WriteSurface(_zbufBase[ctx], width, x, y, zFormat, z);

        if (!writeFb) return;
        if (_fbPsm[ctx] == 0)
        {
            CommitColor32(ctx, baseAddr, width, x, y, srcRgba, alphaBlend,
                _fbMask[ctx] | (rgbOnly ? 0xFF000000u : 0));
            return;
        }

        if (alphaBlend)
            srcRgba = BlendAlpha(ctx, ReadFrame(ctx, baseAddr, width, x, y), srcRgba);
        WriteFramePixel32(ctx, baseAddr, width, x, y, srcRgba, rgbOnly);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CommitColor32(int ctx, uint baseAddr, int width, int x, int y, uint src, bool blend, uint mask)
    {
        // Blending and FBMSK share the same destination pixel.
        int address = (int)GsLayout.Address(baseAddr, width, x, y);
        var pixel = _vram.AsSpan(address, 4);
        uint dst = BinaryPrimitives.ReadUInt32LittleEndian(pixel);
        if (blend && (mask & 0xFFFFFF) != 0xFFFFFF) src = BlendAlpha(ctx, dst, src);
        BinaryPrimitives.WriteUInt32LittleEndian(pixel, (dst & mask) | (src & ~mask));
    }

    private uint ReadVramPixel32(uint baseAddr, int stridePixels, int x, int y, uint format = 0x00)
    {
        if (x < 0 || y < 0) return 0;
        uint byteOff = GsLayout.Address(baseAddr, stridePixels, x, y, format);
        return BinaryPrimitives.ReadUInt32LittleEndian(_vram.AsSpan((int)byteOff, 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint BlendAlpha(int ctx, uint dst, uint src)
    {
        // Common (Cs - Cd) * As + Cd. With As in [0,128] the result
        // stays in range. Compute red and blue in parallel without carries.
        uint alpha = src >> 24;
        byte mode = (byte)_alphaReg[ctx];
        if (mode is 0x48 or 0x88)
        {
            // (Cs - 0) * As with optional destination addition.
            byte a = (byte)alpha;
            uint scaled = Modulate(src, a, a, a, 128);
            return mode == 0x88 ? scaled : AddRgb((dst & 0xFFFFFF) | (src & 0xFF000000), scaled);
        }
        if (mode != 0x44 || alpha > 128)
            return BlendGeneral(ctx, dst, src);
        if (alpha == 128) return src;
        const uint rb = 0x00FF00FF;
        uint packed = ((src & rb) * alpha + (dst & rb) * (128 - alpha)) >> 7;
        uint green = ((src & 0xFF00) * alpha + (dst & 0xFF00) * (128 - alpha)) >> 7;
        return (src & 0xFF000000) | (packed & rb) | (green & 0xFF00);
    }

    private uint BlendGeneral(int ctx, uint dst, uint src)
    {
        ulong alphaReg = _alphaReg[ctx];
        int aSel = (int)(alphaReg & 3ul);
        int bSel = (int)((alphaReg >> 2) & 3ul);
        int cSel = (int)((alphaReg >> 4) & 3ul);
        int dSel = (int)((alphaReg >> 6) & 3ul);
        int fix = (int)((alphaReg >> 32) & 0xFFul);

        int sr = (int)(src & 0xFFu);
        int sg = (int)((src >> 8) & 0xFFu);
        int sb = (int)((src >> 16) & 0xFFu);
        int sa = (int)((src >> 24) & 0xFFu);

        int dr = (int)(dst & 0xFFu);
        int dg = (int)((dst >> 8) & 0xFFu);
        int db = (int)((dst >> 16) & 0xFFu);
        int da = (int)((dst >> 24) & 0xFFu);

        int cVal = cSel switch
        {
            0 => sa,
            1 => da,
            _ => fix
        };

        int ar = aSel == 0 ? sr : aSel == 1 ? dr : 0;
        int ag = aSel == 0 ? sg : aSel == 1 ? dg : 0;
        int ab = aSel == 0 ? sb : aSel == 1 ? db : 0;

        int br = bSel == 0 ? sr : bSel == 1 ? dr : 0;
        int bg = bSel == 0 ? sg : bSel == 1 ? dg : 0;
        int bb = bSel == 0 ? sb : bSel == 1 ? db : 0;

        int rr = dSel == 0 ? sr : dSel == 1 ? dr : 0;
        int rg = dSel == 0 ? sg : dSel == 1 ? dg : 0;
        int rb = dSel == 0 ? sb : dSel == 1 ? db : 0;

        byte outR = (byte)Math.Clamp((((ar - br) * cVal) >> 7) + rr, 0, 255);
        byte outG = (byte)Math.Clamp((((ag - bg) * cVal) >> 7) + rg, 0, 255);
        byte outB = (byte)Math.Clamp((((ab - bb) * cVal) >> 7) + rb, 0, 255);
        return PackRgba(outR, outG, outB, (byte)sa);
    }

    private void DrawLine(int ctx, Vertex v0, Vertex v1)
    {
        int x0 = v0.X, y0 = v0.Y, x1 = v1.X, y1 = v1.Y;
        int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
        int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
        int err = dx + dy;
        while (true)
        {
            PlotPixel(ctx, x0, y0, v1.R, v1.G, v1.B, v1.A);
            if (x0 == x1 && y0 == y1) break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }

    // Solve edge + step * x >= 0 over the row. The bias for the top-left
    // rule is used for coverage only, never for attribute interpolation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClipEdge(int edge, int step, ref int first, ref int last)
    {
        if (edge < 0)
        {
            if (step <= 0) last = -1;
            else first = Math.Max(first, (step - 1 - edge) / step);
        }
        else if (step < 0 && edge + last * step < 0)
            last = Math.Min(last, edge / -step);
    }

    // Resolve the CLUT permutation once per palette or context change.
    // Called on the GS thread before any bands start reading the table.
    private void PrepareIndexedClut(int ctx)
    {
        bool four = _texPsm[ctx] == 0x14;
        bool swap = !four && _texCsm[ctx] == 0;
        int offset = (int)(_texCsa[ctx] * 16) & 255;
        int key = offset | (four ? 1 : swap ? 2 : 0);
        if (_indexedClutKey == key) return;
        _indexedClutKey = key;
        for (int i = 0; i < (four ? 16 : 256); i++)
        {
            int index = swap ? (i & ~0x18) | ((i & 8) << 1) | ((i & 16) >> 1) : i;
            _indexedClut[i] = _clutCache[(offset + index) & 255];
        }
    }

    private void DrawTriangle(int ctx, Vertex v0, Vertex v1, Vertex v2)
    {
        int minX = Math.Max(Math.Min(v0.X, Math.Min(v1.X, v2.X)), _scax0[ctx]);
        int maxX = Math.Min(Math.Max(v0.X, Math.Max(v1.X, v2.X)), _scax1[ctx]);
        int minY = Math.Max(Math.Min(v0.Y, Math.Min(v1.Y, v2.Y)), _scay0[ctx]);
        int maxY = Math.Min(Math.Max(v0.Y, Math.Max(v1.Y, v2.Y)), _scay1[ctx]);

        if (minX > maxX || minY > maxY) return;
        long area = Edge(v0.X, v0.Y, v1.X, v1.Y, v2.X, v2.Y);
        if (area == 0) return;

        bool flip = area < 0;
        if (flip) area = -area;

        bool blend = (EffectivePrim & 0x40) != 0;
        if (_texPsm[ctx] is 0x13 or 0x14 or 0x1B) PrepareIndexedClut(ctx);
        if (_triangles == null)
        {
            DrawRows(ctx, v0, v1, v2, minX, maxX, minY, maxY, area, flip, blend);
            return;
        }

        if (_triangleCount == 0)
        {
            _top = minY;
            _bottom = maxY;
            _right = maxX;
            _drawContext = ctx;
            _estimatedPixels = 0;
            _batchBlends = false;
        }
        _top = Math.Min(_top, minY);
        _bottom = Math.Max(_bottom, maxY);
        _right = Math.Max(_right, maxX);
        _estimatedPixels += Math.Min((int)(area / 2), (maxX - minX + 1) * (maxY - minY + 1));
        _batchBlends |= blend;
        _triangles[_triangleCount++] = new(v0, v1, v2, minX, maxX, minY, maxY, area, flip, blend);
        if (_triangleCount == _triangles.Length) FinishTriangles();
    }

    private const int BandHeight = 8;
    private static readonly ParallelOptions BandOptions = new() { MaxDegreeOfParallelism = Math.Min(10, Environment.ProcessorCount) };

    private void FinishTriangles()
    {
        if (_triangleCount == 0) return;
        if (_estimatedPixels >= 4096 && _bottom - _top + 1 >= 2 * BandHeight && IndependentRows(_drawContext, _right, _bottom))
        {
            _usePalette8 = PreparePalette8(_drawContext);
            if (!TryGpuPalette(_drawContext))
                Parallel.For(_top / BandHeight, _bottom / BandHeight + 1, BandOptions, DrawBand);
            _usePalette8 = false;
            _parallelBatches++;
        }
        else
            DrawRange(_top, _bottom);
        _triangleCount = 0;
    }

    private void DrawBand(int band) => DrawRange(band * BandHeight, (band + 1) * BandHeight - 1);

    private void DrawRange(int first, int last)
    {
        // Each band preserves primitive order for blending and depth tests.
        // Parallel.For joins all bands before any new GS state is applied.
        for (int i = 0; i < _triangleCount; i++)
        {
            ref readonly var t = ref _triangles![i];
            if (t.Top > last || t.Bottom < first) continue;
            DrawRows(_drawContext, t.A, t.B, t.C, t.Left, t.Right,
                Math.Max(first, t.Top), Math.Min(last, t.Bottom), t.Area, t.Flip, t.Blend);
        }
    }

    // Only split a batch when its writable pages are disjoint from all
    // other surfaces. Prove row uniqueness before considering the texture:
    // neither the X coordinate nor the last page may wrap to another row.
    private bool IndependentRows(int ctx, int maxX, int maxY)
    {
        int stride = _fbWidth[ctx] >> 6;
        if (_fbPsm[ctx] != 0 || maxX >= _fbWidth[ctx]) return false;
        int columns = (maxX >> 6) + 1;
        uint fb = _fbBase[ctx];
        uint end = fb + (uint)(((maxY >> 5) * stride + columns) * 8192);
        if (end > VramSize) return false;

        ulong test = _testReg[ctx];
        bool depth = (test & 0x10000) != 0 &&
            ((test & 0x70000) != 0x30000 || !_zbufMask[ctx]);
        uint zb = _zbufBase[ctx], zEnd = zb;
        if (depth)
        {
            int shift = (_zFormat[ctx] & 2) != 0 ? 6 : 5;
            zEnd += (uint)(((maxY >> shift) * stride + columns) * 8192);
            if (zEnd > VramSize || (fb < zEnd && zb < end)) return false;
        }

        if ((EffectivePrim & (1u << 4)) == 0) return true;
        // Region modes can address texels outside the nominal texture pages.
        if ((_clamp[ctx] & 10) != 0) return false;
        // The CLUT was copied at TEX0 time. Only texel reads can alias.
        uint format = _texPsm[ctx];
        int xShift = format is 0x13 or 0x14 ? 7 : 6;
        int yShift = format switch { 0x14 => 7, 0x13 or 2 or 10 => 6, _ => 5 };
        int lastPage = ((_texHeight[ctx] - 1) >> yShift) * (_texBufWidth[ctx] >> xShift)
                     + ((_texWidth[ctx] - 1) >> xShift);
        uint tex = _texBase[ctx], texEnd = tex + (uint)((lastPage + 1) * 8192);
        return texEnd <= VramSize && (texEnd <= fb || tex >= end) &&
            (!depth || texEnd <= zb || tex >= zEnd);
    }

    // Two adjacent PSMCT32 pixels occupy one aligned 64-bit word. With
    // alpha <= 128 the weighted sum fits in each 16-bit lane without carries.
    private void BlendSolidSpan(int ctx, uint start, int stride, int x, int end, int y, uint color)
    {
        uint mask = _fbMask[ctx];
        if ((x & 1) != 0) CommitColor32(ctx, start, stride, x++, y, color, true, mask);
        const ulong rb = 0x00FF00FF00FF00FF;
        const ulong g = 0x0000FF000000FF00;
        ulong keep = mask * 0x100000001ul;
        ulong pair = color * 0x100000001ul;
        ulong alpha = color >> 24, inv = 128 - alpha;
        ulong sourceRB = (pair & rb) * alpha;
        ulong sourceG = (pair & g) * alpha;
        var pixels = MemoryMarshal.Cast<byte, ulong>(_vram);
        for (; x < end; x += 2)
        {
            int pos = (int)(GsLayout.Address(start, stride, x, y) >> 3);
            ulong dst = pixels[pos];
            ulong mixed = (((sourceRB + (dst & rb) * inv) >> 7) & rb) |
                          (((sourceG + (dst & g) * inv) >> 7) & g) |
                          (pair & 0xFF000000FF000000);
            pixels[pos] = (dst & keep) | (mixed & ~keep);
        }
        if (x == end) CommitColor32(ctx, start, stride, x, y, color, true, mask);
    }

    // In a screen-aligned tile each S endpoint has one X and each T
    // endpoint one Y. For Q=1 and binary ST the covered edge sums are
    // exact floats up to area 2^24. Cancelling the common edge length
    // before division therefore gives the same rounded coordinate.
    private static bool TileAxis(int a, int b, int c, float s, float t, float u, out int start, out int size)
    {
        start = s == 0 ? a : t == 0 ? b : c;
        int end = s == 1 ? a : t == 1 ? b : c;
        size = end - start;
        return size != 0 && (s == 0 && a == start || s == 1 && a == end)
            && (t == 0 && b == start || t == 1 && b == end)
            && (u == 0 && c == start || u == 1 && c == end);
    }

    private void DrawTileSpan(int ctx, ReadOnlySpan<uint> palette, ReadOnlySpan<int> columns,
        int x, int y, int v)
    {
        int width = _fbWidth[ctx], stride = _texBufWidth[ctx];
        uint fb = _fbBase[ctx], mask = _fbMask[ctx], texBase = _texBase[ctx];
        foreach (int u in columns)
        {
            uint src = palette[ReadVramPixel4(texBase, stride, u, v)];
            if (src >= 0x01000000) CommitColor32(ctx, fb, width, x, y, src, true, mask);
            x++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddRgb(uint dst, uint contribution)
    {
        if (Sse2.IsSupported)
            return Sse2.AddSaturate(Vector128.CreateScalar(dst).AsByte(),
                Vector128.CreateScalar(contribution & 0xFFFFFF).AsByte()).AsUInt32().ToScalar();
        return PackRgba((byte)Math.Min(255, (byte)dst + (byte)contribution),
            (byte)Math.Min(255, (byte)(dst >> 8) + (byte)(contribution >> 8)),
            (byte)Math.Min(255, (byte)(dst >> 16) + (byte)(contribution >> 16)), (byte)(dst >> 24));
    }

    // Project eight consecutive pixels in parallel. Keep the same order of
    // products, sums and division as the single-pixel STQ calculation.
    private static void ProjectRow(in Vertex a, in Vertex b, in Vertex c, int e0, int e1, int e2,
        int dx0, int dx1, int dx2, float area, int tw, int th, int stride, bool four, int modes, Span<int> addresses)
    {
        int heightBits = four ? 7 : 6;
        var lanes = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        var w0 = Vector256.Create(e0) + lanes * dx0;
        var w1 = Vector256.Create(e1) + lanes * dx1;
        var w2 = Vector256.Create(e2) + lanes * dx2;
        for (int i = 0; i < addresses.Length; i += 8)
        {
            var f0 = Vector256.ConvertToSingle(w0);
            var f1 = Vector256.ConvertToSingle(w1);
            var f2 = Vector256.ConvertToSingle(w2);
            var s = f0 * a.S + f1 * b.S + f2 * c.S;
            var t = f0 * a.T + f1 * b.T + f2 * c.T;
            var q = f0 * a.Q + f1 * b.Q + f2 * c.Q;
            q = Vector256.ConditionalSelect(Vector256.Equals(q, Vector256<float>.Zero), Vector256.Create(area), q);
            var u = Vector256.ConvertToInt32(s / q * tw);
            var v = Vector256.ConvertToInt32(t / q * th);
            u = (modes & 1) == 0 ? u & Vector256.Create(tw - 1)
                : Vector256.Min(Vector256.Max(u, Vector256<int>.Zero), Vector256.Create(tw - 1));
            v = (modes & 4) == 0 ? v & Vector256.Create(th - 1)
                : Vector256.Min(Vector256.Max(v, Vector256<int>.Zero), Vector256.Create(th - 1));
            // Keep the page in the high bits and the in-page index below it.
            var page = (v >>> heightBits) * (stride >> 7) + (u >>> 7);
            var offset = ((v & Vector256.Create((1 << heightBits) - 1)) << 7) | (u & Vector256.Create(127));
            ((page << 14) | offset).CopyTo(addresses[i..]);
            w0 += Vector256.Create(dx0 * 8);
            w1 += Vector256.Create(dx1 * 8);
            w2 += Vector256.Create(dx2 * 8);
        }
    }

    // Perspective-correct indexed textures with writable or read-only Z16
    // GEQUAL. Alpha failure is KEEP, so a failed depth test can reject the
    // pixel before any texture read. Delay writes until after sampling
    // to preserve feedback when a texture shares VRAM with the destination.
    private void DrawIndexedSpan(int ctx, in Vertex a, in Vertex b, in Vertex c,
        int x, int end, int y, int e0, int e1, int e2, int dx0, int dx1, int dx2,
        long area, ulong reciprocal, ulong depthScale, ReadOnlySpan<uint> shaded, bool additive)
    {
        int width = _fbWidth[ctx];
        uint fb = _fbBase[ctx], zb = _zbufBase[ctx], format = _zFormat[ctx];
        int tw = _texWidth[ctx], th = _texHeight[ctx], stride = _texBufWidth[ctx];
        uint texBase = _texBase[ctx];
        bool four = _texPsm[ctx] == 0x14;
        var pixels = MemoryMarshal.Cast<byte, uint>(_vram);
        var depths = MemoryMarshal.Cast<byte, ushort>(_vram);

        // Add column offsets before applying the Z block permutation and
        // wrapping to 4 MiB. Both bases are page aligned.
        int fbRow = (int)(GsLayout.Address(fb, width, 0, y) >> 2);
        int zRow = (int)(GsLayout.Address(zb, width, 0, y, format & 0xF) >> 1);
        var fbColumns = GsLayout.FrameColumns;
        var zColumns = GsLayout.DepthColumns(format);

        // Each numerator is affine in X. Scale the color gradients once,
        // keeping all fractional bits until the final shift. Unsigned wrap
        // represents negative increments and cancels in the covered span.
        ulong z = (ulong)((long)e0 * a.Z + (long)e1 * b.Z + (long)e2 * c.Z);
        ulong dz = unchecked((ulong)((long)dx0 * a.Z + (long)dx1 * b.Z + (long)dx2 * c.Z));
        ulong red = ((uint)e0 * a.R + (uint)e1 * b.R + (uint)e2 * c.R) * reciprocal;
        ulong green = ((uint)e0 * a.G + (uint)e1 * b.G + (uint)e2 * c.G) * reciprocal;
        ulong blue = ((uint)e0 * a.B + (uint)e1 * b.B + (uint)e2 * c.B) * reciprocal;
        ulong dr = unchecked((ulong)(dx0 * a.R + dx1 * b.R + dx2 * c.R) * reciprocal);
        ulong dg = unchecked((ulong)(dx0 * a.G + dx1 * b.G + dx2 * c.G) * reciprocal);
        ulong db = unchecked((ulong)(dx0 * a.B + dx1 * b.B + dx2 * c.B) * reciprocal);
        int start = x, length = end - x + 1;
        // SCISSOR limits the scratch space to 8 KiB. Round up for the final
        // vector, but sample only covered pixels in the original VRAM order.
        int padded = Vector256.IsHardwareAccelerated && length >= 8 ? (length + 7) & ~7 : 0;
        Span<int> projected = stackalloc int[padded];
        if (!projected.IsEmpty)
            ProjectRow(a, b, c, e0, e1, e2, dx0, dx1, dx2, area, tw, th, stride, four, (int)_clamp[ctx], projected);
        var dimensions = Vector128.Create((float)tw, th, 0f, 0f);
        bool flatDepth = a.Z == b.Z && b.Z == c.Z;
        var stq0 = Vector128.Create(a.S, a.T, a.Q, 0f);
        var stq1 = Vector128.Create(b.S, b.T, b.Q, 0f);
        var stq2 = Vector128.Create(c.S, c.T, c.Q, 0f);
        for (; x <= end; x++, e0 += dx0, e1 += dx1, e2 += dx2,
             red = unchecked(red + dr), green = unchecked(green + dg),
             blue = unchecked(blue + db), z = unchecked(z + dz))
        {
            int zi = ((zRow + zColumns[x]) ^ (0x1800 >> 1)) & (VramSize / 2 - 1);
            ushort depth = flatDepth ? (ushort)c.Z : (ushort)(depthScale != 0 ? Math.BigMul(z, depthScale, out _) : z / (ulong)area);
            if (depth < depths[zi]) continue;

            int address;
            if (!projected.IsEmpty)
                address = GsLayout.ProjectedIndex(projected[x - start], four);
            else
            {
                var stq = stq0 * e0 + stq1 * e1 + stq2 * e2;
                float q = stq.GetElement(2);
                var uv = stq / (q == 0 ? area : q);
                var coord = Vector128.ConvertToInt32(uv * dimensions);
                int u = WrapU(ctx, coord.GetElement(0)), v = WrapV(ctx, coord.GetElement(1));
                address = GsLayout.Indexed(stride, u, v, four);
            }
            byte value = _vram[(texBase + (uint)(address >> 1)) & (VramSize - 1u)];
            int idx = four ? (value >> ((address & 1) * 4)) & 15 : value;
            if (!shaded.IsEmpty)
            {
                uint contribution = shaded[idx];
                if (contribution < 0x01000000) continue;
                int dest = (fbRow + fbColumns[x]) & (VramSize / 4 - 1);
                uint dst = pixels[dest];
                pixels[dest] = additive ? AddRgb(dst, contribution)
                    : (dst & 0xFF000000) | (contribution & 0xFFFFFF);
                continue;
            }
            uint tex = _indexedClut[idx];
            if (tex < 0x01000000) continue;

            uint src = Modulate(tex, (byte)(red >> 56), (byte)(green >> 56), (byte)(blue >> 56), 128);
            depths[zi] = depth;
            int pos = (fbRow + fbColumns[x]) & (VramSize / 4 - 1);
            pixels[pos] = (pixels[pos] & 0xFF000000) | (src & 0xFFFFFF);
        }
    }

    private static bool TopLeft(Vertex a, Vertex b, bool reverse) =>
        (a.Y == b.Y ? b.X < a.X : b.Y > a.Y) != reverse;

    private static uint Color(Vertex v) => PackRgba(v.R, v.G, v.B, v.A);

    // Share one pre-shaded CLUT across all worker bands for flat PSMT8
    // batches. IndependentRows has already excluded texture feedback.
    private bool PreparePalette8(int ctx)
    {
        if (_texPsm[ctx] != 0x13 || (EffectivePrim & 0x110) != 0x10 ||
            _testReg[ctx] != 0x5000D || !_zbufMask[ctx] ||
            _zFormat[ctx] is not (0x32 or 0x3A) || _fbMask[ctx] != 0xFF000000 ||
            (_batchBlends && (byte)_alphaReg[ctx] != 0x48)) return false;

        var first = _triangles![0].A;
        uint color = Color(first);
        for (int i = 0; i < _triangleCount; i++)
        {
            ref readonly var t = ref _triangles[i];
            if (t.Blend != _batchBlends || Color(t.A) != color ||
                Color(t.B) != color || Color(t.C) != color) return false;
        }
        ShadePalette(ctx, first, _palette8, _batchBlends);
        return true;
    }

    private void ShadePalette(int ctx, Vertex v2, Span<uint> palette, bool additive)
    {
        for (int i = 0; i < palette.Length; i++)
        {
            uint src = ApplyTextureFunction(ctx, _indexedClut[i], v2.R, v2.G, v2.B, v2.A);
            // ALPHA=0x48 adds a nonnegative source term to the destination.
            // Saturating the term first is exact, even for alpha > 128.
            palette[i] = additive ? BlendGeneral(ctx, 0, src) : src;
        }
    }

    // PSMT8H uses the high byte of a 32-bit pixel as a palette index.
    // When only alpha is writable, RGB interpolation and blending are dead.
    // Read each index immediately before writing, including for self-feedback.
    private void DrawAlphaSpan(int ctx, in Vertex a, in Vertex b, in Vertex c,
        int x, int end, int y, int e0, int e1, int e2, int dx0, int dx1, int dx2,
        ulong uvScale, ulong alphaScale)
    {
        ulong u = (ulong)((long)e0 * a.U + (long)e1 * b.U + (long)e2 * c.U);
        ulong v = (ulong)((long)e0 * a.V + (long)e1 * b.V + (long)e2 * c.V);
        ulong du = unchecked((ulong)((long)dx0 * a.U + (long)dx1 * b.U + (long)dx2 * c.U));
        ulong dv = unchecked((ulong)((long)dx0 * a.V + (long)dx1 * b.V + (long)dx2 * c.V));
        ulong alpha = ((uint)e0 * a.A + (uint)e1 * b.A + (uint)e2 * c.A) * alphaScale;
        ulong da = unchecked((ulong)(dx0 * a.A + dx1 * b.A + dx2 * c.A) * alphaScale);
        int row = (int)GsLayout.Address(_fbBase[ctx], _fbWidth[ctx], 0, y);
        var columns = GsLayout.FrameColumns;
        for (; x <= end; x++, u = unchecked(u + du), v = unchecked(v + dv), alpha = unchecked(alpha + da))
        {
            int tx = WrapU(ctx, (int)(Math.BigMul(u, uvScale, out _) >> 4));
            int ty = WrapV(ctx, (int)(Math.BigMul(v, uvScale, out _) >> 4));
            int src = (int)GsLayout.Address(_texBase[ctx], _texBufWidth[ctx], tx, ty);
            uint texAlpha = _indexedClut[_vram[src + 3]] >> 24;
            uint factor = alphaScale == 0 ? c.A : (uint)(alpha >> 56);
            int dst = (row + columns[x] * 4) & (VramSize - 1);
            _vram[dst + 3] = (byte)Math.Min(255u, texAlpha * factor >> 7);
        }
    }

    private void DrawRows(int ctx, Vertex v0, Vertex v1, Vertex v2,
        int minX, int maxX, int minY, int maxY, long area, bool flip, bool alphaBlend)
    {
        // Only one triangle owns a shared edge. Keep interpolation weights
        // unbiased so translucent strips do not blend twice on the diagonal.
        int min0 = TopLeft(v1, v2, flip) ? 0 : 1;
        int min1 = TopLeft(v2, v0, flip) ? 0 : 1;
        int min2 = TopLeft(v0, v1, flip) ? 0 : 1;

        uint baseAddr = _fbBase[ctx];
        int width = _fbWidth[ctx];
        bool textured = (EffectivePrim & (1u << 4)) != 0;
        bool useUv = (EffectivePrim & (1u << 8)) != 0;
        uint color = PackRgba(v2.R, v2.G, v2.B, v2.A);
        bool flatColor = color == PackRgba(v0.R, v0.G, v0.B, v0.A) && color == PackRgba(v1.R, v1.G, v1.B, v1.A);
        bool flatDepth = v0.Z == v1.Z && v0.Z == v2.Z;
        // Edge functions are affine. Step across each row by addition.
        // Screen coordinates are 12-bit after subtracting XYOFFSET, so the
        // edge values fit in signed 32 bits. Products below still need 64.
        int sign = flip ? -1 : 1;
        int dx0 = sign * (v2.Y - v1.Y), dx1 = sign * (v0.Y - v2.Y), dx2 = -dx0 - dx1;
        int dy0 = sign * (v1.X - v2.X), dy1 = sign * (v2.X - v0.X);
        int row0 = sign * (int)Edge(v1.X, v1.Y, v2.X, v2.Y, minX, minY);
        int row1 = sign * (int)Edge(v2.X, v2.Y, v0.X, v0.Y, minX, minY);
        bool indexed = textured && _texPsm[ctx] is 0x13 or 0x14;
        bool fourBit = _texPsm[ctx] == 0x14;
        bool discardTransparent = (_testReg[ctx] & 0x3FFF) == 0xD;
        bool ignoreDepth = (_testReg[ctx] & 0x10000) == 0 ||
            ((_testReg[ctx] & 0x70000) == 0x30000 && _zbufMask[ctx]);
        // For area <= 2^16 and 32-bit Z, n * area < 2^64. Rounding
        // 2^64 / area up adds less than 1/area to n / area, so the high
        // half of the product is the exact quotient. Area one has no interior.
        ulong depthScale = !flatDepth && !ignoreDepth && area is > 1 and <= 65536
            ? ulong.MaxValue / (ulong)area + 1 : 0;
        // GEQUAL with RGB_ONLY on alpha failure still tests depth for every
        // fragment. Reject hidden pixels before color and texture interpolation.
        ulong test = _testReg[ctx];
        bool earlyZ24 = (test & 0x7F00F) == 0x5300B && _zFormat[ctx] == 0x31 && _fbPsm[ctx] == 0;
        uint zBase = _zbufBase[ctx];
        // Weighted 14-bit UVs are below 2^38, so the high half gives
        // exact integer division for triangle areas up to 2^24.
        ulong uvScale = textured && useUv && area is > 1 and <= (1 << 24) &&
            _texPsm[ctx] == 0x1B && _texTcc[ctx] == 1 && _texTfx[ctx] == 0 &&
            _fbPsm[ctx] == 0 && _fbMask[ctx] == 0xFFFFFF && test == 0x30000 && _zbufMask[ctx]
            ? ulong.MaxValue / (ulong)area + 1 : 0;
        bool indexedZ16 = Vector128.IsHardwareAccelerated && (_clamp[ctx] & 10) == 0 && indexed && !useUv && _testReg[ctx] == 0x5000D &&
            _zFormat[ctx] is 0x32 or 0x3A && _fbPsm[ctx] == 0 && _fbMask[ctx] == 0xFF000000 &&
            area <= (1 << 24) && BitConverter.IsLittleEndian;
        bool indexedDepth = indexedZ16 && !alphaBlend && !_zbufMask[ctx] &&
            _texTcc[ctx] == 1 && _texTfx[ctx] == 0 && v0.A == 128 && v1.A == 128 && v2.A == 128;
        bool paletteDepth = indexedZ16 && (fourBit || _usePalette8) && flatColor && _zbufMask[ctx] &&
            (!alphaBlend || (byte)_alphaReg[ctx] == 0x48);
        // For 8-bit components n <= 255 * area. Using ceil(2^56 / area)
        // gives floor(n / area) exactly: 255 * area^2 < 2^56 for 12-bit
        // vertex spans. The product including rounding fits in a ulong.
        ulong reciprocal = flatColor && !indexedDepth ? 0 : ((1ul << 56) + (ulong)area - 1) / (ulong)area;
        if (flatColor && !textured && discardTransparent && v2.A == 0) return;
        bool solidBlend = flatColor && !textured && alphaBlend && v2.A <= 128 &&
            (byte)_alphaReg[ctx] == 0x44 && _fbPsm[ctx] == 0 && _testReg[ctx] == 0x3000D &&
            _zbufMask[ctx] && BitConverter.IsLittleEndian;
        int x0 = 0, y0 = 0, tileWidth = 0, tileHeight = 0;
        bool tile = (_clamp[ctx] & 15) == 5 && indexed && fourBit && flatColor && !useUv && alphaBlend && _fbPsm[ctx] == 0 &&
            _testReg[ctx] == 0x3000D && _zbufMask[ctx] && maxX - minX < 256 && area <= (1 << 24) &&
            v0.Q == 1 && v1.Q == 1 && v2.Q == 1 &&
            TileAxis(v0.X, v1.X, v2.X, v0.S, v1.S, v2.S, out x0, out tileWidth) &&
            TileAxis(v0.Y, v1.Y, v2.Y, v0.T, v1.T, v2.T, out y0, out tileHeight);
        Span<uint> palette = stackalloc uint[16];
        Span<int> columns = stackalloc int[tile ? maxX - minX + 1 : 0];
        if (tile || (paletteDepth && fourBit))
        {
            // TEX0 snapshots the CLUT. Shade it once but read texels live
            // because the texture and destination may share VRAM.
            ShadePalette(ctx, v2, palette, paletteDepth && alphaBlend);
        }
        if (tile)
        {
            int tw = _texWidth[ctx];
            for (int i = 0; i < columns.Length; i++)
                columns[i] = Math.Min((int)((float)(minX + i - x0) / tileWidth * tw), tw - 1);
        }
        for (int y = minY; y <= maxY; y++, row0 += dy0, row1 += dy1)
        {
            int e0 = row0, e1 = row1, e2 = (int)area - e0 - e1;
            int first = 0, last = maxX - minX;
            ClipEdge(e0 - min0, dx0, ref first, ref last);
            ClipEdge(e1 - min1, dx1, ref first, ref last);
            ClipEdge(e2 - min2, dx2, ref first, ref last);
            if (first > last) continue;
            if (solidBlend)
            {
                BlendSolidSpan(ctx, baseAddr, width, minX + first, minX + last, y, color);
                continue;
            }
            if (tile)
            {
                int th = _texHeight[ctx];
                int v = Math.Min((int)((float)(y - y0) / tileHeight * th), th - 1);
                DrawTileSpan(ctx, palette, columns.Slice(first, last - first + 1), minX + first, y, v);
                continue;
            }
            e0 += first * dx0;
            e1 += first * dx1;
            e2 += first * dx2;
            if (uvScale != 0)
            {
                DrawAlphaSpan(ctx, v0, v1, v2, minX + first, minX + last, y,
                    e0, e1, e2, dx0, dx1, dx2, uvScale, reciprocal);
                continue;
            }
            if (indexedDepth || paletteDepth)
            {
                DrawIndexedSpan(ctx, v0, v1, v2, minX + first, minX + last, y,
                    e0, e1, e2, dx0, dx1, dx2, area, reciprocal, depthScale,
                    !paletteDepth ? default : fourBit ? palette : _palette8, alphaBlend);
                continue;
            }
            for (int x = minX + first; x <= minX + last; x++, e0 += dx0, e1 += dx1, e2 += dx2)
            {
                long w0 = e0, w1 = e1, w2 = e2;
                uint z = v2.Z;
                if (!flatDepth && !ignoreDepth)
                {
                    ulong n = (ulong)(w0 * v0.Z + w1 * v1.Z + w2 * v2.Z);
                    z = depthScale != 0 ? (uint)Math.BigMul(n, depthScale, out _) : (uint)(n / (ulong)area);
                }
                int depthOffset = 0;
                uint previous = 0;
                if (earlyZ24)
                {
                    z &= 0xFFFFFF;
                    depthOffset = (int)GsLayout.Address(zBase, width, x, y, 0x31);
                    previous = BinaryPrimitives.ReadUInt32LittleEndian(_vram.AsSpan(depthOffset, 4));
                    if (z < (previous & 0xFFFFFF)) continue;
                }
                uint srcRgba = color;
                byte r = v2.R, g = v2.G, b = v2.B, a = v2.A;
                if (!flatColor)
                {
                    // XYOFFSET may change between vertices, increasing the span.
                    if (area > (1 << 24))
                    {
                        r = (byte)((w0 * v0.R + w1 * v1.R + w2 * v2.R) / area);
                        g = (byte)((w0 * v0.G + w1 * v1.G + w2 * v2.G) / area);
                        b = (byte)((w0 * v0.B + w1 * v1.B + w2 * v2.B) / area);
                        a = (byte)((w0 * v0.A + w1 * v1.A + w2 * v2.A) / area);
                    }
                    else
                    {
                        r = (byte)((ulong)(w0 * v0.R + w1 * v1.R + w2 * v2.R) * reciprocal >> 56);
                        g = (byte)((ulong)(w0 * v0.G + w1 * v1.G + w2 * v2.G) * reciprocal >> 56);
                        b = (byte)((ulong)(w0 * v0.B + w1 * v1.B + w2 * v2.B) * reciprocal >> 56);
                        a = (byte)((ulong)(w0 * v0.A + w1 * v1.A + w2 * v2.A) * reciprocal >> 56);
                    }
                    srcRgba = PackRgba(r, g, b, a);
                }

                if (textured)
                {
                    int u, v;
                    if (useUv)
                    {
                        u = (int)((w0 * v0.U + w1 * v1.U + w2 * v2.U) / area) >> 4;
                        v = (int)((w0 * v0.V + w1 * v1.V + w2 * v2.V) / area) >> 4;
                    }
                    else
                    {
                        // Divide after interpolation. The common area factor cancels.
                        float q = w0 * v0.Q + w1 * v1.Q + w2 * v2.Q;
                        if (q == 0) q = area;
                        float s = (w0 * v0.S + w1 * v1.S + w2 * v2.S) / q;
                        float t = (w0 * v0.T + w1 * v1.T + w2 * v2.T) / q;
                        u = (int)(s * _texWidth[ctx]);
                        v = (int)(t * _texHeight[ctx]);
                    }
                    uint tex;
                    if (indexed)
                    {
                        u = WrapU(ctx, u);
                        v = WrapV(ctx, v);
                        int idx = fourBit ? ReadVramPixel4(_texBase[ctx], _texBufWidth[ctx], u, v)
                                          : ReadVramPixel8(_texBase[ctx], _texBufWidth[ctx], u, v);
                        tex = _indexedClut[idx];
                    }
                    else tex = SampleTexture32(ctx, u, v);
                    srcRgba = ApplyTextureFunction(ctx, tex, r, g, b, a);
                }

                if (discardTransparent && srcRgba < 0x01000000) continue;
                if (earlyZ24)
                {
                    bool pass = (srcRgba >> 24) >= (byte)(test >> 4);
                    if (pass && !_zbufMask[ctx])
                        BinaryPrimitives.WriteUInt32LittleEndian(_vram.AsSpan(depthOffset, 4), (previous & 0xFF000000) | z);
                    uint mask = _fbMask[ctx] | (pass ? 0u : 0xFF000000u);
                    CommitColor32(ctx, baseAddr, width, x, y, srcRgba, alphaBlend, mask);
                    continue;
                }
                CommitPixel(ctx, baseAddr, width, x, y, z, srcRgba, alphaBlend);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Edge(int ax, int ay, int bx, int by, int cx, int cy) =>
        (long)(cx - ax) * (by - ay) - (long)(cy - ay) * (bx - ax);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool PassesDestinationAlpha(int ctx, int x, int y, ulong test)
    {
        if ((test & 0x4000) == 0 || _fbPsm[ctx] == 1) return true;
        uint dst = ReadFrame(ctx, _fbBase[ctx], _fbWidth[ctx], x, y);
        return (dst >> 31) == ((test >> 15) & 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PlotPixel(int ctx, int x, int y, byte r, byte g, byte b, byte a)
    {
        if (x < _scax0[ctx] || x > _scax1[ctx] || y < _scay0[ctx] || y > _scay1[ctx])
            return;
        if (PassesDestinationAlpha(ctx, x, y, _testReg[ctx]))
            WriteFramePixel32(ctx, _fbBase[ctx], _fbWidth[ctx], x, y, PackRgba(r, g, b, a));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SurfaceMask(uint format) => (format & 0xF) switch
    {
        1 => 0xFFFFFFu,
        2 or 10 => 0xFFFFu,
        _ => uint.MaxValue
    };

    private uint ReadSurface(uint start, int stride, int x, int y, uint format) =>
        (format & 2) != 0 ? ReadVramPixel16(start, stride, x, y, format)
                          : ReadVramPixel32(start, stride, x, y, format) & SurfaceMask(format);

    private void WriteSurface(uint start, int stride, int x, int y, uint format, uint pixel)
    {
        if ((format & 2) != 0)
            WriteVramPixel16(start, stride, x, y, (ushort)pixel, format);
        else
        {
            if ((format & 15) == 1)
                pixel = (pixel & 0xFFFFFF) | (ReadVramPixel32(start, stride, x, y, format) & 0xFF000000);
            WriteVramPixel32(start, stride, x, y, pixel, format);
        }
    }

    private uint ReadFrame(int ctx, uint start, int stride, int x, int y)
    {
        uint format = _fbPsm[ctx];
        uint pixel = ReadSurface(start, stride, x, y, format);
        return (format & 2) != 0 ? ExpandRgb5551((ushort)pixel)
            : format == 1 ? pixel | 0x80000000 : pixel;
    }

    private static uint Pack5551(uint c) => ((c >> 3) & 31) | ((c >> 6) & 0x3E0)
        | ((c >> 9) & 0x7C00) | ((c >> 16) & 0x8000);

    private void WriteFramePixel32(int ctx, uint start, int stride, int x, int y, uint rgba, bool rgbOnly = false)
    {
        uint format = _fbPsm[ctx];
        uint mask = _fbMask[ctx] | (rgbOnly ? 0xFF000000u : 0);
        if (mask == uint.MaxValue) return;
        if ((format & 2) != 0)
        {
            rgba = Pack5551(rgba);
            mask = Pack5551(mask);
        }
        if (mask != 0)
            rgba = (ReadSurface(start, stride, x, y, format) & mask) | (rgba & ~mask);
        WriteSurface(start, stride, x, y, format, rgba);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PackRgba(byte r, byte g, byte b, byte a) =>
        (uint)(r | (g << 8) | (b << 16) | (a << 24));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExpandRgb5551(ushort px16)
    {
        byte r = (byte)((px16 & 0x1F) << 3);
        byte g = (byte)(((px16 >> 5) & 0x1F) << 3);
        byte b = (byte)(((px16 >> 10) & 0x1F) << 3);
        byte a = (byte)((px16 & 0x8000) != 0 ? 0x80 : 0x00);
        return PackRgba(r, g, b, a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteVramPixel32(uint baseAddr, int stridePixels, int x, int y, uint rgba, uint format = 0x00)
    {
        if (x < 0 || y < 0) return;
        uint byteOff = GsLayout.Address(baseAddr, stridePixels, x, y, format);
        BinaryPrimitives.WriteUInt32LittleEndian(_vram.AsSpan((int)byteOff, 4), rgba);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort ReadVramPixel16(uint baseAddr, int stridePixels, int x, int y, uint format = 0x02)
    {
        if (x < 0 || y < 0) return 0;
        uint byteOff = GsLayout.Address(baseAddr, stridePixels, x, y, format);
        return (ushort)(_vram[byteOff] | (_vram[byteOff + 1] << 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteVramPixel16(uint baseAddr, int stridePixels, int x, int y, ushort px16, uint format = 0x02)
    {
        if (x < 0 || y < 0) return;
        uint byteOff = GsLayout.Address(baseAddr, stridePixels, x, y, format);
        _vram[byteOff] = (byte)px16;
        _vram[byteOff + 1] = (byte)(px16 >> 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadVramPixel8(uint baseAddr, int stridePixels, int x, int y)
    {
        if (x < 0 || y < 0) return 0;
        uint byteOff = (baseAddr + (uint)(GsLayout.Indexed(stridePixels, x, y, false) >> 1)) & (VramSize - 1u);
        return _vram[byteOff];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteVramPixel8(uint baseAddr, int stridePixels, int x, int y, byte px8)
    {
        if (x < 0 || y < 0) return;
        uint byteOff = (baseAddr + (uint)(GsLayout.Indexed(stridePixels, x, y, false) >> 1)) & (VramSize - 1u);
        _vram[byteOff] = px8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadVramPixel4(uint baseAddr, int stridePixels, int x, int y)
    {
        if (x < 0 || y < 0) return 0;
        int idx = GsLayout.Indexed(stridePixels, x, y, true);
        uint byteOff = (baseAddr + (uint)(idx >> 1)) & (VramSize - 1u);
        return (byte)((idx & 1) == 0 ? (_vram[byteOff] & 0xFu) : ((_vram[byteOff] >> 4) & 0xFu));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteVramPixel4(uint baseAddr, int stridePixels, int x, int y, byte px4)
    {
        if (x < 0 || y < 0) return;
        int idx = GsLayout.Indexed(stridePixels, x, y, true);
        uint byteOff = (baseAddr + (uint)(idx >> 1)) & (VramSize - 1u);
        if ((idx & 1) == 0)
            _vram[byteOff] = (byte)((_vram[byteOff] & 0xF0) | (px4 & 0x0F));
        else
            _vram[byteOff] = (byte)((_vram[byteOff] & 0x0F) | ((px4 & 0x0F) << 4));
    }

    public string GetDebugSummary()
    {
        Flush();
        int fbNonZero = 0, texNonZero = 0;
        for (int i = 0; i < _vram.Length; i += 4)
        {
            if (_vram[i] != 0 || _vram[i + 1] != 0 || _vram[i + 2] != 0)
            {
                if (i < 640 * 448 * 4) fbNonZero++;
                else texNonZero++;
            }
        }
        return $"PMODE=0x{Pmode:X} SMODE2=0x{Smode2:X} DISPFB1=0x{DispFb1:X} DISP1=0x{Display1:X} DISPFB2=0x{DispFb2:X} DISP2=0x{Display2:X} FB0(base=0x{_fbBase[0]:X},w={_fbWidth[0]},psm={_fbPsm[0]},msk=0x{_fbMask[0]:X}) OFF0=({_xyOffX[0]>>4},{_xyOffY[0]>>4}) SC0=({_scax0[0]}..{_scax1[0]},{_scay0[0]}..{_scay1[0]}) FB_px={fbNonZero} TEX_px={texNonZero} LastPrim=0x{EffectivePrim:X}(type={EffectivePrim&7},tme={(EffectivePrim>>4)&1},abe={(EffectivePrim>>6)&1},texPsm=0x{_texPsm[0]:X})";
    }

    public ReadOnlySpan<byte> GetFrameBufferBgra32(out int width, out int height, out int stride)
    {
        Flush();
        width = DefaultWidth;
        height = DefaultHeight;
        stride = DefaultWidth * 4;

        // Choose active circuit (EN2 or EN1) from PMODE; fall back to DispFb1/fb0
        bool en1 = (Pmode & 1ul) != 0;
        bool en2 = (Pmode & 2ul) != 0;
        ulong dispFb = en2 ? DispFb2 : DispFb1;
        ulong display = en2 ? Display2 : Display1;

        uint baseAddr = (uint)(dispFb & 0x1FFu) * 8192u;
        int fbw = (int)((dispFb >> 9) & 0x3Fu) * 64;
        if (fbw <= 0) fbw = _fbWidth[0];
        int dbx = (int)((dispFb >> 32) & 0x7FFu);
        int dby = (int)((dispFb >> 43) & 0x7FFu);

        if (!en1 && !en2 && PrimitivesDrawn == 0)
        {
            // Fill with BGCOLOR when no circuit is enabled yet
            byte r = (byte)(BgColor & 0xFFu);
            byte g = (byte)((BgColor >> 8) & 0xFFu);
            byte b = (byte)((BgColor >> 16) & 0xFFu);
            uint bgra = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
            if (!BitConverter.IsLittleEndian) bgra = BinaryPrimitives.ReverseEndianness(bgra);
            MemoryMarshal.Cast<byte, uint>(_frameBuffer).Fill(bgra);
            return _frameBuffer;
        }

        // Decode DISPLAY1/DISPLAY2 dimensions and SMODE2 interlace field/frame mode
        int magh = (int)((display >> 23) & 0xFu) + 1;
        int magv = (int)((display >> 27) & 0x3u) + 1;
        int dw = (int)((display >> 32) & 0xFFFu);
        int dh = (int)((display >> 44) & 0x7FFu);

        int srcWidth = dw > 0 ? Math.Clamp((dw + 1) / magh, 64, 1280) : width;
        int dispHeight = dh > 0 ? Math.Clamp((dh + 1) / magv, 64, 1024) : height;

        bool interlace = (Smode2 & 1ul) != 0;
        int srcHeight = dispHeight;
        // Half-height field rendering (e.g. OSDSYS 640x224 scissor) stretches cleanly to 448 lines
        if (interlace && srcHeight > 256 && _scay1[0] > 0 && _scay1[0] <= 256)
            srcHeight = _scay1[0] + 1;

        uint dispPsm = (uint)((dispFb >> 15) & 0x1Fu);
        bool is16Bit = dispPsm is 0x02 or 0x0A;

        // Scanout typically uses 640-wide 32-bit pages with no X scaling.
        if (!is16Bit && srcWidth == width && BitConverter.IsLittleEndian)
        {
            if ((dbx & 7) == 0 && Vector128.IsHardwareAccelerated)
            {
                ScanoutBlocks(baseAddr, fbw, dbx, dby, srcHeight);
                return _frameBuffer;
            }
            var pixels = MemoryMarshal.Cast<byte, uint>(_frameBuffer);
            var vram = MemoryMarshal.Cast<byte, uint>(_vram);
            for (int y = 0; y < height; y++)
            {
                int sy = dby + (y * srcHeight) / height;
                for (int x = 0; x < width; x++)
                {
                    uint rgba = vram[(int)(GsLayout.Address(baseAddr, fbw, dbx + x, sy) >> 2)];
                    pixels[y * width + x] = 0xFF000000 | ((rgba & 255) << 16) | (rgba & 0xFF00) | ((rgba >> 16) & 255);
                }
            }
            return _frameBuffer;
        }

        for (int y = 0; y < height; y++)
        {
            int dstRow = y * stride;
            int sy = dby + (y * srcHeight) / height;
            for (int x = 0; x < width; x++)
            {
                int sx = dbx + (x * srcWidth) / width;
                int dst = dstRow + x * 4;
                if (is16Bit)
                {
                    uint rgba = ExpandRgb5551(ReadVramPixel16(baseAddr, fbw, sx, sy, dispPsm));
                    _frameBuffer[dst] = (byte)(rgba >> 16);     // B
                    _frameBuffer[dst + 1] = (byte)(rgba >> 8);  // G
                    _frameBuffer[dst + 2] = (byte)rgba;         // R
                    _frameBuffer[dst + 3] = 0xFF;               // A
                }
                else
                {
                    uint src = GsLayout.Address(baseAddr, fbw, sx, sy);
                    _frameBuffer[dst] = _vram[src + 2];     // B
                    _frameBuffer[dst + 1] = _vram[src + 1]; // G
                    _frameBuffer[dst + 2] = _vram[src];     // R
                    _frameBuffer[dst + 3] = 0xFF;           // A
                }
            }
        }

        return _frameBuffer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> SwapRedBlue(Vector128<byte> pixels, Vector128<byte> mask) =>
        Ssse3.IsSupported ? Ssse3.Shuffle(pixels, mask) : Vector128.Shuffle(pixels, mask);

    private void ScanoutBlocks(uint start, int stride, int left, int top, int srcHeight)
    {
        // A PSMCT32 block stores each row as four pairs 16 bytes apart.
        // The aligned 8-pixel group stays inside one 256-byte block even
        // when adjacent pages wrap around the end of VRAM.
        var pairs = MemoryMarshal.Cast<byte, ulong>(_vram);
        var output = MemoryMarshal.Cast<byte, Vector128<uint>>(_frameBuffer);
        var shuffle = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        var alpha = Vector128.Create(0xFF000000u);
        int dst = 0;
        for (int y = 0; y < DefaultHeight; y++)
        {
            int sy = top + y * srcHeight / DefaultHeight;
            for (int x = 0; x < DefaultWidth; x += 8)
            {
                int i = (int)(GsLayout.Address(start, stride, left + x, sy) >> 3);
                var lo = Vector128.Create(pairs[i], pairs[i + 2]);
                var hi = Vector128.Create(pairs[i + 4], pairs[i + 6]);
                output[dst++] = SwapRedBlue(lo.AsByte(), shuffle).AsUInt32() | alpha;
                output[dst++] = SwapRedBlue(hi.AsByte(), shuffle).AsUInt32() | alpha;
            }
        }
    }

    public void Dispose()
    {
        var queue = _queue;
        _queue = null;
        try { queue?.Dispose(); }
        finally
        {
            _gpu?.Dispose();
            _gpu = null;
        }
    }
}
