using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using EutherEmotion.Core.Memory;

namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Emotion Engine R5900 IL Dynamic Recompiler (Dynarec).
/// Translates hot R5900 basic blocks (and tight inner loops) into .NET IL via DynamicMethod,
/// compiled by RyuJIT directly into native x64/ARM64 machine code operating on EeState*.
/// Unsupported/terminating instructions fall back seamlessly to EeInterpreter.
/// </summary>
public sealed unsafe class EeJit
{
    private delegate int CompiledBlockDelegate(EeState* state, EeBus bus, int budget);

    private readonly EeInterpreter _interpreter;
    private readonly EeBus _bus;
    private readonly Dictionary<uint, CompiledBlockDelegate> _cache = new(4096);

    private static readonly int GprOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Gpr));
    private static readonly int PcOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Pc));
    private static readonly int NextPcOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.NextPc));
    private static readonly int CountOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.Cop0)) + Cop0Reg.Count * 4;
    private static readonly int InstrExecOffset = (int)Marshal.OffsetOf<EeState>(nameof(EeState.InstructionsExecuted));

    private static readonly MethodInfo BusRead32Method = typeof(EeBus).GetMethod(nameof(EeBus.Read32))!;
    private static readonly MethodInfo BusWrite32Method = typeof(EeBus).GetMethod(nameof(EeBus.Write32))!;
    private static readonly MethodInfo BusRead64Method = typeof(EeBus).GetMethod(nameof(EeBus.Read64))!;
    private static readonly MethodInfo BusWrite64Method = typeof(EeBus).GetMethod(nameof(EeBus.Write64))!;

    public int CompiledBlockCount => _cache.Count;

    public EeJit(EeInterpreter interpreter)
    {
        _interpreter = interpreter;
        _bus = interpreter.Bus;
    }

    public void InvalidateAll() => _cache.Clear();

    public void InvalidateRange(uint startPc, uint endPc)
    {
        // Fast clear when code is overwritten (e.g. ELF load / LoadExecPS2)
        if (_cache.Count > 0)
            _cache.Clear();
    }

    public int RunBlock(int maxInstructions)
    {
        int total = 0;
        ref EeState state = ref _interpreter.State;

        while (total < maxInstructions && state.Halted == 0)
        {
            if (state.BranchPending != 0 || _interpreter.TraceHook != null)
            {
                _interpreter.Step();
                total++;
                continue;
            }

            uint pc = state.Pc;
            if (!_cache.TryGetValue(pc, out var block))
            {
                block = CompileBlock(pc);
                _cache[pc] = block;
            }

            int ran;
            fixed (EeState* statePtr = &state)
            {
                ran = block(statePtr, _bus, maxInstructions - total);
            }

            if (ran > 0)
            {
                total += ran;
            }
            else
            {
                // Non-compilable instruction at startPc: execute 1 step via interpreter
                _interpreter.Step();
                total++;
            }
        }

        return total;
    }

    private CompiledBlockDelegate CompileBlock(uint startPc)
    {
        var dm = new DynamicMethod(
            $"ee_blk_{startPc:X8}",
            typeof(int),
            [typeof(EeState*), typeof(EeBus), typeof(int)],
            typeof(EeJit).Module,
            skipVisibility: true);

        ILGenerator il = dm.GetILGenerator();

        // Check if this block is a tight self-loop: straight-line compilable ops ending in BNE/BEQ back to startPc with a compilable delay slot!
        const int maxBlockLen = 48;
        int count = 0;
        uint pc = startPc;

        // Local 0 = total instructions executed in this call (for self-loops)
        LocalBuilder executedLocal = il.DeclareLocal(typeof(int));
        Label loopStart = il.DefineLabel();
        Label exitLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, executedLocal);
        il.MarkLabel(loopStart);

        bool emittedSelfLoop = false;

        while (count < maxBlockLen)
        {
            uint instr = _bus.Read32(pc);

            // Check for self-looping BNE (0x05) or BEQ (0x04) back to startPc
            uint op = instr >> 26;
            if ((op == 0x04 || op == 0x05) && count > 0)
            {
                short simm = (short)(instr & 0xFFFF);
                uint target = (uint)(pc + 4 + (simm << 2));
                if (target == startPc)
                {
                    uint delayInstr = _bus.Read32(pc + 4);
                    if (CanCompileStraightLine(delayInstr))
                    {
                        int rs = (int)((instr >> 21) & 0x1F);
                        int rt = (int)((instr >> 16) & 0x1F);

                        // Evaluate branch condition BEFORE delay slot modifies rs/rt
                        LocalBuilder takenLocal = il.DeclareLocal(typeof(bool));
                        EmitLoadGprU64(il, rs);
                        EmitLoadGprU64(il, rt);
                        il.Emit(OpCodes.Ceq);
                        if (op == 0x05) // BNE
                        {
                            il.Emit(OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Ceq);
                        }
                        il.Emit(OpCodes.Stloc, takenLocal);

                        // Execute delay slot
                        EmitInstruction(il, delayInstr);
                        int iterInstrs = count + 2; // body + branch + delay slot

                        // executed += iterInstrs
                        il.Emit(OpCodes.Ldloc, executedLocal);
                        il.Emit(OpCodes.Ldc_I4, iterInstrs);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Stloc, executedLocal);

                        // If !taken -> exit to pc + 8
                        Label notTakenLabel = il.DefineLabel();
                        il.Emit(OpCodes.Ldloc, takenLocal);
                        il.Emit(OpCodes.Brfalse, notTakenLabel);

                        // Taken! If executed + iterInstrs <= budget -> loopStart!
                        il.Emit(OpCodes.Ldloc, executedLocal);
                        il.Emit(OpCodes.Ldc_I4, iterInstrs);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldarg_2); // budget
                        il.Emit(OpCodes.Ble, loopStart);

                        // Budget exhausted while looping: Pc = startPc
                        EmitSetPcAndCounters(il, startPc, executedLocal);
                        il.Emit(OpCodes.Br, exitLabel);

                        // Not taken: Pc = pc + 8
                        il.MarkLabel(notTakenLabel);
                        EmitSetPcAndCounters(il, pc + 8, executedLocal);
                        il.Emit(OpCodes.Br, exitLabel);

                        emittedSelfLoop = true;
                        break;
                    }
                }
            }

            if (!CanCompileStraightLine(instr))
                break;

            EmitInstruction(il, instr);
            count++;
            pc += 4;
        }

        if (!emittedSelfLoop)
        {
            if (count == 0)
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                return dm.CreateDelegate<CompiledBlockDelegate>();
            }

            il.Emit(OpCodes.Ldc_I4, count);
            il.Emit(OpCodes.Stloc, executedLocal);
            EmitSetPcAndCounters(il, pc, executedLocal);
        }

        il.MarkLabel(exitLabel);
        il.Emit(OpCodes.Ldloc, executedLocal);
        il.Emit(OpCodes.Ret);

        return dm.CreateDelegate<CompiledBlockDelegate>();
    }

    private static bool CanCompileStraightLine(uint instr)
    {
        if (instr == 0) return true; // NOP
        uint op = instr >> 26;
        return op switch
        {
            0x00 => (instr & 0x3Fu) switch
            {
                0x00 or 0x02 or 0x03 or 0x0F or 0x21 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or
                0x2A or 0x2B or 0x2D or 0x2F or 0x38 or 0x3A or 0x3B or 0x3C or 0x3E or 0x3F => true,
                _ => false
            },
            0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x0E or 0x0F or 0x19 or
            0x23 or 0x27 or 0x2B or 0x2F or 0x33 or 0x37 or 0x3F => true,
            _ => false
        };
    }

    private static void EmitInstruction(ILGenerator il, uint instr)
    {
        if (instr == 0) return; // NOP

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
                if (rd == 0 || funct == 0x0F) return;
                EmitStoreGprAddress(il, rd);
                switch (funct)
                {
                    case 0x00: // SLL
                        EmitLoadGprU32(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shl);
                        il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x02: // SRL
                        EmitLoadGprU32(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x03: // SRA
                        EmitLoadGprS32(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr);
                        il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x21: // ADDU
                        EmitLoadGprS32(il, rs); EmitLoadGprS32(il, rt); il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x23: // SUBU
                        EmitLoadGprS32(il, rs); EmitLoadGprS32(il, rt); il.Emit(OpCodes.Sub);
                        il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x24: // AND
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.And); il.Emit(OpCodes.Stind_I8); break;
                    case 0x25: // OR
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stind_I8); break;
                    case 0x26: // XOR
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Xor); il.Emit(OpCodes.Stind_I8); break;
                    case 0x27: // NOR
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Or); il.Emit(OpCodes.Not); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2A: // SLT
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Clt);
                        il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2B: // SLTU
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Clt_Un);
                        il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2D: // DADDU
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stind_I8); break;
                    case 0x2F: // DSUBU
                        EmitLoadGprU64(il, rs); EmitLoadGprU64(il, rt); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stind_I8); break;
                    case 0x38: // DSLL
                        EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3A: // DSRL
                        EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3B: // DSRA
                        EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3C: // DSLL32
                        EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt + 32); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3E: // DSRL32
                        EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt + 32); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Stind_I8); break;
                    case 0x3F: // DSRA32
                        EmitLoadGprU64(il, rt); il.Emit(OpCodes.Ldc_I4, shamt + 32); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Stind_I8); break;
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

            case 0x23: // LW
                if (rt != 0) EmitStoreGprAddress(il, rt);
                il.Emit(OpCodes.Ldarg_1);
                EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, (int)simm); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Call, BusRead32Method);
                if (rt != 0) { il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8); } else il.Emit(OpCodes.Pop);
                break;
            case 0x27: // LWU
                if (rt != 0) EmitStoreGprAddress(il, rt);
                il.Emit(OpCodes.Ldarg_1);
                EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, (int)simm); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Call, BusRead32Method);
                if (rt != 0) { il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stind_I8); } else il.Emit(OpCodes.Pop);
                break;
            case 0x2B: // SW
                il.Emit(OpCodes.Ldarg_1);
                EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, (int)simm); il.Emit(OpCodes.Add);
                EmitLoadGprU32(il, rt);
                il.Emit(OpCodes.Call, BusWrite32Method);
                break;
            case 0x37: // LD
                if (rt != 0) EmitStoreGprAddress(il, rt);
                il.Emit(OpCodes.Ldarg_1);
                EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, (int)simm); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Call, BusRead64Method);
                if (rt != 0) il.Emit(OpCodes.Stind_I8); else il.Emit(OpCodes.Pop);
                break;
            case 0x3F: // SD
                il.Emit(OpCodes.Ldarg_1);
                EmitLoadGprU32(il, rs); il.Emit(OpCodes.Ldc_I4, (int)simm); il.Emit(OpCodes.Add);
                EmitLoadGprU64(il, rt);
                il.Emit(OpCodes.Call, BusWrite64Method);
                break;
        }
    }

    private static void EmitStoreGprAddress(ILGenerator il, int reg)
    {
        il.Emit(OpCodes.Ldarg_0);
        int off = GprOffset + reg * 16;
        if (off != 0) { il.Emit(OpCodes.Ldc_I4, off); il.Emit(OpCodes.Add); }
    }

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
        // state->Pc = newPc
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4, PcOffset); il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_I4, unchecked((int)newPc)); il.Emit(OpCodes.Stind_I4);

        // state->NextPc = newPc + 4
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4, NextPcOffset); il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_I4, unchecked((int)(newPc + 4))); il.Emit(OpCodes.Stind_I4);

        // state->Cop0[Count] += executed
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4, CountOffset); il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldind_U4);
        il.Emit(OpCodes.Ldloc, executedLocal);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stind_I4);

        // state->InstructionsExecuted += (ulong)executed
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4, InstrExecOffset); il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Ldloc, executedLocal);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stind_I8);
    }
}
