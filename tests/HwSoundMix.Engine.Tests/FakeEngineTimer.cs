namespace HwSoundMix.Engine.Tests;

internal sealed class FakeEngineTimer : IEngineTimer
{
    public const long TicksPerSecond = 10_000_000;
    public const long TicksPerMs = 10_000;

    private readonly object sync = new();
    private long nowTicks;
    private long waitingTargetTicks = -1;
    private int waitEntryCount;
    private bool stopSignaled;
    private bool disposed;
    private int disposeCalls;
    private long queuedEarlyWakeupTicks;
    private bool ignoreStop;

    public long Frequency => TicksPerSecond;

    public bool FailOpen { get; set; }
    public int OpenErrorCode { get; set; } = unchecked((int)0x80070057);
    public bool IgnoreStop
    {
        set { lock (sync) ignoreStop = value; }
    }

    public Func<long, int, (bool Handled, TimerWaitResult Result, int ErrorCode)>? OnWaitUntil { get; set; }
    public Action<int>? OnWorkerWaitEntered { get; set; }
    public Action? OnDisposed { get; set; }

    public int DisposeCalls => Volatile.Read(ref disposeCalls);

    public int WaitEntryCount
    {
        get { lock (sync) return waitEntryCount; }
    }

    public bool TryOpen(out int errorCode)
    {
        if (FailOpen)
        {
            errorCode = OpenErrorCode;
            return false;
        }

        errorCode = 0;
        return true;
    }

    public long GetTimestamp()
    {
        lock (sync)
            return nowTicks;
    }

    public void QueueEarlyWakeupMs(double earlyMs)
    {
        lock (sync)
            queuedEarlyWakeupTicks = (long)Math.Round(earlyMs * TicksPerMs);
    }

    public void AdvanceMs(double ms) => AdvanceTicks((long)Math.Round(ms * TicksPerMs));

    public void AdvanceTicks(long deltaTicks)
    {
        lock (sync)
        {
            nowTicks += deltaTicks;
            Monitor.PulseAll(sync);
        }
    }

    public void SetTimeTicks(long ticks)
    {
        lock (sync)
        {
            nowTicks = ticks;
            Monitor.PulseAll(sync);
        }
    }

    public void ReleaseHang()
    {
        lock (sync)
        {
            ignoreStop = false;
            stopSignaled = true;
            Monitor.PulseAll(sync);
        }
    }

    public void WaitForWorkerWaiting(int minEntries, int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        lock (sync)
        {
            while (waitEntryCount < minEntries || waitingTargetTicks < 0)
            {
                if (stopSignaled || disposed)
                    return;

                int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 0)
                    throw new TimeoutException($"Timed out waiting for worker wait entry {minEntries} (current={waitEntryCount}, target={waitingTargetTicks}).");

                Monitor.Wait(sync, remaining);
            }
        }
    }

    public TimerWaitResult WaitUntil(long targetTicks, out int errorCode)
    {
        errorCode = 0;

        int entryIndex;
        lock (sync)
        {
            if (stopSignaled && !ignoreStop)
                return TimerWaitResult.StopRequested;

            if (nowTicks >= targetTicks)
                return TimerWaitResult.Ready;

            entryIndex = ++waitEntryCount;
            waitingTargetTicks = targetTicks;
            Monitor.PulseAll(sync);
        }

        OnWorkerWaitEntered?.Invoke(entryIndex);

        if (OnWaitUntil is not null)
        {
            var custom = OnWaitUntil(targetTicks, entryIndex);
            if (custom.Handled)
            {
                lock (sync)
                {
                    waitingTargetTicks = -1;
                    Monitor.PulseAll(sync);
                }

                errorCode = custom.ErrorCode;
                return custom.Result;
            }
        }

        lock (sync)
        {
            try
            {
                while (true)
                {
                    if (stopSignaled && !ignoreStop)
                        return TimerWaitResult.StopRequested;

                    if (nowTicks >= targetTicks)
                        return TimerWaitResult.Ready;

                    if (queuedEarlyWakeupTicks > 0)
                    {
                        long early = queuedEarlyWakeupTicks;
                        queuedEarlyWakeupTicks = 0;
                        long earlyTime = targetTicks - early;
                        if (earlyTime > nowTicks)
                            nowTicks = earlyTime;
                        return TimerWaitResult.Ready;
                    }

                    Monitor.Wait(sync);
                }
            }
            finally
            {
                waitingTargetTicks = -1;
                Monitor.PulseAll(sync);
            }
        }
    }

    public void WaitForStopSignaled(int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        lock (sync)
        {
            while (!stopSignaled)
            {
                int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 0)
                    throw new TimeoutException("Timed out waiting for stop signal.");

                Monitor.Wait(sync, remaining);
            }
        }
    }

    public void SignalStop()
    {
        lock (sync)
        {
            stopSignaled = true;
            Monitor.PulseAll(sync);
        }
    }

    public void Dispose()
    {
        bool first = false;
        lock (sync)
        {
            if (!disposed)
            {
                disposed = true;
                first = true;
                stopSignaled = true;
                Monitor.PulseAll(sync);
            }
        }

        if (first)
        {
            Interlocked.Increment(ref disposeCalls);
            OnDisposed?.Invoke();
        }
    }
}
