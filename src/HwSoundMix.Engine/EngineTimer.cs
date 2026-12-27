using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HwSoundMix.Engine;

internal enum TimerWaitResult { Ready, StopRequested, Failed }

internal interface IEngineTimer : IDisposable
{
    long Frequency { get; }
    long GetTimestamp();
    bool TryOpen(out int errorCode);
    TimerWaitResult WaitUntil(long targetTicks, out int errorCode);
    void SignalStop();
}

internal sealed unsafe class WindowsEngineTimer : IEngineTimer
{
    private readonly Lock handleLock = new();
    private nint stopEvent;
    private nint timerHandle;
    private bool stopSignaled;
    private bool disposed;

    public long Frequency => Stopwatch.Frequency;

    public long GetTimestamp() => Stopwatch.GetTimestamp();

    public bool TryOpen(out int errorCode)
    {
        nint ev = Win32Native.CreateEventW(0, 1, 0, null);
        if (ev == 0)
        {
            errorCode = Marshal.GetHRForLastWin32Error();
            return false;
        }

        nint timer = Win32Native.CreateWaitableTimerExW(
            0,
            null,
            Win32Native.CreateWaitableTimerHighResolution,
            Win32Native.Synchronize | Win32Native.TimerModifyState);

        if (timer == 0)
        {
            errorCode = Marshal.GetHRForLastWin32Error();
            Win32Native.CloseHandle(ev);
            return false;
        }

        stopEvent = ev;
        timerHandle = timer;
        errorCode = 0;
        return true;
    }

    public TimerWaitResult WaitUntil(long targetTicks, out int errorCode)
    {
        errorCode = 0;
        if (Volatile.Read(ref stopSignaled))
            return TimerWaitResult.StopRequested;

        long now = Stopwatch.GetTimestamp();
        if (now >= targetTicks)
            return TimerWaitResult.Ready;

        long remainingTicks = targetTicks - now;
        long hns = (long)(((Int128)remainingTicks * 10_000_000) / Frequency);
        if (hns <= 0)
            hns = 1;

        long dueTime = -hns;
        if (!Win32Native.SetWaitableTimerEx(timerHandle, ref dueTime, 0, 0, 0, 0, 0))
        {
            errorCode = Marshal.GetHRForLastWin32Error();
            return TimerWaitResult.Failed;
        }

        nint* handles = stackalloc nint[2];
        handles[0] = stopEvent;
        handles[1] = timerHandle;

        uint wait = Win32Native.WaitForMultipleObjects(2, handles, 0, Win32Native.Infinite);
        if (wait == Win32Native.WaitObject0)
            return TimerWaitResult.StopRequested;
        if (wait == Win32Native.WaitObject0 + 1)
            return Volatile.Read(ref stopSignaled) ? TimerWaitResult.StopRequested : TimerWaitResult.Ready;

        errorCode = Marshal.GetHRForLastWin32Error();
        return TimerWaitResult.Failed;
    }

    public void SignalStop()
    {
        Volatile.Write(ref stopSignaled, true);
        lock (handleLock)
        {
            if (!disposed && stopEvent != 0)
                Win32Native.SetEvent(stopEvent);
        }
    }

    public void Dispose()
    {
        nint ev;
        nint timer;
        lock (handleLock)
        {
            if (disposed)
                return;

            disposed = true;
            ev = stopEvent;
            timer = timerHandle;
            stopEvent = 0;
            timerHandle = 0;
        }

        if (timer != 0)
            Win32Native.CloseHandle(timer);
        if (ev != 0)
            Win32Native.CloseHandle(ev);
    }
}

internal sealed class PortableEngineTimer : IEngineTimer
{
    private readonly Lock stateLock = new();
    private readonly ManualResetEventSlim stopEvent = new(false);
    private bool disposed;

    public long Frequency => Stopwatch.Frequency;

    public long GetTimestamp() => Stopwatch.GetTimestamp();

    public bool TryOpen(out int errorCode)
    {
        errorCode = 0;
        return true;
    }

    public TimerWaitResult WaitUntil(long targetTicks, out int errorCode)
    {
        errorCode = 0;
        if (stopEvent.IsSet)
            return TimerWaitResult.StopRequested;

        long now = Stopwatch.GetTimestamp();
        if (now >= targetTicks)
            return TimerWaitResult.Ready;

        long remainingMs = (long)(((Int128)(targetTicks - now) * 1000) / Frequency);
        int waitMs = remainingMs <= 0 ? 1 : (int)Math.Min(remainingMs, int.MaxValue - 1);
        return stopEvent.Wait(waitMs) ? TimerWaitResult.StopRequested : TimerWaitResult.Ready;
    }

    public void SignalStop()
    {
        lock (stateLock)
        {
            if (!disposed)
                stopEvent.Set();
        }
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (disposed)
                return;

            disposed = true;
        }

        stopEvent.Dispose();
    }
}
