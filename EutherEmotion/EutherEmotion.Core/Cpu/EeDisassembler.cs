namespace EutherEmotion.Core.Cpu;

/// <summary>
/// Lightweight R5900 disassembler for debugging and trace logging.
/// </summary>
public static class EeDisassembler
{
    private static readonly string[] RegNames =
    [
        "zero", "at", "v0", "v1", "a0", "a1", "a2", "a3",
        "t0",   "t1", "t2", "t3", "t4", "t5", "t6", "t7",
        "s0",   "s1", "s2", "s3", "s4", "s5", "s6", "s7",
        "t8",   "t9", "k0", "k1", "gp", "sp", "fp", "ra"
    ];

    public static string Disassemble(uint pc, uint instr)
    {
        if (instr == 0) return "nop";

        uint op = instr >> 26;
        int rs = (int)((instr >> 21) & 0x1F);
        int rt = (int)((instr >> 16) & 0x1F);
        int rd = (int)((instr >> 11) & 0x1F);
        int sa = (int)((instr >> 6) & 0x1F);
        uint fn = instr & 0x3F;
        short simm = (short)(instr & 0xFFFF);
        uint uimm = instr & 0xFFFF;
        uint bTarget = (uint)(pc + 4 + (simm << 2));
        uint jTarget = ((pc + 4) & 0xF000_0000u) | ((instr & 0x03FF_FFFFu) << 2);

        return op switch
        {
            0x00 => fn switch
            {
                0x00 => $"sll ${RegNames[rd]}, ${RegNames[rt]}, {sa}",
                0x02 => $"srl ${RegNames[rd]}, ${RegNames[rt]}, {sa}",
                0x03 => $"sra ${RegNames[rd]}, ${RegNames[rt]}, {sa}",
                0x08 => $"jr ${RegNames[rs]}",
                0x09 => $"jalr ${RegNames[rd]}, ${RegNames[rs]}",
                0x0C => "syscall",
                0x0D => "break",
                0x10 => $"mfhi ${RegNames[rd]}",
                0x12 => $"mflo ${RegNames[rd]}",
                0x18 => $"mult ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x20 => $"add ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x21 => $"addu ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x23 => $"subu ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x24 => $"and ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x25 => $"or ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x26 => $"xor ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x2A => $"slt ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                0x2D => $"daddu ${RegNames[rd]}, ${RegNames[rs]}, ${RegNames[rt]}",
                _ => $"special(0x{fn:X2}) 0x{instr:X8}"
            },
            0x02 => $"j 0x{jTarget:X8}",
            0x03 => $"jal 0x{jTarget:X8}",
            0x04 => $"beq ${RegNames[rs]}, ${RegNames[rt]}, 0x{bTarget:X8}",
            0x05 => $"bne ${RegNames[rs]}, ${RegNames[rt]}, 0x{bTarget:X8}",
            0x08 => $"addi ${RegNames[rt]}, ${RegNames[rs]}, {simm}",
            0x09 => $"addiu ${RegNames[rt]}, ${RegNames[rs]}, {simm}",
            0x0C => $"andi ${RegNames[rt]}, ${RegNames[rs]}, 0x{uimm:X4}",
            0x0D => $"ori ${RegNames[rt]}, ${RegNames[rs]}, 0x{uimm:X4}",
            0x0F => $"lui ${RegNames[rt]}, 0x{uimm:X4}",
            0x10 => $"cop0 rs={rs} rt=${RegNames[rt]} rd={rd} fn=0x{fn:X2}",
            0x11 => $"cop1 rs={rs} ft=$f{rt} fs=$f{rd} fd=$f{sa} fn=0x{fn:X2}",
            0x1C => $"mmi fn=0x{fn:X2} rd=${RegNames[rd]}, rs=${RegNames[rs]}, rt=${RegNames[rt]}",
            0x1E => $"lq ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            0x1F => $"sq ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            0x20 => $"lb ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            0x23 => $"lw ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            0x28 => $"sb ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            0x2B => $"sw ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            0x37 => $"ld ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            0x3F => $"sd ${RegNames[rt]}, {simm}(${RegNames[rs]})",
            _ => $"op(0x{op:X2}) 0x{instr:X8}"
        };
    }
}
