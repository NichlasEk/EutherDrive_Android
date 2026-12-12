using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using EutherEmotion.Core.Memory;

namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Emotion Engine R5900 IL Dynamic Recompiler (Dynarec).
/// Translates hot R5900 basic blocks and inner loops into .NET IL via DynamicMethod,
/// with inlined 4 KB fastmem page-table loads/stores and direct EeState* register access.
/// </summary>
public sealed unsafe class EeJit
{
    private delegate int CompiledBlockDelegate(EeState* state, EeBus bus, int budget, byte* codePage);

    private readonly EeInterpreter _interpreter;
    private readonly EeBus _bus;
    private sealed record Block(uint[] Code, CompiledBlockDelegate Execute);
    private readonly Dictionary<uint, Block> _cache = new();

    // A stable loop can return to the same PC on consecutive slices.
    // Other entries need more visits to amortize DynamicMethod compilation.
    private const int MaxBlocks = 8192;
    private const int LoopWeight = 64;
    private const int Warmup = 32 * LoopWeight;
    private uint _lastEntry;
    private readonly (uint Pc, int Score, Block? Cached)[] _samples = new (uint, int, Block?)[65536];
    public int BlocksGenerated { get; private set; }
    public long CompiledInstructions { get; private set; }

    private static readonly int BranchTargetOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.BranchTarget));

    private static readonly int GprOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Gpr));
    private static readonly int Fcr31Offset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Fcr31));
    private static readonly int FprOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Fpr));
    private static readonly MethodInfo SingleMethod = typeof(EeInterpreter).GetMethod(
        nameof(EeInterpreter.ExecuteSingle), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly int LoOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Lo));
    private static readonly int HiOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Hi));
    private static readonly int PcOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Pc));
    private static readonly int NextPcOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.NextPc));
    private static readonly int CountOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Cop0)) + Cop0Reg.Count * 4;
    private static readonly int InstrExecOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.InstructionsExecuted));

    private static readonly MethodInfo BusRead8Method = typeof(EeBus).GetMethod(nameof(EeBus.Read8))!;
    private static readonly MethodInfo BusRead16Method = typeof(EeBus).GetMethod(nameof(EeBus.Read16))!;
    private static readonly MethodInfo BusRead32Method = typeof(EeBus).GetMethod(nameof(EeBus.Read32))!;
    private static readonly MethodInfo BusRead64Method = typeof(EeBus).GetMethod(nameof(EeBus.Read64))!;
    private static readonly MethodInfo BusRead128Method = typeof(EeBus).GetMethod(nameof(EeBus.Read128))!;
    private static readonly MethodInfo BusWrite8Method = typeof(EeBus).GetMethod(nameof(EeBus.Write8))!;
    private static readonly MethodInfo BusWrite16Method = typeof(EeBus).GetMethod(nameof(EeBus.Write16))!;
    private static readonly MethodInfo BusWrite32Method = typeof(EeBus).GetMethod(nameof(EeBus.Write32))!;
    private static readonly MethodInfo BusWrite64Method = typeof(EeBus).GetMethod(nameof(EeBus.Write64))!;
    private static readonly MethodInfo BusWrite128Method = typeof(EeBus).GetMethod(nameof(EeBus.Write128))!;

    public int CompiledBlockCount => _cache.Count;

    public EeJit(EeInterpreter interpreter)
    {
        _interpreter = interpreter;
        _bus = interpreter.Bus;
    }

    public void InvalidateAll()
    {
        _cache.Clear();
        _lastEntry = 0;
        Array.Clear(_samples);
    }

    internal void Reset()
    {
        InvalidateAll();
        CompiledInstructions = 0;
        BlocksGenerated = 0;
    }

    public int RunBlock(int maxInstructions)
    {
        ref EeState state = ref _interpreter.State;
        if (maxInstructions <= 0 || state.Halted != 0) return 0;
        if (_interpreter.TraceHook != null || !RuntimeFeature.IsDynamicCodeSupported)
            return _interpreter.RunBlock(maxInstructions);

        if (maxInstructions >= 32 && _interpreter.TryRunIdleLoop(maxInstructions))
            return maxInstructions;

        // A slice may start midway through a hot loop, including its delay
        // slot. Finish that iteration normally before entering compiled code.
        int prefix = 0;
        uint target = state.BranchTarget;
        uint distance = state.Pc - target;
        if (distance is > 0 and <= 256 && _cache.TryGetValue(target, out var loop) &&
            distance < loop.Code.Length * 4 && IsBranch(loop.Code[^2]) &&
            (short)loop.Code[^2] == 1 - loop.Code.Length)
        {
            int limit = Math.Min(maxInstructions, loop.Code.Length - (int)(distance >> 2));
            prefix = _interpreter.RunBlock(limit);
        }

        bool repeated = state.Pc == _lastEntry;
        _lastEntry = state.Pc;
        int total = prefix, compiled = 0;
        while (total < maxInstructions && state.Halted == 0 && _interpreter.TraceHook == null)
        {
            uint pc = state.Pc;
            ref var sample = ref _samples[((pc >> 2) ^ (pc >> 18)) & (uint)(_samples.Length - 1)];
            if (sample.Pc != pc) sample = (pc, 0, null);
            var block = sample.Cached;
            if (block == null && state.BranchPending == 0)
                sample.Score += total == 0 && (repeated || sample.Score == 0) ? LoopWeight : 1;
            if (state.BranchPending != 0 || (block == null && sample.Score < Warmup))
            {
                // Very short tails cost more to dispatch than to interpret.
                if (maxInstructions - total < 32) break;
                total += InterpretToTransfer(maxInstructions - total);
                continue;
            }

            // Revalidate the mapped bytes on every entry, including hits
            // in the direct table. DMA and stores can modify code via aliases.
            if ((pc & 3) != 0) break;
            byte* page = _bus.Memory.ReadPages[pc >> EeMemory.PageShift];
            if (page == null) break;
            int offset = (int)pc & EeMemory.PageMask;
            var words = new ReadOnlySpan<uint>(page + offset, (EeMemory.PageSize - offset) / 4);
            if (block == null)
            {
                block = LookupOrCompile(pc, words);
                if (block == null)
                {
                    sample.Score = 0;
                    break;
                }
                sample.Cached = block;
            }
            if (!MatchesCode(words[..block.Code.Length], block.Code))
            {
                _cache.Remove(pc);
                sample = default;
                break;
            }

            int remaining = maxInstructions - total;
            if (remaining < block.Code.Length) break;
            int ran;
            fixed (EeState* ptr = &state)
                ran = block.Execute(ptr, _bus, remaining, page);
            total += ran;
            compiled += ran;
        }
        CompiledInstructions += compiled;
        return total + _interpreter.RunBlock(maxInstructions - total);
    }

    // A block has at least two words. Compare overlapping ends for small
    // blocks so every byte is validated without reading beyond the page.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesCode(ReadOnlySpan<uint> words, ReadOnlySpan<uint> code)
    {
        if (code.Length <= 4)
        {
            var a = MemoryMarshal.AsBytes(words);
            var b = MemoryMarshal.AsBytes(code);
            return (MemoryMarshal.Read<ulong>(a) == MemoryMarshal.Read<ulong>(b)) &
                   (MemoryMarshal.Read<ulong>(a[^8..]) == MemoryMarshal.Read<ulong>(b[^8..]));
        }
        if (Vector128.IsHardwareAccelerated && code.Length <= 8)
        {
            return (Vector128.Create(words) == Vector128.Create(code)) &
                   (Vector128.Create(words[^4..]) == Vector128.Create(code[^4..]));
        }
        return words.SequenceEqual(code);
    }

    private Block? LookupOrCompile(uint pc, ReadOnlySpan<uint> words)
    {
        // The direct slot may have been reused by a different PC.
        if (_cache.TryGetValue(pc, out var block)) return block;
        if (_cache.Count >= MaxBlocks) return null;
        int count = BlockLength(words);
        if (count == 0) return null;

        var code = words[..count].ToArray();
        block = new Block(code, CompileBlock(pc, code));
        _cache.Add(pc, block);
        BlocksGenerated++;
        return block;
    }

    // Stop after a taken branch's delay slot so a cold entry does not
    // force the rest of the slice through the interpreter.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int InterpretToTransfer(int budget)
    {
        ref EeState state = ref _interpreter.State;
        int ran = 0;
        do
        {
            bool delay = state.BranchPending != 0;
            _interpreter.Step();
            ran++;
            if (delay) break;
        } while (ran < budget && state.Halted == 0);
        return ran;
    }

    private static bool IsStore(uint instr) => (instr >> 26) is 0x1F or 0x28 or 0x29 or 0x2B or 0x39 or 0x3F;

    private static bool IsJump(uint instr) =>
        (instr >> 26) is 2 or 3 || (instr & 0xFC00003Fu) is 8 or 9;

    private static bool IsBranch(uint instr) => (instr >> 26) switch
    {
        1 => ((instr >> 16) & 31) is <= 3 or >= 16 and <= 19, // REGIMM branches only
        4 or 5 or 6 or 7 or 0x14 or 0x15 or 0x16 or 0x17 => true,
        0x11 => ((instr >> 16) & 0x3FF) is >= 0x100 and <= 0x103, // BC1
        _ => false
    };

    // Leave the decision on the stack before writing a link or running the
    // delay instruction. Return whether an untaken branch annuls its slot.
    private static bool EmitBranchTest(ILGenerator il, uint instr)
    {
        uint op = instr >> 26;
        int rs = (int)(instr >> 21) & 31, rt = (int)(instr >> 16) & 31;
        bool invert;
        if (op == 0x11) // BC1F / BC1T and likely variants
        {
            EmitFieldAddr(il, Fcr31Offset);
            il.Emit(OpCodes.Ldind_U4);
            il.Emit(OpCodes.Ldc_I4, 1 << 23);
            il.Emit(OpCodes.And);
            invert = (rt & 1) == 0;
        }
        else
        {
            EmitLoadGprU64(il, rs);
            if (op == 1) // BLTZ / BGEZ, including link and likely variants
            {
                il.Emit(OpCodes.Ldc_I8, 0L);
                il.Emit(OpCodes.Clt);
                invert = (rt & 1) != 0;
            }
            else if (op is 6 or 7 or 0x16 or 0x17) // BLEZ / BGTZ
            {
                il.Emit(OpCodes.Ldc_I8, 0L);
                il.Emit(OpCodes.Cgt);
                invert = (op & 1) == 0;
            }
            else // BEQ / BNE
            {
                EmitLoadGprU64(il, rt);
                il.Emit(OpCodes.Ceq);
                invert = (op & 1) != 0;
            }
        }
        if (invert)
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ceq);
        }
        return op is 1 or 0x11 ? (rt & 2) != 0 : (op & 0x10) != 0;
    }

    private static int BlockLength(ReadOnlySpan<uint> words)
    {
        int n = 0;
        while (n < Math.Min(64, words.Length))
        {
            uint instr = words[n];
            if ((IsJump(instr) || IsBranch(instr)) &&
                n + 1 < words.Length && CanCompileStraightLine(words[n + 1]))
                return n + 2;
            if (!CanCompileStraightLine(instr)) break;
            n++;
        }
        return n >= 4 ? n : 0;
    }

    private CompiledBlockDelegate CompileBlock(uint startPc, uint[] code)
    {
        var dm = new DynamicMethod(
            $"ee_blk_{startPc:X8}",
            typeof(int),
            [typeof(EeState*), typeof(EeBus), typeof(int), typeof(byte*)],
            typeof(EeJit).Module,
            skipVisibility: true);

        ILGenerator il = dm.GetILGenerator();

        int count = 0;
        uint pc = startPc;

        LocalBuilder executedLocal = il.DeclareLocal(typeof(int));
        LocalBuilder addrLocal = il.DeclareLocal(typeof(uint));
        LocalBuilder pageLocal = il.DeclareLocal(typeof(byte*));
        Label loopStart = il.DefineLabel();
        Label exitLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, executedLocal);
        il.MarkLabel(loopStart);

        // A terminal transfer captures its destination before the delay slot.
        bool jump = IsJump(code[^2]);
        bool branch = IsBranch(code[^2]);
        int body = jump || branch ? code.Length - 2 : code.Length;
        for (; count < body; count++, pc += 4)
        {
            EmitInstruction(il, code[count], addrLocal, pageLocal);
            if ((count + 1 < code.Length) && IsStore(code[count]))
                EmitStoreGuard(il, pc + 4, count + 1, executedLocal, addrLocal, pageLocal, exitLabel);
        }

        if (jump)
        {
            uint instr = code[^2];
            uint op = instr >> 26;
            var target = il.DeclareLocal(typeof(uint));
            if (op == 0)
                EmitLoadGprU32(il, (int)(instr >> 21) & 31);
            else
                il.Emit(OpCodes.Ldc_I4, (int)(((pc + 4) & 0xF0000000u) | ((instr & 0x03FFFFFFu) << 2)));
            il.Emit(OpCodes.Stloc, target);

            int link = op == 3 ? 31 : op == 0 && (instr & 63) == 9 ? (int)(instr >> 11) & 31 : 0;
            if (link != 0)
            {
                EmitStoreGprAddress(il, link);
                il.Emit(OpCodes.Ldc_I4, (int)(pc + 8));
                il.Emit(OpCodes.Conv_I8);
                il.Emit(OpCodes.Stind_I8);
            }

            EmitInstruction(il, code[^1], addrLocal, pageLocal);
            il.Emit(OpCodes.Ldc_I4, code.Length);
            il.Emit(OpCodes.Stloc, executedLocal);
            EmitFieldAddr(il, BranchTargetOffset);
            il.Emit(OpCodes.Ldloc, target);
            il.Emit(OpCodes.Stind_I4);
            EmitFieldAddr(il, PcOffset);
            il.Emit(OpCodes.Ldloc, target);
            il.Emit(OpCodes.Stind_I4);
            EmitFieldAddr(il, NextPcOffset);
            il.Emit(OpCodes.Ldloc, target);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stind_I4);
            EmitCounters(il, executedLocal);
        }
        else if (branch)
        {
            uint instr = code[^2];
            uint delayInstr = code[^1];
            int iterInstrs = count + 2;
            var takenLocal = il.DeclareLocal(typeof(int));
            bool likely = EmitBranchTest(il, instr);
            il.Emit(OpCodes.Stloc, takenLocal);

            if ((instr >> 26) == 1 && (instr & (16u << 16)) != 0)
            {
                // REGIMM link writes $ra even on fallthrough, after reading rs.
                EmitStoreGprAddress(il, 31);
                il.Emit(OpCodes.Ldc_I4, (int)(pc + 8));
                il.Emit(OpCodes.Conv_I8);
                il.Emit(OpCodes.Stind_I8);
            }

            Label notTakenLabel = il.DefineLabel();
            if (likely)
            {
                il.Emit(OpCodes.Ldloc, takenLocal);
                il.Emit(OpCodes.Brfalse, notTakenLabel);
            }
            EmitInstruction(il, delayInstr, addrLocal, pageLocal);
            il.Emit(OpCodes.Ldloc, executedLocal);
            il.Emit(OpCodes.Ldc_I4, iterInstrs);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, executedLocal);

            if (!likely)
            {
                il.Emit(OpCodes.Ldloc, takenLocal);
                il.Emit(OpCodes.Brfalse, notTakenLabel);
            }
            EmitFieldAddr(il, BranchTargetOffset);
            uint target = unchecked(pc + 4 + (uint)((short)instr * 4));
            il.Emit(OpCodes.Ldc_I4, (int)target);
            il.Emit(OpCodes.Stind_I4);

            // A delay-slot store can replace this block. Return to the
            // dispatcher for byte validation before executing it again.
            if (target == startPc && !IsStore(delayInstr))
            {
                il.Emit(OpCodes.Ldloc, executedLocal);
                il.Emit(OpCodes.Ldc_I4, iterInstrs);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ble, loopStart);
            }

            EmitSetPcAndCounters(il, target, executedLocal);
            il.Emit(OpCodes.Br, exitLabel);

            il.MarkLabel(notTakenLabel);
            if (likely)
            {
                // The annulled delay slot consumes no instruction budget.
                il.Emit(OpCodes.Ldloc, executedLocal);
                il.Emit(OpCodes.Ldc_I4, iterInstrs - 1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, executedLocal);
            }
            EmitSetPcAndCounters(il, pc + 8, executedLocal);
        }
        else
        {
            il.Emit(OpCodes.Ldc_I4, count);
            il.Emit(OpCodes.Stloc, executedLocal);
            EmitSetPcAndCounters(il, pc, executedLocal);
        }

        il.MarkLabel(exitLabel);
        il.Emit(OpCodes.Ldloc, executedLocal);
        il.Emit(OpCodes.Ret);

        return dm.CreateDelegate<CompiledBlockDelegate>();
    }

    // A mapped store to another physical page cannot change this single-page
    // block. Re-fetch the next instruction after MMIO, a possible page crossing
    // or a store through any virtual alias of the code page.
    private static void EmitStoreGuard(ILGenerator il, uint nextPc, int completed,
        LocalBuilder executed, LocalBuilder addr, LocalBuilder page, Label exit)
    {
        Label stop = il.DefineLabel(), resume = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, page);
        il.Emit(OpCodes.Brfalse, stop);
        il.Emit(OpCodes.Ldloc, page);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Beq, stop);
        il.Emit(OpCodes.Ldloc, addr);
        il.Emit(OpCodes.Ldc_I4, EeMemory.PageMask);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Ldc_I4, EeMemory.PageSize - 8);
        il.Emit(OpCodes.Ble, resume);

        il.MarkLabel(stop);
        il.Emit(OpCodes.Ldloc, executed);
        il.Emit(OpCodes.Ldc_I4, completed);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, executed);
        EmitSetPcAndCounters(il, nextPc, executed);
        il.Emit(OpCodes.Br, exit);
        il.MarkLabel(resume);
    }

    private static bool CanCompileStraightLine(uint instr)
    {
        if (instr == 0) return true;
        uint op = instr >> 26;
        return op switch
        {
            0x00 => (instr & 0x3Fu) switch
            {
                0x00 or 0x02 or 0x03 or 0x04 or 0x06 or 0x07 or 0x0A or 0x0B or 0x0F or
                0x10 or 0x11 or 0x12 or 0x13 or 0x14 or 0x16 or 0x17 or
                0x21 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or
                0x2A or 0x2B or 0x2D or 0x2F or
                0x38 or 0x3A or 0x3B or 0x3C or 0x3E or 0x3F => true,
                _ => false
            },
            0x11 => ((instr >> 21) & 31) switch
            {
                0 or 4 => true, // MFC1, MTC1
                0x10 => (instr & 63) is <= 7 or 0x16 or 0x18 or 0x19 or 0x1A or
                    0x1C or 0x1D or 0x1E or 0x1F or 0x24 or 0x28 or 0x29 or 0x30 or 0x32 or 0x34 or 0x36,
                0x14 => (instr & 63) == 0x20, // CVT.S.W
                _ => false
            },
            0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x0E or 0x0F or 0x19 or
            0x1E or 0x1F or 0x20 or 0x21 or 0x23 or 0x24 or 0x25 or 0x27 or
            0x28 or 0x29 or 0x2B or 0x31 or 0x33 or 0x37 or 0x39 or 0x3F => true,
            _ => false
        };
    }

    private void EmitInstruction(ILGenerator il, uint instr, LocalBuilder addrLocal, LocalBuilder pageLocal)
    {
        if (instr == 0) return;

        uint op = instr >> 26;
        int rs = (int)((instr >> 21) & 0x1F);
        int rt = (int)((instr >> 16) & 0x1F);
        int rd = (int)((instr >> 11) & 0x1F);
        int shamt = (int)((instr >> 6) & 0x1F);
        uint funct = instr & 0x3F;
        short simm = (short)(instr & 0xFFFF);
        uint uimm = instr & 0xFFFF;

        switch (op)
        {
            case 0x00:
                if (funct == 0x0F) return; // SYNC
                if (funct == 0x11) { EmitFieldAddr(il, HiOffset); EmitLoadGprU64(il, rs); il.Emit(OpCodes.Stind_I8); return; } // MTHI
                if (funct == 0x13) { EmitFieldAddr(il, LoOffset); EmitLoadGprU64(il, rs); il.Emit(OpCodes.Stind_I8); return; } // MTLO
                if (rd == 0) return;

                if (funct == 0x0A || funct == 0x0B) // MOVZ / MOVN
                {
                    Label skip = il.DefineLabel();
                    EmitLoadGprU64(il, rt);
                    il.Emit(funct == 0x0A ? OpCodes.Brtrue : OpCodes.Brfalse, skip);
                    EmitStoreGprAddress(il, rd);
                    EmitLoadGprU64(il, rs);
                    il.Emit(OpCodes.Stind_I8);
                    il.MarkLabel(skip);
                    return;
                }

                EmitStoreGprAddress(il, rd);
                switch (funct)
                {
                    case 0x00: EmitLoadGprU32(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x02: EmitLoadGprU32(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x03: EmitLoadGprS32(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x04: EmitLoadGprU32(il, rt); EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, 31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x06: EmitLoadGprU32(il, rt); EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, 31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x07: EmitLoadGprS32(il, rt); EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, 31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x10: EmitFieldAddr(il, HiOffset); il.Emit(OpCodes.Ldind_I8); il.Emit(OpCodes.Stind_I8); break; // MFHI
                    case 0x12: EmitFieldAddr(il, LoOffset); il.Emit(OpCodes.Ldind_I8); il.Emit(OpCodes.Stind_I8); break; // MFLO
                    case 0x14: EmitLoadGprU64(il, rt); EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, 63); il.Emit(OpCodes.And); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Stind_I8); break;
                    case 0x16: EmitLoadGprU64(il, rt); EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, 63); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Stind_I8); break;
                    case 0x17: EmitLoadGprU64(il, rt); EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, 63); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Stind_I8); break;
                    case 0x21: EmitLoadGprS32(il, rs); EmitLoadGprS32(il, rt); il.Emit(OpCodes.Add); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x23: EmitLoadGprS32(il, rs); EmitLoadGprS32(il, rt); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x24: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.And); il.Emit(OpCodes.Stind_I8); break;
                    case 0x25: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stind_I8); break;
                    case 0x26: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Xor); il.Emit(OpCodes.Stind_I8); break;
                    case 0x27: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Or); il.Emit(OpCodes.Not); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2A: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Clt); il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2B: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Clt_Un); il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2D: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2F: EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stind_I8); break;
                    case 0x38: EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3A: EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3B: EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3C: EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt + 32); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3E: EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt + 32); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3F: EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt + 32); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Stind_I8); break;
                }
                break;

            case 0x09: // ADDIU
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                EmitLoadGprS32(il, rs); il.Emit(OpCodes.Ldc_I4, (int)simm); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8);
                break;
            case 0x0A: // SLTI
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                EmitLoadGprU64(il, rs); il.Emit(OpCodes.Ldc_I8, (long)simm); il.Emit(OpCodes.Clt);
                il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stind_I8);
                break;
            case 0x0B: // SLTIU
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                EmitLoadGprU64(il, rs); il.Emit(OpCodes.Ldc_I8, (long)simm); il.Emit(OpCodes.Clt_Un);
                il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stind_I8);
                break;
            case 0x0C: // ANDI
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                EmitLoadGprU64(il, rs); il.Emit(OpCodes.Ldc_I8, (long)uimm); il.Emit(OpCodes.And); il.Emit(OpCodes.Stind_I8);
                break;
            case 0x0D: // ORI
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                EmitLoadGprU64(il, rs); il.Emit(OpCodes.Ldc_I8, (long)uimm); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stind_I8);
                break;
            case 0x0E: // XORI
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                EmitLoadGprU64(il, rs); il.Emit(OpCodes.Ldc_I8, (long)uimm); il.Emit(OpCodes.Xor); il.Emit(OpCodes.Stind_I8);
                break;
            case 0x0F: // LUI
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                il.Emit(OpCodes.Ldc_I8, (long)(int)(uimm << 16)); il.Emit(OpCodes.Stind_I8);
                break;
            case 0x19: // DADDIU
                if (rt == 0) return;
                EmitStoreGprAddress(il, rt);
                EmitLoadGprU64(il, rs); il.Emit(OpCodes.Ldc_I8, (long)simm); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stind_I8);
                break;

            case 0x11: // COP1
                switch (rs)
                {
                    case 0: // MFC1 sign-extends the raw bits into the low 64 bits.
                        if (rt == 0) break;
                        EmitStoreGprAddress(il, rt);
                        EmitFieldAddr(il, FprOffset + rd * 4);
                        il.Emit(OpCodes.Ldind_I4);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Stind_I8);
                        break;
                    case 4: // MTC1
                        EmitFieldAddr(il, FprOffset + rd * 4);
                        EmitLoadGprU32(il, rt);
                        il.Emit(OpCodes.Stind_I4);
                        break;
                    case 0x10:
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldc_I4, (int)instr);
                        il.Emit(OpCodes.Call, SingleMethod);
                        il.Emit(OpCodes.Pop); // supported function checked by CanCompileStraightLine
                        break;
                    case 0x14: // CVT.S.W
                        EmitFieldAddr(il, FprOffset + shamt * 4);
                        EmitFieldAddr(il, FprOffset + rd * 4);
                        il.Emit(OpCodes.Ldind_I4);
                        il.Emit(OpCodes.Conv_R4);
                        il.Emit(OpCodes.Stind_R4);
                        break;
                }
                break;
            case 0x31: // LWC1
                EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_U4, OpCodes.Nop,
                    BusRead32Method, false, 32, fpr: true);
                break;
            case 0x39: // SWC1
                EmitFastStore(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Stind_I4, BusWrite32Method, 32, fpr: true);
                break;
            case 0x1E: // LQ
            case 0x1F: // SQ
                EmitQuadword(il, rs, rt, simm, addrLocal, pageLocal, op == 0x1F);
                break;

            // Fastmem inlined Loads (fallback to EeBus on MMIO)
            case 0x20: EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_I1, OpCodes.Conv_I8, BusRead8Method, signExtendSmall: true, sizeBits: 8); break;   // LB
            case 0x21: EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_I2, OpCodes.Conv_I8, BusRead16Method, signExtendSmall: true, sizeBits: 16); break; // LH
            case 0x23: EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_I4, OpCodes.Conv_I8, BusRead32Method, signExtendSmall: false, sizeBits: 32); break;// LW
            case 0x24: EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_U1, OpCodes.Conv_U8, BusRead8Method, signExtendSmall: false, sizeBits: 8); break;  // LBU
            case 0x25: EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_U2, OpCodes.Conv_U8, BusRead16Method, signExtendSmall: false, sizeBits: 16); break;// LHU
            case 0x27: EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_U4, OpCodes.Conv_U8, BusRead32Method, signExtendSmall: false, sizeBits: 32); break;// LWU
            case 0x37: EmitFastLoad(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Ldind_I8, OpCodes.Nop, BusRead64Method, signExtendSmall: false, sizeBits: 64); break;      // LD

            // Fastmem inlined Stores (fallback to EeBus on MMIO)
            case 0x28: EmitFastStore(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Stind_I1, BusWrite8Method, 8); break;   // SB
            case 0x29: EmitFastStore(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Stind_I2, BusWrite16Method, 16); break; // SH
            case 0x2B: EmitFastStore(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Stind_I4, BusWrite32Method, 32); break; // SW
            case 0x3F: EmitFastStore(il, rs, rt, simm, addrLocal, pageLocal, OpCodes.Stind_I8, BusWrite64Method, 64); break; // SD
        }
    }

    private void EmitMemoryAddress(ILGenerator il, int rs, short simm, LocalBuilder addrLocal,
        LocalBuilder pageLocal, bool store, bool quadword = false)
    {
        // addr = (uint)(Gpr[rs] + simm)
        EmitLoadGprU32(il, rs);
        if (simm != 0) { il.Emit(OpCodes.Ldc_I4, (int)simm); il.Emit(OpCodes.Add); }
        if (quadword)
        {
            // LQ/SQ round down after adding the signed displacement, like EeBus.
            il.Emit(OpCodes.Ldc_I4, -16);
            il.Emit(OpCodes.And);
        }
        il.Emit(OpCodes.Stloc, addrLocal);

        il.Emit(OpCodes.Ldc_I8, (long)(store ? _bus.Memory.WritePages : _bus.Memory.ReadPages));
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Ldloc, addrLocal);
        il.Emit(OpCodes.Ldc_I4, EeMemory.PageShift);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Ldc_I4, sizeof(byte*));
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldind_I);
        il.Emit(OpCodes.Stloc, pageLocal);
    }

    private void EmitQuadword(ILGenerator il, int rs, int rt, short simm, LocalBuilder addr,
        LocalBuilder page, bool store)
    {
        EmitMemoryAddress(il, rs, simm, addr, page, store, quadword: true);
        Label mmio = il.DefineLabel(), done = il.DefineLabel();
        Type vector = typeof(Vector128<uint>);
        il.Emit(OpCodes.Ldloc, page);
        il.Emit(OpCodes.Brfalse, mmio);

        if (!store && rt != 0) EmitStoreGprAddress(il, rt);
        il.Emit(OpCodes.Ldloc, page);
        il.Emit(OpCodes.Ldloc, addr);
        il.Emit(OpCodes.Ldc_I4, EeMemory.PageMask);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Add);
        if (store)
        {
            EmitStoreGprAddress(il, rt);
            il.Emit(OpCodes.Ldobj, vector);
            il.Emit(OpCodes.Stobj, vector);
        }
        else
        {
            il.Emit(OpCodes.Ldobj, vector);
            if (rt != 0) il.Emit(OpCodes.Stobj, vector);
            else il.Emit(OpCodes.Pop);
        }
        il.Emit(OpCodes.Br, done);

        // A load into $zero must still perform the bus read.
        il.MarkLabel(mmio);
        if (!store && rt != 0) EmitStoreGprAddress(il, rt);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, addr);
        if (store)
        {
            EmitStoreGprAddress(il, rt);
            il.Emit(OpCodes.Ldobj, vector);
            il.Emit(OpCodes.Call, BusWrite128Method);
        }
        else
        {
            il.Emit(OpCodes.Call, BusRead128Method);
            if (rt != 0) il.Emit(OpCodes.Stobj, vector);
            else il.Emit(OpCodes.Pop);
        }
        il.MarkLabel(done);
    }

    private void EmitFastLoad(
        ILGenerator il, int rs, int rt, short simm,
        LocalBuilder addrLocal, LocalBuilder pageLocal,
        OpCode ldindOp, OpCode convOp, MethodInfo fallbackMethod,
        bool signExtendSmall, int sizeBits, bool fpr = false)
    {
        EmitMemoryAddress(il, rs, simm, addrLocal, pageLocal, store: false);
        Label slowPath = il.DefineLabel();
        Label writeBack = il.DefineLabel();

        // Leave the destination below the value on either path. Unlike
        // GPR zero, FPR zero is writable. MMIO reads must always execute.
        if (fpr) EmitFieldAddr(il, FprOffset + rt * 4);
        else if (rt != 0) EmitStoreGprAddress(il, rt);
        il.Emit(OpCodes.Ldloc, pageLocal);
        il.Emit(OpCodes.Brfalse, slowPath);

        il.Emit(OpCodes.Ldloc, pageLocal);
        il.Emit(OpCodes.Ldloc, addrLocal);
        il.Emit(OpCodes.Ldc_I4, EeMemory.PageMask);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Add);
        il.Emit(ldindOp);
        il.Emit(OpCodes.Br, writeBack);

        il.MarkLabel(slowPath);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, addrLocal);
        il.Emit(OpCodes.Call, fallbackMethod);
        if (signExtendSmall)
            il.Emit(sizeBits == 8 ? OpCodes.Conv_I1 : OpCodes.Conv_I2);

        il.MarkLabel(writeBack);
        if (fpr) il.Emit(OpCodes.Stind_I4);
        else if (rt != 0)
        {
            if (convOp != OpCodes.Nop) il.Emit(convOp);
            il.Emit(OpCodes.Stind_I8);
        }
        else il.Emit(OpCodes.Pop);
    }

    private void EmitFastStore(
        ILGenerator il, int rs, int rt, short simm,
        LocalBuilder addrLocal, LocalBuilder pageLocal,
        OpCode stindOp, MethodInfo fallbackMethod, int sizeBits, bool fpr = false)
    {
        EmitMemoryAddress(il, rs, simm, addrLocal, pageLocal, store: true);
        Label slowPath = il.DefineLabel();
        Label done = il.DefineLabel();

        il.Emit(OpCodes.Ldloc, pageLocal);
        il.Emit(OpCodes.Brfalse, slowPath);

        il.Emit(OpCodes.Ldloc, pageLocal);
        il.Emit(OpCodes.Ldloc, addrLocal);
        il.Emit(OpCodes.Ldc_I4, EeMemory.PageMask);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Add);
        EmitStoreValue(il, rt, sizeBits, fpr);
        il.Emit(stindOp);
        il.Emit(OpCodes.Br, done);

        il.MarkLabel(slowPath);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, addrLocal);
        EmitStoreValue(il, rt, sizeBits, fpr);
        if (sizeBits == 8) il.Emit(OpCodes.Conv_U1);
        else if (sizeBits == 16) il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Call, fallbackMethod);

        il.MarkLabel(done);
    }

    private static void EmitStoreValue(ILGenerator il, int rt, int sizeBits, bool fpr)
    {
        if (fpr)
        {
            EmitFieldAddr(il, FprOffset + rt * 4);
            il.Emit(OpCodes.Ldind_U4);
        }
        else if (sizeBits == 64) EmitLoadGprU64(il, rt);
        else EmitLoadGprU32(il, rt);
    }

    private static void EmitFieldAddr(ILGenerator il, int offset)
    {
        il.Emit(OpCodes.Ldarg_0);
        if (offset != 0) { il.Emit(OpCodes.Ldc_I4, offset); il.Emit(OpCodes.Add); }
    }

    private static void EmitStoreGprAddress(ILGenerator il, int reg) => EmitFieldAddr(il, GprOffset + reg * 16);

    private static void EmitLoadGprU32(ILGenerator il, int reg)
    {
        if (reg == 0) { il.Emit(OpCodes.Ldc_I4_0); return; }
        EmitStoreGprAddress(il, reg);
        il.Emit(OpCodes.Ldind_U4);
    }

    private static void EmitLoadGprS32(ILGenerator il, int reg)
    {
        if (reg == 0) { il.Emit(OpCodes.Ldc_I4_0); return; }
        EmitStoreGprAddress(il, reg);
        il.Emit(OpCodes.Ldind_I4);
    }

    private static void EmitLoadGprU64(ILGenerator il, int reg)
    {
        if (reg == 0) { il.Emit(OpCodes.Ldc_I8, 0L); return; }
        EmitStoreGprAddress(il, reg);
        il.Emit(OpCodes.Ldind_I8);
    }

    private static void EmitSetPcAndCounters(ILGenerator il, uint newPc, LocalBuilder executedLocal)
    {
        EmitFieldAddr(il, PcOffset);
        il.Emit(OpCodes.Ldc_I4, unchecked((int)newPc)); il.Emit(OpCodes.Stind_I4);

        EmitFieldAddr(il, NextPcOffset);
        il.Emit(OpCodes.Ldc_I4, unchecked((int)(newPc + 4))); il.Emit(OpCodes.Stind_I4);

        EmitCounters(il, executedLocal);
    }

    private static void EmitCounters(ILGenerator il, LocalBuilder executedLocal)
    {
        EmitFieldAddr(il, CountOffset);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldind_U4);
        il.Emit(OpCodes.Ldloc, executedLocal);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stind_I4);

        EmitFieldAddr(il, InstrExecOffset);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Ldloc, executedLocal);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stind_I8);
    }
}
