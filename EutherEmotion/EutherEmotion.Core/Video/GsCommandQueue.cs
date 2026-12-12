using System.Runtime.ExceptionServices;

namespace EutherEmotion.Core.Video;

// One emulation thread produces commands, one renderer owns the drawing state.
// The producer never reuses a batch until its last command has been applied.
internal sealed class GsCommandQueue : IDisposable
{
    private sealed class Batch
    {
        public readonly (byte Register, ulong Value)[] Commands = new (byte, ulong)[2048];
        public int Count;
        public bool Finish;
    }

    private readonly Batch[] _ring = [new(), new(), new(), new(), new(), new(), new(), new()];
    private readonly Thread _worker;
    private readonly Action<byte, ulong> _draw;
    private readonly Action _finishBatch;
    private Batch _current;
    private int _read, _write, _pending;
    private bool _stop, _needsFinish;
    private ExceptionDispatchInfo? _fault;

    public GsCommandQueue(Action<byte, ulong> draw, Action finishBatch)
    {
        _draw = draw;
        _finishBatch = finishBatch;
        _current = _ring[0];
        _worker = new Thread(Render) { IsBackground = true, Name = "PS2 Software GS" };
        _worker.Start();
    }

    public void Add(byte register, ulong value)
    {
        var batch = _current;
        batch.Commands[batch.Count++] = (register, value);
        if (batch.Count == batch.Commands.Length) Publish(finish: false);
    }

    // A full transport block need not terminate a draw. Explicit publication
    // (VBlank or Flush) must finish even when the last block was exactly full.
    public void Publish(bool finish = true)
    {
        if (_current.Count == 0 && !_needsFinish) return;
        _current.Finish = finish;
        _needsFinish = !finish;
        lock (_ring)
        {
            _fault?.Throw();
            _write = (_write + 1) % _ring.Length;
            _pending++;
            Monitor.Pulse(_ring);
            WaitUntilBelow(_ring.Length);
            _current = _ring[_write];
        }
    }

    public void Flush()
    {
        Publish();
        lock (_ring) WaitUntilBelow(1);
    }

    private void WaitUntilBelow(int limit)
    {
        while (_pending >= limit)
        {
            _fault?.Throw();
            Monitor.Wait(_ring);
        }
    }

    private void Render()
    {
        try
        {
            while (true)
            {
                Batch batch;
                lock (_ring)
                {
                    while (_pending == 0 && !_stop) Monitor.Wait(_ring);
                    if (_stop) return;
                    batch = _ring[_read];
                }

                for (int i = 0; i < batch.Count; i++)
                {
                    var (reg, value) = batch.Commands[i];
                    _draw(reg, value);
                }
                if (batch.Finish) _finishBatch();

                lock (_ring)
                {
                    batch.Count = 0;
                    _read = (_read + 1) % _ring.Length;
                    _pending--;
                    Monitor.Pulse(_ring);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_ring)
            {
                _fault = ExceptionDispatchInfo.Capture(ex);
                Monitor.PulseAll(_ring);
            }
        }
    }

    public void Dispose()
    {
        try { Flush(); }
        finally
        {
            lock (_ring)
            {
                _stop = true;
                Monitor.Pulse(_ring);
            }
            _worker.Join();
        }
    }
}
