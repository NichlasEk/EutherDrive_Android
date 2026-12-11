namespace EutherEmotion.Core.Video;

/// <summary>
/// Abstraction between GIF/GS state and the rasterizer backend.
/// Allows starting with an exact SoftwareGsRenderer and plugging in an OpenGL/Vulkan backend later.
/// </summary>
public interface IGsRenderer : IDisposable
{
    void Reset();
    ulong ReadPrivilegedRegister(uint paddr);
    void WritePrivilegedRegister(uint paddr, ulong value);
    void WriteInternalRegister(byte reg, ulong value);
    void OnVBlank();
    ReadOnlySpan<byte> GetFrameBufferBgra32(out int width, out int height, out int stride);
}
