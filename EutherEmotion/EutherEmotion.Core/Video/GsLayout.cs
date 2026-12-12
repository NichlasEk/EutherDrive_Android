using System.Runtime.CompilerServices;

namespace EutherEmotion.Core.Video;

// Each 8 KiB page contains 32 blocks. Precompute only the within-page
// permutation. Offsets are in nibbles so PSMT4 needs no separate lane table.
internal static class GsLayout
{
    private static readonly ushort[] Color32 = Build(64, 32, 8, 8, 8);
    private static readonly ushort[] Color16 = Build(64, 64, 16, 8, 4);
    private static readonly ushort[] Color16S = Build(64, 64, 16, 8, 4, true);
    private static readonly ushort[] Index8 = Build(128, 64, 16, 16, 2);
    private static readonly ushort[] Index4 = Build(128, 128, 32, 16, 1);

    // Unlike indexed textures, the color and depth layouts use disjoint
    // bits for X and Y within a page. SCISSOR limits X to 11 bits. Store
    // column offsets in elements, including horizontal page crossings.
    private static readonly int[] Columns32 = BuildColumns(0, 2);
    private static readonly int[] Columns16 = BuildColumns(2, 1);
    private static readonly int[] Columns16S = BuildColumns(10, 1);

    private static int[] BuildColumns(uint format, int shift)
    {
        var columns = new int[2048];
        for (int x = 0; x < columns.Length; x++)
            columns[x] = (int)(Address(0, 64, x, 0, format) >> shift);
        return columns;
    }

    internal static ReadOnlySpan<int> FrameColumns => Columns32;
    internal static ReadOnlySpan<int> DepthColumns(uint format) => (format & 8) != 0 ? Columns16S : Columns16;

    // Same page permutations for the OpenCL palette kernel.
    internal static ushort[] PaletteMaps() => [.. Color32, .. Color16, .. Color16S, .. Index4, .. Index8];

    private static ushort[] Build(int width, int height, int bw, int bh, int size, bool alternate = false)
    {
        var offsets = new ushort[width * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int bx = x / bw, by = y / bh;
            // Rectangular pages interleave X first, square pages Y first.
            int a = width == height ? by : bx, b = width == height ? bx : by;
            int block = (a & 1) | ((b & 1) << 1) | ((a & 2) << 1)
                      | ((b & 2) << 2) | ((a & 4) << 2);
            if (alternate)
                block = (by & 1) | ((bx & 1) << 1) | (by & 4) | ((by & 2) << 2) | ((bx & 2) << 3);

            int row = y % bh;
            int word = (x & 1) | ((row & 1) << 1) | ((x & 6) << 1);
            int lane = 0;
            if (size >= 4)
            {
                word |= (row & 6) << 3;
                if (size == 4) lane = (x & 8) >> 1;
            }
            else
            {
                // Indexed columns swap word groups on alternating row pairs.
                word ^= ((row << 2) ^ (row << 1)) & 8;
                word |= (row & 12) << 2;
                lane = ((x % bw) >> 3) * 2 + ((row >> 1) & 1);
                lane *= size;
            }
            offsets[y * width + x] = (ushort)(block * 512 + word * 8 + lane);
        }
        return offsets;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Address(uint start, int stride, int x, int y, uint format = 0)
    {
        bool half = (format & 2) != 0;
        int page = (y >> (half ? 6 : 5)) * (stride >> 6) + (x >> 6);
        var map = half ? ((format & 8) != 0 ? Color16S : Color16) : Color32;
        int offset = map[((y * 64) & (map.Length - 1)) + (x & 63)] >> 1;
        uint address = start + (uint)(page * 8192 + offset);
        if ((format & 0x30) == 0x30) address ^= 0x1800; // Z page block order
        return address & (SoftwareGsRenderer.VramSize - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ProjectedIndex(int packed, bool fourBit)
    {
        var map = fourBit ? Index4 : Index8;
        return (packed & ~16383) + map[packed & 16383];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Indexed(int stride, int x, int y, bool fourBit)
    {
        var map = fourBit ? Index4 : Index8;
        int page = (y >> (fourBit ? 7 : 6)) * (stride >> 7) + (x >> 7);
        return page * 16384 + map[((y * 128) & (map.Length - 1)) + (x & 127)];
    }
}
