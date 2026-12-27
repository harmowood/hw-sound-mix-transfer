using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HwSoundMix.Mixing;
using Microsoft.Win32.SafeHandles;

namespace HwSoundMix.Capture;

internal abstract unsafe class WindowsWasapiStreamBase : ICaptureStream
{
    protected const long BufferDurationHns = 2_000_000; // 200 ms

    protected nint AudioClient;
    protected nint CaptureClient;
    protected nint AudioEvent;
    protected nint ProcessHandle;
    protected nint Device;
    private bool started;

    protected static Win32Native.WaveFormatEx CreateTargetFormat() => new()
    {
        FormatTag = Win32Native.WaveFormatIeeeFloat,
        Channels = 2,
        SamplesPerSec = MixFormat.SampleRate,
        BitsPerSample = 32,
        BlockAlign = 8,
        AvgBytesPerSec = MixFormat.SampleRate * 8,
        CbSize = 0
    };

    protected StreamError InitializeAudioClient(uint streamFlags)
    {
        Win32Native.WaveFormatEx format = CreateTargetFormat();
        int hr = Win32Native.AudioClientInitialize(
            AudioClient,
            Win32Native.AudclntShareModeShared,
            streamFlags,
            BufferDurationHns,
            0,
            format);
        if (hr < 0)
            return StreamError.FromHResult(hr);

        AudioEvent = Win32Native.CreateEventW(0, 0, 0, null);
        if (AudioEvent == 0)
            return StreamError.FromHResult(CaptureHResult.FromWin32(Marshal.GetLastPInvokeError()));

        hr = Win32Native.AudioClientSetEventHandle(AudioClient, AudioEvent);
        if (hr < 0)
            return StreamError.FromHResult(hr);

        hr = Win32Native.AudioClientGetService(AudioClient, Win32Native.IidIAudioCaptureClient, out CaptureClient);
        if (hr < 0)
            return StreamError.FromHResult(hr);

        return StreamError.None;
    }

    public abstract StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout);

    public StreamError Start()
    {
        int hr = Win32Native.AudioClientStart(AudioClient);
        if (hr < 0)
            return StreamError.FromHResult(hr);

        started = true;
        return StreamError.None;
    }

    public CaptureWaitResult Wait(WaitHandle stopSignal, TimeSpan timeout, out StreamError error)
    {
        error = StreamError.None;
        SafeWaitHandle stopSafeHandle = stopSignal.SafeWaitHandle;
        bool addedRef = false;

        try
        {
            stopSafeHandle.DangerousAddRef(ref addedRef);
            nint stopRaw = stopSafeHandle.DangerousGetHandle();

            uint timeoutMs = timeout <= TimeSpan.Zero ? 0u : (uint)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
            nint* handles = stackalloc nint[3];
            uint count;
            uint audioIndex;

            handles[0] = stopRaw;
            if (ProcessHandle != 0)
            {
                handles[1] = ProcessHandle;
                handles[2] = AudioEvent;
                count = 3;
                audioIndex = 2;
            }
            else
            {
                handles[1] = AudioEvent;
                count = 2;
                audioIndex = 1;
            }

            uint result = Win32Native.WaitForMultipleObjects(count, handles, 0, timeoutMs);
            if (result == Win32Native.WaitObject0)
                return CaptureWaitResult.StopRequested;
            if (ProcessHandle != 0 && result == Win32Native.WaitObject0 + 1)
                return CaptureWaitResult.ProcessExited;
            if (result == Win32Native.WaitObject0 + audioIndex)
                return CaptureWaitResult.DataReady;
            if (result == Win32Native.WaitTimeout)
                return CaptureWaitResult.TimedOut;

            error = StreamError.FromHResult(CaptureHResult.FromWin32(Marshal.GetLastPInvokeError()));
            return CaptureWaitResult.Error;
        }
        finally
        {
            if (addedRef)
                stopSafeHandle.DangerousRelease();
        }
    }

    public TimeoutProbeResult ProbeOnTimeout(out StreamError error)
    {
        error = StreamError.None;

        if (ProcessHandle != 0 &&
            Win32Native.WaitForSingleObject(ProcessHandle, 0) == Win32Native.WaitObject0)
        {
            error = new StreamError(StreamErrorKind.ProcessExitedOrStartTimeMismatch);
            return TimeoutProbeResult.Lost;
        }

        if (Device != 0)
        {
            int stateHr = Win32Native.DeviceGetState(Device, out uint state);
            if (stateHr < 0)
            {
                error = StreamError.FromHResult(stateHr);
                return stateHr == CaptureHResult.AudclntDeviceInvalidated
                    ? TimeoutProbeResult.Lost
                    : TimeoutProbeResult.Error;
            }

            if (state != Win32Native.DeviceStateActive)
            {
                error = new StreamError(StreamErrorKind.DeviceNotActive);
                return TimeoutProbeResult.Lost;
            }
        }

        int hr = Win32Native.CaptureClientGetNextPacketSize(CaptureClient, out uint nextFrames);
        if (hr < 0)
        {
            error = StreamError.FromHResult(hr);
            return hr == CaptureHResult.AudclntDeviceInvalidated
                ? TimeoutProbeResult.Lost
                : TimeoutProbeResult.Error;
        }

        return nextFrames > 0 ? TimeoutProbeResult.HasData : TimeoutProbeResult.NoData;
    }

    public PacketResult GetPacket(out CapturePacket packet, out StreamError error)
    {
        int hr = Win32Native.CaptureClientGetBuffer(CaptureClient, out byte* data, out uint frames, out uint flags);
        if (hr == CaptureHResult.AudclntBufferEmpty)
        {
            packet = default;
            error = StreamError.None;
            return PacketResult.Empty;
        }

        if (hr < 0)
        {
            packet = default;
            error = StreamError.FromHResult(hr);
            return PacketResult.Error;
        }

        bool silent = (flags & Win32Native.AudclntBufferFlagsSilent) != 0;
        bool discontinuity = (flags & Win32Native.AudclntBufferFlagsDataDiscontinuity) != 0;
        int frameCount = checked((int)frames);
        ReadOnlySpan<byte> span = !silent && frameCount > 0 && data != null
            ? new ReadOnlySpan<byte>(data, checked(frameCount * 8))
            : ReadOnlySpan<byte>.Empty;

        packet = new CapturePacket(span, frameCount, silent, discontinuity);
        error = StreamError.None;
        return PacketResult.Packet;
    }

    public StreamError ReleasePacket(int frames)
    {
        int hr = Win32Native.CaptureClientReleaseBuffer(CaptureClient, checked((uint)frames));
        return hr < 0 ? StreamError.FromHResult(hr) : StreamError.None;
    }

    public void Close()
    {
        if (started && AudioClient != 0)
        {
            _ = Win32Native.AudioClientStop(AudioClient);
            started = false;
        }

        Win32Native.SafeRelease(ref CaptureClient);
        Win32Native.SafeRelease(ref AudioClient);
        Win32Native.SafeRelease(ref Device);

        if (AudioEvent != 0)
        {
            Win32Native.CloseHandle(AudioEvent);
            AudioEvent = 0;
        }

        if (ProcessHandle != 0)
        {
            Win32Native.CloseHandle(ProcessHandle);
            ProcessHandle = 0;
        }
    }
}

internal sealed unsafe class WindowsMicrophoneStream : WindowsWasapiStreamBase
{
    private readonly string deviceId;

    public WindowsMicrophoneStream(string deviceId)
    {
        this.deviceId = deviceId;
    }

    public override StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout)
    {
        nint enumerator = 0;
        nint endpoint = 0;

        try
        {
            Guid clsid = Win32Native.ClsidMMDeviceEnumerator;
            Guid iid = Win32Native.IidIMMDeviceEnumerator;
            int hr = Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.ClsCtxAll, ref iid, out enumerator);
            if (hr < 0)
                return StreamError.FromHResult(hr);

            if (isStopRequested())
                return StreamError.None;

            hr = Win32Native.GetDevice(enumerator, deviceId, out Device);
            if (hr == CaptureHResult.E_NOTFOUND)
                return new StreamError(StreamErrorKind.DeviceNotFound);
            if (hr < 0)
                return StreamError.FromHResult(hr);

            hr = Win32Native.QueryInterface(Device, Win32Native.IidIMMEndpoint, out endpoint);
            if (hr < 0)
            {
                Close();
                return StreamError.FromHResult(hr);
            }

            hr = Win32Native.EndpointGetDataFlow(endpoint, out int dataFlow);
            if (hr < 0)
            {
                Close();
                return StreamError.FromHResult(hr);
            }

            if (dataFlow != Win32Native.EDataFlowCapture)
            {
                Close();
                return new StreamError(StreamErrorKind.InvalidTarget);
            }

            hr = Win32Native.DeviceGetState(Device, out uint state);
            if (hr < 0)
            {
                Close();
                return StreamError.FromHResult(hr);
            }

            if (state != Win32Native.DeviceStateActive)
            {
                Close();
                return new StreamError(StreamErrorKind.DeviceNotActive);
            }

            if (isStopRequested())
            {
                Close();
                return StreamError.None;
            }

            hr = Win32Native.DeviceActivate(Device, Win32Native.IidIAudioClient, Win32Native.ClsCtxAll, out AudioClient);
            if (hr < 0)
            {
                Close();
                return StreamError.FromHResult(hr);
            }

            StreamError initErr = InitializeAudioClient(
                Win32Native.AudclntStreamFlagsEventCallback |
                Win32Native.AudclntStreamFlagsAutoConvertPcm |
                Win32Native.AudclntStreamFlagsSrcDefaultQuality);
            if (initErr.IsError)
            {
                Close();
                return initErr;
            }

            return StreamError.None;
        }
        finally
        {
            Win32Native.SafeRelease(ref endpoint);
            Win32Native.SafeRelease(ref enumerator);
        }
    }
}

internal sealed unsafe class WindowsAppLoopbackStream : WindowsWasapiStreamBase
{
    private readonly ProcessKey target;

    public WindowsAppLoopbackStream(ProcessKey target)
    {
        this.target = target;
    }

    public override StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout)
    {
        ProcessHandle = Win32Native.OpenProcess(
            Win32Native.ProcessQueryLimitedInformation | Win32Native.Synchronize,
            0,
            (uint)target.ProcessId);
        if (ProcessHandle == 0)
        {
            int win32 = Marshal.GetLastPInvokeError();
            return win32 == CaptureHResult.Win32ErrorInvalidParameter
                ? new StreamError(StreamErrorKind.OpenProcessInvalidParameter)
                : StreamError.FromHResult(CaptureHResult.FromWin32(win32));
        }

        if (!Win32Native.GetProcessTimes(ProcessHandle, out long creationTime, out _, out _, out _))
        {
            int win32 = Marshal.GetLastPInvokeError();
            Close();
            return StreamError.FromHResult(CaptureHResult.FromWin32(win32));
        }

        if (creationTime != target.StartTime ||
            Win32Native.WaitForSingleObject(ProcessHandle, 0) == Win32Native.WaitObject0)
        {
            Close();
            return new StreamError(StreamErrorKind.ProcessExitedOrStartTimeMismatch);
        }

        Dictionary<int, ProcessNode> processMap = WindowsProcessSnapshot.BuildProcessMap([target.ProcessId]);
        if (ProcessTree.IsSelfOrAncestor(target, Environment.ProcessId, processMap))
        {
            Close();
            return new StreamError(StreamErrorKind.InvalidTarget);
        }

        if (isStopRequested())
        {
            Close();
            return StreamError.None;
        }

        var waiter = new ActivationWaiter<nint>(ptr => Win32Native.Release(ptr));
        nint handlerPtr = AgileActivationHandler.Create(waiter);
        nint asyncOp = 0;

        try
        {
            var activationParams = new Win32Native.AudioClientActivationParams
            {
                ActivationType = Win32Native.AudioClientActivationTypeProcessLoopback,
                ProcessLoopbackParams = new Win32Native.AudioClientProcessLoopbackParams
                {
                    TargetProcessId = (uint)target.ProcessId,
                    ProcessLoopbackMode = Win32Native.ProcessLoopbackModeIncludeTargetProcessTree
                }
            };

            var propVariant = new Win32Native.PropVariantBlob
            {
                Vt = Win32Native.VtBlob,
                CbSize = (uint)sizeof(Win32Native.AudioClientActivationParams),
                PBlobData = (nint)(&activationParams)
            };

            Guid iidAudioClient = Win32Native.IidIAudioClient;
            int hr = Win32Native.ActivateAudioInterfaceAsync(
                Win32Native.VirtualAudioDeviceProcessLoopback,
                ref iidAudioClient,
                &propVariant,
                handlerPtr,
                out asyncOp);

            if (hr < 0)
            {
                waiter.Abandon();
                Close();
                return StreamError.FromHResult(hr);
            }

            ActivationWaitStatus waitStatus = waiter.Wait(
                stopSignal,
                openTimeout,
                out int activateHr,
                out nint clientPtr,
                out bool hasClient);

            if (waitStatus == ActivationWaitStatus.Stopped)
            {
                Close();
                return StreamError.None;
            }

            if (waitStatus == ActivationWaitStatus.TimedOut)
            {
                Close();
                return new StreamError(StreamErrorKind.Timeout);
            }

            if (activateHr < 0)
            {
                if (hasClient && clientPtr != 0)
                    Win32Native.Release(clientPtr);
                Close();
                return StreamError.FromHResult(activateHr);
            }

            if (!hasClient || clientPtr == 0)
            {
                Close();
                return StreamError.FromHResult(CaptureHResult.E_POINTER);
            }

            AudioClient = clientPtr;
        }
        finally
        {
            Win32Native.SafeRelease(ref asyncOp);
            Win32Native.Release(handlerPtr);
        }

        if (isStopRequested())
        {
            Close();
            return StreamError.None;
        }

        StreamError initErr = InitializeAudioClient(
            Win32Native.AudclntStreamFlagsLoopback |
            Win32Native.AudclntStreamFlagsEventCallback |
            Win32Native.AudclntStreamFlagsAutoConvertPcm |
            Win32Native.AudclntStreamFlagsSrcDefaultQuality);
        if (initErr.IsError)
        {
            Close();
            return initErr;
        }

        return StreamError.None;
    }

    private static class AgileActivationHandler
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ComObject
        {
            public nint VTable;
            public int RefCount;
            public nint GcHandle;
        }

        private static readonly nint SharedVTable = AllocateVTable();

        private static nint AllocateVTable()
        {
            nint* vtable = (nint*)NativeMemory.Alloc(4, (nuint)sizeof(nint));
            vtable[0] = (nint)(delegate* unmanaged[Stdcall]<ComObject*, Guid*, nint*, int>)&QueryInterface;
            vtable[1] = (nint)(delegate* unmanaged[Stdcall]<ComObject*, uint>)&AddRef;
            vtable[2] = (nint)(delegate* unmanaged[Stdcall]<ComObject*, uint>)&Release;
            vtable[3] = (nint)(delegate* unmanaged[Stdcall]<ComObject*, nint, int>)&ActivateCompleted;
            return (nint)vtable;
        }

        public static nint Create(ActivationWaiter<nint> waiter)
        {
            ComObject* obj = (ComObject*)NativeMemory.Alloc((nuint)sizeof(ComObject));
            obj->VTable = SharedVTable;
            obj->RefCount = 1;
            obj->GcHandle = GCHandle.ToIntPtr(GCHandle.Alloc(waiter));
            return (nint)obj;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(ComObject* self, Guid* riid, nint* ppv)
        {
            if (ppv == null)
                return CaptureHResult.E_POINTER;

            Guid iid = *riid;
            if (iid == Win32Native.IidIUnknown ||
                iid == Win32Native.IidIActivateAudioInterfaceCompletionHandler ||
                iid == Win32Native.IidIAgileObject)
            {
                *ppv = (nint)self;
                Interlocked.Increment(ref self->RefCount);
                return CaptureHResult.S_OK;
            }

            *ppv = 0;
            return CaptureHResult.E_NOINTERFACE;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(ComObject* self) =>
            (uint)Interlocked.Increment(ref self->RefCount);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release(ComObject* self)
        {
            int count = Interlocked.Decrement(ref self->RefCount);
            if (count == 0)
            {
                GCHandle.FromIntPtr(self->GcHandle).Free();
                NativeMemory.Free(self);
            }

            return (uint)count;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ActivateCompleted(ComObject* self, nint operation)
        {
            var waiter = (ActivationWaiter<nint>)GCHandle.FromIntPtr(self->GcHandle).Target!;
            nint unknownPtr = 0;
            nint audioClientPtr = 0;

            try
            {
                int opHr = Win32Native.AsyncOperationGetActivateResult(operation, out int activateHr, out unknownPtr);
                if (opHr < 0)
                {
                    waiter.Complete(opHr, 0, false);
                    return CaptureHResult.S_OK;
                }

                if (activateHr < 0)
                {
                    Win32Native.SafeRelease(ref unknownPtr);
                    waiter.Complete(activateHr, 0, false);
                    return CaptureHResult.S_OK;
                }

                if (unknownPtr == 0)
                {
                    waiter.Complete(CaptureHResult.E_POINTER, 0, false);
                    return CaptureHResult.S_OK;
                }

                int qiHr = Win32Native.QueryInterface(unknownPtr, Win32Native.IidIAudioClient, out audioClientPtr);
                Win32Native.SafeRelease(ref unknownPtr);

                if (qiHr < 0 || audioClientPtr == 0)
                {
                    waiter.Complete(qiHr < 0 ? qiHr : CaptureHResult.E_NOINTERFACE, 0, false);
                    return CaptureHResult.S_OK;
                }

                nint transfer = audioClientPtr;
                audioClientPtr = 0;
                waiter.Complete(CaptureHResult.S_OK, transfer, true);
                return CaptureHResult.S_OK;
            }
            catch (Exception ex)
            {
                Win32Native.SafeRelease(ref audioClientPtr);
                Win32Native.SafeRelease(ref unknownPtr);
                waiter.Complete(ex.HResult, 0, false);
                return CaptureHResult.S_OK;
            }
        }
    }
}
