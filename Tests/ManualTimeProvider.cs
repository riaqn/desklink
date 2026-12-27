// Lease tests move monotonic time independently of the wall clock and can
// deliberately delay timer delivery to exercise admission at the deadline.
sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock sync = new();
    private readonly HashSet<ManualTimer> timers = [];
    private long now;
    public TaskCompletionSource? TimerCreated;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref now);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        TimerCreated?.TrySetResult();
        return timer;
    }

    public void Advance(TimeSpan elapsed, bool fire = true)
    {
        ManualTimer[] due;
        lock (sync)
        {
            Interlocked.Add(ref now, elapsed.Ticks);
            if (!fire) return;
            due = timers.Where(t => t.Deadline <= now).ToArray();
            foreach (var timer in due) timer.Reschedule();
        }
        // Callbacks can take the gate lock, which may also be held by an
        // HTTP thread resetting or disposing a timer.
        foreach (var timer in due) timer.Fire();
    }

    private sealed class ManualTimer(ManualTimeProvider clock, TimerCallback callback, object? state) : ITimer
    {
        private bool disposed;
        private TimeSpan interval;
        public long Deadline { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.sync)
            {
                if (disposed) return false;
                // Match the maximum single due time on TimeProvider.System.
                if (dueTime.TotalMilliseconds > uint.MaxValue - 1d)
                    throw new ArgumentOutOfRangeException(nameof(dueTime));
                interval = period;
                if (dueTime == Timeout.InfiniteTimeSpan) clock.timers.Remove(this);
                else
                {
                    Deadline = clock.now + dueTime.Ticks;
                    clock.timers.Add(this);
                }
                return true;
            }
        }
        public void Reschedule()
        {
            if (interval > TimeSpan.Zero) Deadline = clock.now + interval.Ticks;
            else clock.timers.Remove(this);
        }
        public void Fire() => callback(state);
        public void Dispose()
        {
            lock (clock.sync)
            {
                disposed = true;
                clock.timers.Remove(this);
            }
        }
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
