using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

public sealed partial class AppController
{
    private readonly Dictionary<int, Dictionary<int, Route>> lastSentRoutesByDest = [];
    private int reconcileCompletedVersion;
    private int reconcileRequestedVersion;
    internal Action? OnBeforePollApply { get; set; }
    internal Action? OnWaitingForRegistrationIdle { get; set; }

    internal void WaitForReconcileIdle(int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            Task stopTask;
            bool legacyDone;
            bool waitingForRegistration;
            lock (stateLock)
            {
                stopTask = activeStopTask;
                legacyDone = stopTask.IsCompleted
                    && reconcileCompletedVersion >= reconcileRequestedVersion
                    && !isStopping
                    && !parts.Any(p => p.Cancelled);
                waitingForRegistration = legacyDone && registration.Pending > 0;
            }

            if (legacyDone && !waitingForRegistration)
                return;

            if (waitingForRegistration)
                OnWaitingForRegistrationIdle?.Invoke();

            if (!stopTask.IsCompleted)
            {
                int rem = Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                stopTask.Wait(Math.Min(rem, 50));
            }
            else
            {
                Thread.Sleep(2);
            }

            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for AppController reconciler to become idle.");
        }
    }

    public void Poll()
    {
        long nowTicks = clock.GetTimestamp();
        long freq = clock.Frequency;

        MixEngine currentEngine;
        long pollStartEpoch;
        bool isActiveMode;
        bool currentAutoReduce;
        List<(int Id, RuntimeCapture Runtime)> capList;
        List<(int Id, RuntimeOutput Runtime)> outList;

        lock (stateLock)
        {
            if (disposed)
                return;

            currentEngine = engine;
            pollStartEpoch = startEpoch;
            isActiveMode = mode is AppMode.Preview or AppMode.Checking or AppMode.Sending;
            currentAutoReduce = autoReduce;
            capList = runtimeCaptures.Select(kv => (kv.Key, kv.Value)).ToList();
            outList = runtimeOutputs.Select(kv => (kv.Key, kv.Value)).ToList();
        }

        // 1. Check MixEngine status (lock-free / statusLock only).
        EngineStatus engStatus;
        try
        {
            engStatus = currentEngine.Status;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (isActiveMode && engStatus.State == EngineState.Failed)
        {
            lock (stateLock)
                if (currentEngine == engine && startEpoch == pollStartEpoch) TriggerEngineFailure(engStatus.ErrorCode, "音声の合成を続けられなくなりました。停止中に戻してからやり直してください。");
            return;
        }

        // 2. Read capture statuses and source peaks (single read per source!).
        var capResults = new List<(int Id, int InstanceVersion, ICaptureHandle Handle, SourceId EngineSourceId, CaptureStatus Status, float Peak)>(capList.Count);
        foreach ((int id, RuntimeCapture rt) in capList)
        {
            CaptureStatus st;
            try { st = rt.Handle.Status; }
            catch (ObjectDisposedException) { continue; }

            float peak = 0f;
            if (isActiveMode && st.State == CaptureState.Running)
            {
                try { peak = currentEngine.TakeSourcePeak(rt.EngineSourceId); }
                catch (ArgumentException) { peak = 0f; }
                catch (ObjectDisposedException) { peak = 0f; }
            }

            capResults.Add((id, rt.InstanceVersion, rt.Handle, rt.EngineSourceId, st, peak));
        }

        // 3. Read output statuses, peaks, and stats (single read per output!).
        var outResults = new List<(int Id, int InstanceVersion, IOutputHandle Handle, OutputId? EngineOutputId, LiveOutputStatus LiveStatus, float Peak, OutputStats Stats)>(outList.Count);
        foreach ((int id, RuntimeOutput rt) in outList)
        {
            LiveOutputStatus liveStatus;
            try { liveStatus = ReadOutputStatus(rt.Handle); }
            catch (ObjectDisposedException) { continue; }

            CaptureStatus st = liveStatus.Status;
            bool registered = rt.EngineOutputId.HasValue;
            float peak = 0f;
            var stats = new OutputStats(1f, 0);
            if (isActiveMode && registered && st.State is not (CaptureState.Lost or CaptureState.Failed))
            {
                try
                {
                    peak = currentEngine.TakeOutputPeak(rt.EngineOutputId!.Value);
                    stats = currentEngine.GetStats(rt.EngineOutputId!.Value);
                }
                catch (ArgumentException)
                {
                    peak = 0f;
                    stats = new OutputStats(1f, 0);
                }
                catch (ObjectDisposedException)
                {
                    peak = 0f;
                    stats = new OutputStats(1f, 0);
                }
            }

            outResults.Add((id, rt.InstanceVersion, rt.Handle, rt.EngineOutputId, liveStatus, peak, stats));
        }

        OnBeforePollApply?.Invoke();

        // 4. Apply polled observations under stateLock (matching startEpoch, engine, InstanceVersion, and active registration!).
        lock (stateLock)
        {
            if (disposed)
                return;

            if (IsMonitorGapExceeded())
            {
                TriggerWatchdogGapStopLocked();
                return;
            }

            if (!ReferenceEquals(engine, currentEngine) || startEpoch != pollStartEpoch)
                return;

            bool needTopologyReconcile = false;

            foreach ((int id, int version, ICaptureHandle polledHandle, SourceId polledSourceId, CaptureStatus st, float peak) in capResults)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == id);
                if (src is null || src.InstanceVersion != version)
                    continue;

                if (!runtimeCaptures.TryGetValue(id, out RuntimeCapture? currentRt) ||
                    !ReferenceEquals(currentRt.Handle, polledHandle) ||
                    currentRt.EngineSourceId != polledSourceId)
                {
                    continue;
                }

                // Preserve Lost/Failed state if already set until reselect.
                if (src.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
                {
                    if (st.State is CaptureState.Lost or CaptureState.Failed)
                        RecordTerminalLocked(currentRt.Owner, st);
                    src.RuntimeState = st.State;
                    src.ErrorCode = st.ErrorCode;
                }

                if (src.RuntimeState is CaptureState.Lost or CaptureState.Failed)
                {
                    if (sourceMeters.TryGetValue(id, out MeterTracker? m))
                        m.Reset();
                    if (listening.Kind == ListeningKind.Cell && listening.SourceId == id)
                        listening = ListeningTarget.None;
                    needTopologyReconcile = true;
                }
                else if (src.RuntimeState == CaptureState.Running &&
                    mode is AppMode.Preview or AppMode.Checking or AppMode.Sending)
                {
                    if (sourceMeters.TryGetValue(id, out MeterTracker? m))
                        m.UpdateSource(peak, nowTicks, freq);
                }
                else
                {
                    if (sourceMeters.TryGetValue(id, out MeterTracker? m))
                        m.Reset();
                }
            }

            foreach ((int id, int version, IOutputHandle polledHandle, OutputId? polledOutputId, LiveOutputStatus liveStatus, float peak, OutputStats stats) in outResults)
            {
                DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == id);
                if (dest is null || dest.InstanceVersion != version)
                    continue;

                if (!runtimeOutputs.TryGetValue(id, out RuntimeOutput? currentRt) ||
                    !ReferenceEquals(currentRt.Handle, polledHandle) ||
                    currentRt.EngineOutputId != polledOutputId)
                {
                    continue;
                }

                CaptureStatus st = liveStatus.Status;
                if (st.State == CaptureState.Running && !currentRt.Owner.Cancelled)
                    RecordOverrunsLocked(currentRt.Owner, final: false);
                OutputWaitReason normalizedReason = st.State == CaptureState.Starting
                    ? liveStatus.WaitReason
                    : OutputWaitReason.None;

                if (dest.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
                {
                    if (st.State is CaptureState.Lost or CaptureState.Failed)
                        RecordTerminalLocked(currentRt.Owner, st);
                    dest.RuntimeState = st.State;
                    dest.ErrorCode = st.ErrorCode;
                    dest.WaitReason = normalizedReason;
                }
                else
                {
                    dest.WaitReason = OutputWaitReason.None;
                }

                if (dest.RuntimeState is CaptureState.Lost or CaptureState.Failed)
                {
                    if (destMeters.TryGetValue(id, out MeterTracker? m))
                        m.Reset();
                    if (dest.Kind == DestinationKind.Ear ||
                        (listening.Kind != ListeningKind.None && listening.DestinationId == id))
                    {
                        listening = ListeningTarget.None;
                    }
                    needTopologyReconcile = true;
                }
                else if (polledOutputId.HasValue && dest.RuntimeState == CaptureState.Running && mode is AppMode.Checking or AppMode.Sending)
                {
                    if (destMeters.TryGetValue(id, out MeterTracker? m))
                        m.UpdateOutput(peak, stats, currentAutoReduce, nowTicks, freq);
                }
                else
                {
                    if (destMeters.TryGetValue(id, out MeterTracker? m))
                        m.Reset();
                }
            }

            // Ensure unregistered sources/destinations and stopped/preview modes have empty meters.
            if (mode is AppMode.Stopped or AppMode.Error)
            {
                ResetAllMetersLocked();
            }
            else
            {
                foreach (SourceEntry s in sources)
                {
                    if (!runtimeCaptures.TryGetValue(s.Id, out RuntimeCapture? rt) ||
                        rt.InstanceVersion != s.InstanceVersion ||
                        s.RuntimeState != CaptureState.Running)
                    {
                        if (sourceMeters.TryGetValue(s.Id, out MeterTracker? m))
                            m.Reset();
                    }
                }

                foreach (DestinationEntry d in destinations)
                {
                    if (mode == AppMode.Preview ||
                        !runtimeOutputs.TryGetValue(d.Id, out RuntimeOutput? rt) ||
                        !rt.EngineOutputId.HasValue)
                    {
                        if (destMeters.TryGetValue(d.Id, out MeterTracker? m))
                            m.Reset();
                    }
                }
            }

            if (CheckPreviewEmptyAndStopLocked(clearNotice: false))
                return;

            if (needTopologyReconcile)
                MarkTopologyChangedLocked();
        }
    }

    private void MarkTopologyChangedLocked()
    {
        topologyVersion++;
        DetachOutputsLocked();
        MarkUnavailableLocked();
        SignalReconcileLocked();
    }

    private void SignalReconcileLocked()
    {
        reconcileRequestedVersion++;
        reconcileSignal.Set();
    }

    private void ReconcileLoop()
    {
        while (true)
        {
            reconcileSignal.WaitOne();

            while (true)
            {
                int targetVersion;
                Task stopToWait;
                lock (stateLock)
                {
                    if (disposed)
                        return;
                    targetVersion = reconcileRequestedVersion;
                    stopToWait = activeStopTask;
                }

                // Wait for any in-flight StopAll/ErrorStop to complete before starting anything new!
                if (!stopToWait.IsCompleted)
                {
                    try { stopToWait.Wait(); } catch { }
                }

                onBeforeReconcileStep?.Invoke();

                MixEngine? stepEngine = null;
                try { ReconcileOnce(out stepEngine); }
                catch (Exception e)
                {
                    lock (stateLock)
                        if (stepEngine == null || stepEngine == engine)
                            TriggerEngineFailure(e.HResult, "音声の設定に失敗しました。");
                }

                lock (stateLock)
                {
                    if (disposed)
                        return;
                    reconcileCompletedVersion = Math.Max(reconcileCompletedVersion, targetVersion);
                    if (reconcileRequestedVersion == targetVersion)
                        break;
                }
            }
        }
    }

    private void ReconcileOnce(out MixEngine? stepEngine)
    {
        stepEngine = null;
        ReconcilePlan plan;
        lock (stateLock)
        {
            if (disposed)
                return;
            if (isStopping || !activeStopTask.IsCompleted)
                return;
            // 録音の後始末は待たない。待つと、その間のミュートや音量の操作が送信に届かない。
            if (mode is AppMode.Error or AppMode.Stopped ||
                parts.Any(x => x.Cancelled && !x.Detached && x.Kind != PartKind.Recording))
                return;

            plan = CaptureReconcilePlanLocked();
            stepEngine = plan.Engine;
        }

        // Fast-path: engine already running, same sources & outputs registered -> atomic SetRoutes per output!
        if (plan.EngineRunning && CanUseRoutesOnlyFastPath(plan))
        {
            ApplyAutoReduceIfNeeded(plan);
            if (!ApplyAllOutputRoutesAtomic(plan))
                return;
            CompleteReconcileIndicators(plan);
            return;
        }

        // 2. Apply mutes / gain reductions on remaining registered outputs before adding new sound.
        ApplyMutesAndReductionsOnExistingOutputs(plan);

        // 3. Remove obsolete sources (first RemoveSource all, then Stop all in parallel).
        if (!RemoveObsoleteSources(plan))
            return;

        // 4. Start & register new sources (keeping valid started sources, aborting before new sound if topology changed).
        if (!AddMissingSources(plan))
            return;

        if (!IsPlanTopologyCurrent(plan))
            return;

        // 5. Start MixEngine if not yet running (remove ALL outputs first per m3-ui.md L245!).
        if (!EnsureEngineStarted(plan))
            return;

        if (!IsPlanTopologyCurrent(plan))
            return;

        // 6. Start & register missing outputs (verifying plan freshness before and after Start).
        if (!AddMissingOutputs(plan))
            return;

        if (!IsPlanTopologyCurrent(plan))
            return;

        // 7. Apply AutoReduce and final routes for all registered outputs from live state.
        ApplyAutoReduceIfNeeded(plan);
        if (!ApplyAllOutputRoutesAtomic(plan))
            return;

        CompleteReconcileIndicators(plan);
    }

    private void CompleteReconcileIndicators(ReconcilePlan plan)
    {
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error)
                return;

            if (isStarting &&
                startEpoch == plan.StartEpoch &&
                mode == plan.Mode &&
                topologyVersion == plan.TopologyVersion &&
                !plan.DesiredSources.Any(ds => !runtimeCaptures.ContainsKey(ds.Id) && HasPendingCapturePartLocked(ds.Id, ds.Target)))
            {
                isStarting = false;
            }
        }
    }

    private bool CanUseRoutesOnlyFastPath(ReconcilePlan plan)
    {
        lock (stateLock)
        {
            if (plan.DesiredSources.Count != runtimeCaptures.Count)
                return false;
            foreach (DesiredSource ds in plan.DesiredSources)
            {
                if (!runtimeCaptures.TryGetValue(ds.Id, out RuntimeCapture? rt) || rt.InstanceVersion != ds.InstanceVersion)
                    return false;
            }

            if (plan.DesiredOutputs.Count != runtimeOutputs.Count)
                return false;
            foreach (DesiredOutput doOut in plan.DesiredOutputs)
            {
                if (!runtimeOutputs.TryGetValue(doOut.Id, out RuntimeOutput? rt) ||
                    rt.InstanceVersion != doOut.InstanceVersion ||
                    !rt.EngineOutputId.HasValue)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private void ApplyMutesAndReductionsOnExistingOutputs(ReconcilePlan plan)
    {
        foreach (DesiredOutput dest in plan.DesiredOutputs)
        {
            RuntimeOutput? rt;
            Dictionary<int, SourceId> activeSrcEngineIds;
            Dictionary<int, Route>? prevRoutes;
            Dictionary<int, Route> desiredRoutes;

            lock (stateLock)
            {
                if (!runtimeOutputs.TryGetValue(dest.Id, out rt) || !rt.EngineOutputId.HasValue || rt.InstanceVersion != dest.InstanceVersion)
                    continue;
                if (!lastSentRoutesByDest.TryGetValue(dest.Id, out Dictionary<int, Route>? existingPrev))
                    continue;

                prevRoutes = new Dictionary<int, Route>(existingPrev);
                activeSrcEngineIds = runtimeCaptures.ToDictionary(kv => kv.Key, kv => kv.Value.EngineSourceId);
                desiredRoutes = ComputeLiveDesiredRoutesForDestLocked(dest.Id);
            }

            bool anyReduction = false;
            var reduced = new List<(SourceId Source, Route Route)>();
            foreach ((int sid, SourceId engSid) in activeSrcEngineIds)
            {
                Route prev = prevRoutes.GetValueOrDefault(sid, new Route(false, 1f, false));
                Route next = desiredRoutes.GetValueOrDefault(sid, new Route(false, 1f, false));

                Route stepRoute;
                if (!next.Enabled && prev.Enabled)
                {
                    stepRoute = new Route(false, 1f, false);
                    anyReduction = true;
                }
                else if (next.Enabled && prev.Enabled && next.Gain < prev.Gain)
                {
                    stepRoute = next;
                    anyReduction = true;
                }
                else
                {
                    stepRoute = prev;
                }

                if (stepRoute.Enabled)
                    reduced.Add((engSid, stepRoute));
            }

            if (anyReduction)
            {
                try { plan.Engine.SetRoutes(rt.EngineOutputId.Value, reduced.ToArray()); }
                catch (ArgumentException) { }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
        }
    }

    private bool RemoveObsoleteSources(ReconcilePlan plan)
    {
        var removed = new List<(SourceId Id, Part Part)>();
        SourceId[] orphaned;
        lock (stateLock)
        {
            if (!IsPlanTopologyCurrent(plan)) return false;
            foreach (var (sid, rt) in runtimeCaptures.ToArray())
            {
                if (plan.DesiredSources.Any(x => x.Id == sid && x.InstanceVersion == rt.InstanceVersion))
                    continue;
                runtimeCaptures.Remove(sid);
                if (sourceMeters.TryGetValue(sid, out var meter)) meter.Reset();
                SourceEntry? srcEntry = sources.FirstOrDefault(s => s.Id == sid && s.InstanceVersion == rt.InstanceVersion);
                if (srcEntry is not null && srcEntry.RuntimeState is CaptureState.Starting or CaptureState.Running)
                    srcEntry.RuntimeState = CaptureState.Stopped;
                var p = parts.Single(x => x.Handle == rt.Handle);
                p.UnregisterPending = true;
                RequestLocked(p, clock.GetTimestamp(), signal: false);
                removed.Add((rt.EngineSourceId, p));
            }
            var keep = runtimeCaptures.Values.Select(x => x.EngineSourceId).ToHashSet();
            orphaned = registeredEngineSources.Where(x => !keep.Contains(x)).ToArray();
        }
        Exception? error = null;
        try
        {
            foreach (var id in orphaned)
            {
                plan.Engine.RemoveSource(id);
                lock (stateLock)
                    if (engine == plan.Engine) registeredEngineSources.Remove(id);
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
                foreach (var item in removed)
                {
                    item.Part.UnregisterPending = false;
                    item.Part.UnregisteredAt = at;
                    if (error is not null) item.Part.UnregisterError ??= error;
                    if (item.Part.Finished is not null)
                        CollectLocked(item.Part, Math.Max(item.Part.Finished.At, at));
                }
            }
            foreach (var item in removed) item.Part.Stop.Set();
        }
        foreach (var item in removed) item.Part.Done.Task.Wait();
        return IsPlanTopologyCurrent(plan);
    }

    private bool AddMissingSources(ReconcilePlan plan)
    {
        foreach (var ds in plan.DesiredSources)
        {
            Part p;
            lock (stateLock)
            {
                if (!IsSourceStillDesired(plan.StartEpoch, ds)) return false;
                if (runtimeCaptures.ContainsKey(ds.Id)) continue;
                if (IsSourceUnconfirmedLocked(ds.Target))
                {
                    MarkSourceRowFailed(ds.Id, ds.InstanceVersion, unchecked((int)0x800705B4));
                    return false;
                }
                if (HasPendingCapturePartLocked(ds.Id, ds.Target))
                    continue;
                p = ReserveLocked(PartKind.Capture, ds.Id, ds.InstanceVersion);
                p.SourceTarget = ds.Target;
            }
            if (!Prepare(p, () => ds.Target.Kind == SourceKind.Microphone
                    ? captureFactory.CreateForMicrophone(ds.Target.MicrophoneId!)
                    : captureFactory.CreateForApp(ds.Target.AppKey!.Value),
                h => ((ICaptureHandle)h).Start())) return false;

            var handle = (ICaptureHandle)p.Handle!;
            var status = handle.Status;
            lock (stateLock)
            {
                if (p.Cancelled) return false;
                if (status.State is CaptureState.Lost or CaptureState.Failed)
                {
                    RecordTerminalLocked(p, status);
                    ApplyCaptureTerminalStateLocked(ds.Id, ds.InstanceVersion, status);
                    RequestLocked(p, clock.GetTimestamp());
                    if (!CheckPreviewEmptyAndStopLocked(clearNotice: false))
                        MarkTopologyChangedLocked();
                    return false;
                }
                if (!IsSourceStillDesired(plan.StartEpoch, ds))
                {
                    RequestLocked(p, clock.GetTimestamp());
                    return false;
                }
            }
            var id = plan.Engine.AddSource(handle.Queue);
            bool published = false;
            lock (stateLock)
            {
                if (plan.Engine == engine) registeredEngineSources.Add(id);
                if (!p.Cancelled && IsSourceStillDesired(plan.StartEpoch, ds))
                {
                    runtimeCaptures[ds.Id] = new RuntimeCapture(handle, id, p);
                    sources.First(x => x.Id == ds.Id).RuntimeState = status.State;
                    published = true;
                }
                else if (!p.Cancelled)
                {
                    RequestLocked(p, clock.GetTimestamp());
                }
            }
            if (!published)
            {
                try { plan.Engine.RemoveSource(id); }
                catch (ObjectDisposedException) { }
                lock (stateLock)
                    if (plan.Engine == engine) registeredEngineSources.Remove(id);
                return false;
            }
            if (!IsPlanTopologyCurrent(plan)) return false;
        }
        return true;
    }

    private bool EnsureEngineStarted(ReconcilePlan plan)
    {
        if (plan.EngineRunning) return true;
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Part p;
        Lock lifecycle;
        lock (stateLock)
        {
            if (!IsPlanTopologyCurrent(plan)) return false;
            lifecycle = engineLifecycleLock;
            p = ReserveLocked(PartKind.Engine);
            p.Handle = plan.Engine;
            p.Ready.Set();
            results.Remove(plan.Engine);
            // Earlier removals run before this command. Stop leaves registrations
            // behind, so clear every remaining output before restarting.
            registration.Enqueue(() =>
            {
                try
                {
                    OutputId[] ids;
                    lock (stateLock)
                    {
                        if (engine != plan.Engine) return;
                        ids = registeredEngineOutputs.ToArray();
                    }
                    foreach (var id in ids)
                    {
                        plan.Engine.RemoveOutput(id);
                        lock (stateLock)
                            if (engine == plan.Engine) registeredEngineOutputs.Remove(id);
                    }
                    cleared.TrySetResult();
                }
                catch (Exception e) { cleared.TrySetException(e); }
            });
        }
        if (Task.WaitAny(cleared.Task, p.Done.Task) != 0) return false;
        cleared.Task.GetAwaiter().GetResult();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Launch("StartEngine", () =>
        {
            try
            {
                lock (lifecycle)
                {
                    lock (stateLock) if (p.Cancelled) return;
                    plan.Engine.Start();
                }
                var status = plan.Engine.Status;
                lock (stateLock)
                {
                    if (p.Cancelled) return;
                    if (status.State == EngineState.Failed)
                        TriggerEngineFailure(status.ErrorCode, "音声の合成を開始できませんでした。");
                    else engineRunning = true;
                }
            }
            catch (Exception e)
            {
                lock (stateLock)
                    if (engine == plan.Engine) TriggerEngineFailure(e.HResult, "音声の合成を開始できませんでした。");
            }
            finally { started.TrySetResult(); }
        });
        return Task.WaitAny(started.Task, p.Done.Task) == 0 && IsPlanTopologyCurrent(plan);
    }

    private bool AddMissingOutputs(ReconcilePlan plan)
    {
        foreach (var dest in plan.DesiredOutputs)
        {
            Part p;
            lock (stateLock)
            {
                if (!IsOutputStillDesired(plan, dest)) return false;
                if (runtimeOutputs.ContainsKey(dest.Id)) continue;
                if (!DestinationValidator.IsValidDeviceId(dest.Target.DeviceId))
                {
                    MarkDestinationFailed(dest.Id, dest.InstanceVersion, RenderNative.EInvalidArg, FailureStage.InvalidTarget);
                    return false;
                }
                if (IsUnavailableLocked(dest.Target.Kind, dest.Target.DeviceId))
                {
                    MarkDestinationFailed(dest.Id, dest.InstanceVersion, RenderNative.ErrorTimeout, FailureStage.PreviousOutputPending);
                    return false;
                }
                p = ReserveLocked(PartKind.Output, dest.Id, dest.InstanceVersion,
                    dest.Target.Kind == DestinationKind.VirtualMic ? sending : all);
                p.Target = dest.Target;
            }
            if (!Prepare(p, () => dest.Target.Kind == DestinationKind.VirtualMic
                    ? outputFactory.CreateVirtualMic(dest.Target.DeviceId!)
                    : outputFactory.CreateEar(dest.Target.DeviceId!),
                h => ((IOutputHandle)h).Start(p.Permit))) return false;
            if (!RegisterOutput(plan, dest, p, (IOutputHandle)p.Handle!)) return false;
        }
        return true;
    }

    private void ApplyAutoReduceIfNeeded(ReconcilePlan plan)
    {
        bool desiredAutoReduce;
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error)
                return;
            desiredAutoReduce = autoReduce;
        }

        if (lastAppliedAutoReduce == desiredAutoReduce)
            return;

        try
        {
            plan.Engine.AutoReduce = desiredAutoReduce;
            lastAppliedAutoReduce = desiredAutoReduce;
        }
        catch (Exception ex)
        {
            lock (stateLock)
                if (plan.Engine == engine)
                    TriggerEngineFailure(ex.HResult, "自動音量調整の設定に失敗しました。");
        }
    }

    private bool ApplyAllOutputRoutesAtomic(ReconcilePlan plan)
    {
        foreach (DesiredOutput dest in plan.DesiredOutputs)
        {
            RuntimeOutput? rt;
            OutputId engOid;
            Dictionary<int, Route> desiredRoutes;
            (SourceId Source, Route Route)[] routePairs;

            lock (stateLock)
            {
                if (disposed ||
                    startEpoch != plan.StartEpoch ||
                    mode != plan.Mode ||
                    topologyVersion != plan.TopologyVersion)
                {
                    return false;
                }

                if (!runtimeOutputs.TryGetValue(dest.Id, out rt) ||
                    !rt.EngineOutputId.HasValue ||
                    rt.InstanceVersion != dest.InstanceVersion)
                {
                    continue;
                }

                engOid = rt.EngineOutputId.Value;
                desiredRoutes = ComputeLiveDesiredRoutesForDestLocked(dest.Id);

                var pairs = new List<(SourceId Source, Route Route)>(runtimeCaptures.Count);
                foreach ((int sid, RuntimeCapture capRt) in runtimeCaptures)
                {
                    Route r = desiredRoutes.GetValueOrDefault(sid, new Route(false, 1f, false));
                    pairs.Add((capRt.EngineSourceId, r));
                }
                routePairs = pairs.ToArray();
            }

            try
            {
                plan.Engine.SetRoutes(engOid, routePairs);
            }
            catch (ArgumentException) { continue; }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }

            lock (stateLock)
            {
                if (runtimeOutputs.TryGetValue(dest.Id, out RuntimeOutput? cur) && ReferenceEquals(cur, rt))
                    lastSentRoutesByDest[dest.Id] = desiredRoutes;

                if (disposed ||
                    startEpoch != plan.StartEpoch ||
                    mode != plan.Mode ||
                    topologyVersion != plan.TopologyVersion)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private Dictionary<int, Route> ComputeLiveDesiredRoutesForDestLocked(int destId)
    {
        var result = new Dictionary<int, Route>(sources.Count);
        DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
        if (dest is null)
            return result;

        // Listening overrides Ear output ONLY!
        if (dest.Kind == DestinationKind.Ear && listening.Kind != ListeningKind.None)
        {
            if (dest.ColumnMuted)
                return result; // All routes omitted -> (false, 1, false)

            if (listening.Kind == ListeningKind.Cell)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == listening.SourceId);
                if (src is not null &&
                    src.Target.IsAssigned &&
                    src.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                    cells.TryGetValue((listening.SourceId, listening.DestinationId), out CellSettings cs))
                {
                    result[listening.SourceId] = new Route(true, cs.VolumePercent / 100f, false);
                }
                return result;
            }

            if (listening.Kind == ListeningKind.Destination)
            {
                return ComputeLiveNormalRoutesForDestLocked(listening.DestinationId);
            }
        }

        return ComputeLiveNormalRoutesForDestLocked(destId);
    }

    private Dictionary<int, Route> ComputeLiveNormalRoutesForDestLocked(int destId)
    {
        var result = new Dictionary<int, Route>(sources.Count);
        DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
        if (dest is null)
            return result;

        bool colMuted = dest.ColumnMuted;
        foreach (SourceEntry s in sources)
        {
            if (!s.Target.IsAssigned || s.RuntimeState is CaptureState.Lost or CaptureState.Failed)
                continue;
            if (!cells.TryGetValue((s.Id, destId), out CellSettings cs))
                continue;

            bool muted = cs.Muted || s.RowMuted || colMuted;
            float gain = cs.VolumePercent / 100f;
            result[s.Id] = new Route(!muted, gain, false);
        }

        return result;
    }

    private void MarkSourceRowFailed(int sourceId, int instanceVersion, int code)
    {
        lock (stateLock)
        {
            SourceEntry? src = sources.FirstOrDefault(s => s.Id == sourceId);
            if (src is null || src.InstanceVersion != instanceVersion)
                return;

            src.RuntimeState = CaptureState.Failed;
            src.ErrorCode = code;

            if (sourceMeters.TryGetValue(sourceId, out MeterTracker? m))
                m.Reset();

            if (listening.Kind == ListeningKind.Cell && listening.SourceId == sourceId)
                listening = ListeningTarget.None;

            if (!CheckPreviewEmptyAndStopLocked(clearNotice: false))
                MarkTopologyChangedLocked();
        }
    }

    private void CheckPreviousOutputLocked(DestinationEntry dest)
    {
        if (IsUnavailableLocked(dest.Kind, dest.Target.DeviceId ?? dest.Target.SavedDeviceId))
            SetDestinationFailedLocked(dest, RenderNative.ErrorTimeout, FailureStage.PreviousOutputPending);
    }

    private void SetDestinationFailedLocked(DestinationEntry dest, int code, FailureStage? stage)
    {
        // Before reservation there is no Part to deduplicate by. Undo can restore an already failed row.
        if (stage.HasValue && dest.RuntimeState != CaptureState.Failed)
        {
            var target = dest.Kind == DestinationKind.Ear ? DiagnosticTarget.Ear : DiagnosticTarget.VirtualMic;
            diagnostics?.TryRecord(new FailureEvent(DateTime.UtcNow, target, CaptureState.Failed, stage.Value, code, mode));
        }
        dest.RuntimeState = CaptureState.Failed;
        dest.ErrorCode = code;
        dest.WaitReason = OutputWaitReason.None;
    }

    // Start errors on an existing Part have already been recorded by RecordTerminalLocked.
    private void MarkDestinationFailed(int destId, int instanceVersion, int code, FailureStage? stage = null)
    {
        lock (stateLock)
        {
            DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
            if (dest is null || dest.InstanceVersion != instanceVersion)
                return;

            SetDestinationFailedLocked(dest, code, stage);

            if (destMeters.TryGetValue(destId, out MeterTracker? m))
                m.Reset();

            if (dest.Kind == DestinationKind.Ear ||
                (listening.Kind != ListeningKind.None && listening.DestinationId == destId))
            {
                listening = ListeningTarget.None;
            }

            MarkTopologyChangedLocked();
        }
    }

    private bool IsPlanTopologyCurrent(ReconcilePlan plan)
    {
        lock (stateLock)
        {
            return !disposed &&
                startEpoch == plan.StartEpoch &&
                mode == plan.Mode &&
                topologyVersion == plan.TopologyVersion;
        }
    }

    private bool IsSourceStillDesired(long expectedEpoch, DesiredSource ds)
    {
        lock (stateLock)
        {
            if (disposed || startEpoch != expectedEpoch || mode is not (AppMode.Preview or AppMode.Checking or AppMode.Sending))
                return false;

            SourceEntry? entry = sources.FirstOrDefault(s => s.Id == ds.Id);
            return entry is not null &&
                entry.InstanceVersion == ds.InstanceVersion &&
                IsSourceEligibleForCaptureLocked(entry, applyPreviewExclusions: mode == AppMode.Preview);
        }
    }

    private bool IsOutputStillDesired(ReconcilePlan plan, DesiredOutput dest)
    {
        lock (stateLock)
        {
            if (disposed ||
                startEpoch != plan.StartEpoch ||
                mode != plan.Mode ||
                topologyVersion != plan.TopologyVersion)
            {
                return false;
            }

            DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == dest.Id);
            return entry is not null &&
                entry.InstanceVersion == dest.InstanceVersion &&
                entry.Target.IsAssigned &&
                entry.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                ((mode is AppMode.Checking or AppMode.Sending && entry.Kind == DestinationKind.Ear) ||
                 (mode == AppMode.Sending && entry.Kind == DestinationKind.VirtualMic));
        }
    }

    private void ResetAllMetersLocked()
    {
        foreach (MeterTracker m in sourceMeters.Values)
            m.Reset();
        foreach (MeterTracker m in destMeters.Values)
            m.Reset();
    }

    private ReconcilePlan CaptureReconcilePlanLocked()
    {
        var desiredSources = new List<DesiredSource>();
        if (mode is AppMode.Preview or AppMode.Checking or AppMode.Sending)
        {
            bool applyPreviewExclusions = mode == AppMode.Preview;
            foreach (SourceEntry s in sources)
            {
                if (IsSourceEligibleForCaptureLocked(s, applyPreviewExclusions))
                    desiredSources.Add(new DesiredSource(s.Id, s.Target, s.RowMuted, s.InstanceVersion));
            }
        }

        var desiredOutputs = new List<DesiredOutput>();
        if (mode is AppMode.Checking or AppMode.Sending)
        {
            foreach (DestinationEntry d in destinations)
            {
                bool shouldBeRegistered = d.Target.IsAssigned &&
                    d.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                    ((d.Kind == DestinationKind.Ear) ||
                     (mode == AppMode.Sending && d.Kind == DestinationKind.VirtualMic));
                if (shouldBeRegistered)
                    desiredOutputs.Add(new DesiredOutput(d.Id, d.Target, d.ColumnMuted, d.InstanceVersion));
            }
        }

        return new ReconcilePlan(
            engine,
            engineRunning,
            mode,
            startEpoch,
            topologyVersion,
            desiredSources,
            desiredOutputs);
    }

    private sealed record DesiredSource(int Id, SourceTarget Target, bool RowMuted, int InstanceVersion);
    private sealed record DesiredOutput(int Id, DestinationTarget Target, bool ColumnMuted, int InstanceVersion);

    private sealed record ReconcilePlan(
        MixEngine Engine,
        bool EngineRunning,
        AppMode Mode,
        long StartEpoch,
        long TopologyVersion,
        List<DesiredSource> DesiredSources,
        List<DesiredOutput> DesiredOutputs);
}
