using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

internal enum RenderErrorKind
{
    None,
    DeviceLost,
    Failed
}

internal readonly record struct RenderOpResult(RenderErrorKind Kind, int HResult)
{
    public bool Succeeded => Kind == RenderErrorKind.None;
    public bool IsLost => Kind == RenderErrorKind.DeviceLost;

    public static RenderOpResult Ok => new(RenderErrorKind.None, 0);
    public static RenderOpResult Lost(int hr) => new(RenderErrorKind.DeviceLost, hr);
    public static RenderOpResult Fail(int hr) => new(RenderErrorKind.Failed, hr);

    public static RenderOpResult FromHResult(int hr)
    {
        if (hr >= 0)
            return Ok;
        return hr is RenderNative.AudclntDeviceInvalidated or RenderNative.ENotFound
            ? Lost(hr)
            : Fail(hr);
    }
}

internal enum RenderWaitResult
{
    StopRequested,
    RenderEvent,
    TimedOut,
    Error
}

internal readonly record struct RenderReleaseResult(bool AllReleased, int ErrorCode)
{
    public static RenderReleaseResult Confirmed => new(true, 0);
    public static RenderReleaseResult Incomplete(int errorCode) => new(false, errorCode);
}

internal readonly record struct RenderStreamOpenRequest(
    string DeviceId,
    int ShareMode,
    uint StreamFlags,
    long BufferDurationHns,
    long PeriodicityHns,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    int BlockAlign,
    int AvgBytesPerSec)
{
    public static RenderStreamOpenRequest CreateDefault(string deviceId) => new(
        DeviceId: deviceId,
        ShareMode: RenderNative.AudclntShareModeShared,
        StreamFlags: RenderNative.AudclntStreamFlagsEventCallback |
                     RenderNative.AudclntStreamFlagsAutoConvertPcm |
                     RenderNative.AudclntStreamFlagsSrcDefaultQuality,
        BufferDurationHns: 0,
        PeriodicityHns: 0,
        SampleRate: MixFormat.SampleRate,
        Channels: 2,
        BitsPerSample: 32,
        BlockAlign: 8,
        AvgBytesPerSec: MixFormat.SampleRate * 8);
}

internal interface IRenderStream
{
    int LastWaitError { get; }

    RenderOpResult Open(RenderStreamOpenRequest request);
    RenderOpResult GetState();
    RenderOpResult GetBufferSize(out int bufferFrames);
    RenderOpResult GetCurrentPadding(out int paddingFrames);
    RenderOpResult GetBuffer(int framesRequested, out Span<float> stereoBuffer);
    RenderOpResult ReleaseBuffer(int framesWritten, bool silent);
    RenderOpResult Start();
    RenderOpResult Stop();
    RenderOpResult Reset();
    RenderWaitResult Wait(WaitHandle stopSignal, int timeoutMs);
    RenderReleaseResult ReleaseAll();
}

// Pre-allocated zero-allocation reader bridging 480-frame AudioQueue reads to arbitrary device frame requests.
internal sealed class OutputBlockReader
{
    private readonly float[] block = new float[MixFormat.BlockFrames];
    private int offset;
    private int remaining;
    private bool hasRefillTimestamp;
    private long lastRefillTicks;

    public int RemainingFrames => remaining;

    public void Reset(long nowTicks)
    {
        offset = 0;
        remaining = 0;
        Array.Clear(block);
        hasRefillTimestamp = true;
        lastRefillTicks = nowTicks;
    }

    public bool CheckRefillGap(AudioQueue queue, long nowTicks, long clockFrequency)
    {
        if (!hasRefillTimestamp || clockFrequency <= 0)
            return false;

        long elapsed = nowTicks - lastRefillTicks;
        if (elapsed > 0 && (Int128)elapsed * 1_000 >= (Int128)clockFrequency * 100)
        {
            offset = 0;
            remaining = 0;
            Array.Clear(block);
            queue.Flush();
            lastRefillTicks = nowTicks;
            return true;
        }

        return false;
    }

    public void RecordRefill(long nowTicks)
    {
        hasRefillTimestamp = true;
        lastRefillTicks = nowTicks;
    }

    public void FillStereo(AudioQueue queue, Span<float> stereoDestination, out bool allSilent)
    {
        if ((stereoDestination.Length & 1) != 0)
            throw new ArgumentException("Stereo buffer length must be even.", nameof(stereoDestination));

        int framesNeeded = stereoDestination.Length >> 1;
        bool anyNonZero = false;
        int written = 0;

        while (written < framesNeeded)
        {
            if (remaining == 0)
            {
                queue.Read(block);
                offset = 0;
                remaining = MixFormat.BlockFrames;
            }

            int take = Math.Min(framesNeeded - written, remaining);
            for (int i = 0; i < take; i++)
            {
                float sample = block[offset + i];
                float clean = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;
                if (clean == 0f)
                    clean = 0f;
                else
                    anyNonZero = true;

                int dst = (written + i) << 1;
                stereoDestination[dst] = clean;
                stereoDestination[dst + 1] = clean;
            }

            offset += take;
            remaining -= take;
            written += take;
        }

        allSilent = !anyNonZero;
    }
}
