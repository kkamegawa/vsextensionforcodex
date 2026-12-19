namespace Codex.VisualStudio.TestSupport;

// Drives approval deadlines synchronously in tests.
internal sealed class ApprovalTestTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
{
    private readonly List<ManualTimer> timers = [];
    private DateTimeOffset utcNow = initialUtcNow;

    public override DateTimeOffset GetUtcNow() => utcNow;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan duration)
    {
        utcNow += duration;
        foreach (ManualTimer timer in timers.ToArray())
        {
            timer.FireIfDue(utcNow);
        }
    }

    private sealed class ManualTimer(ApprovalTestTimeProvider clock, TimerCallback callback, object? state) : ITimer
    {
        private DateTimeOffset? due;
        private TimeSpan period;
        private bool disposed;

        public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
        {
            if (disposed)
            {
                return false;
            }

            due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
            period = newPeriod;
            return true;
        }

        public void FireIfDue(DateTimeOffset now)
        {
            if (disposed || due is not { } deadline || deadline > now)
            {
                return;
            }

            due = period > TimeSpan.Zero ? now + period : null;
            callback(state);
        }

        public void Dispose()
        {
            disposed = true;
            due = null;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
