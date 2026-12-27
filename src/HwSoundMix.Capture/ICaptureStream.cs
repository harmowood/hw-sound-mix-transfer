namespace HwSoundMix.Capture;

internal enum StreamErrorKind
{
    None,
    OpenProcessInvalidParameter,
    ProcessExitedOrStartTimeMismatch,
    DeviceNotFound,
    DeviceNotActive,
    InvalidTarget,
    Timeout,
    HResult
}

internal readonly record struct StreamError(StreamErrorKind Kind, int HResult = 0)
{
    public static StreamError None => default;

    public bool IsError => Kind != StreamErrorKind.None;

    public static StreamError FromHResult(int hr) => new(StreamErrorKind.HResult, hr);
}

internal enum CaptureWaitResult
{
    StopRequested,
    ProcessExited,
    DataReady,
    TimedOut,
    Error
}

internal enum TimeoutProbeResult
{
    HasData,
    Lost,
    NoData,
    Error
}

internal enum PacketResult
{
    Packet,
    Empty,
    Error
}

internal readonly ref struct CapturePacket
{
    public ReadOnlySpan<byte> Data { get; }
    public int Frames { get; }
    public bool Silent { get; }
    public bool Discontinuity { get; }

    public CapturePacket(ReadOnlySpan<byte> data, int frames, bool silent, bool discontinuity)
    {
        Data = data;
        Frames = frames;
        Silent = silent;
        Discontinuity = discontinuity;
    }
}

internal interface ICaptureStream
{
    StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout);
    StreamError Start();
    CaptureWaitResult Wait(WaitHandle stopSignal, TimeSpan timeout, out StreamError error);
    TimeoutProbeResult ProbeOnTimeout(out StreamError error);
    PacketResult GetPacket(out CapturePacket packet, out StreamError error);
    StreamError ReleasePacket(int frames);
    void Close();
}

internal static class CaptureErrorClassifier
{
    public static (CaptureState State, int ErrorCode) Classify(StreamError error) =>
        error.Kind switch
        {
            StreamErrorKind.OpenProcessInvalidParameter =>
                (CaptureState.Lost, CaptureHResult.E_INVALIDARG),
            StreamErrorKind.ProcessExitedOrStartTimeMismatch =>
                (CaptureState.Lost, 0),
            StreamErrorKind.DeviceNotFound =>
                (CaptureState.Lost, CaptureHResult.E_NOTFOUND),
            StreamErrorKind.DeviceNotActive =>
                (CaptureState.Lost, CaptureHResult.AudclntDeviceInvalidated),
            StreamErrorKind.InvalidTarget =>
                (CaptureState.Failed, CaptureHResult.E_INVALIDARG),
            StreamErrorKind.Timeout =>
                (CaptureState.Failed, CaptureHResult.ErrorTimeout),
            StreamErrorKind.HResult => ClassifyHResult(error.HResult),
            _ => (CaptureState.Failed, error.HResult)
        };

    private static (CaptureState State, int ErrorCode) ClassifyHResult(int hr) =>
        hr switch
        {
            CaptureHResult.AudclntDeviceInvalidated => (CaptureState.Lost, hr),
            CaptureHResult.E_NOTFOUND => (CaptureState.Lost, hr),
            CaptureHResult.E_ACCESSDENIED => (CaptureState.Failed, hr),
            _ => (CaptureState.Failed, hr)
        };
}
