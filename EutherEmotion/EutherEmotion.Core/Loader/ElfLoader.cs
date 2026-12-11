using System.Buffers.Binary;
using EutherEmotion.Core.Memory;

namespace EutherEmotion.Core.Loader;

public sealed record ElfLoadResult(uint EntryPoint, int SegmentsLoaded, uint TotalBytesLoaded);

/// <summary>
/// Loads 32-bit little-endian MIPS ELF executables (PS2 homebrew / ps2autotests / SLUS/SLES)
/// directly into EE Main RAM.
/// </summary>
public static class ElfLoader
{
    private const uint ElfMagic = 0x464C457Fu; // "\x7FELF"
    private const byte ElfClass32 = 1;
    private const byte ElfDataLittleEndian = 1;
    private const ushort EmMips = 8;
    private const uint PtLoad = 1;

    public static ElfLoadResult Load(ReadOnlySpan<byte> elfBytes, EeBus bus)
    {
        if (elfBytes.Length < 52)
            throw new InvalidDataException("File is too small to be a valid 32-bit ELF.");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes);
        if (magic != ElfMagic)
            throw new InvalidDataException($"Invalid ELF magic: 0x{magic:X8}.");

        if (elfBytes[4] != ElfClass32)
            throw new InvalidDataException($"Expected 32-bit ELF (class 1), got {elfBytes[4]}.");

        if (elfBytes[5] != ElfDataLittleEndian)
            throw new InvalidDataException($"Expected little-endian ELF (data 1), got {elfBytes[5]}.");

        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(elfBytes.Slice(18, 2));
        if (machine != EmMips)
            throw new InvalidDataException($"Expected MIPS ELF (machine 8), got {machine}.");

        uint entryPoint = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes.Slice(24, 4));
        uint phOff = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes.Slice(28, 4));
        ushort phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(elfBytes.Slice(42, 2));
        ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(elfBytes.Slice(44, 2));

        int segmentsLoaded = 0;
        uint totalBytes = 0;

        for (int i = 0; i < phNum; i++)
        {
            int off = (int)(phOff + (uint)(i * phEntSize));
            if (off + 32 > elfBytes.Length)
                throw new InvalidDataException($"Program header {i} out of bounds.");

            uint pType = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes.Slice(off, 4));
            if (pType != PtLoad)
                continue;

            uint pOffset = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes.Slice(off + 4, 4));
            uint pVaddr = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes.Slice(off + 8, 4));
            uint pFileSz = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes.Slice(off + 16, 4));
            uint pMemSz = BinaryPrimitives.ReadUInt32LittleEndian(elfBytes.Slice(off + 20, 4));

            if (pOffset + pFileSz > (uint)elfBytes.Length)
                throw new InvalidDataException($"Segment {i} file range exceeds ELF size.");

            for (uint b = 0; b < pFileSz; b++)
                bus.Write8(pVaddr + b, elfBytes[(int)(pOffset + b)]);

            for (uint b = pFileSz; b < pMemSz; b++)
                bus.Write8(pVaddr + b, 0);

            segmentsLoaded++;
            totalBytes += pMemSz;
        }

        return new ElfLoadResult(entryPoint, segmentsLoaded, totalBytes);
    }
}
