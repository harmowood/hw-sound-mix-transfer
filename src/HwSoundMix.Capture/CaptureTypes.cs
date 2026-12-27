namespace HwSoundMix.Capture;

public sealed record Microphone(string Id, string Name);

public readonly record struct ProcessKey(int ProcessId, long StartTime);

public sealed record PlayingApp(ProcessKey Key, string Name);

public enum ProcessRelation
{
    Unknown,
    Unrelated,
    Related
}

public enum CaptureState
{
    Stopped,
    Starting,
    Running,
    Lost,
    Failed
}

public readonly record struct CaptureStatus(
    CaptureState State,
    int ErrorCode,
    long CapturedFrames,
    long Discontinuities);

internal static class CaptureHResult
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_POINTER = unchecked((int)0x80004003);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int E_ACCESSDENIED = unchecked((int)0x80070005);
    public const int E_NOTFOUND = unchecked((int)0x80070490);
    public const int ErrorTimeout = unchecked((int)0x800705B4);
    public const int AudclntDeviceInvalidated = unchecked((int)0x88890004);
    public const int AudclntBufferEmpty = 0x08890001;
    public const int AudclntNoSingleProcess = 0x0889000D;

    public const int Win32ErrorAccessDenied = 5;
    public const int Win32ErrorInvalidParameter = 87;

    public static int FromWin32(int error) =>
        error <= 0 ? error : unchecked((int)(0x80070000u | ((uint)error & 0xFFFFu)));
}
