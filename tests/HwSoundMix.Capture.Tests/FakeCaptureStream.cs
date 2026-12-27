using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace HwSoundMix.Capture.Tests;

internal sealed record FakePacket(byte[] Data, int Frames, bool Silent, bool Discontinuity);

internal sealed class FakeCaptureStream : ICaptureStream
{
    private readonly ConcurrentQueue<FakePacket> packets = new();
    private readonly ManualResetEventSlim dataAvailable = new(false);

    public Func<WaitHandle, Func<bool>, TimeSpan, StreamError>? OnOpen { get; set; }
    public Func<StreamError>? OnStart { get; set; }
    public Func<WaitHandle, TimeSpan, (CaptureWaitResult Result, StreamError Error)>? OnWait { get; set; }
    public Func<(TimeoutProbeResult Result, StreamError Error)>? OnProbeOnTimeout { get; set; }
    public Action? OnPacketBeforeReturn { get; set; }
    public Action? OnPacketAfterRelease { get; set; }
    public Action? OnClose { get; set; }
    public StreamError NextGetPacketError { get; set; }
    public StreamError NextReleaseError { get; set; }

    public int OpenCalls => Volatile.Read(ref openCalls);
    public int CloseCalls => Volatile.Read(ref closeCalls);
    public int ReleaseCalls => Volatile.Read(ref releaseCalls);
    public WaitHandle? StopSignal { get; private set; }

    private int openCalls;
    private int closeCalls;
    private int releaseCalls;
    private int processExited;

    public void EnqueuePacket(FakePacket packet)
    {
        packets.Enqueue(packet);
        dataAvailable.Set();
    }

    public void SignalProcessExited()
    {
        Interlocked.Exchange(ref processExited, 1);
        dataAvailable.Set();
    }

    public StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout)
    {
        StopSignal = stopSignal;
        Interlocked.Increment(ref openCalls);
        return OnOpen is not null ? OnOpen(stopSignal, isStopRequested, openTimeout) : StreamError.None;
    }

    public StreamError Start() =>
        OnStart is not null ? OnStart() : StreamError.None;

    public CaptureWaitResult Wait(WaitHandle stopSignal, TimeSpan timeout, out StreamError error)
    {
        if (OnWait is not null)
        {
            (CaptureWaitResult res, StreamError err) = OnWait(stopSignal, timeout);
            error = err;
            return res;
        }

        error = StreamError.None;

        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (stopSignal.WaitOne(0))
                return CaptureWaitResult.StopRequested;
            if (Volatile.Read(ref processExited) != 0)
                return CaptureWaitResult.ProcessExited;
            if (!packets.IsEmpty)
            {
                dataAvailable.Reset();
                return CaptureWaitResult.DataReady;
            }

            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return CaptureWaitResult.TimedOut;

            int signaled = WaitHandle.WaitAny([stopSignal, dataAvailable.WaitHandle], remaining);
            if (signaled == 0)
                return CaptureWaitResult.StopRequested;
            if (signaled == WaitHandle.WaitTimeout)
                return CaptureWaitResult.TimedOut;

            dataAvailable.Reset();
        }
    }

    public TimeoutProbeResult ProbeOnTimeout(out StreamError error)
    {
        if (OnProbeOnTimeout is not null)
        {
            (TimeoutProbeResult res, StreamError err) = OnProbeOnTimeout();
            error = err;
            return res;
        }

        error = StreamError.None;
        return packets.IsEmpty ? TimeoutProbeResult.NoData : TimeoutProbeResult.HasData;
    }

    public PacketResult GetPacket(out CapturePacket packet, out StreamError error)
    {
        if (NextGetPacketError.IsError)
        {
            error = NextGetPacketError;
            NextGetPacketError = StreamError.None;
            packet = default;
            return PacketResult.Error;
        }

        if (!packets.TryDequeue(out FakePacket? next))
        {
            packet = default;
            error = StreamError.None;
            return PacketResult.Empty;
        }

        OnPacketBeforeReturn?.Invoke();
        packet = new CapturePacket(next.Data, next.Frames, next.Silent, next.Discontinuity);
        error = StreamError.None;
        return PacketResult.Packet;
    }

    public StreamError ReleasePacket(int frames)
    {
        Interlocked.Increment(ref releaseCalls);
        OnPacketAfterRelease?.Invoke();
        if (NextReleaseError.IsError)
        {
            StreamError err = NextReleaseError;
            NextReleaseError = StreamError.None;
            return err;
        }

        return StreamError.None;
    }

    public void Close()
    {
        Interlocked.Increment(ref closeCalls);
        OnClose?.Invoke();
        dataAvailable.Dispose();
    }

    public static byte[] CreateStereoFloatBytes(int frames, Func<int, (float Left, float Right)> generator)
    {
        var bytes = new byte[frames * 8];
        for (int i = 0; i < frames; i++)
        {
            (float left, float right) = generator(i);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8, 4), left);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4, 4), right);
        }

        return bytes;
    }

    public static byte[] CreateConstantStereoBytes(int frames, float value) =>
        CreateStereoFloatBytes(frames, _ => (value, value));
}
