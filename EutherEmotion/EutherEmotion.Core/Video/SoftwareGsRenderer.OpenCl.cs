using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace EutherEmotion.Core.Video;

public sealed partial class SoftwareGsRenderer
{
    private bool _useGpu = OperatingSystem.IsLinux() && BitConverter.IsLittleEndian &&
        Vector128.IsHardwareAccelerated && Environment.GetEnvironmentVariable("EUTHEREMOTION_GPU") == "1";
    private OpenClPalette? _gpu;
    private long _gpuBatches;
    public long GpuReusedBytes { get { Flush(); return _gpu?.ReusedBytes ?? 0; } }
    public long GpuFilledBytes { get { Flush(); return _gpu?.FilledBytes ?? 0; } }
    public long GpuUploadedBytes { get { Flush(); return _gpu?.UploadedBytes ?? 0; } }
    public long GpuBatchCount { get { Flush(); return _gpuBatches; } }

    // Blittable, 32-bit fields only. See Palette.cl for the matching declarations.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PaletteTriangle
    {
        public int Left, Right, Top, Bottom;
        public int X0, Y0, X1, Y1, X2, Y2, Sign, Area, Min0, Min1, Min2;
        public uint Z0, Z1, Z2;
        public float S0, T0, Q0, S1, T1, Q1, S2, T2, Q2;
        public int BlendEnabled;
        public fixed uint Colors[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaletteState
    {
        public uint Fb, Zb, Tex;
        public int Stride, ZMap, Tw, Th, TexStride, Count, Top, EightBit, WriteDepth, Z24, AlphaRef, Blend, Fix, ClampModes;
    }

    // Called only after IndependentRows proved non-overlap and page bounds.
    private unsafe bool TryGpuPalette(int ctx)
    {
        if (!_useGpu || _estimatedPixels < 65536 || (EffectivePrim & 0x110) != 0x10 ||
            _texPsm[ctx] is not (0x13 or 0x14)) return false;
        bool writeDepth = !_zbufMask[ctx], eightBit = _texPsm[ctx] == 0x13;
        bool z24 = _zFormat[ctx] == 0x31;
        if (z24)
        {
            // GEQUAL with RGB_ONLY on alpha failure. Z24 shares the color
            // page layout and preserves the high byte of every depth word.
            if ((_testReg[ctx] & 0x7F00F) != 0x5300B || _fbMask[ctx] != 0 ||
                _texTcc[ctx] != 1 || _texTfx[ctx] != 0) return false;
        }
        else if (_testReg[ctx] != 0x5000D || _zFormat[ctx] is not (0x32 or 0x3A) ||
                 _fbMask[ctx] != 0xFF000000) return false;
        else if (writeDepth)
        {
            // Returning both surfaces costs more than CPU bands on sparse
            // draws. Reserve writable Z for larger batches.
            if (_estimatedPixels < 131072 || _batchBlends || _texTcc[ctx] != 1 || _texTfx[ctx] != 0) return false;
        }
        else if ((eightBit && !_usePalette8) || (_batchBlends && (byte)_alphaReg[ctx] != 0x48))
            return false;

        // Keep STQ finite even after weighting, and conversion in Int32 range.
        static bool Safe(Vertex v) => v.Q is >= 1e-12f and <= 1e12f &&
            MathF.Abs(v.S) <= 128 * v.Q && MathF.Abs(v.T) <= 128 * v.Q;

        for (int i = 0; i < _triangleCount; i++)
        {
            ref readonly var t = ref _triangles![i];
            if ((writeDepth || z24) ? t.A.A != 128 || t.B.A != 128 || t.C.A != 128
                : Color(t.A) != Color(t.C) || Color(t.B) != Color(t.C)) return false;
            if (t.Area > 1 << 24 ||
                !Safe(t.A) || !Safe(t.B) || !Safe(t.C)) return false;
        }

        try
        {
            if (_gpu == null)
            {
                _gpu = new OpenClPalette(_triangles!.Length);
                _gpu.Initialize();
            }
            // Neutral modulation applies CSA and CSM ordering while preserving
            // the texel. The kernel modulates it after interpolating RGB.
            if (writeDepth || z24)
                ShadePalette(ctx, new Vertex { R = 128, G = 128, B = 128, A = 128 },
                    _palette8.AsSpan(0, eightBit ? 256 : 16), false);
            for (int i = 0; i < _triangleCount; i++)
            {
                ref readonly var t = ref _triangles![i];
                var (a, b, c) = (t.A, t.B, t.C);
                PaletteTriangle p = new()
                {
                    BlendEnabled = t.Blend ? 1 : 0,
                    Left = t.Left, Right = t.Right, Top = t.Top, Bottom = t.Bottom,
                    X0 = a.X, Y0 = a.Y, X1 = b.X, Y1 = b.Y, X2 = c.X, Y2 = c.Y,
                    Sign = t.Flip ? -1 : 1, Area = (int)t.Area,
                    Min0 = TopLeft(b, c, t.Flip) ? 0 : 1,
                    Min1 = TopLeft(c, a, t.Flip) ? 0 : 1,
                    Min2 = TopLeft(a, b, t.Flip) ? 0 : 1,
                    Z0 = a.Z, Z1 = b.Z, Z2 = c.Z,
                    S0 = a.S, T0 = a.T, Q0 = a.Q,
                    S1 = b.S, T1 = b.T, Q1 = b.Q,
                    S2 = c.S, T2 = c.T, Q2 = c.Q
                };
                if (writeDepth || z24)
                {
                    p.Colors[0] = Color(a);
                    p.Colors[1] = Color(b);
                    p.Colors[2] = Color(c);
                }
                else if (!eightBit) ShadePalette(ctx, c, new Span<uint>(p.Colors, 16), t.Blend);
                _gpu.Triangles[i] = p;
            }
            _gpu.Draw(_vram, _right, _bottom, new PaletteState
            {
                Fb = _fbBase[ctx], Zb = _zbufBase[ctx], Tex = _texBase[ctx],
                Stride = _fbWidth[ctx] >> 6, ZMap = _zFormat[ctx] == 0x32 ? 2048 : 6144,
                Tw = _texWidth[ctx], Th = _texHeight[ctx], TexStride = _texBufWidth[ctx] >> 7,
                Count = _triangleCount, Top = _top, EightBit = eightBit ? 1 : 0,
                WriteDepth = writeDepth ? 1 : 0, Z24 = z24 ? 1 : 0,
                AlphaRef = (byte)(_testReg[ctx] >> 4), Blend = (byte)_alphaReg[ctx],
                Fix = (byte)(_alphaReg[ctx] >> 32), ClampModes = (int)(_clamp[ctx] & 15)
            }, _palette8);
            _gpuBatches++;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or InvalidOperationException)
        {
            Console.Error.WriteLine($"GS OpenCL disabled, using CPU. {ex.Message}");
            _gpu?.Dispose();
            _gpu = null;
            _useGpu = false;
            return false;
        }
    }

    private sealed unsafe class OpenClPalette(int capacity) : IDisposable
    {
        public readonly PaletteTriangle[] Triangles = new PaletteTriangle[capacity];
        // GS surfaces start on 256-byte boundaries. Keep a byte-exact mirror
        // of initialized device blocks, including the last draw's readback.
        private readonly byte[] _mirror = new byte[VramSize];
        private readonly byte[] _valid = new byte[VramSize / 256];
        public long ReusedBytes, FilledBytes, UploadedBytes;

        public void Reset()
        {
            Array.Clear(_valid);
            ReusedBytes = FilledBytes = UploadedBytes = 0;
        }

        private nint _context, _queue, _program, _kernel, _ram, _maps, _batch, _colors;

        private static void Check(int error, [System.Runtime.CompilerServices.CallerArgumentExpression("error")] string? call = null)
        {
            if (error != 0) throw new InvalidOperationException($"{call} returned OpenCL error {error}");
        }

        public void Initialize()
        {
            nint* platforms = stackalloc nint[16];
            Check(clGetPlatformIDs(16, platforms, out uint count));
            nint device = 0;
            for (int i = 0; i < Math.Min(count, 16u); i++)
                if (clGetDeviceIDs(platforms[i], 4, 1, &device, null) == 0) break;
            if (device == 0) throw new InvalidOperationException("No OpenCL GPU");
            _context = clCreateContext(0, 1, &device, 0, 0, out int err);
            Check(err);
            _queue = clCreateCommandQueue(_context, device, 0, out err);
            Check(err);
            using var stream = typeof(OpenClPalette).Assembly.GetManifestResourceStream("EutherEmotion.Core.Video.Palette.cl")
                ?? throw new InvalidOperationException("Missing palette kernel");
            using var reader = new StreamReader(stream);
            fixed (byte* code = System.Text.Encoding.UTF8.GetBytes(reader.ReadToEnd() + "\0"))
                _program = clCreateProgramWithSource(_context, 1, &code, null, out err);
            Check(err);
            Check(clBuildProgram(_program, 1, &device, "-cl-fp32-correctly-rounded-divide-sqrt", 0, 0));
            _kernel = clCreateKernel(_program, "palette", out err);
            Check(err);

            _ram = Buffer(VramSize);
            ushort[] maps = GsLayout.PaletteMaps();
            _maps = Buffer(maps.Length * 2);
            fixed (ushort* ptr = maps)
                Check(clEnqueueWriteBuffer(_queue, _maps, 1, 0, (nuint)(maps.Length * 2), ptr, 0, 0, 0));
            _batch = Buffer(Triangles.Length * sizeof(PaletteTriangle));
            _colors = Buffer(256 * sizeof(uint));
            SetBuffer(0, _ram);
            SetBuffer(1, _maps);
            SetBuffer(2, _batch);
            SetBuffer(4, _colors);
        }

        private nint Buffer(int size)
        {
            nint buffer = clCreateBuffer(_context, 1, (nuint)size, 0, out int err);
            Check(err);
            return buffer;
        }

        private void SetBuffer(uint index, nint buffer) =>
            Check(clSetKernelArg(_kernel, index, (nuint)sizeof(nint), &buffer));

        private void QueueUpload(nint buffer, uint offset, int size, void* src) =>
            Check(clEnqueueWriteBuffer(_queue, buffer, 0, offset, (nuint)size, src, 0, 0, 0));

        // IndependentRows guarantees disjoint, bounded inputs. Compare actual
        // bytes because callers can mutate VRAM directly through the public span.
        private void PrepareSurface(byte* ram, uint offset, int size, bool readBack)
        {
            var valid = _valid.AsSpan((int)offset / 256, size / 256);
            var source = new ReadOnlySpan<byte>(ram + offset, size);
            var mirror = _mirror.AsSpan((int)offset, size);
            if (!valid.Contains((byte)0) && source.SequenceEqual(mirror))
            {
                ReusedBytes += size;
                return;
            }

            var words = MemoryMarshal.Cast<byte, uint>(source);
            uint pattern = words[0];
            if (!words.ContainsAnyExcept(pattern))
            {
                Check(clEnqueueFillBuffer(_queue, _ram, &pattern, sizeof(uint), offset, (nuint)size, 0, 0, 0));
                FilledBytes += size;
            }
            else
            {
                QueueUpload(_ram, offset, size, ram + offset);
                UploadedBytes += size;
            }
            // Read-only inputs have no later readback. A failed submission
            // discards this entire OpenCL instance before the next draw.
            if (!readBack) source.CopyTo(mirror);
            valid.Fill(1);
        }

        public void Draw(byte[] ram, int right, int bottom, PaletteState g, uint[] palette8)
        {
            int columns = (right >> 6) + 1;
            int bytes = ((bottom >> 5) * g.Stride + columns) * 8192;
            int zShift = g.Z24 != 0 ? 5 : 6;
            int zBytes = ((bottom >> zShift) * g.Stride + columns) * 8192;
            int fbSkip = (g.Top >> 5) * g.Stride * 8192;
            int zSkip = (g.Top >> zShift) * g.Stride * 8192;
            uint fb = g.Fb + (uint)fbSkip, zb = g.Zb + (uint)zSkip;
            bytes -= fbSkip;
            zBytes -= zSkip;
            int texBytes = (((g.Th - 1) >> (g.EightBit != 0 ? 6 : 7)) * g.TexStride + ((g.Tw - 1) >> 7) + 1) * 8192;
            Check(clSetKernelArg(_kernel, 3, (nuint)sizeof(PaletteState), &g));
            nuint* size = stackalloc nuint[2] { (nuint)(right + 1), (nuint)(bottom - g.Top + 1) };

            // This in-order queue needs only one host wait, on the last read.
            // Keep every managed pointer pinned until all commands have finished.
            fixed (byte* src = ram, dst = _mirror)
            fixed (uint* colors = palette8)
            fixed (PaletteTriangle* batch = Triangles)
            {
                try
                {
                    if (g.EightBit != 0 || g.WriteDepth != 0 || g.Z24 != 0)
                        QueueUpload(_colors, 0, 256 * sizeof(uint), colors);
                    PrepareSurface(src, fb, bytes, true);
                    PrepareSurface(src, zb, zBytes, g.WriteDepth != 0);
                    PrepareSurface(src, g.Tex, texBytes, false);
                    QueueUpload(_batch, 0, g.Count * sizeof(PaletteTriangle), batch);
                    Check(clEnqueueNDRangeKernel(_queue, _kernel, 2, null, size, null, 0, 0, 0));
                    if (g.WriteDepth != 0)
                        Check(clEnqueueReadBuffer(_queue, _ram, 0, zb, (nuint)zBytes, dst + zb, 0, 0, 0));
                    Check(clEnqueueReadBuffer(_queue, _ram, 1, fb, (nuint)bytes, dst + fb, 0, 0, 0));
                }
                catch
                {
                    // A failed enqueue can leave earlier transfers in flight.
                    Check(clFinish(_queue));
                    throw;
                }
            }
            // Publish both surfaces together so CPU fallback sees pristine VRAM.
            _mirror.AsSpan((int)fb, bytes).CopyTo(ram.AsSpan((int)fb));
            if (g.WriteDepth != 0)
                _mirror.AsSpan((int)zb, zBytes).CopyTo(ram.AsSpan((int)zb));
        }

        public void Dispose()
        {
            if (_colors != 0) clReleaseMemObject(_colors);
            if (_batch != 0) clReleaseMemObject(_batch);
            if (_maps != 0) clReleaseMemObject(_maps);
            if (_ram != 0) clReleaseMemObject(_ram);
            if (_kernel != 0) clReleaseKernel(_kernel);
            if (_program != 0) clReleaseProgram(_program);
            if (_queue != 0) clReleaseCommandQueue(_queue);
            if (_context != 0) clReleaseContext(_context);
        }

        private const string Cl = "libOpenCL.so.1";
        [DllImport(Cl)] private static extern int clGetPlatformIDs(uint n, nint* ids, out uint count);
        [DllImport(Cl)] private static extern int clGetDeviceIDs(nint platform, ulong type, uint n, nint* ids, uint* count);
        [DllImport(Cl)] private static extern nint clCreateContext(nint props, uint n, nint* devices, nint callback, nint data, out int err);
        [DllImport(Cl)] private static extern nint clCreateCommandQueue(nint context, nint device, ulong props, out int err);
        [DllImport(Cl)] private static extern nint clCreateProgramWithSource(nint context, uint n, byte** src, nuint* lengths, out int err);
        [DllImport(Cl)] private static extern int clBuildProgram(nint program, uint n, nint* devices, string options, nint callback, nint data);
        [DllImport(Cl)] private static extern nint clCreateKernel(nint program, string name, out int err);
        [DllImport(Cl)] private static extern nint clCreateBuffer(nint context, ulong flags, nuint size, nint host, out int err);
        [DllImport(Cl)] private static extern int clSetKernelArg(nint kernel, uint index, nuint size, void* value);
        [DllImport(Cl)] private static extern int clEnqueueFillBuffer(nint queue, nint buffer, void* pattern, nuint patternSize, nuint offset, nuint size, uint n, nint events, nint result);
        [DllImport(Cl)] private static extern int clFinish(nint queue);
        [DllImport(Cl)] private static extern int clEnqueueWriteBuffer(nint queue, nint buffer, uint block, nuint offset, nuint size, void* src, uint n, nint events, nint result);
        [DllImport(Cl)] private static extern int clEnqueueReadBuffer(nint queue, nint buffer, uint block, nuint offset, nuint size, void* dst, uint n, nint events, nint result);
        [DllImport(Cl)] private static extern int clEnqueueNDRangeKernel(nint queue, nint kernel, uint dims, nuint* offset, nuint* size, nuint* local, uint n, nint events, nint result);
        [DllImport(Cl)] private static extern int clReleaseMemObject(nint handle);
        [DllImport(Cl)] private static extern int clReleaseKernel(nint handle);
        [DllImport(Cl)] private static extern int clReleaseProgram(nint handle);
        [DllImport(Cl)] private static extern int clReleaseCommandQueue(nint handle);
        [DllImport(Cl)] private static extern int clReleaseContext(nint handle);
    }
}
