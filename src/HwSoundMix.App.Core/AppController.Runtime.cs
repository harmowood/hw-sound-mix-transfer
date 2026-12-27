using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

public sealed partial class AppController
{
    private readonly Dictionary<int, Dictionary<int, Route>> lastSentRoutesByDest = [];
    private int reconcileCompletedVersion;
    private int reconcileRequestedVersion;

    internal void WaitForReconcileIdle(int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            Task stopTask;
            bool done;
            lock (stateLock)
            {
                stopTask = activeStopTask;
                done = stopTask.IsCompleted && reconcileCompletedVersion >= reconcileRequestedVersion && !isStopping;
            }

            if (done)
                return;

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
        bool isActiveMode;
        bool currentAutoReduce;
        List<(int Id, RuntimeCapture Runtime)> capList;
        List<(int Id, RuntimeOutput Runtime)> outList;

        lock (stateLock)
        {
            if (disposed)
                return;

            currentEngine = engine;
            isActiveMode = mode is AppMode.Checking or AppMode.Sending;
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
            TriggerEngineFailure(engStatus.ErrorCode, "音声の合成を続けられなくなりました。停止中に戻してからやり直してください。");
            return;
        }

        // 2. Read capture statuses and source peaks (single read per source!).
        var capResults = new List<(int Id, int InstanceVersion, CaptureStatus Status, float Peak)>(capList.Count);
        foreach ((int id, RuntimeCapture rt) in capList)
        {
            CaptureStatus st;
            try { st = rt.Handle.Status; }
            catch (ObjectDisposedException) { continue; }

            float peak = 0f;
            if (isActiveMode && st.State is not (CaptureState.Lost or CaptureState.Failed))
            {
                try { peak = currentEngine.TakeSourcePeak(rt.EngineSourceId); }
                catch (ArgumentException) { peak = 0f; }
                catch (ObjectDisposedException) { peak = 0f; }
            }

            capResults.Add((id, rt.InstanceVersion, st, peak));
        }

        // 3. Read output statuses, peaks, and stats (single read per output!).
        var outResults = new List<(int Id, int InstanceVersion, CaptureStatus Status, bool Registered, float Peak, OutputStats Stats)>(outList.Count);
        foreach ((int id, RuntimeOutput rt) in outList)
        {
            CaptureStatus st;
            try { st = rt.Handle.Status; }
            catch (ObjectDisposedException) { continue; }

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

            outResults.Add((id, rt.InstanceVersion, st, registered, peak, stats));
        }

        // 4. Apply polled observations under stateLock (matching InstanceVersion!).
        lock (stateLock)
        {
            if (disposed || !ReferenceEquals(engine, currentEngine))
                return;

            bool needTopologyReconcile = false;

            foreach ((int id, int version, CaptureStatus st, float peak) in capResults)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == id);
                if (src is null || src.InstanceVersion != version)
                    continue;

                // Preserve Lost/Failed state if already set until reselect.
                if (src.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
                {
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
                else if (mode is AppMode.Checking or AppMode.Sending)
                {
                    if (sourceMeters.TryGetValue(id, out MeterTracker? m))
                        m.UpdateSource(peak, nowTicks, freq);
                }
            }

            foreach ((int id, int version, CaptureStatus st, bool registered, float peak, OutputStats stats) in outResults)
            {
                DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == id);
                if (dest is null || dest.InstanceVersion != version)
                    continue;

                if (dest.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
                {
                    dest.RuntimeState = st.State;
                    dest.ErrorCode = st.ErrorCode;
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
                else if (registered && mode is AppMode.Checking or AppMode.Sending)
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

            // Ensure unregistered destinations and stopped mode have empty meters.
            if (mode is AppMode.Stopped or AppMode.Error)
            {
                ResetAllMetersLocked();
            }
            else
            {
                foreach (DestinationEntry d in destinations)
                {
                    if (!runtimeOutputs.TryGetValue(d.Id, out RuntimeOutput? rt) || !rt.EngineOutputId.HasValue)
                    {
                        if (destMeters.TryGetValue(d.Id, out MeterTracker? m))
                            m.Reset();
                    }
                }
            }

            if (needTopologyReconcile)
                MarkTopologyChangedLocked();
        }
    }

    private void MarkTopologyChangedLocked()
    {
        topologyVersion++;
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

                ReconcileOnce();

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

    private void ReconcileOnce()
    {
        ReconcilePlan plan;
        lock (stateLock)
        {
            if (disposed)
                return;
            if (isStopping || !activeStopTask.IsCompleted)
                return;
            if (mode == AppMode.Error)
                return;

            plan = CaptureReconcilePlanLocked();
        }

        if (plan.Mode == AppMode.Stopped)
        {
            ReconcileStopped(plan);
            return;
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

        // Ordered safe reconciliation (m3-ui.md L232):
        // 1. Remove ALL obsolete outputs (first RemoveOutput all, then Stop all in parallel).
        if (!RemoveObsoleteOutputs(plan))
            return;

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

            if (isStoppingSend && mode == AppMode.Checking)
            {
                bool anyVmicLeft = runtimeOutputs.Any(kv =>
                {
                    DestinationEntry? d = destinations.FirstOrDefault(x => x.Id == kv.Key);
                    return d is null || d.Kind == DestinationKind.VirtualMic;
                });
                if (!anyVmicLeft)
                    isStoppingSend = false;
            }

            if (isStarting &&
                startEpoch == plan.StartEpoch &&
                mode == plan.Mode &&
                topologyVersion == plan.TopologyVersion)
            {
                isStarting = false;
            }
        }
    }

    private void ReconcileStopped(ReconcilePlan plan)
    {
        List<(int Id, DestinationKind Kind)> outTargets;
        List<int> capIds;
        lock (stateLock)
        {
            outTargets = runtimeOutputs.Keys.Select(did =>
            {
                DestinationEntry? d = destinations.FirstOrDefault(x => x.Id == did);
                return (did, d?.Kind ?? DestinationKind.VirtualMic);
            }).ToList();
            capIds = runtimeCaptures.Keys.ToList();
        }

        RemoveRuntimeOutputsBatch(plan.Engine, outTargets, invokeVmicHook: false);
        RemoveRuntimeCapturesBatch(plan.Engine, capIds);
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

    private bool RemoveObsoleteOutputs(ReconcilePlan plan)
    {
        var desiredById = plan.DesiredOutputs.ToDictionary(d => d.Id);
        List<(int Id, DestinationKind Kind)> toRemove = [];

        lock (stateLock)
        {
            foreach ((int did, RuntimeOutput rt) in runtimeOutputs)
            {
                if (!desiredById.TryGetValue(did, out DesiredOutput? desired) || desired.InstanceVersion != rt.InstanceVersion)
                {
                    DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == did);
                    DestinationKind kind = entry?.Kind ?? DestinationKind.VirtualMic;
                    toRemove.Add((did, kind));
                }
            }
        }

        if (!RemoveRuntimeOutputsBatch(plan.Engine, toRemove, invokeVmicHook: true))
            return false;

        lock (stateLock)
        {
            if (isStoppingSend && mode == AppMode.Checking)
            {
                bool anyVmicLeft = runtimeOutputs.Any(kv =>
                {
                    DestinationEntry? d = destinations.FirstOrDefault(x => x.Id == kv.Key);
                    return d is null || d.Kind == DestinationKind.VirtualMic;
                });
                if (!anyVmicLeft)
                    isStoppingSend = false;
            }
        }

        return true;
    }

    private bool RemoveRuntimeOutputsBatch(
        MixEngine eng,
        IReadOnlyList<(int Id, DestinationKind Kind)> targets,
        bool invokeVmicHook)
    {
        if (invokeVmicHook && targets.Any(t => t.Kind == DestinationKind.VirtualMic))
            onBeforeRemoveVirtualMic?.Invoke();

        var removed = new List<RuntimeOutput>(targets.Count);
        List<OutputId> orphanedOutputs;

        lock (stateLock)
        {
            foreach ((int did, _) in targets)
            {
                if (runtimeOutputs.Remove(did, out RuntimeOutput? rt))
                {
                    removed.Add(rt);
                    lastSentRoutesByDest.Remove(did);
                    if (destMeters.TryGetValue(did, out MeterTracker? m))
                        m.Reset();
                }
            }

            var remainingOutIds = runtimeOutputs.Values
                .Where(v => v.EngineOutputId.HasValue)
                .Select(v => v.EngineOutputId!.Value)
                .ToHashSet();
            var removedOutIds = removed
                .Where(v => v.EngineOutputId.HasValue)
                .Select(v => v.EngineOutputId!.Value)
                .ToHashSet();

            orphanedOutputs = registeredEngineOutputs
                .Where(id => !remainingOutIds.Contains(id) && !removedOutIds.Contains(id))
                .ToList();
        }

        // Phase 1: Remove ALL target & orphaned outputs from MixEngine BEFORE stopping any handle!
        foreach (OutputId oid in orphanedOutputs)
        {
            try { eng.RemoveOutput(oid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineOutputs.Remove(oid);
        }

        foreach (RuntimeOutput rt in removed)
        {
            if (!rt.EngineOutputId.HasValue)
                continue;

            OutputId oid = rt.EngineOutputId.Value;
            try { eng.RemoveOutput(oid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineOutputs.Remove(oid);
        }

        if (removed.Count == 0)
            return true;

        // Phase 2: Stop and dispose ALL handles in parallel, continuing even if one throws!
        Task<Exception?>[] stopTasks = removed.Select(rt => Task.Run(() =>
        {
            try
            {
                rt.Handle.Stop();
                try { rt.Handle.Dispose(); } catch { }
                return (Exception?)null;
            }
            catch (Exception ex)
            {
                try { rt.Handle.Dispose(); } catch { }
                return ex;
            }
        })).ToArray();

        Task.WaitAll(stopTasks);

        Exception? firstFailure = stopTasks.Select(t => t.Result).FirstOrDefault(e => e is not null);
        if (firstFailure is not null)
        {
            TriggerOutputStopFailure(firstFailure.HResult);
            return false;
        }

        return true;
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
        var desiredById = plan.DesiredSources.ToDictionary(s => s.Id);
        List<int> toRemove = [];

        lock (stateLock)
        {
            foreach ((int sid, RuntimeCapture rt) in runtimeCaptures)
            {
                if (!desiredById.TryGetValue(sid, out DesiredSource? desired) || desired.InstanceVersion != rt.InstanceVersion)
                    toRemove.Add(sid);
            }
        }

        return RemoveRuntimeCapturesBatch(plan.Engine, toRemove);
    }

    private bool RemoveRuntimeCapturesBatch(MixEngine eng, IReadOnlyList<int> targetSourceIds)
    {
        var removed = new List<(int SourceId, RuntimeCapture Runtime)>(targetSourceIds.Count);
        List<SourceId> orphanedSources;

        lock (stateLock)
        {
            foreach (int sid in targetSourceIds)
            {
                if (runtimeCaptures.Remove(sid, out RuntimeCapture? rt))
                {
                    removed.Add((sid, rt));
                    if (sourceMeters.TryGetValue(sid, out MeterTracker? m))
                        m.Reset();
                }
            }

            var remainingSrcIds = runtimeCaptures.Values.Select(v => v.EngineSourceId).ToHashSet();
            var removedSrcIds = removed.Select(v => v.Runtime.EngineSourceId).ToHashSet();
            orphanedSources = registeredEngineSources
                .Where(id => !remainingSrcIds.Contains(id) && !removedSrcIds.Contains(id))
                .ToList();
        }

        // Phase 1: Remove ALL orphaned and obsolete sources from MixEngine first.
        foreach (SourceId engSid in orphanedSources)
        {
            try { eng.RemoveSource(engSid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineSources.Remove(engSid);
        }

        foreach ((_, RuntimeCapture rt) in removed)
        {
            try { eng.RemoveSource(rt.EngineSourceId); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineSources.Remove(rt.EngineSourceId);
        }

        if (removed.Count == 0)
            return true;

        // Phase 2: Stop and dispose ALL removed captures in parallel.
        var stopTasks = removed.Select(item => Task.Run(() =>
        {
            try
            {
                item.Runtime.Handle.Stop();
                try { item.Runtime.Handle.Dispose(); } catch { }
                return (item.SourceId, item.Runtime.InstanceVersion, RowOnlyError: (Exception?)null, GlobalError: (Exception?)null);
            }
            catch (Exception ex)
            {
                try
                {
                    item.Runtime.Handle.StopQueue();
                    try { item.Runtime.Handle.Dispose(); } catch { }
                    return (item.SourceId, item.Runtime.InstanceVersion, RowOnlyError: (Exception?)ex, GlobalError: (Exception?)null);
                }
                catch (Exception qEx)
                {
                    try { item.Runtime.Handle.Dispose(); } catch { }
                    return (item.SourceId, item.Runtime.InstanceVersion, RowOnlyError: (Exception?)null, GlobalError: (Exception?)qEx);
                }
            }
        })).ToArray();

        Task.WaitAll(stopTasks);

        Exception? globalErr = null;
        foreach (var t in stopTasks)
        {
            var r = t.Result;
            if (r.RowOnlyError is not null)
                MarkSourceRowFailed(r.SourceId, r.InstanceVersion, r.RowOnlyError.HResult);
            if (r.GlobalError is not null && globalErr is null)
                globalErr = r.GlobalError;
        }

        if (globalErr is not null)
        {
            TriggerEngineFailure(globalErr.HResult, "取得の停止に失敗しました。停止中に戻してからやり直してください。");
            return false;
        }

        return true;
    }

    private bool AddMissingSources(ReconcilePlan plan)
    {
        foreach (DesiredSource ds in plan.DesiredSources)
        {
            if (!IsSourceStillDesired(plan.StartEpoch, ds))
                return false;

            lock (stateLock)
            {
                if (runtimeCaptures.TryGetValue(ds.Id, out RuntimeCapture? existing) && existing.InstanceVersion == ds.InstanceVersion)
                    continue;
            }

            ICaptureHandle handle;
            try
            {
                handle = ds.Target.Kind == SourceKind.Microphone
                    ? captureFactory.CreateForMicrophone(ds.Target.MicrophoneId!)
                    : captureFactory.CreateForApp(ds.Target.AppKey!.Value);
            }
            catch (Exception ex)
            {
                MarkSourceRowFailed(ds.Id, ds.InstanceVersion, ex.HResult);
                continue;
            }

            if (!IsSourceStillDesired(plan.StartEpoch, ds))
            {
                try { handle.Dispose(); } catch { }
                return false;
            }

            try
            {
                handle.Start();
            }
            catch (Exception ex)
            {
                if (!HandleCaptureException(ds.Id, ds.InstanceVersion, handle, ex))
                    return false;
                continue;
            }

            if (!IsSourceStillDesired(plan.StartEpoch, ds))
            {
                StopAndDisposeDiscardedCapture(ds.Id, ds.InstanceVersion, handle);
                return false;
            }

            SourceId engSid;
            try
            {
                engSid = plan.Engine.AddSource(handle.Queue);
            }
            catch (Exception ex)
            {
                StopAndDisposeDiscardedCapture(ds.Id, ds.InstanceVersion, handle);
                TriggerEngineFailure(ex.HResult, "音源の登録に失敗しました。停止中に戻してからやり直してください。");
                return false;
            }

            bool discard = false;
            lock (stateLock)
            {
                SourceEntry? entry = sources.FirstOrDefault(s => s.Id == ds.Id);
                bool stillValid = !disposed &&
                    startEpoch == plan.StartEpoch &&
                    mode is AppMode.Checking or AppMode.Sending &&
                    entry is not null &&
                    entry.InstanceVersion == ds.InstanceVersion &&
                    entry.Target.IsAssigned &&
                    entry.RuntimeState is not (CaptureState.Lost or CaptureState.Failed);

                if (!stillValid)
                {
                    discard = true;
                }
                else
                {
                    runtimeCaptures[ds.Id] = new RuntimeCapture(handle, engSid, ds.InstanceVersion);
                    registeredEngineSources.Add(engSid);
                    entry!.RuntimeState = handle.Status.State;
                }
            }

            if (discard)
            {
                // Perform RemoveSource and handle.Stop() OUTSIDE stateLock!
                try { plan.Engine.RemoveSource(engSid); } catch { }
                StopAndDisposeDiscardedCapture(ds.Id, ds.InstanceVersion, handle);
                return false;
            }

            // If mode/mutes/deletes changed while waiting in Start(), re-plan now (keeping this started source).
            if (!IsPlanTopologyCurrent(plan))
                return false;
        }

        return true;
    }

    private void StopAndDisposeDiscardedCapture(int sourceId, int instanceVersion, ICaptureHandle handle)
    {
        try
        {
            handle.Stop();
            try { handle.Dispose(); } catch { }
        }
        catch (Exception ex)
        {
            HandleCaptureException(sourceId, instanceVersion, handle, ex);
        }
    }

    private bool EnsureEngineStarted(ReconcilePlan plan)
    {
        if (plan.EngineRunning)
            return true;

        // CRITICAL (m3-ui.md L245): Remove ALL outputs (and any orphaned sources from prior StopAll)
        // before MixEngine.Start so stale routes/sources never play even for 1 block!
        List<(int Id, DestinationKind Kind)> existingOutTargets;
        List<SourceId> orphanedSources;
        lock (stateLock)
        {
            existingOutTargets = runtimeOutputs.Keys.Select(did =>
            {
                DestinationEntry? d = destinations.FirstOrDefault(x => x.Id == did);
                return (did, d?.Kind ?? DestinationKind.VirtualMic);
            }).ToList();
            var activeSrcIds = runtimeCaptures.Values.Select(v => v.EngineSourceId).ToHashSet();
            orphanedSources = registeredEngineSources.Where(id => !activeSrcIds.Contains(id)).ToList();
        }

        if (!RemoveRuntimeOutputsBatch(plan.Engine, existingOutTargets, invokeVmicHook: false))
            return false;

        foreach (SourceId sid in orphanedSources)
        {
            try { plan.Engine.RemoveSource(sid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineSources.Remove(sid);
        }

        lock (engineLifecycleLock)
        {
            if (!IsPlanTopologyCurrent(plan))
                return false;

            try
            {
                plan.Engine.Start();
            }
            catch (Exception ex)
            {
                TriggerEngineFailure(ex.HResult, "音声の合成を開始できませんでした。停止中に戻してからやり直してください。");
                return false;
            }

            EngineStatus st = plan.Engine.Status;
            if (st.State == EngineState.Failed)
            {
                TriggerEngineFailure(st.ErrorCode, "音声の合成を開始できませんでした。停止中に戻してからやり直してください。");
                return false;
            }

            lock (stateLock)
            {
                if (ReferenceEquals(engine, plan.Engine))
                    engineRunning = true;
            }
        }

        return true;
    }

    private bool AddMissingOutputs(ReconcilePlan plan)
    {
        foreach (DesiredOutput dest in plan.DesiredOutputs)
        {
            if (!IsOutputStillDesired(plan, dest))
                return false;

            lock (stateLock)
            {
                if (runtimeOutputs.TryGetValue(dest.Id, out RuntimeOutput? existing) &&
                    existing.InstanceVersion == dest.InstanceVersion &&
                    existing.EngineOutputId.HasValue)
                {
                    continue;
                }
            }

            IOutputHandle handle;
            try
            {
                handle = dest.Target.Kind == DestinationKind.VirtualMic
                    ? outputFactory.CreateVirtualMic(dest.Target.DeviceId!)
                    : outputFactory.CreateEar(dest.Target.DeviceId!);
            }
            catch (Exception ex)
            {
                MarkDestinationFailed(dest.Id, dest.InstanceVersion, ex.HResult);
                continue;
            }

            if (!IsOutputStillDesired(plan, dest))
            {
                try { handle.Dispose(); } catch { }
                return false;
            }

            try
            {
                handle.Start();
            }
            catch (Exception ex)
            {
                try { handle.Dispose(); } catch { }
                MarkDestinationFailed(dest.Id, dest.InstanceVersion, ex.HResult);
                continue;
            }

            if (!IsOutputStillDesired(plan, dest))
            {
                StopAndDisposeDiscardedOutput(handle);
                return false;
            }

            OutputId engOid;
            try
            {
                engOid = plan.Engine.AddOutput(handle.Queue);
            }
            catch (Exception ex)
            {
                StopAndDisposeDiscardedOutput(handle);
                TriggerEngineFailure(ex.HResult, "出力の登録に失敗しました。停止中に戻してからやり直してください。");
                return false;
            }

            bool discard = false;
            lock (stateLock)
            {
                DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == dest.Id);
                bool stillValid = !disposed &&
                    startEpoch == plan.StartEpoch &&
                    mode == plan.Mode &&
                    topologyVersion == plan.TopologyVersion &&
                    entry is not null &&
                    entry.InstanceVersion == dest.InstanceVersion &&
                    entry.Target.IsAssigned &&
                    entry.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                    (entry.Kind == DestinationKind.Ear || mode == AppMode.Sending);

                if (!stillValid)
                {
                    discard = true;
                }
                else
                {
                    runtimeOutputs[dest.Id] = new RuntimeOutput(handle, engOid, dest.InstanceVersion);
                    registeredEngineOutputs.Add(engOid);
                    entry!.RuntimeState = handle.Status.State;
                }
            }

            if (discard)
            {
                // Perform RemoveOutput and handle.Stop() OUTSIDE stateLock!
                try { plan.Engine.RemoveOutput(engOid); } catch { }
                StopAndDisposeDiscardedOutput(handle);
                return false;
            }
        }

        return true;
    }

    private void StopAndDisposeDiscardedOutput(IOutputHandle handle)
    {
        try
        {
            handle.Stop();
            try { handle.Dispose(); } catch { }
        }
        catch (Exception ex)
        {
            try { handle.Dispose(); } catch { }
            TriggerOutputStopFailure(ex.HResult);
        }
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

    private void ExecuteStopAllAsync(
        Task prevStop,
        MixEngine engineToStop,
        List<(int SourceId, int InstanceVersion, ICaptureHandle Handle)> capturesToStop,
        List<(int DestId, int InstanceVersion, IOutputHandle Handle)> outputsToStop,
        long stopEpoch,
        long myStopSeq)
    {
        try { prevStop.Wait(); } catch { }

        StopExecutionResult res = RunParallelStops(engineToStop, capturesToStop, outputsToStop);

        lock (stateLock)
        {
            if (ReferenceEquals(engine, engineToStop))
                engineRunning = false;

            foreach ((int sid, int ver, int code) in res.RowOnlyFailures)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == sid);
                if (src is not null && src.InstanceVersion == ver)
                {
                    src.RuntimeState = CaptureState.Failed;
                    src.ErrorCode = code;
                }
            }

            if (res.EngineError is not null || res.OutputStopError is not null || res.GlobalCaptureError is not null)
            {
                Exception primary = res.OutputStopError ?? res.EngineError ?? res.GlobalCaptureError!;
                mode = AppMode.Error;
                isStarting = false;
                isStoppingSend = false;
                listening = ListeningTarget.None;
                startEpoch++;
                topologyVersion++;
                presetRequestGen++;
                ResetAllMetersLocked();
                errorCode = primary.HResult;
                needsAudioCheckWarning = needsAudioCheckWarning || res.OutputStopError is not null;
                errorMessage = needsAudioCheckWarning
                    ? "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。"
                    : "停止の処理に失敗しました。停止中に戻してからやり直してください。";
                CloseOverlayForErrorLocked();
            }

            if (myStopSeq == stopSeq)
                isStopping = false;

            if (startEpoch != stopEpoch && mode != AppMode.Error)
                SignalReconcileLocked();
        }
    }

    private void ExecuteErrorStopAsync(
        Task prevStop,
        MixEngine engineToStop,
        List<(int SourceId, int InstanceVersion, ICaptureHandle Handle)> capturesToStop,
        List<(int DestId, int InstanceVersion, IOutputHandle Handle)> outputsToStop,
        long myStopSeq)
    {
        try { prevStop.Wait(); } catch { }

        StopExecutionResult res = RunParallelStops(engineToStop, capturesToStop, outputsToStop);

        lock (stateLock)
        {
            if (ReferenceEquals(engine, engineToStop))
                engineRunning = false;

            foreach ((int sid, int ver, int code) in res.RowOnlyFailures)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == sid);
                if (src is not null && src.InstanceVersion == ver)
                {
                    src.RuntimeState = CaptureState.Failed;
                    src.ErrorCode = code;
                }
            }

            if (res.OutputStopError is not null)
            {
                needsAudioCheckWarning = true;
                errorMessage = "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。";
                if (errorCode is null or 0)
                    errorCode = res.OutputStopError.HResult;
            }
            else if (needsAudioCheckWarning)
            {
                errorMessage = "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。";
            }

            if (myStopSeq == stopSeq)
                isStopping = false;
        }
    }

    private StopExecutionResult RunParallelStops(
        MixEngine engineToStop,
        List<(int SourceId, int InstanceVersion, ICaptureHandle Handle)> capturesToStop,
        List<(int DestId, int InstanceVersion, IOutputHandle Handle)> outputsToStop)
    {
        // Run MixEngine.Stop AND all capture/output Stops in parallel (m3-ui.md L238)!
        Task<Exception?> engineStopTask = Task.Run(() =>
        {
            lock (engineLifecycleLock)
            {
                try
                {
                    engineToStop.Stop();
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            }
        });

        var capTasks = capturesToStop.Select(item => Task.Run(() =>
        {
            try
            {
                item.Handle.Stop();
                try { item.Handle.Dispose(); } catch { }
                return (item.SourceId, item.InstanceVersion, RowOnlyFailure: false, GlobalError: (Exception?)null, ErrorCode: 0);
            }
            catch (Exception ex)
            {
                try
                {
                    item.Handle.StopQueue();
                    try { item.Handle.Dispose(); } catch { }
                    return (item.SourceId, item.InstanceVersion, RowOnlyFailure: true, GlobalError: (Exception?)null, ErrorCode: ex.HResult);
                }
                catch (Exception qEx)
                {
                    try { item.Handle.Dispose(); } catch { }
                    return (item.SourceId, item.InstanceVersion, RowOnlyFailure: false, GlobalError: (Exception?)qEx, ErrorCode: qEx.HResult);
                }
            }
        })).ToArray();

        var outTasks = outputsToStop.Select(item => Task.Run(() =>
        {
            try
            {
                item.Handle.Stop();
                try { item.Handle.Dispose(); } catch { }
                return (item.DestId, Error: (Exception?)null);
            }
            catch (Exception ex)
            {
                try { item.Handle.Dispose(); } catch { }
                return (item.DestId, Error: (Exception?)ex);
            }
        })).ToArray();

        // Wait for ALL stops to complete before deciding final state (m3-ui.md L240).
        Task.WaitAll([engineStopTask, .. capTasks, .. outTasks]);

        var rowOnlyFailures = new List<(int SourceId, int InstanceVersion, int ErrorCode)>();
        Exception? globalCaptureErr = null;
        Exception? outputStopErr = null;

        foreach (var ct in capTasks)
        {
            var r = ct.Result;
            if (r.GlobalError is not null && globalCaptureErr is null)
                globalCaptureErr = r.GlobalError;
            else if (r.RowOnlyFailure)
                rowOnlyFailures.Add((r.SourceId, r.InstanceVersion, r.ErrorCode));
        }

        foreach (var ot in outTasks)
        {
            if (ot.Result.Error is not null && outputStopErr is null)
                outputStopErr = ot.Result.Error;
        }

        return new StopExecutionResult(engineStopTask.Result, rowOnlyFailures, globalCaptureErr, outputStopErr);
    }

    private bool HandleCaptureException(int sourceId, int instanceVersion, ICaptureHandle handle, Exception ex)
    {
        try
        {
            handle.StopQueue();
            try { handle.Dispose(); } catch { }
            MarkSourceRowFailed(sourceId, instanceVersion, ex.HResult);
            return true;
        }
        catch (Exception qEx)
        {
            try { handle.Dispose(); } catch { }
            TriggerEngineFailure(qEx.HResult, "取得の停止に失敗しました。停止中に戻してからやり直してください。");
            return false;
        }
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

            MarkTopologyChangedLocked();
        }
    }

    private void MarkDestinationFailed(int destId, int instanceVersion, int code)
    {
        lock (stateLock)
        {
            DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
            if (dest is null || dest.InstanceVersion != instanceVersion)
                return;

            dest.RuntimeState = CaptureState.Failed;
            dest.ErrorCode = code;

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

    private void TriggerOutputStopFailure(int code)
    {
        TriggerEngineFailure(code, "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。", audioCheckWarning: true);
    }

    private void TriggerEngineFailure(int code, string message, bool audioCheckWarning = false)
    {
        lock (stateLock)
        {
            if (disposed)
                return;

            mode = AppMode.Error;
            isStarting = false;
            isStoppingSend = false;
            isStopping = true;
            long myStopSeq = ++stopSeq;
            errorCode = code;
            needsAudioCheckWarning = needsAudioCheckWarning || audioCheckWarning;
            errorMessage = needsAudioCheckWarning
                ? "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。"
                : message;
            listening = ListeningTarget.None;
            startEpoch++;
            topologyVersion++;
            presetRequestGen++;
            ResetAllMetersLocked();
            CloseOverlayForErrorLocked();

            MixEngine engineToStop = engine;
            var capturesToStop = runtimeCaptures
                .Select(kv => (kv.Key, kv.Value.InstanceVersion, kv.Value.Handle))
                .ToList();
            var outputsToStop = runtimeOutputs
                .Select(kv => (kv.Key, kv.Value.InstanceVersion, kv.Value.Handle))
                .ToList();
            runtimeCaptures.Clear();
            runtimeOutputs.Clear();
            lastSentRoutesByDest.Clear();
            engineRunning = false;

            Task prevStop = activeStopTask;
            Task stopAllOnError = Task.Run(() => ExecuteErrorStopAsync(prevStop, engineToStop, capturesToStop, outputsToStop, myStopSeq));
            activeStopTask = stopAllOnError;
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
            if (disposed || startEpoch != expectedEpoch || mode is not (AppMode.Checking or AppMode.Sending))
                return false;

            SourceEntry? entry = sources.FirstOrDefault(s => s.Id == ds.Id);
            return entry is not null &&
                entry.InstanceVersion == ds.InstanceVersion &&
                entry.Target.IsAssigned &&
                entry.RuntimeState is not (CaptureState.Lost or CaptureState.Failed);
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
                (entry.Kind == DestinationKind.Ear || mode == AppMode.Sending);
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
        if (mode is AppMode.Checking or AppMode.Sending)
        {
            foreach (SourceEntry s in sources)
            {
                if (s.Target.IsAssigned && s.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
                    desiredSources.Add(new DesiredSource(s.Id, s.Target, s.RowMuted, s.InstanceVersion));
            }
        }

        var desiredOutputs = new List<DesiredOutput>();
        foreach (DestinationEntry d in destinations)
        {
            bool shouldBeRegistered = d.Target.IsAssigned &&
                d.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                ((mode is AppMode.Checking or AppMode.Sending && d.Kind == DestinationKind.Ear) ||
                 (mode == AppMode.Sending && d.Kind == DestinationKind.VirtualMic));
            if (shouldBeRegistered)
                desiredOutputs.Add(new DesiredOutput(d.Id, d.Target, d.ColumnMuted, d.InstanceVersion));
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

    private sealed record StopExecutionResult(
        Exception? EngineError,
        List<(int SourceId, int InstanceVersion, int ErrorCode)> RowOnlyFailures,
        Exception? GlobalCaptureError,
        Exception? OutputStopError);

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
