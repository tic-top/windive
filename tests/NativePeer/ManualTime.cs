sealed class ManualTime : TimeProvider
{
    readonly object gate = new();
    readonly List<ManualTimer> timers = [];
    long ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan elapsed)
    {
        long now = Interlocked.Add(ref ticks, elapsed.Ticks);
        ManualTimer[] due;
        lock (gate) due = timers.Where(timer => timer.Due <= now).ToArray();
        foreach (var timer in due) timer.Fire(now);
    }

    public bool Armed(TimeSpan delay)
    {
        lock (gate) return timers.Any(timer => timer.Due == Interlocked.Read(ref ticks) + delay.Ticks);
    }

    sealed class ManualTimer(ManualTime clock, TimerCallback callback, object? state) : ITimer
    {
        internal long Due = long.MaxValue;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException("Manual timers fire once.");
            lock (clock.gate)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.GetTimestamp() + dueTime.Ticks;
                if (!clock.timers.Contains(this)) clock.timers.Add(this);
            }
            return true;
        }

        internal void Fire(long now)
        {
            lock (clock.gate)
            {
                if (Due > now) return;
                Due = long.MaxValue;
            }
            callback(state);
        }

        public void Dispose()
        {
            lock (clock.gate) clock.timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
