using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using HwSoundMix.TestTone;

namespace HwSoundMix.MicLink;

public sealed record SendResult(int ExitCode, string? Error, int SentFrames = 0,
    ulong SilenceFrames = 0, ulong OverrunFrames = 0);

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

        return new(error is null ? 0 : connected ? 1 : 3, error, session.Sent, session.Silence, session.Overrun);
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
            }

            token.ThrowIfCancellationRequested();
            if (!SameCapture(status))
                return "INTERRUPTED";
            if (Silence > 0)
                return "UNDERRUN";
            if (Overrun > 0)
                return "OVERRUN";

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
            return null;
        }
    }
}
