using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HwSoundMix.App.Core;

internal static unsafe partial class RenderNative
{
    public const uint CoInitMultiThreaded = 0x0;
    public const uint ClsCtxAll = 0x17;
    public const uint StgmRead = 0x0;

    public const int EDataFlowRender = 0;
    public const uint DeviceStateActive = 0x00000001;

    public const int AudclntShareModeShared = 0;
    public const uint AudclntStreamFlagsEventCallback = 0x00040000;
    public const uint AudclntStreamFlagsSrcDefaultQuality = 0x08000000;
    public const uint AudclntStreamFlagsAutoConvertPcm = 0x80000000;
    public const uint AudclntBufferFlagsSilent = 0x2;

    public const ushort WaveFormatIeeeFloat = 3;
    public const ushort VtLpWstr = 31;

    public const uint WaitObject0 = 0x00000000;
    public const uint WaitTimeout = 0x00000102;
    public const uint WaitFailed = 0xFFFFFFFF;

    public const int S_OK = 0;
    public const int EFail = unchecked((int)0x80004005);
    public const int EPointer = unchecked((int)0x80004003);
    public const int EUnexpected = unchecked((int)0x8000FFFF);
    public const int EInvalidArg = unchecked((int)0x80070057);
    public const int ENotFound = unchecked((int)0x80070490);
    public const int ErrorTimeout = unchecked((int)0x800705B4);
    public const int AudclntDeviceInvalidated = unchecked((int)0x88890004);
    public const int AudclntUnsupportedFormat = unchecked((int)0x88890008);

    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IidIMMEndpoint = new("1BE09788-6894-4089-8586-9A2A6C265AC5");
    public static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    public static readonly PropertyKey PKeyDeviceFriendlyName = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        14);

    public static int FromWin32(int error) =>
        error <= 0 ? error : unchecked((int)(0x80070000u | ((uint)error & 0xFFFFu)));

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyKey
    {
        public Guid FmtId;
        public uint Pid;

        public PropertyKey(Guid fmtId, uint pid)
        {
            FmtId = fmtId;
            Pid = pid;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Data1;
        public nint Data2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort CbSize;
    }

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(
        ref Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out nint ppv);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint ptr);

    [LibraryImport("ole32.dll")]
    public static partial int PropVariantClear(ref PropVariant pvar);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateEventW(nint securityAttributes, int manualReset, int initialState, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint milliseconds);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void** VTable(nint comPtr) => *(void***)comPtr;

    public static int QueryInterface(nint comPtr, in Guid iid, out nint result)
    {
        Guid copy = iid;
        nint ppv = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTable(comPtr)[0];
        int hr = fn(comPtr, &copy, &ppv);
        result = ppv;
        return hr;
    }

    public static uint Release(nint comPtr)
    {
        if (comPtr == 0)
            return 0;

        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)VTable(comPtr)[2];
        return fn(comPtr);
    }

    public static void SafeRelease(ref nint comPtr)
    {
        nint ptr = comPtr;
        if (ptr != 0)
        {
            comPtr = 0;
            Release(ptr);
        }
    }

    // IMMDeviceEnumerator (slots 3, 5; GetDefaultAudioEndpoint slot 4 is intentionally absent)
    public static int EnumAudioEndpoints(nint enumerator, int dataFlow, uint stateMask, out nint collection)
    {
        nint col = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, int>)VTable(enumerator)[3];
        int hr = fn(enumerator, dataFlow, stateMask, &col);
        collection = col;
        return hr;
    }

    public static int GetDevice(nint enumerator, string id, out nint device)
    {
        nint dev = 0;
        fixed (char* pId = id)
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)VTable(enumerator)[5];
            int hr = fn(enumerator, pId, &dev);
            device = dev;
            return hr;
        }
    }

    // IMMDeviceCollection (slots 3, 4)
    public static int DeviceCollectionGetCount(nint collection, out uint count)
    {
        uint c = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(collection)[3];
        int hr = fn(collection, &c);
        count = c;
        return hr;
    }

    public static int DeviceCollectionItem(nint collection, uint index, out nint device)
    {
        nint dev = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTable(collection)[4];
        int hr = fn(collection, index, &dev);
        device = dev;
        return hr;
    }

    // IMMDevice (slots 3, 4, 5, 6)
    public static int DeviceActivate(nint device, in Guid iid, uint clsCtx, out nint activated)
    {
        Guid copy = iid;
        nint obj = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)VTable(device)[3];
        int hr = fn(device, &copy, clsCtx, 0, &obj);
        activated = obj;
        return hr;
    }

    public static int DeviceOpenPropertyStore(nint device, uint access, out nint store)
    {
        nint ps = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTable(device)[4];
        int hr = fn(device, access, &ps);
        store = ps;
        return hr;
    }

    public static int DeviceGetId(nint device, out nint idPtr)
    {
        nint p = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(device)[5];
        int hr = fn(device, &p);
        idPtr = p;
        return hr;
    }

    public static int DeviceGetState(nint device, out uint state)
    {
        uint s = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(device)[6];
        int hr = fn(device, &s);
        state = s;
        return hr;
    }

    // IMMEndpoint (slot 3)
    public static int EndpointGetDataFlow(nint endpoint, out int dataFlow)
    {
        int df = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int*, int>)VTable(endpoint)[3];
        int hr = fn(endpoint, &df);
        dataFlow = df;
        return hr;
    }

    // IPropertyStore (slot 5)
    public static int PropertyStoreGetValue(nint store, in PropertyKey key, out PropVariant value)
    {
        PropertyKey copy = key;
        PropVariant pv = default;
        var fn = (delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)VTable(store)[5];
        int hr = fn(store, &copy, &pv);
        value = pv;
        return hr;
    }

    // IAudioClient (slots 3, 4, 6, 10, 11, 12, 13, 14)
    public static int AudioClientInitialize(
        nint audioClient,
        int shareMode,
        uint streamFlags,
        long hnsBufferDuration,
        long hnsPeriodicity,
        in WaveFormatEx format)
    {
        WaveFormatEx copy = format;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormatEx*, nint, int>)VTable(audioClient)[3];
        return fn(audioClient, shareMode, streamFlags, hnsBufferDuration, hnsPeriodicity, &copy, 0);
    }

    public static int AudioClientGetBufferSize(nint audioClient, out uint numBufferFrames)
    {
        uint frames = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(audioClient)[4];
        int hr = fn(audioClient, &frames);
        numBufferFrames = frames;
        return hr;
    }

    public static int AudioClientGetCurrentPadding(nint audioClient, out uint numPaddingFrames)
    {
        uint frames = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(audioClient)[6];
        int hr = fn(audioClient, &frames);
        numPaddingFrames = frames;
        return hr;
    }

    public static int AudioClientStart(nint audioClient)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)VTable(audioClient)[10];
        return fn(audioClient);
    }

    public static int AudioClientStop(nint audioClient)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)VTable(audioClient)[11];
        return fn(audioClient);
    }

    public static int AudioClientReset(nint audioClient)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)VTable(audioClient)[12];
        return fn(audioClient);
    }

    public static int AudioClientSetEventHandle(nint audioClient, nint eventHandle)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, int>)VTable(audioClient)[13];
        return fn(audioClient, eventHandle);
    }

    public static int AudioClientGetService(nint audioClient, in Guid riid, out nint service)
    {
        Guid copy = riid;
        nint svc = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTable(audioClient)[14];
        int hr = fn(audioClient, &copy, &svc);
        service = svc;
        return hr;
    }

    // IAudioRenderClient (slots 3, 4)
    public static int RenderClientGetBuffer(nint renderClient, uint numFramesRequested, out byte* data)
    {
        byte* p = null;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, byte**, int>)VTable(renderClient)[3];
        int hr = fn(renderClient, numFramesRequested, &p);
        data = p;
        return hr;
    }

    public static int RenderClientReleaseBuffer(nint renderClient, uint numFramesWritten, uint flags)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)VTable(renderClient)[4];
        return fn(renderClient, numFramesWritten, flags);
    }
}
