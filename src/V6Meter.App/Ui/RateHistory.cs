namespace V6Meter.App.Ui;

// Maintained by the tray even when the window has never been opened.
internal sealed class RateHistory
{
    public const int Length = 60;
    private readonly long[] _down = new long[Length];
    private long? _lastSecond;

    public long this[int index] => _down[index];
    public long Down => _down[^1];
    public long Up { get; private set; }
    public long Peak { get; private set; }
    public bool Changed { get; private set; }

    public void Push(long second, long down, long up)
    {
        int advance = _lastSecond is long last && second >= last
            ? (int)Math.Min(Length, second - last) : Length;
        _lastSecond = second;
        Changed = Peak != 0 || down != 0 || up != Up;
        if (advance > 0)
        {
            Array.Copy(_down, advance, _down, 0, Length - advance);
            if (advance > 1) Array.Clear(_down, Length - advance, advance - 1);
        }
        _down[^1] = down;
        Up = up;
        Peak = _down.Max();
    }
}
