using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HwSoundMix.Capture;

internal static unsafe partial class Win32Native
{
    public const uint CoInitMultiThreaded = 0x0;
    public const uint ClsCtxAll = 0x17;
    public const uint StgmRead = 0x0;

    public const int EDataFlowRender = 0;
    public const int EDataFlowCapture = 1;
    public const uint DeviceStateActive = 0x00000001;

    public const int AudioSessionStateExpired = 2;

    public const int AudclntShareModeShared = 0;
    public const uint AudclntStreamFlagsLoopback = 0x00020000;
    public const uint AudclntStreamFlagsEventCallback = 0x00040000;
    public const uint AudclntStreamFlagsSrcDefaultQuality = 0x08000000;
    public const uint AudclntStreamFlagsAutoConvertPcm = 0x80000000;

    public const uint AudclntBufferFlagsDataDiscontinuity = 0x1;
    public const uint AudclntBufferFlagsSilent = 0x2;

    public const ushort WaveFormatIeeeFloat = 3;
    public const ushort VtLpWstr = 31;
    public const ushort VtBlob = 65;

    public const int AudioClientActivationTypeProcessLoopback = 1;
    public const int ProcessLoopbackModeIncludeTargetProcessTree = 0;

    public const uint ProcessQueryLimitedInformation = 0x1000;
    public const uint Synchronize = 0x00100000;
    public const uint Th32CsSnapProcess = 0x00000002;

    public const uint WaitObject0 = 0x00000000;
    public const uint WaitTimeout = 0x00000102;
    public const uint WaitFailed = 0xFFFFFFFF;

    public const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";

    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IidIAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    public static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IidIMMEndpoint = new("1BE09788-6894-4089-8586-9A2A6C265AC5");
    public static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    public static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    public static readonly Guid IidIAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    public static readonly Guid IidIActivateAudioInterfaceCompletionHandler = new("41D949AB-9862-444A-80F6-C261334DA5EB");

    public static readonly PropertyKey PKeyDeviceFriendlyName = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        14);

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

    [StructLayout(LayoutKind.Sequential)]
    public struct PropVariantBlob
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint CbSize;
        public nint PBlobData;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioClientActivationParams
    {
        public int ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ProcessEntry32W
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        public fixed char ExeFile[260];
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

    [LibraryImport("mmdevapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int ActivateAudioInterfaceAsync(
        string deviceInterfacePath,
        ref Guid riid,
        PropVariantBlob* activationParams,
        nint completionHandler,
        out nint activationOperation);

    [LibraryImport("avrt.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AvRevertMmThreadCharacteristics(nint avrtHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint desiredAccess, int inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetProcessTimes(
        nint processHandle,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryFullProcessImageNameW(
        nint processHandle,
        uint flags,
        char* exeName,
        ref uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Process32FirstW(nint snapshot, ProcessEntry32W* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Process32NextW(nint snapshot, ProcessEntry32W* entry);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateEventW(nint securityAttributes, int manualReset, int initialState, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint milliseconds);

    // --- Raw COM vtable helpers ---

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

    // IMMDeviceEnumerator (slots 3, 5)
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

    // IAudioSessionManager2 (slot 5)
    public static int SessionManagerGetEnumerator(nint manager, out nint enumerator)
    {
        nint e = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(manager)[5];
        int hr = fn(manager, &e);
        enumerator = e;
        return hr;
    }

    // IAudioSessionEnumerator (slots 3, 4)
    public static int SessionEnumeratorGetCount(nint enumerator, out int count)
    {
        int c = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int*, int>)VTable(enumerator)[3];
        int hr = fn(enumerator, &c);
        count = c;
        return hr;
    }

    public static int SessionEnumeratorGetSession(nint enumerator, int index, out nint session)
    {
        nint s = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)VTable(enumerator)[4];
        int hr = fn(enumerator, index, &s);
        session = s;
        return hr;
    }

    // IAudioSessionControl / IAudioSessionControl2 (slots 3, 14, 15)
    public static int SessionControlGetState(nint control, out int state)
    {
        int s = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int*, int>)VTable(control)[3];
        int hr = fn(control, &s);
        state = s;
        return hr;
    }

    public static int SessionControl2GetProcessId(nint control2, out uint pid)
    {
        uint p = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(control2)[14];
        int hr = fn(control2, &p);
        pid = p;
        return hr;
    }

    public static int SessionControl2IsSystemSoundsSession(nint control2)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)VTable(control2)[15];
        return fn(control2);
    }

    // IAudioClient (slots 3, 10, 11, 13, 14)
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

    // IAudioCaptureClient (slots 3, 4, 5)
    public static int CaptureClientGetBuffer(
        nint captureClient,
        out byte* data,
        out uint frames,
        out uint flags)
    {
        byte* p = null;
        uint f = 0;
        uint fl = 0;
        ulong devPos = 0;
        ulong qpcPos = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, ulong*, ulong*, int>)VTable(captureClient)[3];
        int hr = fn(captureClient, &p, &f, &fl, &devPos, &qpcPos);
        data = p;
        frames = f;
        flags = fl;
        return hr;
    }

    public static int CaptureClientReleaseBuffer(nint captureClient, uint frames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, int>)VTable(captureClient)[4];
        return fn(captureClient, frames);
    }

    public static int CaptureClientGetNextPacketSize(nint captureClient, out uint frames)
    {
        uint f = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(captureClient)[5];
        int hr = fn(captureClient, &f);
        frames = f;
        return hr;
    }

    // IActivateAudioInterfaceAsyncOperation (slot 3)
    public static int AsyncOperationGetActivateResult(nint operation, out int activateHr, out nint activatedInterface)
    {
        int hrResult = 0;
        nint iface = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int*, nint*, int>)VTable(operation)[3];
        int hr = fn(operation, &hrResult, &iface);
        activateHr = hrResult;
        activatedInterface = iface;
        return hr;
    }
}
