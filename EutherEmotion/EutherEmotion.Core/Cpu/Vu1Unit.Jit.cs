using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace EutherEmotion.Core.Cpu;

public sealed unsafe partial class Vu1Unit
{
    private const int MinimumPairs = 4;
    private const int MaxPairs = 32;
    private const int Warmup = 128;
    private const int GenerationLimit = 1024;
    private sealed record MicroBlock(ulong[] Code, Func<Vu1Unit, uint> Run);
    private readonly MicroBlock?[] _blocks = new MicroBlock[2048];
    private readonly byte[] _hits = new byte[2048];

    public bool UseJit { get; set; } = true;
    public long CompiledPairs { get; private set; }
    public int BlocksGenerated { get; private set; }

    private void ResetCompiler()
    {
        Array.Clear(_blocks);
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
            if (block.Code.Length > budget) return null;
            if (code[..block.Code.Length].SequenceEqual(block.Code)) return block;
            _blocks[index] = null;
        }
        if (BlocksGenerated >= GenerationLimit || ++_hits[index] < Warmup) return null;
        _hits[index] = 0;

        int length = 0;
        foreach (ulong pair in code)
        {
            uint lower = (uint)pair, upper = (uint)(pair >> 32);
            bool immediate = (upper & 0x80000000) != 0;
            // Keep E and XGKICK in the interpreter for exact delay and IRQ state.
            if ((upper & 0x40000000) != 0 ||
                (!immediate && (lower & 0xFE0007FF) == 0x800006FC)) break;
            length++;
            if (!immediate && (lower >> 25) is >= 0x20 and <= 0x2F) break;
        }
        if (length < MinimumPairs || length > budget) return null;
        block = Compile(pc, code[..length].ToArray());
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
    private MicroBlock Compile(uint pc, ulong[] code)
    {
        var method = new DynamicMethod($"VU1_{pc:X4}", typeof(uint), [typeof(Vu1Unit)], typeof(Vu1Unit));
        var il = method.GetILGenerator();
        void Emit(Action<uint> operation, uint word)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, (int)word);
            il.Emit(OpCodes.Call, operation.Method);
        }
        bool branch = false;
        foreach (ulong pair in code)
        {
            uint lower = (uint)pair, upper = (uint)(pair >> 32);
            pc = (pc + 8) & 0x3FF8;
            if ((upper & 0x7FF) != 0x2FF) Emit(ExecuteUpper, upper);
            if ((upper & 0x80000000) != 0) Emit(SetImmediate, lower);
            else if (lower < 0x04000000) Emit(ExecuteQuad, lower);
            else if ((lower & 0xFE0007FE) == 0x8000037C) Emit(ExecuteIncrement, lower);
            else if (lower != 0x8000033C)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, (int)lower);
                il.Emit(OpCodes.Ldc_I4, (int)pc);
                il.Emit(OpCodes.Call, ((Func<uint, uint, uint>)ExecuteLower).Method);
                branch = (lower >> 25) is >= 0x20 and <= 0x2F;
                if (!branch) il.Emit(OpCodes.Pop);
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, ((Action)ClearZero).Method);
        }
        // A final branch leaves its target on the stack. Its delay pair
        // is dispatched by the caller with the remaining step budget.
        if (!branch) il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Ret);
        return new MicroBlock(code, method.CreateDelegate<Func<Vu1Unit, uint>>());
    }
}
