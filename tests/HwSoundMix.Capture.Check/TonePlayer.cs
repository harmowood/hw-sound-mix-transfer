using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HwSoundMix.Capture.Check;

internal static unsafe partial class CheckWin32
{
    public const uint CoInitMultiThreaded = 0x0;
    public const uint ClsCtxAll = 0x17;
    public const int EDataFlowRender = 0;
    public const int ERoleConsole = 0;
    public const int AudclntShareModeShared = 0;
    public const uint AudclntStreamFlagsAutoConvertPcm = 0x80000000;
    public const uint AudclntStreamFlagsSrcDefaultQuality = 0x08000000;
    public const ushort WaveFormatIeeeFloat = 3;
    public const uint ProcessQueryLimitedInformation = 0x1000;
    public const uint Th32CsSnapProcess = 0x00000002;

    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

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
    public static partial int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint ptr);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint desiredAccess, int inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetProcessTimes(nint handle, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Process32FirstW(nint snapshot, ProcessEntry32W* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Process32NextW(nint snapshot, ProcessEntry32W* entry);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void** VTable(nint comPtr) => *(void***)comPtr;

    public static void SafeRelease(ref nint ptr)
    {
        nint p = ptr;
        if (p != 0)
        {
            ptr = 0;
            var fn = (delegate* unmanaged[Stdcall]<nint, uint>)VTable(p)[2];
            fn(p);
        }
    }

    public static int GetDefaultAudioEndpoint(nint enumerator, int dataFlow, int role, out nint device)
    {
        nint d = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)VTable(enumerator)[4];
        int hr = fn(enumerator, dataFlow, role, &d);
        device = d;
        return hr;
    }

    public static int DeviceActivate(nint device, in Guid iid, uint clsCtx, out nint obj)
    {
        Guid copy = iid;
        nint p = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)VTable(device)[3];
        int hr = fn(device, &copy, clsCtx, 0, &p);
        obj = p;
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

    public static int AudioClientInitialize(nint client, int shareMode, uint flags, long bufferHns, long periodHns, in WaveFormatEx fmt)
    {
        WaveFormatEx copy = fmt;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormatEx*, nint, int>)VTable(client)[3];
        return fn(client, shareMode, flags, bufferHns, periodHns, &copy, 0);
    }

    public static int AudioClientGetBufferSize(nint client, out uint frames)
    {
        uint f = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(client)[4];
        int hr = fn(client, &f);
        frames = f;
        return hr;
    }

    public static int AudioClientGetCurrentPadding(nint client, out uint padding)
    {
        uint p = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(client)[6];
        int hr = fn(client, &p);
        padding = p;
        return hr;
    }

    public static int AudioClientStart(nint client) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)VTable(client)[10])(client);

    public static int AudioClientStop(nint client) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)VTable(client)[11])(client);

    public static int AudioClientGetService(nint client, in Guid iid, out nint service)
    {
        Guid copy = iid;
        nint s = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTable(client)[14];
        int hr = fn(client, &copy, &s);
        service = s;
        return hr;
    }

    public static int RenderClientGetBuffer(nint renderClient, uint frames, out byte* data)
    {
        byte* p = null;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, byte**, int>)VTable(renderClient)[3];
        int hr = fn(renderClient, frames, &p);
        data = p;
        return hr;
    }

    public static int RenderClientReleaseBuffer(nint renderClient, uint frames, uint flags) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)VTable(renderClient)[4])(renderClient, frames, flags);

    public static bool TryGetProcessStartTime(int pid, out long startTime)
    {
        startTime = 0;
        nint handle = OpenProcess(ProcessQueryLimitedInformation, 0, (uint)pid);
        if (handle == 0)
            return false;

        try
        {
            return GetProcessTimes(handle, out startTime, out _, out _, out _);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static List<int> GetAncestorPids(int startPid)
    {
        var map = new Dictionary<int, int>();
        nint snap = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snap != 0 && snap != -1)
        {
            try
            {
                ProcessEntry32W entry = default;
                entry.Size = (uint)sizeof(ProcessEntry32W);
                if (Process32FirstW(snap, &entry))
                {
                    do
                    {
                        map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                        entry.Size = (uint)sizeof(ProcessEntry32W);
                    }
                    while (Process32NextW(snap, &entry));
                }
            }
            finally
            {
                CloseHandle(snap);
            }
        }

        var result = new List<int>();
        var visited = new HashSet<int> { startPid };
        int current = startPid;
        while (map.TryGetValue(current, out int parent) && parent > 0 && visited.Add(parent))
        {
            result.Add(parent);
            current = parent;
        }

        return result;
    }

    public static string? GetDefaultRenderDeviceId()
    {
        string? result = null;
        var thread = new Thread(() =>
        {
            bool com = CoInitializeEx(0, CoInitMultiThreaded) >= 0;
            nint enumerator = 0;
            nint device = 0;
            nint idPtr = 0;
            try
            {
                Guid clsid = ClsidMMDeviceEnumerator;
                Guid iid = IidIMMDeviceEnumerator;
                if (CoCreateInstance(ref clsid, 0, ClsCtxAll, ref iid, out enumerator) < 0)
                    return;
                if (GetDefaultAudioEndpoint(enumerator, EDataFlowRender, ERoleConsole, out device) < 0 || device == 0)
                    return;
                if (DeviceGetId(device, out idPtr) >= 0 && idPtr != 0)
                    result = Marshal.PtrToStringUni(idPtr);
            }
            finally
            {
                if (idPtr != 0)
                    CoTaskMemFree(idPtr);
                SafeRelease(ref device);
                SafeRelease(ref enumerator);
                if (com)
                    CoUninitialize();
            }
        })
        { IsBackground = true };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return result;
    }
}

internal sealed unsafe class TonePlayer : IDisposable
{
    private const int SampleRate = 48_000;
    private static readonly float Amplitude = MathF.Pow(10f, -52f / 20f); // -52 dBFS (strictly <= -50 dBFS)

    private readonly CancellationTokenSource cts = new();
    private readonly ManualResetEventSlim ready = new(false);
    private readonly Thread thread;
    private double frequencyHz;
    private Exception? startError;

    public TonePlayer(double initialFrequencyHz)
    {
        frequencyHz = initialFrequencyHz;
        thread = new Thread(Run) { IsBackground = true, Name = "TonePlayer" };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.MTA);
    }

    public void Start()
    {
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(10));
        if (startError is not null)
            throw startError;
    }

    public void SetFrequency(double hz) => Volatile.Write(ref frequencyHz, hz);

    private void Run()
    {
        bool com = CheckWin32.CoInitializeEx(0, CheckWin32.CoInitMultiThreaded) >= 0;
        nint enumerator = 0;
        nint device = 0;
        nint audioClient = 0;
        nint renderClient = 0;
        bool started = false;

        try
        {
            Guid clsid = CheckWin32.ClsidMMDeviceEnumerator;
            Guid iid = CheckWin32.IidIMMDeviceEnumerator;
            CheckHr(CheckWin32.CoCreateInstance(ref clsid, 0, CheckWin32.ClsCtxAll, ref iid, out enumerator));
            CheckHr(CheckWin32.GetDefaultAudioEndpoint(enumerator, CheckWin32.EDataFlowRender, CheckWin32.ERoleConsole, out device));
            CheckHr(CheckWin32.DeviceActivate(device, CheckWin32.IidIAudioClient, CheckWin32.ClsCtxAll, out audioClient));

            var fmt = new CheckWin32.WaveFormatEx
            {
                FormatTag = CheckWin32.WaveFormatIeeeFloat,
                Channels = 2,
                SamplesPerSec = SampleRate,
                BitsPerSample = 32,
                BlockAlign = 8,
                AvgBytesPerSec = SampleRate * 8,
                CbSize = 0
            };

            CheckHr(CheckWin32.AudioClientInitialize(
                audioClient,
                CheckWin32.AudclntShareModeShared,
                CheckWin32.AudclntStreamFlagsAutoConvertPcm | CheckWin32.AudclntStreamFlagsSrcDefaultQuality,
                1_000_000, // 100 ms buffer
                0,
                fmt));

            CheckHr(CheckWin32.AudioClientGetBufferSize(audioClient, out uint bufferFrames));
            CheckHr(CheckWin32.AudioClientGetService(audioClient, CheckWin32.IidIAudioRenderClient, out renderClient));

            double phase = 0;
            FillBuffer(renderClient, bufferFrames, ref phase);
            CheckHr(CheckWin32.AudioClientStart(audioClient));
            started = true;
            ready.Set();

            while (!cts.IsCancellationRequested)
            {
                Thread.Sleep(10);
                if (CheckWin32.AudioClientGetCurrentPadding(audioClient, out uint padding) < 0)
                    break;

                uint available = bufferFrames > padding ? bufferFrames - padding : 0;
                if (available > 0)
                    FillBuffer(renderClient, available, ref phase);
            }
        }
        catch (Exception ex)
        {
            startError = ex;
            ready.Set();
        }
        finally
        {
            if (started && audioClient != 0)
                _ = CheckWin32.AudioClientStop(audioClient);
            CheckWin32.SafeRelease(ref renderClient);
            CheckWin32.SafeRelease(ref audioClient);
            CheckWin32.SafeRelease(ref device);
            CheckWin32.SafeRelease(ref enumerator);
            if (com)
                CheckWin32.CoUninitialize();
        }
    }

    private void FillBuffer(nint renderClient, uint frames, ref double phase)
    {
        if (CheckWin32.RenderClientGetBuffer(renderClient, frames, out byte* ptr) < 0 || ptr == null)
            return;

        double freq = Volatile.Read(ref frequencyHz);
        double step = 2.0 * Math.PI * freq / SampleRate;
        float* samples = (float*)ptr;

        for (uint i = 0; i < frames; i++)
        {
            float sample = Amplitude * (float)Math.Sin(phase);
            samples[i * 2] = sample;
            samples[i * 2 + 1] = sample;
            phase += step;
            if (phase >= 2.0 * Math.PI)
                phase -= 2.0 * Math.PI;
        }

        _ = CheckWin32.RenderClientReleaseBuffer(renderClient, frames, 0);
    }

    private static void CheckHr(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    public void Dispose()
    {
        cts.Cancel();
        if (thread.IsAlive)
            thread.Join(TimeSpan.FromSeconds(3));
        cts.Dispose();
        ready.Dispose();
    }
}
