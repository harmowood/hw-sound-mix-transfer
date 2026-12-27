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

    private StreamError waitError;
    public int FactoryCalls { get; private set; }
    public int Opens { get; private set; }
    public int Closes { get; private set; }
    public Action? OnClose { get; set; }

    public Input(bool start = true)
    {
        signals = [command, command];
        Capture = new AudioCapture(() =>
        {
            FactoryCalls++;
            return this;
        });
        if (start) StartCapture();
    }

    public void StartCapture()
    {
        lost = false;
        waitError = default;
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

    public void FailWait(int hr)
    {
        waitError = StreamError.FromHResult(hr);
        command.Set();
        AwaitReady();
    }

    private void AwaitReady() => Assert.IsTrue(ready.WaitOne(5000), "取得が応答しません");

    public StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout)
    {
        Opens++;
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
        error = waitError;
        if (error.IsError) return CaptureWaitResult.Error;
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
        Closes++;
        OnClose?.Invoke();
        if (lost || waitError.IsError) ready.Set();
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

internal static class SignalChecks
{
    public static readonly float[] A = Tone(500);
    public static readonly float[] B = Tone(700);
    public static readonly float[] C = Tone(1100);
    public static readonly float[] Silence = new float[MixFormat.BlockFrames];

    public static float[] Tone(int hz) => Enumerable.Range(0, MixFormat.BlockFrames)
        .Select(i => (float)(0.125 * Math.Sin(2 * Math.PI * hz * i / MixFormat.SampleRate))).ToArray();

    public static void Expect(AudioQueue output, float[] expected)
    {
        var block = new float[MixFormat.BlockFrames];
        Array.Fill(block, float.NaN);
        output.Read(block);
        CollectionAssert.AreEqual(expected, block);
    }
}
