using HwSoundMix.Capture;

namespace HwSoundMix.App.Core;

public enum AppMode
{
    Stopped,
    Preview,
    Checking,
    Sending,
    Error
}

public enum SourceKind
{
    Microphone,
    App
}

public enum DestinationKind
{
    VirtualMic,
    Ear
}

public enum OutputWaitReason
{
    None,
    Preparing,
    WaitingForCapture
}

public enum ListeningKind
{
    None,
    Cell,
    Destination
}

public readonly record struct ListeningTarget(ListeningKind Kind, int SourceId, int DestinationId)
{
    public static ListeningTarget None => new(ListeningKind.None, 0, 0);
}

public enum FocusArea
{
    AddSourceButton,
    AddDestinationButton,
    SourceHeader,
    DestinationHeader,
    Cell,
    OverlayCandidate,
    OverlayRefreshButton,
    OverlayCloseButton,
    OverlayAutoReduceToggle,
    OverlayThemeGroup,
    StopSendingButton,
    StopAllButton,
    ReturnToStoppedButton
}

public readonly record struct FocusTarget(FocusArea Area, int PrimaryId = 0, int SecondaryId = 0, string? CandidateKey = null);

public enum OverlayKind
{
    None,
    AddSource,
    ReselectSource,
    AddDestination,
    ReselectDestination,
    Settings
}

public enum ArrowDirection
{
    Up,
    Down,
    Left,
    Right
}

[Flags]
public enum CatalogLoadFailure
{
    None = 0,
    Microphones = 1,
    Apps = 2,
    VirtualMics = 4,
    PlaybackDevices = 8
}

public sealed record OutputDeviceInfo(string Id, string Name, DestinationKind Kind, bool IsPlaceholder);

public sealed record SourceTarget(
    SourceKind Kind,
    string? MicrophoneId,
    ProcessKey? AppKey,
    string? AppExeName,
    string? SavedMicrophoneId = null)
{
    public bool IsAssigned => Kind == SourceKind.Microphone
        ? !string.IsNullOrWhiteSpace(MicrophoneId)
        : AppKey is { ProcessId: > 0 };

    public static SourceTarget ForMicrophone(string id) =>
        new(SourceKind.Microphone, id, null, null, null);

    public static SourceTarget ForApp(ProcessKey key, string exeName) =>
        new(SourceKind.App, null, key, exeName, null);

    public static SourceTarget UnassignedMicrophone(string? expectedId) =>
        new(SourceKind.Microphone, null, null, null, expectedId);

    public static SourceTarget UnassignedApp(string? exeName) =>
        new(SourceKind.App, null, null, exeName, null);
}

public sealed record DestinationTarget(
    DestinationKind Kind,
    string? DeviceId,
    bool IsPlaceholder,
    string? SavedDeviceId = null,
    string? DeviceName = null)
{
    // Catalog labels are presentation data, not part of the connection identity.
    public bool Equals(DestinationTarget? other) =>
        other is not null && Kind == other.Kind && DeviceId == other.DeviceId &&
        IsPlaceholder == other.IsPlaceholder && SavedDeviceId == other.SavedDeviceId;

    public override int GetHashCode() => HashCode.Combine(Kind, DeviceId, IsPlaceholder, SavedDeviceId);

    public bool IsAssigned => !string.IsNullOrWhiteSpace(DeviceId);

    public static DestinationTarget Unassigned(DestinationKind kind, string? expectedDeviceId) =>
        new(kind, null, false, expectedDeviceId);
}

public readonly record struct CellSettings(int VolumePercent, bool Muted, bool Locked)
{
    public static CellSettings Default => new(100, true, false);
}

public sealed record MeterSnapshot(
    float BarDb,
    string DisplayDb,
    bool IsAutoReducing,
    bool IsClipping)
{
    public static MeterSnapshot Empty => new(-60f, string.Empty, false, false);
}

public sealed record SourceSnapshot(
    int Id,
    string Name,
    SourceKind Kind,
    SourceTarget Target,
    bool RowMuted,
    CaptureState RuntimeState,
    int ErrorCode,
    string? StatusText,
    MeterSnapshot Meter,
    bool HasParentChildWarning,
    bool NeedsReselect,
    string? LaunchTimeText);

public sealed record DestinationSnapshot(
    int Id,
    string Name,
    DestinationKind Kind,
    DestinationTarget Target,
    bool ColumnMuted,
    int? TargetAppSourceId,
    CaptureState RuntimeState,
    int ErrorCode,
    string? StatusText,
    MeterSnapshot Meter,
    bool IsPlaceholder,
    bool NeedsReselect,
    bool CanListen,
    string? ListenDisabledReason,
    OutputWaitReason WaitReason = OutputWaitReason.None,
    bool ReceiverEnded = false,
    bool CanRewait = false)
{
    public string? ReceiverEndedNotice => !ReceiverEnded ? null : CanRewait
        ? $"{Name}：{StatusText}。続けるには［再接続待ち］を押してください"
        : $"{Name}：{StatusText}。続けるには［再接続待ち］が使えるようになってから押してください";
}

public sealed record CellSnapshot(
    int SourceId,
    int DestinationId,
    int VolumePercent,
    bool CellMuted,
    bool Locked,
    bool IsRowMuted,
    bool IsColumnMuted,
    bool EffectivelyMuted,
    string? ExternalMuteReason,
    bool IsListening,
    bool HasSelfLoopbackWarning,
    bool CanListen,
    string? ListenDisabledReason);

public sealed record OverlayCandidateSnapshot(
    string CandidateKey,
    string DisplayName,
    string? DetailText,
    bool IsMicrophone,
    bool IsApp,
    bool IsVirtualMic,
    bool IsPlaybackDevice,
    bool IsPlaceholder,
    string? DeviceId,
    ProcessKey? AppKey,
    string? AppExeName,
    bool IsAlreadyAdded,
    string? AddedTableName,
    bool CanSelect,
    string? DisabledReason);

public sealed record OverlaySnapshot(
    OverlayKind Kind,
    int? TargetId,
    bool IsLoading,
    bool AppsSupported,
    string? AppsUnsupportedMessage,
    string? LimitMessage,
    IReadOnlyList<OverlayCandidateSnapshot> Candidates,
    CatalogLoadFailure LoadFailures = CatalogLoadFailure.None,
    string? LoadErrorMessage = null)
{
    public bool IsOpen => Kind != OverlayKind.None;

    public static OverlaySnapshot Closed => new(
        OverlayKind.None,
        null,
        false,
        true,
        null,
        null,
        [],
        CatalogLoadFailure.None,
        null);
}

public sealed record AppSnapshot(
    AppMode Mode,
    bool IsStarting,
    bool IsStopping,
    bool IsStoppingSend,
    string StatusText,
    string? ErrorMessage,
    int? ErrorCode,
    bool NeedsAudioCheckWarning,
    bool AutoReduce,
    bool UsingPlaceholderOutputs,
    string? PlaceholderNotice,
    IReadOnlyList<SourceSnapshot> Sources,
    IReadOnlyList<DestinationSnapshot> Destinations,
    IReadOnlyDictionary<(int SourceId, int DestinationId), CellSnapshot> Cells,
    ListeningTarget Listening,
    string? ListeningText,
    bool HeadphoneWarningPending,
    bool CanUndo,
    string? UndoText,
    bool CanAddSource,
    string? AddSourceDisabledReason,
    bool CanAddDestination,
    string? AddDestinationDisabledReason,
    bool CanStartCheck,
    bool CanStartSend,
    bool CanStopSend,
    bool CanStopAll,
    bool CanReturnToStopped,
    bool CanUsePresetControls,
    bool CanOpenSettings,
    string? PresetName,
    IReadOnlyList<string> PresetNames,
    string? Notice,
    OverlaySnapshot Overlay,
    FocusTarget Focus,
    bool CanStartPreview = false,
    bool HasUnconfirmedInputs = false,
    long NoticeVersion = 0,
    bool IsRecording = false,
    bool IsStoppingRecording = false,
    bool CanStartRecording = false,
    bool CanStopRecording = false,
    string? RecordingDirectory = null);

public readonly record struct ActionResult(bool Succeeded, string? Message = null, int? ExistingId = null);
