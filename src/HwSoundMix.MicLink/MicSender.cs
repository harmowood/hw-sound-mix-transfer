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

    public MicSender() : this(() => new MicDevice(), new SendClock()) { }

    internal MicSender(Func<IMicDevice> open, ISendClock clock)
    {
        this.open = open;
        this.clock = clock;
    }

    public SendResult Send(int delay = 3, int wait = 60, int repeat = 1, CancellationToken token = default)
    {
        if (delay is < 0 or > 60 || wait is < 1 or > 600 || repeat is < 1 or > 100)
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
        private MicStatus previous;

        public int Sent { get; private set; }
        public ulong Silence { get; private set; }
        public ulong Overrun { get; private set; }

        public string? Run(MicProtocol link, MicStatus status, int delay, int wait, int repeat)
        {
            token.ThrowIfCancellationRequested();
            long deadline = clock.NowMs + wait * 1000;
            while (!status.Capturing)
            {
                if (clock.NowMs >= deadline)
                    return "WAIT_TIMEOUT";
                status = Poll(link);
                ValidateCounters(status);
            }

            generation = status.Generation;
            long start = clock.NowMs + delay * 1000;
            while (clock.NowMs < start)
            {
                status = Poll(link);
                ValidateCounters(status);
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
                    if (Observe(status) is string failure)
                        return failure;
                    if (Sent == total)
                        return Drain(link, status);
                }

                status = Poll(link);
                if (Observe(status) is string error)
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

        private void ValidateCounters(MicStatus status)
        {
            if (status.Consumed < previous.Consumed || status.Consumed > (ulong)(Sent + status.Accepted) ||
                status.Silence < previous.Silence || status.Overrun < previous.Overrun)
                throw new InvalidDataException("PROTOCOL");
            previous = status;
        }

        private string? Observe(MicStatus status)
        {
            bool advanced = status.Consumed > previous.Consumed;
            ValidateCounters(status);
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
                if (Observe(status) is string error)
                    return error;
            }
            return null;
        }
    }
}
