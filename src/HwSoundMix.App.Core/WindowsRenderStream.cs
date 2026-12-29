using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HwSoundMix.App.Core;

internal static unsafe class WindowsPlaybackEnumerator
{
    public static IReadOnlyList<PlaybackEndpointCandidate> EnumerateActivePlaybackEndpoints()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Playback endpoint enumeration is only supported on Windows.");

        IReadOnlyList<PlaybackEndpointCandidate>? result = null;
        ExceptionDispatchInfo? captured = null;

        var thread = new Thread(() =>
        {
            int hr = RenderNative.CoInitializeEx(0, RenderNative.CoInitMultiThreaded);
            bool comInitialized = hr >= 0;
            try
            {
                if (hr < 0)
                    Marshal.ThrowExceptionForHR(hr);

                result = EnumerateOnMta();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                if (comInitialized)
                    RenderNative.CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "HwSoundMix.PlaybackEndpoints"
        };

        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.MTA);

        thread.Start();
        thread.Join();

        captured?.Throw();
        return result ?? [];
    }

    private static IReadOnlyList<PlaybackEndpointCandidate> EnumerateOnMta()
    {
        nint enumerator = 0;
        nint collection = 0;

        try
        {
            Guid clsid = RenderNative.ClsidMMDeviceEnumerator;
            Guid iid = RenderNative.IidIMMDeviceEnumerator;
            int hr = RenderNative.CoCreateInstance(ref clsid, 0, RenderNative.ClsCtxAll, ref iid, out enumerator);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            hr = RenderNative.EnumAudioEndpoints(
                enumerator,
                RenderNative.EDataFlowRender,
                RenderNative.DeviceStateActive,
                out collection);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            hr = RenderNative.DeviceCollectionGetCount(collection, out uint count);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            var list = new List<PlaybackEndpointCandidate>((int)count);
            for (uint i = 0; i < count; i++)
            {
                nint device = 0;
                nint store = 0;
                nint idPtr = 0;
                RenderNative.PropVariant pv = default;

                try
                {
                    if (RenderNative.DeviceCollectionItem(collection, i, out device) < 0 || device == 0)
                        continue;

                    if (RenderNative.DeviceGetId(device, out idPtr) < 0 || idPtr == 0)
                        continue;

                    string? id = Marshal.PtrToStringUni(idPtr);
                    if (!DestinationValidator.IsValidDeviceId(id))
                        continue;

                    string? friendlyName = null;
                    if (RenderNative.DeviceOpenPropertyStore(device, RenderNative.StgmRead, out store) >= 0 && store != 0)
                    {
                        if (RenderNative.PropertyStoreGetValue(store, RenderNative.PKeyDeviceFriendlyName, out pv) >= 0 &&
                            pv.Vt == RenderNative.VtLpWstr &&
                            pv.Data1 != 0)
                        {
                            friendlyName = Marshal.PtrToStringUni(pv.Data1);
                        }
                    }

                    list.Add(new PlaybackEndpointCandidate(id, friendlyName));
                }
                finally
                {
                    if (pv.Vt != 0)
                        _ = RenderNative.PropVariantClear(ref pv);
                    if (idPtr != 0)
                        RenderNative.CoTaskMemFree(idPtr);
                    RenderNative.SafeRelease(ref store);
                    RenderNative.SafeRelease(ref device);
                }
            }

            return list;
        }
        finally
        {
            RenderNative.SafeRelease(ref collection);
            RenderNative.SafeRelease(ref enumerator);
        }
    }
}

internal sealed unsafe class WindowsRenderStream : IRenderStream
{
    private nint device;
    private nint audioClient;
    private nint renderClient;
    private nint audioEvent;
    private bool comInitialized;
    private int ownerThreadId;
    private int stickyReleaseError;

    public int LastWaitError { get; private set; }

    public RenderOpResult Open(RenderStreamOpenRequest request)
    {
        if (!OperatingSystem.IsWindows())
            return RenderOpResult.Fail(RenderNative.EFail);

        if (!DestinationValidator.IsValidDeviceId(request.DeviceId))
            return RenderOpResult.Fail(RenderNative.EInvalidArg);

        ownerThreadId = Environment.CurrentManagedThreadId;

        int hr = RenderNative.CoInitializeEx(0, RenderNative.CoInitMultiThreaded);
        if (hr < 0)
            return RenderOpResult.Fail(hr);
        comInitialized = true;

        nint enumerator = 0;
        nint endpoint = 0;
        nint actualIdPtr = 0;
        bool openSucceeded = false;

        try
        {
            try
            {
                Guid clsid = RenderNative.ClsidMMDeviceEnumerator;
                Guid iid = RenderNative.IidIMMDeviceEnumerator;
                hr = RenderNative.CoCreateInstance(ref clsid, 0, RenderNative.ClsCtxAll, ref iid, out enumerator);
                if (hr < 0)
                    return RenderOpResult.FromHResult(hr);

                hr = RenderNative.GetDevice(enumerator, request.DeviceId, out device);
                if (hr < 0 || device == 0)
                    return RenderOpResult.FromHResult(hr < 0 ? hr : RenderNative.ENotFound);

                hr = RenderNative.DeviceGetId(device, out actualIdPtr);
                if (hr < 0 || actualIdPtr == 0)
                    return RenderOpResult.FromHResult(hr < 0 ? hr : RenderNative.EPointer);

                string? actualId = Marshal.PtrToStringUni(actualIdPtr);
                if (!string.Equals(actualId, request.DeviceId, StringComparison.OrdinalIgnoreCase))
                    return RenderOpResult.Fail(RenderNative.EInvalidArg);

                hr = RenderNative.QueryInterface(device, RenderNative.IidIMMEndpoint, out endpoint);
                if (hr < 0 || endpoint == 0)
                    return RenderOpResult.FromHResult(hr < 0 ? hr : RenderNative.EPointer);

                hr = RenderNative.EndpointGetDataFlow(endpoint, out int dataFlow);
                if (hr < 0)
                    return RenderOpResult.FromHResult(hr);
                if (dataFlow != RenderNative.EDataFlowRender)
                    return RenderOpResult.Fail(RenderNative.EInvalidArg);

                hr = RenderNative.DeviceGetState(device, out uint state);
                if (hr < 0)
                    return RenderOpResult.FromHResult(hr);
                if (state != RenderNative.DeviceStateActive)
                    return RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated);

                hr = RenderNative.DeviceActivate(device, RenderNative.IidIAudioClient, RenderNative.ClsCtxAll, out audioClient);
                if (hr < 0 || audioClient == 0)
                    return RenderOpResult.FromHResult(hr < 0 ? hr : RenderNative.EPointer);

                var format = new RenderNative.WaveFormatEx
                {
                    FormatTag = RenderNative.WaveFormatIeeeFloat,
                    Channels = checked((ushort)request.Channels),
                    SamplesPerSec = checked((uint)request.SampleRate),
                    BitsPerSample = checked((ushort)request.BitsPerSample),
                    BlockAlign = checked((ushort)request.BlockAlign),
                    AvgBytesPerSec = checked((uint)request.AvgBytesPerSec),
                    CbSize = 0
                };

                hr = RenderNative.AudioClientInitialize(
                    audioClient,
                    request.ShareMode,
                    request.StreamFlags,
                    request.BufferDurationHns,
                    request.PeriodicityHns,
                    format);
                if (hr < 0)
                    return RenderOpResult.FromHResult(hr);

                audioEvent = RenderNative.CreateEventW(0, manualReset: 0, initialState: 0, name: null);
                if (audioEvent == 0)
                    return RenderOpResult.Fail(RenderNative.FromWin32(Marshal.GetLastPInvokeError()));

                hr = RenderNative.AudioClientSetEventHandle(audioClient, audioEvent);
                if (hr < 0)
                    return RenderOpResult.FromHResult(hr);

                hr = RenderNative.AudioClientGetService(audioClient, RenderNative.IidIAudioRenderClient, out renderClient);
                if (hr < 0 || renderClient == 0)
                    return RenderOpResult.FromHResult(hr < 0 ? hr : RenderNative.EPointer);

                openSucceeded = true;
                return RenderOpResult.Ok;
            }
            finally
            {
                // Always release local COM references and CoTaskMem allocations BEFORE CoUninitialize.
                if (actualIdPtr != 0)
                    RenderNative.CoTaskMemFree(actualIdPtr);
                RenderNative.SafeRelease(ref endpoint);
                RenderNative.SafeRelease(ref enumerator);
            }
        }
        finally
        {
            if (!openSucceeded)
                _ = ReleaseAll();
        }
    }

    public RenderOpResult GetState()
    {
        EnsureOwnerThread();
        if (device == 0)
            return RenderOpResult.Fail(RenderNative.EUnexpected);

        int hr = RenderNative.DeviceGetState(device, out uint state);
        if (hr < 0)
            return RenderOpResult.FromHResult(hr);

        return state == RenderNative.DeviceStateActive
            ? RenderOpResult.Ok
            : RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated);
    }

    public RenderOpResult GetBufferSize(out int bufferFrames)
    {
        EnsureOwnerThread();
        bufferFrames = 0;
        if (audioClient == 0)
            return RenderOpResult.Fail(RenderNative.EUnexpected);

        int hr = RenderNative.AudioClientGetBufferSize(audioClient, out uint frames);
        if (hr < 0)
            return RenderOpResult.FromHResult(hr);

        if (frames == 0 || (ulong)frames * 8UL > int.MaxValue)
            return RenderOpResult.Fail(RenderNative.EInvalidArg);

        bufferFrames = (int)frames;
        return RenderOpResult.Ok;
    }

    public RenderOpResult GetCurrentPadding(out int paddingFrames)
    {
        EnsureOwnerThread();
        paddingFrames = 0;
        if (audioClient == 0)
            return RenderOpResult.Fail(RenderNative.EUnexpected);

        int hr = RenderNative.AudioClientGetCurrentPadding(audioClient, out uint frames);
        if (hr < 0)
            return RenderOpResult.FromHResult(hr);

        if (frames > int.MaxValue)
            return RenderOpResult.Fail(RenderNative.EUnexpected);

        paddingFrames = (int)frames;
        return RenderOpResult.Ok;
    }

    public RenderOpResult GetBuffer(int framesRequested, out Span<float> stereoBuffer)
    {
        EnsureOwnerThread();
        stereoBuffer = Span<float>.Empty;
        if (renderClient == 0 || framesRequested <= 0 || (long)framesRequested * 8L > int.MaxValue)
            return RenderOpResult.Fail(RenderNative.EInvalidArg);

        int hr = RenderNative.RenderClientGetBuffer(renderClient, (uint)framesRequested, out byte* data);
        if (hr < 0)
            return RenderOpResult.FromHResult(hr);
        if (data == null)
            return RenderOpResult.Fail(RenderNative.EPointer);

        stereoBuffer = new Span<float>(data, checked(framesRequested * 2));
        return RenderOpResult.Ok;
    }

    public RenderOpResult ReleaseBuffer(int framesWritten, bool silent)
    {
        EnsureOwnerThread();
        if (renderClient == 0 || framesWritten < 0)
            return RenderOpResult.Fail(RenderNative.EInvalidArg);

        uint flags = silent && framesWritten > 0 ? RenderNative.AudclntBufferFlagsSilent : 0u;
        int hr = RenderNative.RenderClientReleaseBuffer(renderClient, (uint)framesWritten, flags);
        return RenderOpResult.FromHResult(hr);
    }

    public RenderOpResult Start()
    {
        EnsureOwnerThread();
        if (audioClient == 0)
            return RenderOpResult.Fail(RenderNative.EUnexpected);

        return RenderOpResult.FromHResult(RenderNative.AudioClientStart(audioClient));
    }

    public RenderOpResult Stop()
    {
        EnsureOwnerThread();
        if (audioClient == 0)
            return RenderOpResult.Fail(RenderNative.EUnexpected);

        return RenderOpResult.FromHResult(RenderNative.AudioClientStop(audioClient));
    }

    public RenderOpResult Reset()
    {
        EnsureOwnerThread();
        if (audioClient == 0)
            return RenderOpResult.Fail(RenderNative.EUnexpected);

        return RenderOpResult.FromHResult(RenderNative.AudioClientReset(audioClient));
    }

    public RenderWaitResult Wait(WaitHandle stopSignal, int timeoutMs)
    {
        EnsureOwnerThread();
        LastWaitError = 0;

        if (audioEvent == 0)
        {
            LastWaitError = RenderNative.EUnexpected;
            return RenderWaitResult.Error;
        }

        SafeWaitHandle stopSafeHandle = stopSignal.SafeWaitHandle;
        bool addedRef = false;
        try
        {
            stopSafeHandle.DangerousAddRef(ref addedRef);
            nint* handles = stackalloc nint[2];
            handles[0] = stopSafeHandle.DangerousGetHandle(); // Priority 0: Stop
            handles[1] = audioEvent;                          // Priority 1: RenderEvent

            uint waitMs = timeoutMs <= 0 ? 0u : (uint)timeoutMs;
            uint res = RenderNative.WaitForMultipleObjects(2, handles, waitAll: 0, waitMs);
            if (res == RenderNative.WaitObject0)
                return RenderWaitResult.StopRequested;
            if (res == RenderNative.WaitObject0 + 1)
                return RenderWaitResult.RenderEvent;
            if (res == RenderNative.WaitTimeout)
                return RenderWaitResult.TimedOut;

            LastWaitError = RenderNative.FromWin32(Marshal.GetLastPInvokeError());
            return RenderWaitResult.Error;
        }
        finally
        {
            if (addedRef)
                stopSafeHandle.DangerousRelease();
        }
    }

    public RenderReleaseResult ReleaseAll()
    {
        if (ownerThreadId != 0)
            EnsureOwnerThread();

        RenderNative.SafeRelease(ref renderClient);
        RenderNative.SafeRelease(ref audioClient);
        RenderNative.SafeRelease(ref device);

        int closeError = 0;
        if (audioEvent != 0)
        {
            nint ev = audioEvent;
            audioEvent = 0;
            if (!RenderNative.CloseHandle(ev))
                closeError = RenderNative.FromWin32(Marshal.GetLastPInvokeError());
        }

        if (comInitialized)
        {
            comInitialized = false;
            RenderNative.CoUninitialize();
        }

        if (closeError != 0 && stickyReleaseError == 0)
            stickyReleaseError = closeError;

        bool allReleased = renderClient == 0 && audioClient == 0 && device == 0 && audioEvent == 0 && !comInitialized;
        return allReleased && stickyReleaseError == 0
            ? RenderReleaseResult.Confirmed
            : RenderReleaseResult.Incomplete(stickyReleaseError != 0 ? stickyReleaseError : RenderNative.EFail);
    }

    private void EnsureOwnerThread()
    {
        if (ownerThreadId != 0 && Environment.CurrentManagedThreadId != ownerThreadId)
            throw new InvalidOperationException("WindowsRenderStream must only be accessed from its owning thread.");
    }
}
