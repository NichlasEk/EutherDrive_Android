namespace EutherEmotion.Core.Iop;

/// <summary>
/// PlayStation 2 SPU2 Sound Processor (0x1F90_0000 .. 0x1F90_07FF, 2 MB Sound RAM, 48 ADPCM voices).
/// Handles Core 0 / Core 1 registers, IOP DMA ch4/ch7 transfers, 48-voice PS-ADPCM decoding,
/// and 48 kHz stereo PCM mixing for EutherDrive.
/// </summary>
public sealed class IopSpu2
{
    public const int SoundRamSize = 2 * 1024 * 1024; // 2 MB
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int SamplesPerFrame = SampleRate / 60; // 800 stereo frames

    // Standard Sony PS1/PS2 ADPCM filter coefficients (scaled by 64)
    private static readonly int[] FilterPos = [0, 60, 115, 98, 122];
    private static readonly int[] FilterNeg = [0, 0, -52, -55, -60];

    private enum Phase { Attack, Decay, Sustain, Release }

    private struct Voice
    {
        public bool Active;
        public Phase Phase;
        public ushort Adsr1, Adsr2;
        public int Level, Counter;
        public bool EndAfterBlock;
        public uint StartAddr;   // byte address in 2 MB SPU2 RAM
        public uint LoopAddr;
        public uint CurAddr;
        public ushort Pitch;     // 4.12 fixed point (0x1000 = 48 kHz)
        public short VolL;
        public short VolR;
        public uint PitchCounter;
        public int SampleIndex;  // 0..27 within decoded 28-sample ADPCM block
        public int Prev1;
        public int Prev2;
        public short[] Decoded;
    }

    private readonly ushort[] _regs = new ushort[0x400];
    private readonly byte[] _ram = new byte[SoundRamSize];
    private readonly short[] _audioBuffer = new short[SamplesPerFrame * Channels];
    private readonly short[] _history = new short[SamplesPerFrame * Channels];
    private int _writePos;
    private int _cycles;
    private readonly Voice[] _voices = new Voice[48];

    private readonly uint[] _tsa = new uint[2];
    private readonly uint[] _attr = new uint[2];

    public Span<byte> SoundRam => _ram;

    public IopSpu2()
    {
        for (int i = 0; i < 48; i++)
            _voices[i].Decoded = new short[28];
    }

    public void Reset()
    {
        Array.Clear(_regs);
        Array.Clear(_ram);
        Array.Clear(_audioBuffer);
        Array.Clear(_history);
        _writePos = _cycles = 0;
        _tsa[0] = _tsa[1] = 0;
        _attr[0] = _attr[1] = 0;
        for (int i = 0; i < 48; i++)
        {
            var buf = _voices[i].Decoded;
            Array.Clear(buf);
            _voices[i] = new Voice { Decoded = buf };
        }
    }

    public ushort Read16(uint paddr)
    {
        uint off = (paddr - 0x1F90_0000u) & 0x7FEu;
        int core = off >= 0x400u ? 1 : 0;
        uint reg = off & 0x3FEu;

        if (reg < 0x180 && (reg & 15) == 10)
            return (ushort)_voices[core * 24 + (reg >> 4)].Level;

        if (reg == 0x344u) // STATX: bit 7 (0x0080) = 1 means DMA transfer ready!
            return (ushort)((_attr[core] & 0x3Fu) | 0x0080u);

        return _regs[off >> 1];
    }

    public void Write16(uint paddr, ushort value)
    {
        uint off = (paddr - 0x1F90_0000u) & 0x7FEu;
        int core = off >= 0x400u ? 1 : 0;
        uint reg = off & 0x3FEu;

        _regs[off >> 1] = value;

        // Per-voice parameters (0x000 .. 0x17E, 24 voices x 16 bytes)
        if (reg < 0x180u)
        {
            int vIdx = core * 24 + (int)(reg >> 4);
            ref var v = ref _voices[vIdx];
            switch (reg & 0xEu)
            {
                case 0x0: v.VolL = (short)(value << 1); break;
                case 0x2: v.VolR = (short)(value << 1); break;
                case 0x4: v.Pitch = value; break;
                case 0x6: v.Adsr1 = value; break;
                case 0x8: v.Adsr2 = value; break;
                case 0xA: v.Level = value & 0x7FFF; break;
            }
            return;
        }

        // Per-voice addresses (0x1C0 .. 0x2DE, 24 voices x 12 bytes)
        if (reg >= 0x1C0u && reg < 0x2E0u)
        {
            uint rel = reg - 0x1C0u;
            int vIdx = core * 24 + (int)(rel / 12u);
            ref var v = ref _voices[vIdx];
            switch (rel % 12u)
            {
                case 0: v.StartAddr = (v.StartAddr & 0x1_FFFEu) | (((uint)(value & 0xFu) << 17)); break;
                case 2: v.StartAddr = (v.StartAddr & 0x1E_0000u) | ((uint)value << 1); break;
                case 4: v.LoopAddr = (v.LoopAddr & 0x1_FFFEu) | (((uint)(value & 0xFu) << 17)); break;
                case 6: v.LoopAddr = (v.LoopAddr & 0x1E_0000u) | ((uint)value << 1); break;
            }
            return;
        }

        switch (reg)
        {
            case 0x19Au: // ATTR
                _attr[core] = value;
                break;
            case 0x1A0u: // KON0 (voices 0..15)
                KeyOn(core, value, 0, 16);
                break;
            case 0x1A2u: // KON1 (voices 16..23)
                KeyOn(core, value, 16, 8);
                break;
            case 0x1A4u: // KOFF0
                KeyOff(core, value, 0, 16);
                break;
            case 0x1A6u: // KOFF1
                KeyOff(core, value, 16, 8);
                break;
            case 0x1A8u: // TSAH
                _tsa[core] = (_tsa[core] & 0xFFFFu) | ((uint)(value & 0xFu) << 16);
                break;
            case 0x1AAu: // TSAL
                _tsa[core] = (_tsa[core] & 0xF0000u) | value;
                break;
            case 0x1ACu: // Manual DATA write
                WriteRamHalfword(_tsa[core], value);
                _tsa[core] = (_tsa[core] + 1u) & 0xFFFFFu;
                break;
        }
    }

    private void KeyOn(int core, ushort mask, int startVoice, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            ref var v = ref _voices[core * 24 + startVoice + i];
            v.Active = true;
            v.EndAfterBlock = false;
            v.Phase = Phase.Attack;
            v.Level = v.Counter = 0;
            v.CurAddr = v.StartAddr & (SoundRamSize - 16u);
            v.PitchCounter = 0;
            v.SampleIndex = 28; // Force decode of first block
            v.Prev1 = 0;
            v.Prev2 = 0;
        }
    }

    private void KeyOff(int core, ushort mask, int startVoice, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            ref var v = ref _voices[core * 24 + startVoice + i];
            if (v.Active && v.Phase != Phase.Release)
            {
                v.Phase = Phase.Release;
                v.Counter = 0;
            }
        }
    }

    private static void TickEnvelope(ref Voice v)
    {
        int shift, step;
        bool exponential;
        switch (v.Phase)
        {
            case Phase.Attack:
                shift = (v.Adsr1 >> 10) & 31;
                step = 7 - ((v.Adsr1 >> 8) & 3);
                exponential = (v.Adsr1 & 0x8000) != 0;
                break;
            case Phase.Decay:
                shift = (v.Adsr1 >> 4) & 15;
                step = -8;
                exponential = true;
                break;
            case Phase.Sustain:
                shift = (v.Adsr2 >> 8) & 31;
                step = 7 - ((v.Adsr2 >> 6) & 3);
                if ((v.Adsr2 & 0x4000) != 0) step = ~step;
                exponential = (v.Adsr2 & 0x8000) != 0;
                break;
            default:
                shift = v.Adsr2 & 31;
                step = -8;
                exponential = (v.Adsr2 & 32) != 0;
                break;
        }

        int interval = 1 << Math.Max(0, shift - 11);
        step <<= Math.Max(0, 11 - shift);
        if (exponential)
        {
            if (step < 0) step = (step * v.Level) >> 15;
            else if (v.Level > 0x6000) interval *= 4;
        }
        if (++v.Counter < interval) return;
        v.Counter = 0;
        v.Level = Math.Clamp(v.Level + step, 0, 0x7FFF);
        if (v.Phase == Phase.Attack && v.Level == 0x7FFF)
            v.Phase = Phase.Decay;
        else if (v.Phase == Phase.Decay && v.Level <= ((v.Adsr1 & 15) + 1) * 2048)
            v.Phase = Phase.Sustain;
        else if (v.Phase == Phase.Release && v.Level == 0)
            v.Active = false;
    }

    // Advance independently of display and host audio requests. A guest may
    // poll ENVX between frames while waiting for a newly keyed voice.
    public void AdvanceCycles(int cycles)
    {
        const int cyclesPerSample = (int)(Scheduler.EventScheduler.EeClockHz / SampleRate);
        _cycles += cycles;
        while (_cycles >= cyclesPerSample)
        {
            _cycles -= cyclesPerSample;
            MixSample();
        }
    }

    public void GenerateFrame()
    {
        for (int i = 0; i < SamplesPerFrame; i++) MixSample();
    }

    private void MixSample()
    {
        int mixL = 0, mixR = 0;
        foreach (ref var v in _voices.AsSpan())
        {
            if (!v.Active) continue;
            if (v.SampleIndex >= 28)
            {
                if (v.EndAfterBlock)
                {
                    v.Active = false;
                    v.Level = 0;
                    continue;
                }
                DecodeNextAdpcmBlock(ref v);
            }
            TickEnvelope(ref v);
            int sample = (v.Decoded[v.SampleIndex] * v.Level) >> 15;
            mixL += (sample * v.VolL) >> 15;
            mixR += (sample * v.VolR) >> 15;

            v.PitchCounter += Math.Min((uint)v.Pitch, 0x4000u);
            v.SampleIndex += (int)(v.PitchCounter >> 12);
            v.PitchCounter &= 0xFFF;
        }

        _history[_writePos++] = (short)Math.Clamp(mixL, short.MinValue, short.MaxValue);
        _history[_writePos++] = (short)Math.Clamp(mixR, short.MinValue, short.MaxValue);
        if (_writePos == _history.Length) _writePos = 0;
    }

    private void DecodeNextAdpcmBlock(ref Voice v)
    {
        uint addr = v.CurAddr & (SoundRamSize - 16u);
        byte header = _ram[addr];
        byte flags = _ram[addr + 1];

        int shift = header & 0x0F;
        if (shift > 12) shift = 9;
        int filter = (header >> 4) & 0x07;
        if (filter > 4) filter = 0;

        int f0 = FilterPos[filter];
        int f1 = FilterNeg[filter];

        if ((flags & 4) != 0) // Loop start flag
            v.LoopAddr = addr;

        int outIdx = 0;
        for (int b = 2; b < 16; b++)
        {
            byte data = _ram[addr + (uint)b];
            for (int nib = 0; nib < 2; nib++)
            {
                int raw = nib == 0 ? (data & 0x0F) : (data >> 4);
                if (raw >= 8) raw -= 16; // 4-bit sign extend

                int sample = (raw << 12) >> shift;
                sample += (v.Prev1 * f0 + v.Prev2 * f1 + 32) >> 6;
                sample = Math.Clamp(sample, short.MinValue, short.MaxValue);

                v.Prev2 = v.Prev1;
                v.Prev1 = sample;
                v.Decoded[outIdx++] = (short)sample;
            }
        }

        v.SampleIndex -= 28;
        v.CurAddr = (addr + 16u) & (SoundRamSize - 16u);

        if ((flags & 1) != 0) // Loop end flag
        {
            if ((flags & 2) != 0) // Repeat
                v.CurAddr = v.LoopAddr & (SoundRamSize - 16u);
            else
                v.EndAfterBlock = true;
        }
    }

    public void DmaWriteFromIop(int core, ReadOnlySpan<byte> data)
    {
        uint addr = (_tsa[core] * 2u) & (SoundRamSize - 2u);
        for (int i = 0; i < data.Length; i++)
            _ram[(addr + (uint)i) & (SoundRamSize - 1u)] = data[i];
        _tsa[core] = ((addr + (uint)data.Length) >> 1) & 0xFFFFFu;
    }

    public void DmaReadToIop(int core, Span<byte> dest)
    {
        uint addr = (_tsa[core] * 2u) & (SoundRamSize - 2u);
        for (int i = 0; i < dest.Length; i++)
            dest[i] = _ram[(addr + (uint)i) & (SoundRamSize - 1u)];
        _tsa[core] = ((addr + (uint)dest.Length) >> 1) & 0xFFFFFu;
    }

    private void WriteRamHalfword(uint halfwordAddr, ushort value)
    {
        uint byteAddr = (halfwordAddr * 2u) & (SoundRamSize - 2u);
        _ram[byteAddr] = (byte)value;
        _ram[byteAddr + 1] = (byte)(value >> 8);
    }

    public ReadOnlySpan<short> GetAudioBuffer(out int sampleRate, out int channels)
    {
        sampleRate = SampleRate;
        channels = Channels;
        _history.AsSpan(_writePos).CopyTo(_audioBuffer);
        _history.AsSpan(0, _writePos).CopyTo(_audioBuffer.AsSpan(_history.Length - _writePos));
        return _audioBuffer;
    }
}
