using System.Runtime.InteropServices;

namespace HwSoundMix.Engine;

internal static unsafe partial class Win32Native
{
    public const uint CreateWaitableTimerHighResolution = 0x00000002;
    public const uint Synchronize = 0x00100000;
    public const uint TimerModifyState = 0x00000002;

    public const uint WaitObject0 = 0x00000000;
    public const uint Infinite = 0xFFFFFFFF;

    public const int ErrorTimeoutHr = unchecked((int)0x800705B4);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateEventW(nint securityAttributes, int manualReset, int initialState, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetEvent(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateWaitableTimerExW(nint timerAttributes, string? timerName, uint flags, uint desiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWaitableTimerEx(
        nint timer,
        ref long dueTime,
        int period,
        nint completionRoutine,
        nint argToCompletionRoutine,
        nint wakeContext,
        uint tolerableDelay);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    [LibraryImport("avrt.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AvRevertMmThreadCharacteristics(nint avrtHandle);
}
