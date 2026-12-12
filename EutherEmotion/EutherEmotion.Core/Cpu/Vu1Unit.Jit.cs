using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using Vec = System.Runtime.Intrinsics.Vector128<float>;
using System.Runtime.CompilerServices;

namespace EutherEmotion.Core.Cpu;

public sealed unsafe partial class Vu1Unit
{
    private const int MinimumPairs = 2;
    private const int MaxPairs = 32;
    private const int Warmup = 128;
    private const int MaxVersionsPerPc = 16;
    private const int GenerationLimit = 1024;
    private sealed record MicroBlock(ulong[] Code, Func<Vu1Unit, uint> Run, bool IncludesDelay);
    private readonly MicroBlock?[] _blocks = new MicroBlock[2048];
    private readonly List<MicroBlock>?[] _variants = new List<MicroBlock>[2048];
    private readonly byte[] _hits = new byte[2048];

    public bool UseJit { get; set; } = true;
    public long CompiledPairs { get; private set; }
    public int BlocksGenerated { get; private set; }

    private void ResetCompiler()
    {
        Array.Clear(_blocks);
        Array.Clear(_variants);
        Array.Clear(_hits);
        CompiledPairs = BlocksGenerated = 0;
    }

    private MicroBlock? GetBlock(uint pc, int budget)
    {
        int index = (int)(pc >> 3);
        var code = new ReadOnlySpan<ulong>(_codeMem + pc, Math.Min(MaxPairs, 2048 - index));
        var block = _blocks[index];
        if (block != null)
        {
            // Both the EE and VIF can replace any part of a microprogram.
            // Never run a cached prefix before validating the entire block.
            if (code[..block.Code.Length].SequenceEqual(block.Code))
                return block.Code.Length <= budget ? block : null;

            // VIF uploads often alternate between programs at the same PC.
            // Promote a matching version without generating another method.
            if (_variants[index] is { } variants)
            {
                for (int i = 0; i < variants.Count; i++)
                {
                    var candidate = variants[i];
                    if (!code[..candidate.Code.Length].SequenceEqual(candidate.Code)) continue;
                    variants[i] = block;
                    _blocks[index] = candidate;
                    return candidate.Code.Length <= budget ? candidate : null;
                }
                // Bound lookup cost and leave room for other entry points.
                if (variants.Count >= MaxVersionsPerPc - 1) return null;
            }
        }
        if (BlocksGenerated >= GenerationLimit || ++_hits[index] < Warmup) return null;
        _hits[index] = 0;

        int length = 0;
        bool branch = false, includesDelay = false;
        foreach (ulong pair in code)
        {
            uint lower = (uint)pair, upper = (uint)(pair >> 32);
            bool immediate = (upper & 0x80000000) != 0;
            // Keep E and XGKICK in the interpreter for exact delay and IRQ state.
            if ((upper & 0x40000000) != 0 ||
                (!immediate && (lower & 0xFE0007FF) == 0x800006FC)) break;
            bool transfer = !immediate && (lower >> 25) is >= 0x20 and <= 0x2F;
            // Stop at the branch if its delay would exceed the budget
            // or is itself a branch. Otherwise include the delay pair
            // in both code validation and step accounting.
            if (branch && (transfer || length == budget)) break;
            length++;
            if (branch)
            {
                includesDelay = true;
                break;
            }
            branch = transfer;
        }
        if (length < MinimumPairs || length > budget) return null;
        if (block != null) (_variants[index] ??= new()).Add(block);
        block = Compile(pc, code[..length].ToArray(), includesDelay);
        BlocksGenerated++;
        return _blocks[index] = block;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetImmediate(uint value) => I = BitConverter.UInt32BitsToSingle(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearZero() => Vi[0] = 0;

    // Emit direct calls with constant operands. The host JIT can inline the
    // memory operations, fold register indices and eliminate unused mask paths.
    // Upper executes first, including when lower reads its result.
    private MicroBlock Compile(uint pc, ulong[] code, bool includesDelay)
    {
        var method = new DynamicMethod($"VU1_{pc:X4}", typeof(uint), [typeof(Vu1Unit)], typeof(Vu1Unit));
        var il = method.GetILGenerator();
        void Emit(Action<uint> operation, uint word)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, (int)word);
            il.Emit(OpCodes.Call, operation.Method);
        }
        bool first = true, branch = false;
        foreach (ulong pair in code)
        {
            uint lower = (uint)pair, upper = (uint)(pair >> 32);
            pc = (pc + 8) & 0x3FF8;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, ((Action)AdvanceMac).Method);
            int shared = SharedSource(upper, lower);
            if (shared != 0)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, (int)upper);
                il.Emit(OpCodes.Ldc_I4, (int)lower);
                il.Emit(OpCodes.Ldc_I4, shared);
                il.Emit(OpCodes.Call, ((Action<uint, uint, int>)ExecuteSharedPair).Method);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, ((Action)ClearZero).Method);
                first = false;
                continue;
            }
            if ((upper & 0x7FF) != 0x2FF && !EmitVector(il, upper)) Emit(ExecuteUpper, upper);
            // After the first pair VI0 can only change on an integer write
            // or an address increment. Unknown lower operations always reset it.
            bool clearZero = first;
            first = false;
            if ((upper & 0x80000000) != 0) Emit(SetImmediate, lower);
            else if (lower < 0x04000000) Emit(ExecuteQuad, lower);
            else if ((lower >> 25) is 4 or 5 or 8 or 9)
            {
                Emit(ExecuteInteger, lower);
                clearZero |= (lower & 0xF0000) == 0;
            }
            else if ((lower & 0xFE0007FE) == 0x8000037C)
            {
                Emit(ExecuteIncrement, lower);
                clearZero |= ((lower >> ((lower & 1) == 0 ? 11 : 16)) & 15) == 0;
            }
            else if ((lower >> 25) is >= 0x10 and <= 0x13 or 0x1C)
            {
                Emit(ExecuteClipFlags, lower);
                clearZero |= (lower >> 25) == 0x1C && (lower & 0xF0000) == 0;
            }
            else if ((lower >> 25) == 0x40 && (lower & 63) is 0x30 or 0x31 or 0x32 or 0x34 or 0x35)
            {
                Emit(ExecuteIntegerAlu, lower);
                clearZero = true;
            }
            else if (lower != 0x8000033C)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, (int)lower);
                il.Emit(OpCodes.Ldc_I4, (int)pc);
                bool transfer = (lower >> 25) is >= 0x20 and <= 0x2F;
                Func<uint, uint, uint> operation = transfer ? ExecuteBranch : ExecuteLower;
                il.Emit(OpCodes.Call, operation.Method);
                clearZero = true;
                if (transfer) branch = true;
                else il.Emit(OpCodes.Pop);
            }
            if (clearZero)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, ((Action)ClearZero).Method);
            }
        }
        // The target stays on the IL stack across the delay pair, even
        // if that pair changes the register used to compute it.
        if (!branch) il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Ret);
        return new MicroBlock(code, method.CreateDelegate<Func<Vu1Unit, uint>>(), includesDelay);
    }

    // Emit only the selected SIMD expression. Inlining the interpreter's
    // entire opcode switch exhausts the host inlining budget in long blocks.
    private bool EmitVector(ILGenerator il, uint upper)
    {
        int fs = (int)(upper >> 11) & 31, ft = (int)(upper >> 16) & 31;
        int fd = (int)(upper >> 6) & 31, mask = (int)(upper >> 21) & 15;
        int op = (int)upper & 63;
        bool acc = op >= 0x3C;
        if (acc) op = ((int)(upper >> 4) & 0x7C) | (op & 3);

        void Load(string field)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, typeof(Vu1Unit).GetField(field)!);
        }
        void Register(int index)
        {
            Load(nameof(Vf));
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem, typeof(Vec));
        }
        if (acc && op == 0x1F)
        {
            il.Emit(OpCodes.Ldarg_0);
            Register(fs);
            Register(ft);
            il.Emit(OpCodes.Call, ((Action<Vec, Vec>)Clip).Method);
            return true;
        }
        if (acc && op is >= 0x10 and <= 0x17)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, op);
            Register(fs);
            il.Emit(OpCodes.Ldc_I4, ft);
            il.Emit(OpCodes.Ldc_I4, mask);
            il.Emit(OpCodes.Call, ((Action<uint, Vec, int, uint>)ConvertVector).Method);
            return true;
        }
        if (acc && op is not (<= 15 or >= 0x18 and <= 0x1C or 0x1E or >= 0x20 and <= 0x2A or 0x2C or 0x2D)) return false;
        Func<Vec, Vec, Vec>? operation = op switch
        {
            <= 3 or 0x20 or 0x22 or 0x28 => Vector128.Add,
            <= 7 or 0x24 or 0x26 or 0x2C => Vector128.Subtract,
            <= 15 or >= 0x18 and <= 0x1C or 0x1E or 0x21 or 0x23 or 0x25 or 0x27 or 0x29 or 0x2A or 0x2D => Vector128.Multiply,
            >= 0x10 and <= 0x13 or 0x1D or 0x2B => Vector128.Max,
            >= 0x14 and <= 0x17 or 0x1F or 0x2F => Vector128.Min,
            _ => null
        };
        if (operation == null) return false;
        bool setsMac = op is not (>= 0x10 and <= 0x17 or 0x1D or 0x1F or 0x2B or 0x2F);
        if (!acc && !setsMac && fd == 0) return true;
        bool multiplyAdd = op is >= 8 and <= 11 or 0x21 or 0x23 or 0x29;
        il.Emit(OpCodes.Ldarg_0);
        if (!acc) il.Emit(OpCodes.Ldc_I4, fd);
        bool multiplySubtract = op is >= 12 and <= 15 or 0x25 or 0x27 or 0x2D;
        if (multiplyAdd || multiplySubtract) Load(nameof(Acc));
        Register(fs);
        if (op < 0x1C)
        {
            Register(ft);
            il.Emit(OpCodes.Ldc_I4, op & 3);
            il.Emit(OpCodes.Call, ((Func<Vec, int, float>)Vector128.GetElement).Method);
        }
        else if (op < 0x28) Load(op is 0x1C or 0x20 or 0x21 or 0x24 or 0x25 ? nameof(Q) : nameof(I));
        else Register(ft);
        if (op < 0x28) il.Emit(OpCodes.Call, ((Func<float, Vec>)Vector128.Create).Method);
        il.Emit(OpCodes.Call, operation.Method);
        if (multiplySubtract) il.Emit(OpCodes.Call, ((Func<Vec, Vec, Vec>)Vector128.Subtract).Method);
        if (multiplyAdd) il.Emit(OpCodes.Call, ((Func<Vec, Vec, Vec>)Vector128.Add).Method);
        il.Emit(OpCodes.Ldc_I4, mask);
        il.Emit(OpCodes.Call, acc ? ((Action<Vec, uint>)WriteAcc).Method :
            setsMac ? ((Action<int, Vec, uint>)WriteArithmetic).Method : ((Action<int, Vec, uint>)WriteVf).Method);
        return true;
    }
}
