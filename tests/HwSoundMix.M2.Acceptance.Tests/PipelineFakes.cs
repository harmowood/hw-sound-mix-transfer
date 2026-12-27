using System.Runtime.InteropServices;
using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;

namespace HwSoundMix.M2.Acceptance.Tests;

// Wait に戻った時点で、直前のパケットまたはブロックの処理が終わっている。
// 実時間の上限はデッドロック検出用。音声の時刻には使わない。
internal sealed class Input : ICaptureStream, IDisposable
{
    private readonly AutoResetEvent ready = new(false);
    private readonly AutoResetEvent command = new(false);
    private readonly WaitHandle[] signals;
    private readonly float[] stereo = new float[2 * MixFormat.BlockFrames];
    private bool pending;
    private bool lost;
    public AudioCapture Capture { get; }
    public long Allocated { get; private set; }

    public Input()
    {
        signals = [command, command];
        Capture = new AudioCapture(() => this);
        StartCapture();
    }

    public void StartCapture()
    {
        lost = false;
        Capture.Start();
        AwaitReady();
        Assert.AreEqual(CaptureState.Running, Capture.Status.State);
    }

    public void Send(float[] block)
    {
        for (int i = 0; i < block.Length; i++)
            stereo[2 * i] = stereo[2 * i + 1] = block[i];
        pending = true;
        command.Set();
        AwaitReady();
    }

    public void Lose()
    {
        lost = true;
        command.Set();
        AwaitReady();
        Assert.AreEqual(CaptureState.Lost, Capture.Status.State);
    }

    private void AwaitReady() => Assert.IsTrue(ready.WaitOne(5000), "取得が応答しません");

    public StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout)
    {
        signals[0] = stopSignal;
        return default;
    }

    public CaptureWaitResult Wait(WaitHandle stopSignal, TimeSpan timeout, out StreamError error)
    {
        error = default;
        Allocated = GC.GetAllocatedBytesForCurrentThread();
        ready.Set();
        if (WaitHandle.WaitAny(signals) == 0)
            return CaptureWaitResult.StopRequested;
        return lost ? CaptureWaitResult.ProcessExited : CaptureWaitResult.DataReady;
    }

    public PacketResult GetPacket(out CapturePacket packet, out StreamError error)
    {
        error = default;
        packet = new CapturePacket(MemoryMarshal.AsBytes(stereo.AsSpan()), MixFormat.BlockFrames, false, false);
        if (!pending) return PacketResult.Empty;
        pending = false;
        return PacketResult.Packet;
    }

    public StreamError Start() => default;
    public StreamError ReleasePacket(int frames) => default;
    public TimeoutProbeResult ProbeOnTimeout(out StreamError error) => throw new NotSupportedException();
    public void Close()
    {
        if (lost) ready.Set();
    }

    public void Dispose()
    {
        Capture.Dispose();
        command.Dispose();
        ready.Dispose();
    }
}

internal sealed class Clock : IEngineTimer
{
    private readonly AutoResetEvent idle = new(false);
    private readonly AutoResetEvent advance = new(false);
    private long now;
    private volatile bool stopping;
    public long Frequency => 1000;
    public long GetTimestamp() => now;
    public long Allocated { get; private set; }
    public Action? OnStop { get; set; }

    public bool TryOpen(out int errorCode)
    {
        errorCode = 0;
        return true;
    }

    public void AwaitIdle() => Assert.IsTrue(idle.WaitOne(5000), "合成が応答しません");

    public void Step(int milliseconds = 10)
    {
        now += milliseconds;
        advance.Set();
        AwaitIdle();
    }

    public TimerWaitResult WaitUntil(long targetTicks, out int errorCode)
    {
        errorCode = 0;
        Allocated = GC.GetAllocatedBytesForCurrentThread();
        idle.Set();
        advance.WaitOne();
        return stopping ? TimerWaitResult.StopRequested : TimerWaitResult.Ready;
    }

    public void SignalStop()
    {
        stopping = true;
        OnStop?.Invoke();
        advance.Set();
    }

    public void Dispose()
    {
        idle.Dispose();
        advance.Dispose();
    }
}
