using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using HwSoundMix.TestTone;

namespace HwSoundMix.MicLink;

public sealed record SendResult(int ExitCode, string? Error, int SentFrames = 0,
    ulong SilenceFrames = 0, ulong OverrunFrames = 0)
{
    public OverrunStatistics Overrun { get; init; } = new();

    // 診断用の時計や明細は送信結果の同一性に含めない。
    public bool Equals(SendResult? other) => other is not null &&
        (ExitCode, Error, SentFrames, SilenceFrames, OverrunFrames) ==
        (other.ExitCode, other.Error, other.SentFrames, other.SilenceFrames, other.OverrunFrames);

    public override int GetHashCode() => HashCode.Combine(ExitCode, Error, SentFrames, SilenceFrames, OverrunFrames);
}

public sealed record OverrunObservation(long AtMs, ulong Frames, long PollGapMs, UInt128 ProgressFrames, string Operation);

public sealed class OverrunStatistics
{
    private const int ItemLimit = 64;
    private readonly List<OverrunObservation> items = new(ItemLimit);
    private readonly Queue<(long Time, ulong Frames)> window = new();
    private ulong burst;
    private long start, previousTime;
    private MicStatus previous;

    public int Events { get; private set; }
    public ulong MaxEventFrames { get; private set; }
    public ulong MaxBurstFrames { get; private set; }
    public long? FirstMs { get; private set; }
    public long? LastMs { get; private set; }
    public DateTime? StartedUtc { get; private set; }
    public bool Truncated => Events > ItemLimit;
    public IReadOnlyList<OverrunObservation> Items => items;

    internal void Observe(MicStatus status, MicLinkOperation operation, long now)
    {
        if (StartedUtc is null)
        {
            start = now;
            StartedUtc = DateTime.UtcNow;
        }
        else if (status.Overrun > previous.Overrun)
        {
            long time = now - start;
            ulong frames = status.Overrun - previous.Overrun;
            Events++;
            FirstMs ??= time;
            LastMs = time;
            MaxEventFrames = Math.Max(MaxEventFrames, frames);

            // 明細の上限と独立して、(time - 100, time] の合計を更新する。
            while (window.TryPeek(out var oldest) && oldest.Time <= time - 100)
                burst -= window.Dequeue().Frames;
            window.Enqueue((time, frames));
            burst += frames;
            MaxBurstFrames = Math.Max(MaxBurstFrames, burst);

            if (!Truncated)
            {
                UInt128 progress = (UInt128)(status.Consumed - previous.Consumed) + (status.Silence - previous.Silence);
                items.Add(new(time, frames, now - previousTime, progress,
                    operation == MicLinkOperation.Status ? "status" : "write"));
            }
        }
        previous = status;
        previousTime = now;
    }
}

internal interface ISendClock
{
    long NowMs { get; }
    void Wait(int milliseconds, CancellationToken token);
}

internal sealed class SendClock : ISendClock
{
    private readonly Stopwatch timer = Stopwatch.StartNew();
    public long NowMs => timer.ElapsedMilliseconds;

    public void Wait(int milliseconds, CancellationToken token) => token.WaitHandle.WaitOne(milliseconds);
}

public sealed class MicSender
{
    private readonly Func<IMicDevice> open;
    private readonly ISendClock clock;

    internal Func<string, SafeFileHandle>? OpenFile { private get; init; }

    public MicSender(MicPort port)
    {
        _ = MicDevice.DevicePath(port);
        open = () => new MicDevice(port, OpenFile);
        clock = new SendClock();
    }

    internal MicSender(MicPort port, Func<IMicDevice> open, ISendClock clock)
    {
        _ = MicDevice.DevicePath(port);
        this.open = open;
        this.clock = clock;
    }

    internal static bool ValidOptions(int delay, int wait, int repeat) =>
        delay is >= 0 and <= 60 && wait is >= 1 and <= 600 && repeat is >= 1 and <= 100;

    public SendResult Send(int delay = 3, int wait = 60, int repeat = 1, CancellationToken token = default)
    {
        if (!ValidOptions(delay, wait, repeat))
            return new(2, "USAGE");

        var session = new Session(clock, token);
        bool connected = false;
        string? error;
        try
        {
            token.ThrowIfCancellationRequested();
            using var device = open();
            var link = new MicProtocol(device);
            token.ThrowIfCancellationRequested();
            MicStatus status = link.Connect();
            connected = true;
            error = session.Run(link, status, delay, wait, repeat);
        }
        catch (OperationCanceledException)
        {
            error = "CANCELED";
        }
        catch (MicLinkException)
        {
            error = "PROTOCOL";
        }
        catch (InvalidDataException)
        {
            error = "PROTOCOL";
        }
        catch (Win32Exception ex)
        {
            error = connected ? (ex.NativeErrorCode == 1617 ? "DEVICE_LOST" : "IO_ERROR")
                : ex.NativeErrorCode switch
                {
                    2 or 1617 => "NO_DEVICE",
                    32 => "IN_USE",
                    5 => "ACCESS_DENIED",
                    1306 or 50 => "VERSION",
                    _ => "IO_ERROR"
                };
        }

        return new(error is null ? 0 : connected ? 1 : 3, error, session.Sent, session.Silence, session.Overrun)
        { Overrun = session.Statistics };
    }

    private sealed class Session(ISendClock clock, CancellationToken token)
    {
        private const int PollMs = 10;
        private const int TimeoutMs = 1_000;
        private uint generation;
        private int total;
        private MicStatus baseline;
        private long? stalledSince;
        private MicStatusTracker tracker;

        public OverrunStatistics Statistics { get; } = new();
        public int Sent { get; private set; }
        public ulong Silence { get; private set; }
        public ulong Overrun { get; private set; }

        public string? Run(MicProtocol link, MicStatus status, int delay, int wait, int repeat)
        {
            token.ThrowIfCancellationRequested();
            tracker.Reset(status);
            long deadline = clock.NowMs + wait * 1000;
            while (!status.Capturing)
            {
                if (clock.NowMs >= deadline)
                    return "WAIT_TIMEOUT";
                status = Poll(link);
                tracker.Validate(status, MicLinkOperation.Status);
            }

            generation = status.Generation;
            long start = clock.NowMs + delay * 1000;
            while (clock.NowMs < start)
            {
                status = Poll(link);
                tracker.Validate(status, MicLinkOperation.Status);
                if (!SameCapture(status))
                    return "INTERRUPTED";
            }

            // 周期の境界をまたぐ補充も1回のWRITEで済むよう、無音の後に次の先頭を置く。
            short[] tone = TestToneGenerator.Generate();
            int period = tone.Length + TestToneGenerator.SampleRate;
            total = period * repeat - TestToneGenerator.SampleRate;
            if (repeat > 1)
            {
                Array.Resize(ref tone, period + MicProtocol.MaxFrames);
                tone.AsSpan(0, MicProtocol.MaxFrames).CopyTo(tone.AsSpan(period));
            }

            while (true)
            {
                token.ThrowIfCancellationRequested();
                int offset = Sent % period;
                int count = Math.Min(total - Sent, MicProtocol.MaxFrames - status.Queued);
                if (count > 0)
                {
                    status = link.Write(generation, tone.AsSpan(offset, count));
                    if (Observe(status, MicLinkOperation.Write) is string failure)
                        return failure;
                    if (Sent == total)
                        return Drain(link, status);
                }

                status = Poll(link);
                if (Observe(status, MicLinkOperation.Status) is string error)
                    return error;
            }
        }

        private MicStatus Poll(MicProtocol link)
        {
            clock.Wait(PollMs, token);
            token.ThrowIfCancellationRequested();
            return link.Status();
        }

        private bool SameCapture(MicStatus status) => status.Capturing && status.Generation == generation;

        private string? Observe(MicStatus status, MicLinkOperation operation)
        {
            bool advanced = tracker.Validate(status, operation);
            bool draining = Sent == total;
            if (Sent == 0 && status.Accepted > 0)
                baseline = status;
            Sent += status.Accepted;
            if (Sent > 0)
            {
                if (!draining)
                    Silence = status.Silence - baseline.Silence;
                Overrun = status.Overrun - baseline.Overrun;
                Statistics.Observe(status, operation, clock.NowMs);
            }

            token.ThrowIfCancellationRequested();
            if (!SameCapture(status))
                return "INTERRUPTED";
            if (Silence > 0)
                return "UNDERRUN";

            if (Sent < total)
            {
                long now = clock.NowMs;
                if (status.Queued == 0)
                    stalledSince = null;
                else if (stalledSince is null || advanced)
                    stalledSince = now;
                else if (now - stalledSince >= TimeoutMs)
                    return "STALLED";
            }
            return null;
        }

        private string? Drain(MicProtocol link, MicStatus status)
        {
            long deadline = clock.NowMs + TimeoutMs;
            while (status.Queued != 0 || status.Consumed != (ulong)Sent)
            {
                if (clock.NowMs >= deadline)
                    return "DRAIN_TIMEOUT";
                status = Poll(link);
                if (Observe(status, MicLinkOperation.Status) is string error)
                    return error;
            }
            return Overrun > 0 ? "OVERRUN" : null;
        }
    }
}
