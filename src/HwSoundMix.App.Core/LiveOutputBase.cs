using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

internal readonly record struct LiveOutputStatus(CaptureStatus Status, OutputWaitReason WaitReason);

internal interface ILiveOutput : IOutputHandle
{
    bool HasActiveWorker { get; }
    void AttachRegistration(RegistrationSignal signal, OutputStartFlag startFlag);
    LiveOutputStatus ReadStatus();
}

// Owned exclusively by AppController's Part. Disposed once only after reservations are closed,
// every in-flight Set() outside stateLock has finished, and the output worker has exited or never started.
internal sealed class RegistrationSignal
{
    private readonly Lock gate = new();
    private readonly ManualResetEventSlim signal = new(false);
    private bool reservationsClosed;
    private int activeSignallers;
    private bool outputDone;
    private bool disposed;
    private int disposeCount;

    internal WaitHandle WaitHandle => signal.WaitHandle;
    internal bool IsDisposed { get { lock (gate) return disposed; } }
    internal int DisposeCount => Volatile.Read(ref disposeCount);
    internal Action? OnBeforeSet { get; set; }

    internal bool TryReserveForSignal()
    {
        lock (gate)
        {
            if (reservationsClosed || disposed)
                return false;
            reservationsClosed = true;
            activeSignallers++;
            return true;
        }
    }

    internal void SignalReserved()
    {
        try
        {
            OnBeforeSet?.Invoke();
            signal.Set();
        }
        finally
        {
            bool disposeNow;
            lock (gate)
            {
                activeSignallers--;
                disposeNow = ShouldDisposeLocked();
            }

            if (disposeNow)
                DisposeEvent();
        }
    }

    internal void CloseReservations()
    {
        bool disposeNow;
        lock (gate)
        {
            reservationsClosed = true;
            disposeNow = ShouldDisposeLocked();
        }

        if (disposeNow)
            DisposeEvent();
    }

    internal void MarkOutputFinishedOrNeverStarted()
    {
        bool disposeNow;
        lock (gate)
        {
            outputDone = true;
            disposeNow = ShouldDisposeLocked();
        }

        if (disposeNow)
            DisposeEvent();
    }

    private bool ShouldDisposeLocked()
    {
        if (disposed || !reservationsClosed || activeSignallers != 0 || !outputDone)
            return false;
        disposed = true;
        return true;
    }

    private void DisposeEvent()
    {
        Interlocked.Increment(ref disposeCount);
        signal.Dispose();
    }
}

internal sealed class LiveOutputContext
{
    private readonly LiveOutputBase owner;
    private readonly ITransferPermit permit;
    private readonly ILiveTransferPermit? livePermit;
    private readonly OutputStartFlag? startFlag;

    internal LiveOutputContext(
        LiveOutputBase owner,
        ITransferPermit permit,
        OutputStartFlag? startFlag,
        IClock clock,
        WaitHandle stopWaitHandle)
    {
        this.owner = owner;
        this.permit = permit;
        livePermit = permit as ILiveTransferPermit;
        this.startFlag = startFlag;
        Clock = clock;
        StopWaitHandle = stopWaitHandle;
    }

    public AudioQueue Queue => owner.Queue;
    public IClock Clock { get; }
    public WaitHandle StopWaitHandle { get; }
    public bool IsStopRequested => owner.IsStopRequested;

    public bool IsPermitRevoked() => livePermit?.IsRevoked() ?? false;
    public bool IsPermitEnabled() => livePermit?.IsEnabled() ?? true;
    public bool ShouldContinue() => !owner.IsStopRequested && IsPermitEnabled();

    public bool TryBeginTransfer() => permit.TryBegin();
    public void EndTransfer() => permit.End();

    public void SetWaitingForCapture() => owner.SetWaitingForCapture();

    public void MarkRunningAndSignalStart()
    {
        owner.Queue.Flush();
        owner.SetRunning();
        startFlag?.Signal();
    }

    public void MarkLost(int errorCode, FailureStage stage = FailureStage.Exception) =>
        owner.SetTerminalState(CaptureState.Lost, errorCode, stage);
    public void MarkFailed(int errorCode, FailureStage stage = FailureStage.Exception) =>
        owner.SetTerminalState(CaptureState.Failed, errorCode, stage);
    public void UpdateCounters(long droppedFrames, long silenceFrames) => owner.UpdateCounters(droppedFrames, silenceFrames);
}

internal abstract class LiveOutputBase : ILiveOutput
{
    private readonly Lock stateLock = new();
    private readonly ManualResetEventSlim stopEvent = new(false);
    private readonly IClock clock;
    private readonly string workerName;

    private RegistrationSignal? registrationSignal;
    private OutputStartFlag? startFlag;
    private ITransferPermit? permit;
    private ILiveTransferPermit? livePermit;
    private Thread? workerThread;
    private CaptureState state = CaptureState.Stopped;
    private OutputWaitReason waitReason = OutputWaitReason.None;
    private int errorCode;
    private long droppedFrames;
    private long silenceFrames;
    private StopResult? finalStopResult;
    private bool started;
    private bool stopRequested;
    private bool disposed;
    private int workerActive;

    protected LiveOutputBase(IClock? clock = null, string? workerName = null)
    {
        this.clock = clock ?? new SystemClock();
        this.workerName = string.IsNullOrWhiteSpace(workerName) ? "HwSoundMix.Output" : workerName;
    }

    public AudioQueue Queue { get; } = new();
    public bool IsPlaceholder => false;
    public bool HasActiveWorker => Volatile.Read(ref workerActive) == 1;
    internal bool IsStopRequested => Volatile.Read(ref stopRequested);
    internal Action? OnAfterFinalStopResultBeforeWorkerExit { get; set; }

    public CaptureStatus Status => ReadStatus().Status;

    // Written once under stateLock and read only after observing a terminal status.
    internal FailureStage TerminalStage { get; private set; } = FailureStage.Exception;

    public LiveOutputStatus ReadStatus()
    {
        lock (stateLock)
        {
            OutputWaitReason reason = state == CaptureState.Starting ? waitReason : OutputWaitReason.None;
            return new LiveOutputStatus(new CaptureStatus(state, errorCode, droppedFrames, silenceFrames), reason);
        }
    }

    public void AttachRegistration(RegistrationSignal signal, OutputStartFlag flag)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(flag);

        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started)
                throw new InvalidOperationException("Cannot attach registration after Start.");

            registrationSignal = signal;
            startFlag = flag;
        }
    }

    public void Start(ITransferPermit transferPermit)
    {
        ArgumentNullException.ThrowIfNull(transferPermit);

        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started)
                throw new InvalidOperationException("Output handle has already been started.");

            permit = transferPermit;
            livePermit = transferPermit as ILiveTransferPermit;
            started = true;
            state = CaptureState.Starting;
            waitReason = OutputWaitReason.Preparing;
            errorCode = 0;
            droppedFrames = 0;
            silenceFrames = 0;

            if (stopRequested)
            {
                state = CaptureState.Stopped;
                waitReason = OutputWaitReason.None;
                finalStopResult = StopResult.Success;
                return;
            }

            Volatile.Write(ref workerActive, 1);
            var thread = new Thread(WorkerMain)
            {
                IsBackground = true,
                Name = workerName
            };
            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                state = CaptureState.Failed;
                waitReason = OutputWaitReason.None;
                errorCode = ex.HResult;
                finalStopResult = StopResult.Failure(ex);
                Volatile.Write(ref workerActive, 0);
                throw;
            }

            workerThread = thread;
        }
    }

    public StopResult Stop()
    {
        Thread? threadToJoin;
        lock (stateLock)
        {
            Volatile.Write(ref stopRequested, true);
            if (!disposed)
                stopEvent.Set();

            if (!started)
            {
                if (state is not (CaptureState.Lost or CaptureState.Failed))
                    state = CaptureState.Stopped;
                waitReason = OutputWaitReason.None;
                finalStopResult ??= StopResult.Success;
                return finalStopResult.Value;
            }

            threadToJoin = workerThread;
        }

        if (threadToJoin is not null && !ReferenceEquals(Thread.CurrentThread, threadToJoin))
            threadToJoin.Join();

        lock (stateLock)
            return finalStopResult ?? StopResult.Success;
    }

    public void Dispose()
    {
        _ = Stop();

        lock (stateLock)
        {
            if (disposed)
                return;
            disposed = true;
        }

        // Worker thread has exited (via Thread.Join in Stop), so stopEvent is no longer in use.
        // RegistrationSignal belongs to AppController's Part and is never disposed here.
        stopEvent.Dispose();
    }

    protected abstract StopResult RunAfterRegistered(LiveOutputContext context);

    protected virtual void OnBeforeWaitRegistration()
    {
    }

    private void WorkerMain()
    {
        StopResult result = StopResult.Success;
        try
        {
            if (WaitForRegistration())
            {
                if (!IsStopRequested && (livePermit?.IsEnabled() ?? true))
                {
                    var context = new LiveOutputContext(this, permit!, startFlag, clock, stopEvent.WaitHandle);
                    result = RunAfterRegistered(context);
                }
            }
        }
        catch (Exception ex)
        {
            SetTerminalState(CaptureState.Failed, ex.HResult);
            result = StopResult.Failure(ex);
        }
        finally
        {
            lock (stateLock)
            {
                if (state is not (CaptureState.Lost or CaptureState.Failed))
                    state = CaptureState.Stopped;
                waitReason = OutputWaitReason.None;
                finalStopResult = result;
            }

            OnAfterFinalStopResultBeforeWorkerExit?.Invoke();
            Volatile.Write(ref workerActive, 0);
            registrationSignal?.MarkOutputFinishedOrNeverStarted();
        }
    }

    private bool WaitForRegistration()
    {
        RegistrationSignal? signal = registrationSignal;
        if (signal is null)
            return true;

        OnBeforeWaitRegistration();

        // Before registration commit, only check stop/revocation (inactive is expected before TryActivate).
        if (IsStopRequested || (livePermit?.IsRevoked() ?? false))
            return false;

        // Index 0 is stopEvent so stop always takes priority over the registration signal.
        WaitHandle[] handles = [stopEvent.WaitHandle, signal.WaitHandle];
        int woken = WaitHandle.WaitAny(handles);
        if (woken == 0 || IsStopRequested || (livePermit?.IsRevoked() ?? false))
            return false;

        return livePermit?.IsEnabled() ?? true;
    }

    internal void SetWaitingForCapture()
    {
        lock (stateLock)
        {
            if (state == CaptureState.Starting)
                waitReason = OutputWaitReason.WaitingForCapture;
        }
    }

    internal void SetRunning()
    {
        lock (stateLock)
        {
            if (state is CaptureState.Lost or CaptureState.Failed)
                return;
            state = CaptureState.Running;
            waitReason = OutputWaitReason.None;
            errorCode = 0;
        }
    }

    internal void SetTerminalState(CaptureState terminal, int hr, FailureStage stage = FailureStage.Exception)
    {
        lock (stateLock)
        {
            if (state is CaptureState.Lost or CaptureState.Failed)
                return;
            state = terminal;
            TerminalStage = stage;
            waitReason = OutputWaitReason.None;
            errorCode = hr;
        }
    }

    internal void UpdateCounters(long dropped, long silence)
    {
        lock (stateLock)
        {
            droppedFrames = dropped;
            silenceFrames = silence;
        }
    }
}
