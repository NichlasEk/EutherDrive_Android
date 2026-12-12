using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Text;
using EutherEmotion.Core;
using EutherEmotion.Core.Cpu;
using EutherEmotion.Core.Scheduler;

namespace EutherEmotion.Tests;

internal static unsafe class Program
{
    private static int _passed;
    private static int _failed;

    private static void TestSprDestinationChain()
    {
        using var ps2 = new Ps2System();
        var bus = ps2.Bus;
        const uint dma = 0x1000_D000, spr = 0x7000_0000, dst = 0x0015_0000;
        var a = Vector128.Create(1u, 2u, 3u, 4u);
        var b = Vector128.Create(5u, 6u, 7u, 8u);
        bus.Write32(0x1000_E000, 0x21); // Enable DMA, select SPR_FROM as stall source
        bus.Write128(spr + 0x3FE0, Vector128.Create(0x8000_0002u, dst, 0u, 0u)); // CNTS + IRQ
        bus.Write128(spr + 0x3FF0, a);
        bus.Write128(spr, b);
        bus.Write128(spr + 16, Vector128.Create(0x1000_0000u, dst + 32, 0u, 0u)); // Empty CNT
        bus.Write128(spr + 32, Vector128.Create(0x7000_0001u, dst + 64, 0u, 0u)); // END
        bus.Write128(spr + 48, a);

        bus.Write32(dma + 0x80, 0x3FE0);
        bus.Write32(dma, 0x184); // TIE stops after the first payload
        Assert(bus.Read128(dst) == a && bus.Read128(dst + 16) == b, "SPR payload wraps");
        AssertEq(bus.Read32(dma + 0x80), 16u, "SADR after IRQ");
        AssertEq(bus.Read32(0x1000_E060), dst + 32, "CNTS advances stall address");
        AssertEq(bus.Read128(dst + 64), Vector128<uint>.Zero, "END payload untouched");

        bus.Write32(0x1000_E010, 0x100);
        bus.Write32(dma + 0x80, 0x3FE0);
        bus.Write32(dma, 0x104); // Ignore IRQ and follow the chain with initial QWC zero
        Assert(bus.Read128(dst + 64) == a, "END payload copied to new destination");
        AssertEq(bus.Read32(dma), 0x7000_0004u, "Last tag and cleared STR");
        AssertEq(bus.Read32(dma + 0x10), dst + 80, "MADR after END");
        AssertEq(bus.Read32(dma + 0x20), 0u, "QWC drained");
        AssertEq(bus.Read32(dma + 0x80), 64u, "SADR after END");
        AssertEq(bus.Read32(0x1000_E010) & 0x100, 0x100u, "SPR_FROM complete");
    }

    private static void TestIpuNormalDma()
    {
        using var ps2 = new Ps2System();
        var bus = ps2.Bus;
        const uint cmd = 0x10002000, dma = 0x1000b400, source = 0x100000;
        bus.Write32(0x1000e000, 1);
        bus.Write32(cmd, 0x40000008);
        AssertEq(bus.Read64(cmd + 48) >> 63, 1ul, "TOP waits for input");
        bus.Write128(source, Vector128.Create(0x04030201u));
        bus.Write32(dma + 16, source);
        bus.Write32(dma + 32, 1);
        bus.Write32(dma, 0x101);
        AssertEq(bus.Read64(cmd + 48), 0x02030401ul, "DMA unblocks TOP");
        AssertEq(bus.Read64(cmd), 0x02030401ul, "skip applied once on refill");
        AssertEq(bus.Read32(0x1000e010) & 16, 16u, "DMA completion");
        bus.Write32(0x1000b020, 48);
        bus.Write32(0x1000b000, 0x100);
        bus.Write32(cmd, 0x2c020000);
        AssertEq(bus.Read32(cmd + 16) & 0x4000, 0x4000u, "unsupported block signals ECD");
        AssertEq(bus.Read32(0x1000b020), 48u, "no output consumed on error");
        AssertEq(bus.Read32(0x1000e010) & 8, 0u, "no output completion on error");
        bus.Write32(cmd, 0);
        AssertEq(bus.Read32(cmd + 16), 0u, "BCLR clears ECD and input");
    }

    private static void TestIpuInput()
    {
        using var ps2 = new Ps2System();
        var bus = ps2.Bus;
        const uint cmd = 0x10002000, ctrl = cmd + 16, bp = ctrl + 16, fifo = 0x10007010;
        bus.Write32(cmd, 124);
        bus.Write32(cmd, 0x40000000);
        bus.Write128(fifo, Vector128.Create(0xababababu));
        AssertEq(bus.Read64(cmd) >> 63, 1ul, "FDEC waits for next quadword");
        bus.Write128(fifo, Vector128.Create(0x78563412u));
        AssertEq(bus.Read64(cmd), 0xb1234567ul, "big endian unaligned preview");
        bus.Write32(cmd, 0x40000004);
        AssertEq(bus.Read32(cmd), 0x12345678u, "FDEC advances only FB bits");
        AssertEq(bus.Read32(bp), 0x10000u, "one internal quadword remains");
        bus.Write32(cmd, 0);
        bus.Write32(cmd, 0x40000008);
        bus.Intc.WriteStat(1u << 8);
        bus.Write32(ctrl, 0x40000000);
        AssertEq(bus.Read32(ctrl), 0u, "reset clears busy");
        AssertEq(bus.Intc.Stat & 256, 256u, "reset interrupts pending command");
    }

    private static void TestIpuDma()
    {
        using var ps2 = new Ps2System();
        var bus = ps2.Bus;
        const uint cmd = 0x10002000, dma = 0x1000b400, source = 0x100000;
        bus.Write32(0x1000e000, 1);
        bus.Write32(source, 0x7000000b); // END, 11 quadwords
        for (uint i = 1; i <= 11; i++)
            bus.Write128(source + i * 16, Vector128.Create(i * 0x01010101));
        bus.Write32(dma + 48, source);
        bus.Write32(dma, 0x105);
        AssertEq(bus.Read32(dma + 32), 1u, "DMA stalls when FIFO fills");
        AssertEq(bus.Read32(cmd + 32), 0x20800u, "two internal plus eight queued");
        bus.Write32(cmd, 0x50000000);
        AssertEq(bus.Read32(dma) & 256, 0u, "END tag completes after refill");
        AssertEq(bus.Read32(dma + 16), source + 192, "DMA consumed final quadword once");
        bus.Write32(cmd, 0x40000000);
        AssertEq(bus.Read32(cmd), 0x05050505u, "matrix consumed four quadwords");
    }

    private static void TestQfsrv()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x100000;
        var cpu = ps2.Ee;
        var lo = Vector128.Create(0x03020100u, 0x07060504u, 0x0B0A0908u, 0x0F0E0D0Cu);
        var hi = Vector128.Create(0x13121110u, 0x17161514u, 0x1B1A1918u, 0x1F1E1D1Cu);
        ps2.Bus.Write32(entry + 4, 0x70410EE8); // QFSRV r1,r2,r1 (source aliases destination)
        ps2.Bus.Write32(entry + 8, 0x00002028); // MFSA r4
        for (int i = 0; i < 24; i++)
        {
            bool half = i >= 16;
            int offset = half ? ((i ^ 3) & 7) * 2 : (i ^ 3);
            ps2.Bus.Write32(entry, half ? 0x04790003u : 0x04780003u); // MTSAH / MTSAB r3,3
            cpu.Reset(entry);
            cpu.State.WriteGpr128(1, lo);
            cpu.State.WriteGpr128(2, hi);
            cpu.State.WriteGprS32(3, i);
            cpu.RunBlock(3);
            AssertEq(cpu.State.ReadGprU32(4), (uint)offset, "SA byte offset");
            var bytes = cpu.State.ReadGpr128(1).AsByte();
            for (int j = 0; j < 16; j++)
                AssertEq(bytes.GetElement(j), (byte)(offset + j), "QFSRV concatenated sources");
        }
        cpu.Reset(entry);
        cpu.State.WriteGprS32(3, 0x1234);
        ps2.Bus.Write32(entry, 0x00600029); // MTSA r3
        cpu.RunBlock(3);
        AssertEq(cpu.State.ReadGprU32(4), 0x1234u, "MTSA/MFSA round trip");

        cpu.Reset(entry);
        cpu.State.WriteGpr128(1, lo);
        cpu.State.WriteGpr128(2, hi);
        ps2.Bus.Write32(entry, 0x70410EC8); // PPACB r1,r2,r1
        cpu.Step();
        for (int j = 0; j < 16; j++)
            AssertEq(cpu.State.ReadGpr128(1).AsByte().GetElement(j), (byte)(j * 2), "PPACB low bytes");
    }

    private static void TestIopBlockMemory()
    {
        using var ps2 = new Ps2System();
        var cpu = ps2.Iop;
        var bus = ps2.IopBus;
        const uint entry = 0x80009000, data = 0x10000;
        uint[] code =
        [
            EncodeI(15, 0, 8, 1),          // LUI r8,1
            EncodeI(9, 0, 9, -1),          // ADDIU
            EncodeI(0x2B, 8, 9, 4),        // SW
            EncodeI(0x23, 8, 10, 4),       // LW
            EncodeR(0, 10, 9, 11, 0, 33),  // ADDU
            EncodeI(12, 11, 12, 255),      // ANDI
            EncodeI(5, 12, 0, 2),          // BNE
            EncodeI(9, 12, 12, -1),        // delay
            EncodeI(9, 0, 13, 1),          // skipped
            EncodeR(0, 31, 0, 0, 0, 8),    // JR
            EncodeI(9, 0, 31, 0)           // delay changes target register
        ];
        for (int i = 0; i < code.Length; i++)
            bus.Write32(entry + (uint)i * 4, code[i]);
        for (int split = 0; split <= 10; split++)
        {
            cpu.Reset();
            cpu.Pc = entry;
            cpu.Gpr[31] = entry + 64;
            bus.Write32(data + 4, 0);
            cpu.RunBlock(split);
            cpu.RunBlock(10 - split);
            AssertEq(bus.Read32(data + 4), uint.MaxValue, "IOP RAM store");
            AssertEq(cpu.Gpr[11], 0xFFFFFFFEu, "IOP wrapping sum");
            AssertEq(cpu.Gpr[12], 253u, "IOP delay write");
            AssertEq(cpu.Gpr[13], 0u, "IOP skipped instruction");
            AssertEq(cpu.Pc, entry + 64, "IOP JR uses old target");
            AssertEq(cpu.Gpr[31], 0u, "IOP JR delay slot");
            AssertEq(cpu.InstructionsExecuted, 10ul, "IOP split budget");
        }

        // MTC0 toggles cache isolation within the same block.
        cpu.Reset();
        cpu.Pc = entry;
        cpu.Gpr[8] = data;
        cpu.Gpr[9] = 1u << 16;
        bus.Write32(data, 7);
        bus.Write32(entry, EncodeR(16, 4, 9, 12, 0, 0));
        bus.Write32(entry + 4, EncodeI(0x2B, 8, 9, 0));
        bus.Write32(entry + 8, EncodeR(16, 4, 0, 12, 0, 0));
        bus.Write32(entry + 12, EncodeI(0x2B, 8, 9, 4));
        cpu.RunBlock(4);
        AssertEq(bus.Read32(data), 7u, "IOP isolated write suppressed");
        AssertEq(bus.Read32(data + 4), 1u << 16, "IOP store after isolation");

        // Enabling I_CTRL in the delay slot must raise IP2 before the target.
        cpu.Reset();
        cpu.Pc = entry;
        cpu.Cop0[12] = 0x401;
        cpu.Gpr[8] = 0x1F801078;
        cpu.Gpr[9] = 1;
        bus.ICtrl = 0;
        bus.IStat = bus.IMask = 1;
        bus.Write32(entry, EncodeI(4, 0, 0, 3));
        bus.Write32(entry + 4, EncodeI(0x2B, 8, 9, 0));
        bus.Write32(entry + 16, EncodeI(9, 0, 10, 1));
        bus.Write32(0x80, EncodeI(9, 0, 11, 2));
        cpu.RunBlock(3);
        AssertEq(cpu.Cop0[14], entry + 16, "IOP interrupt EPC");
        AssertEq(cpu.Gpr[10], 0u, "IOP interrupt precedes target");
        AssertEq(cpu.Gpr[11], 2u, "IOP exception vector executed");
    }

    private static void TestIopIdle()
    {
        using var ps2 = new Ps2System();
        var bus = ps2.IopBus;
        var cpu = ps2.Iop;
        var reference = new Core.Iop.IopCpu(bus);
        const uint entry = 0x9000;
        bus.Write32(entry, 0x08000000 | (entry >> 2));
        bus.Write32(0x80, 0x08000020); // idle at the exception vector
        bus.ICtrl = bus.IMask = 1;
        foreach (bool interrupt in new[] { false, true })
        foreach (uint delay in new[] { 0u, EncodeI(9, 8, 8, 1) })
        {
            bus.Write32(entry + 4, delay);
            cpu.Reset();
            reference.Reset();
            cpu.Pc = reference.Pc = entry;
            cpu.Cop0[12] = reference.Cop0[12] = 0x401;
            for (int count = 1; count <= 64; count++)
            {
                bus.IStat = interrupt && count == 32 ? 1u : 0u;
                for (int i = 0; i < count; i++) reference.Step();
                cpu.RunBlock(count);
                AssertEq(cpu.Pc, reference.Pc, "IOP PC");
                AssertEq(cpu.InstructionsExecuted, reference.InstructionsExecuted, "IOP counter");
                Assert(cpu.BranchPending == reference.BranchPending && cpu.BranchTarget == reference.BranchTarget,
                    "IOP branch state");
                Assert(cpu.Gpr.SequenceEqual(reference.Gpr) && cpu.Cop0.SequenceEqual(reference.Cop0), "IOP registers");
            }
        }
    }

    private static void TestIdleLoop()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x00100000;
        var cpu = ps2.Ee;
        var reference = new EeInterpreter(ps2.Bus);
        void Compare(int count)
        {
            EeState initial = cpu.State;
            reference.State = initial;
            for (int i = 0; i < count; i++) reference.Step();
            AssertEq(cpu.RunBlock(count), count, "Instruction budget");
            EeState actual = cpu.State, expected = reference.State;
            Assert(new ReadOnlySpan<byte>(&actual, sizeof(EeState)).SequenceEqual(
                new ReadOnlySpan<byte>(&expected, sizeof(EeState))), $"Idle loop at {initial.Pc:X8} budget {count}");
        }

        foreach (int padding in new[] { 0, 1, 6, 14, 16 })
        {
            uint branch = entry + (uint)padding * 4;
            ps2.Bus.Write32(branch, 0x10000000u | (ushort)(-padding - 1));
            cpu.Reset(entry);
            cpu.State.Cop0[Cop0Reg.Count] = 0xFFFFFFC0;
            for (int count = 1; count <= 270; count++) Compare(count);

            // A non-idle delay slot and a changed loop body must be observed immediately.
            ps2.Bus.Write32(branch + 4, EncodeI(9, 8, 8, 1));
            Compare(256);
            ps2.Bus.Write32(branch + 4, 0);
            if (padding > 0)
            {
                ps2.Bus.Write32(entry, EncodeI(9, 9, 9, 1));
                Compare(256);
                ps2.Bus.Write32(entry, 0);
            }
            int events = 0;
            cpu.TraceHook = (_, _) => events++;
            Compare(256);
            AssertEq(events, 256, "Trace sees every instruction");
            cpu.TraceHook = null;
            ps2.Bus.Write32(branch, 0);
        }
    }

    private static void TestPackedChannels()
    {
        foreach (bool threaded in new[] { false, true })
        {
            using var gs = new Core.Video.SoftwareGsRenderer(threaded);
            gs.Reset();
            var gif = new Core.Video.GifController(gs);
            // PACKED RGBA and XYZ2 span a full command ring.
            const int count = 16384;
            gif.WriteQword(Vector128.Create((2ul << 60) | (1ul << 46) | count, 0x51ul).AsUInt32());
            for (uint i = 0; i < count; i++)
            {
                gif.WriteQword(Vector128.Create(0u, i & 255, 255 - (i & 255), 255u));
                gif.WriteQword(Vector128.Create((i % 256) << 4, (i / 256) << 4, 0x1234u, 0u));
            }
            var frame = gs.GetFrameBufferBgra32(out _, out _, out int stride);
            for (int i = 0; i < count; i++)
            {
                int pos = i / 256 * stride + i % 256 * 4;
                AssertEq(frame[pos], (byte)(255 - i % 256), "Packed B");
                AssertEq(frame[pos + 1], (byte)i, "Packed G");
                AssertEq(frame[pos + 2], (byte)0, "Packed R");
            }
        }
    }

    private static void TestTriangleColor()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        var rng = new Random(2);
        foreach (bool reverse in new[] { false, true })
        {
            gs.Reset();
            gs.WriteInternalRegister(0, 11); // triangle, Gouraud
            for (int i = 0; i < 12; i++)
            {
                int width = rng.Next(32, 260), height = rng.Next(32, 200);
                int a = rng.Next(256), b = rng.Next(256), c = rng.Next(256);
                void Vertex(int x, int y, int red)
                {
                    gs.WriteInternalRegister(1, (uint)red);
                    gs.WriteInternalRegister(5, (uint)(x << 4 | y << 20));
                }
                Vertex(0, 0, a);
                if (reverse) Vertex(0, height, c);
                Vertex(width, 0, b);
                if (!reverse) Vertex(0, height, c);
                var frame = gs.GetFrameBufferBgra32(out _, out _, out int stride);
                int area = width * height;
                for (int y = 1; y < height; y++)
                for (int x = 1; x < width; x++)
                {
                    int w0 = area - x * height - y * width;
                    if (w0 <= 0) break;
                    int red = (a * w0 + b * x * height + c * y * width) / area;
                    AssertEq(frame[y * stride + x * 4 + 2], (byte)red, "Gouraud division");
                }
            }
        }
        // Changing XYOFFSET between vertices can make the span exceed 4096.
        // At (1,1) the first weight is exactly 1 and red is 255 - 1/area.
        gs.Reset();
        gs.WriteInternalRegister(0, 11);
        gs.WriteInternalRegister(1, 254);
        gs.WriteInternalRegister(0x18, (3999ul << 4) | (3997ul << 36));
        gs.WriteInternalRegister(5, 0);
        gs.WriteInternalRegister(1, 255);
        gs.WriteInternalRegister(0x18, 3997ul << 36);
        gs.WriteInternalRegister(5, 4000ul << 4);
        gs.WriteInternalRegister(0x18, 3999ul << 4);
        gs.WriteInternalRegister(5, 4000ul << 20);
        var wide = gs.GetFrameBufferBgra32(out _, out _, out int pitch);
        AssertEq(wide[pitch + 6], (byte)254, "Gouraud division across XYOFFSET changes");
    }

    private static void TestFixedRtc()
    {
        var drive = new Core.Iop.IopCdvd(_ => { }) { FixedRtc = new DateTime(2024, 2, 29, 23, 45, 59) };
        drive.Reset();
        drive.Write8(0x16, 8);
        foreach (byte value in new byte[] { 0, 0x59, 0x45, 0x23, 0, 0x29, 2, 0x24 })
            AssertEq(drive.Read8(0x18), value, "Fixed RTC reply");
    }

    private static void TestGsBands()
    {
        using var serial = new Core.Video.SoftwareGsRenderer();
        using var queued = new Core.Video.SoftwareGsRenderer(threaded: true);
        // Include texture feedback, wrapped frame pages, narrow strides and
        // overlapping depth. These must preserve the original pixel order.
        foreach (var (frame, width, depth, texture, split) in new[]
        {
            (0, 10, 160, 0x3000, true), (0, 10, 160, 0, false),
            (510, 10, 160, 0x3000, false), (0, 2, 160, 0x3000, false),
            (0, 10, 0, 0x3000, false), (0, 10, 160, 160 * 32, false),
            (0, 10, 160, 0x3FFF, false)
        })
        {
            foreach (var gs in new[] { serial, queued })
            {
                gs.Reset();
                new Random(322).NextBytes(gs.Vram);
                gs.WriteInternalRegister(0x4C, (uint)(frame | (width << 16)));
                gs.WriteInternalRegister(0x4E, (uint)(depth | (10 << 24)));
                gs.WriteInternalRegister(0x47, 0x3000D);
                gs.WriteInternalRegister(0x06, (uint)texture | (4ul << 14) |
                    (8ul << 26) | (8ul << 30) | (1ul << 34));
                gs.WriteInternalRegister(0x40, (240ul << 16) | (3ul << 32) | (222ul << 48));
                gs.WriteInternalRegister(0, 0x153); // Triangle, UV, texture, blending
                for (int n = 0; n < 4; n++)
                {
                    if (n == 2) gs.WriteInternalRegister(0x42, 0x48);
                    gs.WriteInternalRegister(1, (uint)(0x40808080 + n * 37));
                    void V(int x, int y)
                    {
                        gs.WriteInternalRegister(3, (uint)((x << 4) | ((255 - y) << 20)));
                        gs.WriteInternalRegister(5, (uint)((x << 4) | (y << 20)) | ((ulong)(uint)(n + y) << 32));
                    }
                    V(5, 0);
                    V(255, n);
                    V(n, 255);
                }
                // A transfer must see the completed triangles.
                Upload(gs, 0, 14, 14, 1, 0x78563412);
            }
            Assert(queued.Vram.SequenceEqual(serial.Vram), $"Band order for FB {frame}, Z {depth}, TEX {texture}");
            AssertEq(queued.ParallelBatchCount, split && Environment.ProcessorCount >= 4 ? 2L : 0L,
                "Only disjoint surfaces render in parallel");
        }
    }

    private static void TestGsBandEdges()
    {
        using var serial = new Core.Video.SoftwareGsRenderer();
        using var queued = new Core.Video.SoftwareGsRenderer(threaded: true);
        // The clipped span begins inside a band. Repeated blending detects
        // both missing rows and rows drawn twice where workers meet.
        foreach (int rows in new[] { 15, 16, 17, 24, 31, 32, 33 })
        {
            foreach (var gs in new[] { serial, queued })
            {
                gs.Reset();
                gs.WriteInternalRegister(0x4C, 10ul << 16);
                gs.WriteInternalRegister(0x40, (511ul << 16) | (5ul << 32) | ((ulong)(4 + rows) << 48));
                gs.WriteInternalRegister(0, 0x43);
                for (int i = 0; i < 2; i++)
                {
                    gs.WriteInternalRegister(1, i == 0 ? 0x40123456u : 0x40ABCDEFu);
                    gs.WriteInternalRegister(5, 0);
                    gs.WriteInternalRegister(5, 512ul << 4);
                    gs.WriteInternalRegister(5, 64ul << 20);
                }
            }
            Assert(queued.Vram.SequenceEqual(serial.Vram), $"Clipped band coverage for {rows} rows");
            AssertEq(queued.ParallelBatchCount, rows >= 16 && Environment.ProcessorCount >= 4 ? 1L : 0L,
                $"Clipped band threshold for {rows} rows");
        }
    }

    private static void TestGsQueue()
    {
        using var serial = new Core.Video.SoftwareGsRenderer();
        using var threaded = new Core.Video.SoftwareGsRenderer(threaded: true);
        int irqThread = 0;
        threaded.OnGsIrq = () => irqThread = Environment.CurrentManagedThreadId;
        foreach (var gs in new[] { serial, threaded })
        {
            gs.Reset();
            gs.WritePrivilegedRegister(0x12001010, 0);
            gs.WriteInternalRegister(0, 6);
            for (int i = 0; i < 14567; i++)
            {
                ulong x = (uint)(i % 300);
                ulong y = (uint)(i / 300);
                gs.WriteInternalRegister(1, (uint)(i * 331) | 0x80000000u);
                gs.WriteInternalRegister(5, (x << 4) | (y << 20));
                gs.WriteInternalRegister(5, ((x + 1) << 4) | ((y + 1) << 20));
                if (i % 2153 == 0) gs.OnVBlank();
            }
            gs.WriteInternalRegister(0x61, 0);
            AssertEq(gs.FinishCount, 1L, "Immediate FINISH");
        }
        AssertEq(irqThread, Environment.CurrentManagedThreadId, "GS IRQ on producer");
        var expected = serial.GetFrameBufferBgra32(out _, out _, out _);
        Assert(threaded.GetFrameBufferBgra32(out _, out _, out _).SequenceEqual(expected), "Scanout drains partial batch");
        Assert(threaded.Vram.SequenceEqual(serial.Vram), "Ring wrap and ordering");
        AssertEq(threaded.PrimitivesDrawn, 14567L, "Queued primitive count");
        Upload(threaded, 0, 0, 0, 1, 0xBEEF);
        threaded.Reset();
        Assert(!threaded.Vram.ContainsAnyExcept((byte)0), "Reset ordered after transfers");
        Upload(threaded, 0, 0, 0, 1, 0xBEEF);
        threaded.Dispose();
        AssertEq(threaded.Vram[0], (byte)0xEF, "Shutdown drains transfers");
    }

    private static void TestGsDepthBlocks()
    {
        using var blocks = new Core.Video.SoftwareGsRenderer();
        using var scalar = new Core.Video.SoftwareGsRenderer();
        foreach (var (format, page) in new[] { (0, 8), (1, 8), (1, 0), (1, 511), (2, 8), (10, 8), (10, 0), (2, 511) })
        {
            foreach (var gs in new[] { blocks, scalar })
            {
                gs.Reset();
                new Random(23).NextBytes(gs.Vram);
                gs.WriteInternalRegister(0x4C, (0xFF010203ul << 32) | (2ul << 16));
                gs.WriteInternalRegister(0x4E, (uint)(page | (format << 24)));
                gs.WriteInternalRegister(0x47, gs == scalar ? 0x30003ul : 0x30000ul);
                gs.WriteInternalRegister(0, 6);
                gs.WriteInternalRegister(1, 0x8055AA11);
                gs.WriteInternalRegister(5, (16ul << 4) | (8ul << 20));
                gs.WriteInternalRegister(5, (128ul << 4) | (88ul << 20) | (0xCAFEul << 32));
            }
            Assert(blocks.Vram.SequenceEqual(scalar.Vram), $"Depth clear {format} page {page}");
        }
    }

    private static void TestDestinationAlpha()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        foreach (uint format in new uint[] { 0, 1, 2, 10 })
        foreach (uint mode in new uint[] { 0, 1 })
        foreach (uint bit in new uint[] { 0, 1 })
        {
            gs.Reset();
            gs.WriteInternalRegister(0x4C, (format << 24) | 0x10000);
            gs.WriteInternalRegister(0x4E, 0x100);
            gs.WriteInternalRegister(0x47, 0x34000 | (mode << 15));
            uint original = bit << (format >= 2 ? 15 : 31);
            BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram, original);
            gs.WriteInternalRegister(0, 6);
            gs.WriteInternalRegister(1, 0x80708090);
            gs.WriteInternalRegister(5, 0);
            gs.WriteInternalRegister(5, (42ul << 32) | (1ul << 20) | 16);
            bool pass = format == 1 || bit == mode;
            AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram) != original, pass, "DATE color");
            AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[0x201800..]),
                pass ? 42u : 0u, "DATE depth");
        }
    }

    private static void TestSubtractSprites()
    {
        using var fast = new Core.Video.SoftwareGsRenderer();
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (var gs in new[] { fast, reference })
        {
            gs.Reset();
            new Random(276).NextBytes(gs.Vram);
        }
        foreach (uint format in new uint[] { 0, 1 })
        foreach (ulong test in new ulong[] { 0x30000, 0x34000, 0x3C000 })
        foreach (ulong blend in new ulong[] { 0x80000000A4, 0x42 })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.WriteInternalRegister(0x4C, (0x12003004ul << 32) | ((ulong)format << 24) | 0x201FF);
                // Enabling an ALWAYS alpha test forces the general pixel path.
                gs.WriteInternalRegister(0x47, gs == fast ? test : test | 3);
                gs.WriteInternalRegister(0x42, blend);
                gs.WriteInternalRegister(0, 0x46);
                gs.WriteInternalRegister(1, blend == 0x42 ? 0x80F10360u : 0x33A07311u);
                gs.WriteInternalRegister(5, 0);
                gs.WriteInternalRegister(5, (112ul << 4) | (64ul << 20));
            }
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Subtract {format:X} {blend:X} {test:X}");
        }
    }

    private static void TestBlendedSpriteFills()
    {
        using var fast = new Core.Video.SoftwareGsRenderer();
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (var gs in new[] { fast, reference })
        {
            gs.Reset();
            new Random(231).NextBytes(gs.Vram);
        }
        foreach (uint format in new uint[] { 0, 1, 0x31 })
        foreach (ulong blend in new ulong[] { 0, 0x8000000064, 0x80000000A8, 0x44 })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.WriteInternalRegister(0x4C, (0x12345678ul << 32) | ((ulong)format << 24) | 0x20000);
                gs.WriteInternalRegister(0x4E, 0x01000010);
                gs.WriteInternalRegister(0x47, gs == fast ? 0x30000ul : 0x30003ul);
                gs.WriteInternalRegister(0x42, blend);
                gs.WriteInternalRegister(0, 0x46);
                gs.WriteInternalRegister(1, 0x531109FF);
                gs.WriteInternalRegister(5, (8ul << 4) | (8ul << 20));
                gs.WriteInternalRegister(5, (112ul << 4) | (80ul << 20) | (0xABCDEFul << 32));
            }
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Blended clear {format:X} {blend:X}");
        }
    }

    private static void TestSpriteCopies()
    {
        using var fast = new Core.Video.SoftwareGsRenderer();
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (var gs in new[] { fast, reference })
        {
            gs.Reset();
            new Random(722).NextBytes(gs.Vram);
        }

        foreach (ulong blend in new ulong[] { 0x80000000A4, 0x80000000A8 })
        foreach (ulong mask in new ulong[] { 0, 0x3FFF })
        foreach (ulong source in new ulong[] { 0, 0x3FE0, 0x240 })
        foreach (bool reverse in new[] { false, true })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.WriteInternalRegister(0x4C, (mask << 32) | 0x02020000);
                gs.WriteInternalRegister(0x47, gs == fast ? 0x30000ul : 0x30003ul);
                gs.WriteInternalRegister(0x42, blend);
                gs.WriteInternalRegister(6, source | (2ul << 14) | (2ul << 20) |
                    (7ul << 26) | (6ul << 30) | (1ul << 34) | (1ul << 35));
                gs.WriteInternalRegister(0, 0x156);
                const ulong uv = (142ul << 4) | (79ul << 20);
                gs.WriteInternalRegister(3, reverse ? uv : 0);
                gs.WriteInternalRegister(5, (3ul << 4) | (5ul << 20));
                gs.WriteInternalRegister(3, reverse ? 0 : uv);
                gs.WriteInternalRegister(5, (113ul << 4) | (71ul << 20));
            }
            Assert(fast.Vram.SequenceEqual(reference.Vram), "RGB5551 DECAL feedback, subtraction and wrap");
        }

        // FB_ONLY on alpha failure and ALWAYS both write just the framebuffer
        // when Z writes are masked. Force the latter down the scalar path.
        foreach (uint texture in new uint[] { 0, 1 })
        foreach (ulong tfx in new ulong[] { 0, 1, 2, 3 })
        foreach (uint source in new uint[] { 0, 0x3FE0, 0x240 })
        foreach (bool reverse in new[] { false, true })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.WriteInternalRegister(0x4C, (0x00304001ul << 32) | 0x01020000);
                gs.WriteInternalRegister(0x4E, 1ul << 32);
                gs.WriteInternalRegister(0x47, gs == fast ? 0x31001ul : 0x30003ul);
                gs.WriteInternalRegister(0x42, 0x8000000064);
                gs.WriteInternalRegister(6, source | (2ul << 14) | ((ulong)texture << 20) |
                    (7ul << 26) | (6ul << 30) | (1ul << 34) | (tfx << 35));
                gs.WriteInternalRegister(0, 0x156);
                gs.WriteInternalRegister(1, 0x80808080);
                const ulong uv = (142ul << 4) | (79ul << 20);
                gs.WriteInternalRegister(3, reverse ? uv : 0);
                gs.WriteInternalRegister(5, (3ul << 4) | (5ul << 20));
                gs.WriteInternalRegister(3, reverse ? 0 : uv);
                gs.WriteInternalRegister(5, (113ul << 4) | (71ul << 20));
            }
            Assert(fast.Vram.SequenceEqual(reference.Vram), "RGB copy, clamping, feedback and wrap");
        }
    }

    private static void TestSolidBlendSpans()
    {
        using var fast = new Core.Video.SoftwareGsRenderer();
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (var gs in new[] { fast, reference })
        {
            gs.Reset();
            var rng = new Random(733);
            rng.NextBytes(gs.Vram);
            // Alpha > 0 and alpha != 0 are equivalent for unsigned alpha.
            gs.WriteInternalRegister(0x47, gs == fast ? 0x3000Dul : 0x3000Ful);
            gs.WriteInternalRegister(0, 0x43);
            foreach (uint mask in new uint[] { 0, 0xFF000000, 0x5C125511 })
            foreach (uint alpha in new uint[] { 0, 1, 21, 64, 127, 128, 129 })
            {
                gs.WriteInternalRegister(0x4C, ((ulong)mask << 32) | (2ul << 16) | 511);
                gs.WriteInternalRegister(1, (uint)rng.Next(1 << 24) | (alpha << 24));
                int left = rng.Next(32), right = rng.Next(64, 128);
                gs.WriteInternalRegister(0x40, (uint)(left | (right << 16)) | (100ul << 48));
                gs.WriteInternalRegister(5, 0);
                gs.WriteInternalRegister(5, 128ul << 4);
                gs.WriteInternalRegister(5, 96ul << 20);
            }
        }
        Assert(fast.Vram.SequenceEqual(reference.Vram), "Packed pixel pairs, clipping, wrap and masks");
    }

    private static void TestIndexedTiles()
    {
        using var fast = new Core.Video.SoftwareGsRenderer(threaded: true);
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (uint texture in new uint[] { 0x3000, 0 }) // separate and overlapping destination
        foreach (int width in new[] { 64, 65, 255, 256, 257 })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.Reset();
                new Random(647).NextBytes(gs.Vram);
                gs.WriteInternalRegister(0x40, (width < 255 ? 7ul : 0ul) | (310ul << 16) | (3ul << 32) | (80ul << 48));
                gs.WriteInternalRegister(0x4E, 1ul << 32);
                // Unsigned alpha > 0 and != 0 select identical pixels via different paths.
                gs.WriteInternalRegister(0x47, gs == fast ? 0x3000Dul : 0x3000Ful);
                gs.WriteInternalRegister(0, 0x5C);
                for (int flip = 0; flip < 4; flip++)
                {
                    uint mask = flip == 0 ? 0 : 0xFF001120u;
                    gs.WriteInternalRegister(0x4C, (5ul << 16) | ((ulong)mask << 32));
                    gs.WriteInternalRegister(6, texture | (2ul << 14) | (0x14ul << 20) |
                        (6ul << 26) | (7ul << 30) | ((ulong)flip << 34) | (0x3800ul << 37) |
                        (5ul << 56) | (1ul << 61));
                    void Vertex(int x, int y)
                    {
                        float s = (x > 0) ^ ((flip & 1) != 0) ? 1 : 0;
                        float t = (y > 0) ^ ((flip & 2) != 0) ? 1 : 0;
                        gs.WriteInternalRegister(2, BitConverter.SingleToUInt32Bits(s) |
                            ((ulong)BitConverter.SingleToUInt32Bits(t) << 32));
                        gs.WriteInternalRegister(1, 0x3F8000009FC47301ul);
                        gs.WriteInternalRegister(5, (uint)((x << 4) | (y << 20)));
                    }
                    Vertex(0, 0);
                    Vertex(width, 0);
                    Vertex(0, 65);
                    Vertex(width, 65);
                }
            }
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Indexed tile width {width}, TEX {texture:X}");
        }
    }

    private static void TestGsQueueWraps()
    {
        using var serial = new Core.Video.SoftwareGsRenderer();
        using var queued = new Core.Video.SoftwareGsRenderer(threaded: true);
        // No VBlank or readback during the burst. Offset the color/position
        // pairs by one command to split a pair at every packet boundary.
        const int points = 3 * 16384;
        foreach (var gs in new[] { serial, queued })
        {
            gs.Reset();
            gs.WriteInternalRegister(0, 0);
            for (int i = 0; i < points; i++)
            {
                gs.WriteInternalRegister(1, 0x80000000u | (uint)i);
                gs.WriteInternalRegister(5, (uint)(((i % 512) << 4) | ((i / 512) << 20)));
            }
            gs.Flush();
            gs.Flush();
        }
        AssertEq(queued.PrimitivesDrawn, (long)points, "Every queued position kicked exactly once");
        Assert(queued.Vram.SequenceEqual(serial.Vram), "Colors and positions survive three ring wraps");
    }

    private static void TestGsQueueBoundary()
    {
        using var queued = new Core.Video.SoftwareGsRenderer(threaded: true);
        using var serial = new Core.Video.SoftwareGsRenderer();
        foreach (bool prim in new[] { false, true })
        foreach (bool vblank in new[] { false, true })
        foreach (bool changeAlpha in new[] { false, true })
        {
            foreach (var gs in new[] { queued, serial })
            {
                gs.Reset();
                new Random(231).NextBytes(gs.Vram);
                int count = 0;
                void Write(byte reg, ulong value)
                {
                    gs.WriteInternalRegister(reg, value);
                    count++;
                }
                void Triangle()
                {
                    Write(5, 0xFFFFul << 32);
                    Write(5, (0xFFFFul << 32) | (380ul << 4));
                    Write(5, (0xFFFFul << 32) | (370ul << 20));
                }
                Write(0x4C, (0xFF000000ul << 32) | (6ul << 16));
                Write(0x4E, 256 | (2ul << 24) | (1ul << 32));
                Write(0x47, 0x5000D);
                Write(6, 0x3000ul | (4ul << 14) | (0x14ul << 20) |
                    (8ul << 26) | (8ul << 30) | (0x3800ul << 37) | (1ul << 61));
                Write(0x1A, prim ? 1ul : 0ul);
                Write(0, 0x1B);
                Write(0x1B, 0x18);
                Write(1, 0x80808080);
                Triangle();
                while (count < 2048) Write(1, 0x60406070);
                if (prim) Write(0, 0x5B);
                else Write(0x1B, 0x58);
                Write(0x42, 0x48);
                Triangle();
                if (changeAlpha) Write(0x42, 0x44);
                Triangle();
                // No partial transport block remains at VBlank or Flush.
                while (count < 4096) Write(1, 0);
                if (vblank) gs.OnVBlank();
                gs.Flush();
            }
            Assert(queued.Vram.SequenceEqual(serial.Vram), "Full queue blocks preserve ABE and ALPHA order");
            if (Environment.ProcessorCount >= 4)
                AssertEq(queued.ParallelBatchCount, changeAlpha ? 2L : 1L, "Split only on conflicting ALPHA");
            if (Environment.GetEnvironmentVariable("EUTHEREMOTION_REQUIRE_GPU") == "1")
                AssertEq(queued.GpuBatchCount, 1L, "Mixed additive and opaque palette batch");
        }
    }

    private static void TestGpuSurfaceReuse()
    {
        using var fast = new Core.Video.SoftwareGsRenderer(threaded: true);
        using var reference = new Core.Video.SoftwareGsRenderer();
        const int texture = 0x3001 * 256;
        bool requireGpu = Environment.GetEnvironmentVariable("EUTHEREMOTION_REQUIRE_GPU") == "1";
        for (int pass = 0; pass < 4; pass++)
        {
            foreach (var gs in new[] { fast, reference })
            {
                if (pass == 0 || pass == 3)
                {
                    gs.Reset();
                    AssertEq(gs.GpuReusedBytes + gs.GpuFilledBytes + gs.GpuUploadedBytes, 0L, "Reset transfers");
                    BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram.Slice(0x3800 * 256), 0x80804020);
                    BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram.Slice(0x3800 * 256 + 4), 0x80204080);
                    gs.WriteInternalRegister(0x4C, (0xFF000000ul << 32) | (6ul << 16));
                    gs.WriteInternalRegister(0x4E, 256 | (10ul << 24) | (1ul << 32));
                    gs.WriteInternalRegister(0x47, gs == fast ? 0x5000Dul : 0x5000Ful);
                    gs.WriteInternalRegister(0, 0x1B);
                    gs.WriteInternalRegister(6, 0x3001ul | (4ul << 14) | (0x14ul << 20) |
                        (8ul << 26) | (8ul << 30) | (1ul << 34) | (0x3800ul << 37) | (1ul << 61));
                }
                if (pass == 2)
                {
                    gs.Vram[texture] = 1;
                    gs.Vram[0] ^= 1;
                    gs.Vram[256 * 8192] = 1;
                }
                gs.WriteInternalRegister(1, 0x3F80000080808080ul);
                for (int i = 0; i < 4; i++)
                {
                    gs.WriteInternalRegister(5, 1ul << 32);
                    gs.WriteInternalRegister(5, (1ul << 32) | (250ul << 4));
                    gs.WriteInternalRegister(5, (1ul << 32) | (250ul << 20));
                }
            }
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Surface reuse pass {pass}");
            if (!requireGpu) continue;
            Assert(fast.GpuFilledBytes > 0, "Uniform surfaces filled");
            AssertEq(fast.GpuReusedBytes, pass is 1 or 2 ? fast.GpuFilledBytes : 0L, "Exact surface reuse");
            AssertEq(fast.GpuUploadedBytes, pass == 2 ? fast.GpuFilledBytes : 0L, "Direct writes invalidate all surfaces");
        }
    }

    private static void TestIndexedZ24()
    {
        using var fast = new Core.Video.SoftwareGsRenderer(threaded: true);
        using var reference = new Core.Video.SoftwareGsRenderer();
        bool requireGpu = Environment.GetEnvironmentVariable("EUTHEREMOTION_REQUIRE_GPU") == "1";
        foreach (bool readOnly in new[] { false, true })
        foreach (uint psm in new uint[] { 0x13, 0x14 })
        foreach (ulong blend in new ulong[] { 0x44, 0x48, 0x42, 0x2000000021 })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.Reset();
                new Random(410).NextBytes(gs.Vram);
                gs.WriteInternalRegister(0x4C, 6ul << 16);
                gs.WriteInternalRegister(0x4E, 0x01000100ul | (readOnly ? 1ul << 32 : 0));
                // Alpha >= 96 is equivalent to > 95. Use the latter to
                // force the reference renderer through its general path.
                gs.WriteInternalRegister(0x47, gs == fast ? 0x5360Bul : 0x535FDul);
                gs.WriteInternalRegister(0x42, blend);
                gs.WriteInternalRegister(6, 0x3000ul | (4ul << 14) | ((ulong)psm << 20) |
                    (8ul << 26) | (8ul << 30) | (1ul << 34) | (0x3800ul << 37) | (1ul << 61));
                void Vertex(int x, int y, float q, uint rgb, uint depth)
                {
                    uint s = BitConverter.SingleToUInt32Bits(q * (x / 312f));
                    uint t = BitConverter.SingleToUInt32Bits(q * (y / 288f));
                    gs.WriteInternalRegister(2, s | ((ulong)t << 32));
                    gs.WriteInternalRegister(1, rgb | 0x80000000u | ((ulong)BitConverter.SingleToUInt32Bits(q) << 32));
                    gs.WriteInternalRegister(5, (uint)((x << 4) | (y << 20)) | ((ulong)depth << 32));
                }
                foreach (uint prim in new uint[] { 0x1B, 0x5B })
                {
                    gs.WriteInternalRegister(0, prim);
                    Vertex(0, 40, 1, 0x44AB17, 0x7F8844);
                    Vertex(316, 40, 0.5f, 0xEE2233, 0xFFFFFF);
                    Vertex(0, 302, 2, 0x237FA0, 0x7F0022);
                }
            }
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Z24 PSM {psm:X}, blend {blend:X}, masked {readOnly}");
            if (requireGpu) AssertEq(fast.GpuBatchCount, 1L, "Z24 GPU submission");
        }
    }

    private static void TestAlphaFeedback()
    {
        using var fast = new Core.Video.SoftwareGsRenderer(threaded: true);
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (var gs in new[] { fast, reference })
        {
            gs.Reset();
            new Random(890).NextBytes(gs.Vram);
            gs.WriteInternalRegister(0x4C, (0xFFFFFFul << 32) | (4ul << 16));
            gs.WriteInternalRegister(0x4E, 1ul << 32);
            gs.WriteInternalRegister(0x47, gs == fast ? 0x30000ul : 0x30003ul);
            gs.WriteInternalRegister(6, (4ul << 14) | (0x1Bul << 20) | (8ul << 26) |
                (8ul << 30) | (1ul << 34) | (0x3800ul << 37) | (1ul << 61));
            gs.WriteInternalRegister(0, 0x153);
            void Vertex(uint x, uint y, uint u, uint v, uint alpha)
            {
                gs.WriteInternalRegister(1, alpha << 24);
                gs.WriteInternalRegister(3, (u << 4) | (v << 20));
                gs.WriteInternalRegister(5, (x << 4) | (y << 20));
            }
            Vertex(2, 0, 0, 0, 0);
            Vertex(256, 0, 254, 0, 128);
            Vertex(2, 240, 0, 240, 255);
        }
        Assert(fast.Vram.SequenceEqual(reference.Vram), "PSMT8H live alpha feedback and interpolation");
    }

    private static void TestPaletteDepth()
    {
        using var fast = new Core.Video.SoftwareGsRenderer(threaded: true);
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (uint psm in new uint[] { 0x13, 0x14 })
        foreach (uint zFormat in new uint[] { 2, 10 })
        foreach (bool blend in new[] { false, true })
        foreach (uint texture in new uint[] { 0x3000, 0, 0x2000 })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.Reset();
                new Random(936).NextBytes(gs.Vram);
                gs.WriteInternalRegister(0x4C, (0xFF000000ul << 32) | (6ul << 16));
                gs.WriteInternalRegister(0x4E, 256 | ((ulong)zFormat << 24) | (1ul << 32));
                gs.WriteInternalRegister(0x47, gs == fast ? 0x5000Dul : 0x5000Ful);
                gs.WriteInternalRegister(0x42, 0x48);
                gs.WriteInternalRegister(0, blend ? 0x5Bul : 0x1Bul);
                foreach (uint mode in new uint[] { 0, 1, 2, 3 })
                {
                    gs.WriteInternalRegister(8, (mode & 1) | ((mode & 2) << 1));
                    gs.WriteInternalRegister(6, texture | (4ul << 14) | ((ulong)psm << 20) |
                        (8ul << 26) | (8ul << 30) | ((ulong)mode << 34) | (0x3800ul << 37) |
                        ((ulong)(mode & 1) << 55) | (3ul << 56) | (1ul << 61));
                    void Vertex(int x, int y, float q, uint depth)
                    {
                        uint s = BitConverter.SingleToUInt32Bits(q * (x / 216f - 0.1f));
                        uint t = BitConverter.SingleToUInt32Bits(q * (y / 180f - 0.1f));
                        gs.WriteInternalRegister(2, s | ((ulong)t << 32));
                        gs.WriteInternalRegister(1, 0xDFE63F97u | ((ulong)BitConverter.SingleToUInt32Bits(q) << 32));
                        gs.WriteInternalRegister(5, (uint)((x << 4) | (y << 20)) | ((ulong)depth << 32));
                    }
                    Vertex(0, 0, 1, 0xF000);
                    Vertex(250, 0, 0.5f, 0x1234);
                    Vertex(0, 250, 2, 0x8888);
                    // Opposite winding, overlapping pixels and a shared edge.
                    Vertex(250, 0, 0.5f, 0x1234);
                    Vertex(0, 250, 2, 0x8888);
                    Vertex(250, 250, 1, 0xFFFF);
                    Vertex(16, 16, 0.00005f, 0xFFFF);
                    Vertex(185, 16, 0.0001f, 0xFFFF);
                    Vertex(16, 185, 0.0002f, 0xFFFF);
                }
            }
            if (texture != 0x3000 || Environment.GetEnvironmentVariable("EUTHEREMOTION_REQUIRE_GPU") == "1")
                AssertEq(fast.GpuBatchCount, texture == 0x3000 ? 4L : 0L, "GPU eligibility and alias check");
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"PSM {psm:X}, read-only Z format {zFormat}, blend {blend}, TEX {texture:X}");
        }
    }

    private static void TestIndexedRowWrap()
    {
        using var fast = new Core.Video.SoftwareGsRenderer();
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (ulong zFormat in new ulong[] { 2, 10 })
        foreach (bool wrapDepth in new[] { false, true })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.Reset();
                // X pages 30 and 31 straddle the VRAM boundary at base 481.
                ulong fb = wrapDepth ? 100ul : 481ul, zb = wrapDepth ? 481ul : 100ul;
                gs.WriteInternalRegister(0x4C, fb | (32ul << 16) | (0xFF000000ul << 32));
                gs.WriteInternalRegister(0x4E, zb | (zFormat << 24));
                gs.WriteInternalRegister(0x40, (2047ul << 16) | (127ul << 48));
                gs.WriteInternalRegister(0x47, gs == fast ? 0x5000Dul : 0x5000Ful);
                BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram.Slice(0x3800 * 256), 0x80804020);
                gs.WriteInternalRegister(6, 0x3000ul | (2ul << 14) | (0x14ul << 20) |
                    (7ul << 26) | (7ul << 30) | (1ul << 34) | (0x3800ul << 37) | (1ul << 61));
                gs.WriteInternalRegister(0, 0x1B);
                gs.WriteInternalRegister(1, 0x3F80000080808080ul);
                void Vertex(int x, int y) => gs.WriteInternalRegister(5,
                    (uint)((x << 4) | (y << 20)) | (0xFFFFul << 32));
                Vertex(1920, 0);
                Vertex(2064, 0);
                Vertex(2064, 128);
            }
            Assert(fast.Vram[..8192].ContainsAnyExcept((byte)0) &&
                fast.Vram[^8192..].ContainsAnyExcept((byte)0), "Writes on both sides of VRAM wrap");
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Wrapped indexed row Z{zFormat} depth={wrapDepth}");
        }
    }

    private static void TestTriangleClutChanges()
    {
        foreach (bool threaded in new[] { false, true })
        {
            using var gs = new Core.Video.SoftwareGsRenderer(threaded: threaded);
            gs.Reset();
            gs.WriteInternalRegister(0x4C, 1ul << 16);
            gs.Vram[0x120000] = 8; // texel (0,0) in both formats
            void Upload(uint bias)
            {
                gs.WriteInternalRegister(0x50, (0x1000ul << 32) | (1ul << 48));
                gs.WriteInternalRegister(0x51, 0);
                gs.WriteInternalRegister(0x52, 16ul | (16ul << 32));
                gs.WriteInternalRegister(0x53, 0);
                for (uint i = 0; i < 256; i += 2)
                {
                    uint even = 0x80000000 | ((i + bias) & 255);
                    gs.WriteInternalRegister(0x54, even | ((ulong)(even + 1) << 32));
                }
            }

            void Draw(ulong format, ulong csm, ulong csa, ulong load, byte expected)
            {
                gs.WriteInternalRegister(6, 0x1200 | (1ul << 14) | (format << 20) |
                    (1ul << 34) | (1ul << 35) | (0x1000ul << 37) |
                    (csm << 55) | (csa << 56) | (load << 61));
                gs.WriteInternalRegister(0, 0x11B); // textured triangle, fixed UV
                gs.WriteInternalRegister(3, 0);
                gs.WriteInternalRegister(5, 0);
                gs.WriteInternalRegister(5, 16ul << 4);
                gs.WriteInternalRegister(5, 16ul << 20);
                AssertEq(gs.Vram[12], expected, $"CLUT at (1,1), format {format:X}, CSM {csm}, CSA {csa}");
            }

            Upload(0);
            Draw(0x13, 0, 0, 1, 16); // CSM1 swaps bits 3 and 4
            Draw(0x13, 1, 0, 0, 8);
            Draw(0x13, 1, 1, 0, 24);
            Draw(0x13, 0, 15, 0, 0); // wrap at entry 256
            Draw(0x14, 0, 0, 0, 8);
            Draw(0x13, 0, 0, 0, 16);
            Upload(32);
            Draw(0x13, 0, 0, 0, 16); // texture upload leaves the CLUT snapshot intact
            Draw(0x13, 0, 0, 1, 48); // same key, new CLUT contents
        }
    }

    private static void TestIndexedProjection()
    {
        // Keep both renderers synchronous to exercise CPU projection even
        // when the OpenCL backend is enabled.
        using var fast = new Core.Video.SoftwareGsRenderer();
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (ulong psm in new ulong[] { 0x13, 0x14 })
        foreach (int length in new[] { 7, 8, 9, 15, 16, 17, 127, 257, 2048 })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.Reset();
                new Random(2026).NextBytes(gs.Vram[0x300000..]);
                int left = length == 2048 ? 0 : 11;
                gs.WriteInternalRegister(0x40, (uint)left | ((ulong)(left + length - 1) << 16) | (31ul << 48));
                gs.WriteInternalRegister(0x4C, (0xFF000000ul << 32) | (32ul << 16));
                gs.WriteInternalRegister(0x4E, 256 | (10ul << 24));
                gs.WriteInternalRegister(0x47, gs == fast ? 0x5000Dul : 0x5000Ful);
                gs.WriteInternalRegister(8, length % 2 == 0 ? 0ul : 5ul);
                // 512 x 256 with a wider pitch to cross page rows in both layouts.
                gs.WriteInternalRegister(6, 0x3000ul | (10ul << 14) | (psm << 20) |
                    (9ul << 26) | (8ul << 30) | (1ul << 34) | (0x3800ul << 37) | (1ul << 61));
                gs.WriteInternalRegister(0, 0x1B);
                void Vertex(int x, int y, float s, float t, float q)
                {
                    gs.WriteInternalRegister(2, BitConverter.SingleToUInt32Bits(s) |
                        ((ulong)BitConverter.SingleToUInt32Bits(t) << 32));
                    gs.WriteInternalRegister(1, 0x80808080u | ((ulong)BitConverter.SingleToUInt32Bits(q) << 32));
                    gs.WriteInternalRegister(5, (uint)((x << 4) | (y << 20)) | (0xFFFFul << 32));
                }
                Vertex(left, 0, -0.125f, 0, 1);
                Vertex(left + length, 0, 1.25f, 0, 0.75f);
                Vertex(left, 32, 0, 1, 1);
            }
            Assert(fast.Vram[..0x100000].ContainsAnyExcept((byte)0), "Triangle wrote pixels");
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Projection PSM {psm:X} width {length}");
        }
    }

    private static void TestIndexedSpans()
    {
        using var fast = new Core.Video.SoftwareGsRenderer(threaded: true);
        using var reference = new Core.Video.SoftwareGsRenderer();
        foreach (bool positiveQ in new[] { false, true })
        foreach (uint psm in new uint[] { 0x13, 0x14 })
        foreach (uint zFormat in new uint[] { 2, 10 })
        foreach (uint texture in new uint[] { 0x3000, 0, 0x2000 })
        {
            foreach (var gs in new[] { fast, reference })
            {
                gs.Reset();
                var rng = new Random(264);
                rng.NextBytes(gs.Vram);
                gs.WriteInternalRegister(0x4C, (0xFF000000ul << 32) | (6ul << 16));
                gs.WriteInternalRegister(0x4E, 256 | ((ulong)zFormat << 24));
                gs.WriteInternalRegister(0x47, gs == fast ? 0x5000Dul : 0x5000Ful);
                gs.WriteInternalRegister(6, texture | (2ul << 14) | ((ulong)psm << 20) |
                    (7ul << 26) | (7ul << 30) | (1ul << 34) | (0x3800ul << 37) |
                    (5ul << 56) | (1ul << 61));
                if (positiveQ && zFormat == 10)
                    gs.WriteInternalRegister(0x40, (383ul << 16) | (71ul << 32) | (320ul << 48));
                gs.WriteInternalRegister(0, 0x1B);
                void Vertex(int x, int y, float q, uint rgb, uint? depth = null)
                {
                    uint s = BitConverter.SingleToUInt32Bits(rng.NextSingle() * 2 - 0.5f);
                    uint t = BitConverter.SingleToUInt32Bits(rng.NextSingle() * 2 - 0.5f);
                    gs.WriteInternalRegister(2, s | ((ulong)t << 32));
                    gs.WriteInternalRegister(1, rgb | 0x80000000u | ((ulong)BitConverter.SingleToUInt32Bits(q) << 32));
                    gs.WriteInternalRegister(5, (uint)((x << 4) | (y << 20)) | ((ulong)(depth ?? (uint)rng.NextInt64(1L << 32)) << 32));
                }
                for (int i = 0; i < 12; i++)
                {
                    int size = i == 0 ? 320 : rng.Next(24, 230);
                    Vertex(0, 0, 1, 0xFFFFFF);
                    Vertex(size, 0, positiveQ ? 0.5f : -1, i == 0 ? 0xFFFFFFu : 0x1300AAu);
                    Vertex(0, size, 1, i == 0 ? 0xFFFFFFu : 0xF38714u);
                }
                if (positiveQ)
                {
                    // Enough overdraw to exercise GPU depth writes even with top clipping.
                    for (int i = 0; i < 3; i++)
                    {
                        Vertex(0, 0, 1, 0xC08030);
                        Vertex(380, 0, 0.75f, 0xFF3050);
                        Vertex(0, 320, 2, 0x3060FF);
                    }
                }
                // Flat Z with high bits set and a zero-Q edge exercises the
                // Z16 truncation and the projection fallback together.
                Vertex(0, 0, 1, 0xD07060, 0x1234FFFF);
                Vertex(256, 0, positiveQ ? 0.5f : -1, 0x506070, 0x1234FFFF);
                Vertex(0, 256, 1, 0xFFE030, 0x1234FFFF);
            }
            if (Environment.GetEnvironmentVariable("EUTHEREMOTION_REQUIRE_GPU") == "1")
                AssertEq(fast.GpuBatchCount, positiveQ && texture == 0x3000 ? 1L : 0L, "GPU depth write eligibility");
            Assert(fast.Vram.SequenceEqual(reference.Vram), $"Indexed span PSM {psm:X}, Z {zFormat}, TEX {texture:X}");
        }
    }

    private static void TestGsBlend()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        var random = new Random(981);
        gs.WriteInternalRegister(0, 6 | 64);
        for (int alpha = 0; alpha < 256; alpha++)
        for (int i = 0; i < 32; i++)
        {
            uint src = (uint)random.Next(1 << 24) | ((uint)alpha << 24);
            uint dst = (uint)random.Next(1 << 24);
            BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram, dst);
            gs.WriteInternalRegister(1, src);
            gs.WriteInternalRegister(5, 0);
            gs.WriteInternalRegister(5, 0x100010);
            for (int lane = 0; lane < 3; lane++)
            {
                int a = (byte)(src >> (8 * lane)), b = (byte)(dst >> (8 * lane));
                AssertEq(gs.Vram[lane], (byte)Math.Clamp(b + (((a - b) * alpha) >> 7), 0, 255), "Source alpha");
            }
        }
    }

    private static void TestGsBlockFill()
    {
        using var blocks = new Core.Video.SoftwareGsRenderer();
        using var scalar = new Core.Video.SoftwareGsRenderer();
        foreach (uint mask in new uint[] { 0, 0xFF000000, 0x0001AA55, uint.MaxValue })
        {
            foreach (var gs in new[] { blocks, scalar })
            {
                gs.Reset();
                new Random(111).NextBytes(gs.Vram);
                // Start on the last page to exercise VRAM wrapping and clipping.
                gs.WriteInternalRegister(0x4C, ((ulong)mask << 32) | (2ul << 16) | 511);
                gs.WriteInternalRegister(0x40, (79ul << 16) | (39ul << 48));
                gs.WriteInternalRegister(0, 6);
                gs.WriteInternalRegister(1, 0x81125634);
                // Force the scalar renderer through an always-passing alpha test.
                gs.WriteInternalRegister(0x47, gs == scalar ? 3ul : 0ul);
                gs.WriteInternalRegister(5, (8ul << 20) | (8ul << 4));
                gs.WriteInternalRegister(5, (64ul << 20) | (128ul << 4));
            }
            Assert(blocks.Vram.SequenceEqual(scalar.Vram), $"Block fill mask {mask:X8}");
        }
    }

    private static void TestGsSharedEdge()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        gs.WriteInternalRegister(0, 4 | (1 << 6)); // alpha-blended triangle strip
        gs.WriteInternalRegister(1, 0x40000080);
        foreach (ulong xyz in new ulong[] { 0, 0x00400000, 0x40, 0x00400040 })
            gs.WriteInternalRegister(5, xyz);
        var fb = gs.GetFrameBufferBgra32(out _, out _, out int stride);
        for (int y = 0; y <= 4; y++)
        for (int x = 0; x <= 4; x++)
            AssertEq(fb[y * stride + x * 4 + 2], (byte)(x < 4 && y < 4 ? 64 : 0), $"Strip coverage {x},{y}");
    }

    private static void TestGifPackedXyzf()
    {
        using var ps2 = new Ps2System();
        ps2.Gs.WriteInternalRegister(0x18, 27648ul | (29184ul << 32));
        ulong tag = 1ul | (1ul << 15) | (1ul << 46) | (6ul << 47) | (3ul << 60);
        ps2.Gif.WriteQword(Vector128.Create(tag, 0x441ul).AsUInt32());
        ps2.Gif.WriteQword(Vector128.Create(255u, 32u, 64u, 128u));
        ps2.Gif.WriteQword(Vector128.Create(29083u, 32468u, 1572480u, 0u));
        ps2.Gif.WriteQword(Vector128.Create(38929u, 33083u, 1572480u, 0u));
        var fb = ps2.Gs.GetFrameBufferBgra32(out _, out _, out int stride);
        AssertEq(fb[224 * stride + 320 * 4 + 2], (byte)255, "XYZF distinct Y lanes");
        AssertEq(fb[244 * stride + 320 * 4 + 2], (byte)0, "XYZF bottom boundary");
    }

    private static void TestGsPrimMode()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        Upload(gs, 0, 8, 0, 1, 0x800000FF);
        gs.WriteInternalRegister(6, 1 | (1ul << 14) | (1ul << 35)); // DECAL, TBP=1
        gs.WriteInternalRegister(1, 0x8000FF00);
        gs.WriteInternalRegister(0, 6); // sprite
        gs.WriteInternalRegister(0x1B, 0x110); // textured, UV
        gs.WriteInternalRegister(0x1A, 0);
        gs.WriteInternalRegister(5, 0);
        gs.WriteInternalRegister(5, 0x100010);
        AssertEq(gs.Vram[0], (byte)255, "PRMODE enables texture");
        gs.WriteInternalRegister(0x1A, 1);
        gs.WriteInternalRegister(5, 0);
        gs.WriteInternalRegister(5, 0x100010);
        AssertEq(gs.Vram[1], (byte)255, "PRIM restores untextured color");
    }

    private static void TestGsSurfaceFormats()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        gs.WriteInternalRegister(0x4C, (2ul << 24) | (1ul << 16)); // PSMCT16
        gs.WriteInternalRegister(0x4E, (1ul << 24) | 1); // Z24 on page 1
        gs.WriteInternalRegister(0x47, 3ul << 16); // ZTE, always
        gs.WriteInternalRegister(0, 6);
        gs.Vram[8192 + 6144 + 3] = 0xAC;
        void Sprite(uint color, uint z)
        {
            gs.WriteInternalRegister(1, color);
            gs.WriteInternalRegister(5, 0);
            gs.WriteInternalRegister(5, ((ulong)z << 32) | 0x00100010);
        }
        Sprite(0x800000FF, 0xAA123456);
        AssertEq(BinaryPrimitives.ReadUInt16LittleEndian(gs.Vram), (ushort)0x801F, "RGB5551 sprite");
        AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[(8192 + 6144)..]), 0xAC123456u, "Z24 high byte");
        gs.WriteInternalRegister(0x47, (3ul << 16) | (3ul << 12) | 1); // ATST never, RGB_ONLY
        Sprite(0x0000FF00, 0x777777);
        AssertEq(BinaryPrimitives.ReadUInt16LittleEndian(gs.Vram), (ushort)0x83E0, "RGB_ONLY preserves alpha");
        AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[(8192 + 6144)..]), 0xAC123456u, "RGB_ONLY preserves Z");
    }

    private static void TestVifUnpack()
    {
        using var ps2 = new Ps2System();
        void Send(params uint[] words)
        {
            foreach (uint word in words) ps2.Vif1.WriteFifoWord(word);
        }
        uint Read(int vector, int lane) => ps2.Bus.Read32(0x1100C000u + (uint)(16 * vector + 4 * lane));
        Send(0x01000102, 0x69020000, 0xFFFF0001, 0x00040003, 0x80000005); // V3-16 skip
        AssertEq(Read(0, 1), uint.MaxValue, "signed Y");
        AssertEq(Read(1, 0), 0u, "skipped vector");
        AssertEq(Read(2, 0), 4u, "X from upper halfword");
        AssertEq(Read(2, 2), 0xFFFF8000u, "negative Z");
        Send(0x30000000, 10, 11, 12, 13, 0x01000201, 0x62034004, 0x000081FF, 0x07001234);
        AssertEq(Read(4, 3), 255u, "unsigned S-8 broadcast");
        AssertEq(Read(5, 1), 11u, "fill from ROW");
        AssertEq(Read(6, 2), 129u, "partial cycle");
        AssertEq(ps2.Vif1.Mark, 0x1234u, "command after padding");
        Send(0x01000101, 0x31000000, 99, 98, 97, 96, 0x20000000, 0xE4, 0x7C010004, 1, 2, 3, 4);
        AssertEq(Read(4, 0), 1u, "unmasked data");
        AssertEq(Read(4, 1), 11u, "row substitution");
        AssertEq(Read(4, 2), 99u, "column substitution");
        AssertEq(Read(4, 3), 255u, "protected lane");
    }

    private static void TestVuMasks()
    {
        using var ps2 = new Ps2System();
        var vu = ps2.Vu1;
        const uint code = 0x11008000, data = 0x1100C000;
        var old = Vector128.Create(0x7FC01234u, 0x80000000u, 0x7F800000u, 0xFFFFFFFFu);
        var input = Vector128.Create(2f, -3f, 4f, -5f);
        vu.Vf[1] = input;
        vu.Vf[2] = Vector128.Create(2f);
        for (uint mask = 0; mask < 16; mask++)
        {
            vu.Vf[3] = vu.Acc = old.AsSingle();
            ps2.Bus.Write128(data, old);
            uint lanes = mask << 21;
            ps2.Bus.Write32(code, 0x8000033C);
            ps2.Bus.Write32(code + 4, lanes | (2u << 16) | (1u << 11) | (3u << 6) | 0x2A); // MUL
            ps2.Bus.Write32(code + 8, lanes | 0x02000800); // SQ vf1, 0(vi0)
            ps2.Bus.Write32(code + 12, 0x40000000 | lanes | (2u << 16) | (1u << 11) | 0x1BC); // MULAx + E
            ps2.Bus.Write32(code + 16, 0x8000033C);
            ps2.Bus.Write32(code + 20, 0x2FF);
            vu.ExecuteMicro(0, 0, 0, 3);
            var stored = ps2.Bus.Read128(data);
            for (int lane = 0; lane < 4; lane++)
            {
                bool update = (mask & (8u >> lane)) != 0;
                uint expected = update ? (input * 2f).AsUInt32().GetElement(lane) : old.GetElement(lane);
                AssertEq(vu.Vf[3].AsUInt32().GetElement(lane), expected, $"VF {mask}/{lane}");
                AssertEq(vu.Acc.AsUInt32().GetElement(lane), expected, $"ACC {mask}/{lane}");
                AssertEq(stored.GetElement(lane), update ? input.AsUInt32().GetElement(lane) : old.GetElement(lane),
                    $"SQ {mask}/{lane}");
            }
        }
        AssertEq(vu.MicroInstructionsExecuted, 48L, "Count NOP and end delay pairs");
    }

    private static void TestVuClip()
    {
        using var ps2 = new Ps2System();
        var vu = ps2.Vu1;
        vu.Vf[1] = Vector128.Create(3f, -4f, 2f, -2f);
        vu.Vf[2] = Vector128.Create(-4f, 4f, -3f, 2f);
        vu.I = 1f;
        void Pair(uint index, uint upper, uint lower = 0x8000033C)
        {
            ps2.Bus.Write32(0x11008000 + index * 8, lower);
            ps2.Bus.Write32(0x11008004 + index * 8, upper);
        }
        Pair(0, 0x01E109FF); // CLIPw vf1,vf1
        Pair(1, 0x01E211FF); // CLIPw vf2,vf2
        Pair(2, 0x01E008DF); // MINIi vf3,vf1,I
        Pair(3, 0x008018DD); // MAXi.y vf3,vf3,I
        Pair(4, 0x01E01110); // MAXx vf4,vf2,vf0
        Pair(5, 0x400002FF, 0x38050000); // FCGET vi5
        Pair(6, 0x2FF);
        vu.ExecuteMicro(0, 0, 0);
        AssertEq(vu.Vi[5], (ushort)((9 << 6) | 38), "Clip signs, absolute W and strict bounds");
        AssertEq(vu.Vf[3].GetElement(0), 1f, "MINIi upper bound");
        AssertEq(vu.Vf[3].GetElement(1), 1f, "MAXi lower bound");
        AssertEq(vu.Vf[3].GetElement(3), -2f, "MAXi preserves unselected W");
        AssertEq(vu.Vf[4].GetElement(0), 0f, "MAXx clamps negative X");
        AssertEq(vu.Vf[4].GetElement(1), 4f, "MAXx retains positive Y");
        vu.ExecuteMicro(0, 0, 0);
        AssertEq(vu.ClipFlags, 0x266266u, "Four clip results survive across micro calls");
        AssertEq(vu.Vi[5], (ushort)0x266, "FCGET reads only twelve low bits");
        foreach (var (instruction, expected) in new (uint, ushort)[]
        {
            (0x20100001, 1), (0x20000001, 0), (0x24100000, 1),
            (0x24000002, 0), (0x26EFFFFE, 1), (0x26EFFFFC, 0)
        })
        {
            Pair(0, 0x2FF, 0x22100001); // FCSET
            Pair(1, 0x400002FF, instruction);
            Pair(2, 0x2FF);
            vu.ExecuteMicro(0, 0, 0);
            AssertEq(vu.Vi[1], expected, $"Clip predicate {instruction:X8}");
        }
    }

    private static void TestVuSharedInputs()
    {
        const uint code = 0x11008000, data = 0x1100C000;
        foreach (bool jit in new[] { false, true })
        {
            using var ps2 = new Ps2System();
            var vu = ps2.Vu1;
            vu.UseJit = jit;
            uint slot = 0;
            void Pair(uint lower, uint upper)
            {
                ps2.Bus.Write32(code + slot * 8, lower);
                ps2.Bus.Write32(code + slot * 8 + 4, upper);
                slot++;
            }

            // VF1 holds (3,4,0,9). Both stores must see the input to the paired multiply.
            const uint mul = 0x01E0085E; // MULi vf1,vf1,I
            Pair(0x03E00800, mul); // SQ vf1,0(vi0)
            Pair(0x81E10B7D, mul); // SQI vf1,(vi1++)
            Pair(0x80000F3F, mul); // ERLENG vf1
            Pair(0x81E5067C, 0x2FF); // MFP vf5
            Pair(0x80600FBD, mul); // ERSQRT vf1.w
            Pair(0x81E6067C, 0x2FF); // MFP vf6
            Pair(0x80400FFE, 0x2FF); // EEXP vf1.z
            Pair(0x81E7067C, 0x2FF); // MFP vf7
            Pair(0x8000033C, 0x01E009FE); // MULAi vf1,I
            Pair(0x8000033C, 0x01E008E7); // MSUBi vf3,vf1,I
            Pair(0x8000033C, 0x01E00921); // MADDq vf4,vf1,Q
            Pair(0x8000033C, 0x400002FF); // E terminates the compiled prefix.
            Pair(0x8000033C, 0x2FF);
            var start = Vector128.Create(3f, 4f, 0f, 9f);
            for (int i = 0; i < 135; i++)
            {
                vu.Vf[1] = start;
                vu.Vi[1] = 1;
                vu.I = 2;
                vu.Q = 3;
                vu.Acc = Vector128.Create(-1f);
                vu.ExecuteMicro(0, 0, 0, (int)slot);
            }
            Assert(ps2.Bus.Read128(data) == start.AsUInt32(), "SQ reads old VF");
            Assert(ps2.Bus.Read128(data + 16) == (start * 2).AsUInt32(), "SQI reads old VF");
            AssertEq(vu.Vi[1], (ushort)2, "SQI increments once");
            Assert(vu.Vf[1] == start * 16, "upper writes survive lower reads");
            Assert(vu.Vf[5] == Vector128.Create(1f / 20), "reciprocal XYZ length");
            Assert(vu.Vf[6] == Vector128.Create(1f / MathF.Sqrt(72)), "reciprocal sqrt of old W");
            Assert(vu.Vf[7] == Vector128.Create(1f), "exp of zero");
            Assert(vu.Acc == start * 32, "MULAi");
            Assert(vu.Vf[3] == Vector128<float>.Zero, "MSUBi");
            Assert(vu.Vf[4] == start * 80, "MADDq");
            if (jit && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian)
                Assert(vu.CompiledPairs > 0, "shared operands reached compiled execution");
        }
    }

    private static void TestVuVectorCompiler()
    {
        using var compiled = new Ps2System();
        using var reference = new Ps2System { UseJit = false };
        const uint code = 0x11008000;
        uint[] lower =
        [
            0x10010005, // IADDIU vi1,vi0,5
            0x12020809, // ISUBIU vi2,vi1,9
            0x0B4207FF, // ISW.xz vi2,-1(vi0)
            0x090307FF, // ILW.x vi3,-1(vi0)
            0x10000009, // discard write to vi0
            0x81E4037C, // LQI with vi0 as base
            0x10050007, // read vi0 after post-increment
            0x40000000  // End the block with a branch at the step limit
        ];
        // Try every upper function and special subfunction separately.
        // Padding keeps the operation under test in a compilable block.
        foreach (var system in new[] { compiled, reference })
        {
            for (uint slot = 0; slot < 192; slot++)
            {
                uint op = slot < 64 ? (3u << 6) | slot
                    : (((slot - 64) >> 2) << 6) | 0x3Cu | (slot & 3);
                for (uint i = 0; i < 8; i++)
                {
                    uint addr = code + slot * 64 + i * 8;
                    uint mask = slot % 3 == 0 ? 15u : 10u;
                    uint upper = i == 0 ? (mask << 21) | (2u << 16) | (1u << 11) | op : 0x2FFu;
                    system.Bus.Write32(addr, lower[i]);
                    system.Bus.Write32(addr + 4, upper);
                }
            }
        }
        for (uint slot = 0; slot < 192; slot++)
        {
            foreach (var system in new[] { compiled, reference })
            {
                var vu = system.Vu1;
                for (int n = 0; n < 132; n++)
                {
                    vu.Vf[1] = Vector128.Create(-3.125f, 4.75f, -0.5f, 1f);
                    vu.Vf[2] = Vector128.Create(2f, -2f, 0.125f, 1.75f);
                    vu.Vf[3] = Vector128.Create(-7f);
                    vu.Acc = Vector128.Create(0.75f);
                    vu.Q = 3.25f;
                    vu.I = -1.5f;
                    vu.ExecuteMicro(slot * 8, 0, 0, 8);
                }
            }
            var a = compiled.Vu1;
            var b = reference.Vu1;
            for (int reg = 0; reg <= 4; reg++)
                Assert(a.Vf[reg].AsUInt32() == b.Vf[reg].AsUInt32(), $"Upper {slot:X} vf{reg}");
            Assert(a.Acc.AsUInt32() == b.Acc.AsUInt32(), $"Upper {slot:X} accumulator");
            AssertEq(a.ClipFlags, b.ClipFlags, "CLIP history");
            AssertEq(a.Vi[3], (ushort)0xFFFC, "Wrapped integer load");
            AssertEq(a.Vi[5], (ushort)7, "Zero after LQI");
        }
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian)
            AssertEq(compiled.Vu1.BlocksGenerated, 192, "Every function reached compiled execution");
    }

    private static void TestVuCompiledLoop()
    {
        using var compiled = new Ps2System();
        using var reference = new Ps2System { UseJit = false };
        const uint code = 0x11008000;
        void Pair(uint index, uint lower, uint upper = 0x2FF)
        {
            foreach (var system in new[] { compiled, reference })
            {
                system.Bus.Write32(code + index * 8, lower);
                system.Bus.Write32(code + index * 8 + 4, upper);
            }
        }

        // Test the old vi2 before the delay pair decrements it. The loop
        // must execute once more when the decrement changes 1 to 0.
        Pair(0, 0x26FFFFFF); // FCOR sets vi1 to 1
        Pair(1, 0x80012130); // IADD vi4,vi4,vi1
        Pair(2, 0x5A0017FD); // IBGTZ vi2,-3
        Pair(3, 0x800217F2); // IADDI vi2,vi2,-1
        Pair(4, 0x8000033C, 0x400002FF);
        Pair(5, 0x10050009);
        var a = compiled.Vu1;
        var b = reference.Vu1;
        void Compare(int budget)
        {
            a.Vi[2] = b.Vi[2] = 5;
            a.ExecuteMicro(0, 0, 0, budget);
            b.ExecuteMicro(0, 0, 0, budget);
            Assert(a.Vi.AsSpan().SequenceEqual(b.Vi) && a.Vf.AsSpan().SequenceEqual(b.Vf), $"Loop registers at {budget}");
            AssertEq(a.Pc, b.Pc, "Loop next PC");
            AssertEq(a.StepLimitHits, b.StepLimitHits, "Loop budget");
            AssertEq(a.MicroInstructionsExecuted, b.MicroInstructionsExecuted, "Loop pair count");
            AssertEq(a.I, b.I, "Immediate in delay pair");
        }

        for (int i = 0; i < 140; i++) Compare(26);
        a.Vi[4] = b.Vi[4] = 0;
        long before = a.CompiledPairs;
        Compare(26);
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian)
            AssertEq(a.CompiledPairs - before, 24L, "Six complete compiled iterations including delay pairs");
        AssertEq(a.Vi[4], (ushort)6, "Count all iterations");
        AssertEq(a.Vi[2], ushort.MaxValue, "Decision precedes delay write");
        for (int budget = 1; budget <= 27; budget++) Compare(budget);

        // Replace only the delay pair. An immediate with branch bits is data.
        Pair(3, 0x40000000, 0x800002FF);
        for (int i = 0; i < 140; i++) Compare(19);
        AssertEq(a.I, 2f, "Recompiled immediate");
        Pair(3, 0x80021BFC); // MTIR vi2,vf3x, via the generic lower dispatcher
        for (int i = 0; i < 140; i++) Compare(10);
        AssertEq(a.Vi[2], (ushort)0, "Generic delay operation");
        Pair(3, 0x10060003, 0x400002FF); // E in the delay pair
        for (int i = 0; i < 140; i++) Compare(5);
        AssertEq(a.Pc, 8u, "End after one pair at the branch target");

        Pair(0, 0x5A0017FF); // IBGTZ vi2,-1
        Pair(1, 0x800217F2);
        Pair(2, 0x8000033C, 0x400002FF);
        Pair(3, 0x8000033C);
        for (int i = 0; i < 140; i++) Compare(14);
        before = a.CompiledPairs;
        Compare(14);
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian)
            AssertEq(a.CompiledPairs - before, 12L, "Two-pair loop");
        for (int budget = 1; budget <= 14; budget++) Compare(budget);
    }

    private static void TestVuProgramReuse()
    {
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled || !BitConverter.IsLittleEndian) return;
        using var ps2 = new Ps2System();
        const uint code = 0x11008000;
        var vu = ps2.Vu1;
        for (uint i = 0; i < 5; i++)
        {
            ps2.Bus.Write32(code + i * 8, 0x8000033C);
            ps2.Bus.Write32(code + i * 8 + 4, i == 3 ? 0x400002FFu : 0x2FFu);
        }

        void Run(uint value, int budget)
        {
            // Replace only the middle pair. A match on the entry word is insufficient.
            ps2.Bus.Write32(code + 8, 0x10010000 | value);
            vu.Vi[1] = 0;
            vu.ExecuteMicro(0, 0, 0, budget);
            AssertEq(vu.Vi[1], (ushort)value, "Selected VU program");
        }

        for (uint value = 1; value <= 3; value++)
            for (int i = 0; i < 140; i++) Run(value, 5);
        AssertEq(vu.BlocksGenerated, 3, "Three versions at one PC");
        long before = vu.CompiledPairs;
        Run(1, 2);
        AssertEq(vu.CompiledPairs, before, "Restored block respects partial budget");
        for (uint i = 0; i < 600; i++) Run(1 + i % 3, 5);
        AssertEq(vu.CompiledPairs - before, 1800L, "Reused each three-pair prefix");
        AssertEq(vu.BlocksGenerated, 3, "No recompilation after repeated uploads");
        vu.Reset();
        Run(2, 5);
        AssertEq(vu.CompiledPairs, 0L, "Reset clears alternate versions");
    }

    private static void TestVuCompiler()
    {
        using var compiled = new Ps2System();
        using var reference = new Ps2System { UseJit = false };
        const uint code = 0x11008000;
        const uint nop = 0x2FF;
        void Pair(int slot, uint lower, uint upper = nop)
        {
            foreach (var system in new[] { compiled, reference })
            {
                system.Bus.Write32(code + (uint)slot * 8, lower);
                system.Bus.Write32(code + (uint)slot * 8 + 4, upper);
            }
        }
        Pair(0, 0x10010005); // IADDIU vi1,vi0,5
        Pair(1, 0x3F800000, 0x800002FF); // I = 1
        Pair(2, 0x03E10800, 0x01E00062); // ADDi vf1,vf0 followed by SQ
        Pair(3, 0x01E20800); // LQ vf2,0(vi1)
        Pair(4, 0x81E10B7D); // SQI
        Pair(5, 0x81E30B7C); // LQI
        Pair(6, 0x10000003); // discarded write to vi0
        Pair(7, 0x40000002); // branch to 10
        Pair(8, 0x10040009); // delay
        Pair(9, 0x1004000A); // skipped
        Pair(10, 0x8000033C, 0x400002FF);
        Pair(11, 0x10050002);
        void Compare(int budget)
        {
            var a = compiled.Vu1;
            var b = reference.Vu1;
            a.ExecuteMicro(0, 0, 0, budget);
            b.ExecuteMicro(0, 0, 0, budget);
            Assert(a.Vi.AsSpan().SequenceEqual(b.Vi) && a.Vf.AsSpan().SequenceEqual(b.Vf), "VU JIT registers");
            Assert(compiled.Bus.Read128(0x1100C050) == reference.Bus.Read128(0x1100C050), "VU JIT store");
            AssertEq(a.Pc, b.Pc, "VU JIT PC");
            AssertEq(a.MicroInstructionsExecuted, b.MicroInstructionsExecuted, "VU JIT pair count");
            AssertEq(a.StepLimitHits, b.StepLimitHits, "VU JIT limit");
            AssertEq(a.I, b.I, "VU JIT immediate");
        }
        for (int i = 0; i < 160; i++) Compare(11);
        AssertEq(reference.Vu1.CompiledPairs, 0L, "Interpreter-only mode");
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian)
            Assert(compiled.Vu1.CompiledPairs > 0, "Warm block used");
        foreach (int budget in new[] { 3, 7, 8, 9, 10, 11 }) Compare(budget);
        Pair(6, 0x10060007); // overwrite in the middle of a cached block
        Compare(11);
        AssertEq(compiled.Vu1.Vi[6], (ushort)7, "Microcode replacement visible immediately");
        for (int i = 0; i < 140; i++) Compare(11);
        Pair(7, 0x52000002); // IBNE vi0,vi0 falls through
        for (int i = 0; i < 140; i++) Compare(12);
        AssertEq(compiled.Vu1.Vi[4], (ushort)10, "Untaken branch reaches fallthrough");
        Pair(2, 0x8000033C, 0x400002FF);
        Compare(11);
        AssertEq(compiled.Vu1.Pc, 32u, "Replacement E-bit takes effect");
        // XGKICK must expose the exact PC and count even after a compiled prefix.
        Pair(2, 0x8000033C);
        Pair(7, 0x800006FC);
        compiled.Bus.Write128(0x1100C000, Vector128.Create(1ul | (1ul << 15) | (1ul << 60), 0xEul).AsUInt32());
        compiled.Bus.Write128(0x1100C010, Vector128.Create(0ul, 0x61ul).AsUInt32());
        var gs = (Core.Video.SoftwareGsRenderer)compiled.Gs;
        gs.WritePrivilegedRegister(0x12001010, 0);
        long observed = -1;
        gs.OnGsIrq = () =>
        {
            AssertEq(compiled.Vu1.Pc, 56u, "Callback PC after compiled prefix");
            observed = compiled.Vu1.MicroInstructionsExecuted;
        };
        for (int i = 0; i < 140; i++)
        {
            long before = compiled.Vu1.MicroInstructionsExecuted;
            compiled.Vu1.ExecuteMicro(0, 0, 0, 12);
            AssertEq(observed, before + 7, "Callback count after compiled prefix");
        }
        Pair(7, 0x40000002);
        Pair(8, 0x800006FC); // XGKICK in the branch delay pair
        gs.OnGsIrq = () =>
        {
            AssertEq(compiled.Vu1.Pc, 64u, "Callback PC in delay pair");
            observed = compiled.Vu1.MicroInstructionsExecuted;
        };
        for (int i = 0; i < 140; i++)
        {
            long before = compiled.Vu1.MicroInstructionsExecuted;
            compiled.Vu1.ExecuteMicro(0, 0, 0, 11);
            AssertEq(observed, before + 8, "Callback count in delay pair");
            AssertEq(compiled.Vu1.Pc, 96u, "Resume after branch target and E delay");
        }
        compiled.Vu1.Reset();
        AssertEq(compiled.Vu1.BlocksGenerated, 0, "Reset clears compiled blocks");
    }

    private static void TestVuMemoryWrap()
    {
        using var ps2 = new Ps2System();
        var vu = ps2.Vu1;
        vu.Vf[31] = Vector128.Create(1f, 2f, 3f, 4f);
        vu.Vi[3] = 1023;
        const uint code = 0x11008000;
        ps2.Bus.Write32(code, 0x03E0FFFF); // SQ vf31,-1(vi0)
        ps2.Bus.Write32(code + 4, 0x400002FF);
        ps2.Bus.Write32(code + 8, 0x015E1800); // LQ.xz vf30,0(vi3)
        ps2.Bus.Write32(code + 12, 0x2FF);
        vu.ExecuteMicro(0, 0, 0, 1);
        AssertEq(vu.StepLimitHits, 1L, "E without delay slot reaches limit");
        AssertEq(vu.Pc, 8u, "PC at step limit");
        vu.ExecuteMicro(0, 0, 0, 2);
        AssertEq(vu.Vf[30].GetElement(0), 1f, "Wrapped load X");
        AssertEq(vu.Vf[30].GetElement(1), 0f, "Masked load Y");
        AssertEq(vu.Vf[30].GetElement(2), 3f, "Wrapped load Z");
        AssertEq(vu.MicroInstructionsExecuted, 3L, "Count both calls");
        AssertEq(vu.StepLimitHits, 1L, "Delay slot completed at limit");
    }

    private static void TestVuDelayAndConversion()
    {
        using var ps2 = new Ps2System();
        const uint code = 0x11008000;
        const uint nop = 0x2FF;
        void Pair(uint index, uint lower, uint upper)
        {
            ps2.Bus.Write32(code + index * 8, lower);
            ps2.Bus.Write32(code + index * 8 + 4, upper);
        }
        ps2.Vu1.Vf[1] = Vector128.Create(-32, 64, 16, 0).AsSingle();
        Pair(0, 0x40000002, nop); // B +2 -> pair 3
        Pair(1, 0x10010007, 0x01E2093D); // delay: IADDIU vi1,vi0,7 | ITOF4 vf2,vf1
        Pair(2, 0x10010009, nop); // skipped
        Pair(3, 0x8000033C, 0x41E3117D); // FTOI4 vf3,vf2 + E
        Pair(4, 0x80041BFC, nop); // MTIR vi4,vf3x in E delay
        ps2.Vu1.ExecuteMicro(0, 0, 0, 10);
        AssertEq(ps2.Vu1.Vi[1], (ushort)7, "Branch delay slot");
        AssertEq(ps2.Vu1.Vf[2].GetElement(0), -2f, "ITOF4");
        AssertEq(ps2.Vu1.Vf[3].AsInt32().GetElement(1), 64, "FTOI4");
        AssertEq(ps2.Vu1.Vi[4], (ushort)0xFFE0, "End delay slot MTIR");
        AssertEq(ps2.Vu1.Pc, 40u, "MSCNT resume address");
        ps2.Vu1.Vf[14] = Vector128.Create(1f, 2f, 3f, 4f);
        Pair(0, 0x806077BE, nop); // ERCPR P,vf14w
        Pair(1, 0x8117067C, nop | 0x40000000); // MFP.x vf23,P
        Pair(2, 0x8000033C, nop);
        ps2.Vu1.ExecuteMicro(0, 0, 0, 4);
        AssertEq(ps2.Vu1.Vf[23].GetElement(0), 0.25f, "ERCPR and MFP.x");
        AssertEq(ps2.Vu1.Vf[23].GetElement(1), 0f, "MFP lane mask");

        // JALR must read the old target before overwriting its own source.
        // 0x800 pairs wraps to address zero, which is a valid branch target.
        ps2.Vu1.Vi[1] = 0x800;
        Pair(2046, (0x25u << 25) | (1u << 16) | (1u << 11), nop);
        Pair(2047, 0x10020003, nop); // delay: IADDIU vi2,vi0,3
        Pair(0, 0x10030005, nop | 0x40000000);
        Pair(1, 0x8000033C, nop);
        ps2.Vu1.ExecuteMicro(2046, 0, 0, 4);
        AssertEq(ps2.Vu1.Vi[1], (ushort)0, "Wrapped link");
        AssertEq(ps2.Vu1.Vi[2], (ushort)3, "Delay at end of micro memory");
        AssertEq(ps2.Vu1.Vi[3], (ushort)5, "Jump to first pair");
        AssertEq(ps2.Vu1.Pc, 16u, "Wrapped branch resume");

        Pair(8, (0x25u << 25) | (1u << 16) | (1u << 11), nop);
        Pair(9, 0x8000033C, nop);
        ps2.Vu1.ExecuteMicro(8, 0, 0, 4);
        AssertEq(ps2.Vu1.Vi[1], (ushort)10, "JALR link in source register");
        AssertEq(ps2.Vu1.Pc, 16u, "JALR uses old zero target");
        AssertEq(ps2.Vu1.StepLimitHits, 0L, "Both branches reached E delay");
    }
    private static void TestBootArguments()
    {
        var ram = new byte[1024];
        const string path = @"cdrom0:\GAME.ELF;1";
        Ps2System.WriteBootArguments(ram, 128, path);
        AssertEq(BitConverter.ToInt32(ram, 128), 1, "Boot argc");
        int name = BitConverter.ToInt32(ram, 132);
        AssertEq(BitConverter.ToInt32(ram, 136), 0, "Argument terminator");
        Assert(Encoding.ASCII.GetString(ram, name, path.Length + 1) == path + "\0", "Boot filename");
        var before = ram.ToArray();
        foreach (uint address in new uint[] { 0, 3, 128, 1000, 0xfffffff0 })
            Ps2System.WriteBootArguments(ram, address, "other");
        Assert(before.SequenceEqual(ram), "Preserve existing or invalid argument buffers");
    }

    private static void TestDvdToc()
    {
        string path = Path.GetTempFileName();
        try
        {
            const uint layer = 200000;
            // A sparse ISO with padding is single-layer until it has a second descriptor.
            using (var file = File.Create(path))
            {
                file.SetLength(2L * layer * 2048);
                file.Position = 16 * 2048;
                file.Write("\u0001CD001"u8);
                file.Position = 16 * 2048 + 80;
                Span<byte> size = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(size, layer);
                file.Write(size);
            }

            using var ps2 = new Ps2System();
            var bus = ps2.IopBus;
            using (var single = Core.Loader.Iso9660Disc.Open(path))
            {
                AssertEq(single.Layer1Start, 0u, "padding is not a second layer");
                bus.Cdvd.Disc = single;
                bus.Cdvd.Write8(4, 9);
                var toc = new byte[2048];
                Assert(bus.Cdvd.ReadNextSector(toc), "single DVD TOC");
                AssertEq(toc[14], (byte)1, "single layer format");
                AssertEq(BinaryPrimitives.ReadUInt32BigEndian(toc.AsSpan(20)), 0x30000 + 2 * layer - 1, "single layer end");
            }
            using (var file = File.OpenWrite(path))
            {
                file.Position = (long)layer * 2048;
                file.Write("\u0001CD001"u8);
            }
            using var disc = Core.Loader.Iso9660Disc.Open(path);
            bus.Cdvd.Disc = disc;
            AssertEq(disc.Layer1Start, layer, "second descriptor");
            bus.Write32(0x1f8010b0, 0x1000);
            bus.Write32(0x1f8010b4, 512);
            bus.Write32(0x1f8010b8, 1 << 24);
            bus.Cdvd.Write8(4, 9);
            Assert(!bus.Cdvd.HasPendingRead, "TOC DMA completed");
            AssertEq(bus.Read8(0x100e), (byte)0x21, "dual layer PTP format");
            AssertEq(BinaryPrimitives.ReverseEndianness(bus.Read32(0x1014)), 0x30000 + layer - 1, "layer zero end");
            var buffer = new byte[2064];
            Assert(disc.ReadSectorWithSize(layer, 2064, buffer), "first sector on layer one");
            AssertEq(BinaryPrimitives.ReadUInt32BigEndian(buffer), 0x21030000u, "PTP address restart");
            Assert(buffer.AsSpan(12, 6).SequenceEqual("\u0001CD001"u8), "logical payload unchanged");
        }
        finally { File.Delete(path); }
    }

    private static void TestCdFraming()
    {
        string path = Path.GetTempFileName();
        try
        {
            var image = new byte[17 * 2048];
            "\u0001CD001"u8.CopyTo(image.AsSpan(16 * 2048));
            image[2048] = 0xA5;
            image[4095] = 0x5A;
            File.WriteAllBytes(path, image);
            using var disc = Core.Loader.Iso9660Disc.Open(path);
            var buffer = new byte[2353];
            var drive = new Core.Iop.IopCdvd(_ => { }) { Disc = disc };
            foreach (byte value in new byte[] { 1, 0, 0, 0, 1, 0, 0, 0 })
                drive.Write8(5, value);
            drive.Write8(4, 8);
            AssertEq(drive.ReadSectorSize, 2064, "ReadDVD DMA stride");
            Array.Fill(buffer, (byte)0xCC);
            Assert(drive.ReadNextSector(buffer), "Read DVD sector");
            AssertEq(BinaryPrimitives.ReadUInt32BigEndian(buffer), 0x20030001u, "DVD sector ID");
            Assert(buffer.AsSpan(12, 2048).SequenceEqual(image.AsSpan(2048, 2048)), "DVD payload");
            AssertEq(buffer[2064], (byte)0xCC, "DVD DMA boundary");
            Assert(!drive.HasPendingRead, "DVD read complete");
            foreach (int size in new[] { 2048, 2328, 2340, 2352 })
            {
                Array.Fill(buffer, (byte)0xCC);
                Assert(disc.ReadSectorWithSize(1, size, buffer), "Read cooked CD");
                int offset = Math.Max(0, size - 2328);
                Assert(buffer.AsSpan(offset, 2048).SequenceEqual(image.AsSpan(2048, 2048)), "Payload alignment");
                AssertEq(buffer[size], (byte)0xCC, "DMA boundary");
                if (offset > 0)
                    AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset - 12)), 0x02010200u, "MSF and mode");
            }
        }
        finally { File.Delete(path); }
    }

    private static void Upload(Core.Video.SoftwareGsRenderer gs, int format, int x, int y, int count, params ulong[] data)
    {
        gs.WriteInternalRegister(0x50, ((ulong)format << 56) | (2ul << 48));
        gs.WriteInternalRegister(0x51, ((ulong)x << 32) | ((ulong)y << 48));
        gs.WriteInternalRegister(0x52, (uint)count | (1ul << 32));
        gs.WriteInternalRegister(0x53, 0);
        foreach (ulong word in data) gs.WriteInternalRegister(0x54, word);
    }

    private static void TestEarlyDepth24()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        gs.WriteInternalRegister(0x47, 0x5360B); // GEQUAL, alpha >= 96, RGB_ONLY
        const int depth = 0x20180C, color = 12; // (1,1)
        uint Read(int address) => BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[address..]);
        void Draw(uint z, uint rgba, bool maskZ = false)
        {
            gs.WriteInternalRegister(0x4E, 0x01000100ul | (maskZ ? 1ul << 32 : 0));
            gs.WriteInternalRegister(0, 3);
            gs.WriteInternalRegister(1, rgba);
            ulong xyz = (ulong)z << 32;
            gs.WriteInternalRegister(5, xyz);
            gs.WriteInternalRegister(5, xyz | 64);
            gs.WriteInternalRegister(5, xyz | (4ul << 20));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram[depth..], 0xEE000004);
        Draw(0xFF000003, 0x80112233);
        AssertEq(Read(color), 0u, "High byte ignored for Z24");
        Draw(4, 0x60112233);
        AssertEq(Read(color), 0x60112233u, "Equality passes both tests");
        Draw(5, 0x5F445566);
        AssertEq(Read(color), 0x60445566u, "Failed alpha preserves destination alpha");
        AssertEq(Read(depth), 0xEE000004u, "Failed alpha preserves depth");
        Draw(7, 0x80112233, true);
        AssertEq(Read(depth), 0xEE000004u, "Masked depth");
        Draw(6, 0x80445566);
        AssertEq(Read(depth), 0xEE000006u, "Z24 update preserves upper byte");
    }

    private static void TestTriangleDepth()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        gs.WriteInternalRegister(0x4E, 0x100); // Z32 at 2 MiB
        gs.WriteInternalRegister(0x47, 0x3000D); // Alpha > 0, depth always
        const int address = 0x20180C; // Z32 at (1,1)
        var rng = new Random(191);
        foreach (var (w, h) in new[] { (3, 4), (255, 257), (256, 256), (257, 256), (4095, 4095) })
        {
            gs.WriteInternalRegister(0x40, (4ul << 16) | (4ul << 48));
            for (int i = 0; i < 250; i++)
            {
                ulong a = i == 0 ? uint.MaxValue : (uint)rng.NextInt64(1L << 32);
                ulong b = i == 0 ? a : (uint)rng.NextInt64(1L << 32);
                ulong c = i == 0 ? a - 1 : (uint)rng.NextInt64(1L << 32);
                gs.WriteInternalRegister(0, 3);
                gs.WriteInternalRegister(1, 0x80000000);
                gs.WriteInternalRegister(5, a << 32);
                gs.WriteInternalRegister(5, (b << 32) | ((ulong)(uint)w << 4));
                gs.WriteInternalRegister(5, (c << 32) | ((ulong)(uint)h << 20));
                ulong area = (uint)(w * h);
                uint expected = (uint)(((area - (uint)(w + h)) * a + (uint)h * b + (uint)w * c) / area);
                AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram.Slice(address)), expected, "Exact Z32 interpolation");
            }
        }
    }

    private static void TestTriangleCoverage()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        var rng = new Random(794);
        gs.WriteInternalRegister(0x40, 4 | (60ul << 16) | (3ul << 32) | (61ul << 48));
        gs.WriteInternalRegister(0x18, (32ul << 4) | (32ul << 36));
        var expected = new byte[64 * 64];
        var vx = new int[3];
        var vy = new int[3];
        for (int n = 1; n <= 200; n++)
        {
            gs.WriteInternalRegister(0, 3);
            gs.WriteInternalRegister(1, (uint)n);
            for (int i = 0; i < 3; i++)
            {
                vx[i] = rng.Next(-32, 96);
                vy[i] = rng.Next(-32, 96);
                gs.WriteInternalRegister(5, (uint)(((vx[i] + 32) << 4) | ((vy[i] + 32) << 20)));
            }
            int Cross(int i, int j, int x, int y) =>
                (x - vx[i]) * (vy[j] - vy[i]) - (y - vy[i]) * (vx[j] - vx[i]);
            int sign = Math.Sign(Cross(0, 1, vx[2], vy[2]));
            if (sign == 0) continue;
            bool Inside(int i, int j, int x, int y)
            {
                int edge = sign * Cross(i, j, x, y);
                if (edge != 0) return edge > 0;
                return vy[i] == vy[j] ? sign * (vx[j] - vx[i]) < 0 : sign * (vy[j] - vy[i]) > 0;
            }
            for (int y = 3; y <= 61; y++)
            for (int x = 4; x <= 60; x++)
                if (Inside(0, 1, x, y) && Inside(1, 2, x, y) && Inside(2, 0, x, y))
                    expected[y * 64 + x] = (byte)n;
            var frame = gs.GetFrameBufferBgra32(out _, out _, out int stride);
            for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                if (frame[y * stride + x * 4 + 2] != expected[y * 64 + x])
                    throw new Exception($"Coverage mismatch on triangle {n} at {x},{y}");
        }
    }

    private static void TestTextureAddressing()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        // Draw an 8x8 pattern at page one. TEX0 declares only a 4x4 footprint.
        gs.WriteInternalRegister(0x4C, 0x10001);
        gs.WriteInternalRegister(0, 0);
        for (uint y = 0; y < 8; y++)
        for (uint x = 0; x < 8; x++)
        {
            gs.WriteInternalRegister(1, 0x80000000 | (y << 8) | x);
            gs.WriteInternalRegister(5, (y << 20) | (x << 4));
        }
        gs.WriteInternalRegister(0x4C, 0x10000);
        const ulong tex = 32 | (1ul << 14) | (2ul << 26) | (2ul << 30) | (3ul << 34);
        gs.WriteInternalRegister(6, tex);
        gs.WriteInternalRegister(7, tex);
        void Sample(int context, uint u, uint v, uint expected)
        {
            gs.WriteInternalRegister(0, context == 0 ? 0x116ul : 0x316ul);
            gs.WriteInternalRegister(3, (v << 20) | (u << 4));
            gs.WriteInternalRegister(5, 0);
            gs.WriteInternalRegister(5, (1ul << 20) | 16);
            AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram), 0x80000000 | expected, "Texture address");
        }

        gs.WriteInternalRegister(8, 4); // repeat U, clamp V
        gs.WriteInternalRegister(9, 1); // clamp U, repeat V
        Sample(0, 5, 6, 0x301);
        Sample(1, 5, 6, 0x203);
        gs.WriteInternalRegister(8, 10 | (2ul << 4) | (5ul << 14) | (1ul << 24) | (6ul << 34));
        Sample(0, 0, 9, 0x602);
        gs.WriteInternalRegister(8, 15 | (3ul << 4) | (4ul << 14) | (1ul << 24) | (2ul << 34));
        Sample(0, 9, 11, 0x305);
        gs.WriteInternalRegister(8, 0);
        Sample(0, 9, 11, 0x301);
    }

    private static void TestTextureHighlights()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram.Slice(0x100000), 0xC0E08020u);
        void Draw(ulong tfx, ulong tcc, uint color, uint expected)
        {
            gs.WriteInternalRegister(6, 0x1000 | (1ul << 14) | (tcc << 34) | (tfx << 35));
            gs.WriteInternalRegister(0, 0x13);
            gs.WriteInternalRegister(1, color);
            gs.WriteInternalRegister(5, 0);
            gs.WriteInternalRegister(5, 4ul << 4);
            gs.WriteInternalRegister(5, 4ul << 20);
            AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram.Slice(12)),
                expected, $"TFX={tfx} TCC={tcc} RGBA={color:X8}");
        }

        // Zero vertex alpha must leave the texture visible in HIGHLIGHT2.
        Draw(3, 1, 0x00808080, 0xC0E08020);
        Draw(3, 1, 0x60804080, 0xC0FFA080);
        Draw(2, 1, 0x10804080, 0xD0F05030);
        Draw(2, 1, 0x60804080, 0xFFFFA080);
        Draw(2, 0, 0x60804080, 0x60FFA080);
        Draw(3, 0, 0x10804080, 0x10F05030);
    }

    private static void TestTextureModulation()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        var rng = new Random(915);
        foreach (ulong psm in new ulong[] { 0x13, 0x14 })
        for (int i = 0; i < 256; i++)
        {
            uint tex = (uint)rng.NextInt64(1L << 32);
            uint color = (uint)rng.NextInt64(1L << 32);
            // Index 8 selects entry 16 in CSM1 for PSMT8, entry 8 for PSMT4.
            // Both are at (0,1) in the source palette.
            gs.Vram[0x100000] = 8;
            BinaryPrimitives.WriteUInt32LittleEndian(gs.Vram.Slice(0x120008), tex);
            gs.WriteInternalRegister(6, 0x1000 | (2ul << 14) | (psm << 20) |
                (1ul << 34) | (0x1200ul << 37) | (5ul << 56) | (1ul << 61));
            gs.WriteInternalRegister(0, 0x13);
            gs.WriteInternalRegister(1, color);
            gs.WriteInternalRegister(5, 0);
            gs.WriteInternalRegister(5, 4ul << 4);
            gs.WriteInternalRegister(5, 4ul << 20);
            for (int channel = 0; channel < 4; channel++)
            {
                int shift = channel * 8;
                uint modulated = ((tex >> shift) & 255) * ((color >> shift) & 255) >> 7;
                AssertEq(gs.Vram[12 + channel], (byte)Math.Min(255u, modulated), "Indexed RGBA modulation");
            }
        }
    }

    private static void TestScanoutBlocks()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        new Random(967).NextBytes(gs.Vram);
        gs.WritePrivilegedRegister(0x12000000, 1);
        // Start on the last page, wrap VRAM and scale 224 source rows to 448.
        gs.WritePrivilegedRegister(0x12000080, 223ul << 44);
        const ulong fb = 511 | (11ul << 9) | (5ul << 43);
        gs.WritePrivilegedRegister(0x12000070, fb | (7ul << 32));
        var scalar = gs.GetFrameBufferBgra32(out _, out int height, out int stride).ToArray();
        gs.WritePrivilegedRegister(0x12000070, fb | (8ul << 32));
        var aligned = gs.GetFrameBufferBgra32(out _, out _, out _).ToArray();
        gs.WritePrivilegedRegister(0x12000070, fb | (9ul << 32));
        var right = gs.GetFrameBufferBgra32(out _, out _, out _);
        for (int y = 0; y < height; y++)
        {
            Assert(aligned.AsSpan(y * stride, stride - 4).SequenceEqual(
                scalar.AsSpan(y * stride + 4, stride - 4)), $"Scanout row {y}");
            Assert(aligned.AsSpan(y * stride + stride - 4, 4).SequenceEqual(
                right.Slice(y * stride + stride - 8, 4)), $"Last pixel of scanout row {y}");
        }
    }

    private static void TestGsLayout()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        // Raw byte positions independently check page, block and column selection.
        foreach (var (format, x, y, address) in new[]
        {
            (0, 2, 0, 16), (0, 8, 8, 768), (0, 64, 32, 24576),
            (2, 8, 0, 2), (2, 32, 0, 2048), (10, 32, 0, 4096),
            (0x13, 0, 2, 33), (0x13, 8, 4, 98), (0x30, 0, 0, 6144)
        })
        {
            Upload(gs, format, x, y, 1, 0xAB);
            AssertEq(gs.Vram[address], (byte)0xAB, $"GS format {format:X} at {x},{y}");
        }
        Upload(gs, 0x14, 0, 2, 1, 0xA);
        Upload(gs, 0x14, 4, 0, 1, 0xB);
        AssertEq(gs.Vram[32], (byte)0xAB, "Indexed nibble lanes");
    }

    private static void TestGsPackedTransfer()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        Upload(gs, 0x1B, 0, 0, 4, 0xDDCCBBAA);
        Upload(gs, 1, 0, 0, 4, 0x0807060504030201, 0x0C0B0A09);
        Upload(gs, 0x24, 0, 0, 1, 3);
        Upload(gs, 0x2C, 1, 0, 1, 4);
        AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram), 0xA3030201u, "4HL preserves RGB");
        AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[4..]), 0x4B060504u, "4HH preserves RGB");
        AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[16..]), 0xCC090807u, "RGB spans HWREG");
        AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[20..]), 0xDD0C0B0Au, "RGB preserves alpha");
    }


    public static int Main()
    {
        Run("Fast boot CRT arguments", TestBootArguments);
        Run("DVD TOC and second-layer DMA", TestDvdToc);
        Run("CD and DVD sector framing from ISO", TestCdFraming);
        Run("GS 16-bit FRAME, Z24 and RGB_ONLY", TestGsSurfaceFormats);
        Run("GS attribute selection with PRMODECONT", TestGsPrimMode);
        Run("GS translucent triangle strip owns shared edge once", TestGsSharedEdge);
        Run("GIF packed green and blue lanes in both GS modes", TestPackedChannels);
        Run("GS incremental edges and exact color division", TestTriangleColor);
        Run("CDVD fixed RTC and BCD output", TestFixedRtc);
        Run("GS clipped band edges and threshold", TestGsBandEdges);
        Run("GS command bursts and split register pairs", TestGsQueueWraps);
        Run("GS full queue blocks and changing triangle blend modes", TestGsQueueBoundary);
        Run("GS parallel bands, order and alias fallback", TestGsBands);
        Run("GS threaded command ordering, IRQ, reset and shutdown", TestGsQueue);
        Run("GS destination alpha gates color and Z", TestDestinationAlpha);
        Run("GS subtractive sprite blocks", TestSubtractSprites);
        Run("GS blended sprite fills", TestBlendedSpriteFills);
        Run("GS masked RGB sprite copies", TestSpriteCopies);
        Run("GS depth blocks and alias fallback", TestGsDepthBlocks);
        Run("GS solid blend spans match scalar pixels", TestSolidBlendSpans);
        Run("GS indexed tiles match general rasterizer", TestIndexedTiles);
        Run("GS GPU surface reuse and direct VRAM writes", TestGpuSurfaceReuse);
        Run("GS indexed Z24 blend and RGB_ONLY", TestIndexedZ24);
        Run("GS PSMT8H alpha feedback", TestAlphaFeedback);
        Run("GS read-only depth and additive indexed shading", TestPaletteDepth);
        Run("GS indexed rows cross VRAM boundary", TestIndexedRowWrap);
        Run("GS triangle CLUT reload, offset and layout changes", TestTriangleClutChanges);
        Run("GS projected rows across indexed texture pages", TestIndexedProjection);
        Run("GS indexed spans match general rasterizer", TestIndexedSpans);
        Run("GS source alpha matches channel arithmetic", TestGsBlend);
        Run("GS aligned block fills match individual pixels", TestGsBlockFill);
        Run("GS exact Z32 interpolation around reciprocal cutoff", TestTriangleDepth);
        Run("GS clipped triangle coverage against per-pixel edges", TestTriangleCoverage);
        Run("GS per-context repeat, clamp and regions", TestTextureAddressing);
        Run("GS HIGHLIGHT and HIGHLIGHT2 color and alpha", TestTextureHighlights);
        Run("GS indexed texture modulation and saturation", TestTextureModulation);
        Run("GS aligned scanout, scaling and VRAM wrap", TestScanoutBlocks);
        Run("GS physical page, block and column addresses", TestGsLayout);
        Run("GS RGB24 stream and high indexed lanes", TestGsPackedTransfer);
        Run("IPU bitstream preview and reset", TestIpuInput);
        Run("SPR_FROM destination chains", TestSprDestinationChain);
        Run("IPU DMA refill and decode errors", TestIpuNormalDma);
        Run("IPU source chain backpressure", TestIpuDma);
        Run("EE QFSRV all byte alignments and PPACB decode", TestQfsrv);
        Run("IOP RAM, split blocks, cache isolation and MMIO interrupt", TestIopBlockMemory);
        Run("IOP self jump, delay slot and IRQ equivalence", TestIopIdle);
        Run("EE idle loop batching matches single steps", TestIdleLoop);
        Run("EventScheduler ordering & cancel", TestScheduler);
        Run("EeMemory page-table mirrors & 128-bit access", TestMemoryAndBus);
        Run("R5900 ALU, 64-bit, MULT/MADD & PLZCW", TestR5900Alu);
        Run("R5900 128-bit LQ/SQ & MMI SIMD", TestR5900Mmi);
        Run("R5900 Branch delay slots & Branch-Likely", TestBranches);
        Run("R5900 COP0 exceptions & ERET", TestCop0AndExceptions);
        Run("R5900 COP0 TLBWI KSEG3 (0xFFFF8000) page-table mapping", TestTlbMapping);
        Run("R5900 COP1 single-precision FPU", TestCop1Fpu);
        Run("GIF PATH3 DMA -> Software GS rasterizer & scanout", TestGifAndSoftwareGs);
        Run("Software GS CSR VSync/FINISH, texture & alpha blending", TestGsCsrTextureAlpha);
        Run("Software GS PSMT8/PSMT4 CLUT textures, Z-buffer & alpha test", TestGsClutAndDepthAlpha);
        Run("GIF packed STQ perspective division", TestPackedPerspective);
        Run("GS XYZF fog does not affect Z32 depth", TestFogDepth);
        Run("GIF PACKED XYZF2 keeps Y independent of Z", TestGifPackedXyzf);
        Run("GIF PACKED 128-bit RGBAQ & XYZ2 unpacking", TestGifPackedMode);
        Run("VIF1 packed vectors, skip, fill and mask", TestVifUnpack);
        Run("VU1 simultaneous operands and scalar arithmetic", TestVuSharedInputs);
        Run("VU1 compiled vector functions and integer transfers", TestVuVectorCompiler);
        Run("VU1 compiled loops, delay replacement and partial budgets", TestVuCompiledLoop);
        Run("VU1 recurring microprograms at one PC", TestVuProgramReuse);
        Run("VU1 compiled pairs, delay budget and code replacement", TestVuCompiler);
        Run("VU1 wrapped SQ and masked LQ at step limit", TestVuMemoryWrap);
        Run("VU1 all destination masks for VF, ACC and SQ", TestVuMasks);
        Run("VU1 clipping history, FCGET and masked bounds", TestVuClip);
        Run("VU1 branch and end delay slots, ITOF4, FTOI4 and MTIR", TestVuDelayAndConversion);
        Run("VU1 micro-mode XGKICK -> GIF PATH1 -> GS scanout", TestVu1XgKick);
        Run("HardwareGsRenderer GPU triangle/sprite batching", TestHardwareGsBatcher);
        Run("SPU2 cycle-driven ENVX, key off and retrigger", TestSpuEnvelope);
        Run("SPU2 one audio period per RunFrame", TestSpuFrameClock);
        Run("SPU2 final ADPCM block and audio history", TestSpuHistory);
        Run("SPU2 48-voice PS-ADPCM decoder & stereo mixer", TestSpu2Adpcm);
        Run("GS early Z24 and RGB_ONLY", TestEarlyDepth24);
        Run("VU1 MAC flags and latency", TestVuMacLatency);
        Run("VU1 masked accumulator and multiply-subtract", TestVuSubtract);
        Run("SIO2 DualShock 2 Port 0 controller protocol", TestDualShock2Sio2);
        Run("EE JIT revalidates every word at the page boundary", TestJitShortCode);
        Run("EE JIT signed, likely, link and COP1 branches", TestJitConditionalBranches);
        Run("EE JIT jumps, links and conditional transfers", TestJitTransfers);
        Run("EE JIT returns to hot code after interpreted jumps", TestJitReentry);
        Run("EE JIT partial slices, trace and code changes", TestJitSlices);
        Run("EE JIT store loop and code alias", TestJitStoreLoop);
        Run("EE JIT COP1 arithmetic, transfers and delay slots", TestJitCop1);
        Run("EE and IOP timer clock changes and interrupts", TestTimerClocks);
        Run("EE JIT quadword loop and delay slot", TestJitQuadwordLoop);
        Run("EE JIT quadword transfers, MMIO and code alias", TestJitQuadwords);
        Run("EE JIT store and page boundary", TestJitStoreBoundary);
        Run("EE IL-JIT Dynarec equivalence vs Interpreter", TestEeJitEquivalence);
        Run("EE IL-JIT fastmem LB/LBU/LH/LHU/LW/SW/LD/SD & MOVZ/MOVN", TestEeJitFastmemAndOps);
        Run("ElfLoader + End-to-End ELF Execution", TestElfEndToEnd);

        Console.WriteLine();
        Console.WriteLine($"Results: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new Exception(message);
    }

    private static void AssertEq<T>(T actual, T expected, string label) where T : IEquatable<T>
    {
        if (!actual.Equals(expected))
            throw new Exception($"{label}: expected {expected}, got {actual}");
    }

    private static void TestScheduler()
    {
        var sched = new EventScheduler();
        var log = new List<int>();

        sched.ScheduleRelative(300, ScheduledEventKind.EeTimer1, (_, tag) => log.Add(tag), 2);
        sched.ScheduleRelative(100, ScheduledEventKind.EeTimer0, (_, tag) => log.Add(tag), 1);
        sched.ScheduleRelative(200, ScheduledEventKind.EeTimer2, (_, tag) => log.Add(tag), 99);
        sched.Cancel(ScheduledEventKind.EeTimer2);

        AssertEq(sched.CyclesUntilNextEvent(), 100L, "CyclesUntilNextEvent");
        sched.Advance(100);
        sched.DispatchDueEvents();
        AssertEq(log.Count, 1, "First dispatch count");
        AssertEq(log[0], 1, "First dispatch tag");

        sched.Advance(250);
        sched.DispatchDueEvents();
        AssertEq(log.Count, 2, "Second dispatch count");
        AssertEq(log[1], 2, "Second dispatch tag");
    }

    private static void TestMemoryAndBus()
    {
        using var ps2 = new Ps2System();

        // Main RAM mirrors: KUSEG (0x00100000), KSEG0 (0x80100000), KSEG1 (0xA0100000)
        ps2.Bus.Write32(0x0010_0000u, 0xCAFE_BABEu);
        AssertEq(ps2.Bus.Read32(0x8010_0000u), 0xCAFE_BABEu, "KSEG0 mirror");
        AssertEq(ps2.Bus.Read32(0xA010_0000u), 0xCAFE_BABEu, "KSEG1 mirror");

        // Scratchpad RAM
        var q = Vector128.Create(0x11223344u, 0x55667788u, 0x99AABBCCu, 0xDDEEFF00u);
        ps2.Bus.Write128(0x7000_0010u, q);
        Assert(ps2.Bus.Read128(0x7000_0010u) == q, "Scratchpad 128-bit roundtrip");

        // INTC MMIO: STAT clear-on-1, MASK toggle-on-1
        ps2.Intc.Stat = 0x0Fu;
        ps2.Bus.Write32(0x1000_F000u, 0x05u);
        AssertEq(ps2.Bus.Read32(0x1000_F000u), 0x0Au, "INTC_STAT write-1-to-clear");
        ps2.Bus.Write32(0x1000_F010u, 0x03u);
        ps2.Bus.Write32(0x1000_F010u, 0x01u);
        AssertEq(ps2.Bus.Read32(0x1000_F010u), 0x02u, "INTC_MASK write-1-to-toggle");

        // EE DMAC SPR_TO + SPR_FROM roundtrip
        ps2.Bus.Write32(0x1000_E000u, 1u); // D_CTRL enable
        ps2.Bus.Write128(0x0015_0000u, q);
        ps2.Bus.Write32(0x1000_D410u, 0x0015_0000u); // SPR_TO MADR
        ps2.Bus.Write32(0x1000_D420u, 1u);           // QWC = 1
        ps2.Bus.Write32(0x1000_D480u, 0x0100u);      // SADR = 0x100
        ps2.Bus.Write32(0x1000_D400u, 0x0100u);      // CHCR STR=1
        Assert(ps2.Bus.Read128(0x7000_0100u) == q, "DMAC SPR_TO transfer");
        ps2.Bus.Write32(0x1000_D010u, 0x0015_0040u);
        ps2.Bus.Write32(0x1000_D020u, 1u);
        ps2.Bus.Write32(0x1000_D080u, 0x0100u);
        ps2.Bus.Write32(0x1000_D000u, 0x0100u);
        Assert(ps2.Bus.Read128(0x0015_0040u) == q, "DMAC SPR_FROM transfer");
        AssertEq(ps2.Bus.Read32(0x1000_D080u), 0x110u, "Normal mode stops after QWC");
    }

    private static void TestR5900Alu()
    {
        using var ps2 = new Ps2System();
        const uint pc = 0x0010_0000u;

        // addiu $t0, $zero, -5  (sign-extends to 64-bit)
        // addiu $t1, $zero, 7
        // mult  $t2, $t0, $t1   (R5900 writes lo to $t2 as well!)
        // madd  $t3, $t1, $t1   (-35 + 49 = 14)
        // plzcw $t4, $t0        (-5 = 0xFFFF_FFFB -> 29 leading sign bits - 1 = 28)
        ps2.Bus.Write32(pc + 0, EncodeI(0x09, 0, 8, -5));
        ps2.Bus.Write32(pc + 4, EncodeI(0x09, 0, 9, 7));
        ps2.Bus.Write32(pc + 8, EncodeR(0x00, 8, 9, 10, 0, 0x18));
        ps2.Bus.Write32(pc + 12, EncodeR(0x1C, 9, 9, 11, 0, 0x00));
        ps2.Bus.Write32(pc + 16, EncodeR(0x1C, 8, 0, 12, 0, 0x04));

        ps2.Ee.Reset(pc);
        ps2.RunInstructions(5);

        AssertEq(ps2.Ee.State.ReadGprS64(8), -5L, "ADDIU 64-bit sign-extend");
        AssertEq(ps2.Ee.State.ReadGprS32(10), -35, "R5900 MULT rd write");
        AssertEq(ps2.Ee.State.ReadGprS32(11), 14, "R5900 MADD rd write");
        AssertEq(ps2.Ee.State.ReadGprU32(12), 28u, "R5900 PLZCW(-5)");
    }

    private static void TestR5900Mmi()
    {
        using var ps2 = new Ps2System();
        const uint pc = 0x0010_0000u;

        var vA = Vector128.Create(10u, 20u, 30u, 40u);
        var vB = Vector128.Create(1u, 2u, 3u, 4u);
        ps2.Bus.Write128(0x0020_0000u, vA);
        ps2.Bus.Write128(0x0020_0010u, vB);

        // lui $s0, 0x0020
        // lq  $t0, 0($s0)
        // lq  $t1, 16($s0)
        // paddw $t2, $t0, $t1   (MMI0 sub=0x00 -> op=0x1C, shamt=0x00, funct=0x08)
        // sq  $t2, 32($s0)
        ps2.Bus.Write32(pc + 0, EncodeI(0x0F, 0, 16, 0x0020));
        ps2.Bus.Write32(pc + 4, EncodeI(0x1E, 16, 8, 0));
        ps2.Bus.Write32(pc + 8, EncodeI(0x1E, 16, 9, 16));
        ps2.Bus.Write32(pc + 12, EncodeR(0x1C, 8, 9, 10, 0x00, 0x08));
        ps2.Bus.Write32(pc + 16, EncodeI(0x1F, 16, 10, 32));

        ps2.Ee.Reset(pc);
        ps2.RunInstructions(5);

        var expected = Vector128.Create(11u, 22u, 33u, 44u);
        Assert(ps2.Bus.Read128(0x0020_0020u) == expected, "LQ + PADDW + SQ 128-bit result");
    }

    private static void TestBranches()
    {
        using var ps2 = new Ps2System();
        const uint pc = 0x0010_0000u;

        // 0: addiu $t0, $zero, 1
        // 4: beql  $t0, $zero, +2   (NOT taken -> MUST nullify delay slot at +8!)
        // 8: addiu $t1, $zero, 99   (nullified!)
        // 12: bne  $t0, $zero, +1   (taken -> executes delay slot at +16, lands at +20)
        // 16: addiu $t2, $zero, 42  (delay slot executes!)
        // 20: addiu $t3, $zero, 7
        ps2.Bus.Write32(pc + 0, EncodeI(0x09, 0, 8, 1));
        ps2.Bus.Write32(pc + 4, EncodeI(0x14, 8, 0, 2));
        ps2.Bus.Write32(pc + 8, EncodeI(0x09, 0, 9, 99));
        ps2.Bus.Write32(pc + 12, EncodeI(0x05, 8, 0, 1));
        ps2.Bus.Write32(pc + 16, EncodeI(0x09, 0, 10, 42));
        ps2.Bus.Write32(pc + 20, EncodeI(0x09, 0, 11, 7));

        ps2.Ee.Reset(pc);
        ps2.RunInstructions(5);

        AssertEq(ps2.Ee.State.ReadGprS32(9), 0, "BEQL delay slot nullified");
        AssertEq(ps2.Ee.State.ReadGprS32(10), 42, "BNE delay slot executed");
        AssertEq(ps2.Ee.State.ReadGprS32(11), 7, "BNE target executed");
    }

    private static void TestCop0AndExceptions()
    {
        using var ps2 = new Ps2System();
        const uint pc = 0x0010_0000u;

        // Clear BEV so exception vector is 0x8000_0180
        ps2.Ee.Reset(pc);
        ps2.Ee.State.Cop0[Cop0Reg.Status] = 0;

        // Exception handler at 0x8000_0180:
        // mfc0  $k0, EPC (14)
        // addiu $k0, $k0, 4
        // mtc0  $k0, EPC (14)
        // addiu $v0, $zero, 123
        // eret
        const uint vec = 0x8000_0180u;
        ps2.Bus.Write32(vec + 0, EncodeR(0x10, 0x00, 26, 14, 0, 0));
        ps2.Bus.Write32(vec + 4, EncodeI(0x09, 26, 26, 4));
        ps2.Bus.Write32(vec + 8, EncodeR(0x10, 0x04, 26, 14, 0, 0));
        ps2.Bus.Write32(vec + 12, EncodeI(0x09, 0, 2, 123));
        ps2.Bus.Write32(vec + 16, EncodeR(0x10, 0x10, 0, 0, 0, 0x18));

        // Main code: syscall; addiu $v1, $zero, 55
        ps2.Bus.Write32(pc + 0, 0x0000_000Cu);
        ps2.Bus.Write32(pc + 4, EncodeI(0x09, 0, 3, 55));

        ps2.RunInstructions(7);

        AssertEq(ps2.Ee.State.ReadGprS32(2), 123, "Exception handler executed");
        AssertEq(ps2.Ee.State.ReadGprS32(3), 55, "ERET resumed after SYSCALL");
        AssertEq((ps2.Ee.State.Cop0[Cop0Reg.Status] & 2u), 0u, "EXL cleared by ERET");
    }

    private static void TestTlbMapping()
    {
        using var ps2 = new Ps2System();
        // Map KSEG3 0xFFFF_8000 (16 KB even page) -> physical Main RAM 0x0001_0000 via ApplyTlbEntry
        uint pageMask = 0x0000_6000u; // 16 KB pages
        uint entryHi = 0xFFFF_8000u;
        uint entryLo0 = ((0x0001_0000u >> 12) << 6) | 0x06u; // PFN=0x10, Dirty=1, Valid=1
        ps2.Memory.ApplyTlbEntry(pageMask, entryHi, entryLo0, 0u);

        ps2.Bus.Write32(0xFFFF_8230u, 0xDEADBEEFu);
        AssertEq(ps2.Bus.Read32(0xFFFF_8230u), 0xDEADBEEFu, "KSEG3 0xFFFF8230 readback");
        AssertEq(ps2.Bus.Read32(0x8001_0230u), 0xDEADBEEFu, "Physical Main RAM mirror");
    }

    private static void TestCop1Fpu()
    {
        using var ps2 = new Ps2System();
        const uint pc = 0x0010_0000u;

        // $f1 = 2.5f, $f2 = 4.0f, $f3 = 3.0f
        // mula.s $f1, $f2      -> ACC = 10.0
        // madd.s $f4, $f2, $f3 -> $f4 = 10.0 + 12.0 = 22.0
        // cvt.w.s $f5, $f4     -> $f5 = 22
        // mfc1 $t0, $f5
        ps2.Ee.Reset(pc);
        ps2.Ee.State.Fpr[1] = 2.5f;
        ps2.Ee.State.Fpr[2] = 4.0f;
        ps2.Ee.State.Fpr[3] = 3.0f;

        ps2.Bus.Write32(pc + 0, EncodeR(0x11, 0x10, 2, 1, 0, 0x1A));  // mula.s $f1, $f2
        ps2.Bus.Write32(pc + 4, EncodeR(0x11, 0x10, 3, 2, 4, 0x1C));  // madd.s $f4, $f2, $f3
        ps2.Bus.Write32(pc + 8, EncodeR(0x11, 0x10, 0, 4, 5, 0x24));  // cvt.w.s $f5, $f4
        ps2.Bus.Write32(pc + 12, EncodeR(0x11, 0x00, 8, 5, 0, 0x00)); // mfc1 $t0, $f5

        ps2.RunInstructions(4);

        AssertEq(ps2.Ee.State.ReadGprS32(8), 22, "FPU MULA.S + MADD.S + CVT.W.S");
    }

    private static void TestGifAndSoftwareGs()
    {
        using var ps2 = new Ps2System();
        // Build a GIF PACKED A+D packet in EE RAM at 0x0012_0000:
        // NLOOP=4, EOP=1, FLG=0 (PACKED), NREG=1, REGS=0xE (A+D)
        const uint pktAddr = 0x0012_0000u;
        ulong gifTagLo = 4ul | (1ul << 15) | (1ul << 60);
        ulong gifTagHi = 0xEul; // A+D
        ps2.Bus.Write128(pktAddr + 0, Vector128.Create(gifTagLo, gifTagHi).AsUInt32());

        // 1) PRIM = 6 (Sprite)
        ps2.Bus.Write128(pktAddr + 16, Vector128.Create(6ul, 0x00ul).AsUInt32());
        // 2) RGBAQ = red (R=0xFF, G=0x10, B=0x20, A=0x80)
        ps2.Bus.Write128(pktAddr + 32, Vector128.Create(0x802010FFul, 0x01ul).AsUInt32());
        // 3) XYZ2 = (10, 20) in 12.4 fixed point
        ulong xyz0 = ((10ul << 4) & 0xFFFFul) | (((20ul << 4) & 0xFFFFul) << 16);
        ps2.Bus.Write128(pktAddr + 48, Vector128.Create(xyz0, 0x05ul).AsUInt32());
        // 4) XYZ2 = (30, 40) in 12.4 fixed point -> kicks 20x20 sprite!
        ulong xyz1 = ((30ul << 4) & 0xFFFFul) | (((40ul << 4) & 0xFFFFul) << 16);
        ps2.Bus.Write128(pktAddr + 64, Vector128.Create(xyz1, 0x05ul).AsUInt32());

        // Kick GIF PATH3 DMA (Normal mode, QWC=5)
        ps2.Bus.Write32(0x1000_E000u, 1u);       // D_CTRL enable
        ps2.Bus.Write32(0x1000_A010u, pktAddr);  // GIF MADR
        ps2.Bus.Write32(0x1000_A020u, 5u);       // GIF QWC = 5
        ps2.Bus.Write32(0x1000_A000u, 0x0101u);  // GIF CHCR DIR=1, STR=1

        var fb = ps2.Gs.GetFrameBufferBgra32(out int w, out int h, out int stride);
        AssertEq(w, 640, "GS FB width");
        AssertEq(h, 448, "GS FB height");
        int pxOff = 25 * stride + 15 * 4; // inside [10..30, 20..40]
        AssertEq(fb[pxOff + 0], (byte)0x20, "GS sprite B");
        AssertEq(fb[pxOff + 1], (byte)0x10, "GS sprite G");
        AssertEq(fb[pxOff + 2], (byte)0xFF, "GS sprite R");
    }

    private static void TestGsCsrTextureAlpha()
    {
        using var ps2 = new Ps2System();
        var swGs = (EutherEmotion.Core.Video.SoftwareGsRenderer)ps2.Gs;

        // Verify CSR VSINT (bit 3) and FIELD toggle (bit 13) on VBlank + FINISH (bit 1)
        ulong csrBefore = swGs.Csr;
        swGs.OnVBlank();
        Assert((swGs.Csr & (1ul << 3)) != 0, "GS CSR VSINT set on VBlank");
        Assert(((swGs.Csr ^ csrBefore) & (1ul << 13)) != 0, "GS CSR FIELD toggled on VBlank");
        swGs.WriteInternalRegister(0x61, 0ul); // FINISH
        Assert((swGs.Csr & (1ul << 1)) != 0, "GS CSR FINISH set");

        // Draw opaque blue background sprite (0,0)-(40,40), then 50% alpha red sprite on top
        swGs.WriteInternalRegister(0x00, 6ul); // Sprite, opaque
        swGs.WriteInternalRegister(0x01, 0x80FF0000ul); // B=255
        swGs.WriteInternalRegister(0x05, 0ul);
        swGs.WriteInternalRegister(0x05, ((40ul << 4) & 0xFFFFul) | (((40ul << 4) & 0xFFFFul) << 16));

        swGs.WriteInternalRegister(0x00, 6ul | (1ul << 6)); // Sprite + ABE (alpha blend)
        swGs.WriteInternalRegister(0x01, 0x400000FFul); // R=255, A=0x40 (50%)
        swGs.WriteInternalRegister(0x05, 0ul);
        swGs.WriteInternalRegister(0x05, ((40ul << 4) & 0xFFFFul) | (((40ul << 4) & 0xFFFFul) << 16));

        var fb = swGs.GetFrameBufferBgra32(out _, out _, out int stride);
        int off = 10 * stride + 10 * 4;
        Assert(fb[off + 0] > 100 && fb[off + 0] < 140, $"Alpha blended B expected ~127, got {fb[off + 0]}");
        Assert(fb[off + 2] > 100 && fb[off + 2] < 140, $"Alpha blended R expected ~127, got {fb[off + 2]}");
    }

    private static void TestPackedPerspective()
    {
        using var ps2 = new Ps2System();
        var gs = (Core.Video.SoftwareGsRenderer)ps2.Gs;
        Upload(gs, 0, 12, 0, 1, 0x800000AB); // texel 4 in block 1
        gs.WriteInternalRegister(6, 1 | (1ul << 14) | (3ul << 26) | (1ul << 35));
        ulong tag = 3 | (1ul << 46) | (0x13ul << 47) | (3ul << 60);
        ps2.Gif.WriteQword(Vector128.Create(tag, 0x512ul).AsUInt32());
        void Vertex(uint x, uint y, float s, float q)
        {
            ps2.Gif.WriteQword(Vector128.Create(s, 0f, q, 0f).AsUInt32());
            ps2.Gif.WriteQword(Vector128.Create(128u));
            ps2.Gif.WriteQword(Vector128.Create(x << 4, y << 4, 0u, 0u));
        }
        Vertex(0, 0, 0, 1);
        Vertex(8, 0, 3, 3);
        Vertex(0, 8, 0, 1);
        var fb = gs.GetFrameBufferBgra32(out _, out _, out int stride);
        // At x=2, S=0.75 and Q=1.5. Linear UV would select texel 2.
        AssertEq(fb[stride + 2 * 4 + 2], (byte)0xAB, "Interpolate STQ before division");
    }

    private static void TestFogDepth()
    {
        using var gs = new Core.Video.SoftwareGsRenderer();
        gs.Reset();
        gs.WriteInternalRegister(0x4E, 1);
        gs.WriteInternalRegister(0x47, 3ul << 16);
        gs.WriteInternalRegister(0, 6);
        gs.WriteInternalRegister(4, 0);
        gs.WriteInternalRegister(4, 0xFE12345600100010);
        AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(gs.Vram[(8192 + 6144)..]), 0x123456u, "XYZF2 writes only Z");
    }

    private static void TestGifPackedMode()
    {
        using var ps2 = new Ps2System();
        // GIFtag: NLOOP=1, EOP=1, PRE=1, PRIM=6 (Sprite), FLG=0 (PACKED), NREG=3, REGS = [RGBAQ(1), XYZ2(5), XYZ2(5)]
        ulong tagLo = 1ul | (1ul << 15) | (1ul << 46) | (6ul << 47) | (3ul << 60);
        ulong tagHi = 0x551ul; // reg0=1 (RGBAQ), reg1=5 (XYZ2), reg2=5 (XYZ2)
        ps2.Gif.WriteQword(Vector128.Create(tagLo, tagHi).AsUInt32());

        // PACKED RGBAQ: 4 x 32-bit lanes -> R=0xAA, G=0xBB, B=0xCC, A=0x80
        ps2.Gif.WriteQword(Vector128.Create(0xAAu, 0xBBu, 0xCCu, 0x80u));
        // PACKED XYZ2 #0: X=20<<4, Y=30<<4, Z=0, ADC=0
        ps2.Gif.WriteQword(Vector128.Create(20u << 4, 30u << 4, 0u, 0u));
        // PACKED XYZ2 #1: X=50<<4, Y=60<<4, Z=0, ADC=0
        ps2.Gif.WriteQword(Vector128.Create(50u << 4, 60u << 4, 0u, 0u));

        var fb = ps2.Gs.GetFrameBufferBgra32(out _, out _, out int stride);
        int off = 40 * stride + 30 * 4;
        AssertEq(fb[off + 0], (byte)0xCC, "GIF PACKED B");
        AssertEq(fb[off + 1], (byte)0xBB, "GIF PACKED G");
        AssertEq(fb[off + 2], (byte)0xAA, "GIF PACKED R");
    }

    private static void TestVu1XgKick()
    {
        using var ps2 = new Ps2System();

        // Place a 5-qword GIF PACKED A+D sprite packet at VU1 Data Memory qword 0 (0x1100_C000)
        // Draws a green (R=0x10, G=0xEE, B=0x30) sprite at (50,60)-(80,90)
        const uint vu1Data = 0x1100_C000u;
        ps2.Bus.Write128(vu1Data + 0, Vector128.Create(4ul | (1ul << 15) | (1ul << 60), 0xEul).AsUInt32());
        ps2.Bus.Write128(vu1Data + 16, Vector128.Create(6ul, 0x00ul).AsUInt32());               // PRIM = Sprite
        ps2.Bus.Write128(vu1Data + 32, Vector128.Create(0x8030EE10ul, 0x01ul).AsUInt32());     // RGBAQ
        ulong xyz0 = ((50ul << 4) & 0xFFFFul) | (((60ul << 4) & 0xFFFFul) << 16);
        ulong xyz1 = ((80ul << 4) & 0xFFFFul) | (((90ul << 4) & 0xFFFFul) << 16);
        ps2.Bus.Write128(vu1Data + 48, Vector128.Create(xyz0, 0x05ul).AsUInt32());
        ps2.Bus.Write128(vu1Data + 64, Vector128.Create(xyz1, 0x05ul).AsUInt32());

        // Write 2 VU1 64-bit instructions at VU1 Code Memory 0 (0x1100_8000):
        // Instr 0: Lower = XGKICK vi00 (op=0x40, op2=0x6C -> shamt=0x1B, funct=0x3C), Upper = NOP + E-bit (0x4000_02FF)
        // Instr 1: delay slot NOP
        const uint vu1Code = 0x1100_8000u;
        uint xgKickLower = (0x40u << 25) | (0x1Bu << 6) | 0x3Cu;
        uint upperEndNop = 0x4000_02FFu;
        ps2.Bus.Write32(vu1Code + 0, xgKickLower);
        ps2.Bus.Write32(vu1Code + 4, upperEndNop);
        ps2.Bus.Write32(vu1Code + 8, 0x8000_033Cu); // Lower NOP
        ps2.Bus.Write32(vu1Code + 12, 0x0000_02FFu); // Upper NOP

        // Kick VU1 via VIF1 MSCAL 0 (0x1400_0000)
        ps2.Bus.Write32(0x1000_5000u, 0x1400_0000u);

        AssertEq(ps2.Vu1.XgKicks, 1L, "VU1 XGKICK count");
        var fb = ps2.Gs.GetFrameBufferBgra32(out _, out _, out int stride);
        int off = 70 * stride + 60 * 4;
        AssertEq(fb[off + 0], (byte)0x30, "VU1 sprite B");
        AssertEq(fb[off + 1], (byte)0xEE, "VU1 sprite G");
        AssertEq(fb[off + 2], (byte)0x10, "VU1 sprite R");

        // FINISH can synchronously expose the current PC inside XGKICK.
        var gs = (Core.Video.SoftwareGsRenderer)ps2.Gs;
        gs.WritePrivilegedRegister(0x12001010, 0);
        uint observedPc = uint.MaxValue;
        long observedCount = -1;
        gs.OnGsIrq = () =>
        {
            observedPc = ps2.Vu1.Pc;
            observedCount = ps2.Vu1.MicroInstructionsExecuted;
        };
        ps2.Bus.Write128(vu1Data, Vector128.Create(1ul | (1ul << 15) | (1ul << 60), 0xEul).AsUInt32());
        ps2.Bus.Write128(vu1Data + 16, Vector128.Create(0ul, 0x61ul).AsUInt32());
        ps2.Bus.Write32(vu1Code + 16, xgKickLower);
        ps2.Bus.Write32(vu1Code + 20, upperEndNop);
        ps2.Vu1.ExecuteMicro(1, 0, 0, 3);
        AssertEq(observedPc, 16u, "PC during FINISH callback");
        AssertEq(observedCount, 3L, "Completed pairs before XGKICK");
        AssertEq(ps2.Vu1.MicroInstructionsExecuted, 5L, "XGKICK counted once");
    }

    private static void TestHardwareGsBatcher()
    {
        using var hwGs = new EutherEmotion.Core.Video.HardwareGsRenderer();
        int flushedVerts = 0;
        hwGs.OnFlushTriangles = (verts, _, _) => flushedVerts += verts.Length;

        using var ps2 = new Ps2System(hwGs);
        hwGs.WriteInternalRegister(0x00, 6ul); // Sprite -> 2 triangles (6 vertices)
        hwGs.WriteInternalRegister(0x01, 0x80FF8040ul);
        hwGs.WriteInternalRegister(0x05, ((10ul << 4) & 0xFFFFul) | (((10ul << 4) & 0xFFFFul) << 16));
        hwGs.WriteInternalRegister(0x05, ((50ul << 4) & 0xFFFFul) | (((50ul << 4) & 0xFFFFul) << 16));

        AssertEq(hwGs.TotalBatchedTriangles, 2L, "HardwareGS sprite -> 2 GPU triangles");
        hwGs.Flush();
        AssertEq(flushedVerts, 6, "HardwareGS flushed 6 vertices");
    }

    private static void TestSpuEnvelope()
    {
        using var ps2 = new Ps2System { UseJit = false };
        ps2.Ee.Reset(0x100000);
        ps2.Bus.Write32(0x100000, 0x1000FFFF); // idle loop
        var spu = ps2.IopBus.Spu2;
        const uint core = 0x1F900400;
        const uint env = core + 10;
        const int tick = (int)(EventScheduler.EeClockHz / Core.Iop.IopSpu2.SampleRate);
        spu.Write16(core + 6, 12 << 10); // one attack step per two samples
        spu.Write16(core + 0x1A0, 1);
        ps2.RunInstructions(2 * tick - 1);
        AssertEq(spu.Read16(env), (ushort)0, "Before first attack step");
        ps2.RunInstructions(1);
        AssertEq(spu.Read16(env), (ushort)7, "ENVX advances without a host audio request");
        AssertEq(spu.Read16(env - 0x400), (ushort)0, "Independent SPU cores");
        spu.Write16(core + 0x1A4, 1);
        AssertEq(spu.Read16(env), (ushort)7, "Key off starts release");
        ps2.RunInstructions(tick);
        AssertEq(spu.Read16(env), (ushort)0, "Release reaches silence");
        spu.Write16(core + 6, 0);
        spu.Write16(core + 0x1A0, 1);
        ps2.RunInstructions(3 * tick);
        AssertEq(spu.Read16(env), (ushort)32767, "Attack saturates");
        ps2.RunInstructions(tick);
        AssertEq(spu.Read16(env), (ushort)16383, "Exponential decay");
        spu.Write16(core + 0x1A0, 1);
        AssertEq(spu.Read16(env), (ushort)0, "Retrigger resets envelope");
    }

    private static void TestSpuFrameClock()
    {
        using var ps2 = new Ps2System { UseJit = false };
        ps2.Ee.Reset(0x100000);
        ps2.Bus.Write32(0x100000, 0x1000FFFF);
        var spu = ps2.IopBus.Spu2;
        const uint core = 0x1F900000;
        spu.Write16(core + 6, 11 << 10); // +7 per sample
        spu.Write16(core + 0x1A0, 1);
        for (int frame = 1; frame <= 2; frame++)
        {
            ps2.RunFrame();
            AssertEq(spu.Read16(core + 10), (ushort)(frame * 800 * 7), "Single clock for frame and instruction runs");
        }
    }

    private static void TestSpuHistory()
    {
        var spu = new Core.Iop.IopSpu2();
        const uint core = 0x1F900000;
        spu.SoundRam[1] = 1; // final block without repeat
        spu.SoundRam.Slice(2, 14).Fill(0x11);
        spu.Write16(core, 0x3FFF);
        spu.Write16(core + 4, 0x1000);
        spu.Write16(core + 0x1A0, 1);
        spu.GenerateFrame();
        var frame = spu.GetAudioBuffer(out _, out _).ToArray();
        for (int i = 0; i < frame.Length / 2; i++)
        {
            Assert((frame[2 * i] > 0) == (i < 28), $"Final ADPCM sample {i}");
            AssertEq(frame[2 * i + 1], (short)0, "Right channel muted");
        }
        AssertEq(spu.Read16(core + 10), (ushort)0, "Stopped voice");
        Assert(spu.GetAudioBuffer(out _, out _).SequenceEqual(frame), "Reading audio does not advance time");
        spu.AdvanceCycles(6144);
        Assert(spu.GetAudioBuffer(out _, out _)[..^2].SequenceEqual(frame.AsSpan(2)), "Circular history");
        spu.Reset();
        Assert(!spu.GetAudioBuffer(out _, out _).ContainsAnyExcept((short)0), "Reset clears audio");
    }

    private static void TestSpu2Adpcm()
    {
        using var ps2 = new Ps2System();
        var spu = ps2.IopBus.Spu2;

        // Write a 16-byte PS-ADPCM block at SPU2 RAM offset 0x1000 (halfword addr 0x0800):
        // shift=0, filter=0, flags=0x03 (loop end + repeat), non-zero nibbles
        byte[] block = new byte[16];
        block[0] = 0x00; // shift=0, filter=0
        block[1] = 0x07; // loop start + repeat + loop end
        for (int i = 2; i < 16; i++) block[i] = 0x35; // alternating +5, +3 nibbles
        block.CopyTo(spu.SoundRam.Slice(0x1000, 16));

        // Configure Core 0 Voice 0: SSA=0x0800, Pitch=0x1000 (48kHz), VolL/R=0x3FFF, KON0=1
        spu.Write16(0x1F90_0000u, 0x3FFF); // VOL_L
        spu.Write16(0x1F90_0002u, 0x3FFF); // VOL_R
        spu.Write16(0x1F90_0004u, 0x1000); // PITCH
        spu.Write16(0x1F90_01C0u, 0x0000); // SSAH
        spu.Write16(0x1F90_01C2u, 0x0800); // SSAL
        spu.Write16(0x1F90_01A0u, 0x0001); // KON0 voice 0

        spu.GenerateFrame();
        var pcm = spu.GetAudioBuffer(out int rate, out int ch);
        AssertEq(rate, 48000, "SPU2 sample rate");
        AssertEq(ch, 2, "SPU2 channels");
        Assert(pcm[0] != 0 && pcm[1] != 0, "SPU2 decoded non-zero stereo PCM");
    }

    private static void TestVuMacLatency()
    {
        foreach (bool jit in new[] { false, true })
        {
            using var system = new Ps2System { UseJit = jit };
            var vu = system.Vu1;
            vu.Vf[1] = Vector128.Create(-1f, 0f, 2f, -3f);
            vu.Vi[1] = 0x94; // X/W negative and Y zero
            vu.Vi[2] = 0xFF;
            const uint nop = 0x2FF;
            void Pair(uint index, uint upper, uint lower = 0x8000033C)
            {
                system.Bus.Write32(0x11008000u + index * 8, lower);
                system.Bus.Write32(0x11008004u + index * 8, upper);
            }
            Pair(0, 0x01E00800); // ADDx vf0,vf1,vf0, discarding the vector
            Pair(1, 0x00200800); // ADDx.w
            Pair(2, nop);
            Pair(3, nop, 0x30030800); // FMEQ before the first result is visible
            Pair(4, nop, 0x30040800); // FMEQ vi4,vi1
            Pair(5, nop, 0x34051000); // FMAND vi5,vi2
            Pair(6, nop, 0x36060800); // FMOR vi6,vi1
            Pair(7, 0x400002FF);
            Pair(8, nop);
            for (int i = 0; i < 160; i++)
            {
                vu.ExecuteMicro(0, 0, 0, 9);
                AssertEq(vu.Vi[3], (ushort)0, "Early MAC read");
                AssertEq(vu.Vi[4], (ushort)1, "Four-pair MAC latency");
                AssertEq(vu.Vi[5], (ushort)0x10, "Masked W sign");
                AssertEq(vu.Vi[6], (ushort)0x94, "Flags survive NOP");
            }
            if (jit && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian)
                Assert(vu.CompiledPairs > 0, "Compiled flag reads");
        }
    }

    private static void TestVuSubtract()
    {
        foreach (bool jit in new[] { false, true })
        {
            using var system = new Ps2System { UseJit = jit };
            var vu = system.Vu1;
            vu.Vf[1] = Vector128.Create(10f, 20f, 30f, 40f);
            vu.Vf[2] = Vector128.Create(1f, 2f, 3f, 4f);
            vu.Vf[3] = Vector128.Create(1f);
            // SUBA, MSUBAw.xy, MSUBz, MSUB. The last two must preserve ACC.
            uint[] ops = [0x01E20AFC, 0x018218FF, 0x01E2190E, 0x01E2196D, 0x400002FF, 0x2FF];
            for (int i = 0; i < ops.Length; i++)
            {
                system.Bus.Write32(0x11008000u + (uint)i * 8, 0x8000033C);
                system.Bus.Write32(0x11008004u + (uint)i * 8, ops[i]);
            }
            for (int i = 0; i < 160; i++) vu.ExecuteMicro(0, 0, 0, 6);
            Assert(vu.Acc == Vector128.Create(5f, 14f, 27f, 36f), "Masked MSUBAw");
            Assert(vu.Vf[4] == Vector128.Create(2f, 11f, 24f, 33f), "MSUBz broadcast");
            Assert(vu.Vf[5] == Vector128.Create(4f, 12f, 24f, 32f), "MSUB vector");
            if (jit && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian)
                Assert(vu.CompiledPairs > 0, "Compiled subtraction block");
        }
    }

    private static void TestDualShock2Sio2()
    {
        using var ps2 = new Ps2System();
        var sio2 = ps2.IopBus.Sio2;

        // Press Start (bit 3) and Cross (bit 14)
        sio2.SetPadButtons(
            select: false, start: true,
            up: false, right: false, down: false, left: false,
            l2: false, r2: false, l1: false, r1: false,
            triangle: false, circle: false, cross: true, square: false);

        // Send DualShock 2 Read Data (0x01, 0x42, 0x00, 0x00, 0x00) on Port 0
        sio2.Write32(0x1F80_8200u, 0u); // SEND3[0]: port 0
        byte[] cmd = [0x01, 0x42, 0x00, 0x00, 0x00];
        foreach (byte b in cmd) sio2.Write32(0x1F80_8260u, b);
        sio2.Write32(0x1F80_8268u, 1u); // CTRL start

        AssertEq(sio2.Read32(0x1F80_826Cu), 0x1100u, "SIO2 RECV1 connected");
        AssertEq(sio2.Read32(0x1F80_8264u), 0xFFu, "DS2 byte 0");
        AssertEq(sio2.Read32(0x1F80_8264u), 0x73u, "DS2 analog ID");
        AssertEq(sio2.Read32(0x1F80_8264u), 0x5Au, "DS2 header");
        AssertEq(sio2.Read32(0x1F80_8264u), (uint)(0xFF & ~(1 << 3)), "DS2 Start pressed");
        AssertEq(sio2.Read32(0x1F80_8264u), (uint)(0xFF & ~(1 << 6)), "DS2 Cross pressed");

        byte[] Transfer(byte command, byte parameter, int length = 9)
        {
            var bytes = new byte[length];
            bytes[0] = 1;
            bytes[1] = command;
            bytes[3] = parameter;
            foreach (byte value in bytes) sio2.Write32(0x1F80_8260, value);
            sio2.Write32(0x1F80_8268, 1);
            for (int i = 0; i < length; i++) bytes[i] = (byte)sio2.Read32(0x1F80_8264);
            return bytes;
        }
        Transfer(0x43, 1);
        AssertEq(Transfer(0x4C, 0)[6], (byte)4, "Digital mode table");
        AssertEq(Transfer(0x4C, 1)[6], (byte)7, "Analog mode table");
        AssertEq(Transfer(0x4F, 0xFF)[8], (byte)0x5A, "Native mode acknowledgement");
        AssertEq(Transfer(0x40, 0)[8], (byte)0x5A, "Pressure configuration acknowledgement");
        Transfer(0x43, 0);
        sio2.SetPadExtraButtons(l2: true, r2: false, l3: false, r3: true);
        sio2.SetPadSticks(short.MinValue, short.MaxValue, 16384, -16384);
        var poll = Transfer(0x42, 0, 21);
        Assert(poll.AsSpan(5, 4).SequenceEqual(new byte[] { 192, 64, 0, 255 }), "DS2 RX RY LX LY");
        AssertEq(poll[1], (byte)0x79, "Native mode ID");
        AssertEq(poll[15], (byte)255, "Cross pressure");
        AssertEq(poll[16], (byte)0, "Square released");
        AssertEq(poll[3], (byte)0xf3, "Start and R3");
        AssertEq(poll[4], (byte)0xbe, "Cross and L2");
        AssertEq(poll[19], (byte)255, "L2 pressure");
        sio2.SetPadExtraButtons(false, true, true, false);
        var swapped = Transfer(0x42, 0, 21);
        AssertEq(swapped[3], (byte)0xf5, "Start and L3");
        AssertEq(swapped[4], (byte)0xbd, "Cross and R2");
        AssertEq(swapped[19], (byte)0, "L2 release");
        AssertEq(swapped[20], (byte)255, "R2 pressure");
        sio2.Reset();
        var reset = Transfer(0x42, 0);
        AssertEq(reset[1], (byte)0x73, "Reset clears native mode");
        Assert(!reset.AsSpan(5, 4).ContainsAnyExcept((byte)128), "Reset centres sticks");
    }

    private static void TestJitShortCode()
    {
        using var ps2 = new Ps2System();
        for (int length = 2; length <= 9; length++)
        {
            uint pc = 0x101000u - (uint)length * 4;
            for (int changed = 0; changed < length; changed++)
            {
                // Place an untaken BNE and its delay slot at the page end.
                for (int i = 0; i < length; i++)
                    ps2.Bus.Write32(pc + (uint)i * 4, i == length - 2 ? EncodeI(5, 0, 0, 2) : 0);
                for (int i = 0; i < 32; i++)
                {
                    ps2.Ee.Reset(pc);
                    ps2.Jit.RunBlock(length);
                }
                AssertEq(ps2.Jit.CompiledBlockCount, 1, "Cached page-end block");
                uint alias = (pc | 0x80000000u) + (uint)changed * 4;
                ps2.Bus.Write32(alias, EncodeI(9, 0, 8, 73));
                ps2.Ee.Reset(pc);
                ps2.Jit.RunBlock(length);
                AssertEq(ps2.Ee.State.ReadGprU32(8), 73u, $"Changed word {changed} of {length}");
                AssertEq(ps2.Jit.CompiledBlockCount, 0, "Invalidate stale code");
            }
        }
    }

    private static void TestJitConditionalBranches()
    {
        using var ps2 = new Ps2System();
        var cpu = ps2.Ee;
        var reference = new EeInterpreter(ps2.Bus);
        uint pc = 0x80100000;
        void Compare(int budget)
        {
            reference.State = cpu.State;
            for (int i = 0; i < budget; i++) reference.Step();
            AssertEq(ps2.Jit.RunBlock(budget), budget, "Conditional branch budget");
            EeState actual = cpu.State, expected = reference.State;
            Assert(new ReadOnlySpan<byte>(&actual, sizeof(EeState)).SequenceEqual(
                new ReadOnlySpan<byte>(&expected, sizeof(EeState))), $"Branch state at {pc:X8}, budget {budget}");
        }

        void Check(uint branch)
        {
            ps2.Bus.Write32(pc, branch);
            // The link must be visible to the delay instruction, which also
            // changes the register evaluated by the signed branches.
            ps2.Bus.Write32(pc + 4, EncodeI(9, 31, 31, 3));
            ps2.Bus.Write32(pc + 8, EncodeI(9, 10, 10, 7));
            long before = ps2.Jit.CompiledInstructions;
            ulong[] values = [0, 1, 0xFFFFFFFF, 1ul << 32, 1ul << 63, ulong.MaxValue];
            for (int i = 0; i < 48; i++)
            {
                cpu.Reset(pc);
                cpu.State.WriteGprU64(31, values[i % values.Length]);
                cpu.State.SetFpuCondition((i & 1) != 0);
                cpu.State.Cop0[Cop0Reg.Count] = uint.MaxValue;
                Compare(2);
            }
            Assert(ps2.Jit.CompiledInstructions > before, $"Compiled branch {branch:X8}");
            pc += 64;
        }

        foreach (uint op in new uint[] { 6, 7, 0x14, 0x15, 0x16, 0x17 })
            Check(EncodeI(op, 31, 0, 5));
        foreach (int rt in new[] { 0, 1, 2, 3, 16, 17, 18, 19 })
            Check(EncodeI(1, 31, rt, -4));
        for (int rt = 0; rt < 4; rt++)
            Check(EncodeI(0x11, 8, rt, 5));

        // BGTZL tests the decremented value. On exit its delay increment
        // must be annulled and the next instruction must still run.
        ps2.Bus.Write32(pc, EncodeI(9, 8, 8, -1));
        ps2.Bus.Write32(pc + 4, EncodeI(0x17, 8, 0, -2));
        ps2.Bus.Write32(pc + 8, EncodeI(9, 9, 9, 1));
        ps2.Bus.Write32(pc + 12, EncodeI(9, 10, 10, 1));
        for (int i = 0; i < 36; i++)
        {
            cpu.Reset(pc);
            cpu.State.WriteGprU64(8, 5);
            Compare(15);
        }
        AssertEq(cpu.State.ReadGprU32(9), 4u, "Final delay instruction annulled");
        AssertEq(cpu.State.ReadGprU32(10), 1u, "Remaining budget reaches fallthrough");
        for (int budget = 1; budget <= 15; budget++)
        {
            cpu.Reset(pc);
            cpu.State.WriteGprU64(8, 5);
            Compare(budget);
            Compare(16 - budget);
        }
    }

    private static void TestJitTransfers()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x80010000;
        var cpu = ps2.Ee;
        var reference = new EeInterpreter(ps2.Bus);
        foreach (var (transfer, delay) in new (uint, uint)[]
        {
            (0x08004010, EncodeI(9, 8, 8, 1)), // J
            (0x0C004010, EncodeI(9, 31, 8, 1)), // JAL exposes signed link
            ((8u << 21) | 8, EncodeI(9, 8, 8, 4)), // JR captures old value
            ((8u << 21) | (8u << 11) | 9, EncodeI(9, 8, 9, 1)), // JALR rd == rs
            (EncodeI(4, 8, 9, 5), EncodeI(9, 8, 9, 0)),
            (EncodeI(5, 8, 9, -4), EncodeI(9, 9, 8, 0)),
        })
        {
            ps2.Reset();
            ps2.Bus.Write32(entry, transfer);
            ps2.Bus.Write32(entry + 4, delay);
            for (int i = 0; i < 36; i++)
            {
                cpu.Reset(entry);
                cpu.State.WriteGprU64(8, entry + 64);
                cpu.State.WriteGprU64(9, entry + 64 + ((ulong)(i & 1) << 32));
                reference.State = cpu.State;
                reference.Step();
                reference.Step();
                AssertEq(ps2.Jit.RunBlock(2), 2, "Transfer budget");
                EeState actual = cpu.State, expected = reference.State;
                Assert(new ReadOnlySpan<byte>(&actual, sizeof(EeState)).SequenceEqual(
                    new ReadOnlySpan<byte>(&expected, sizeof(EeState))), $"Transfer {transfer:X8} iteration {i}");
            }
            Assert(ps2.Jit.CompiledInstructions > 0, "Transfer ran compiled");
        }

        // A store in the delay slot can replace the branch itself.
        ps2.Reset();
        cpu.Reset(entry);
        ps2.Bus.Write32(entry, EncodeI(4, 0, 0, -1));
        ps2.Bus.Write32(entry + 4, EncodeI(0x2B, 8, 9, 0));
        cpu.State.WriteGprU64(8, 0x200000);
        cpu.State.WriteGprU64(9, EncodeI(9, 0, 10, 7));
        for (int i = 0; i < 32; i++) ps2.Jit.RunBlock(2);
        AssertEq(ps2.Jit.CompiledInstructions, 2L, "Compiled delay-slot store");
        cpu.State.WriteGprU64(8, entry & 0x1FFFFFFF);
        ps2.Jit.RunBlock(4);
        AssertEq(cpu.State.ReadGprS32(10), 7, "Re-fetch after aliased delay-slot store");
    }

    private static void TestJitReentry()
    {
        using var ps2 = new Ps2System();
        const uint loop = 0x100000, cold = loop + 0x400;
        var cpu = ps2.Ee;
        var reference = new EeInterpreter(ps2.Bus);
        ps2.Bus.Write32(loop, EncodeI(9, 8, 8, 1));
        ps2.Bus.Write32(loop + 4, EncodeI(4, 0, 0, -2));
        ps2.Bus.Write32(loop + 8, EncodeI(9, 9, 9, -1));
        ps2.Bus.Write32(cold, 0x08000000 | (loop >> 2));
        ps2.Bus.Write32(cold + 4, EncodeI(9, 8, 8, 7));

        void Compare(int budget)
        {
            reference.State = cpu.State;
            for (int i = 0; i < budget; i++) reference.Step();
            AssertEq(ps2.Jit.RunBlock(budget), budget, "Re-entry budget");
            EeState actual = cpu.State, expected = reference.State;
            Assert(new ReadOnlySpan<byte>(&actual, sizeof(EeState)).SequenceEqual(
                new ReadOnlySpan<byte>(&expected, sizeof(EeState))), $"Re-entry state after {budget} instructions");
        }

        cpu.Reset(loop);
        for (int i = 0; i < 32; i++) Compare(3);
        long compiled = ps2.Jit.CompiledInstructions;
        cpu.Reset(cold);
        Compare(65);
        AssertEq(ps2.Jit.CompiledInstructions - compiled, 63L, "Cold jump and delay stay interpreted");
        cpu.Reset(cold);
        Compare(1);
        Compare(65);
        AssertEq(ps2.Jit.CompiledInstructions - compiled, 126L, "Resume after pending delay slot");

        // A write via another mapping must invalidate the cached destination.
        ps2.Bus.Write32(0x80000000 | loop, EncodeI(9, 8, 8, 5));
        cpu.Reset(cold);
        Compare(65);
        AssertEq(ps2.Jit.CompiledBlockCount, 0, "Stale target removed");
        cpu.Reset(loop);
        for (int i = 0; i < 32; i++) Compare(3);
        ps2.Jit.InvalidateAll();
        compiled = ps2.Jit.CompiledInstructions;
        cpu.Reset(cold);
        Compare(65);
        AssertEq(ps2.Jit.CompiledInstructions, compiled, "Invalidated target stays cold");

        // Two different loops that map to the same direct slot must still
        // select the correct code and reuse their backing cache entries.
        const uint other = 0x140004;
        ps2.Bus.Write32(other, EncodeI(9, 8, 8, 13));
        ps2.Bus.Write32(other + 4, EncodeI(4, 0, 0, -2));
        ps2.Bus.Write32(other + 8, EncodeI(9, 9, 9, 3));
        ps2.Jit.InvalidateAll();
        int generated = ps2.Jit.BlocksGenerated;
        foreach (uint entry in new[] { loop, other, loop })
        {
            cpu.Reset(entry);
            for (int i = 0; i < 32; i++) Compare(3);
        }
        AssertEq(ps2.Jit.BlocksGenerated - generated, 2, "Reuse displaced block");
        AssertEq(ps2.Jit.CompiledInstructions - compiled, 9L, "All three runs reached compiled code");
    }

    private static void TestJitSlices()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x100000;
        var cpu = ps2.Ee;
        var reference = new EeInterpreter(ps2.Bus);
        ps2.Bus.Write32(entry, EncodeI(9, 8, 8, 1));
        ps2.Bus.Write32(entry + 4, EncodeI(5, 8, 9, -2));
        ps2.Bus.Write32(entry + 8, EncodeI(9, 10, 10, -5));
        cpu.Reset(entry);
        cpu.State.WriteGprS32(9, 1000000);
        cpu.State.Cop0[Cop0Reg.Count] = 0xFFFFFF80;
        void Compare(int count)
        {
            reference.State = cpu.State;
            for (int i = 0; i < count; i++) reference.Step();
            AssertEq(ps2.Jit.RunBlock(count), count, "Exact JIT budget");
            EeState actual = cpu.State, expected = reference.State;
            Assert(new ReadOnlySpan<byte>(&actual, sizeof(EeState)).SequenceEqual(
                new ReadOnlySpan<byte>(&expected, sizeof(EeState))), $"JIT state for {count} instructions");
        }

        for (int i = 0; i < 31; i++) Compare(9);
        AssertEq(ps2.Jit.CompiledBlockCount, 0, "Cold loop");
        Compare(9);
        AssertEq(ps2.Jit.CompiledBlockCount, 1, "Hot loop");
        for (int i = 1; i <= 257; i++) Compare(i);
        Assert(ps2.Jit.CompiledInstructions > 30000, "Compiled iterations after partial slices");
        int traced = 0;
        cpu.TraceHook = (_, _) => traced++;
        Compare(9);
        cpu.TraceHook = null;
        AssertEq(traced, 9, "Hot code remains traceable");
        while (cpu.State.Pc != entry) Compare(1);
        ps2.Bus.Write32(entry + 8, EncodeI(9, 10, 10, 7));
        Compare(30);
        AssertEq(ps2.Jit.CompiledBlockCount, 0, "Modified delay slot invalidates loop");
        cpu.State.WriteGprS32(9, cpu.State.ReadGprS32(8) + 99);
        for (int i = 0; i < 33; i++) Compare(9);
        AssertEq(cpu.State.Pc, entry + 12, "Loop exit");
        ps2.Reset();
        AssertEq(ps2.Jit.CompiledInstructions, 0L, "Reset JIT statistics");
    }

    private static void TestJitStoreLoop()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x100000;
        ps2.Bus.Write32(entry, EncodeI(0x2B, 10, 11, 0)); // SW
        ps2.Bus.Write32(entry + 4, EncodeI(9, 8, 8, 1));
        ps2.Bus.Write32(entry + 8, EncodeI(5, 8, 9, -3));
        ps2.Bus.Write32(entry + 12, 0);
        ps2.Ee.Reset(entry);
        ref var state = ref ps2.Ee.State;
        state.WriteGprU64(9, 100000);
        state.WriteGprU64(10, 0x200000);
        state.WriteGprU64(11, EncodeI(9, 8, 8, 7));
        for (int i = 0; i < 32; i++) ps2.Jit.RunBlock(8);
        AssertEq(ps2.Jit.CompiledInstructions, 8L, "Compiled loop with independent stores");
        AssertEq(ps2.Bus.Read32(0x200000), state.ReadGprU32(11), "Compiled store data");
        AssertEq(state.ReadGprS32(8), 64, "Loop iterations");

        // Write the next instruction through a KSEG0 alias of the code page.
        state.WriteGprU64(10, 0x80100004);
        AssertEq(ps2.Jit.RunBlock(8), 8, "Store exit and interpreter tail");
        AssertEq(ps2.Jit.CompiledInstructions, 9L, "Exit immediately after aliased store");
        AssertEq(state.ReadGprS32(8), 78, "Both iterations see the modified ADDIU");
        AssertEq(state.Pc, entry, "Branch after changed code");
        AssertEq(state.InstructionsExecuted, 264ul, "No double counting on store exit");
    }

    private static void TestJitCop1()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x100000, data = 0x200000;
        static uint Cop(int fmt, int ft, int fs, int fd, int fn) =>
            0x44000000u | (uint)(fmt << 21 | ft << 16 | fs << 11 | fd << 6 | fn);
        int[] functions = [0, 1, 2, 3, 4, 5, 6, 7, 0x16, 0x18, 0x19, 0x1A, 0x1C,
            0x1D, 0x1E, 0x1F, 0x24, 0x28, 0x29, 0x30, 0x32, 0x34, 0x36];
        foreach (int fn in functions)
        {
            uint pc = entry + (uint)fn * 64;
            uint[] code =
            [
                EncodeI(0x31, 8, 0, -4), // LWC1 f0 is writable
                Cop(4, 9, 1, 0, 0),     // MTC1
                Cop(16, 1, 0, 2, fn),
                Cop(0, 10, 0, 0, 0),    // MFC1
                Cop(20, 0, 1, 3, 32),   // CVT.S.W
                EncodeI(0x39, 8, 2, 0),
                EncodeI(4, 0, 0, -7),
                EncodeI(0x39, 8, 0, 4)  // SWC1 in delay slot
            ];
            for (int i = 0; i < code.Length; i++) ps2.Bus.Write32(pc + (uint)i * 4, code[i]);
            ps2.Ee.Reset(pc);
            ref var state = ref ps2.Ee.State;
            state.WriteGprU64(8, data + 4);
            state.WriteGprU64(9, BitConverter.SingleToUInt32Bits(2.25f));
            state.WriteGpr128(10, Vector128.Create(0x12345678u));
            state.FpuAcc = 3.5f;
            ps2.Bus.Write32(data, BitConverter.SingleToUInt32Bits(-1.5f));
            for (int i = 0; i < 32; i++) ps2.Jit.RunBlock(code.Length);
            foreach (uint bits in new uint[] { 0x80000000, 0xC0500000, 0x3FC00000 })
            {
                var reference = new EeInterpreter(ps2.Bus) { State = state };
                ps2.Bus.Write32(data, bits);
                ps2.Bus.Write32(data + 4, 0xDEADBEEFu);
                ps2.Bus.Write32(data + 8, 0xDEADBEEFu);
                long before = ps2.Jit.CompiledInstructions;
                ps2.Jit.RunBlock(code.Length);
                AssertEq(ps2.Jit.CompiledInstructions - before, (long)code.Length, $"Compiled COP1 {fn:X}");
                uint result = ps2.Bus.Read32(data + 4);
                AssertEq(ps2.Bus.Read32(data + 8), bits, "SWC1 f0 raw bits");
                AssertEq(state.ReadGprU64(10), unchecked((ulong)(int)bits), "MFC1 sign extension");
                for (int i = 0; i < code.Length; i++) reference.Step();
                AssertEq(result, ps2.Bus.Read32(data + 4), "COP1 result");
                EeState actual = state, expected = reference.State;
                Assert(new ReadOnlySpan<byte>(&actual, sizeof(EeState)).SequenceEqual(
                    new ReadOnlySpan<byte>(&expected, sizeof(EeState))), $"COP1 state {fn:X}");
            }
        }

        // Replacing a later instruction through a virtual alias must end
        // the compiled block even when the value comes from an FPR.
        const uint patch = 0x110000;
        ps2.Bus.Write32(patch, EncodeI(0x31, 8, 0, 0));
        ps2.Bus.Write32(patch + 4, EncodeI(0x39, 9, 0, 0));
        ps2.Bus.Write32(patch + 8, EncodeI(9, 0, 12, 1));
        ps2.Bus.Write32(patch + 12, 0);
        ps2.Bus.Write32(patch + 16, 0xC);
        ps2.Bus.Write32(data, EncodeI(9, 0, 12, 73));
        void Run(uint source, uint destination)
        {
            ps2.Ee.Reset(patch);
            ps2.Ee.State.WriteGprU64(8, source);
            ps2.Ee.State.WriteGprU64(9, destination);
            AssertEq(ps2.Jit.RunBlock(4), 4, "COP1 store budget");
        }
        for (int i = 0; i < 32; i++) Run(data, data + 4);
        int accesses = 0;
        ps2.Bus.LogMmio = _ => accesses++;
        long compiled = ps2.Jit.CompiledInstructions;
        Run(0x1000E900, 0x1000E800);
        AssertEq(accesses, 2, "LWC1 and SWC1 on MMIO");
        Run(data, patch + 0x80000008);
        AssertEq(ps2.Jit.CompiledInstructions - compiled, 4L, "Exit after MMIO and aliased SWC1");
        AssertEq(ps2.Ee.State.ReadGprS32(12), 73, "Re-fetch after SWC1");
    }

    private static void TestTimerClocks()
    {
        var intc = new Core.Hardware.EeIntc();
        var ee = new Core.Hardware.EeTimers(intc);
        int[] dividers = [2, 32, 512, 18752];
        for (int i = 0; i < dividers.Length; i++)
        {
            uint addr = (uint)i << 11;
            ee.Write32(addr + 32, 3);
            ee.Write32(addr + 16, 0x1C0u | (uint)i);
            ee.Step(3 * dividers[i] - 1);
            AssertEq(ee.Read32(addr), 2u, "EE partial tick");
            AssertEq(intc.Stat, 0u, "No early EE interrupt");
            ee.Step(1);
            AssertEq(ee.Read32(addr), 0u, "EE return on compare");
            AssertEq(intc.Stat, 1u << (9 + i), "EE timer interrupt");
            ee.Reset();
            intc.Reset();
        }
        ee.Write32(16, 0x82);
        ee.Step(511);
        ee.Write32(16, 0x80);
        ee.Step(1);
        AssertEq(ee.Read32(0), 256u, "EE keeps remainder on clock change");

        int irq = -1;
        var iop = new Core.Iop.IopTimers(bit => irq = bit);
        foreach (var (addr, mode, divider, bit) in new (uint, uint, int, int)[]
        {
            (0x1F801100, 256, 2350, 4), (0x1F801120, 512, 8, 6),
            (0x1F801490, 8192, 8, 15), (0x1F801490, 16384, 16, 15),
            (0x1F8014A0, 24576, 256, 16), (0x1F8014A0, 0, 1, 16)
        })
        {
            iop.Reset();
            irq = -1;
            iop.Write32(addr + 4, mode | 0x18);
            iop.Write32(addr + 8, 3);
            iop.Step(3 * divider - 1);
            AssertEq(iop.Read32(addr), 2u, "IOP partial tick");
            AssertEq(irq, -1, "No early IOP interrupt");
            iop.Step(1);
            AssertEq(irq, bit, "IOP timer interrupt");
            AssertEq(iop.Read32(addr), 0u, "IOP return on target");
        }
        iop.Reset();
        iop.Step(1);
        AssertEq(iop.Read32(0x1F801100), 1u, "IOP default clock after reset");
    }

    private static void TestJitQuadwordLoop()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x100000, source = 0x200000, dest = 0x210000;
        ps2.Bus.Write32(entry, EncodeI(0x1F, 9, 10, 0)); // SQ
        ps2.Bus.Write32(entry + 4, EncodeI(9, 8, 8, 16));
        ps2.Bus.Write32(entry + 8, EncodeI(9, 9, 9, 16));
        ps2.Bus.Write32(entry + 12, EncodeI(5, 8, 11, -4));
        ps2.Bus.Write32(entry + 16, EncodeI(0x1E, 8, 10, 0)); // LQ even on loop exit
        const int count = 512;
        for (uint i = 0; i <= count; i++)
            ps2.Bus.Write128(source + i * 16, Vector128.Create(i, ~i, i * 7, 0xD0000000u | i));

        var cpu = ps2.Ee;
        cpu.Reset(entry);
        cpu.State.WriteGprU64(8, source);
        cpu.State.WriteGprU64(9, dest);
        cpu.State.WriteGpr128(10, ps2.Bus.Read128(source));
        cpu.State.WriteGprU64(11, source + count * 16);
        var reference = new EeInterpreter(ps2.Bus) { State = cpu.State };
        // Preserve the actual destination so the reference cannot conceal a missed store.
        reference.State.WriteGprU64(9, dest + 0x10000);
        for (int i = 0; i < count * 5; i++) reference.Step();
        for (int i = 0; i < 32; i++) ps2.Jit.RunBlock(5);
        for (int left = (count - 32) * 5; left > 0; left -= 127)
            ps2.Jit.RunBlock(Math.Min(left, 127));

        Assert(ps2.Jit.CompiledInstructions > 2000, "Compiled loop across split budgets");
        for (uint i = 0; i < count; i++)
            Assert(ps2.Bus.Read128(dest + i * 16) == ps2.Bus.Read128(dest + 0x10000 + i * 16), $"SQ {i}");
        reference.State.WriteGprU64(9, reference.State.ReadGprU64(9) - 0x10000);
        EeState actual = cpu.State, expected = reference.State;
        Assert(new ReadOnlySpan<byte>(&actual, sizeof(EeState)).SequenceEqual(
            new ReadOnlySpan<byte>(&expected, sizeof(EeState))), "Complete EE state after LQ delay slot");
    }

    private static void TestJitQuadwords()
    {
        using var ps2 = new Ps2System();
        const uint entry = 0x100000, source = 0x200FF0, dest = 0x210000;
        var data = Vector128.Create(EncodeI(9, 0, 12, 73), 0xDEADBEEFu, 0x80000000u, 0x12345678u);
        ps2.Bus.Write128(source, data);
        ps2.Bus.Write32(entry, EncodeI(0x1E, 8, 8, -1)); // LQ, base aliases destination
        ps2.Bus.Write32(entry + 4, EncodeI(0x1E, 10, 0, 0));
        ps2.Bus.Write32(entry + 8, EncodeI(0x1F, 11, 0, 16));
        ps2.Bus.Write32(entry + 12, EncodeI(0x1F, 9, 8, 7));
        ps2.Bus.Write32(entry + 16, EncodeI(9, 0, 12, 1));
        ps2.Bus.Write32(entry + 20, 0xC); // end of straight-line block

        void Run(uint target, uint discard)
        {
            ps2.Ee.Reset(entry);
            ref var state = ref ps2.Ee.State;
            state.WriteGprU64(8, source + 16);
            state.WriteGprU64(9, target);
            state.WriteGprU64(10, discard);
            state.WriteGprU64(11, dest);
            ps2.Bus.Write128(dest + 16, data);
            AssertEq(ps2.Jit.RunBlock(5), 5, "Quadword budget");
            Assert(state.ReadGpr128(8) == data, "LQ at end of page");
            Assert(state.ReadGpr128(0) == Vector128<uint>.Zero, "LQ preserves zero");
            Assert(ps2.Bus.Read128(dest + 16) == Vector128<uint>.Zero, "SQ from zero");
            AssertEq(state.InstructionsExecuted, 5ul, "Quadword counters");
        }

        for (int i = 0; i < 31; i++) Run(dest, source);
        ps2.Bus.Write128(dest, Vector128<uint>.Zero);
        Run(dest, source);
        AssertEq(ps2.Jit.CompiledInstructions, 5L, "Compile through both stores");
        Assert(ps2.Bus.Read128(dest) == data, "Unaligned SQ writes all lanes");

        int accesses = 0;
        ps2.Bus.LogMmio = _ => accesses++;
        Run(0x1000E800, 0x1000E900);
        AssertEq(accesses, 8, "Discarded LQ and SQ each transfer four MMIO words");
        AssertEq(ps2.Jit.CompiledInstructions, 9L, "Exit after MMIO");
        Run(0x80100010, source);
        AssertEq(ps2.Jit.CompiledInstructions, 13L, "Exit after aliased SQ");
        AssertEq(ps2.Ee.State.ReadGprS32(12), 73, "Re-fetch overwritten instruction");
    }

    private static void TestJitStoreBoundary()
    {
        using var ps2 = new Ps2System();
        const uint pc = 0x100FF0;
        for (uint offset = 0; offset < 12; offset += 4)
            ps2.Bus.Write32(pc + offset, EncodeI(9, 8, 8, 1));
        ps2.Bus.Write32(pc + 12, EncodeI(0x2B, 10, 11, 0));
        for (int n = 0; n < 36; n++)
        {
            ps2.Ee.Reset(pc);
            ps2.Ee.State.WriteGprU64(10, pc + 16);
            ps2.Ee.State.WriteGprU64(11, EncodeI(9, 0, 12, (short)n));
            AssertEq(ps2.Jit.RunBlock(5), 5, "Store followed by new code");
            AssertEq(ps2.Ee.State.ReadGprS32(12), n, "Fetch changed instruction on next page");
        }
        Assert(ps2.Jit.CompiledInstructions > 0, "Executed compiled store");
        ps2.Ee.Reset(pc);
        AssertEq(ps2.Jit.RunBlock(1), 1, "Short straight-line budget");
        AssertEq(ps2.Ee.State.ReadGprS32(8), 1, "No extra instructions");
    }

    private static void TestEeJitEquivalence()
    {
        uint RunLoop(bool useJit, out uint sum, out ulong instrs)
        {
            using var ps2 = new Ps2System();
            ps2.UseJit = useJit;
            const uint entry = 0x0010_0000u;
            ps2.Bus.Write32(entry + 0, EncodeI(0x09, 8, 8, 1));        // addiu $t0, $t0, 1
            ps2.Bus.Write32(entry + 4, EncodeI(0x05, 8, 9, -2));       // bne $t0, $t1, entry
            ps2.Bus.Write32(entry + 8, EncodeR(0x00, 10, 8, 10, 0, 0x21)); // addu $t2, $t2, $t0 (delay slot)
            ps2.Bus.Write32(entry + 12, 0x0000_000Cu);                 // syscall (halt)

            ps2.Ee.Reset(entry);
            ps2.Ee.State.WriteGprS32(9, 10000);
            ps2.Ee.HleSyscallHandler = _ => { ps2.Ee.State.Halted = 1; return true; };

            ps2.RunInstructions(100_000);
            sum = ps2.Ee.State.ReadGprU32(10);
            instrs = ps2.Ee.State.InstructionsExecuted;
            return ps2.Ee.State.ReadGprU32(8);
        }

        uint interpCount = RunLoop(false, out uint interpSum, out ulong interpInstrs);
        uint jitCount = RunLoop(true, out uint jitSum, out ulong jitInstrs);

        AssertEq(jitCount, interpCount, "JIT loop counter");
        AssertEq(jitSum, interpSum, "JIT loop sum");
        AssertEq(jitInstrs, interpInstrs, "JIT instructions executed");
    }

    private static void TestEeJitFastmemAndOps()
    {
        (long lb, ulong lbu, long lh, ulong lhu, ulong ld, uint movRes) RunMem(bool useJit)
        {
            using var ps2 = new Ps2System();
            ps2.UseJit = useJit;
            const uint entry = 0x0010_0000u;
            const uint data = 0x0020_0000u;

            ps2.Bus.Write64(data, 0x11223344_8090A0F0ul);

            ps2.Bus.Write32(entry + 0, EncodeI(0x0F, 0, 16, 0x0020));      // lui $s0, 0x0020
            ps2.Bus.Write32(entry + 4, EncodeI(0x20, 16, 8, 0));           // lb  $t0, 0($s0)  -> -16
            ps2.Bus.Write32(entry + 8, EncodeI(0x24, 16, 9, 0));           // lbu $t1, 0($s0)  -> 0xF0
            ps2.Bus.Write32(entry + 12, EncodeI(0x21, 16, 10, 0));         // lh  $t2, 0($s0)  -> (short)0xA0F0
            ps2.Bus.Write32(entry + 16, EncodeI(0x25, 16, 11, 0));         // lhu $t3, 0($s0)  -> 0xA0F0
            ps2.Bus.Write32(entry + 20, EncodeI(0x37, 16, 12, 0));         // ld  $t4, 0($s0)
            ps2.Bus.Write32(entry + 24, EncodeI(0x3F, 16, 12, 16));        // sd  $t4, 16($s0)
            ps2.Bus.Write32(entry + 28, EncodeR(0x00, 9, 0, 13, 0, 0x0A)); // movz $t5, $t1, $zero -> $t5 = 0xF0
            ps2.Bus.Write32(entry + 32, 0x0000_000Cu);                     // syscall (halt)

            ps2.Ee.Reset(entry);
            ps2.Ee.HleSyscallHandler = _ => { ps2.Ee.State.Halted = 1; return true; };
            for (int i = 0; i < (useJit ? 32 : 1); i++)
            {
                ps2.Ee.Reset(entry);
                ps2.RunInstructions(64);
            }
            if (useJit) Assert(ps2.Jit.CompiledInstructions >= 7, "Fastmem ran compiled");

            AssertEq(ps2.Bus.Read64(data + 16), 0x11223344_8090A0F0ul, $"SD roundtrip (jit={useJit})");
            return (
                ps2.Ee.State.ReadGprS64(8),
                ps2.Ee.State.ReadGprU64(9),
                ps2.Ee.State.ReadGprS64(10),
                ps2.Ee.State.ReadGprU64(11),
                ps2.Ee.State.ReadGprU64(12),
                ps2.Ee.State.ReadGprU32(13));
        }

        var iRes = RunMem(false);
        var jRes = RunMem(true);
        AssertEq(jRes.lb, iRes.lb, "JIT LB");
        AssertEq(jRes.lbu, iRes.lbu, "JIT LBU");
        AssertEq(jRes.lh, iRes.lh, "JIT LH");
        AssertEq(jRes.lhu, iRes.lhu, "JIT LHU");
        AssertEq(jRes.ld, iRes.ld, "JIT LD");
        AssertEq(jRes.movRes, iRes.movRes, "JIT MOVZ");
    }

    private static void TestElfEndToEnd()
    {
        // Build a valid 32-bit little-endian MIPS ELF in memory:
        // Sums 1..10 in $s0 (= 55), prints "EutherEmotion OK!" via syscall 0x7F, exits via syscall 0x04.
        const uint loadAddr = 0x0010_0000u;
        const uint strAddr = loadAddr + 0x40u;

        uint[] code =
        [
            EncodeI(0x09, 0, 16, 0),       // 00: addiu $s0, $zero, 0 (sum)
            EncodeI(0x09, 0, 8, 1),        // 04: addiu $t0, $zero, 1 (i)
            EncodeI(0x09, 0, 9, 11),       // 08: addiu $t1, $zero, 11 (limit)
            // loop (0x0C):
            EncodeR(0x00, 16, 8, 16, 0, 0x21), // 0C: addu $s0, $s0, $t0
            EncodeI(0x09, 8, 8, 1),        // 10: addiu $t0, $t0, 1
            EncodeI(0x05, 8, 9, -3),       // 14: bne $t0, $t1, loop
            0u,                            // 18: nop (delay slot)
            // print string at strAddr:
            EncodeI(0x0F, 0, 4, (short)(strAddr >> 16)),       // 1C: lui $a0, 0x0010
            EncodeI(0x0D, 4, 4, (short)(strAddr & 0xFFFF)),    // 20: ori $a0, $a0, 0x0040
            EncodeI(0x09, 0, 3, 0x7F),     // 24: addiu $v1, $zero, 0x7F
            0x0000_000Cu,                  // 28: syscall (debug print)
            EncodeI(0x09, 0, 3, 0x04),     // 2C: addiu $v1, $zero, 0x04
            0x0000_000Cu,                  // 30: syscall (Exit)
        ];

        byte[] payload = new byte[0x80];
        for (int i = 0; i < code.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(i * 4, 4), code[i]);
        Encoding.ASCII.GetBytes("EutherEmotion OK!\0").CopyTo(payload, 0x40);

        byte[] elf = BuildMinimalMipsElf(loadAddr, payload);

        using var ps2 = new Ps2System();
        string output = string.Empty;
        ps2.OnConsoleOutput = s => output += s;

        var info = ps2.LoadElf(elf);
        AssertEq(info.EntryPoint, loadAddr, "ELF entry point");
        AssertEq(info.SegmentsLoaded, 1, "ELF segments loaded");

        ps2.RunInstructions(1000);

        AssertEq(ps2.Ee.State.Halted, (byte)1, "ELF halted cleanly");
        AssertEq(ps2.Ee.State.ReadGprS32(16), 55, "ELF sum 1..10");
        AssertEq(output, "EutherEmotion OK!", "ELF HLE console output");
    }

    private static void TestGsClutAndDepthAlpha()
    {
        var gs = new EutherEmotion.Core.Video.SoftwareGsRenderer();
        gs.Reset();
        gs.WritePrivilegedRegister(0x1200_0000, 0x01); // PMODE EN1=1
        gs.WritePrivilegedRegister(0x1200_0070, 10ul << 9); // DISPFB1 base=0, fbw=640
        gs.WriteInternalRegister(0x4C, 10ul << 16); // FRAME_1 base=0, fbw=640, PSMCT32
        gs.WriteInternalRegister(0x4E, 0x100ul);    // ZBUF_1 base=0x200000, ZMSK=0

        // Upload 2-entry PSMCT32 CLUT at block 0x2000 (byte 0x200000 + ... -> use block 0x1000 = byte 0x100000)
        // Entry 0 = transparent black, Entry 1 = bright magenta (R=0xF0, G=0x20, B=0xD0, A=0x80)
        gs.WriteInternalRegister(0x50, (0x1000ul << 32) | (1ul << 48) | (0x00ul << 56)); // BITBLTBUF DBP=0x1000, DBW=64, PSMCT32
        gs.WriteInternalRegister(0x51, 0); // TRXPOS (0,0)
        gs.WriteInternalRegister(0x52, 2ul | (1ul << 32)); // TRXREG 2x1
        gs.WriteInternalRegister(0x53, 0); // TRXDIR Host->Local
        ulong clut01 = 0x0000_0000ul | (0x80D0_20F0ul << 32);
        gs.WriteInternalRegister(0x54, clut01);

        // Upload 8x1 PSMT8 texture at block 0x1200 (byte 0x120000): pixel 0 = idx 0, pixel 1..7 = idx 1
        gs.WriteInternalRegister(0x50, (0x1200ul << 32) | (1ul << 48) | (0x13ul << 56)); // PSMT8
        gs.WriteInternalRegister(0x51, 0);
        gs.WriteInternalRegister(0x52, 8ul | (1ul << 32));
        gs.WriteInternalRegister(0x53, 0);
        gs.WriteInternalRegister(0x54, 0x0101_0101_0101_0100ul);

        // Bind TEX0_1: TBP0=0x1200, TBW=1(64), PSM=0x13(PSMT8), TW=3(8), TH=0(1), TCC=1, TFX=1(DECAL), CBP=0x1000, CPSM=0, CSM=0, CSA=0, CLD=1
        ulong tex0 = 0x1200ul
            | (1ul << 14)
            | (0x13ul << 20)
            | (3ul << 26)
            | (0ul << 30)
            | (1ul << 34)
            | (1ul << 35)
            | (0x1000ul << 37)
            | (0ul << 51)
            | (1ul << 61);
        gs.WriteInternalRegister(0x06, tex0);

        // Enable Alpha Test (ATE=1, ATST=6 GREATER, AREF=0x10, AFAIL=0 KEEP) + Depth Test (ZTE=1, ZTST=2 GEQUAL)
        gs.WriteInternalRegister(0x47, 1ul | (6ul << 1) | (0x10ul << 4) | (1ul << 16) | (2ul << 17));

        // Draw textured sprite (0,0)-(8,2) at Z=100
        gs.WriteInternalRegister(0x00, 6u | (1u << 4) | (1u << 8)); // PRIM=Sprite, TME=1, FST=1(UV)
        gs.WriteInternalRegister(0x01, 0x8080_8080ul);
        gs.WriteInternalRegister(0x03, 0); // UV (0,0)
        gs.WriteInternalRegister(0x05, (100ul << 32) | 0ul);
        gs.WriteInternalRegister(0x03, (8ul << 4) | ((1ul << 4) << 16)); // UV (8,1)
        gs.WriteInternalRegister(0x05, (100ul << 32) | ((2ul << 4) << 16) | (8ul << 4));

        // Try to overwrite with a green sprite at LOWER Z=50 (must be rejected by Z-buffer!)
        gs.WriteInternalRegister(0x00, 6u); // untextured Sprite
        gs.WriteInternalRegister(0x01, 0x8000_FF00ul); // Green, A=0x80
        gs.WriteInternalRegister(0x05, (50ul << 32) | 0ul);
        gs.WriteInternalRegister(0x05, (50ul << 32) | ((2ul << 4) << 16) | (8ul << 4));

        var fb = gs.GetFrameBufferBgra32(out _, out _, out int stride);
        // Pixel (0,0) had CLUT idx 0 (alpha=0) -> rejected by alpha test, then written by Z=50 green!
        AssertEq(fb[1], (byte)0xFF, "Alpha-rejected pixel overwritten by Z=50 green G");
        // Pixel (2,0) had CLUT idx 1 (magenta) at Z=100 -> preserved over Z=50 green!
        int off = 2 * 4;
        AssertEq(fb[off + 2], (byte)0xF0, "CLUT PSMT8 magenta R preserved by Z-buffer");
        AssertEq(fb[off + 1], (byte)0x20, "CLUT PSMT8 magenta G preserved by Z-buffer");
        AssertEq(fb[off + 0], (byte)0xD0, "CLUT PSMT8 magenta B preserved by Z-buffer");
    }

    private static byte[] BuildMinimalMipsElf(uint loadAddr, byte[] payload)
    {
        const int ehdrSize = 52;
        const int phdrSize = 32;
        const int dataOff = ehdrSize + phdrSize;
        byte[] elf = new byte[dataOff + payload.Length];

        // ELF header
        elf[0] = 0x7F; elf[1] = (byte)'E'; elf[2] = (byte)'L'; elf[3] = (byte)'F';
        elf[4] = 1; // ELFCLASS32
        elf[5] = 1; // ELFDATA2LSB
        elf[6] = 1; // EV_CURRENT
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16, 2), 2);         // ET_EXEC
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(18, 2), 8);         // EM_MIPS
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(20, 4), 1);         // EV_CURRENT
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(24, 4), loadAddr);  // e_entry
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(28, 4), ehdrSize);  // e_phoff
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(40, 2), ehdrSize);  // e_ehsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(42, 2), phdrSize);  // e_phentsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(44, 2), 1);         // e_phnum

        // Program header (PT_LOAD)
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ehdrSize + 0, 4), 1);                     // PT_LOAD
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ehdrSize + 4, 4), (uint)dataOff);         // p_offset
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ehdrSize + 8, 4), loadAddr);              // p_vaddr
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ehdrSize + 12, 4), loadAddr);             // p_paddr
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ehdrSize + 16, 4), (uint)payload.Length); // p_filesz
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ehdrSize + 20, 4), (uint)payload.Length); // p_memsz

        payload.CopyTo(elf, dataOff);
        return elf;
    }

    private static uint EncodeR(uint op, int rs, int rt, int rd, int sa, uint funct) =>
        (op << 26) | ((uint)(rs & 31) << 21) | ((uint)(rt & 31) << 16) |
        ((uint)(rd & 31) << 11) | ((uint)(sa & 31) << 6) | (funct & 0x3Fu);

    private static uint EncodeI(uint op, int rs, int rt, short imm) =>
        (op << 26) | ((uint)(rs & 31) << 21) | ((uint)(rt & 31) << 16) | (ushort)imm;
}
