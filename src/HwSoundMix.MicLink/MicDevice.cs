using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HwSoundMix.MicLink;

internal interface IMicDevice : IDisposable
{
    int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output);
}

internal sealed partial class MicDevice : IMicDevice
{
    private readonly SafeFileHandle handle;

    public MicDevice()
    {
        if (!OperatingSystem.IsWindows())
            throw new Win32Exception(2, "NO_DEVICE");

        const uint readWrite = 0xC0000000, openExisting = 3;
        handle = CreateFileW(@"\\.\HwSoundMixMic1", readWrite, 0, 0, openExisting, 0, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error, "CreateFileW");
        }
    }

    public int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (DeviceIoControl(handle, command, input, input.Length, output, output.Length, out int length, 0) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "DeviceIoControl");
        return length;
    }

    public void Dispose() => handle.Dispose();

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share,
        nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int DeviceIoControl(SafeFileHandle device, uint code,
        ReadOnlySpan<byte> input, int inputSize, Span<byte> output, int outputSize,
        out int returned, nint overlapped);
}
