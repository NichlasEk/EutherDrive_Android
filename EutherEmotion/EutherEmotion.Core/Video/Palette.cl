// Layout shared with PaletteTriangle and PaletteState. Each work item owns
// one framebuffer pixel and processes its triangles in submission order.
#pragma OPENCL FP_CONTRACT OFF
typedef struct {
    int left, right, top, bottom;
    int x0, y0, x1, y1, x2, y2, sign, area, min0, min1, min2;
    uint z0, z1, z2;
    float s0, t0, q0, s1, t1, q1, s2, t2, q2;
    int additive;
    uint palette[16];
} Triangle;

typedef struct {
    uint fb, zb, tex;
    int stride, zMap, tw, th, texStride, count, top, eightBit, writeDepth;
} State;

__kernel void palette(__global uchar *ram, __global const ushort *map,
                      __global const Triangle *triangles, State g,
                      __global const uint *palette8)
{
    int x = get_global_id(0), y = g.top + get_global_id(1);
    int column = x >> 6;
    uint fb = g.fb + ((y >> 5) * g.stride + column) * 8192
            + (map[(y & 31) * 64 + (x & 63)] >> 1);
    uint zb = g.zb + ((y >> 6) * g.stride + column) * 8192
            + (map[g.zMap + (y & 63) * 64 + (x & 63)] >> 1);
    ushort depth = *(__global ushort *)(ram + (zb ^ 0x1800));
    uchar4 dst = vload4(0, ram + fb);
    for (int i = 0; i < g.count; ++i) {
        __global const Triangle *t = triangles + i;
        if (x < t->left || x > t->right || y < t->top || y > t->bottom) continue;
        int a = t->sign * ((x-t->x1)*(t->y2-t->y1) - (y-t->y1)*(t->x2-t->x1));
        int b = t->sign * ((x-t->x2)*(t->y0-t->y2) - (y-t->y2)*(t->x0-t->x2));
        int c = t->area - a - b;
        if (a < t->min0 || b < t->min1 || c < t->min2) continue;
        ulong z = (ulong)a*t->z0 + (ulong)b*t->z1 + (ulong)c*t->z2;
        ushort incoming = (ushort)(z / (ulong)t->area);
        if (incoming < depth) continue;
        float q = a*t->q0 + b*t->q1 + c*t->q2;
        if (q == 0) q = t->area;
        float s = (a*t->s0 + b*t->s1 + c*t->s2) / q * g.tw;
        float v = (a*t->t0 + b*t->t1 + c*t->t2) / q * g.th;
        int u = clamp(convert_int_sat_rtz(s), 0, g.tw-1);
        int row = clamp(convert_int_sat_rtz(v), 0, g.th-1);
        // GsLayout.PaletteMaps stores Index8 after 16384 Index4 entries.
        int shift = g.eightBit ? 6 : 7;
        int offset = g.eightBit ? 10240 + 16384 : 10240;
        int nibble = ((row >> shift)*g.texStride + (u >> 7))*16384
                   + map[offset + (row & ((1 << shift)-1))*128 + (u & 127)];
        int texel = ram[g.tex + (nibble >> 1)];
        int index = g.eightBit ? texel : (texel >> ((nibble & 1)*4)) & 15;
        uchar4 src = as_uchar4(g.eightBit || g.writeDepth ? palette8[index] : t->palette[index]);
        if (!src.w) continue;
        if (g.writeDepth) {
            // RGB numerators fit uint because the weights sum to area <= 2^24.
            uint3 rgb = convert_uint3(as_uchar4(t->palette[0]).xyz) * (uint)a
                      + convert_uint3(as_uchar4(t->palette[1]).xyz) * (uint)b
                      + convert_uint3(as_uchar4(t->palette[2]).xyz) * (uint)c;
            rgb /= (uint)t->area;
            dst.xyz = convert_uchar3_sat((rgb * convert_uint3(src.xyz)) >> 7);
            depth = incoming;
        } else {
            dst.xyz = t->additive ? add_sat(dst.xyz, src.xyz) : src.xyz;
        }
    }
    vstore4(dst, 0, ram + fb);
    if (g.writeDepth) *(__global ushort *)(ram + (zb ^ 0x1800)) = depth;
}
