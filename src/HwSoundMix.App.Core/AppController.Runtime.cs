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
        var capResults = new List<(int Id, CaptureStatus Status, float Peak, bool Valid)>(capList.Count);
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

            capResults.Add((id, st, peak, true));
        }

        // 3. Read output statuses, peaks, and stats (single read per output!).
        var outResults = new List<(int Id, CaptureStatus Status, bool Registered, float Peak, OutputStats Stats)>(outList.Count);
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

            outResults.Add((id, st, registered, peak, stats));
        }

        // 4. Apply polled observations under stateLock.
        lock (stateLock)
        {
            if (disposed || !ReferenceEquals(engine, currentEngine))
                return;

            bool needReconcile = false;

            foreach ((int id, CaptureStatus st, float peak, _) in capResults)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == id);
                if (src is null)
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
                    needReconcile = true;
                }
                else if (mode is AppMode.Checking or AppMode.Sending)
                {
                    if (sourceMeters.TryGetValue(id, out MeterTracker? m))
                        m.UpdateSource(peak, nowTicks, freq);
                }
            }

            foreach ((int id, CaptureStatus st, bool registered, float peak, OutputStats stats) in outResults)
            {
                DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == id);
                if (dest is null)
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
                    needReconcile = true;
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

            if (needReconcile)
                SignalReconcileLocked();
        }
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

                // Wait for any in-flight StopAll to complete before starting anything new!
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
            ApplyAllOutputRoutesAtomic(plan);
            return;
        }

        // Ordered safe reconciliation (m3-ui.md L232):
        // 1. Remove outputs that should no longer be registered.
        if (!RemoveObsoleteOutputs(plan))
            return;

        // 2. Apply mutes / gain reductions on remaining registered outputs before adding new sound.
        ApplyMutesAndReductionsOnExistingOutputs(plan);

        // 3. Remove obsolete sources.
        RemoveObsoleteSources(plan);

        // 4. Start & register new sources (checking epoch before and after Start).
        if (!AddMissingSources(plan))
            return;

        // 5. Start MixEngine if not yet running (remove ALL outputs first per m3-ui.md L245!).
        if (!EnsureEngineStarted(plan))
            return;

        // 6. Start & register missing outputs (checking epoch before and after Start).
        if (!AddMissingOutputs(plan))
            return;

        // 7. Apply AutoReduce and final routes for all registered outputs.
        ApplyAutoReduceIfNeeded(plan);
        ApplyAllOutputRoutesAtomic(plan);

        lock (stateLock)
        {
            if (startEpoch == plan.StartEpoch && mode == plan.Mode)
                isStarting = false;
        }
    }

    private void ReconcileStopped(ReconcilePlan plan)
    {
        // Clean up any leftover handles if we are already stopped.
        List<int> outIds;
        List<int> capIds;
        lock (stateLock)
        {
            outIds = runtimeOutputs.Keys.ToList();
            capIds = runtimeCaptures.Keys.ToList();
        }

        foreach (int did in outIds)
            RemoveRuntimeOutput(plan.Engine, did);
        foreach (int sid in capIds)
            RemoveRuntimeCapture(plan.Engine, sid);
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
        List<OutputId> orphanedOutputs;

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

            var activeOutIds = runtimeOutputs.Values
                .Where(v => v.EngineOutputId.HasValue)
                .Select(v => v.EngineOutputId!.Value)
                .ToHashSet();
            orphanedOutputs = registeredEngineOutputs.Where(id => !activeOutIds.Contains(id)).ToList();
        }

        foreach (OutputId oid in orphanedOutputs)
        {
            try { plan.Engine.RemoveOutput(oid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineOutputs.Remove(oid);
        }

        foreach ((int did, DestinationKind kind) in toRemove)
        {
            if (kind == DestinationKind.VirtualMic)
                onBeforeRemoveVirtualMic?.Invoke();

            if (!RemoveRuntimeOutput(plan.Engine, did))
                return false;
        }

        lock (stateLock)
        {
            if (isStoppingSend)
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

    private bool RemoveRuntimeOutput(MixEngine eng, int destId)
    {
        RuntimeOutput? rt;
        lock (stateLock)
        {
            if (!runtimeOutputs.TryGetValue(destId, out rt))
                return true;
            runtimeOutputs.Remove(destId);
            lastSentRoutesByDest.Remove(destId);
            if (destMeters.TryGetValue(destId, out MeterTracker? m))
                m.Reset();
        }

        if (rt.EngineOutputId.HasValue)
        {
            OutputId oid = rt.EngineOutputId.Value;
            try { eng.RemoveOutput(oid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineOutputs.Remove(oid);
        }

        try
        {
            rt.Handle.Stop();
        }
        catch (Exception ex)
        {
            try { rt.Handle.Dispose(); } catch { }
            TriggerOutputStopFailure(ex.HResult);
            return false;
        }

        try { rt.Handle.Dispose(); } catch { }
        return true;
    }

    private void ApplyMutesAndReductionsOnExistingOutputs(ReconcilePlan plan)
    {
        foreach (DesiredOutput dest in plan.DesiredOutputs)
        {
            RuntimeOutput? rt;
            Dictionary<int, SourceId> activeSrcEngineIds;
            lock (stateLock)
            {
                if (!runtimeOutputs.TryGetValue(dest.Id, out rt) || !rt.EngineOutputId.HasValue || rt.InstanceVersion != dest.InstanceVersion)
                    continue;
                activeSrcEngineIds = runtimeCaptures.ToDictionary(kv => kv.Key, kv => kv.Value.EngineSourceId);
            }

            Dictionary<int, Route> desiredRoutes = ComputeDesiredRoutesForDest(plan, dest.Id);
            if (!lastSentRoutesByDest.TryGetValue(dest.Id, out Dictionary<int, Route>? prevRoutes))
                continue;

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

    private void RemoveObsoleteSources(ReconcilePlan plan)
    {
        var desiredById = plan.DesiredSources.ToDictionary(s => s.Id);
        List<int> toRemove = [];
        List<SourceId> orphanedSources;

        lock (stateLock)
        {
            foreach ((int sid, RuntimeCapture rt) in runtimeCaptures)
            {
                if (!desiredById.TryGetValue(sid, out DesiredSource? desired) || desired.InstanceVersion != rt.InstanceVersion)
                    toRemove.Add(sid);
            }

            var activeSrcIds = runtimeCaptures.Values.Select(v => v.EngineSourceId).ToHashSet();
            orphanedSources = registeredEngineSources.Where(id => !activeSrcIds.Contains(id)).ToList();
        }

        foreach (SourceId sid in orphanedSources)
        {
            try { plan.Engine.RemoveSource(sid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineSources.Remove(sid);
        }

        foreach (int sid in toRemove)
            RemoveRuntimeCapture(plan.Engine, sid);
    }

    private void RemoveRuntimeCapture(MixEngine eng, int sourceId)
    {
        RuntimeCapture? rt;
        lock (stateLock)
        {
            if (!runtimeCaptures.TryGetValue(sourceId, out rt))
                return;
            runtimeCaptures.Remove(sourceId);
            if (sourceMeters.TryGetValue(sourceId, out MeterTracker? m))
                m.Reset();
        }

        try { eng.RemoveSource(rt.EngineSourceId); }
        catch (ArgumentException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }

        lock (stateLock)
            registeredEngineSources.Remove(rt.EngineSourceId);

        try
        {
            rt.Handle.Stop();
        }
        catch (Exception ex)
        {
            HandleCaptureException(sourceId, rt.Handle, ex);
            return;
        }

        try { rt.Handle.Dispose(); } catch { }
    }

    private bool AddMissingSources(ReconcilePlan plan)
    {
        foreach (DesiredSource ds in plan.DesiredSources)
        {
            if (!IsEpochCurrent(plan.StartEpoch))
                return false;

            lock (stateLock)
            {
                if (runtimeCaptures.ContainsKey(ds.Id))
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
                MarkSourceRowFailed(ds.Id, ex.HResult);
                continue;
            }

            if (!IsEpochCurrent(plan.StartEpoch))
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
                if (!HandleCaptureException(ds.Id, handle, ex))
                    return false;
                continue;
            }

            if (!IsEpochCurrent(plan.StartEpoch))
            {
                try { handle.Stop(); } catch { }
                try { handle.Dispose(); } catch { }
                return false;
            }

            SourceId engSid;
            try
            {
                engSid = plan.Engine.AddSource(handle.Queue);
            }
            catch (Exception ex)
            {
                try { handle.Stop(); } catch { }
                try { handle.Dispose(); } catch { }
                TriggerEngineFailure(ex.HResult, "音源の登録に失敗しました。停止中に戻してからやり直してください。");
                return false;
            }

            lock (stateLock)
            {
                if (disposed || startEpoch != plan.StartEpoch || mode == AppMode.Stopped || mode == AppMode.Error)
                {
                    try { plan.Engine.RemoveSource(engSid); } catch { }
                    try { handle.Stop(); } catch { }
                    try { handle.Dispose(); } catch { }
                    return false;
                }

                runtimeCaptures[ds.Id] = new RuntimeCapture(handle, engSid, ds.InstanceVersion);
                registeredEngineSources.Add(engSid);
                SourceEntry? entry = sources.FirstOrDefault(s => s.Id == ds.Id);
                if (entry is not null)
                    entry.RuntimeState = handle.Status.State;
            }
        }

        return true;
    }

    private bool EnsureEngineStarted(ReconcilePlan plan)
    {
        if (plan.EngineRunning)
            return true;

        // CRITICAL (m3-ui.md L245): Remove ALL outputs (and any orphaned sources from prior StopAll)
        // before MixEngine.Start so stale routes/sources never play even for 1 block!
        List<int> existingOutIds;
        List<OutputId> orphanedOutputs;
        List<SourceId> orphanedSources;
        lock (stateLock)
        {
            existingOutIds = runtimeOutputs.Keys.ToList();
            orphanedOutputs = registeredEngineOutputs.ToList();
            var activeSrcIds = runtimeCaptures.Values.Select(v => v.EngineSourceId).ToHashSet();
            orphanedSources = registeredEngineSources.Where(id => !activeSrcIds.Contains(id)).ToList();
        }

        foreach (int did in existingOutIds)
        {
            if (!RemoveRuntimeOutput(plan.Engine, did))
                return false;
        }

        foreach (OutputId oid in orphanedOutputs)
        {
            try { plan.Engine.RemoveOutput(oid); }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            lock (stateLock)
                registeredEngineOutputs.Remove(oid);
        }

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
            if (!IsEpochCurrent(plan.StartEpoch))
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
            if (!IsEpochCurrent(plan.StartEpoch))
                return false;

            lock (stateLock)
            {
                if (runtimeOutputs.TryGetValue(dest.Id, out RuntimeOutput? existing) && existing.EngineOutputId.HasValue)
                    continue;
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
                MarkDestinationFailed(dest.Id, ex.HResult);
                continue;
            }

            if (!IsEpochCurrent(plan.StartEpoch))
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
                MarkDestinationFailed(dest.Id, ex.HResult);
                continue;
            }

            if (!IsEpochCurrent(plan.StartEpoch))
            {
                try { handle.Stop(); } catch { }
                try { handle.Dispose(); } catch { }
                return false;
            }

            OutputId engOid;
            try
            {
                engOid = plan.Engine.AddOutput(handle.Queue);
            }
            catch (Exception ex)
            {
                try { handle.Stop(); } catch { }
                try { handle.Dispose(); } catch { }
                TriggerEngineFailure(ex.HResult, "出力の登録に失敗しました。停止中に戻してからやり直してください。");
                return false;
            }

            lock (stateLock)
            {
                if (disposed || startEpoch != plan.StartEpoch || mode == AppMode.Stopped || mode == AppMode.Error)
                {
                    try { plan.Engine.RemoveOutput(engOid); } catch { }
                    try { handle.Stop(); } catch { }
                    try { handle.Dispose(); } catch { }
                    return false;
                }

                runtimeOutputs[dest.Id] = new RuntimeOutput(handle, engOid, dest.InstanceVersion);
                registeredEngineOutputs.Add(engOid);
                DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == dest.Id);
                if (entry is not null)
                    entry.RuntimeState = handle.Status.State;
            }
        }

        return true;
    }

    private void ApplyAutoReduceIfNeeded(ReconcilePlan plan)
    {
        if (lastAppliedAutoReduce == plan.AutoReduce)
            return;

        try
        {
            plan.Engine.AutoReduce = plan.AutoReduce;
            lastAppliedAutoReduce = plan.AutoReduce;
        }
        catch (Exception ex)
        {
            TriggerEngineFailure(ex.HResult, "自動音量調整の設定に失敗しました。");
        }
    }

    private void ApplyAllOutputRoutesAtomic(ReconcilePlan plan)
    {
        foreach (DesiredOutput dest in plan.DesiredOutputs)
        {
            RuntimeOutput? rt;
            Dictionary<int, SourceId> activeSrcEngineIds;
            lock (stateLock)
            {
                if (!runtimeOutputs.TryGetValue(dest.Id, out rt) || !rt.EngineOutputId.HasValue)
                    continue;
                activeSrcEngineIds = runtimeCaptures.ToDictionary(kv => kv.Key, kv => kv.Value.EngineSourceId);
            }

            Dictionary<int, Route> desiredRoutes = ComputeDesiredRoutesForDest(plan, dest.Id);
            var routePairs = new List<(SourceId Source, Route Route)>(activeSrcEngineIds.Count);
            foreach ((int sid, SourceId engSid) in activeSrcEngineIds)
            {
                Route r = desiredRoutes.GetValueOrDefault(sid, new Route(false, 1f, false));
                routePairs.Add((engSid, r));
            }

            try
            {
                plan.Engine.SetRoutes(rt.EngineOutputId.Value, routePairs.ToArray());
                lastSentRoutesByDest[dest.Id] = desiredRoutes;
            }
            catch (ArgumentException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    private static Dictionary<int, Route> ComputeDesiredRoutesForDest(ReconcilePlan plan, int destId)
    {
        var result = new Dictionary<int, Route>(plan.DesiredSources.Count);
        DesiredOutput? dest = plan.DesiredOutputs.FirstOrDefault(d => d.Id == destId);
        if (dest is null)
            return result;

        // Listening overrides Ear output ONLY!
        if (dest.Target.Kind == DestinationKind.Ear && plan.Listening.Kind != ListeningKind.None)
        {
            if (dest.ColumnMuted)
                return result; // All routes omitted -> (false, 1, false)

            if (plan.Listening.Kind == ListeningKind.Cell)
            {
                if (plan.Cells.TryGetValue((plan.Listening.SourceId, plan.Listening.DestinationId), out CellSettings cs))
                    result[plan.Listening.SourceId] = new Route(true, cs.VolumePercent / 100f, false);
                return result;
            }

            if (plan.Listening.Kind == ListeningKind.Destination)
            {
                return ComputeNormalRoutesForDest(plan, plan.Listening.DestinationId);
            }
        }

        return ComputeNormalRoutesForDest(plan, destId);
    }

    private static Dictionary<int, Route> ComputeNormalRoutesForDest(ReconcilePlan plan, int destId)
    {
        var result = new Dictionary<int, Route>(plan.DesiredSources.Count);
        bool colMuted = plan.DestColumnMuted.GetValueOrDefault(destId, false);
        foreach (DesiredSource s in plan.DesiredSources)
        {
            if (!plan.Cells.TryGetValue((s.Id, destId), out CellSettings cs))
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
        List<(int SourceId, ICaptureHandle Handle)> capturesToStop,
        List<(int DestId, IOutputHandle Handle)> outputsToStop,
        long stopEpoch)
    {
        try { prevStop.Wait(); } catch { }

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
                return (item.SourceId, RowOnlyFailure: false, GlobalError: (Exception?)null, ErrorCode: 0);
            }
            catch (Exception ex)
            {
                try
                {
                    item.Handle.StopQueue();
                    try { item.Handle.Dispose(); } catch { }
                    return (item.SourceId, RowOnlyFailure: true, GlobalError: (Exception?)null, ErrorCode: ex.HResult);
                }
                catch (Exception qEx)
                {
                    try { item.Handle.Dispose(); } catch { }
                    return (item.SourceId, RowOnlyFailure: false, GlobalError: (Exception?)qEx, ErrorCode: qEx.HResult);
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

        Exception? engineErr = engineStopTask.Result;
        var rowOnlyFailures = new List<(int SourceId, int ErrorCode)>();
        Exception? globalCaptureErr = null;
        Exception? outputStopErr = null;

        foreach (var ct in capTasks)
        {
            var r = ct.Result;
            if (r.GlobalError is not null && globalCaptureErr is null)
                globalCaptureErr = r.GlobalError;
            else if (r.RowOnlyFailure)
                rowOnlyFailures.Add((r.SourceId, r.ErrorCode));
        }

        foreach (var ot in outTasks)
        {
            if (ot.Result.Error is not null && outputStopErr is null)
                outputStopErr = ot.Result.Error;
        }

        lock (stateLock)
        {
            if (ReferenceEquals(engine, engineToStop))
                engineRunning = false;

            foreach ((int sid, _) in capturesToStop)
                runtimeCaptures.Remove(sid);
            foreach ((int did, _) in outputsToStop)
            {
                runtimeOutputs.Remove(did);
                lastSentRoutesByDest.Remove(did);
            }

            foreach ((int sid, int code) in rowOnlyFailures)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == sid);
                if (src is not null)
                {
                    src.RuntimeState = CaptureState.Failed;
                    src.ErrorCode = code;
                }
            }

            if (engineErr is not null || outputStopErr is not null || globalCaptureErr is not null)
            {
                Exception primary = outputStopErr ?? engineErr ?? globalCaptureErr!;
                mode = AppMode.Error;
                errorCode = primary.HResult;
                needsAudioCheckWarning = outputStopErr is not null;
                errorMessage = outputStopErr is not null
                    ? "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。"
                    : "停止の処理に失敗しました。停止中に戻してからやり直してください。";
                CloseOverlayForErrorLocked();
            }

            if (startEpoch == stopEpoch)
            {
                isStopping = false;
            }
            else
            {
                isStopping = false;
                SignalReconcileLocked();
            }
        }
    }

    private bool HandleCaptureException(int sourceId, ICaptureHandle handle, Exception ex)
    {
        try
        {
            handle.StopQueue();
            try { handle.Dispose(); } catch { }
            MarkSourceRowFailed(sourceId, ex.HResult);
            return true;
        }
        catch (Exception qEx)
        {
            try { handle.Dispose(); } catch { }
            TriggerEngineFailure(qEx.HResult, "取得の停止に失敗しました。停止中に戻してからやり直してください。");
            return false;
        }
    }

    private void MarkSourceRowFailed(int sourceId, int code)
    {
        lock (stateLock)
        {
            SourceEntry? src = sources.FirstOrDefault(s => s.Id == sourceId);
            if (src is not null)
            {
                src.RuntimeState = CaptureState.Failed;
                src.ErrorCode = code;
            }

            if (sourceMeters.TryGetValue(sourceId, out MeterTracker? m))
                m.Reset();

            if (listening.Kind == ListeningKind.Cell && listening.SourceId == sourceId)
                listening = ListeningTarget.None;
        }
    }

    private void MarkDestinationFailed(int destId, int code)
    {
        lock (stateLock)
        {
            DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
            if (dest is not null)
            {
                dest.RuntimeState = CaptureState.Failed;
                dest.ErrorCode = code;
            }

            if (destMeters.TryGetValue(destId, out MeterTracker? m))
                m.Reset();

            if (dest is not null && (dest.Kind == DestinationKind.Ear ||
                (listening.Kind != ListeningKind.None && listening.DestinationId == destId)))
            {
                listening = ListeningTarget.None;
            }
        }
    }

    private void TriggerOutputStopFailure(int code)
    {
        TriggerEngineFailure(code, "出力の停止に失敗しました。相手へ音が届いていないか確かめてください。", audioCheckWarning: true);
    }

    private void TriggerEngineFailure(int code, string message, bool audioCheckWarning = false)
    {
        MixEngine engineToStop;
        List<(int SourceId, ICaptureHandle Handle)> capturesToStop;
        List<(int DestId, IOutputHandle Handle)> outputsToStop;

        lock (stateLock)
        {
            if (disposed)
                return;

            mode = AppMode.Error;
            isStarting = false;
            isStoppingSend = false;
            errorCode = code;
            errorMessage = message;
            needsAudioCheckWarning = needsAudioCheckWarning || audioCheckWarning;
            listening = ListeningTarget.None;
            startEpoch++;
            ResetAllMetersLocked();
            CloseOverlayForErrorLocked();

            engineToStop = engine;
            capturesToStop = runtimeCaptures.Select(kv => (kv.Key, kv.Value.Handle)).ToList();
            outputsToStop = runtimeOutputs.Select(kv => (kv.Key, kv.Value.Handle)).ToList();
            runtimeCaptures.Clear();
            runtimeOutputs.Clear();
            lastSentRoutesByDest.Clear();
            engineRunning = false;
        }

        Task stopAllOnError = Task.Run(() =>
        {
            lock (engineLifecycleLock)
            {
                try { engineToStop.Stop(); } catch { }
            }

            Parallel.ForEach(capturesToStop, item =>
            {
                try { item.Handle.Stop(); } catch { try { item.Handle.Queue.Stop(); } catch { } }
                try { item.Handle.Dispose(); } catch { }
            });

            Parallel.ForEach(outputsToStop, item =>
            {
                try { item.Handle.Stop(); } catch { }
                try { item.Handle.Dispose(); } catch { }
            });
        });

        lock (stateLock)
            activeStopTask = stopAllOnError;
    }

    private bool IsEpochCurrent(long expectedEpoch)
    {
        lock (stateLock)
            return !disposed && startEpoch == expectedEpoch && mode is AppMode.Checking or AppMode.Sending;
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
        var colMutedMap = new Dictionary<int, bool>(destinations.Count);
        foreach (DestinationEntry d in destinations)
        {
            colMutedMap[d.Id] = d.ColumnMuted;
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
            autoReduce,
            listening,
            desiredSources,
            desiredOutputs,
            colMutedMap,
            new Dictionary<(int, int), CellSettings>(cells));
    }

    private sealed record DesiredSource(int Id, SourceTarget Target, bool RowMuted, int InstanceVersion);
    private sealed record DesiredOutput(int Id, DestinationTarget Target, bool ColumnMuted, int InstanceVersion);

    private sealed record ReconcilePlan(
        MixEngine Engine,
        bool EngineRunning,
        AppMode Mode,
        long StartEpoch,
        bool AutoReduce,
        ListeningTarget Listening,
        List<DesiredSource> DesiredSources,
        List<DesiredOutput> DesiredOutputs,
        Dictionary<int, bool> DestColumnMuted,
        Dictionary<(int SourceId, int DestinationId), CellSettings> Cells);
}
