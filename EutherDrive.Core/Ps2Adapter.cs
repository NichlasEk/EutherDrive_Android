using System.Runtime.CompilerServices;
using EutherEmotion.Core;
using EutherEmotion.Core.Video;

namespace EutherDrive.Core;

/// <summary>
/// EutherDrive adapter for the EutherEmotion PlayStation 2 emulator core.
/// Supports loading PS2 ELF executables or 4 MB PS2 BIOS images.
/// </summary>
public sealed class Ps2Adapter : IEmulatorCore, IDisposable
{
    private readonly Ps2System _system = new(new SoftwareGsRenderer(threaded: true))
    {
        UseJit = RuntimeFeature.IsDynamicCodeCompiled && !OperatingSystem.IsAndroid() &&
            Environment.GetEnvironmentVariable("EUTHERDRIVE_PS2_DISABLE_JIT") != "1"
    };
    private readonly object _frameLock = new();
    private string? _loadedPath;
    private bool _disposed;

    public Ps2System System => _system;

    public static bool IsSupportedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        string ext = Path.GetExtension(path);
        if (ext.Equals(".elf", StringComparison.OrdinalIgnoreCase))
            return true;

        if (ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var disc = EutherEmotion.Core.Loader.Iso9660Disc.Open(path);
                return !string.IsNullOrWhiteSpace(disc.Info.BootElfPath);
            }
            catch
            {
                return false;
            }
        }

        if (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(path);
            if (fi.Length == 4 * 1024 * 1024)
            {
                string fileName = Path.GetFileName(path);
                if (fileName.StartsWith("ps2", StringComparison.OrdinalIgnoreCase) ||
                    fileName.StartsWith("scph", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("/ps2/", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("\\ps2\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public void LoadRom(string path)
    {
        lock (_frameLock) LoadImage(path);
    }

    private void LoadImage(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("PS2 image not found.", path);

        _loadedPath = path;
        if (Path.GetExtension(path).Equals(".iso", StringComparison.OrdinalIgnoreCase))
        {
            string? biosPath = FindDefaultPs2Bios();
            if (biosPath != null)
                _system.LoadIsoWithBios(path, biosPath);
            else
                _system.LoadIso(path);
            return;
        }

        byte[] data = File.ReadAllBytes(path);

        if (data.Length >= 4 && data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F')
        {
            _system.LoadElf(data);
        }
        else if (data.Length == 4 * 1024 * 1024)
        {
            _system.LoadBios(data);
        }
        else
        {
            throw new NotSupportedException(
                $"Unsupported PS2 file '{Path.GetFileName(path)}' ({data.Length} bytes). Expected MIPS .elf or 4 MB BIOS .bin.");
        }
    }

    private static string? FindDefaultPs2Bios()
    {
        string[] searchDirs =
        [
            Path.Combine(AppContext.BaseDirectory, "bios", "ps2"),
            Path.Combine(Environment.CurrentDirectory, "bios", "ps2"),
            "/home/nichlas/EutherDrive_Android/bios/ps2"
        ];

        foreach (string dir in searchDirs)
        {
            if (!Directory.Exists(dir)) continue;
            string preferred = Path.Combine(dir, "ps2-0160a-20010427.bin");
            if (File.Exists(preferred)) return preferred;

            string? first = Directory.EnumerateFiles(dir, "*.bin")
                .FirstOrDefault(f => new FileInfo(f).Length == 4 * 1024 * 1024);
            if (first != null) return first;
        }

        return null;
    }

    public void Reset()
    {
        lock (_frameLock)
        {
            if (_loadedPath != null && File.Exists(_loadedPath))
                LoadImage(_loadedPath);
            else
                _system.Reset();
        }
    }

    public void RunFrame()
    {
        lock (_frameLock) _system.RunFrame();
    }

    public ReadOnlySpan<byte> GetFrameBuffer(out int width, out int height, out int stride)
    {
        lock (_frameLock)
            return _system.Gs.GetFrameBufferBgra32(out width, out height, out stride);
    }

    public ReadOnlySpan<short> GetAudioBuffer(out int sampleRate, out int channels)
    {
        return _system.IopBus.Spu2.GetAudioBuffer(out sampleRate, out channels);
    }

    public void SetInputState(
        bool up,
        bool down,
        bool left,
        bool right,
        bool a,
        bool b,
        bool c,
        bool start,
        bool x,
        bool y,
        bool z,
        bool mode,
        PadType padType)
    {
        _system.IopBus.Sio2.SetPadButtons(
            select: mode,
            start: start,
            up: up,
            right: right,
            down: down,
            left: left,
            l2: false,
            r2: false,
            l1: x,
            r1: z,
            triangle: y,
            circle: c,
            cross: b,
            square: a);
    }

    public void Dispose()
    {
        lock (_frameLock)
        {
            if (_disposed) return;
            _disposed = true;
            _system.Dispose();
        }
    }
}
