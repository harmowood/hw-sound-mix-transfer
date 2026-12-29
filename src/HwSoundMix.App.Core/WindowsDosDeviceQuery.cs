using System.Runtime.InteropServices;

namespace HwSoundMix.App.Core;

public sealed class WindowsDosDeviceQuery : IDosDeviceQuery
{
    internal delegate uint NativeQueryDosDevice(string deviceName, char[] buffer, out int win32Error);

    private const int InitialBufferChars = 512;
    private const int MaxBufferChars = 65_536;
    private const int ErrorFileNotFound = 2;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInsufficientBuffer = 122;

    private readonly NativeQueryDosDevice nativeQuery;
    private readonly Func<bool> isWindows;

    public WindowsDosDeviceQuery()
        : this(InvokeQueryDosDeviceW, OperatingSystem.IsWindows)
    {
    }

    internal WindowsDosDeviceQuery(NativeQueryDosDevice nativeQuery, Func<bool>? isWindows = null)
    {
        this.nativeQuery = nativeQuery ?? throw new ArgumentNullException(nameof(nativeQuery));
        this.isWindows = isWindows ?? OperatingSystem.IsWindows;
    }

    public DosDeviceQueryResult Query(string deviceName)
    {
        if (!DestinationValidator.IsValidDeviceId(deviceName))
            return new DosDeviceQueryResult(DosDeviceQueryStatus.Failed, null, ErrorInvalidParameter);

        if (!isWindows())
            return new DosDeviceQueryResult(DosDeviceQueryStatus.NotFound, null, ErrorFileNotFound);

        int size = InitialBufferChars;
        while (true)
        {
            char[] buffer = new char[size];
            uint chars = nativeQuery(deviceName, buffer, out int error);
            if (chars > 0)
            {
                int length = (int)Math.Min(chars, (uint)buffer.Length);
                string? first = DestinationValidator.ParseFirstDosTarget(buffer.AsSpan(0, length));
                if (first is null)
                    return new DosDeviceQueryResult(DosDeviceQueryStatus.Failed, null, 0);

                return new DosDeviceQueryResult(DosDeviceQueryStatus.Found, first, 0);
            }

            if (error == ErrorFileNotFound)
                return new DosDeviceQueryResult(DosDeviceQueryStatus.NotFound, null, error);

            if (error == ErrorInsufficientBuffer && size < MaxBufferChars)
            {
                size = Math.Min(size * 2, MaxBufferChars);
                continue;
            }

            return new DosDeviceQueryResult(DosDeviceQueryStatus.Failed, null, error);
        }
    }

    private static uint InvokeQueryDosDeviceW(string deviceName, char[] buffer, out int win32Error)
    {
        uint chars = QueryDosDeviceW(deviceName, buffer, (uint)buffer.Length);
        win32Error = chars == 0 ? Marshal.GetLastWin32Error() : 0;
        return chars;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);
}
