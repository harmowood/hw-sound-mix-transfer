using HwSoundMix.Mixing;

namespace HwSoundMix.Capture;

public sealed class AudioCapture : IDisposable
{
    private const int CaptureChannels = 2;
    private const int BytesPerStereoFloatFrame = CaptureChannels * sizeof(float);

    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultOpenTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(2);

    private readonly Lock opLock = new();
    private readonly Lock statusLock = new();
    private readonly Func<ICaptureStream> streamFactory;
    private readonly TimeSpan stopTimeout;
    private readonly TimeSpan openTimeout;
    private readonly TimeSpan waitTimeout;
    private readonly bool initializeWindowsThread;

    private CaptureState state = CaptureState.Stopped;
    private int errorCode;
    private long capturedFrames;
    private long discontinuities;
    private bool stopRequested;
    private bool disposed;
    private bool poisoned;

    private Thread? workerThread;
    private ManualResetEvent? runStopEvent;

    public AudioQueue Queue { get; } = new();

    public CaptureStatus Status
    {
        get
        {
            lock (statusLock)
                return new CaptureStatus(state, errorCode, capturedFrames, discontinuities);
        }
    }

    internal AudioCapture(
        Func<ICaptureStream> streamFactory,
        TimeSpan? stopTimeout = null,
        TimeSpan? openTimeout = null,
        TimeSpan? waitTimeout = null,
        bool initializeWindowsThread = false)
    {
        this.streamFactory = streamFactory;
        this.stopTimeout = stopTimeout ?? DefaultStopTimeout;
        this.openTimeout = openTimeout ?? DefaultOpenTimeout;
        this.waitTimeout = waitTimeout ?? DefaultWaitTimeout;
        this.initializeWindowsThread = initializeWindowsThread;
    }

    public static AudioCapture ForMicrophone(string id)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Audio capture is only supported on Windows.");
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Microphone ID must not be empty.", nameof(id));

        return new AudioCapture(
            () => new WindowsMicrophoneStream(id),
            initializeWindowsThread: true);
    }

    public static AudioCapture ForApp(ProcessKey app)
    {
        if (!CaptureSources.SupportsApps)
            throw new PlatformNotSupportedException("Process loopback capture requires Windows build 20348 or later.");
        if (app.ProcessId <= 0)
            throw new ArgumentException("Process ID must be positive.", nameof(app));

        return new AudioCapture(
            () => new WindowsAppLoopbackStream(app),
            initializeWindowsThread: true);
    }

    public void Start()
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (poisoned)
                throw new InvalidOperationException("This AudioCapture can no longer be started after a timeout.");

            lock (statusLock)
            {
                if (state is CaptureState.Starting or CaptureState.Running)
                    return;
            }

            if (workerThread is not null)
            {
                if (!workerThread.Join(stopTimeout))
                {
                    Queue.Stop();
                    MarkTimedOut();
                    throw new TimeoutException("Timed out waiting for the previous capture thread to exit.");
                }

                workerThread = null;
                runStopEvent?.Dispose();
                runStopEvent = null;
            }

            var stopEvent = new ManualResetEvent(false);
            runStopEvent = stopEvent;

            lock (statusLock)
            {
                state = CaptureState.Starting;
                errorCode = 0;
                capturedFrames = 0;
                discontinuities = 0;
                stopRequested = false;
            }

            int session = Queue.Start();

            var thread = new Thread(() => RunWorker(session, stopEvent))
            {
                IsBackground = true,
                Name = "HwSoundMix.Capture"
            };
            if (initializeWindowsThread && OperatingSystem.IsWindows())
                thread.SetApartmentState(ApartmentState.MTA);

            workerThread = thread;
            thread.Start();
        }
    }

    public void Stop()
    {
        lock (opLock)
        {
            if (disposed || poisoned)
                return;

            StopLocked(throwOnTimeout: true);
        }
    }

    public void Dispose()
    {
        lock (opLock)
        {
            if (disposed)
                return;

            if (!poisoned)
                StopLocked(throwOnTimeout: false);

            disposed = true;
        }
    }

    private void StopLocked(bool throwOnTimeout)
    {
        Queue.Stop();

        lock (statusLock)
        {
            stopRequested = true;
            runStopEvent?.Set();
        }

        if (workerThread is not null)
        {
            if (!workerThread.Join(stopTimeout))
            {
                MarkTimedOut();
                if (throwOnTimeout)
                    throw new TimeoutException("Timed out waiting for the capture thread to stop.");
                return;
            }

            workerThread = null;
            runStopEvent?.Dispose();
            runStopEvent = null;
        }

        lock (statusLock)
        {
            if (state is CaptureState.Starting or CaptureState.Running)
            {
                state = CaptureState.Stopped;
                errorCode = 0;
            }
        }
    }

    private void MarkTimedOut()
    {
        poisoned = true;
        lock (statusLock)
        {
            state = CaptureState.Failed;
            errorCode = CaptureHResult.ErrorTimeout;
        }
    }

    private bool IsStopRequested() => Volatile.Read(ref stopRequested);

    private bool TrySetRunning()
    {
        lock (statusLock)
        {
            if (stopRequested)
                return false;

            state = CaptureState.Running;
            return true;
        }
    }

    private void FinishWithError(StreamError error)
    {
        (CaptureState failState, int failCode) = CaptureErrorClassifier.Classify(error);
        FinishWithState(failState, failCode);
    }

    private void FinishWithState(CaptureState failState, int failCode)
    {
        Queue.Stop();
        lock (statusLock)
        {
            if (stopRequested)
                return;

            state = failState;
            errorCode = failCode;
        }
    }

    private void RunWorker(int session, ManualResetEvent stopEvent)
    {
        bool comInitialized = false;
        nint mmcssHandle = 0;

        if (initializeWindowsThread && OperatingSystem.IsWindows())
        {
            int comHr = Win32Native.CoInitializeEx(0, Win32Native.CoInitMultiThreaded);
            comInitialized = comHr >= 0;
            uint taskIndex = 0;
            mmcssHandle = Win32Native.AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
        }

        ICaptureStream? stream = null;
        bool opened = false;

        try
        {
            if (IsStopRequested())
                return;

            stream = streamFactory();

            StreamError openError = stream.Open(stopEvent, IsStopRequested, openTimeout);
            if (IsStopRequested())
            {
                if (!openError.IsError)
                    opened = true;
                return;
            }

            if (openError.IsError)
            {
                FinishWithError(openError);
                return;
            }

            opened = true;

            StreamError startError = stream.Start();
            if (IsStopRequested())
                return;
            if (startError.IsError)
            {
                FinishWithError(startError);
                return;
            }

            var monoBuffer = new float[MixFormat.BlockFrames];
            var zeroBuffer = new float[MixFormat.BlockFrames];

            if (!TrySetRunning())
                return;

            CaptureLoop(stream, session, stopEvent, monoBuffer, zeroBuffer);
        }
        catch (Exception ex)
        {
            FinishWithState(CaptureState.Failed, ex.HResult);
        }
        finally
        {
            if (opened && stream is not null)
                stream.Close();

            if (mmcssHandle != 0 && OperatingSystem.IsWindows())
                Win32Native.AvRevertMmThreadCharacteristics(mmcssHandle);

            if (comInitialized && OperatingSystem.IsWindows())
                Win32Native.CoUninitialize();
        }
    }

    private void CaptureLoop(
        ICaptureStream stream,
        int session,
        ManualResetEvent stopEvent,
        float[] monoBuffer,
        float[] zeroBuffer)
    {
        bool receivedAnyFrame = false;

        while (!IsStopRequested())
        {
            CaptureWaitResult waitResult = stream.Wait(stopEvent, waitTimeout, out StreamError waitError);

            switch (waitResult)
            {
                case CaptureWaitResult.StopRequested:
                    return;

                case CaptureWaitResult.ProcessExited:
                    FinishWithError(new StreamError(StreamErrorKind.ProcessExitedOrStartTimeMismatch));
                    return;

                case CaptureWaitResult.Error:
                    FinishWithError(waitError);
                    return;

                case CaptureWaitResult.TimedOut:
                    if (IsStopRequested())
                        return;

                    TimeoutProbeResult probe = stream.ProbeOnTimeout(out StreamError probeError);
                    if (IsStopRequested())
                        return;

                    switch (probe)
                    {
                        case TimeoutProbeResult.HasData:
                            break;
                        case TimeoutProbeResult.Lost:
                            FinishWithError(probeError);
                            return;
                        case TimeoutProbeResult.NoData:
                            FinishWithError(new StreamError(StreamErrorKind.Timeout));
                            return;
                        case TimeoutProbeResult.Error:
                            FinishWithError(probeError);
                            return;
                    }

                    break;

                case CaptureWaitResult.DataReady:
                    break;
            }

            if (!DrainPackets(stream, session, monoBuffer, zeroBuffer, ref receivedAnyFrame))
                return;
        }
    }

    private bool DrainPackets(
        ICaptureStream stream,
        int session,
        float[] monoBuffer,
        float[] zeroBuffer,
        ref bool receivedAnyFrame)
    {
        while (!IsStopRequested())
        {
            PacketResult pktResult = stream.GetPacket(out CapturePacket packet, out StreamError pktError);
            if (pktResult == PacketResult.Empty)
                return true;

            if (pktResult == PacketResult.Error)
            {
                FinishWithError(pktError);
                return false;
            }

            int frames = packet.Frames;
            StreamError releaseError;

            try
            {
                if (frames > 0 && !IsStopRequested())
                {
                    bool firstFramePacket = !receivedAnyFrame;
                    receivedAnyFrame = true;
                    long discontInc = !firstFramePacket && packet.Discontinuity ? 1 : 0;

                    if (packet.Silent)
                    {
                        int remaining = frames;
                        while (remaining > 0)
                        {
                            int chunk = Math.Min(remaining, MixFormat.BlockFrames);
                            Queue.Write(session, zeroBuffer.AsSpan(0, chunk));
                            remaining -= chunk;
                        }
                    }
                    else
                    {
                        int offsetFrames = 0;
                        while (offsetFrames < frames)
                        {
                            int chunk = Math.Min(frames - offsetFrames, MixFormat.BlockFrames);
                            ReadOnlySpan<byte> slice = packet.Data.Slice(
                                offsetFrames * BytesPerStereoFloatFrame,
                                chunk * BytesPerStereoFloatFrame);
                            SampleConverter.ToMono(
                                slice,
                                SampleFormat.Float32,
                                MixFormat.SampleRate,
                                CaptureChannels,
                                monoBuffer);
                            Queue.Write(session, monoBuffer.AsSpan(0, chunk));
                            offsetFrames += chunk;
                        }
                    }

                    lock (statusLock)
                    {
                        capturedFrames += frames;
                        discontinuities += discontInc;
                    }
                }
            }
            finally
            {
                releaseError = stream.ReleasePacket(frames);
            }

            if (releaseError.IsError)
            {
                FinishWithError(releaseError);
                return false;
            }
        }

        return false;
    }
}
