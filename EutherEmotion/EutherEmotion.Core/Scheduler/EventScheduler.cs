namespace EutherEmotion.Core.Scheduler;

public enum ScheduledEventKind : byte
{
    None = 0,
    VBlankStart,
    VBlankEnd,
    HBlank,
    EeTimer0,
    EeTimer1,
    EeTimer2,
    EeTimer3,
    DmacTransfer,
    IopSync,
    Custom
}

/// <summary>
/// Allocation-free cycle-based event scheduler driven by the EE master clock (294.912 MHz).
/// Keeps events in a small sorted array for minimal overhead in hot loops.
/// </summary>
public sealed class EventScheduler
{
    public const long EeClockHz = 294_912_000;
    public const long CyclesPerFrameNtsc = EeClockHz / 60; // ~4,915,200 cycles

    private const int MaxEvents = 64;

    private struct ScheduledEvent
    {
        public long TargetCycle;
        public ScheduledEventKind Kind;
        public int Tag;
        public Action<long, int>? Callback;
    }

    private readonly ScheduledEvent[] _events = new ScheduledEvent[MaxEvents];
    private int _count;

    public long CurrentCycle { get; private set; }

    public void Reset()
    {
        CurrentCycle = 0;
        _count = 0;
        Array.Clear(_events);
    }

    public void Advance(long cycles)
    {
        CurrentCycle += cycles;
    }

    public long NextEventCycle => _count > 0 ? _events[0].TargetCycle : long.MaxValue;

    public long CyclesUntilNextEvent()
    {
        if (_count == 0)
            return long.MaxValue;

        long delta = _events[0].TargetCycle - CurrentCycle;
        return delta > 0 ? delta : 0;
    }

    public void ScheduleRelative(long delayCycles, ScheduledEventKind kind, Action<long, int> callback, int tag = 0)
    {
        ScheduleAt(CurrentCycle + Math.Max(1, delayCycles), kind, callback, tag);
    }

    public void ScheduleAt(long targetCycle, ScheduledEventKind kind, Action<long, int> callback, int tag = 0)
    {
        if (_count >= MaxEvents)
            throw new InvalidOperationException($"EventScheduler capacity ({MaxEvents}) exceeded.");

        int insertAt = _count;
        while (insertAt > 0 && _events[insertAt - 1].TargetCycle > targetCycle)
        {
            _events[insertAt] = _events[insertAt - 1];
            insertAt--;
        }

        _events[insertAt] = new ScheduledEvent
        {
            TargetCycle = targetCycle,
            Kind = kind,
            Tag = tag,
            Callback = callback
        };
        _count++;
    }

    public void Cancel(ScheduledEventKind kind, int tag = -1)
    {
        int write = 0;
        for (int read = 0; read < _count; read++)
        {
            ref readonly var ev = ref _events[read];
            bool match = ev.Kind == kind && (tag < 0 || ev.Tag == tag);
            if (!match)
            {
                if (write != read)
                    _events[write] = ev;
                write++;
            }
        }
        _count = write;
    }

    public int DispatchDueEvents()
    {
        int dispatched = 0;
        while (_count > 0 && _events[0].TargetCycle <= CurrentCycle)
        {
            var ev = _events[0];
            _count--;
            if (_count > 0)
                Array.Copy(_events, 1, _events, 0, _count);

            ev.Callback?.Invoke(CurrentCycle - ev.TargetCycle, ev.Tag);
            dispatched++;
        }
        return dispatched;
    }
}
