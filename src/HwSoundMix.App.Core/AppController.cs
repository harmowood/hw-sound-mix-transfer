using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

public sealed partial class AppController : IDisposable
{
    private const string AppsUnsupportedMessage = "アプリの音を選ぶにはWindows 11が必要です";

    private readonly Lock stateLock = new();
    private Lock engineLifecycleLock = new();

    private readonly Func<MixEngine> engineFactory;
    private readonly ICaptureFactory captureFactory;
    private readonly IOutputFactory outputFactory;
    private readonly ISourceCatalog sourceCatalog;
    private readonly IDestinationCatalog destinationCatalog;
    private readonly IPresetStore presetStore;
    private readonly IClock clock;
    private readonly DiagnosticLog? diagnostics;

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

    private readonly HashSet<(int Id, int Version)> previewExcludedSources = [];
    private bool previewStopActive;
    private AppMode? previewSwitchTarget;
    private long previewStopEpoch;
    private long previewStopRequestedAt;
    private bool previewStopHadFailure;

    private UndoRecord? undoRecord;
    private string? presetName;
    private List<string> presetNames = [];
    private long noticeVersion;
    private readonly HashSet<(int Id, int Version)> endedAtNotice = [];
    private string? notice
    {
        get;
        set
        {
            field = value;
            endedAtNotice.Clear();
            if (value is null)
                return;

            // 画面更新を挟まない終了と通知も、stateLock 内での発生順に扱う。
            noticeVersion++;
            foreach (var d in destinations)
                if (d.ReceiverEnded)
                    endedAtNotice.Add((d.Id, d.InstanceVersion));
        }
    }
    private int? rewaitingDestinationId;

    private OverlayKind overlayKind = OverlayKind.None;
    private bool externalOverlayOpen;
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
            new WindowsOutputFactory(),
            new RealSourceCatalog(),
            new WindowsDestinationCatalog(),
            new LocalFilePresetStore(),
            new SystemClock(),
            enableMonitorGapStop: true,
            diagnostics: new DiagnosticLog())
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
            clock ?? new SystemClock(),
            enableMonitorGapStop: clock is null or SystemClock)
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
        Action? onBeforeRemoveVirtualMic = null,
        bool enableMonitorGapStop = false,
        DiagnosticLog? diagnostics = null)
    {
        this.engineFactory = engineFactory;
        this.captureFactory = captureFactory;
        this.outputFactory = outputFactory;
        this.sourceCatalog = sourceCatalog;
        this.destinationCatalog = destinationCatalog;
        this.presetStore = presetStore;
        this.clock = clock;
        this.diagnostics = diagnostics;
        this.onBeforeReconcileStep = onBeforeReconcileStep;
        this.onBeforeRemoveVirtualMic = onBeforeRemoveVirtualMic;
        this.enableMonitorGapStop = enableMonitorGapStop;

        AddMonitorLocked();
        engine = engineFactory();
        reconcilerThread = new Thread(ReconcileLoop)
        {
            IsBackground = true,
            Name = "HwSoundMix.App.Reconciler"
        };
        StartEngineObservers();
        monitorThread = Launch("Deadlines", MonitorStops);
        reconcilerThread.Start();
    }

    public AppSnapshot GetSnapshot()
    {
        lock (stateLock)
        {
            return BuildSnapshotLocked();
        }
    }

    private bool IsAnyOverlayOpenLocked => overlayKind != OverlayKind.None || externalOverlayOpen;

    public void SetExternalOverlayOpen(bool open)
    {
        lock (stateLock)
        {
            if (disposed)
                return;

            externalOverlayOpen = open;
            if (open)
                previewSwitchTarget = null;
        }
    }

    private bool CanStartPreviewLocked =>
        !disposed &&
        !isStopping &&
        !previewStopActive &&
        mode == AppMode.Stopped &&
        CanStartByPowerLocked &&
        !IsAnyOverlayOpenLocked &&
        sources.Any(s => IsSourceEligibleForCaptureLocked(s, applyPreviewExclusions: false));

    public void StartPreview()
    {
        lock (stateLock)
        {
            if (!CanStartPreviewLocked)
                return;

            if (resumeAutomaticSeen || resumeSuspendSeen)
                startedSinceResume = true;
            BeginSessionLocked();
            previewExcludedSources.Clear();
            mode = AppMode.Preview;
            isStarting = true;
            isStoppingSend = false;
            notice = null;
            startEpoch++;
            MarkTopologyChangedLocked();
        }
    }

    public void StartCheck()
    {
        lock (stateLock)
        {
            if (disposed || IsAnyOverlayOpenLocked || !CanStartByPowerLocked || previewStopActive)
                return;
            if (mode == AppMode.Preview)
            {
                if (IsMonitorGapExceeded())
                {
                    TriggerWatchdogGapStopLocked();
                    return;
                }
                StopAllLocked(clearNotice: true, bumpPresetGen: true, previewSwitchTo: AppMode.Checking);
                return;
            }
            if (mode != AppMode.Stopped)
                return;

            if (resumeAutomaticSeen || resumeSuspendSeen)
                startedSinceResume = true;
            BeginSessionLocked();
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
            if (disposed || IsAnyOverlayOpenLocked || !CanStartByPowerLocked || previewStopActive)
                return;
            if (mode == AppMode.Preview)
            {
                if (IsMonitorGapExceeded())
                {
                    TriggerWatchdogGapStopLocked();
                    return;
                }
                StopAllLocked(clearNotice: true, bumpPresetGen: true, previewSwitchTo: AppMode.Sending);
                return;
            }
            if (mode is not (AppMode.Stopped or AppMode.Checking))
                return;

            if (resumeAutomaticSeen || resumeSuspendSeen)
                startedSinceResume = true;
            bool fromStopped = mode == AppMode.Stopped;
            if (fromStopped) BeginSessionLocked();
            sending = new TransferPermit(all);
            sending.TryActivate();
            mode = AppMode.Sending;
            rewaitingDestinationId = null;
            isStarting = fromStopped || isStarting || !engineRunning;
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
            sending.Revoke();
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

    private void StopAllLocked(bool clearNotice, bool bumpPresetGen, AppMode? previewSwitchTo = null)
    {
        bool fromPreview = mode == AppMode.Preview;
        mode = AppMode.Stopped;
        isStarting = false;
        isStoppingSend = false;
        listening = ListeningTarget.None;
        previewExcludedSources.Clear();
        startEpoch++;
        topologyVersion++;
        if (bumpPresetGen)
            presetRequestGen++;
        if (clearNotice)
            notice = null;

        if (fromPreview)
        {
            previewStopActive = true;
            previewStopEpoch = startEpoch;
            previewStopRequestedAt = clock.GetTimestamp();
            previewSwitchTarget = previewSwitchTo;
            previewStopHadFailure = false;
        }
        else
        {
            previewSwitchTarget = null;
        }

        ResetAllMetersLocked();

        StopEverythingLocked();
    }

    public void ReturnToStoppedFromError()
    {
        MixEngine oldEngine;
        lock (stateLock)
        {
            if (disposed || mode != AppMode.Error || isStopping)
                return;

            oldEngine = engine;
            registeredEngineSources.Clear();
            registeredEngineOutputs.Clear();
            registration.CompleteAdding();
            registration = new();
            engineLifecycleLock = new Lock();
            engine = engineFactory();
            StartEngineObservers();
            recordingWarning = false;
            engineRunning = false;
            lastAppliedAutoReduce = true;

            mode = AppMode.Stopped;
            isStarting = false;
            isStopping = false;
            isStoppingSend = false;
            powerStopPending = false;
            previewStopActive = false;
            previewSwitchTarget = null;
            previewStopHadFailure = false;
            previewExcludedSources.Clear();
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

        Launch("ReleaseEngine", () =>
        {
            try { oldEngine.Dispose(); } catch { }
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
            if (IsSourceUnconfirmedLocked(entry.Target))
            {
                entry.RuntimeState = CaptureState.Failed;
                entry.ErrorCode = unchecked((int)0x800705B4);
            }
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
            if (IsSourceUnconfirmedLocked(entry.Target))
            {
                entry.RuntimeState = CaptureState.Failed;
                entry.ErrorCode = unchecked((int)0x800705B4);
            }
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

            if (!DestinationValidator.IsValidDeviceId(device.Id))
                return new ActionResult(false, "機器の識別子が正しくありません。");

            if (device.Kind == DestinationKind.Ear)
            {
                DestinationEntry monitor = destinations[0];
                if (!monitor.Target.IsAssigned && string.IsNullOrEmpty(monitor.Target.SavedDeviceId))
                    return ReselectDestination(monitor.Id, device);

                focus = new FocusTarget(FocusArea.DestinationHeader, monitor.Id);
                notice = "「モニター出力」は1列だけ追加できます。";
                return new ActionResult(false, notice, monitor.Id);
            }

            if (destinations.Count >= MixFormat.MaxOutputs)
                return new ActionResult(false, $"送り先は最大{MixFormat.MaxOutputs}個までです。");

            DestinationEntry? existingVmic = destinations.FirstOrDefault(d =>
                d.Kind == DestinationKind.VirtualMic &&
                string.Equals(d.Target.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase));
            if (existingVmic is not null)
            {
                focus = new FocusTarget(FocusArea.DestinationHeader, existingVmic.Id);
                notice = $"「{existingVmic.Name}」はすでに追加されています。";
                return new ActionResult(false, notice, existingVmic.Id);
            }

            int id = nextRowColId++;
            var entry = new DestinationEntry(id, device.Name, new DestinationTarget(device.Kind, device.Id, device.IsPlaceholder, DeviceName: device.Name));
            CheckPreviousOutputLocked(entry);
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

            if (IsSourceUnconfirmedLocked(SourceTarget.ForMicrophone(mic.Id)))
                return new ActionResult(false, SourceUnavailableMessage(SourceKind.Microphone));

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
            previewExcludedSources.RemoveWhere(x => x.Id == sourceId);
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

            string cleanAppName = PresetSerializer.ExtractFileNameOnly(app.Name) ?? app.Name;
            if (IsSourceUnconfirmedLocked(SourceTarget.ForApp(app.Key, cleanAppName)))
                return new ActionResult(false, SourceUnavailableMessage(SourceKind.App));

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

            entry.Target = SourceTarget.ForApp(app.Key, cleanAppName);
            entry.RuntimeState = CaptureState.Stopped;
            entry.ErrorCode = 0;
            entry.InstanceVersion++;
            previewExcludedSources.RemoveWhere(x => x.Id == sourceId);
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

            if (!DestinationValidator.IsValidDeviceId(device.Id))
                return new ActionResult(false, "機器の識別子が正しくありません。");

            if (IsUnavailableLocked(device.Kind, device.Id))
                return new ActionResult(false, UnavailableMessage(device.Kind));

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

            ChangeOutputLocked(entry, new DestinationTarget(device.Kind, device.Id, device.IsPlaceholder, DeviceName: device.Name));

            if (mode == AppMode.Sending || isStoppingSend)
            {
                entry.ColumnMuted = true;
                notice = entry.Kind == DestinationKind.Ear
                    ? "ミュートを解除するとモニター出力で聴こえます"
                    : "ミュートを解除すると送信します";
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

    private bool CanRewaitLocked(DestinationEntry entry) =>
        entry.ReceiverEnded && entry.Target.IsAssigned &&
        !disposed && CanStartByPowerLocked && mode != AppMode.Error &&
        !isStopping && !isStoppingSend && !IsAnyOverlayOpenLocked &&
        !IsUnavailableLocked(entry.Kind, entry.Target.DeviceId) &&
        !parts.Any(p => SameEndpoint(p, entry.Kind, entry.Target.DeviceId)) &&
        !IsMonitorGapExceeded();

    public ActionResult RewaitDestination(int destId)
    {
        lock (stateLock)
        {
            DestinationEntry? entry = destinations.FirstOrDefault(d => d.Id == destId);
            if (entry is null || !CanRewaitLocked(entry))
                return new ActionResult(false, "今は再接続待ちにできません。");

            // 同じ機器の新しい版に切り替える。列ミュートは保ち、送信中だけ反映処理が新しい許可を作る。
            ChangeOutputLocked(entry, entry.Target);
            rewaitingDestinationId = mode == AppMode.Sending ? destId : null;
            notice = mode == AppMode.Sending ? null : $"{entry.Name}の録音終了表示を解除しました";
            focus = new FocusTarget(FocusArea.DestinationHeader, destId);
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
            previewExcludedSources.RemoveWhere(x => x.Id == sourceId);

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

            if (!CheckPreviewEmptyAndStopLocked(clearNotice: false))
                MarkTopologyChangedLocked();
        }

        if (triggerRelation)
            StartParentChildCheckAsync();
    }

    private void ChangeOutputLocked(DestinationEntry entry, DestinationTarget target)
    {
        if (rewaitingDestinationId == entry.Id)
            rewaitingDestinationId = null;
        entry.Target = target;
        entry.RuntimeState = CaptureState.Stopped;
        entry.ErrorCode = 0;
        entry.WaitReason = OutputWaitReason.None;
        entry.InstanceVersion++;
        if (destMeters.TryGetValue(entry.Id, out MeterTracker? m))
            m.Reset();
    }

    public void ClearMonitorDevice(int destId)
    {
        lock (stateLock)
        {
            DestinationEntry monitor = destinations[0];
            if (disposed || monitor.Id != destId ||
                (!monitor.Target.IsAssigned && string.IsNullOrEmpty(monitor.Target.SavedDeviceId)))
                return;

            listening = ListeningTarget.None;
            ChangeOutputLocked(monitor, DestinationTarget.Unassigned(DestinationKind.Ear, null));
            notice = "モニター出力の機器の選択を解除しました";
            undoRecord = null;
            presetRequestGen++;
            MarkTopologyChangedLocked();
        }
    }

    public void RemoveDestination(int destId)
    {
        lock (stateLock)
        {
            int idx = destinations.FindIndex(d => d.Id == destId);
            if (idx < 0)
                return;

            DestinationEntry removed = destinations[idx];
            if (removed.Kind == DestinationKind.Ear)
            {
                notice = "モニター出力の列は削除できません。音を止めるには［…］から機器の選択を解除してください";
                return;
            }

            var savedCells = new Dictionary<int, CellSettings>();
            foreach (SourceEntry s in sources)
            {
                if (cells.Remove((s.Id, destId), out CellSettings cs))
                    savedCells[s.Id] = cs;
            }

            destinations.RemoveAt(idx);
            destMeters.Remove(destId);

            if (listening.Kind != ListeningKind.None && listening.DestinationId == destId)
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

                if (entry.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
                {
                    entry.RuntimeState = CaptureState.Stopped;
                    entry.ErrorCode = 0;
                }
                entry.InstanceVersion++;
                if (IsSourceUnconfirmedLocked(entry.Target))
                {
                    entry.RuntimeState = CaptureState.Failed;
                    entry.ErrorCode = unchecked((int)0x800705B4);
                }
                if (mode == AppMode.Preview)
                    previewExcludedSources.Add((entry.Id, entry.InstanceVersion));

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

                if (entry.RuntimeState is not (CaptureState.Lost or CaptureState.Failed))
                {
                    entry.RuntimeState = CaptureState.Stopped;
                    entry.ErrorCode = 0;
                }
                entry.WaitReason = OutputWaitReason.None;
                entry.InstanceVersion++;
                CheckPreviousOutputLocked(entry);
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

            previewSwitchTarget = null;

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

            if (data.Destinations.Count == MixFormat.MaxOutputs &&
                data.Destinations.All(d => d.Kind != DestinationKind.Ear))
            {
                notice = $"モニター出力の列が必要なため、仮想マイクが{MixFormat.MaxOutputs}列あるプリセットは読み込めません。";
                return;
            }

            previewSwitchTarget = null;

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
                    List<Microphone> matchedMics = string.IsNullOrWhiteSpace(ps.MicrophoneId)
                        ? []
                        : mics.Where(m => string.Equals(m.Id, ps.MicrophoneId, StringComparison.OrdinalIgnoreCase)).ToList();
                    target = matchedMics.Count == 1
                        ? SourceTarget.ForMicrophone(matchedMics[0].Id)
                        : SourceTarget.UnassignedMicrophone(ps.MicrophoneId);
                }

                var entry = new SourceEntry(id, ps.Name, target) { RowMuted = ps.RowMuted };
                if (IsSourceUnconfirmedLocked(entry.Target))
                {
                    entry.RuntimeState = CaptureState.Failed;
                    entry.ErrorCode = unchecked((int)0x800705B4);
                }
                sources.Add(entry);
                sourceMeters[id] = new MeterTracker();
            }

            var newDestIds = new int[data.Destinations.Count];
            for (int i = 0; i < data.Destinations.Count; i++)
            {
                PresetDestinationData pd = data.Destinations[i];
                OutputDeviceInfo? matched = DestinationValidator.MatchPresetDestination(
                    pd.Kind,
                    pd.DeviceId,
                    pd.Kind == DestinationKind.VirtualMic ? vmics : playbacks);

                DestinationTarget target = matched is not null
                    ? new DestinationTarget(pd.Kind, matched.Id, matched.IsPlaceholder, DeviceName: matched.Name)
                    : DestinationTarget.Unassigned(pd.Kind, pd.DeviceId);

                int? targetAppId = pd.TargetAppSourceIndex is int idx ? newSourceIds[idx] : null;
                string destName = pd.Kind == DestinationKind.Ear && string.Equals(pd.Name, "自分の耳", StringComparison.Ordinal)
                    ? "モニター出力"
                    : pd.Name;
                DestinationEntry entry;
                if (pd.Kind == DestinationKind.Ear)
                {
                    entry = destinations[0];
                    entry.Name = destName;
                    entry.Target = target;
                }
                else
                {
                    entry = new DestinationEntry(nextRowColId++, destName, target);
                    destinations.Add(entry);
                    destMeters[entry.Id] = new MeterTracker();
                }
                // Keep the original preset indices for cell lookup, regardless of display order.
                newDestIds[i] = entry.Id;
                entry.ColumnMuted = pd.ColumnMuted;
                entry.TargetAppSourceId = targetAppId;
                CheckPreviousOutputLocked(entry);
            }

            foreach (int sid in newSourceIds)
            {
                foreach (DestinationEntry dest in destinations)
                    cells[(sid, dest.Id)] = CellSettings.Default;
            }

            foreach (PresetCellData pc in data.Cells)
            {
                cells[(newSourceIds[pc.SourceIndex], newDestIds[pc.DestinationIndex])] =
                    new CellSettings(pc.VolumePercent, pc.Muted, pc.Locked);
            }

            MarkUnavailableLocked();

            focus = sources.Count > 0
                ? new FocusTarget(FocusArea.SourceHeader, sources[0].Id)
                : new FocusTarget(FocusArea.AddSourceButton);
            notice = $"プリセット「{data.Name}」を読み込みました。";
        }
    }

    private void AddMonitorLocked()
    {
        int id = nextRowColId++;
        destinations.Add(new DestinationEntry(id, "モニター出力", DestinationTarget.Unassigned(DestinationKind.Ear, null)));
        destMeters[id] = new MeterTracker();
    }

    private void ClearTableLocked()
    {
        sources.Clear();
        destinations.Clear();
        cells.Clear();
        sourceMeters.Clear();
        destMeters.Clear();
        AddMonitorLocked();
        previewExcludedSources.Clear();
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
        Task pending;
        lock (stateLock)
        {
            if (disposed) return;
            if (mode != AppMode.Error) StopAllLocked(false, true);
            disposed = true;
            pending = activeStopTask;
            registration.CompleteAdding();
            reconcileSignal.Set();
        }
        pending.Wait(TimeSpan.FromSeconds(5));
        lock (stateLock)
        {
            // The shutdown wait can expire before the stop monitor collects a blocked handle.
            foreach (Part part in parts) RecordOverrunsLocked(part, final: true);
            shutdown = true;
            monitorWake.Set();
        }
        if (reconcilerThread.Join(TimeSpan.FromSeconds(5))) reconcileSignal.Dispose();
        monitorThread.Join();
        diagnostics?.Dispose();
        if (pending.IsCompleted && GetStopResult(engine)?.Outcome != StopOutcome.Unconfirmed)
        {
            try { engine.Dispose(); } catch { }
        }
    }

    // Internal test helpers
    internal Task WaitForIdleTasksAsync()
    {
        Task s, c, p, r;
        lock (stateLock)
        {
            // This helper waits for dispatched stops. A factory or Start may
            // be intentionally paused by the caller until those stops arrive.
            s = parts.Any(x => x.Cancelled && !x.Ready.IsSet)
                ? Task.WhenAll(parts.Where(x => x.Cancelled && x.Ready.IsSet).Select(x => x.Done.Task))
                : activeStopTask;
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
        public OutputWaitReason WaitReason { get; set; } = OutputWaitReason.None;
        public int ErrorCode { get; set; }
        public bool HasParentChildWarning { get; set; }
        public int InstanceVersion { get; set; } = 1;
    }

    private sealed class DestinationEntry(int id, string name, DestinationTarget target)
    {
        public int Id { get; } = id;
        public string Name { get; set; } = name;
        public DestinationKind Kind => Target.Kind;
        public bool ReceiverEnded => Kind == DestinationKind.VirtualMic &&
            RuntimeState == CaptureState.Lost && ErrorCode == VirtualMicOutput.HResultCaptureEnded;
        public DestinationTarget Target { get; set; } = target;
        public bool ColumnMuted { get; set; }
        public int? TargetAppSourceId { get; set; }
        public CaptureState RuntimeState { get; set; } = CaptureState.Stopped;
        public OutputWaitReason WaitReason { get; set; } = OutputWaitReason.None;
        public int ErrorCode { get; set; }
        public int InstanceVersion { get; set; } = 1;
    }

    private sealed class RuntimeCapture(ICaptureHandle handle, SourceId engineSourceId, Part owner)
    {
        public ICaptureHandle Handle { get; } = handle;
        public SourceId EngineSourceId { get; set; } = engineSourceId;
        public Part Owner { get; } = owner;
        public int InstanceVersion => Owner.Version;
    }

    private sealed class RuntimeOutput(IOutputHandle handle, OutputId? engineOutputId, Part owner)
    {
        public IOutputHandle Handle { get; } = handle;
        public OutputId? EngineOutputId { get; set; } = engineOutputId;
        public Part Owner { get; } = owner;
        public int InstanceVersion => Owner.Version;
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
