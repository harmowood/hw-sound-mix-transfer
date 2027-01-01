using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HwSoundMix.MicLink;

public enum MicPort
{
    Mic1 = 1,
    Mic2 = 2
}

public interface IMicDevice : IDisposable
{
    int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output);
}

internal sealed partial class MicDevice : IMicDevice
{
    private readonly SafeFileHandle handle;

    internal static string DevicePath(MicPort port) => port switch
    {
        MicPort.Mic1 => @"\\.\HwSoundMixMic1",
        MicPort.Mic2 => @"\\.\HwSoundMixMic2",
        _ => throw new ArgumentOutOfRangeException(nameof(port), port, null)
    };

    public MicDevice(MicPort port) : this(port, null) { }

    internal MicDevice(MicPort port, Func<string, SafeFileHandle>? openFile)
    {
        handle = (openFile ?? OpenFile)(DevicePath(port));
    }

    private static SafeFileHandle OpenFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new Win32Exception(2, "NO_DEVICE");

        const uint readWrite = 0xC0000000, openExisting = 3;
        var handle = CreateFileW(path, readWrite, 0, 0, openExisting, 0, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error, "CreateFileW");
        }
        return handle;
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
