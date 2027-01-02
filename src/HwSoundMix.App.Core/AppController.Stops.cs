using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HwSoundMix.Capture;
using HwSoundMix.Engine;

namespace HwSoundMix.App.Core;

public sealed partial class AppController
{
    private enum PartKind { Engine, Capture, Output, Recording }

    // One owner from before the factory call through the last release. The controller
    // lock protects membership, stop requests and publication of the final result.
    private sealed class Part(PartKind kind, int id, int version, TransferPermit permit)
    {
        public readonly PartKind Kind = kind;
        public readonly int Id = id, Version = version;
        public readonly TransferPermit Permit = permit;
        public readonly ManualResetEventSlim Stop = new(), Ready = new(), QueueDone = new();
        public readonly ManualResetEventSlim StopReturned = new();
        public readonly TaskCompletionSource Prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? Handle;
        public SourceTarget? SourceTarget;
        public DestinationTarget? Target;
        public OutputId? Output;
        public RegistrationSignal? RegistrationSignal;
        public OutputStartFlag? StartFlag;
        public bool Cancelled, Detached;
        public bool UnregisterPending;
        public long UnregisteredAt;
        public Exception? UnregisterError;
        public long? Deadline;
        public volatile bool QueueStopped;
        public Exception? StartError;
        public volatile Completion? Finished;
        public CaptureStatus? FinalStatus;
        public bool TerminalRecorded;
        public OverrunCounts PendingOverruns;
        public long? LastOverrunLogTicks;
        public bool OverrunsClosed;
        public bool QueueCheckedAfterStop;
        public Exception? QueueError;
        public long RecordingGen;
    }

    private sealed record Completion(StopResult Result, long At);
    private sealed record ResultBox(StopResult Value);
    private readonly ConditionalWeakTable<IDisposable, ResultBox> results = new();
    private readonly HashSet<Part> parts = [];
    private readonly HashSet<Part> unavailable = [];
    private readonly AutoResetEvent monitorWake = new(false);
    private readonly Thread monitorThread;
    private TaskCompletionSource? stopping;
    private TransferPermit all = new(), sending = new();
    private bool recordingWarning;
    private bool shutdown;
    private readonly bool enableMonitorGapStop;
    private long lastMonitorTicks;
    private long monitorSessionId;
    private long gapDetectedSessionId;
    private volatile bool monitorHeartbeatActive;
    private bool powerSuspended;
    private bool resumeAutomaticSeen;
    private bool resumeSuspendSeen;
    private bool startedSinceResume;
    private bool powerStopPending;
    private bool powerNotificationBlocked;
    private string? powerNotificationError;
    private bool isShuttingDown;
    private sealed class RegistrationQueue
    {
        public readonly BlockingCollection<Action> Commands = new();
        private int pending;

        public int Pending => Volatile.Read(ref pending);

        public void Enqueue(Action action)
        {
            Interlocked.Increment(ref pending);
            try
            {
                Commands.Add(action);
            }
            catch
            {
                Interlocked.Decrement(ref pending);
                throw;
            }
        }

        public void CompleteOne() => Interlocked.Decrement(ref pending);

        public void CompleteAdding() => Commands.CompleteAdding();
    }

    private RegistrationQueue registration = new();
    internal Action? OnAfterOutputRegistered { get; set; }
    internal Action<RegistrationSignal>? OnRegistrationSignalCreated { get; set; }

    private bool CanStartByPowerLocked =>
        !isShuttingDown && !powerNotificationBlocked && !powerSuspended && !powerStopPending;

    private static Thread Launch(string name, ThreadStart work)
    {
        var thread = new Thread(work) { IsBackground = true, Name = "HwSoundMix." + name };
        thread.Start();
        return thread;
    }

    private void StartEngineObservers()
    {
        var current = engine;
        var commands = registration;
        Launch("Registration", () =>
        {
            foreach (Action action in commands.Commands.GetConsumingEnumerable())
            {
                try { action(); }
                catch (Exception e)
                {
                    lock (stateLock)
                        if (current == engine && !disposed)
                            TriggerEngineFailure(e.HResult, "出力の登録を変更できませんでした。");
                }
                finally
                {
                    commands.CompleteOne();
                }
            }
        });
        Launch("EngineStatus", () =>
        {
            while (true)
            {
                Thread.Sleep(50);
                lock (stateLock)
                {
                    if (disposed || engine != current) return;
                    if (!engineRunning) continue;
                }
                var status = current.Status;
                lock (stateLock)
                    if (engine == current && engineRunning && status.State == EngineState.Failed)
                        TriggerEngineFailure(status.ErrorCode, "音声の合成を続けられなくなりました。");
            }
        });
    }

    internal StopResult? GetStopResult(IDisposable part)
    {
        lock (stateLock) return results.TryGetValue(part, out var box) ? box.Value : null;
    }

    internal bool IsQueueStopComplete(IDisposable part)
    {
        lock (stateLock)
            return parts.FirstOrDefault(p => ReferenceEquals(p.Handle, part)) is not { } entry || entry.QueueDone.IsSet;
    }

    private void BeginSessionLocked()
    {
        long session = Interlocked.Increment(ref monitorSessionId);
        Volatile.Write(ref lastMonitorTicks, clock.GetTimestamp());
        monitorHeartbeatActive = enableMonitorGapStop;
        all = enableMonitorGapStop
            ? new TransferPermit(
                gapExceeded: IsMonitorGapExceeded,
                onGapDetected: () =>
                {
                    RecordGapDetected(session);
                    monitorWake.Set();
                })
            : new TransferPermit();
        all.TryActivate();
        recordingWarning = false;
    }

    private void RecordGapDetected(long session)
    {
        long prev;
        do
        {
            prev = Volatile.Read(ref gapDetectedSessionId);
            if (prev >= session) return;
        } while (Interlocked.CompareExchange(ref gapDetectedSessionId, session, prev) != prev);
    }

    private const long MonitorGapSeconds = 5;
    private bool IsMonitorGapExceeded() =>
        monitorHeartbeatActive && clock.GetTimestamp() - Volatile.Read(ref lastMonitorTicks) >= clock.Frequency * MonitorGapSeconds;

    private int PollMonitorLocked(long now)
    {
        if (monitorHeartbeatActive)
        {
            long currentSession = Volatile.Read(ref monitorSessionId);
            bool detectedByTransfer = Volatile.Read(ref gapDetectedSessionId) == currentSession;
            long elapsed = now - Volatile.Read(ref lastMonitorTicks);
            if (detectedByTransfer || elapsed >= clock.Frequency * MonitorGapSeconds)
                TriggerWatchdogGapStopLocked();
            else
                Volatile.Write(ref lastMonitorTicks, now);
        }

        PollRecordingLocked(now);

        int delay = 50;
        foreach (var p in parts.ToArray())
        {
            if (p.Deadline is not long deadline) continue;
            if (now >= deadline) CollectLocked(p, now);
            else delay = Math.Min(delay, 1 + (int)((deadline - now) * 1000 / clock.Frequency));
        }
        return delay;
    }

    private void DiscardPendingCatalogLocked()
    {
        catalogRequestGen++;
        relationRequestGen++;
        if (overlayKind is not (OverlayKind.None or OverlayKind.Settings))
            CloseOverlayLocked(restorePreFocus: true);
    }

    private void TriggerWatchdogGapStopLocked()
    {
        previewSwitchTarget = null;
        all.Revoke();
        monitorHeartbeatActive = false;
        if (disposed || mode == AppMode.Error) return;
        powerStopPending = true;
        if (mode == AppMode.Stopped && isStopping) return;
        DiscardPendingCatalogLocked();
        StopAllLocked(clearNotice: false, bumpPresetGen: true);
    }

    internal void CheckMonitorNow()
    {
        lock (stateLock)
        {
            if (shutdown || disposed) return;
            PollMonitorLocked(clock.GetTimestamp());
        }
    }

    public bool IsPowerNotificationRegistrationFailed
    {
        get { lock (stateLock) return powerNotificationBlocked && powerNotificationError is not null; }
    }

    public void SetPowerNotificationRegistrationFailed(string reason)
    {
        lock (stateLock)
        {
            if (disposed) return;
            powerNotificationBlocked = true;
            powerNotificationError = reason;
            notice = reason;
        }
    }

    public void SetPowerNotificationRegistered()
    {
        lock (stateLock)
        {
            if (disposed || isShuttingDown) return;
            if (string.Equals(notice, powerNotificationError, StringComparison.Ordinal))
                notice = null;
            powerNotificationBlocked = false;
            powerNotificationError = null;
        }
    }

    public void BeginShutdown()
    {
        lock (stateLock)
        {
            previewSwitchTarget = null;
            isShuttingDown = true;
            powerNotificationBlocked = true;
        }
    }

    public void OnPowerSuspend()
    {
        lock (stateLock)
        {
            if (disposed) return;
            previewSwitchTarget = null;
            bool alreadySuspended = powerSuspended;
            powerSuspended = true;
            resumeAutomaticSeen = false;
            resumeSuspendSeen = false;
            startedSinceResume = false;
            if (alreadySuspended) return;

            all.Revoke();
            monitorHeartbeatActive = false;
            DiscardPendingCatalogLocked();
            presetRequestGen++;

            if (mode == AppMode.Error) return;
            if (mode == AppMode.Stopped && (isStopping || parts.Count == 0))
            {
                if (isStopping) powerStopPending = true;
                return;
            }

            powerStopPending = true;
            StopAllLocked(clearNotice: false, bumpPresetGen: true);
        }
    }

    public void OnPowerResume(PowerResumeKind kind)
    {
        lock (stateLock)
        {
            if (disposed || isShuttingDown) return;

            bool thisKindSeen = kind == PowerResumeKind.Automatic ? resumeAutomaticSeen : resumeSuspendSeen;
            bool otherKindSeen = kind == PowerResumeKind.Automatic ? resumeSuspendSeen : resumeAutomaticSeen;

            if (powerSuspended)
            {
                previewSwitchTarget = null;
                powerSuspended = false;
                if (kind == PowerResumeKind.Automatic) resumeAutomaticSeen = true;
                else resumeSuspendSeen = true;
                startedSinceResume = false;

                DiscardPendingCatalogLocked();
                presetRequestGen++;

                long now = clock.GetTimestamp();
                foreach (var p in parts.ToArray())
                    if (p.Deadline is long deadline && now >= deadline)
                        CollectLocked(p, now);
                return;
            }

            // Same resume wave before manual start: ignore duplicates / second kind.
            if (!startedSinceResume && (thisKindSeen || otherKindSeen))
            {
                if (kind == PowerResumeKind.Automatic) resumeAutomaticSeen = true;
                else resumeSuspendSeen = true;
                return;
            }

            // Other kind from the same resume wave arriving late after manual start: do not stop.
            if (startedSinceResume && !thisKindSeen && otherKindSeen)
            {
                if (kind == PowerResumeKind.Automatic) resumeAutomaticSeen = true;
                else resumeSuspendSeen = true;
                return;
            }

            // New resume without prior suspend (either first ever, or already-seen kind repeating after manual start).
            previewSwitchTarget = null;
            resumeAutomaticSeen = kind == PowerResumeKind.Automatic;
            resumeSuspendSeen = kind == PowerResumeKind.Suspend;
            startedSinceResume = false;

            DiscardPendingCatalogLocked();
            presetRequestGen++;

            long ts = clock.GetTimestamp();
            foreach (var p in parts.ToArray())
                if (p.Deadline is long deadline && ts >= deadline)
                    CollectLocked(p, ts);

            if (mode != AppMode.Error && !(mode == AppMode.Stopped && (isStopping || parts.Count == 0)))
            {
                powerStopPending = true;
                StopAllLocked(clearNotice: false, bumpPresetGen: true);
            }
            else if (isStopping)
            {
                powerStopPending = true;
            }
        }
    }

    private Part ReserveLocked(PartKind kind, int id = 0, int version = 0, TransferPermit? parent = null)
    {
        var p = new Part(kind, id, version, new TransferPermit(parent ?? all));
        var lifecycle = engineLifecycleLock;
        if (kind == PartKind.Capture)
        {
            Launch("SilenceInput", () =>
            {
                p.Stop.Wait();
                p.Ready.Wait();
                try
                {
                    if (p.Handle is ICaptureHandle input)
                    {
                        // Silence first. Coalesce a prompt Stop failure with its
                        // mandatory post-failure check, without waiting on a stuck Stop.
                        input.Queue.Stop();
                        p.QueueCheckedAfterStop = p.StopReturned.Wait(50);
                        input.StopQueue();
                        p.QueueStopped = true;
                    }
                }
                catch (Exception e) { p.QueueError = e; }
                finally { p.QueueDone.Set(); }
            });
        }
        try { Launch("Stop." + kind, () => StopWorker(p, lifecycle)); }
        catch
        {
            p.Ready.Set();
            p.Stop.Set();
            throw;
        }
        parts.Add(p);
        return p;
    }

    private void StopWorker(Part p, Lock lifecycle)
    {
        p.Stop.Wait();
        p.Ready.Wait();
        StopResult result = StopResult.Success;
        try
        {
            switch (p.Handle)
            {
                case MixEngine mixer:
                    lock (lifecycle) mixer.Stop();
                    if (mixer.Status.State == EngineState.Failed)
                        result = new(StopOutcome.Failed, mixer.Status.ErrorCode);
                    break;
                case ICaptureHandle input when p.Kind == PartKind.Capture:
                    try { input.Stop(); }
                    catch (Exception e) { result = new StopResult(StopOutcome.Unconfirmed, e.HResult); }
                    finally { p.StopReturned.Set(); }
                    p.QueueDone.Wait();
                    if (!p.QueueCheckedAfterStop && result.Outcome != StopOutcome.Succeeded)
                    {
                        p.QueueStopped = false;
                        try
                        {
                            input.StopQueue();
                            p.QueueStopped = true;
                        }
                        catch (Exception qe)
                        {
                            p.QueueError = qe;
                            if (result.Outcome == StopOutcome.Succeeded)
                                result = StopResult.Failure(qe);
                        }
                    }
                    else if (p.QueueError != null && result.Outcome == StopOutcome.Succeeded)
                        result = StopResult.Failure(p.QueueError);
                    p.FinalStatus = TryReadTerminalStatus(input);
                    break;
                case IOutputHandle output:
                    result = output.Stop();
                    p.FinalStatus = TryReadTerminalStatus(output);
                    break;
                case IRecordingHandle recording:
                    result = recording.Stop();
                    break;
            }
        }
        catch (Exception ex)
        {
            if (result.Outcome != StopOutcome.Unconfirmed)
                result = StopResult.Failure(ex);
        }

        // A transfer already admitted before revocation still owns its handle.
        p.Permit.WaitForTransfers();
        if (p.Kind != PartKind.Engine)
        {
            try { p.Handle?.Dispose(); }
            catch (Exception ex)
            {
                if (result.Outcome != StopOutcome.Unconfirmed)
                {
                    result = p.Kind == PartKind.Capture
                        ? new StopResult(StopOutcome.Unconfirmed, ex.HResult)
                        : StopResult.Failure(ex);
                }
            }
        }
        if (p.RegistrationSignal is { } sig && (p.Handle is not ILiveOutput liveOut || !liveOut.HasActiveWorker))
            sig.MarkOutputFinishedOrNeverStarted();
        p.Finished = new Completion(result, clock.GetTimestamp());
        lock (stateLock)
        {
            CollectLocked(p, p.Finished.At);
            if (result.Outcome == StopOutcome.Succeeded && !p.UnregisterPending && unavailable.Remove(p))
                RefreshOverlayCandidateStatesLocked();
        }
    }

    private void RequestLocked(Part p, long now, bool signal = true)
    {
        p.Permit.Revoke();
        p.Cancelled = true;
        p.RegistrationSignal?.CloseReservations();
        p.Deadline ??= now + 5 * clock.Frequency;
        if (signal) p.Stop.Set();
        monitorWake.Set();
    }

    private void MonitorStops()
    {
        while (true)
        {
            int delay;
            lock (stateLock)
            {
                if (shutdown) return;
                delay = PollMonitorLocked(clock.GetTimestamp());
            }
            monitorWake.WaitOne(delay);
        }
    }

    private void CollectLocked(Part p, long now)
    {
        if (!parts.Contains(p) || p.Deadline is not long deadline) return;
        var finished = p.Finished;
        bool complete = finished is not null && !p.UnregisterPending;
        if (!complete && now < deadline) return;
        StopResult result;
        if (!complete || Math.Max(finished!.At, p.UnregisteredAt) > deadline)
            result = StopResult.Timeout;
        else if (p.UnregisterError is not null && finished.Result.Outcome == StopOutcome.Succeeded)
            result = StopResult.Failure(p.UnregisterError);
        else
            result = finished.Result;
        parts.Remove(p);
        p.Stop.Set();
        if (p.Handle is not null) results.AddOrUpdate(p.Handle, new(result));
        p.Done.TrySetResult();

        if (p.FinalStatus is { State: CaptureState.Lost or CaptureState.Failed } terminal)
        {
            // AudioCapture.Stop publishes ERROR_TIMEOUT and throws if its worker cannot exit.
            bool captureStopTimeout = p.Kind == PartKind.Capture &&
                finished?.Result.Outcome == StopOutcome.Unconfirmed &&
                terminal.ErrorCode == StopResult.Timeout.ErrorCode;
            RecordTerminalLocked(p, terminal, captureStopTimeout ? FailureStage.Stop : null);
            if (p.Kind == PartKind.Capture)
                ApplyCaptureTerminalStateLocked(p.Id, p.Version, terminal);
            else if (p.Kind == PartKind.Output)
                ApplyOutputTerminalStateLocked(p.Id, p.Version, terminal, p.Handle as IOutputHandle);
        }

        if (result.Outcome != StopOutcome.Succeeded && !TryKeepRunningAfterSaveFailureLocked(p, result))
        {
            if (previewStopActive)
            {
                previewStopHadFailure = true;
                previewSwitchTarget = null;
            }

            int code = result.ErrorCode ?? unchecked((int)0x80004005);
            if (p.Kind is PartKind.Capture or PartKind.Output)
            {
                FailureStage stage = p.Handle is EarOutput ear && result.Outcome == StopOutcome.Failed && p.UnregisterError is null
                    ? ear.CleanupFailureStage : FailureStage.Stop;
                RecordTerminalLocked(p, new CaptureStatus(CaptureState.Failed, code, 0, 0), stage);
            }
            bool outputConfirmed = p.Finished?.Result.Outcome == StopOutcome.Succeeded && !p.UnregisterPending;
            if (p.Kind is PartKind.Output or PartKind.Recording && !outputConfirmed)
            {
                unavailable.Add(p);
                MarkUnavailableLocked();
            }
            if (p.Kind == PartKind.Capture && (p.Finished is null || p.Finished.Result.Outcome == StopOutcome.Unconfirmed))
            {
                unavailable.Add(p);
                MarkUnavailableLocked();
            }
            if (p.Kind == PartKind.Capture && result.Outcome == StopOutcome.Unconfirmed)
            {
                SourceEntry? reselectedRow = sources.FirstOrDefault(s => s.Id == p.Id && s.InstanceVersion > p.Version);
                if (reselectedRow is not null)
                    MarkSourceRowFailed(reselectedRow.Id, reselectedRow.InstanceVersion, unchecked((int)0x80004005));
            }
            if (p.Kind == PartKind.Capture && p.QueueStopped && !p.UnregisterPending && p.UnregisterError is null)
                MarkSourceRowFailed(p.Id, p.Version, code);
            else
            {
                recordingWarning |= p.Kind == PartKind.Recording;
                TriggerEngineFailure(code, "停止の処理に失敗しました。停止中に戻してからやり直してください。",
                    p.Kind == PartKind.Output);
            }
        }
        else if (p.Detached && p.Kind is PartKind.Output or PartKind.Capture)
        {
            RefreshOverlayCandidateStatesLocked();
        }
        // Give the existing failure record priority if the queue has only one slot left.
        RecordOverrunsLocked(p, final: true);
        if (p.Kind == PartKind.Capture)
            CheckPreviewEmptyAndStopLocked(clearNotice: false);
        UpdateStopIndicatorsLocked();
    }

    private void UpdateStopIndicatorsLocked()
    {
        if (isStoppingSend && !parts.Any(p => p.Cancelled && !p.Detached &&
            p.Target?.Kind == DestinationKind.VirtualMic))
            isStoppingSend = false;

        bool executedPreviewSwitch = false;
        if (isStopping && parts.Count == 0)
        {
            bool wasPreviewStop = previewStopActive;
            AppMode? switchTarget = previewSwitchTarget;
            long switchEpoch = previewStopEpoch;
            long switchRequestedAt = previewStopRequestedAt;
            bool switchFailed = previewStopHadFailure;

            previewStopActive = false;
            previewSwitchTarget = null;
            previewStopHadFailure = false;

            isStopping = false;
            powerStopPending = false;

            bool executeSwitch = wasPreviewStop &&
                switchTarget is AppMode.Checking or AppMode.Sending &&
                !switchFailed &&
                switchEpoch == startEpoch &&
                mode == AppMode.Stopped &&
                !disposed &&
                CanStartByPowerLocked &&
                !IsAnyOverlayOpenLocked &&
                (clock.GetTimestamp() - switchRequestedAt) < 5 * clock.Frequency;

            if (executeSwitch)
            {
                if (resumeAutomaticSeen || resumeSuspendSeen)
                    startedSinceResume = true;
                BeginSessionLocked();
                startEpoch++;
                mode = switchTarget!.Value;
                isStarting = true;
                isStoppingSend = false;
                if (mode == AppMode.Sending)
                {
                    sending = new TransferPermit(all);
                    sending.TryActivate();
                }
                MarkTopologyChangedLocked();
                executedPreviewSwitch = true;
            }

            stopping?.TrySetResult();
            stopping = null;
        }
        if (!executedPreviewSwitch && !disposed) SignalReconcileLocked();
    }

    private void StopEverythingLocked()
    {
        all.Revoke();
        monitorHeartbeatActive = false;
        isStopping = true;
        stopping ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        activeStopTask = stopping.Task;
        var now = clock.GetTimestamp();
        foreach (var p in parts.OrderBy(p => p.Kind))
        {
            p.Detached = false;
            RequestLocked(p, now);
        }
        foreach (var (srcId, rt) in runtimeCaptures)
        {
            var s = sources.FirstOrDefault(x => x.Id == srcId && x.InstanceVersion == rt.InstanceVersion);
            if (s is not null && s.RuntimeState is CaptureState.Starting or CaptureState.Running)
                s.RuntimeState = CaptureState.Stopped;
        }
        foreach (var p in parts)
        {
            if (p.Kind != PartKind.Capture) continue;
            var s = sources.FirstOrDefault(x => x.Id == p.Id && x.InstanceVersion == p.Version);
            if (s is not null && s.RuntimeState is CaptureState.Starting or CaptureState.Running)
                s.RuntimeState = CaptureState.Stopped;
        }
        foreach (var (destId, rt) in runtimeOutputs)
        {
            var d = destinations.FirstOrDefault(x => x.Id == destId && x.InstanceVersion == rt.InstanceVersion);
            if (d is not null)
            {
                if (d.RuntimeState is CaptureState.Starting or CaptureState.Running)
                    d.RuntimeState = CaptureState.Stopped;
                d.WaitReason = OutputWaitReason.None;
            }
        }
        foreach (var p in parts)
        {
            if (p.Kind != PartKind.Output) continue;
            var d = destinations.FirstOrDefault(x => x.Id == p.Id && x.InstanceVersion == p.Version);
            if (d is not null)
            {
                if (d.RuntimeState is CaptureState.Starting or CaptureState.Running)
                    d.RuntimeState = CaptureState.Stopped;
                d.WaitReason = OutputWaitReason.None;
            }
        }
        runtimeCaptures.Clear();
        runtimeOutputs.Clear();
        lastSentRoutesByDest.Clear();
        engineRunning = false;
        UpdateStopIndicatorsLocked();
    }

    private void TriggerEngineFailure(int code, string message, bool audioCheckWarning = false)
    {
        lock (stateLock)
        {
            if (disposed) return;
            previewSwitchTarget = null;
            bool first = mode != AppMode.Error;
            mode = AppMode.Error;
            isStarting = isStoppingSend = false;
            errorCode = code;
            needsAudioCheckWarning |= audioCheckWarning;
            errorMessage = needsAudioCheckWarning
                ? "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。"
                : message;
            if (recordingWarning) errorMessage += " 録音の終了と保存結果を確認できません。";
            if (!first) return;
            listening = ListeningTarget.None;
            startEpoch++;
            topologyVersion++;
            presetRequestGen++;
            ResetAllMetersLocked();
            CloseOverlayForErrorLocked();
            StopEverythingLocked();
        }
    }

    // Preparation may be blocked in an external factory. Only its owner touches
    // the handle until Ready; the deadline can release the reconciler independently.
    private bool Prepare(Part p, Func<IDisposable> create, Action<IDisposable> start)
    {
        void Open()
        {
            try
            {
                lock (stateLock) if (p.Cancelled) return;
                p.Handle = create();
                if (p.Handle is ILiveOutput live)
                {
                    p.RegistrationSignal = new RegistrationSignal();
                    p.StartFlag = new OutputStartFlag();
                    OnRegistrationSignalCreated?.Invoke(p.RegistrationSignal);
                    live.AttachRegistration(p.RegistrationSignal, p.StartFlag);
                }
                lock (stateLock) if (p.Cancelled) return;
                start(p.Handle);
            }
            catch (Exception e) { p.StartError = e; }
            finally
            {
                lock (stateLock)
                {
                    if (p.RegistrationSignal is { } sig)
                    {
                        bool workerActive = p.Handle is ILiveOutput live && live.HasActiveWorker;
                        if (p.Cancelled || p.StartError is not null)
                            sig.CloseReservations();
                        if (!workerActive)
                            sig.MarkOutputFinishedOrNeverStarted();
                    }
                    p.Ready.Set();
                    if (p.Detached && !p.Done.Task.IsCompleted)
                        RequestLocked(p, clock.GetTimestamp());
                    p.Prepared.TrySetResult();
                }
            }
        }
        try { Launch("Open." + p.Kind, Open); }
        catch (Exception e)
        {
            p.StartError = e;
            p.Ready.Set();
            p.Prepared.TrySetResult();
        }
        Task.WaitAny(p.Prepared.Task, p.Done.Task);
        lock (stateLock)
        {
            if (p.Cancelled) return false;
            if (p.StartError is null) return true;
            if (p.Kind is PartKind.Capture or PartKind.Output)
                RecordTerminalLocked(p, new CaptureStatus(CaptureState.Failed, p.StartError.HResult, 0, 0),
                    p.Handle is null ? FailureStage.Open : FailureStage.Start);
            RequestLocked(p, clock.GetTimestamp());
            switch (p.Kind)
            {
                case PartKind.Capture: MarkSourceRowFailed(p.Id, p.Version, p.StartError.HResult); break;
                case PartKind.Output: MarkDestinationFailed(p.Id, p.Version, p.StartError.HResult); break;
                default: TriggerEngineFailure(p.StartError.HResult, "開始に失敗しました。"); break;
            }
            return false;
        }
    }

    private static bool SameSourceEndpoint(SourceTarget? a, SourceTarget? b)
    {
        if (a is null || b is null || a.Kind != b.Kind)
            return false;

        if (a.Kind == SourceKind.Microphone)
        {
            string? idA = a.MicrophoneId ?? a.SavedMicrophoneId;
            string? idB = b.MicrophoneId ?? b.SavedMicrophoneId;
            return !string.IsNullOrWhiteSpace(idA) &&
                !string.IsNullOrWhiteSpace(idB) &&
                string.Equals(idA, idB, StringComparison.OrdinalIgnoreCase);
        }

        return a.AppKey.HasValue && b.AppKey.HasValue && a.AppKey.Value == b.AppKey.Value;
    }

    private bool IsSourceUnconfirmedLocked(SourceTarget target) =>
        unavailable.Any(p => p.Kind == PartKind.Capture && SameSourceEndpoint(p.SourceTarget, target));

    private bool HasPendingCapturePartLocked(int sourceId, SourceTarget target) =>
        parts.Any(p => p.Kind == PartKind.Capture &&
            (p.Id == sourceId || SameSourceEndpoint(p.SourceTarget, target)));

    private bool HasUnconfirmedInputsLocked =>
        unavailable.Any(p => p.Kind == PartKind.Capture);

    private static string SourceUnavailableMessage(SourceKind kind) =>
        kind == SourceKind.Microphone
            ? "マイクの終了を確認できません。使用状況を確認してください"
            : "アプリ音声の取得終了を確認できません";

    private bool IsSourceEligibleForCaptureLocked(SourceEntry s, bool applyPreviewExclusions) =>
        s.Target.IsAssigned &&
        s.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
        !IsSourceUnconfirmedLocked(s.Target) &&
        (!applyPreviewExclusions || !previewExcludedSources.Contains((s.Id, s.InstanceVersion)));

    private bool HasEligiblePreviewSourcesLocked() =>
        sources.Any(s => IsSourceEligibleForCaptureLocked(s, applyPreviewExclusions: true));

    private bool CheckPreviewEmptyAndStopLocked(bool clearNotice)
    {
        if (mode == AppMode.Preview && !HasEligiblePreviewSourcesLocked())
        {
            StopAllLocked(clearNotice: clearNotice, bumpPresetGen: false);
            return true;
        }
        return false;
    }

    private static bool SameEndpoint(Part p, DestinationKind kind, string? id) =>
        p.Target?.Kind == kind && string.Equals(p.Target.DeviceId, id, StringComparison.OrdinalIgnoreCase);

    private bool IsUnconfirmedLocked(DestinationKind kind, string? id) =>
        id != null && unavailable.Any(p => SameEndpoint(p, kind, id));

    private bool IsUnavailableLocked(DestinationKind kind, string? id) =>
        id != null && (IsUnconfirmedLocked(kind, id)
            || parts.Any(p => p.Detached && SameEndpoint(p, kind, id)));

    private static string UnavailableMessage(DestinationKind kind) =>
        kind == DestinationKind.Ear
            ? "前の出力の終了を確認できません。再生機器を確認し、終了後に選び直してください"
            : "前の出力の終了を確認できません。相手側を確認し、終了後に選び直してください";

    private void MarkUnavailableLocked()
    {
        foreach (var d in destinations)
            if (IsUnconfirmedLocked(d.Kind, d.Target.DeviceId ?? d.Target.SavedDeviceId))
                d.RuntimeState = CaptureState.Failed;

        foreach (var s in sources)
        {
            if (IsSourceUnconfirmedLocked(s.Target))
            {
                s.RuntimeState = CaptureState.Failed;
                if (s.ErrorCode == 0)
                    s.ErrorCode = unchecked((int)0x800705B4);
                if (sourceMeters.TryGetValue(s.Id, out var meter))
                    meter.Reset();
                if (listening.Kind == ListeningKind.Cell && listening.SourceId == s.Id)
                    listening = ListeningTarget.None;
            }
        }

        RefreshOverlayCandidateStatesLocked();
    }

    // Called directly on a goal change, even when reconciliation is blocked.
    private void DetachOutputsLocked()
    {
        if (disposed || isStopping || mode == AppMode.Error) return;
        var removed = new List<Part>();
        long now = clock.GetTimestamp();
        foreach (var p in parts)
        {
            if (p.Cancelled) continue;
            if (p.Kind == PartKind.Capture)
            {
                if (p.Ready.IsSet) continue;
                var s = sources.FirstOrDefault(x => x.Id == p.Id);
                if (s != null && s.InstanceVersion == p.Version &&
                    mode is AppMode.Preview or AppMode.Checking or AppMode.Sending &&
                    IsSourceEligibleForCaptureLocked(s, applyPreviewExclusions: mode == AppMode.Preview))
                    continue;
                p.Cancelled = true;
                p.Permit.Revoke();
                p.Detached = true;
                if (sourceMeters.TryGetValue(p.Id, out var capMeter)) capMeter.Reset();
                if (s != null && s.InstanceVersion == p.Version && s.RuntimeState is CaptureState.Starting or CaptureState.Running)
                    s.RuntimeState = CaptureState.Stopped;
                p.Prepared.TrySetResult();
                continue;
            }
            if (p.Kind != PartKind.Output) continue;
            var d = destinations.FirstOrDefault(x => x.Id == p.Id);
            if (d != null && d.InstanceVersion == p.Version &&
                d.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                (mode == AppMode.Sending || mode == AppMode.Checking && d.Kind == DestinationKind.Ear))
                continue;
            p.Cancelled = true;
            p.Permit.Revoke();
            p.RegistrationSignal?.CloseReservations();
            runtimeOutputs.Remove(p.Id);
            lastSentRoutesByDest.Remove(p.Id);
            if (destMeters.TryGetValue(p.Id, out var meter)) meter.Reset();
            if (d != null && d.InstanceVersion == p.Version)
            {
                if (d.RuntimeState is CaptureState.Starting or CaptureState.Running)
                    d.RuntimeState = CaptureState.Stopped;
                d.WaitReason = OutputWaitReason.None;
            }
            if (!p.Ready.IsSet)
            {
                p.Detached = true;
                p.Prepared.TrySetResult();
                continue;
            }
            p.UnregisterPending = true;
            RequestLocked(p, now, signal: false);
            removed.Add(p);
        }
        if (removed.Count != 0)
        {
            var owner = engine;
            registration.Enqueue(() => RemoveOutputs(owner, removed));
        }
        if (isStoppingSend) UpdateStopIndicatorsLocked();
    }

    private void RemoveOutputs(MixEngine owner, List<Part> removed)
    {
        Exception? error = null;
        try
        {
            if (removed.Any(p => p.Target?.Kind == DestinationKind.VirtualMic))
                onBeforeRemoveVirtualMic?.Invoke();
            foreach (var p in removed)
            {
                if (p.Output is not OutputId id) continue;
                owner.RemoveOutput(id);
                lock (stateLock)
                    if (owner == engine) registeredEngineOutputs.Remove(id);
            }
        }
        catch (Exception ex)
        {
            error = ex;
            throw;
        }
        finally
        {
            long at = clock.GetTimestamp();
            lock (stateLock)
            {
                foreach (var p in removed)
                {
                    p.UnregisterPending = false;
                    p.UnregisteredAt = at;
                    if (error is not null) p.UnregisterError ??= error;
                    if (p.Finished is not null)
                    {
                        CollectLocked(p, Math.Max(p.Finished.At, at));
                        if (p.Finished.Result.Outcome == StopOutcome.Succeeded && unavailable.Remove(p))
                            RefreshOverlayCandidateStatesLocked();
                    }
                }
            }
            foreach (var p in removed) p.Stop.Set();
        }
    }

    private bool RegisterOutput(ReconcilePlan plan, DesiredOutput dest, Part p, IOutputHandle handle)
    {
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (stateLock)
        {
            if (p.Cancelled)
            {
                p.RegistrationSignal?.CloseReservations();
                return false;
            }
            registration.Enqueue(() =>
            {
                bool published = false;
                bool reservedSignal = false;
                try
                {
                    lock (stateLock)
                    {
                        if (p.Cancelled)
                        {
                            p.RegistrationSignal?.CloseReservations();
                            return;
                        }
                        if (!IsOutputStillDesired(plan, dest))
                        {
                            RequestLocked(p, clock.GetTimestamp());
                            return;
                        }
                    }
                    LiveOutputStatus preStatus = ReadOutputStatus(handle);
                    if (preStatus.Status.State is CaptureState.Lost or CaptureState.Failed)
                    {
                        lock (stateLock)
                        {
                            RecordTerminalLocked(p, preStatus.Status);
                            ApplyOutputTerminalStateLocked(dest.Id, dest.InstanceVersion, preStatus.Status, handle);
                            if (!p.Cancelled) RequestLocked(p, clock.GetTimestamp());
                            else p.RegistrationSignal?.CloseReservations();
                            MarkTopologyChangedLocked();
                        }
                        return;
                    }
                    OutputId id = p.StartFlag is not null
                        ? plan.Engine.AddOutput(handle.Queue, p.StartFlag)
                        : plan.Engine.AddOutput(handle.Queue);
                    LiveOutputStatus status = ReadOutputStatus(handle);
                    bool statusTerminal = status.Status.State is CaptureState.Lost or CaptureState.Failed;
                    lock (stateLock)
                    {
                        if (!p.Cancelled && !statusTerminal && IsOutputStillDesired(plan, dest) && p.Permit.TryActivate())
                        {
                            p.Output = id;
                            registeredEngineOutputs.Add(id);
                            runtimeOutputs[dest.Id] = new RuntimeOutput(handle, id, p);
                            var destEntry = destinations.First(x => x.Id == dest.Id);
                            destEntry.RuntimeState = status.Status.State;
                            destEntry.WaitReason = status.Status.State == CaptureState.Starting
                                ? status.WaitReason
                                : OutputWaitReason.None;
                            reservedSignal = p.RegistrationSignal?.TryReserveForSignal() ?? false;
                            published = true;
                        }
                        else
                        {
                            p.RegistrationSignal?.CloseReservations();
                            if (statusTerminal)
                            {
                                RecordTerminalLocked(p, status.Status);
                                ApplyOutputTerminalStateLocked(dest.Id, dest.InstanceVersion, status.Status, handle);
                            }
                        }
                    }
                    if (published)
                    {
                        if (reservedSignal)
                            p.RegistrationSignal!.SignalReserved();
                        OnAfterOutputRegistered?.Invoke();
                        return;
                    }
                    plan.Engine.RemoveOutput(id);
                    lock (stateLock)
                    {
                        if (!p.Cancelled) RequestLocked(p, clock.GetTimestamp());
                        if (statusTerminal) MarkTopologyChangedLocked();
                    }
                }
                finally
                {
                    if (!published)
                        p.RegistrationSignal?.CloseReservations();
                    completed.TrySetResult(published);
                }
            });
        }
        return Task.WaitAny(completed.Task, p.Done.Task) == 0 && completed.Task.Result;
    }

    // stateLock serializes Poll, stop collection (including timeout) and shutdown.
    // A rejected batch stays with this handle for the next Poll. At final collection
    // make one attempt only, without waiting for the worker or the log queue.
    private void RecordOverrunsLocked(Part p, bool final)
    {
        if (diagnostics is null || p.OverrunsClosed || p.Handle is not VirtualMicOutput mic) return;
        long now = clock.GetTimestamp();
        if (!final && p.LastOverrunLogTicks is long last && now - last < 60 * clock.Frequency) return;

        p.OverrunsClosed = final;
        p.PendingOverruns = p.PendingOverruns.Merge(mic.TakeOverruns());
        if (p.PendingOverruns.Events == 0 ||
            DestinationValidator.ResolveVirtualMic(p.Target?.DeviceId) is not { } target) return;

        if (diagnostics.TryRecord(new OverrunSummaryEvent(DateTime.UtcNow, (int)target.Port,
            p.PendingOverruns, mode, final)))
        {
            p.LastOverrunLogTicks = now;
            p.PendingOverruns = default;
        }
    }

    // Registration, Poll and stop collection can all observe the same terminal state.
    // Deduplicate by handle lifetime, even if the row was removed or reselected.
    private void RecordTerminalLocked(Part p, CaptureStatus status, FailureStage? stage = null)
    {
        if (diagnostics is null || p.TerminalRecorded) return;
        p.TerminalRecorded = true;
        DiagnosticTarget target;
        VirtualMicFailureReason reason = VirtualMicFailureReason.None;
        if (p.SourceTarget is { } source)
        {
            target = source.Kind == SourceKind.App ? DiagnosticTarget.App : DiagnosticTarget.Microphone;
            // CaptureStatus exposes frame progress, not the internal WASAPI call that failed.
            stage ??= status.CapturedFrames > 0 ? FailureStage.Capture : FailureStage.BeforeFirstFrame;
        }
        else
        {
            target = p.Target?.Kind == DestinationKind.Ear ? DiagnosticTarget.Ear : DiagnosticTarget.VirtualMic;
            if (stage is null && p.Handle is VirtualMicOutput mic)
                reason = mic.FailureReason;
            stage ??= p.Handle is LiveOutputBase live ? live.TerminalStage : FailureStage.Output;
        }

        diagnostics.TryRecord(new FailureEvent(DateTime.UtcNow, target, status.State, stage.Value,
            status.ErrorCode, mode, reason));
    }

    private static LiveOutputStatus ReadOutputStatus(IOutputHandle handle)
    {
        if (handle is ILiveOutput live)
            return live.ReadStatus();

        CaptureStatus st = handle.Status;
        return new LiveOutputStatus(
            st,
            st.State == CaptureState.Starting ? OutputWaitReason.Preparing : OutputWaitReason.None);
    }

    private static CaptureStatus? TryReadTerminalStatus(ICaptureHandle input)
    {
        try
        {
            var st = input.Status;
            return st.State is CaptureState.Lost or CaptureState.Failed ? st : null;
        }
        catch
        {
            return null;
        }
    }

    private static CaptureStatus? TryReadTerminalStatus(IOutputHandle output)
    {
        try
        {
            var st = output.Status;
            return st.State is CaptureState.Lost or CaptureState.Failed ? st : null;
        }
        catch
        {
            return null;
        }
    }

    private void ApplyCaptureTerminalStateLocked(int sourceId, int instanceVersion, CaptureStatus st)
    {
        SourceEntry? src = sources.FirstOrDefault(s => s.Id == sourceId);
        if (src is null || src.InstanceVersion != instanceVersion)
            return;

        if (src.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
        {
            src.RuntimeState = st.State;
            src.ErrorCode = st.ErrorCode;
        }

        if (sourceMeters.TryGetValue(sourceId, out MeterTracker? m))
            m.Reset();
        if (listening.Kind == ListeningKind.Cell && listening.SourceId == sourceId)
            listening = ListeningTarget.None;
    }

    private void ApplyOutputTerminalStateLocked(int destId, int instanceVersion, CaptureStatus st, IOutputHandle? sourceHandle = null)
    {
        DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
        if (dest is null || dest.InstanceVersion != instanceVersion)
            return;

        if (sourceHandle is not null &&
            runtimeOutputs.TryGetValue(destId, out RuntimeOutput? current) &&
            !ReferenceEquals(current.Handle, sourceHandle))
        {
            return;
        }

        if (dest.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
        {
            dest.RuntimeState = st.State;
            dest.ErrorCode = st.ErrorCode;
        }
        dest.WaitReason = OutputWaitReason.None;

        if (destMeters.TryGetValue(destId, out MeterTracker? m))
            m.Reset();
        if (dest.Kind == DestinationKind.Ear ||
            (listening.Kind != ListeningKind.None && listening.DestinationId == destId))
            listening = ListeningTarget.None;
    }
}
