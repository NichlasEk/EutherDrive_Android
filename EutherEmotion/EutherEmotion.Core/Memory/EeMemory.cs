using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EutherEmotion.Core.Memory;

/// <summary>
/// Owns unmanaged backing memory for PS2 EE/IOP/VU/BIOS regions and maintains
/// 4 KB page tables for fast-path RAM/ROM/SPR access (shared by interpreter & future JIT).
/// </summary>
public sealed unsafe class EeMemory : IDisposable
{
    public const int MainRamSize = 32 * 1024 * 1024;    // 32 MB RDRAM
    public const int ScratchpadSize = 16 * 1024;        // 16 KB SPR
    public const int BiosSize = 4 * 1024 * 1024;        // 4 MB BIOS ROM
    public const int IopRamSize = 2 * 1024 * 1024;      // 2 MB IOP RAM
    public const int Vu0CodeSize = 4 * 1024;            // 4 KB VU0 Micro Mem
    public const int Vu0DataSize = 4 * 1024;            // 4 KB VU0 Data Mem
    public const int Vu1CodeSize = 16 * 1024;           // 16 KB VU1 Micro Mem
    public const int Vu1DataSize = 16 * 1024;           // 16 KB VU1 Data Mem

    public const int PageShift = 12;                    // 4 KB pages
    public const int PageSize = 1 << PageShift;
    public const int PageMask = PageSize - 1;
    public const int PageCount = 1 << (32 - PageShift); // 1,048,576 pages

    public byte* MainRam { get; private set; }
    public byte* Scratchpad { get; private set; }
    public byte* Bios { get; private set; }
    public byte* IopRam { get; private set; }
    public byte* Vu0Code { get; private set; }
    public byte* Vu0Data { get; private set; }
    public byte* Vu1Code { get; private set; }
    public byte* Vu1Data { get; private set; }

    /// <summary>Direct read page table indexed by (vaddr >> 12). Null means MMIO/unmapped.</summary>
    public byte** ReadPages { get; private set; }

    /// <summary>Direct write page table indexed by (vaddr >> 12). Null means ROM/MMIO/unmapped.</summary>
    public byte** WritePages { get; private set; }

    private bool _disposed;

    public EeMemory()
    {
        MainRam = (byte*)NativeMemory.AlignedAlloc(MainRamSize, 64);
        Scratchpad = (byte*)NativeMemory.AlignedAlloc(ScratchpadSize, 64);
        Bios = (byte*)NativeMemory.AlignedAlloc(BiosSize, 64);
        IopRam = (byte*)NativeMemory.AlignedAlloc(IopRamSize, 64);
        Vu0Code = (byte*)NativeMemory.AlignedAlloc(Vu0CodeSize, 64);
        Vu0Data = (byte*)NativeMemory.AlignedAlloc(Vu0DataSize, 64);
        Vu1Code = (byte*)NativeMemory.AlignedAlloc(Vu1CodeSize, 64);
        Vu1Data = (byte*)NativeMemory.AlignedAlloc(Vu1DataSize, 64);

        ReadPages = (byte**)NativeMemory.AllocZeroed((nuint)PageCount, (nuint)sizeof(byte*));
        WritePages = (byte**)NativeMemory.AllocZeroed((nuint)PageCount, (nuint)sizeof(byte*));

        ClearRam();
        NativeMemory.Clear(Bios, BiosSize);
        BuildDefaultPageTables();
    }

    public void ClearRam()
    {
        NativeMemory.Clear(MainRam, MainRamSize);
        NativeMemory.Clear(Scratchpad, ScratchpadSize);
        NativeMemory.Clear(IopRam, IopRamSize);
        NativeMemory.Clear(Vu0Code, Vu0CodeSize);
        NativeMemory.Clear(Vu0Data, Vu0DataSize);
        NativeMemory.Clear(Vu1Code, Vu1CodeSize);
        NativeMemory.Clear(Vu1Data, Vu1DataSize);
    }

    public void LoadBios(ReadOnlySpan<byte> biosData)
    {
        if (biosData.Length > BiosSize)
            throw new ArgumentException($"BIOS image too large ({biosData.Length} bytes, max {BiosSize}).", nameof(biosData));

        NativeMemory.Clear(Bios, BiosSize);
        biosData.CopyTo(new Span<byte>(Bios, BiosSize));
    }

    private void BuildDefaultPageTables()
    {
        NativeMemory.Clear(ReadPages, (nuint)PageCount * (nuint)sizeof(byte*));
        NativeMemory.Clear(WritePages, (nuint)PageCount * (nuint)sizeof(byte*));

        // 32 MB Main RAM: KUSEG cached/uncached/uncached-accelerated + KSEG0 + KSEG1
        MapRegion(0x0000_0000u, MainRam, MainRamSize, writable: true);
        MapRegion(0x2000_0000u, MainRam, MainRamSize, writable: true);
        MapRegion(0x3000_0000u, MainRam, MainRamSize, writable: true);
        MapRegion(0x8000_0000u, MainRam, MainRamSize, writable: true);
        MapRegion(0xA000_0000u, MainRam, MainRamSize, writable: true);

        // 16 KB Scratchpad RAM (SPR)
        MapRegion(0x7000_0000u, Scratchpad, ScratchpadSize, writable: true);

        // 4 MB BIOS ROM (read-only) in physical/KUSEG, KSEG0, KSEG1
        MapRegion(0x1FC0_0000u, Bios, BiosSize, writable: false);
        MapRegion(0x9FC0_0000u, Bios, BiosSize, writable: false);
        MapRegion(0xBFC0_0000u, Bios, BiosSize, writable: false);

        // 2 MB IOP RAM mirror from EE
        MapRegion(0x1C00_0000u, IopRam, IopRamSize, writable: true);
        MapRegion(0x9C00_0000u, IopRam, IopRamSize, writable: true);
        MapRegion(0xBC00_0000u, IopRam, IopRamSize, writable: true);

        // VU0/VU1 memory (KUSEG, KSEG0, KSEG1)
        MapVuRegion(0x1100_0000u);
        MapVuRegion(0x9100_0000u);
        MapVuRegion(0xB100_0000u);
    }

    private void MapVuRegion(uint baseAddr)
    {
        MapRegion(baseAddr + 0x0000u, Vu0Code, Vu0CodeSize, writable: true);
        MapRegion(baseAddr + 0x4000u, Vu0Data, Vu0DataSize, writable: true);
        MapRegion(baseAddr + 0x8000u, Vu1Code, Vu1CodeSize, writable: true);
        MapRegion(baseAddr + 0xC000u, Vu1Data, Vu1DataSize, writable: true);
    }

    private void MapRegion(uint vaddrStart, byte* backing, int byteLength, bool writable)
    {
        uint startPage = vaddrStart >> PageShift;
        int pages = byteLength >> PageShift;
        for (int i = 0; i < pages; i++)
        {
            byte* pagePtr = backing + (i << PageShift);
            ReadPages[startPage + (uint)i] = pagePtr;
            if (writable)
                WritePages[startPage + (uint)i] = pagePtr;
        }
    }

    /// <summary>
    /// Applies an R5900 COP0 TLB entry directly into the 4 KB fastmem ReadPages/WritePages tables
    /// so both interpreter and JIT support KUSEG/KSEG2/KSEG3 virtual mappings (e.g. 0xFFFF_8000 kernel stack/TCB)
    /// with zero runtime overhead.
    /// </summary>
    public void ApplyTlbEntry(uint pageMask, uint entryHi, uint entryLo0, uint entryLo1)
    {
        uint mask = (pageMask & 0x01FF_E000u) | 0x1FFFu;
        uint halfSize = (mask + 1u) >> 1; // size of each even/odd page in bytes (4 KB .. 16 MB)
        uint vpn2 = entryHi & ~mask;

        // Scratchpad TLB entry (bit 31 of EntryLo0 = S)
        if ((entryLo0 & 0x8000_0000u) != 0)
        {
            if ((entryLo0 & 2u) != 0) // Valid
                MapRegion(vpn2, Scratchpad, ScratchpadSize, writable: (entryLo0 & 4u) != 0);
            return;
        }

        MapTlbHalf(vpn2, halfSize, entryLo0);
        MapTlbHalf(vpn2 + halfSize, halfSize, entryLo1);
    }

    private void MapTlbHalf(uint vaddr, uint byteSize, uint entryLo)
    {
        if ((entryLo & 2u) == 0) // V (Valid) bit
            return;

        // Only update KUSEG (< 0x8000_0000) and KSEG2/KSEG3 (>= 0xC000_0000); never overwrite fixed KSEG0/KSEG1!
        if (vaddr >= 0x8000_0000u && vaddr < 0xC000_0000u)
            return;

        uint paddr = ((entryLo >> 6) & 0x000F_FFFFu) << 12;
        bool writable = (entryLo & 4u) != 0; // D (Dirty/Writable) bit

        if (paddr < (uint)MainRamSize)
        {
            int len = (int)Math.Min(byteSize, (uint)MainRamSize - paddr);
            MapRegion(vaddr, MainRam + paddr, len, writable);
        }
        else if (paddr >= 0x1FC0_0000u && paddr < 0x2000_0000u)
        {
            uint off = paddr - 0x1FC0_0000u;
            int len = (int)Math.Min(byteSize, (uint)BiosSize - off);
            MapRegion(vaddr, Bios + off, len, writable: false);
        }
        else if (paddr >= 0x1C00_0000u && paddr < 0x1C20_0000u)
        {
            uint off = paddr - 0x1C00_0000u;
            int len = (int)Math.Min(byteSize, (uint)IopRamSize - off);
            MapRegion(vaddr, IopRam + off, len, writable);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetMainRamSpan() => new(MainRam, MainRamSize);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (MainRam != null) { NativeMemory.AlignedFree(MainRam); MainRam = null; }
        if (Scratchpad != null) { NativeMemory.AlignedFree(Scratchpad); Scratchpad = null; }
        if (Bios != null) { NativeMemory.AlignedFree(Bios); Bios = null; }
        if (IopRam != null) { NativeMemory.AlignedFree(IopRam); IopRam = null; }
        if (Vu0Code != null) { NativeMemory.AlignedFree(Vu0Code); Vu0Code = null; }
        if (Vu0Data != null) { NativeMemory.AlignedFree(Vu0Data); Vu0Data = null; }
        if (Vu1Code != null) { NativeMemory.AlignedFree(Vu1Code); Vu1Code = null; }
        if (Vu1Data != null) { NativeMemory.AlignedFree(Vu1Data); Vu1Data = null; }
        if (ReadPages != null) { NativeMemory.Free(ReadPages); ReadPages = null; }
        if (WritePages != null) { NativeMemory.Free(WritePages); WritePages = null; }

        GC.SuppressFinalize(this);
    }

    ~EeMemory() => Dispose();
}
