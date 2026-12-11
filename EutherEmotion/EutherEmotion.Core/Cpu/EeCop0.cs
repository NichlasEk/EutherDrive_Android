namespace EutherEmotion.Core.Cpu;

public static class Cop0Reg
{
    public const int Index = 0;
    public const int Random = 1;
    public const int EntryLo0 = 2;
    public const int EntryLo1 = 3;
    public const int Context = 4;
    public const int PageMask = 5;
    public const int Wired = 6;
    public const int BadVAddr = 8;
    public const int Count = 9;
    public const int EntryHi = 10;
    public const int Compare = 11;
    public const int Status = 12;
    public const int Cause = 13;
    public const int Epc = 14;
    public const int PrId = 15;
    public const int Config = 16;
    public const int BadPAddr = 23;
    public const int Debug = 24;
    public const int Perf = 25;
    public const int TagLo = 28;
    public const int TagHi = 29;
    public const int ErrorEpc = 30;
}

public enum EeExceptionCode : uint
{
    Interrupt = 0,
    TlbModified = 1,
    TlbLoad = 2,
    TlbStore = 3,
    AddressErrorLoad = 4,
    AddressErrorStore = 5,
    BusErrorFetch = 6,
    BusErrorData = 7,
    Syscall = 8,
    Break = 9,
    ReservedInstruction = 10,
    CoprocessorUnusable = 11,
    Overflow = 12,
    Trap = 13
}

public struct TlbEntry
{
    public uint PageMask;
    public uint EntryHi;
    public uint EntryLo0;
    public uint EntryLo1;
    public bool Global;
    public bool Scratchpad;
}
