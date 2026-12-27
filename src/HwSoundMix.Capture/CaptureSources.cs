using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace HwSoundMix.Capture;

public static unsafe class CaptureSources
{
    public static bool SupportsApps => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    public static IReadOnlyList<Microphone> GetMicrophones()
    {
        EnsureWindows(OperatingSystem.IsWindows());
        return RunOnMtaThread(GetMicrophonesOnMta);
    }

    public static IReadOnlyList<PlayingApp> GetApps()
    {
        EnsureAppsSupported(SupportsApps);
        return RunOnMtaThread(GetAppsOnMta);
    }

    public static ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second)
    {
        EnsureWindows(OperatingSystem.IsWindows());
        if (first.ProcessId <= 0)
            throw new ArgumentException("Process ID must be positive.", nameof(first));
        if (second.ProcessId <= 0)
            throw new ArgumentException("Process ID must be positive.", nameof(second));
        if (first == second)
            return ProcessRelation.Unrelated;

        if (!WindowsProcessSnapshot.TryBuildProcessMap([first.ProcessId, second.ProcessId], out Dictionary<int, ProcessNode> processMap))
            return ProcessRelation.Unknown;

        return ProcessTree.GetRelation(first, second, processMap);
    }

    internal static void EnsureWindows(bool isWindows)
    {
        if (!isWindows)
            throw new PlatformNotSupportedException("Audio capture is only supported on Windows.");
    }

    internal static void EnsureAppsSupported(bool supportsApps)
    {
        if (!supportsApps)
            throw new PlatformNotSupportedException("Process loopback capture requires Windows build 20348 or later.");
    }

    private static T RunOnMtaThread<T>(Func<T> action)
    {
        T? result = default;
        ExceptionDispatchInfo? captured = null;

        var thread = new Thread(() =>
        {
            int hr = Win32Native.CoInitializeEx(0, Win32Native.CoInitMultiThreaded);
            bool comInitialized = hr >= 0;
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                if (comInitialized)
                    Win32Native.CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "HwSoundMix.CaptureSources"
        };

        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.MTA);

        thread.Start();
        thread.Join();

        captured?.Throw();
        return result!;
    }

    private static IReadOnlyList<Microphone> GetMicrophonesOnMta()
    {
        nint enumerator = 0;
        nint collection = 0;

        try
        {
            Guid clsid = Win32Native.ClsidMMDeviceEnumerator;
            Guid iid = Win32Native.IidIMMDeviceEnumerator;
            int hr = Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.ClsCtxAll, ref iid, out enumerator);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            hr = Win32Native.EnumAudioEndpoints(
                enumerator,
                Win32Native.EDataFlowCapture,
                Win32Native.DeviceStateActive,
                out collection);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            hr = Win32Native.DeviceCollectionGetCount(collection, out uint count);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            var list = new List<Microphone>((int)count);
            for (uint i = 0; i < count; i++)
            {
                nint device = 0;
                nint store = 0;
                nint idPtr = 0;
                Win32Native.PropVariant pv = default;

                try
                {
                    if (Win32Native.DeviceCollectionItem(collection, i, out device) < 0 || device == 0)
                        continue;

                    if (Win32Native.DeviceGetId(device, out idPtr) < 0 || idPtr == 0)
                        continue;

                    string? id = Marshal.PtrToStringUni(idPtr);
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    string name = id;
                    if (Win32Native.DeviceOpenPropertyStore(device, Win32Native.StgmRead, out store) >= 0 && store != 0)
                    {
                        if (Win32Native.PropertyStoreGetValue(store, Win32Native.PKeyDeviceFriendlyName, out pv) >= 0 &&
                            pv.Vt == Win32Native.VtLpWstr &&
                            pv.Data1 != 0)
                        {
                            string? friendly = Marshal.PtrToStringUni(pv.Data1);
                            if (!string.IsNullOrEmpty(friendly))
                                name = friendly;
                        }
                    }

                    list.Add(new Microphone(id, name));
                }
                finally
                {
                    if (pv.Vt != 0)
                        _ = Win32Native.PropVariantClear(ref pv);
                    if (idPtr != 0)
                        Win32Native.CoTaskMemFree(idPtr);
                    Win32Native.SafeRelease(ref store);
                    Win32Native.SafeRelease(ref device);
                }
            }

            return list;
        }
        finally
        {
            Win32Native.SafeRelease(ref collection);
            Win32Native.SafeRelease(ref enumerator);
        }
    }

    private static IReadOnlyList<PlayingApp> GetAppsOnMta()
    {
        nint enumerator = 0;
        nint collection = 0;
        var sessionPids = new List<int>();

        try
        {
            Guid clsid = Win32Native.ClsidMMDeviceEnumerator;
            Guid iid = Win32Native.IidIMMDeviceEnumerator;
            int hr = Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.ClsCtxAll, ref iid, out enumerator);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            hr = Win32Native.EnumAudioEndpoints(
                enumerator,
                Win32Native.EDataFlowRender,
                Win32Native.DeviceStateActive,
                out collection);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            hr = Win32Native.DeviceCollectionGetCount(collection, out uint deviceCount);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            for (uint d = 0; d < deviceCount; d++)
            {
                nint device = 0;
                nint manager = 0;
                nint sessionEnum = 0;

                try
                {
                    if (Win32Native.DeviceCollectionItem(collection, d, out device) < 0 || device == 0)
                        continue;

                    if (Win32Native.DeviceActivate(device, Win32Native.IidIAudioSessionManager2, Win32Native.ClsCtxAll, out manager) < 0 ||
                        manager == 0)
                        continue;

                    if (Win32Native.SessionManagerGetEnumerator(manager, out sessionEnum) < 0 || sessionEnum == 0)
                        continue;

                    if (Win32Native.SessionEnumeratorGetCount(sessionEnum, out int sessionCount) < 0)
                        continue;

                    for (int s = 0; s < sessionCount; s++)
                    {
                        nint control = 0;
                        nint control2 = 0;
                        try
                        {
                            if (Win32Native.SessionEnumeratorGetSession(sessionEnum, s, out control) < 0 || control == 0)
                                continue;

                            if (Win32Native.SessionControlGetState(control, out int state) < 0 ||
                                state == Win32Native.AudioSessionStateExpired)
                                continue;

                            if (Win32Native.QueryInterface(control, Win32Native.IidIAudioSessionControl2, out control2) < 0 ||
                                control2 == 0)
                                continue;

                            if (Win32Native.SessionControl2IsSystemSoundsSession(control2) == CaptureHResult.S_OK)
                                continue;

                            int pidHr = Win32Native.SessionControl2GetProcessId(control2, out uint pid);
                            if (pidHr >= 0 && pid > 0)
                                sessionPids.Add((int)pid);
                        }
                        finally
                        {
                            Win32Native.SafeRelease(ref control2);
                            Win32Native.SafeRelease(ref control);
                        }
                    }
                }
                finally
                {
                    Win32Native.SafeRelease(ref sessionEnum);
                    Win32Native.SafeRelease(ref manager);
                    Win32Native.SafeRelease(ref device);
                }
            }
        }
        finally
        {
            Win32Native.SafeRelease(ref collection);
            Win32Native.SafeRelease(ref enumerator);
        }

        if (sessionPids.Count == 0)
            return [];

        Dictionary<int, ProcessNode> processMap = WindowsProcessSnapshot.BuildProcessMap(sessionPids);
        return ProcessTree.CollectApps(sessionPids, Environment.ProcessId, processMap);
    }
}
