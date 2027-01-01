using HwSoundMix.Capture;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

public sealed partial class AppController
{
    public void OpenAddSourceOverlay() => OpenOverlayCore(OverlayKind.AddSource, null);
    public void OpenReselectSourceOverlay(int sourceId) => OpenOverlayCore(OverlayKind.ReselectSource, sourceId);
    public void OpenAddDestinationOverlay() => OpenOverlayCore(OverlayKind.AddDestination, null);
    public void OpenReselectDestinationOverlay(int destId) => OpenOverlayCore(OverlayKind.ReselectDestination, destId);

    public void OpenSettingsOverlay()
    {
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error)
                return;

            previewSwitchTarget = null;

            if (overlayKind == OverlayKind.None)
                preOverlayFocus = focus;

            overlayKind = OverlayKind.Settings;
            overlayTargetId = null;
            overlayLoading = false;
            overlayLoadFailures = CatalogLoadFailure.None;
            overlayCandidates = [];
            overlayLastAddedId = null;
            focus = new FocusTarget(FocusArea.OverlayAutoReduceToggle);
        }
    }

    public void CloseOverlay()
    {
        lock (stateLock)
        {
            if (overlayKind == OverlayKind.None)
                return;

            if (overlayLastAddedId is int addedId)
            {
                bool isSrc = overlayLastAddedIsSource;
                CloseOverlayLocked(restorePreFocus: false);
                focus = isSrc
                    ? new FocusTarget(FocusArea.SourceHeader, addedId)
                    : new FocusTarget(FocusArea.DestinationHeader, addedId);
            }
            else
            {
                CloseOverlayLocked(restorePreFocus: true);
            }
        }
    }

    public void RefreshOverlay()
    {
        OverlayKind kind;
        int? targetId;
        long gen;
        string? focusedCandidateKey;
        string[]? previousCandidateKeys;

        lock (stateLock)
        {
            if (disposed || overlayKind is OverlayKind.None or OverlayKind.Settings)
                return;

            kind = overlayKind;
            targetId = overlayTargetId;
            focusedCandidateKey = focus.Area == FocusArea.OverlayCandidate ? focus.CandidateKey : null;
            previousCandidateKeys = focusedCandidateKey is not null
                ? overlayCandidates.Select(c => c.CandidateKey).ToArray()
                : null;
            overlayLoading = true;
            overlayLoadFailures = CatalogLoadFailure.None;
            catalogRequestGen++;
            gen = catalogRequestGen;
        }

        Task task = Task.Run(() => FetchOverlayCandidates(kind, targetId, gen, focusedCandidateKey, previousCandidateKeys));
        lock (stateLock)
            activeCatalogTask = task;
    }

    public ActionResult SelectOverlayCandidate(string candidateKey)
    {
        OverlayKind kind;
        int? targetId;
        OverlayCandidateSnapshot? candidate;
        int candidateIndex;

        lock (stateLock)
        {
            if (overlayKind is OverlayKind.None or OverlayKind.Settings)
                return new ActionResult(false, "画面が開いていません。");

            candidateIndex = overlayCandidates.FindIndex(c => c.CandidateKey == candidateKey);
            if (candidateIndex < 0)
                return new ActionResult(false, "候補が見つかりません。");

            candidate = overlayCandidates[candidateIndex];
            if (!candidate.CanSelect)
                return new ActionResult(false, candidate.DisabledReason);

            kind = overlayKind;
            targetId = overlayTargetId;
        }

        ActionResult result = kind switch
        {
            OverlayKind.AddSource when candidate.IsMicrophone =>
                AddMicrophoneSource(new Microphone(candidate.DeviceId!, candidate.DisplayName)),
            OverlayKind.AddSource when candidate.IsApp =>
                AddAppSource(new PlayingApp(candidate.AppKey!.Value, candidate.AppExeName!)),
            OverlayKind.ReselectSource when targetId.HasValue && candidate.IsMicrophone =>
                ReselectSourceToMicrophone(targetId.Value, new Microphone(candidate.DeviceId!, candidate.DisplayName)),
            OverlayKind.ReselectSource when targetId.HasValue && candidate.IsApp =>
                ReselectSourceToApp(targetId.Value, new PlayingApp(candidate.AppKey!.Value, candidate.AppExeName!)),
            OverlayKind.AddDestination =>
                AddDestination(new OutputDeviceInfo(
                    candidate.DeviceId!,
                    candidate.DisplayName,
                    candidate.IsVirtualMic ? DestinationKind.VirtualMic : DestinationKind.Ear,
                    candidate.IsPlaceholder)),
            OverlayKind.ReselectDestination when targetId.HasValue =>
                ReselectDestination(targetId.Value, new OutputDeviceInfo(
                    candidate.DeviceId!,
                    candidate.DisplayName,
                    candidate.IsVirtualMic ? DestinationKind.VirtualMic : DestinationKind.Ear,
                    candidate.IsPlaceholder)),
            _ => new ActionResult(false, "操作できません。")
        };

        if (result.Succeeded && kind is OverlayKind.AddSource or OverlayKind.AddDestination)
        {
            lock (stateLock)
            {
                if (overlayKind == kind)
                    MoveOverlayFocusAfterAddLocked(candidateIndex);
            }
        }

        return result;
    }

    public void MoveOverlayTab(bool reverse = false)
    {
        lock (stateLock)
        {
            if (overlayKind == OverlayKind.None)
                return;

            List<FocusTarget> ring = BuildOverlayTabRingLocked();
            if (ring.Count == 0)
                return;

            int idx = ring.IndexOf(focus);
            if (idx < 0)
            {
                focus = reverse ? ring[^1] : ring[0];
                return;
            }

            int next = reverse
                ? (idx - 1 + ring.Count) % ring.Count
                : (idx + 1) % ring.Count;
            focus = ring[next];
        }
    }

    public void MoveTableFocus(ArrowDirection direction)
    {
        lock (stateLock)
        {
            if (overlayKind != OverlayKind.None || mode == AppMode.Error)
                return;

            switch (focus.Area)
            {
                case FocusArea.AddSourceButton:
                    if (direction == ArrowDirection.Right)
                        focus = new FocusTarget(FocusArea.AddDestinationButton);
                    else if (direction == ArrowDirection.Down && sources.Count > 0)
                        focus = new FocusTarget(FocusArea.SourceHeader, sources[0].Id);
                    break;

                case FocusArea.AddDestinationButton:
                    if (direction == ArrowDirection.Left)
                        focus = new FocusTarget(FocusArea.AddSourceButton);
                    else if (direction == ArrowDirection.Right && destinations.Count > 0)
                        focus = new FocusTarget(FocusArea.DestinationHeader, destinations[0].Id);
                    else if (direction == ArrowDirection.Down && sources.Count > 0)
                        focus = new FocusTarget(FocusArea.SourceHeader, sources[0].Id);
                    break;

                case FocusArea.SourceHeader:
                {
                    int row = sources.FindIndex(s => s.Id == focus.PrimaryId);
                    if (row < 0)
                    {
                        focus = new FocusTarget(FocusArea.AddSourceButton);
                        return;
                    }

                    if (direction == ArrowDirection.Up)
                        focus = row == 0
                            ? new FocusTarget(FocusArea.AddSourceButton)
                            : new FocusTarget(FocusArea.SourceHeader, sources[row - 1].Id);
                    else if (direction == ArrowDirection.Down && row + 1 < sources.Count)
                        focus = new FocusTarget(FocusArea.SourceHeader, sources[row + 1].Id);
                    else if (direction == ArrowDirection.Right && destinations.Count > 0)
                        focus = new FocusTarget(FocusArea.Cell, sources[row].Id, destinations[0].Id);
                    break;
                }

                case FocusArea.DestinationHeader:
                {
                    int col = destinations.FindIndex(d => d.Id == focus.PrimaryId);
                    if (col < 0)
                    {
                        focus = new FocusTarget(FocusArea.AddDestinationButton);
                        return;
                    }

                    if (direction == ArrowDirection.Left)
                        focus = col == 0
                            ? new FocusTarget(FocusArea.AddDestinationButton)
                            : new FocusTarget(FocusArea.DestinationHeader, destinations[col - 1].Id);
                    else if (direction == ArrowDirection.Right && col + 1 < destinations.Count)
                        focus = new FocusTarget(FocusArea.DestinationHeader, destinations[col + 1].Id);
                    else if (direction == ArrowDirection.Down && sources.Count > 0)
                        focus = new FocusTarget(FocusArea.Cell, sources[0].Id, destinations[col].Id);
                    break;
                }

                case FocusArea.Cell:
                {
                    int row = sources.FindIndex(s => s.Id == focus.PrimaryId);
                    int col = destinations.FindIndex(d => d.Id == focus.SecondaryId);
                    if (row < 0 || col < 0)
                    {
                        focus = sources.Count > 0
                            ? new FocusTarget(FocusArea.SourceHeader, sources[0].Id)
                            : new FocusTarget(FocusArea.AddSourceButton);
                        return;
                    }

                    if (direction == ArrowDirection.Up)
                        focus = row == 0
                            ? new FocusTarget(FocusArea.DestinationHeader, destinations[col].Id)
                            : new FocusTarget(FocusArea.Cell, sources[row - 1].Id, destinations[col].Id);
                    else if (direction == ArrowDirection.Down && row + 1 < sources.Count)
                        focus = new FocusTarget(FocusArea.Cell, sources[row + 1].Id, destinations[col].Id);
                    else if (direction == ArrowDirection.Left)
                        focus = col == 0
                            ? new FocusTarget(FocusArea.SourceHeader, sources[row].Id)
                            : new FocusTarget(FocusArea.Cell, sources[row].Id, destinations[col - 1].Id);
                    else if (direction == ArrowDirection.Right && col + 1 < destinations.Count)
                        focus = new FocusTarget(FocusArea.Cell, sources[row].Id, destinations[col + 1].Id);
                    break;
                }

                default:
                    focus = sources.Count > 0
                        ? new FocusTarget(FocusArea.SourceHeader, sources[0].Id)
                        : new FocusTarget(FocusArea.AddSourceButton);
                    break;
            }
        }
    }

    public void SetFocus(FocusTarget target)
    {
        lock (stateLock)
            focus = target;
    }

    public bool HandleTableShortcut(string key, bool shift = false, bool ctrl = false)
    {
        if (ctrl && shift && string.Equals(key, "S", StringComparison.OrdinalIgnoreCase))
        {
            lock (stateLock)
            {
                if (mode == AppMode.Error)
                    return false;
            }

            StopAll();
            return true;
        }

        FocusTarget currentFocus;
        OverlayKind currentOverlay;
        AppMode currentMode;
        lock (stateLock)
        {
            currentFocus = focus;
            currentOverlay = overlayKind;
            currentMode = mode;
        }

        if (currentMode == AppMode.Error)
            return false;

        if (currentOverlay != OverlayKind.None)
        {
            if (string.Equals(key, "Escape", StringComparison.OrdinalIgnoreCase))
            {
                CloseOverlay();
                return true;
            }

            if (currentOverlay == OverlayKind.Settings &&
                currentFocus.Area == FocusArea.OverlayAutoReduceToggle &&
                string.Equals(key, "Space", StringComparison.OrdinalIgnoreCase))
            {
                lock (stateLock)
                    autoReduce = !autoReduce;
                lock (stateLock)
                    SignalReconcileLocked();
                return true;
            }

            // Table shortcuts are disabled while an overlay is open!
            return false;
        }

        if (ctrl && !shift && string.Equals(key, "Z", StringComparison.OrdinalIgnoreCase))
        {
            _ = Undo();
            return true;
        }

        if (string.Equals(key, "Space", StringComparison.OrdinalIgnoreCase) ||
            (!ctrl && !shift && string.Equals(key, "M", StringComparison.OrdinalIgnoreCase)))
        {
            if (currentFocus.Area == FocusArea.Cell)
            {
                ToggleCellMute(currentFocus.PrimaryId, currentFocus.SecondaryId);
                return true;
            }
            if (currentFocus.Area == FocusArea.SourceHeader)
            {
                ToggleRowMute(currentFocus.PrimaryId);
                return true;
            }
            if (currentFocus.Area == FocusArea.DestinationHeader)
            {
                ToggleColumnMute(currentFocus.PrimaryId);
                return true;
            }
            return false;
        }

        if (!ctrl && !shift && string.Equals(key, "K", StringComparison.OrdinalIgnoreCase))
        {
            if (currentFocus.Area == FocusArea.Cell)
            {
                ToggleCellLock(currentFocus.PrimaryId, currentFocus.SecondaryId);
                return true;
            }
            return false;
        }

        if (!ctrl && (key == "+" || key == "-"))
        {
            if (currentFocus.Area == FocusArea.Cell)
            {
                AdjustCellVolume(currentFocus.PrimaryId, currentFocus.SecondaryId, key == "+" ? 5 : -5);
                return true;
            }
            return false;
        }

        if (!ctrl && key == "0")
        {
            if (currentFocus.Area == FocusArea.Cell)
            {
                ResetCellVolume(currentFocus.PrimaryId, currentFocus.SecondaryId);
                return true;
            }
            return false;
        }

        if (!ctrl && string.Equals(key, "L", StringComparison.OrdinalIgnoreCase))
        {
            if (currentFocus.Area == FocusArea.Cell)
            {
                if (shift)
                    _ = ToggleListenDestination(currentFocus.SecondaryId);
                else
                    _ = ToggleListenCell(currentFocus.PrimaryId, currentFocus.SecondaryId);
                return true;
            }
            if (!shift && currentFocus.Area == FocusArea.DestinationHeader)
            {
                _ = ToggleListenDestination(currentFocus.PrimaryId);
                return true;
            }
            return false;
        }

        if (!ctrl && !shift && string.Equals(key, "Delete", StringComparison.OrdinalIgnoreCase))
        {
            if (currentFocus.Area == FocusArea.SourceHeader)
            {
                RemoveSource(currentFocus.PrimaryId);
                return true;
            }
            if (currentFocus.Area == FocusArea.DestinationHeader)
            {
                RemoveDestination(currentFocus.PrimaryId);
                return true;
            }
            return false;
        }

        return false;
    }

    private void OpenOverlayCore(OverlayKind kind, int? targetId)
    {
        long gen;
        lock (stateLock)
        {
            if (disposed || mode == AppMode.Error)
                return;

            previewSwitchTarget = null;

            if (overlayKind == OverlayKind.None)
                preOverlayFocus = focus;

            overlayKind = kind;
            overlayTargetId = targetId;
            overlayLoading = true;
            overlayLoadFailures = CatalogLoadFailure.None;
            overlayCandidates = [];
            overlayLastAddedId = null;
            focus = new FocusTarget(FocusArea.OverlayCloseButton);
            catalogRequestGen++;
            gen = catalogRequestGen;
        }

        Task task = Task.Run(() => FetchOverlayCandidates(kind, targetId, gen, previousCandidateKey: null, previousCandidateKeys: null));
        lock (stateLock)
            activeCatalogTask = task;
    }

    private void FetchOverlayCandidates(
        OverlayKind kind,
        int? targetId,
        long gen,
        string? previousCandidateKey,
        IReadOnlyList<string>? previousCandidateKeys)
    {
        try
        {
            if (kind is OverlayKind.AddSource or OverlayKind.ReselectSource)
            {
                IReadOnlyList<Microphone> mics = [];
                IReadOnlyList<PlayingApp> apps = [];
                CatalogLoadFailure failures = CatalogLoadFailure.None;
                bool supportsApps = sourceCatalog.SupportsApps;

                try { mics = sourceCatalog.GetMicrophones(); }
                catch { failures |= CatalogLoadFailure.Microphones; }

                if (supportsApps)
                {
                    try { apps = sourceCatalog.GetApps(); }
                    catch { failures |= CatalogLoadFailure.Apps; }
                }

                lock (stateLock)
                {
                    if (disposed || catalogRequestGen != gen || overlayKind != kind)
                        return;

                    overlayCandidates = BuildSourceCandidatesLocked(mics, apps);
                    overlayLoadFailures = failures;
                    overlayLoading = false;
                    UpdateOverlayFocusAfterRefreshLocked(previousCandidateKey, previousCandidateKeys);
                }
            }
            else if (kind is OverlayKind.AddDestination or OverlayKind.ReselectDestination)
            {
                IReadOnlyList<OutputDeviceInfo> vmics = [];
                IReadOnlyList<OutputDeviceInfo> playbacks = [];
                CatalogLoadFailure failures = CatalogLoadFailure.None;

                DestinationKind? requestedFilter = DestinationKind.VirtualMic;
                lock (stateLock)
                {
                    if (kind == OverlayKind.ReselectDestination && targetId.HasValue)
                        requestedFilter = destinations.FirstOrDefault(d => d.Id == targetId.Value)?.Kind;
                }

                if (requestedFilter is null or DestinationKind.VirtualMic)
                {
                    try { vmics = destinationCatalog.GetVirtualMics(); }
                    catch { failures |= CatalogLoadFailure.VirtualMics; }
                }

                if (requestedFilter is null or DestinationKind.Ear)
                {
                    try { playbacks = destinationCatalog.GetPlaybackDevices(); }
                    catch { failures |= CatalogLoadFailure.PlaybackDevices; }
                }

                lock (stateLock)
                {
                    if (disposed || catalogRequestGen != gen || overlayKind != kind)
                        return;

                    DestinationKind? filterKind = DestinationKind.VirtualMic;
                    if (kind == OverlayKind.ReselectDestination && targetId.HasValue)
                        filterKind = destinations.FirstOrDefault(d => d.Id == targetId.Value)?.Kind;

                    overlayCandidates = BuildDestinationCandidatesLocked(vmics, playbacks, filterKind);
                    overlayLoadFailures = failures;
                    overlayLoading = false;
                    UpdateOverlayFocusAfterRefreshLocked(previousCandidateKey, previousCandidateKeys);
                }
            }
        }
        catch
        {
            lock (stateLock)
            {
                if (catalogRequestGen == gen)
                {
                    overlayLoadFailures = kind is OverlayKind.AddSource or OverlayKind.ReselectSource
                        ? CatalogLoadFailure.Microphones | CatalogLoadFailure.Apps
                        : CatalogLoadFailure.VirtualMics | CatalogLoadFailure.PlaybackDevices;
                    overlayLoading = false;
                    if (focus.Area is not (FocusArea.StopAllButton or FocusArea.StopSendingButton))
                        focus = new FocusTarget(FocusArea.OverlayCloseButton);
                }
            }
        }
    }

    private List<OverlayCandidateSnapshot> BuildSourceCandidatesLocked(
        IReadOnlyList<Microphone> mics,
        IReadOnlyList<PlayingApp> apps)
    {
        var list = new List<OverlayCandidateSnapshot>();
        bool atLimit = overlayKind == OverlayKind.AddSource && sources.Count >= MixFormat.MaxSources;

        foreach (Microphone mic in mics)
        {
            SourceEntry? added = sources.FirstOrDefault(s =>
                !(overlayKind == OverlayKind.ReselectSource && s.Id == overlayTargetId && s.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                s.Target.Kind == SourceKind.Microphone &&
                string.Equals(s.Target.MicrophoneId, mic.Id, StringComparison.OrdinalIgnoreCase));

            bool isUnavailable = IsSourceUnconfirmedLocked(SourceTarget.ForMicrophone(mic.Id));
            bool canSelect = added is null && !atLimit && !isUnavailable;
            string? reason = isUnavailable
                ? SourceUnavailableMessage(SourceKind.Microphone)
                : added is not null
                    ? $"「{added.Name}」として使用中"
                    : atLimit ? $"音源は最大{MixFormat.MaxSources}個までです。" : null;

            list.Add(new OverlayCandidateSnapshot(
                CandidateKey: $"mic:{mic.Id}",
                DisplayName: mic.Name,
                DetailText: isUnavailable
                    ? SourceUnavailableMessage(SourceKind.Microphone)
                    : added is not null ? $"「{added.Name}」として使用中" : null,
                IsMicrophone: true,
                IsApp: false,
                IsVirtualMic: false,
                IsPlaybackDevice: false,
                IsPlaceholder: false,
                DeviceId: mic.Id,
                AppKey: null,
                AppExeName: null,
                IsAlreadyAdded: added is not null,
                AddedTableName: added?.Name,
                CanSelect: canSelect,
                DisabledReason: reason));
        }

        Dictionary<string, int> nameCounts = apps
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (PlayingApp app in apps)
        {
            SourceEntry? added = sources.FirstOrDefault(s =>
                !(overlayKind == OverlayKind.ReselectSource && s.Id == overlayTargetId && s.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                s.Target.Kind == SourceKind.App &&
                s.Target.AppKey == app.Key);

            bool isUnavailable = IsSourceUnconfirmedLocked(SourceTarget.ForApp(app.Key, app.Name));
            string? launchText = FormatLaunchTime(app.Key.StartTime, showSeconds: nameCounts.GetValueOrDefault(app.Name) > 1);
            string? detail = isUnavailable
                ? string.IsNullOrEmpty(launchText)
                    ? SourceUnavailableMessage(SourceKind.App)
                    : $"{launchText}・{SourceUnavailableMessage(SourceKind.App)}"
                : added is not null
                    ? $"{launchText}・「{added.Name}」として使用中"
                    : launchText;

            bool canSelect = added is null && !atLimit && !isUnavailable;
            string? reason = isUnavailable
                ? SourceUnavailableMessage(SourceKind.App)
                : added is not null
                    ? $"「{added.Name}」として使用中"
                    : atLimit ? $"音源は最大{MixFormat.MaxSources}個までです。" : null;

            list.Add(new OverlayCandidateSnapshot(
                CandidateKey: $"app:{app.Key.ProcessId}:{app.Key.StartTime}",
                DisplayName: app.Name,
                DetailText: detail,
                IsMicrophone: false,
                IsApp: true,
                IsVirtualMic: false,
                IsPlaybackDevice: false,
                IsPlaceholder: false,
                DeviceId: null,
                AppKey: app.Key,
                AppExeName: app.Name,
                IsAlreadyAdded: added is not null,
                AddedTableName: added?.Name,
                CanSelect: canSelect,
                DisabledReason: reason));
        }

        return list;
    }

    private const string DuplicateCatalogDeviceIdMessage = "同じ識別子の機器が複数あるため選べません。";

    private List<OverlayCandidateSnapshot> BuildDestinationCandidatesLocked(
        IReadOnlyList<OutputDeviceInfo> vmics,
        IReadOnlyList<OutputDeviceInfo> playbacks,
        DestinationKind? filterKind)
    {
        var list = new List<OverlayCandidateSnapshot>();
        bool atLimit = overlayKind == OverlayKind.AddDestination && destinations.Count >= MixFormat.MaxOutputs;

        if (filterKind is null or DestinationKind.VirtualMic)
        {
            var vmicIdCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (OutputDeviceInfo v in vmics)
            {
                if (v.Kind == DestinationKind.VirtualMic && DestinationValidator.IsValidDeviceId(v.Id))
                    vmicIdCounts[v.Id] = vmicIdCounts.GetValueOrDefault(v.Id) + 1;
            }

            int vmicIndex = 0;
            foreach (OutputDeviceInfo v in vmics)
            {
                if (v.Kind != DestinationKind.VirtualMic || !DestinationValidator.IsValidDeviceId(v.Id))
                    continue;
                int index = vmicIndex++;
                bool isDuplicateId = vmicIdCounts.GetValueOrDefault(v.Id) > 1;
                DestinationEntry? added = destinations.FirstOrDefault(d =>
                    !(overlayKind == OverlayKind.ReselectDestination && d.Id == overlayTargetId && d.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                    d.Kind == DestinationKind.VirtualMic &&
                    string.Equals(d.Target.DeviceId, v.Id, StringComparison.OrdinalIgnoreCase));
                bool isUnavailable = IsUnavailableLocked(DestinationKind.VirtualMic, v.Id);

                bool canSelect = !isDuplicateId && added is null && !atLimit && !isUnavailable;
                string? reason = isDuplicateId
                    ? DuplicateCatalogDeviceIdMessage
                    : isUnavailable
                        ? UnavailableMessage(DestinationKind.VirtualMic)
                        : added is not null ? $"「{added.Name}」として使用中"
                        : atLimit ? $"送り先は最大{MixFormat.MaxOutputs}個までです。" : null;

                list.Add(new OverlayCandidateSnapshot(
                    CandidateKey: isDuplicateId ? $"dup:vmic:{index}:{v.Id}" : $"vmic:{v.Id}",
                    DisplayName: v.Name,
                    DetailText: isDuplicateId
                        ? DuplicateCatalogDeviceIdMessage
                        : isUnavailable
                            ? UnavailableMessage(DestinationKind.VirtualMic)
                            : added is not null ? $"「{added.Name}」として使用中" : null,
                    IsMicrophone: false,
                    IsApp: false,
                    IsVirtualMic: true,
                    IsPlaybackDevice: false,
                    IsPlaceholder: v.IsPlaceholder,
                    DeviceId: v.Id,
                    AppKey: null,
                    AppExeName: null,
                    IsAlreadyAdded: added is not null,
                    AddedTableName: added?.Name,
                    CanSelect: canSelect,
                    DisabledReason: reason));
            }
        }

        if (filterKind is null or DestinationKind.Ear)
        {
            var earIdCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (OutputDeviceInfo p in playbacks)
            {
                if (p.Kind == DestinationKind.Ear && DestinationValidator.IsValidDeviceId(p.Id))
                    earIdCounts[p.Id] = earIdCounts.GetValueOrDefault(p.Id) + 1;
            }

            int earIndex = 0;
            foreach (OutputDeviceInfo p in playbacks)
            {
                if (p.Kind != DestinationKind.Ear || !DestinationValidator.IsValidDeviceId(p.Id))
                    continue;
                int index = earIndex++;
                bool isDuplicateId = earIdCounts.GetValueOrDefault(p.Id) > 1;
                DestinationEntry? added = destinations.FirstOrDefault(d =>
                    !(overlayKind == OverlayKind.ReselectDestination && d.Id == overlayTargetId && d.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                    d.Kind == DestinationKind.Ear &&
                    string.Equals(d.Target.DeviceId, p.Id, StringComparison.OrdinalIgnoreCase));
                bool isUnavailable = IsUnavailableLocked(DestinationKind.Ear, p.Id);

                bool canSelect = !isDuplicateId && added is null && !atLimit && !isUnavailable;
                string? reason = isDuplicateId
                    ? DuplicateCatalogDeviceIdMessage
                    : isUnavailable
                        ? UnavailableMessage(DestinationKind.Ear)
                        : added is not null ? $"「{added.Name}」として使用中"
                        : atLimit ? $"送り先は最大{MixFormat.MaxOutputs}個までです。" : null;

                list.Add(new OverlayCandidateSnapshot(
                    CandidateKey: isDuplicateId ? $"dup:ear:{index}:{p.Id}" : $"ear:{p.Id}",
                    DisplayName: p.Name,
                    DetailText: isDuplicateId
                        ? DuplicateCatalogDeviceIdMessage
                        : isUnavailable
                            ? UnavailableMessage(DestinationKind.Ear)
                            : added is not null ? $"「{added.Name}」として使用中" : null,
                    IsMicrophone: false,
                    IsApp: false,
                    IsVirtualMic: false,
                    IsPlaybackDevice: true,
                    IsPlaceholder: p.IsPlaceholder,
                    DeviceId: p.Id,
                    AppKey: null,
                    AppExeName: null,
                    IsAlreadyAdded: added is not null,
                    AddedTableName: added?.Name,
                    CanSelect: canSelect,
                    DisabledReason: reason));
            }
        }

        return list;
    }

    private void RefreshOverlayCandidateStatesLocked()
    {
        if (overlayKind is OverlayKind.None or OverlayKind.Settings || overlayCandidates.Count == 0)
            return;

        bool srcLimit = overlayKind == OverlayKind.AddSource && sources.Count >= MixFormat.MaxSources;
        bool dstLimit = overlayKind == OverlayKind.AddDestination && destinations.Count >= MixFormat.MaxOutputs;

        var appNameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var vmicIdCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var earIdCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (OverlayCandidateSnapshot cand in overlayCandidates)
        {
            if (cand.IsApp)
                appNameCounts[cand.DisplayName] = appNameCounts.GetValueOrDefault(cand.DisplayName) + 1;
            else if (cand.IsVirtualMic && DestinationValidator.IsValidDeviceId(cand.DeviceId))
                vmicIdCounts[cand.DeviceId!] = vmicIdCounts.GetValueOrDefault(cand.DeviceId!) + 1;
            else if (cand.IsPlaybackDevice && DestinationValidator.IsValidDeviceId(cand.DeviceId))
                earIdCounts[cand.DeviceId!] = earIdCounts.GetValueOrDefault(cand.DeviceId!) + 1;
        }

        for (int i = 0; i < overlayCandidates.Count; i++)
        {
            OverlayCandidateSnapshot c = overlayCandidates[i];
            if (c.IsMicrophone)
            {
                SourceEntry? added = sources.FirstOrDefault(s =>
                    !(overlayKind == OverlayKind.ReselectSource && s.Id == overlayTargetId && s.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                    s.Target.Kind == SourceKind.Microphone &&
                    string.Equals(s.Target.MicrophoneId, c.DeviceId, StringComparison.OrdinalIgnoreCase));
                bool isUnavailable = c.DeviceId is not null && IsSourceUnconfirmedLocked(SourceTarget.ForMicrophone(c.DeviceId));
                bool canSelect = added is null && !srcLimit && !isUnavailable;
                overlayCandidates[i] = c with
                {
                    IsAlreadyAdded = added is not null,
                    AddedTableName = added?.Name,
                    DetailText = isUnavailable
                        ? SourceUnavailableMessage(SourceKind.Microphone)
                        : added is not null ? $"「{added.Name}」として使用中" : null,
                    CanSelect = canSelect,
                    DisabledReason = isUnavailable
                        ? SourceUnavailableMessage(SourceKind.Microphone)
                        : added is not null ? $"「{added.Name}」として使用中"
                        : srcLimit ? $"音源は最大{MixFormat.MaxSources}個までです。" : null
                };
            }
            else if (c.IsApp)
            {
                SourceEntry? added = sources.FirstOrDefault(s =>
                    !(overlayKind == OverlayKind.ReselectSource && s.Id == overlayTargetId && s.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                    s.Target.Kind == SourceKind.App &&
                    s.Target.AppKey == c.AppKey);
                bool isUnavailable = c.AppKey is { } ak && IsSourceUnconfirmedLocked(SourceTarget.ForApp(ak, c.AppExeName ?? c.DisplayName));
                string? launchText = c.AppKey is { } k
                    ? FormatLaunchTime(k.StartTime, showSeconds: appNameCounts.GetValueOrDefault(c.DisplayName) > 1)
                    : null;
                string? detail = isUnavailable
                    ? string.IsNullOrEmpty(launchText)
                        ? SourceUnavailableMessage(SourceKind.App)
                        : $"{launchText}・{SourceUnavailableMessage(SourceKind.App)}"
                    : added is not null
                        ? $"{launchText}・「{added.Name}」として使用中"
                        : launchText;
                bool canSelect = added is null && !srcLimit && !isUnavailable;
                overlayCandidates[i] = c with
                {
                    IsAlreadyAdded = added is not null,
                    AddedTableName = added?.Name,
                    DetailText = detail,
                    CanSelect = canSelect,
                    DisabledReason = isUnavailable
                        ? SourceUnavailableMessage(SourceKind.App)
                        : added is not null ? $"「{added.Name}」として使用中"
                        : srcLimit ? $"音源は最大{MixFormat.MaxSources}個までです。" : null
                };
            }
            else if (c.IsVirtualMic)
            {
                bool isDuplicateId = c.DeviceId is not null && vmicIdCounts.GetValueOrDefault(c.DeviceId) > 1;
                DestinationEntry? added = destinations.FirstOrDefault(d =>
                    !(overlayKind == OverlayKind.ReselectDestination && d.Id == overlayTargetId && d.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                    d.Kind == DestinationKind.VirtualMic &&
                    string.Equals(d.Target.DeviceId, c.DeviceId, StringComparison.OrdinalIgnoreCase));
                bool isUnavailable = IsUnavailableLocked(DestinationKind.VirtualMic, c.DeviceId);
                bool canSelect = !isDuplicateId && added is null && !dstLimit && !isUnavailable;
                overlayCandidates[i] = c with
                {
                    IsAlreadyAdded = added is not null,
                    AddedTableName = added?.Name,
                    DetailText = isDuplicateId
                        ? DuplicateCatalogDeviceIdMessage
                        : isUnavailable
                            ? UnavailableMessage(DestinationKind.VirtualMic)
                            : added is not null ? $"「{added.Name}」として使用中" : null,
                    CanSelect = canSelect,
                    DisabledReason = isDuplicateId
                        ? DuplicateCatalogDeviceIdMessage
                        : isUnavailable
                            ? UnavailableMessage(DestinationKind.VirtualMic)
                            : added is not null ? $"「{added.Name}」として使用中"
                            : dstLimit ? $"送り先は最大{MixFormat.MaxOutputs}個までです。" : null
                };
            }
            else if (c.IsPlaybackDevice)
            {
                bool isDuplicateId = c.DeviceId is not null && earIdCounts.GetValueOrDefault(c.DeviceId) > 1;
                DestinationEntry? added = destinations.FirstOrDefault(d =>
                    !(overlayKind == OverlayKind.ReselectDestination && d.Id == overlayTargetId && d.RuntimeState is CaptureState.Lost or CaptureState.Failed) &&
                    d.Kind == DestinationKind.Ear &&
                    string.Equals(d.Target.DeviceId, c.DeviceId, StringComparison.OrdinalIgnoreCase));
                bool isUnavailable = IsUnavailableLocked(DestinationKind.Ear, c.DeviceId);
                bool canSelect = !isDuplicateId && added is null && !dstLimit && !isUnavailable;
                overlayCandidates[i] = c with
                {
                    IsAlreadyAdded = added is not null,
                    AddedTableName = added?.Name,
                    DetailText = isDuplicateId
                        ? DuplicateCatalogDeviceIdMessage
                        : isUnavailable
                            ? UnavailableMessage(DestinationKind.Ear)
                            : added is not null ? $"「{added.Name}」として使用中" : null,
                    CanSelect = canSelect,
                    DisabledReason = isDuplicateId
                        ? DuplicateCatalogDeviceIdMessage
                        : isUnavailable
                            ? UnavailableMessage(DestinationKind.Ear)
                            : added is not null ? $"「{added.Name}」として使用中"
                            : dstLimit ? $"送り先は最大{MixFormat.MaxOutputs}個までです。" : null
                };
            }
        }
    }

    private void MoveOverlayFocusAfterAddLocked(int previousIndex)
    {
        // Next selectable -> previous selectable -> Close button (m3-ui.md L86)
        for (int i = previousIndex + 1; i < overlayCandidates.Count; i++)
        {
            if (overlayCandidates[i].CanSelect)
            {
                focus = new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: overlayCandidates[i].CandidateKey);
                return;
            }
        }

        for (int i = previousIndex - 1; i >= 0; i--)
        {
            if (overlayCandidates[i].CanSelect)
            {
                focus = new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: overlayCandidates[i].CandidateKey);
                return;
            }
        }

        focus = new FocusTarget(FocusArea.OverlayCloseButton);
    }

    private void UpdateOverlayFocusAfterRefreshLocked(
        string? previousCandidateKey,
        IReadOnlyList<string>? previousCandidateKeys)
    {
        if (focus.Area is FocusArea.StopAllButton or FocusArea.StopSendingButton)
            return;

        if (previousCandidateKey is not null)
        {
            int idx = overlayCandidates.FindIndex(c => c.CandidateKey == previousCandidateKey);
            if (idx >= 0 && overlayCandidates[idx].CanSelect)
            {
                focus = new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: previousCandidateKey);
                return;
            }

            if (previousCandidateKeys is not null)
            {
                int prevIdx = -1;
                for (int i = 0; i < previousCandidateKeys.Count; i++)
                {
                    if (previousCandidateKeys[i] == previousCandidateKey)
                    {
                        prevIdx = i;
                        break;
                    }
                }

                if (prevIdx >= 0)
                {
                    var selectableKeys = new HashSet<string>(
                        overlayCandidates.Where(c => c.CanSelect).Select(c => c.CandidateKey));

                    for (int i = prevIdx + 1; i < previousCandidateKeys.Count; i++)
                    {
                        if (selectableKeys.Contains(previousCandidateKeys[i]))
                        {
                            focus = new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: previousCandidateKeys[i]);
                            return;
                        }
                    }

                    for (int i = prevIdx - 1; i >= 0; i--)
                    {
                        if (selectableKeys.Contains(previousCandidateKeys[i]))
                        {
                            focus = new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: previousCandidateKeys[i]);
                            return;
                        }
                    }
                }
            }
        }

        OverlayCandidateSnapshot? first = overlayCandidates.FirstOrDefault(c => c.CanSelect);
        focus = first is not null
            ? new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: first.CandidateKey)
            : new FocusTarget(FocusArea.OverlayCloseButton);
    }

    private List<FocusTarget> BuildOverlayTabRingLocked()
    {
        var ring = new List<FocusTarget>();
        if (overlayKind == OverlayKind.Settings)
        {
            ring.Add(new FocusTarget(FocusArea.OverlayAutoReduceToggle));
            ring.Add(new FocusTarget(FocusArea.OverlayThemeGroup));
            ring.Add(new FocusTarget(FocusArea.OverlayCloseButton));
        }
        else if (overlayKind != OverlayKind.None)
        {
            ring.Add(new FocusTarget(FocusArea.OverlayRefreshButton));
            foreach (OverlayCandidateSnapshot c in overlayCandidates)
            {
                if (c.CanSelect)
                    ring.Add(new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: c.CandidateKey));
            }
            ring.Add(new FocusTarget(FocusArea.OverlayCloseButton));
        }

        if (mode == AppMode.Sending)
            ring.Add(new FocusTarget(FocusArea.StopSendingButton));
        ring.Add(new FocusTarget(FocusArea.StopAllButton));
        return ring;
    }

    private void CloseOverlayLocked(bool restorePreFocus)
    {
        overlayKind = OverlayKind.None;
        overlayTargetId = null;
        overlayLoading = false;
        overlayLoadFailures = CatalogLoadFailure.None;
        overlayCandidates = [];
        overlayLastAddedId = null;
        if (restorePreFocus)
            focus = preOverlayFocus;
    }

    private void CloseOverlayForErrorLocked()
    {
        CloseOverlayLocked(restorePreFocus: false);
        focus = new FocusTarget(FocusArea.ReturnToStoppedButton);
    }

    private void StartParentChildCheckAsync()
    {
        List<(int Id, ProcessKey Key)> appSources;
        long gen;
        lock (stateLock)
        {
            if (disposed)
                return;

            relationRequestGen++;
            gen = relationRequestGen;
            appSources = sources
                .Where(s => s.Target.Kind == SourceKind.App && s.Target.AppKey.HasValue)
                .Select(s => (s.Id, s.Target.AppKey!.Value))
                .ToList();

            if (appSources.Count < 2)
            {
                foreach (SourceEntry s in sources)
                    s.HasParentChildWarning = false;
                return;
            }
        }

        Task task = Task.Run(() =>
        {
            var warned = new HashSet<int>();
            for (int i = 0; i < appSources.Count; i++)
            {
                for (int j = i + 1; j < appSources.Count; j++)
                {
                    try
                    {
                        if (sourceCatalog.GetProcessRelation(appSources[i].Key, appSources[j].Key) == ProcessRelation.Related)
                        {
                            warned.Add(appSources[i].Id);
                            warned.Add(appSources[j].Id);
                        }
                    }
                    catch
                    {
                        // Unknown -> no warning.
                    }
                }
            }

            lock (stateLock)
            {
                if (disposed || relationRequestGen != gen)
                    return;

                foreach (SourceEntry s in sources)
                    s.HasParentChildWarning = warned.Contains(s.Id);
            }
        });

        lock (stateLock)
            activeRelationTask = task;
    }

    private bool IsDuplicateSourceLocked(SourceTarget target)
    {
        if (!target.IsAssigned)
            return false;

        return target.Kind == SourceKind.Microphone
            ? sources.Any(s => s.Target.Kind == SourceKind.Microphone && string.Equals(s.Target.MicrophoneId, target.MicrophoneId, StringComparison.OrdinalIgnoreCase))
            : sources.Any(s => s.Target.Kind == SourceKind.App && s.Target.AppKey == target.AppKey);
    }

    private bool IsDuplicateDestinationLocked(DestinationTarget target)
    {
        if (target.Kind == DestinationKind.Ear)
            return destinations.Any(d => d.Kind == DestinationKind.Ear);

        return target.IsAssigned && destinations.Any(d =>
            d.Kind == DestinationKind.VirtualMic &&
            string.Equals(d.Target.DeviceId, target.DeviceId, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanListenCellLocked(int sourceId, int destId, out string? reason)
    {
        if (!CanUseEarForListeningLocked(out reason))
            return false;

        SourceEntry? src = sources.FirstOrDefault(s => s.Id == sourceId);
        if (src is null || !src.Target.IsAssigned || src.RuntimeState is CaptureState.Lost or CaptureState.Failed)
        {
            reason = "音源が選ばれていないか、失われています。";
            return false;
        }

        DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
        if (dest is null)
        {
            reason = "送り先が見つかりません。";
            return false;
        }

        reason = null;
        return true;
    }

    private bool CanListenDestinationLocked(int destId, out string? reason)
    {
        if (!CanUseEarForListeningLocked(out reason))
            return false;

        DestinationEntry? dest = destinations.FirstOrDefault(d => d.Id == destId);
        if (dest is null || dest.Kind == DestinationKind.Ear)
        {
            reason = "この送り先ではリスニングを使えません。";
            return false;
        }

        if (dest.RuntimeState is CaptureState.Lost or CaptureState.Failed)
        {
            reason = "送り先が失われています。";
            return false;
        }

        reason = null;
        return true;
    }

    private bool CanUseEarForListeningLocked(out string? reason)
    {
        if (mode == AppMode.Preview)
        {
            reason = "聴くには［モニター出力で確認］を押してください";
            return false;
        }

        if (mode is AppMode.Stopped or AppMode.Error)
        {
            reason = "停止中はリスニングを使えません。";
            return false;
        }

        DestinationEntry? ear = destinations.FirstOrDefault(d => d.Kind == DestinationKind.Ear);
        if (ear is null || !ear.Target.IsAssigned || ear.RuntimeState is CaptureState.Lost or CaptureState.Failed)
        {
            reason = "先に「モニター出力」の機器を選んでください。";
            return false;
        }

        reason = null;
        return true;
    }

    private AppSnapshot BuildSnapshotLocked()
    {
        string statusText = isStopping
            ? "停止しています"
            : isStoppingSend
                ? "送信を停止しています"
                : isStarting
                    ? (mode == AppMode.Preview ? "入力メーターを開始しています" : "開始しています")
                    : mode switch
                    {
                        AppMode.Stopped => "停止中",
                        AppMode.Preview => "入力メーター動作中",
                        AppMode.Checking => "確認中（相手へは送っていません）",
                        AppMode.Sending => "送信中",
                        AppMode.Error => "エラー",
                        _ => "停止中"
                    };

        Dictionary<string, int> appNameCounts = sources
            .Where(s => s.Target.Kind == SourceKind.App && !string.IsNullOrEmpty(s.Target.AppExeName))
            .GroupBy(s => s.Target.AppExeName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var sourceSnaps = new List<SourceSnapshot>(sources.Count);
        foreach (SourceEntry s in sources)
        {
            string? rowStatus = BuildSourceStatusText(s);
            bool needsReselect = !s.Target.IsAssigned || s.RuntimeState is CaptureState.Lost or CaptureState.Failed;
            bool registeredCapture = runtimeCaptures.TryGetValue(s.Id, out RuntimeCapture? capRt) &&
                capRt.InstanceVersion == s.InstanceVersion;
            MeterSnapshot meter = mode is AppMode.Stopped or AppMode.Error ||
                needsReselect ||
                !registeredCapture ||
                s.RuntimeState != CaptureState.Running
                ? MeterSnapshot.Empty
                : sourceMeters.GetValueOrDefault(s.Id)?.Snapshot ?? MeterSnapshot.Empty;

            string? launchText = s.Target.Kind == SourceKind.App && s.Target.AppKey is { } key &&
                s.Target.AppExeName is not null && appNameCounts.GetValueOrDefault(s.Target.AppExeName) > 1
                ? FormatLaunchTime(key.StartTime, showSeconds: true)
                : null;

            sourceSnaps.Add(new SourceSnapshot(
                s.Id,
                s.Name,
                s.Target.Kind,
                s.Target,
                s.RowMuted,
                s.RuntimeState,
                s.ErrorCode,
                rowStatus,
                meter,
                s.HasParentChildWarning,
                needsReselect,
                launchText));
        }

        var destSnaps = new List<DestinationSnapshot>(destinations.Count);
        bool anyPlaceholder = false;
        foreach (DestinationEntry d in destinations)
        {
            if (d.Target.IsPlaceholder)
                anyPlaceholder = true;

            string? colStatus = BuildDestStatusText(d);
            bool needsReselect = !d.Target.IsAssigned || d.RuntimeState is CaptureState.Lost or CaptureState.Failed;
            bool registered = runtimeOutputs.TryGetValue(d.Id, out RuntimeOutput? rt) && rt.EngineOutputId.HasValue;
            MeterSnapshot meter = mode is AppMode.Stopped or AppMode.Preview or AppMode.Error || needsReselect || !registered
                ? MeterSnapshot.Empty
                : destMeters.GetValueOrDefault(d.Id)?.Snapshot ?? MeterSnapshot.Empty;

            string? listenReason = null;
            bool canListen = d.Kind != DestinationKind.Ear && CanListenDestinationLocked(d.Id, out listenReason);
            if (d.Kind == DestinationKind.Ear)
                listenReason = null;

            destSnaps.Add(new DestinationSnapshot(
                d.Id,
                d.Name,
                d.Kind,
                d.Target,
                d.ColumnMuted,
                d.TargetAppSourceId,
                d.RuntimeState,
                d.ErrorCode,
                colStatus,
                meter,
                d.Target.IsPlaceholder,
                needsReselect,
                canListen,
                d.Kind == DestinationKind.Ear ? null : (canListen ? null : listenReason),
                d.RuntimeState == CaptureState.Starting ? d.WaitReason : OutputWaitReason.None,
                d.ReceiverEnded,
                CanRewaitLocked(d)));
        }

        var cellSnaps = new Dictionary<(int, int), CellSnapshot>(cells.Count);
        foreach (SourceEntry s in sources)
        {
            foreach (DestinationEntry d in destinations)
            {
                CellSettings cs = cells[(s.Id, d.Id)];
                bool effMuted = cs.Muted || s.RowMuted || d.ColumnMuted;
                string? extMute = (s.RowMuted, d.ColumnMuted) switch
                {
                    (true, true) => "行と列でミュート中",
                    (true, false) => "行でミュート中",
                    (false, true) => "列でミュート中",
                    _ => null
                };

                bool isListeningCell = listening.Kind == ListeningKind.Cell &&
                    listening.SourceId == s.Id &&
                    listening.DestinationId == d.Id;
                bool selfLoopback = d.TargetAppSourceId == s.Id && !cs.Muted;
                bool canListen = CanListenCellLocked(s.Id, d.Id, out string? listenReason);

                cellSnaps[(s.Id, d.Id)] = new CellSnapshot(
                    s.Id,
                    d.Id,
                    cs.VolumePercent,
                    cs.Muted,
                    cs.Locked,
                    s.RowMuted,
                    d.ColumnMuted,
                    effMuted,
                    extMute,
                    isListeningCell,
                    selfLoopback,
                    canListen,
                    canListen ? null : listenReason);
            }
        }

        string? listeningText = null;
        if (listening.Kind == ListeningKind.Cell)
        {
            SourceEntry? s = sources.FirstOrDefault(x => x.Id == listening.SourceId);
            DestinationEntry? d = destinations.FirstOrDefault(x => x.Id == listening.DestinationId);
            if (s is not null && d is not null)
                listeningText = $"{s.Name}だけを、{d.Name}の音量で聴いています。";
        }
        else if (listening.Kind == ListeningKind.Destination)
        {
            DestinationEntry? d = destinations.FirstOrDefault(x => x.Id == listening.DestinationId);
            if (d is not null)
                listeningText = $"{d.Name}届く音を聴いています。";
        }

        bool overlayOpen = IsAnyOverlayOpenLocked;
        bool canAddSource = !overlayOpen && mode != AppMode.Error && sources.Count < MixFormat.MaxSources;
        string? addSrcReason = sources.Count >= MixFormat.MaxSources ? $"音源は最大{MixFormat.MaxSources}個までです。" : null;
        bool canAddDest = !overlayOpen && mode != AppMode.Error && destinations.Count < MixFormat.MaxOutputs;
        string? addDstReason = destinations.Count >= MixFormat.MaxOutputs ? $"送り先は最大{MixFormat.MaxOutputs}個までです。" : null;

        bool canUndo = undoRecord is not null &&
            (undoRecord.IsSource
                ? sources.Count < MixFormat.MaxSources && !IsDuplicateSourceLocked(undoRecord.Source!.Target)
                : destinations.Count < MixFormat.MaxOutputs && !IsDuplicateDestinationLocked(undoRecord.Destination!.Target));

        bool supportsApps = sourceCatalog.SupportsApps;
        string? limitMsg = overlayKind == OverlayKind.AddSource && sources.Count >= MixFormat.MaxSources
            ? $"音源は最大{MixFormat.MaxSources}個までです。"
            : overlayKind == OverlayKind.AddDestination && destinations.Count >= MixFormat.MaxOutputs
                ? $"送り先は最大{MixFormat.MaxOutputs}個までです。"
                : null;

        string? loadErrorMsg = overlayLoadFailures != CatalogLoadFailure.None
            ? "一覧を取得できませんでした。更新してください"
            : null;

        var overlaySnap = overlayKind == OverlayKind.None
            ? OverlaySnapshot.Closed
            : new OverlaySnapshot(
                overlayKind,
                overlayTargetId,
                overlayLoading,
                supportsApps,
                supportsApps ? null : AppsUnsupportedMessage,
                limitMsg,
                [.. overlayCandidates],
                overlayLoadFailures,
                loadErrorMsg);

        return new AppSnapshot(
            mode,
            isStarting,
            isStopping,
            isStoppingSend,
            statusText,
            errorMessage,
            errorCode,
            needsAudioCheckWarning,
            autoReduce,
            anyPlaceholder,
            anyPlaceholder ? "仮の送り先を使用中（相手へもモニター出力へも実際には音が出ません）" : null,
            sourceSnaps,
            destSnaps,
            cellSnaps,
            listening,
            listeningText,
            headphoneWarningPending,
            canUndo,
            canUndo ? undoRecord?.Description : null,
            canAddSource,
            addSrcReason,
            canAddDest,
            addDstReason,
            CanStartCheck: CanStartByPowerLocked && !overlayOpen && !previewStopActive && mode is AppMode.Stopped or AppMode.Preview,
            CanStartSend: CanStartByPowerLocked && !overlayOpen && !previewStopActive && mode is AppMode.Stopped or AppMode.Preview or AppMode.Checking,
            CanStopSend: mode == AppMode.Sending,
            CanStopAll: mode != AppMode.Error,
            CanReturnToStopped: mode == AppMode.Error && !isStopping,
            CanUsePresetControls: !overlayOpen && mode != AppMode.Error,
            CanOpenSettings: !overlayOpen && mode != AppMode.Error,
            presetName,
            [.. presetNames],
            BuildNoticeLocked(destSnaps),
            overlaySnap,
            focus,
            CanStartPreview: CanStartPreviewLocked,
            HasUnconfirmedInputs: HasUnconfirmedInputsLocked,
            // 電源通知の登録失敗を表示している間、背後の通知更新で同じ失敗を再読しない。
            NoticeVersion: powerNotificationBlocked && powerNotificationError is not null ? 0 : noticeVersion,
            IsRecording: ActiveRecordingLocked is { Cancelled: false },
            IsStoppingRecording: ActiveRecordingLocked is { Cancelled: true },
            CanStartRecording: CanStartRecordingLocked,
            CanStopRecording: ActiveRecordingLocked is { Cancelled: false },
            RecordingDirectory: recordingDirectory);
    }

    private string? BuildNoticeLocked(List<DestinationSnapshot> columns)
    {
        if (powerNotificationBlocked)
            return powerNotificationError ?? NoticeTextLocked();
        for (int i = 0; i < columns.Count; i++)
        {
            var d = columns[i];
            if (d.ReceiverEnded && !endedAtNotice.Contains((d.Id, destinations[i].InstanceVersion)))
                return d.ReceiverEndedNotice;
        }
        // 再接続後の機器喪失や失敗を、受付時の案内で隠さない。
        if (notice is null && mode == AppMode.Sending && rewaitingDestinationId is int id &&
            columns.FirstOrDefault(d => d.Id == id) is { RuntimeState: CaptureState.Stopped or CaptureState.Starting } waiting)
            return $"{waiting.Name}：再接続待ちを受け付けました";
        return NoticeTextLocked();
    }

    private string? BuildSourceStatusText(SourceEntry s)
    {
        if (IsSourceUnconfirmedLocked(s.Target))
            return SourceUnavailableMessage(s.Target.Kind);

        if (!s.Target.IsAssigned)
            return s.Target.Kind == SourceKind.App ? "アプリを選んでください" : "機器を選んでください";

        return s.RuntimeState switch
        {
            CaptureState.Lost => s.Target.Kind == SourceKind.App ? "終了しました" : "機器がありません",
            CaptureState.Failed => s.ErrorCode == unchecked((int)0x80070005)
                ? (s.Target.Kind == SourceKind.Microphone
                    ? "マイクの使用許可を確認してから選び直してください"
                    : "アプリの音を取得できません。選び直してください")
                : "取得できません。選び直してください",
            CaptureState.Starting => "開始しています",
            CaptureState.Stopped => "未取得",
            _ => null
        };
    }

    private string? BuildDestStatusText(DestinationEntry d)
    {
        string? devId = d.Target.DeviceId ?? d.Target.SavedDeviceId;
        if (IsUnconfirmedLocked(d.Kind, devId) ||
            (d.RuntimeState == CaptureState.Failed && IsUnavailableLocked(d.Kind, devId)))
            return UnavailableMessage(d.Kind);
        if (!d.Target.IsAssigned)
            return "機器を選んでください";

        return d.RuntimeState switch
        {
            CaptureState.Starting => d.WaitReason == OutputWaitReason.WaitingForCapture
                ? "受け手で仮想マイクを選んでください"
                : "開始しています",
            CaptureState.Lost => d.ReceiverEnded ? "受け手の録音が終了しました" : "機器がありません",
            CaptureState.Failed => d.Kind == DestinationKind.VirtualMic
                ? d.ErrorCode switch
                {
                    unchecked((int)0x8007051A) => "仮想マイクのバージョンが対応していません",
                    unchecked((int)0x8007000D) => "仮想マイクの応答が正しくありません",
                    unchecked((int)0x80070020) => "仮想マイクは他のアプリが使用中です",
                    unchecked((int)0x80070005) => "仮想マイクへのアクセスが拒否されました",
                    unchecked((int)0x80070032) => "仮想マイクの形式が対応していません",
                    _ => "出力できません"
                }
                : "出力できません",
            _ => null
        };
    }

    private static string FormatLaunchTime(long fileTime, bool showSeconds)
    {
        try
        {
            DateTime dt = DateTime.FromFileTime(fileTime);
            return showSeconds ? $"{dt:HH:mm:ss}に起動" : $"{dt:HH:mm}に起動";
        }
        catch (ArgumentOutOfRangeException)
        {
            return $"起動時刻 {fileTime}";
        }
    }
}
