using System.Runtime.InteropServices;

namespace EutherEmotion.Core.Video;

[StructLayout(LayoutKind.Sequential)]
public struct GsGpuVertex
{
    public float X;
    public float Y;
    public float Z;
    public byte R;
    public byte G;
    public byte B;
    public byte A;
}

/// <summary>
/// Hardware-accelerated GS backend command batcher implementing IGsRenderer.
/// Collects triangle/sprite draw calls into a zero-allocation vertex buffer for
/// OpenGL/Vulkan presentation in EutherDrive.UI, while automatically falling back
/// to SoftwareGsRenderer for BGRA32 readback / headless mode.
/// </summary>
public sealed class HardwareGsRenderer : IGsRenderer
{
    private const int MaxVertices = 65536;

    private readonly SoftwareGsRenderer _softwareFallback = new();
    private readonly GsGpuVertex[] _vertices = new GsGpuVertex[MaxVertices];
    private int _vertexCount;

    private uint _prim;
    private byte _r = 0x80, _g = 0x80, _b = 0x80, _a = 0x80;
    private readonly int[] _xyOffX = new int[2];
    private readonly int[] _xyOffY = new int[2];
    private readonly GsGpuVertex[] _vQueue = new GsGpuVertex[3];
    private int _qCount;

    public delegate void GsFlushTrianglesHandler(ReadOnlySpan<GsGpuVertex> vertices, int width, int height);

    /// <summary>
    /// Optional GPU flush callback invoked by EutherDrive.UI's OpenGL/Vulkan surface
    /// to upload and render the batched triangle list directly on the host GPU.
    /// </summary>
    public GsFlushTrianglesHandler? OnFlushTriangles { get; set; }

    public int PendingVertexCount => _vertexCount;
    public long TotalBatchedTriangles { get; private set; }

    public void Reset()
    {
        _softwareFallback.Reset();
        _vertexCount = 0;
        _prim = 0;
        _r = _g = _b = _a = 0x80;
        _xyOffX[0] = _xyOffX[1] = 0;
        _xyOffY[0] = _xyOffY[1] = 0;
        _qCount = 0;
        TotalBatchedTriangles = 0;
    }

    public ulong ReadPrivilegedRegister(uint paddr) => _softwareFallback.ReadPrivilegedRegister(paddr);

    public void WritePrivilegedRegister(uint paddr, ulong value) => _softwareFallback.WritePrivilegedRegister(paddr, value);

    public void OnVBlank() => _softwareFallback.OnVBlank();

    public void WriteInternalRegister(byte reg, ulong value)
    {
        // Always mirror to software fallback so VRAM readbacks / headless dumps stay exact
        _softwareFallback.WriteInternalRegister(reg, value);

        switch (reg)
        {
            case 0x00: // PRIM
                _prim = (uint)(value & 0x7FFu);
                _qCount = 0;
                break;
            case 0x01: // RGBAQ
                _r = (byte)(value & 0xFFu);
                _g = (byte)((value >> 8) & 0xFFu);
                _b = (byte)((value >> 16) & 0xFFu);
                _a = (byte)((value >> 24) & 0xFFu);
                break;
            case 0x04: // XYZF2
            case 0x05: // XYZ2
                PushVertex(value, kick: true);
                break;
            case 0x0C: // XYZF3
            case 0x0D: // XYZ3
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
        }
    }

    private void PushVertex(ulong xyz, bool kick)
    {
        int ctx = (int)((_prim >> 9) & 1u);
        float x = ((int)(xyz & 0xFFFFu) - _xyOffX[ctx]) / 16.0f;
        float y = ((int)((xyz >> 16) & 0xFFFFu) - _xyOffY[ctx]) / 16.0f;
        float z = (uint)(xyz >> 32);

        var v = new GsGpuVertex { X = x, Y = y, Z = z, R = _r, G = _g, B = _b, A = _a };
        if (_qCount < 3)
        {
            _vQueue[_qCount++] = v;
        }
        else
        {
            _vQueue[0] = _vQueue[1];
            _vQueue[1] = _vQueue[2];
            _vQueue[2] = v;
        }

        if (!kick) return;

        uint primType = _prim & 7u;
        switch (primType)
        {
            case 3: // Triangle
            case 4: // Triangle Strip
            case 5: // Triangle Fan
                if (_qCount >= 3)
                {
                    EmitTriangle(_vQueue[0], _vQueue[1], _vQueue[2]);
                    if (primType == 3) _qCount = 0;
                    else if (primType == 4) { _vQueue[0] = _vQueue[1]; _vQueue[1] = _vQueue[2]; _qCount = 2; }
                    else { _vQueue[1] = _vQueue[2]; _qCount = 2; }
                }
                break;

            case 6: // Sprite -> 2 GPU triangles
                if (_qCount >= 2)
                {
                    var v0 = _vQueue[0];
                    var v1 = _vQueue[1];
                    var tl = new GsGpuVertex { X = v0.X, Y = v0.Y, Z = v1.Z, R = v1.R, G = v1.G, B = v1.B, A = v1.A };
                    var tr = new GsGpuVertex { X = v1.X, Y = v0.Y, Z = v1.Z, R = v1.R, G = v1.G, B = v1.B, A = v1.A };
                    var bl = new GsGpuVertex { X = v0.X, Y = v1.Y, Z = v1.Z, R = v1.R, G = v1.G, B = v1.B, A = v1.A };
                    var br = new GsGpuVertex { X = v1.X, Y = v1.Y, Z = v1.Z, R = v1.R, G = v1.G, B = v1.B, A = v1.A };
                    EmitTriangle(tl, tr, br);
                    EmitTriangle(tl, br, bl);
                    _qCount = 0;
                }
                break;
        }
    }

    private void EmitTriangle(in GsGpuVertex a, in GsGpuVertex b, in GsGpuVertex c)
    {
        if (_vertexCount + 3 > MaxVertices)
            Flush();

        _vertices[_vertexCount++] = a;
        _vertices[_vertexCount++] = b;
        _vertices[_vertexCount++] = c;
        TotalBatchedTriangles++;
    }

    public void Flush()
    {
        if (_vertexCount > 0)
        {
            OnFlushTriangles?.Invoke(_vertices.AsSpan(0, _vertexCount), SoftwareGsRenderer.DefaultWidth, SoftwareGsRenderer.DefaultHeight);
            _vertexCount = 0;
        }
    }

    public ReadOnlySpan<byte> GetFrameBufferBgra32(out int width, out int height, out int stride)
    {
        Flush();
        return _softwareFallback.GetFrameBufferBgra32(out width, out height, out stride);
    }

    public void Dispose() => _softwareFallback.Dispose();
}
