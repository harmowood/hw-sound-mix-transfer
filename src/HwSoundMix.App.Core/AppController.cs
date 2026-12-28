using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

public sealed partial class AppController : IDisposable
{
    private const string AppsUnsupportedMessage = "アプリの音を選ぶにはWindows 11が必要です";

    private readonly Lock stateLock = new();
    private readonly Lock engineLifecycleLock = new();

    private readonly Func<MixEngine> engineFactory;
    private readonly ICaptureFactory captureFactory;
    private readonly IOutputFactory outputFactory;
    private readonly ISourceCatalog sourceCatalog;
    private readonly IDestinationCatalog destinationCatalog;
    private readonly IPresetStore presetStore;
    private readonly IClock clock;

    private readonly Action? onBeforeReconcileStep;
    private readonly Action? onBeforeRemoveVirtualMic;

    private readonly List<SourceEntry> sources = [];
    private readonly List<DestinationEntry> destinations = [];
    private readonly Dictionary<(int SourceId, int DestinationId), CellSettings> cells = [];

    private readonly Dictionary<int, RuntimeCapture> runtimeCaptures = [];
    private readonly Dictionary<int, RuntimeOutput> runtimeOutputs = [];
    private readonly HashSet<SourceId> registeredEngineSources = [];
    private readonly HashSet<OutputId> registeredEngineOutputs = [];
    private readonly Dictionary<int, MeterTracker> sourceMeters = [];
    private readonly Dictionary<int, MeterTracker> destMeters = [];

    private readonly AutoResetEvent reconcileSignal = new(false);
    private readonly Thread reconcilerThread;

    private MixEngine engine;
    private bool engineRunning;
    private bool lastAppliedAutoReduce = true;
    private bool disposed;

    private int nextRowColId = 1;
    private long startEpoch;
    private long topologyVersion;
    private long stopSeq;
    private long catalogRequestGen;
    private long presetRequestGen;
    private long relationRequestGen;

    private AppMode mode = AppMode.Stopped;
    private bool isStarting;
    private bool isStopping;
    private bool isStoppingSend;
    private string? errorMessage;
    private int? errorCode;
    private bool needsAudioCheckWarning;
    private bool autoReduce = true;

    private ListeningTarget listening = ListeningTarget.None;
    private bool headphoneAdvisoryShown;
    private bool headphoneWarningPending;

    private UndoRecord? undoRecord;
    private string? presetName;
    private List<string> presetNames = [];
    private string? notice;

    private OverlayKind overlayKind = OverlayKind.None;
    private int? overlayTargetId;
    private bool overlayLoading;
    private CatalogLoadFailure overlayLoadFailures;
    private List<OverlayCandidateSnapshot> overlayCandidates = [];
    private FocusTarget preOverlayFocus = new(FocusArea.AddSourceButton);
    private int? overlayLastAddedId;
    private bool overlayLastAddedIsSource;
    private FocusTarget focus = new(FocusArea.AddSourceButton);

    private Task activeStopTask = Task.CompletedTask;
    private Task activeCatalogTask = Task.CompletedTask;
    private Task activePresetTask = Task.CompletedTask;
    private Task activeRelationTask = Task.CompletedTask;

    public AppController()
        : this(
            () => new MixEngine(),
            new RealCaptureFactory(),
            new PlaceholderOutputFactory(),
            new RealSourceCatalog(),
            new PlaceholderDestinationCatalog(),
            new LocalFilePresetStore(),
            new SystemClock())
    {
    }

    public AppController(
        ICaptureFactory captureFactory,
        IOutputFactory outputFactory,
        ISourceCatalog sourceCatalog,
        IDestinationCatalog destinationCatalog,
        IPresetStore presetStore,
        IClock? clock = null)
        : this(
            () => new MixEngine(),
            captureFactory ?? throw new ArgumentNullException(nameof(captureFactory)),
            outputFactory ?? throw new ArgumentNullException(nameof(outputFactory)),
            sourceCatalog ?? throw new ArgumentNullException(nameof(sourceCatalog)),
            destinationCatalog ?? throw new ArgumentNullException(nameof(destinationCatalog)),
            presetStore ?? throw new ArgumentNullException(nameof(presetStore)),
            clock ?? new SystemClock())
    {
    }

    internal AppController(
        Func<MixEngine> engineFactory,
        ICaptureFactory captureFactory,
        IOutputFactory outputFactory,
        ISourceCatalog sourceCatalog,
        IDestinationCatalog destinationCatalog,
        IPresetStore presetStore,
        IClock clock,
        Action? onBeforeReconcileStep = null,
        Action? onBeforeRemoveVirtualMic = null)
    {
        this.engineFactory = engineFactory;
        this.captureFactory = captureFactory;
        this.outputFactory = outputFactory;
        this.sourceCatalog = sourceCatalog;
        this.destinationCatalog = destinationCatalog;
        this.presetStore = presetStore;
        this.clock = clock;
        this.onBeforeReconcileStep = onBeforeReconcileStep;
        this.onBeforeRemoveVirtualMic = onBeforeRemoveVirtualMic;

        engine = engineFactory();
        reconcilerThread = new Thread(ReconcileLoop)
        {
            IsBackground = true,
            Name = "HwSoundMix.App.Reconciler"
        };
        reconcilerThread.Start();
    }

    public AppSnapshot GetSnapshot()
    {
        lock (stateLock)
        {
            return BuildSnapshotLocked();
        }
    }

    public void StartCheck()
    {
        lock (stateLock)
        {
            if (disposed || overlayKind != OverlayKind.None)
                return;
            if (mode != AppMode.Stopped)
                return;

            mode = AppMode.Checking;
            isStarting = true;
            isStoppingSend = false;
            notice = null;
            startEpoch++;
            MarkTopologyChangedLocked();
        }
    }

    public void StartSend()
    {
        lock (stateLock)
        {
            if (disposed || overlayKind != OverlayKind.None)
                return;
            if (mode is not (AppMode.Stopped or AppMode.Checking))
                return;

            bool fromStopped = mode == AppMode.Stopped;
            mode = AppMode.Sending;
            isStarting = fromStopped || isStarting || !engineRunning;
            isStoppingSend = false;
            notice = null;
            if (fromStopped)
                startEpoch++;
            MarkTopologyChangedLocked();
        }
    }

    public void StopSend()
    {
        lock (stateLock)
        {
            if (disposed)
                return;
            if (mode != AppMode.Sending)
                return;

            mode = AppMode.Checking;
            isStoppingSend = true;
            notice = null;
            if (overlayKind != OverlayKind.None && focus.Area == FocusArea.StopSendingButton)
                focus = new FocusTarget(FocusArea.StopAllButton);
            MarkTopologyChangedLocked();
        }
    }

    public void StopAll()
    {
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error)
                return;

            StopAllLocked(clearNotice: true, bumpPresetGen: true);
        }
    }

    private void StopAllLocked(bool clearNotice, bool bumpPresetGen)
    {
        mode = AppMode.Stopped;
        isStarting = false;
        isStoppingSend = false;
        listening = ListeningTarget.None;
        startEpoch++;
        long stopEpoch = startEpoch;
        topologyVersion++;
        if (bumpPresetGen)
            presetRequestGen++;
        isStopping = true;
        long myStopSeq = ++stopSeq;
        if (clearNotice)
            notice = null;

        ResetAllMetersLocked();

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
        Task newStop = Task.Run(() => ExecuteStopAllAsync(prevStop, engineToStop, capturesToStop, outputsToStop, stopEpoch, myStopSeq));
        activeStopTask = newStop;
    }

    public void ReturnToStoppedFromError()
    {
        MixEngine oldEngine;
        List<ICaptureHandle> oldCaptures;
        List<IOutputHandle> oldOutputs;

        lock (stateLock)
        {
            if (disposed || mode != AppMode.Error || isStopping)
                return;

            oldEngine = engine;
            oldCaptures = runtimeCaptures.Values.Select(v => v.Handle).ToList();
            oldOutputs = runtimeOutputs.Values.Select(v => v.Handle).ToList();
            runtimeCaptures.Clear();
            runtimeOutputs.Clear();
            lastSentRoutesByDest.Clear();
            registeredEngineSources.Clear();
            registeredEngineOutputs.Clear();

            engine = engineFactory();
            engineRunning = false;
            lastAppliedAutoReduce = true;

            mode = AppMode.Stopped;
            isStarting = false;
            isStopping = false;
            isStoppingSend = false;
            errorMessage = null;
            errorCode = null;
            needsAudioCheckWarning = false;
            listening = ListeningTarget.None;
            startEpoch++;
            topologyVersion++;
            ResetAllMetersLocked();

            if (sources.Count > 0)
                focus = new FocusTarget(FocusArea.SourceHeader, sources[0].Id);
            else
                focus = new FocusTarget(FocusArea.AddSourceButton);
        }

        // Dispose replaced components off stateLock (non-blocking for UI).
        Task.Run(() =>
        {
            try { oldEngine.Dispose(); } catch { }
            foreach (ICaptureHandle c in oldCaptures)
                try { c.Dispose(); } catch { }
            foreach (IOutputHandle o in oldOutputs)
                try { o.Dispose(); } catch { }
        });
    }

    public void SetAutoReduce(bool enabled)
    {
        lock (stateLock)
        {
            if (disposed)
                return;
            if (autoReduce == enabled)
                return;

            autoReduce = enabled;
            presetRequestGen++;
            SignalReconcileLocked();
        }
    }

    public ActionResult AddMicrophoneSource(Microphone mic)
    {
        ArgumentNullException.ThrowIfNull(mic);
        lock (stateLock)
        {
            if (disposed)
                return new ActionResult(false, "終了しています。");

            if (sources.Count >= MixFormat.MaxSources)
                return new ActionResult(false, $"音源は最大{MixFormat.MaxSources}個までです。");

            SourceEntry? existing = sources.FirstOrDefault(s =>
                s.Target.Kind == SourceKind.Microphone &&
                string.Equals(s.Target.MicrophoneId, mic.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                focus = new FocusTarget(FocusArea.SourceHeader, existing.Id);
                notice = $"「{existing.Name}」はすでに追加されています。";
                return new ActionResult(false, notice, existing.Id);
            }

            int id = nextRowColId++;
            var entry = new SourceEntry(id, mic.Name, SourceTarget.ForMicrophone(mic.Id));
            sources.Add(entry);
            sourceMeters[id] = new MeterTracker();
            foreach (DestinationEntry d in destinations)
                cells[(id, d.Id)] = CellSettings.Default;

            undoRecord = null;
            presetRequestGen++;
            if (overlayKind == OverlayKind.AddSource)
            {
                overlayLastAddedId = id;
                overlayLastAddedIsSource = true;
            }
            else
            {
                focus = new FocusTarget(FocusArea.SourceHeader, id);
            }

            RefreshOverlayCandidateStatesLocked();
            MarkTopologyChangedLocked();
            return new ActionResult(true, ExistingId: id);
        }
    }

    public ActionResult AddAppSource(PlayingApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        bool triggerRelation = false;
        int addedId;

        lock (stateLock)
        {
            if (disposed)
                return new ActionResult(false, "終了しています。");

            if (!sourceCatalog.SupportsApps)
                return new ActionResult(false, AppsUnsupportedMessage);

            if (sources.Count >= MixFormat.MaxSources)
                return new ActionResult(false, $"音源は最大{MixFormat.MaxSources}個までです。");

            SourceEntry? existing = sources.FirstOrDefault(s =>
                s.Target.Kind == SourceKind.App &&
                s.Target.AppKey == app.Key);
            if (existing is not null)
            {
                focus = new FocusTarget(FocusArea.SourceHeader, existing.Id);
                notice = $"「{existing.Name}」はすでに追加されています。";
                return new ActionResult(false, notice, existing.Id);
            }

            addedId = nextRowColId++;
            string cleanAppName = PresetSerializer.ExtractFileNameOnly(app.Name) ?? app.Name;
            var entry = new SourceEntry(addedId, cleanAppName, SourceTarget.ForApp(app.Key, cleanAppName));
            sources.Add(entry);
            sourceMeters[addedId] = new MeterTracker();
            foreach (DestinationEntry d in destinations)
                cells[(addedId, d.Id)] = CellSettings.Default;

            undoRecord = null;
            presetRequestGen++;
            if (overlayKind == OverlayKind.AddSource)
            {
                overlayLastAddedId = addedId;
                overlayLastAddedIsSource = true;
            }
            else
            {
                focus = new FocusTarget(FocusArea.SourceHeader, addedId);
            }

            triggerRelation = true;
            RefreshOverlayCandidateStatesLocked();
            MarkTopologyChangedLocked();
        }

        if (triggerRelation)
            StartParentChildCheckAsync();

        return new ActionResult(true, ExistingId: addedId);
    }

    public ActionResult AddDestination(OutputDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        lock (stateLock)
        {
            if (disposed)
                return new ActionResult(false, "終了しています。");

            if (destinations.Count >= MixFormat.MaxOutputs)
                return new ActionResult(false, $"送り先は最大{MixFormat.MaxOutputs}個までです。");

            if (device.Kind == DestinationKind.Ear)
            {
                DestinationEntry? existingEar = destinations.FirstOrDefault(d => d.Kind == DestinationKind.Ear);
                if (existingEar is not null)
                {
                    focus = new FocusTarget(FocusArea.DestinationHeader, existingEar.Id);
                    notice = "「自分の耳」は1列だけ追加できます。";
                    return new ActionResult(false, notice, existingEar.Id);
                }
            }
            else
            {
                DestinationEntry? existingVmic = destinations.FirstOrDefault(d =>
                    d.Kind == DestinationKind.VirtualMic &&
                    string.Equals(d.Target.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase));
                if (existingVmic is not null)
                {
                    focus = new FocusTarget(FocusArea.DestinationHeader, existingVmic.Id);
                    notice = $"「{existingVmic.Name}」はすでに追加されています。";
                    return new ActionResult(false, notice, existingVmic.Id);
                }
            }

            int id = nextRowColId++;
            string displayName = device.Kind == DestinationKind.Ear ? "自分の耳" : device.Name;
            var entry = new DestinationEntry(id, displayName, new DestinationTarget(device.Kind, device.Id, device.IsPlaceholder));
            destinations.Add(entry);
            destMeters[id] = new MeterTracker();
            foreach (SourceEntry s in sources)
                cells[(s.Id, id)] = CellSettings.Default;

            undoRecord = null;
            presetRequestGen++;
            if (overlayKind == OverlayKind.AddDestination)
            {
                overlayLastAddedId = id;
                overlayLastAddedIsSource = false;
            }
            else
            {
                focus = new FocusTarget(FocusArea.DestinationHeader, id);
            }

            RefreshOverlayCandidateStatesLocked();
            MarkTopologyChangedLocked();
            return new ActionResult(true, ExistingId: id);
        }
    }

    public ActionResult ReselectSourceToMicrophone(int sourceId, Microphone mic)
    {
        ArgumentNullException.ThrowIfNull(mic);
        bool triggerRelation = false;

        lock (stateLock)
        {
            if (disposed)
                return new ActionResult(false, "終了しています。");

            SourceEntry? entry = sources.FirstOrDefault(s => s.Id == sourceId);
            if (entry is null)
                return new ActionResult(false, "音源が見つかりません。");

            SourceEntry? duplicate = sources.FirstOrDefault(s =>
                s.Id != sourceId &&
                s.Target.Kind == SourceKind.Microphone &&
                string.Equals(s.Target.MicrophoneId, mic.Id, StringComparison.OrdinalIgnoreCase));
            if (duplicate is not null)
            {
                focus = new FocusTarget(FocusArea.SourceHeader, duplicate.Id);
                notice = $"「{duplicate.Name}」はすでに追加されています。";
                return new ActionResult(false, notice, duplicate.Id);
            }

            bool wasApp = entry.Target.Kind == SourceKind.App;
            entry.Target = SourceTarget.ForMicrophone(mic.Id);
            entry.RuntimeState = CaptureState.Stopped;
            entry.ErrorCode = 0;
            entry.HasParentChildWarning = false;
            entry.InstanceVersion++;
            if (sourceMeters.TryGetValue(sourceId, out MeterTracker? m))
                m.Reset();

            // Clear target app references on virtual mics if changed from App to Microphone.
            if (wasApp)
            {
                foreach (DestinationEntry d in destinations)
                {
                    if (d.TargetAppSourceId == sourceId)
                        d.TargetAppSourceId = null;
                }
                triggerRelation = true;
            }

            // During Sending OR while still removing virtual mics after StopSend: force row mute!
            if (mode == AppMode.Sending || isStoppingSend)
            {
                entry.RowMuted = true;
                notice = "ミュートを解除すると送信します";
            }

            undoRecord = null;
            presetRequestGen++;
            if (overlayKind == OverlayKind.ReselectSource && overlayTargetId == sourceId)
            {
                CloseOverlayLocked(restorePreFocus: false);
                focus = new FocusTarget(FocusArea.SourceHeader, sourceId);
            }

            MarkTopologyChangedLocked();
        }

        if (triggerRelation)
            StartParentChildCheckAsync();

        return new ActionResult(true, ExistingId: sourceId);
    }

    public ActionResult ReselectSourceToApp(int sourceId, PlayingApp app)
    {
        ArgumentNullException.ThrowIfNull(app);

        lock (stateLock)
        {
            if (disposed)
                return new ActionResult(false, "終了しています。");

            if (!sourceCatalog.SupportsApps)
                return new ActionResult(false, AppsUnsupportedMessage);

            SourceEntry? entry = sources.FirstOrDefault(s => s.Id == sourceId);
            if (entry is null)
                return new ActionResult(false, "音源が見つかりません。");

            SourceEntry? duplicate = sources.FirstOrDefault(s =>
                s.Id != sourceId &&
                s.Target.Kind == SourceKind.App &&
                s.Target.AppKey == app.Key);
            if (duplicate is not null)
            {
                focus = new FocusTarget(FocusArea.SourceHeader, duplicate.Id);
                notice = $"「{duplicate.Name}」はすでに追加されています。";
                return new ActionResult(false, notice, duplicate.Id);
            }

            string cleanAppName = PresetSerializer.ExtractFileNameOnly(app.Name) ?? app.Name;
            entry.Target = SourceTarget.ForApp(app.Key, cleanAppName);
            entry.RuntimeState = CaptureState.Stopped;
            entry.ErrorCode = 0;
            entry.InstanceVersion++;
            if (sourceMeters.TryGetValue(sourceId, out MeterTracker? m))
                m.Reset();

            // TargetAppSourceId remains attached when reselecting an App row to another App!
            if (mode == AppMode.Sending || isStoppingSend)
            {
                entry.RowMuted = true;
                notice = "ミュートを解除すると送信します";
            }

            undoRecord = null;
            presetRequestGen++;
            if (overlayKind == OverlayKind.ReselectSource && overlayTargetId == sourceId)
            {
                CloseOverlayLocked(restorePreFocus: false);
                focus = new FocusTarget(FocusArea.SourceHeader, sourceId);
            }

            MarkTopologyChangedLocked();
        }

        StartParentChildCheckAsync();
        return new ActionResult(true, ExistingId: sourceId);
    }

    public ActionResult ReselectDestination(int destId, OutputDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        lock (stateLock)
        {
            if (disposed)
                return new ActionResult(false, "終了しています。");

            DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == destId);
            if (entry is null)
                return new ActionResult(false, "送り先が見つかりません。");

            if (entry.Kind != device.Kind)
                return new ActionResult(false, "同じ種類の送り先だけを選べます。");

            if (device.Kind == DestinationKind.VirtualMic)
            {
                DestinationEntry? duplicate = destinations.FirstOrDefault(d =>
                    d.Id != destId &&
                    d.Kind == DestinationKind.VirtualMic &&
                    string.Equals(d.Target.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase));
                if (duplicate is not null)
                {
                    focus = new FocusTarget(FocusArea.DestinationHeader, duplicate.Id);
                    notice = $"「{duplicate.Name}」はすでに追加されています。";
                    return new ActionResult(false, notice, duplicate.Id);
                }
            }

            entry.Target = new DestinationTarget(device.Kind, device.Id, device.IsPlaceholder);
            entry.RuntimeState = CaptureState.Stopped;
            entry.ErrorCode = 0;
            entry.InstanceVersion++;
            if (destMeters.TryGetValue(destId, out MeterTracker? m))
                m.Reset();

            if (mode == AppMode.Sending || isStoppingSend)
            {
                entry.ColumnMuted = true;
                notice = "ミュートを解除すると送信します";
            }

            undoRecord = null;
            presetRequestGen++;
            if (overlayKind == OverlayKind.ReselectDestination && overlayTargetId == destId)
            {
                CloseOverlayLocked(restorePreFocus: false);
                focus = new FocusTarget(FocusArea.DestinationHeader, destId);
            }

            MarkTopologyChangedLocked();
            return new ActionResult(true, ExistingId: destId);
        }
    }

    public void RenameSource(int sourceId, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return;

        lock (stateLock)
        {
            SourceEntry? entry = sources.FirstOrDefault(s => s.Id == sourceId);
            if (entry is null)
                return;

            entry.Name = newName.Trim();
            presetRequestGen++;
        }
    }

    public void RenameDestination(int destId, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return;

        lock (stateLock)
        {
            DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == destId);
            if (entry is null)
                return;

            entry.Name = newName.Trim();
            presetRequestGen++;
        }
    }

    public ActionResult SetDestinationTargetApp(int destId, int? sourceId)
    {
        lock (stateLock)
        {
            DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
            if (dest is null || dest.Kind != DestinationKind.VirtualMic)
                return new ActionResult(false, "仮想マイクの列だけ指定できます。");

            if (sourceId is int sid)
            {
                SourceEntry? src = sources.FirstOrDefault(s => s.Id == sid);
                if (src is null || src.Target.Kind != SourceKind.App)
                    return new ActionResult(false, "「相手のアプリ」にはアプリの行だけを指定できます。");
            }

            dest.TargetAppSourceId = sourceId;
            presetRequestGen++;
            return new ActionResult(true);
        }
    }

    public void RemoveSource(int sourceId)
    {
        bool triggerRelation = false;
        lock (stateLock)
        {
            int idx = sources.FindIndex(s => s.Id == sourceId);
            if (idx < 0)
                return;

            SourceEntry removed = sources[idx];
            var savedCells = new Dictionary<int, CellSettings>();
            foreach (DestinationEntry d in destinations)
            {
                if (cells.Remove((sourceId, d.Id), out CellSettings cs))
                    savedCells[d.Id] = cs;
            }

            sources.RemoveAt(idx);
            sourceMeters.Remove(sourceId);

            foreach (DestinationEntry d in destinations)
            {
                if (d.TargetAppSourceId == sourceId)
                    d.TargetAppSourceId = null;
            }

            if (listening.Kind == ListeningKind.Cell && listening.SourceId == sourceId)
                listening = ListeningTarget.None;

            undoRecord = UndoRecord.ForSource(removed, idx, savedCells);
            presetRequestGen++;
            triggerRelation = removed.Target.Kind == SourceKind.App;

            // Focus after deletion: next header -> previous header -> AddSourceButton
            if (idx < sources.Count)
                focus = new FocusTarget(FocusArea.SourceHeader, sources[idx].Id);
            else if (sources.Count > 0)
                focus = new FocusTarget(FocusArea.SourceHeader, sources[^1].Id);
            else
                focus = new FocusTarget(FocusArea.AddSourceButton);

            MarkTopologyChangedLocked();
        }

        if (triggerRelation)
            StartParentChildCheckAsync();
    }

    public void RemoveDestination(int destId)
    {
        lock (stateLock)
        {
            int idx = destinations.FindIndex(d => d.Id == destId);
            if (idx < 0)
                return;

            DestinationEntry removed = destinations[idx];
            var savedCells = new Dictionary<int, CellSettings>();
            foreach (SourceEntry s in sources)
            {
                if (cells.Remove((s.Id, destId), out CellSettings cs))
                    savedCells[s.Id] = cs;
            }

            destinations.RemoveAt(idx);
            destMeters.Remove(destId);

            if (removed.Kind == DestinationKind.Ear ||
                (listening.Kind != ListeningKind.None && listening.DestinationId == destId))
            {
                listening = ListeningTarget.None;
            }

            undoRecord = UndoRecord.ForDestination(removed, idx, savedCells);
            presetRequestGen++;

            // Focus after deletion: next header -> previous header -> AddDestinationButton
            if (idx < destinations.Count)
                focus = new FocusTarget(FocusArea.DestinationHeader, destinations[idx].Id);
            else if (destinations.Count > 0)
                focus = new FocusTarget(FocusArea.DestinationHeader, destinations[^1].Id);
            else
                focus = new FocusTarget(FocusArea.AddDestinationButton);

            MarkTopologyChangedLocked();
        }
    }

    public ActionResult Undo()
    {
        bool triggerRelation = false;
        lock (stateLock)
        {
            if (disposed || undoRecord is null)
                return new ActionResult(false, "元に戻せる操作がありません。");

            UndoRecord rec = undoRecord;
            if (rec.IsSource)
            {
                if (sources.Count >= MixFormat.MaxSources)
                    return new ActionResult(false, $"音源は最大{MixFormat.MaxSources}個までです。");

                SourceEntry entry = rec.Source!;
                if (IsDuplicateSourceLocked(entry.Target))
                    return new ActionResult(false, "同じ音源がすでにあります。");

                entry.RuntimeState = CaptureState.Stopped;
                entry.ErrorCode = 0;
                entry.InstanceVersion++;

                int insertIdx = Math.Clamp(rec.Index, 0, sources.Count);
                sources.Insert(insertIdx, entry);
                sourceMeters[entry.Id] = new MeterTracker();

                foreach (DestinationEntry d in destinations)
                {
                    CellSettings cs = rec.Cells.TryGetValue(d.Id, out CellSettings saved)
                        ? saved with { Muted = true }
                        : CellSettings.Default;
                    cells[(entry.Id, d.Id)] = cs;
                }

                undoRecord = null;
                presetRequestGen++;
                focus = new FocusTarget(FocusArea.SourceHeader, entry.Id);
                triggerRelation = entry.Target.Kind == SourceKind.App;
            }
            else
            {
                if (destinations.Count >= MixFormat.MaxOutputs)
                    return new ActionResult(false, $"送り先は最大{MixFormat.MaxOutputs}個までです。");

                DestinationEntry entry = rec.Destination!;
                if (IsDuplicateDestinationLocked(entry.Target))
                    return new ActionResult(false, "同じ送り先がすでにあります。");

                entry.RuntimeState = CaptureState.Stopped;
                entry.ErrorCode = 0;
                entry.InstanceVersion++;
                if (entry.TargetAppSourceId is int tid && sources.All(s => s.Id != tid || s.Target.Kind != SourceKind.App))
                    entry.TargetAppSourceId = null;

                int insertIdx = Math.Clamp(rec.Index, 0, destinations.Count);
                destinations.Insert(insertIdx, entry);
                destMeters[entry.Id] = new MeterTracker();

                foreach (SourceEntry s in sources)
                {
                    CellSettings cs = rec.Cells.TryGetValue(s.Id, out CellSettings saved)
                        ? saved with { Muted = true }
                        : CellSettings.Default;
                    cells[(s.Id, entry.Id)] = cs;
                }

                undoRecord = null;
                presetRequestGen++;
                focus = new FocusTarget(FocusArea.DestinationHeader, entry.Id);
            }

            MarkTopologyChangedLocked();
        }

        if (triggerRelation)
            StartParentChildCheckAsync();

        return new ActionResult(true);
    }

    public void ToggleCellMute(int sourceId, int destId)
    {
        lock (stateLock)
        {
            if (!cells.TryGetValue((sourceId, destId), out CellSettings cs))
                return;

            cells[(sourceId, destId)] = cs with { Muted = !cs.Muted };
            presetRequestGen++;
            if (listening.Kind == ListeningKind.Destination && listening.DestinationId == destId)
                MaybeTriggerHeadphoneAdvisoryForDestinationLocked(destId);
            MarkTopologyChangedLocked();
        }
    }

    public void SetCellMute(int sourceId, int destId, bool muted)
    {
        lock (stateLock)
        {
            if (!cells.TryGetValue((sourceId, destId), out CellSettings cs))
                return;
            if (cs.Muted == muted)
                return;

            cells[(sourceId, destId)] = cs with { Muted = muted };
            presetRequestGen++;
            if (!muted && listening.Kind == ListeningKind.Destination && listening.DestinationId == destId)
                MaybeTriggerHeadphoneAdvisoryForDestinationLocked(destId);
            MarkTopologyChangedLocked();
        }
    }

    public void ToggleRowMute(int sourceId)
    {
        lock (stateLock)
        {
            SourceEntry? entry = sources.FirstOrDefault(s => s.Id == sourceId);
            if (entry is null)
                return;

            entry.RowMuted = !entry.RowMuted;
            presetRequestGen++;
            if (!entry.RowMuted && listening.Kind == ListeningKind.Destination)
                MaybeTriggerHeadphoneAdvisoryForDestinationLocked(listening.DestinationId);
            MarkTopologyChangedLocked();
        }
    }

    public void SetRowMute(int sourceId, bool muted)
    {
        lock (stateLock)
        {
            SourceEntry? entry = sources.FirstOrDefault(s => s.Id == sourceId);
            if (entry is null || entry.RowMuted == muted)
                return;

            entry.RowMuted = muted;
            presetRequestGen++;
            if (!muted && listening.Kind == ListeningKind.Destination)
                MaybeTriggerHeadphoneAdvisoryForDestinationLocked(listening.DestinationId);
            MarkTopologyChangedLocked();
        }
    }

    public void ToggleColumnMute(int destId)
    {
        lock (stateLock)
        {
            DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == destId);
            if (entry is null)
                return;

            entry.ColumnMuted = !entry.ColumnMuted;
            presetRequestGen++;
            if (!entry.ColumnMuted && listening.Kind == ListeningKind.Destination && listening.DestinationId == destId)
                MaybeTriggerHeadphoneAdvisoryForDestinationLocked(destId);
            MarkTopologyChangedLocked();
        }
    }

    public void SetColumnMute(int destId, bool muted)
    {
        lock (stateLock)
        {
            DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == destId);
            if (entry is null || entry.ColumnMuted == muted)
                return;

            entry.ColumnMuted = muted;
            presetRequestGen++;
            if (!muted && listening.Kind == ListeningKind.Destination && listening.DestinationId == destId)
                MaybeTriggerHeadphoneAdvisoryForDestinationLocked(destId);
            MarkTopologyChangedLocked();
        }
    }

    public void ToggleCellLock(int sourceId, int destId)
    {
        lock (stateLock)
        {
            if (!cells.TryGetValue((sourceId, destId), out CellSettings cs))
                return;

            cells[(sourceId, destId)] = cs with { Locked = !cs.Locked };
            presetRequestGen++;
        }
    }

    public void SetCellVolume(int sourceId, int destId, int percent)
    {
        lock (stateLock)
        {
            if (!cells.TryGetValue((sourceId, destId), out CellSettings cs))
                return;
            if (cs.Locked)
                return;

            int clamped = Math.Clamp((int)Math.Round(percent / 5.0) * 5, 0, 200);
            if (cs.VolumePercent == clamped)
                return;

            cells[(sourceId, destId)] = cs with { VolumePercent = clamped };
            presetRequestGen++;
            SignalReconcileLocked();
        }
    }

    public void AdjustCellVolume(int sourceId, int destId, int deltaPercent)
    {
        lock (stateLock)
        {
            if (!cells.TryGetValue((sourceId, destId), out CellSettings cs))
                return;
            if (cs.Locked)
                return;

            int next = Math.Clamp(cs.VolumePercent + deltaPercent, 0, 200);
            next = (int)Math.Round(next / 5.0) * 5;
            if (cs.VolumePercent == next)
                return;

            cells[(sourceId, destId)] = cs with { VolumePercent = next };
            presetRequestGen++;
            SignalReconcileLocked();
        }
    }

    public void ResetCellVolume(int sourceId, int destId) =>
        SetCellVolume(sourceId, destId, 100);

    public ActionResult ToggleListenCell(int sourceId, int destId)
    {
        lock (stateLock)
        {
            if (listening.Kind == ListeningKind.Cell &&
                listening.SourceId == sourceId &&
                listening.DestinationId == destId)
            {
                listening = ListeningTarget.None;
                MarkTopologyChangedLocked();
                return new ActionResult(true);
            }

            if (!CanListenCellLocked(sourceId, destId, out string? reason))
                return new ActionResult(false, reason);

            SourceEntry src = sources.First(s => s.Id == sourceId);
            if (src.Target.Kind == SourceKind.Microphone && !headphoneAdvisoryShown)
            {
                headphoneAdvisoryShown = true;
                headphoneWarningPending = true;
            }

            listening = new ListeningTarget(ListeningKind.Cell, sourceId, destId);
            MarkTopologyChangedLocked();
            return new ActionResult(true);
        }
    }

    public ActionResult ToggleListenDestination(int destId)
    {
        lock (stateLock)
        {
            if (listening.Kind == ListeningKind.Destination &&
                listening.DestinationId == destId)
            {
                listening = ListeningTarget.None;
                MarkTopologyChangedLocked();
                return new ActionResult(true);
            }

            if (!CanListenDestinationLocked(destId, out string? reason))
                return new ActionResult(false, reason);

            MaybeTriggerHeadphoneAdvisoryForDestinationLocked(destId);
            listening = new ListeningTarget(ListeningKind.Destination, 0, destId);
            MarkTopologyChangedLocked();
            return new ActionResult(true);
        }
    }

    private void MaybeTriggerHeadphoneAdvisoryForDestinationLocked(int destId)
    {
        if (headphoneAdvisoryShown)
            return;

        DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
        if (dest is null || dest.ColumnMuted)
            return;

        foreach (SourceEntry s in sources)
        {
            if (s.Target.Kind != SourceKind.Microphone ||
                !s.Target.IsAssigned ||
                s.RuntimeState is CaptureState.Lost or CaptureState.Failed ||
                s.RowMuted)
            {
                continue;
            }

            if (cells.TryGetValue((s.Id, destId), out CellSettings cs) && !cs.Muted)
            {
                headphoneAdvisoryShown = true;
                headphoneWarningPending = true;
                return;
            }
        }
    }

    public void DismissHeadphoneWarning()
    {
        lock (stateLock)
            headphoneWarningPending = false;
    }

    public void RefreshPresetNames()
    {
        Task.Run(() =>
        {
            try
            {
                IReadOnlyList<string> names = presetStore.ListNames();
                lock (stateLock)
                    presetNames = [.. names];
            }
            catch
            {
                // Ignore listing errors.
            }
        });
    }

    public Task SavePresetAsync(string name)
    {
        PresetData snapshot;
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error || string.IsNullOrWhiteSpace(name))
                return Task.CompletedTask;

            snapshot = BuildPresetDataLocked(name.Trim());
        }

        string json = PresetSerializer.Serialize(snapshot);
        Task task = Task.Run(() =>
        {
            try
            {
                presetStore.WriteJsonAtomic(snapshot.Name, json);
                IReadOnlyList<string> names = presetStore.ListNames();
                lock (stateLock)
                {
                    presetName = snapshot.Name;
                    presetNames = [.. names];
                    notice = $"プリセット「{snapshot.Name}」を保存しました。";
                }
            }
            catch (Exception)
            {
                lock (stateLock)
                {
                    notice = "プリセットを保存できませんでした。";
                }
            }
        });

        lock (stateLock)
            activePresetTask = task;
        return task;
    }

    public Task LoadPresetAsync(string name)
    {
        long gen;
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error || string.IsNullOrWhiteSpace(name))
                return Task.CompletedTask;

            presetRequestGen++;
            gen = presetRequestGen;
        }

        Task task = Task.Run(() =>
        {
            string? json;
            try
            {
                json = presetStore.ReadJson(name);
            }
            catch (Exception)
            {
                ApplyBrokenPresetIfCurrent(gen, "プリセットを読み込めませんでした。空の状態で始めます。");
                return;
            }

            if (json is null)
            {
                ApplyBrokenPresetIfCurrent(gen, "プリセットが見つかりませんでした。空の状態で始めます。");
                return;
            }

            if (!PresetSerializer.TryDeserialize(json, out PresetData? data, out string? error) || data is null)
            {
                ApplyBrokenPresetIfCurrent(gen, $"{error} 空の状態で始めます。");
                return;
            }

            IReadOnlyList<Microphone> mics = [];
            IReadOnlyList<OutputDeviceInfo> vmics = [];
            IReadOnlyList<OutputDeviceInfo> playbacks = [];

            try { mics = sourceCatalog.GetMicrophones(); } catch { }
            try { vmics = destinationCatalog.GetVirtualMics(); } catch { }
            try { playbacks = destinationCatalog.GetPlaybackDevices(); } catch { }

            ApplyLoadedPresetIfCurrent(gen, data, mics, vmics, playbacks);
        });

        lock (stateLock)
            activePresetTask = task;
        return task;
    }

    public Task DeletePresetAsync(string name)
    {
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error || string.IsNullOrWhiteSpace(name))
                return Task.CompletedTask;
        }

        Task task = Task.Run(() =>
        {
            try
            {
                presetStore.Delete(name);
                IReadOnlyList<string> names = presetStore.ListNames();
                lock (stateLock)
                {
                    if (string.Equals(presetName, name, StringComparison.OrdinalIgnoreCase))
                        presetName = null;
                    presetNames = [.. names];
                }
            }
            catch (Exception)
            {
                lock (stateLock)
                    notice = "プリセットを削除できませんでした。";
            }
        });

        lock (stateLock)
            activePresetTask = task;
        return task;
    }

    private void ApplyBrokenPresetIfCurrent(long gen, string reason)
    {
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error || presetRequestGen != gen)
                return;

            // Transition to Stopped FIRST inside the same lock before mutating the table!
            if (mode != AppMode.Stopped)
                StopAllLocked(clearNotice: false, bumpPresetGen: false);

            ClearTableLocked();
            presetName = null;
            autoReduce = true;
            notice = reason;
            focus = new FocusTarget(FocusArea.AddSourceButton);
        }
    }

    private void ApplyLoadedPresetIfCurrent(
        long gen,
        PresetData data,
        IReadOnlyList<Microphone> mics,
        IReadOnlyList<OutputDeviceInfo> vmics,
        IReadOnlyList<OutputDeviceInfo> playbacks)
    {
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error || presetRequestGen != gen)
                return;

            // Transition to Stopped FIRST inside the same lock before replacing the table!
            if (mode != AppMode.Stopped)
                StopAllLocked(clearNotice: false, bumpPresetGen: false);

            ClearTableLocked();

            presetName = data.Name;
            autoReduce = data.AutoReduce;

            var newSourceIds = new int[data.Sources.Count];
            for (int i = 0; i < data.Sources.Count; i++)
            {
                PresetSourceData ps = data.Sources[i];
                int id = nextRowColId++;
                newSourceIds[i] = id;

                SourceTarget target;
                if (ps.Kind == SourceKind.App)
                {
                    target = SourceTarget.UnassignedApp(ps.AppExeName);
                }
                else
                {
                    bool found = !string.IsNullOrWhiteSpace(ps.MicrophoneId) &&
                        mics.Any(m => string.Equals(m.Id, ps.MicrophoneId, StringComparison.OrdinalIgnoreCase));
                    target = found
                        ? SourceTarget.ForMicrophone(ps.MicrophoneId!)
                        : SourceTarget.UnassignedMicrophone(ps.MicrophoneId);
                }

                var entry = new SourceEntry(id, ps.Name, target) { RowMuted = ps.RowMuted };
                sources.Add(entry);
                sourceMeters[id] = new MeterTracker();
            }

            var newDestIds = new int[data.Destinations.Count];
            for (int i = 0; i < data.Destinations.Count; i++)
            {
                PresetDestinationData pd = data.Destinations[i];
                int id = nextRowColId++;
                newDestIds[i] = id;

                OutputDeviceInfo? matched = pd.Kind == DestinationKind.VirtualMic
                    ? vmics.FirstOrDefault(v => string.Equals(v.Id, pd.DeviceId, StringComparison.OrdinalIgnoreCase))
                    : playbacks.FirstOrDefault(p => string.Equals(p.Id, pd.DeviceId, StringComparison.OrdinalIgnoreCase));

                DestinationTarget target = matched is not null
                    ? new DestinationTarget(pd.Kind, matched.Id, matched.IsPlaceholder)
                    : DestinationTarget.Unassigned(pd.Kind, pd.DeviceId);

                int? targetAppId = pd.TargetAppSourceIndex is int idx ? newSourceIds[idx] : null;
                var entry = new DestinationEntry(id, pd.Name, target)
                {
                    ColumnMuted = pd.ColumnMuted,
                    TargetAppSourceId = targetAppId
                };
                destinations.Add(entry);
                destMeters[id] = new MeterTracker();
            }

            foreach (int sid in newSourceIds)
            {
                foreach (int did in newDestIds)
                    cells[(sid, did)] = CellSettings.Default;
            }

            foreach (PresetCellData pc in data.Cells)
            {
                cells[(newSourceIds[pc.SourceIndex], newDestIds[pc.DestinationIndex])] =
                    new CellSettings(pc.VolumePercent, pc.Muted, pc.Locked);
            }

            focus = sources.Count > 0
                ? new FocusTarget(FocusArea.SourceHeader, sources[0].Id)
                : new FocusTarget(FocusArea.AddSourceButton);
            notice = $"プリセット「{data.Name}」を読み込みました。";
        }
    }

    private void ClearTableLocked()
    {
        sources.Clear();
        destinations.Clear();
        cells.Clear();
        sourceMeters.Clear();
        destMeters.Clear();
        listening = ListeningTarget.None;
        undoRecord = null;
        MarkTopologyChangedLocked();
    }

    private PresetData BuildPresetDataLocked(string name)
    {
        var sourceIndexById = new Dictionary<int, int>(sources.Count);
        var pSources = new List<PresetSourceData>(sources.Count);
        for (int i = 0; i < sources.Count; i++)
        {
            SourceEntry s = sources[i];
            sourceIndexById[s.Id] = i;
            pSources.Add(new PresetSourceData(
                s.Name,
                s.Target.Kind,
                s.RowMuted,
                s.Target.Kind == SourceKind.Microphone ? s.Target.MicrophoneId ?? s.Target.SavedMicrophoneId : null,
                s.Target.Kind == SourceKind.App ? PresetSerializer.ExtractFileNameOnly(s.Target.AppExeName) : null));
        }

        var pDests = new List<PresetDestinationData>(destinations.Count);
        for (int i = 0; i < destinations.Count; i++)
        {
            DestinationEntry d = destinations[i];
            int? targetIdx = d.TargetAppSourceId is int tid && sourceIndexById.TryGetValue(tid, out int idx) ? idx : null;
            pDests.Add(new PresetDestinationData(
                d.Name,
                d.Kind,
                d.ColumnMuted,
                d.Target.DeviceId ?? d.Target.SavedDeviceId,
                targetIdx));
        }

        var pCells = new List<PresetCellData>(sources.Count * destinations.Count);
        for (int si = 0; si < sources.Count; si++)
        {
            for (int di = 0; di < destinations.Count; di++)
            {
                CellSettings cs = cells[(sources[si].Id, destinations[di].Id)];
                pCells.Add(new PresetCellData(si, di, cs.VolumePercent, cs.Muted, cs.Locked));
            }
        }

        return new PresetData(name, autoReduce, pSources, pDests, pCells);
    }

    public void Dispose()
    {
        MixEngine eng;
        List<ICaptureHandle> caps;
        List<IOutputHandle> outs;
        Task stopTask;

        lock (stateLock)
        {
            if (disposed)
                return;
            disposed = true;
            startEpoch++;
            mode = AppMode.Stopped;
            listening = ListeningTarget.None;
            stopTask = activeStopTask;
            reconcileSignal.Set();
        }

        reconcilerThread.Join(TimeSpan.FromSeconds(5));
        try { stopTask.Wait(TimeSpan.FromSeconds(5)); } catch { }

        lock (stateLock)
        {
            eng = engine;
            caps = runtimeCaptures.Values.Select(v => v.Handle).ToList();
            outs = runtimeOutputs.Values.Select(v => v.Handle).ToList();
            runtimeCaptures.Clear();
            runtimeOutputs.Clear();
        }

        try { eng.Dispose(); } catch { }
        foreach (ICaptureHandle c in caps)
            try { c.Dispose(); } catch { }
        foreach (IOutputHandle o in outs)
            try { o.Dispose(); } catch { }

        reconcileSignal.Dispose();
    }

    // Internal test helpers
    internal Task WaitForIdleTasksAsync()
    {
        Task s, c, p, r;
        lock (stateLock)
        {
            s = activeStopTask;
            c = activeCatalogTask;
            p = activePresetTask;
            r = activeRelationTask;
        }
        return Task.WhenAll(s, c, p, r);
    }

    private sealed class SourceEntry(int id, string name, SourceTarget target)
    {
        public int Id { get; } = id;
        public string Name { get; set; } = name;
        public SourceTarget Target { get; set; } = target;
        public bool RowMuted { get; set; }
        public CaptureState RuntimeState { get; set; } = CaptureState.Stopped;
        public int ErrorCode { get; set; }
        public bool HasParentChildWarning { get; set; }
        public int InstanceVersion { get; set; } = 1;
    }

    private sealed class DestinationEntry(int id, string name, DestinationTarget target)
    {
        public int Id { get; } = id;
        public string Name { get; set; } = name;
        public DestinationKind Kind => Target.Kind;
        public DestinationTarget Target { get; set; } = target;
        public bool ColumnMuted { get; set; }
        public int? TargetAppSourceId { get; set; }
        public CaptureState RuntimeState { get; set; } = CaptureState.Stopped;
        public int ErrorCode { get; set; }
        public int InstanceVersion { get; set; } = 1;
    }

    private sealed class RuntimeCapture(ICaptureHandle handle, SourceId engineSourceId, int instanceVersion)
    {
        public ICaptureHandle Handle { get; } = handle;
        public SourceId EngineSourceId { get; set; } = engineSourceId;
        public int InstanceVersion { get; } = instanceVersion;
    }

    private sealed class RuntimeOutput(IOutputHandle handle, OutputId? engineOutputId, int instanceVersion)
    {
        public IOutputHandle Handle { get; } = handle;
        public OutputId? EngineOutputId { get; set; } = engineOutputId;
        public int InstanceVersion { get; } = instanceVersion;
    }

    private sealed class UndoRecord
    {
        public bool IsSource { get; init; }
        public SourceEntry? Source { get; init; }
        public DestinationEntry? Destination { get; init; }
        public int Index { get; init; }
        public Dictionary<int, CellSettings> Cells { get; init; } = [];
        public string Description { get; init; } = string.Empty;

        public static UndoRecord ForSource(SourceEntry source, int index, Dictionary<int, CellSettings> savedCells) =>
            new()
            {
                IsSource = true,
                Source = source,
                Index = index,
                Cells = savedCells,
                Description = $"「{source.Name}」を消しました"
            };

        public static UndoRecord ForDestination(DestinationEntry dest, int index, Dictionary<int, CellSettings> savedCells) =>
            new()
            {
                IsSource = false,
                Destination = dest,
                Index = index,
                Cells = savedCells,
                Description = $"「{dest.Name}」を消しました"
            };
    }
}
