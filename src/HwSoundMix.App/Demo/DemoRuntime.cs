using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using HwSoundMix.App.Core;
using HwSoundMix.Capture;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Demo;

/// <summary>
/// Completely device-free demo backend activated ONLY via --demo (or tests/screenshot tools).
/// Never opens real microphones, never plays audio, and stores presets in a temp folder.
/// </summary>
internal sealed class DemoRuntime : IDisposable
{
    public const string DemoBannerText = "見本モード（マイクもアプリも使っていません）";

    private readonly string tempRootDir;
    private readonly DemoCaptureFactory captureFactory;
    private readonly DemoOutputFactory outputFactory;
    private readonly DemoSourceCatalog sourceCatalog;
    private readonly DemoDestinationCatalog destinationCatalog;
    private readonly LocalFilePresetStore presetStore;
    private readonly LocalFileAppSettingsStore settingsStore;

    public AppController Controller { get; }
    public DemoCaptureFactory Captures => captureFactory;
    public DemoOutputFactory Outputs => outputFactory;
    public DemoSourceCatalog SourceCatalog => sourceCatalog;
    public DemoDestinationCatalog DestinationCatalog => destinationCatalog;
    public IAppSettingsStore SettingsStore => settingsStore;
    public IFolderPicker FolderPicker { get; }
    public string TempRootDirForTests => tempRootDir;

    public DemoRuntime(bool populateMockLayout = true, bool autoFeedAudio = true)
    {
        tempRootDir = Path.Combine(Path.GetTempPath(), "HwSoundMix-demo", Guid.NewGuid().ToString("N"));
        captureFactory = new DemoCaptureFactory(autoFeedAudio);
        outputFactory = new DemoOutputFactory();
        sourceCatalog = new DemoSourceCatalog();
        destinationCatalog = new DemoDestinationCatalog();
        presetStore = new LocalFilePresetStore(Path.Combine(tempRootDir, "presets"));
        settingsStore = new LocalFileAppSettingsStore(Path.Combine(tempRootDir, "settings.json"));

        FolderPicker = new DemoFolderPicker(Path.Combine(tempRootDir, "recordings"));

        Controller = new AppController(
            captureFactory,
            outputFactory,
            sourceCatalog,
            destinationCatalog,
            presetStore);

        if (populateMockLayout)
            PopulateMockScenario();
    }

    private void PopulateMockScenario()
    {
        // Matches light.png layout, staying strictly in Stopped mode on startup (per m3-ui.md).
        int micId = Controller.AddMicrophoneSource(new Microphone("demo-mic-1", "自分のマイク")).ExistingId!.Value;
        int appAId = Controller.AddAppSource(new PlayingApp(DemoSourceCatalog.CallAKey, "CallAppA.exe")).ExistingId!.Value;
        int appBId = Controller.AddAppSource(new PlayingApp(DemoSourceCatalog.CallBKey, "CallAppB.exe")).ExistingId!.Value;
        int appCId = Controller.AddAppSource(new PlayingApp(DemoSourceCatalog.CallCKey, "CallAppC.exe")).ExistingId!.Value;
        int gameId = Controller.AddAppSource(new PlayingApp(DemoSourceCatalog.GameKey, "Game.exe")).ExistingId!.Value;
        int bgmId = Controller.AddAppSource(new PlayingApp(DemoSourceCatalog.BgmKey, "MusicPlayer.exe")).ExistingId!.Value;

        Controller.RenameSource(appAId, "通話Aの声");
        Controller.RenameSource(appBId, "通話Bの声");
        Controller.RenameSource(appCId, "通話Cの声");
        Controller.RenameSource(gameId, "ゲーム音");
        Controller.RenameSource(bgmId, "BGM");

        int vAId = Controller.AddDestination(new OutputDeviceInfo("demo-vmic-a", "通話Aへ", DestinationKind.VirtualMic, IsPlaceholder: true)).ExistingId!.Value;
        int vBId = Controller.AddDestination(new OutputDeviceInfo("demo-vmic-b", "通話Bへ", DestinationKind.VirtualMic, IsPlaceholder: true)).ExistingId!.Value;
        int vCId = Controller.AddDestination(new OutputDeviceInfo("demo-vmic-c", "通話Cへ", DestinationKind.VirtualMic, IsPlaceholder: true)).ExistingId!.Value;
        int earId = Controller.AddDestination(new OutputDeviceInfo("demo-ear-1", "ヘッドホン（見本）", DestinationKind.Ear, IsPlaceholder: true)).ExistingId!.Value;

        Controller.SetDestinationTargetApp(vAId, appAId);
        Controller.SetDestinationTargetApp(vBId, appBId);
        Controller.SetDestinationTargetApp(vCId, appCId);

        // Configure routes matching light.png (still Stopped until user clicks StartSend / StartCheck!)
        // Own Mic -> Call A/B/C unmuted (Call A locked), Ear muted
        Controller.SetCellMute(micId, vAId, false);
        Controller.ToggleCellLock(micId, vAId);
        Controller.SetCellMute(micId, vBId, false);
        Controller.SetCellMute(micId, vCId, false);

        // Call A voice -> Call B, Call C, Ear unmuted (Call A muted to avoid loopback)
        Controller.SetCellMute(appAId, vBId, false);
        Controller.SetCellMute(appAId, vCId, false);
        Controller.SetCellMute(appAId, earId, false);

        // Call B voice -> Call A, Call C, Ear unmuted
        Controller.SetCellMute(appBId, vAId, false);
        Controller.SetCellMute(appBId, vCId, false);
        Controller.SetCellMute(appBId, earId, false);

        // Call C voice -> Call A, Call B, Ear unmuted
        Controller.SetCellMute(appCId, vAId, false);
        Controller.SetCellMute(appCId, vBId, false);
        Controller.SetCellMute(appCId, earId, false);

        // Game -> 60% to calls, 80% to Ear
        Controller.SetCellVolume(gameId, vAId, 60);
        Controller.SetCellMute(gameId, vAId, false);
        Controller.SetCellVolume(gameId, vBId, 60);
        Controller.SetCellMute(gameId, vBId, false);
        Controller.SetCellVolume(gameId, vCId, 60);
        Controller.SetCellMute(gameId, vCId, false);
        Controller.SetCellVolume(gameId, earId, 80);
        Controller.SetCellMute(gameId, earId, false);

        // BGM -> row muted, cells unmuted so "行でミュート中" is clearly demonstrated
        Controller.SetCellMute(bgmId, vAId, false);
        Controller.SetCellMute(bgmId, vBId, false);
        Controller.SetCellMute(bgmId, vCId, false);
        Controller.SetCellMute(bgmId, earId, false);
        Controller.SetRowMute(bgmId, true);

        // Seed preset name "座談会" in temp preset store
        Controller.SavePresetAsync("座談会").Wait(TimeSpan.FromSeconds(5));
        Controller.SetFocus(new FocusTarget(FocusArea.Cell, appBId, vAId));
    }

    public void Dispose()
    {
        Controller.Dispose();
        try
        {
            if (Directory.Exists(tempRootDir))
                Directory.Delete(tempRootDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }
}

// 見本の録音は、終了時に消える一時フォルダへ書く。利用者のフォルダは開かない。
internal sealed class DemoFolderPicker(string folder) : IFolderPicker
{
    public string? PickFolder(Window owner, string? initialDirectory) => Directory.CreateDirectory(folder).FullName;
}

internal sealed class DemoCaptureHandle : ICaptureHandle
{
    private readonly Lock gate = new();
    private readonly float baseAmplitude;
    private readonly float frequencyHz;
    private readonly bool autoFeedAudio;
    private CaptureState state = CaptureState.Stopped;
    private int errorCode;
    private int session;
    private Timer? feedTimer;
    private int blockCounter;
    private bool disposed;

    public string Tag { get; }
    public AudioQueue Queue { get; } = new();

    public DemoCaptureHandle(string tag, float baseAmplitude, float frequencyHz, bool autoFeedAudio)
    {
        Tag = tag;
        this.baseAmplitude = baseAmplitude;
        this.frequencyHz = frequencyHz;
        this.autoFeedAudio = autoFeedAudio;
    }

    public CaptureStatus Status
    {
        get
        {
            lock (gate)
                return new CaptureStatus(state, errorCode, 0, 0);
        }
    }

    public void Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            session = Queue.Start();
            state = CaptureState.Running;
            errorCode = 0;

            if (autoFeedAudio)
            {
                feedTimer?.Dispose();
                feedTimer = new Timer(_ => FeedOneBlock(), null, 0, 10);
            }
        }
    }

    public void Stop()
    {
        Timer? timerToDispose;
        lock (gate)
        {
            timerToDispose = feedTimer;
            feedTimer = null;
            Queue.Stop();
            if (state is CaptureState.Starting or CaptureState.Running)
                state = CaptureState.Stopped;
        }
        timerToDispose?.Dispose();
    }

    public void SimulateLost()
    {
        Timer? timerToDispose;
        lock (gate)
        {
            timerToDispose = feedTimer;
            feedTimer = null;
            Queue.Stop();
            state = CaptureState.Lost;
            errorCode = unchecked((int)0x88890004);
        }
        timerToDispose?.Dispose();
    }

    public void WriteBlock(float amplitude)
    {
        int s;
        lock (gate)
        {
            if (state != CaptureState.Running)
                return;
            s = session;
        }

        var buf = new float[MixFormat.BlockFrames];
        int blockIdx = Interlocked.Increment(ref blockCounter);
        for (int n = 0; n < buf.Length; n++)
        {
            int frame = blockIdx * MixFormat.BlockFrames + n;
            buf[n] = amplitude * MathF.Sin(2f * MathF.PI * frequencyHz * frame / MixFormat.SampleRate);
        }
        Queue.Write(s, buf);
    }

    private void FeedOneBlock()
    {
        if (baseAmplitude <= 0f)
            return;
        double t = Interlocked.Increment(ref blockCounter) * 0.01;
        float mod = 0.65f + 0.35f * MathF.Sin((float)(t * 2.3));
        WriteBlock(baseAmplitude * mod);
    }

    public void Dispose()
    {
        Timer? timerToDispose;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            timerToDispose = feedTimer;
            feedTimer = null;
            Queue.Stop();
            state = CaptureState.Stopped;
        }
        timerToDispose?.Dispose();
    }
}

internal sealed class DemoCaptureFactory(bool autoFeedAudio) : ICaptureFactory
{
    public ConcurrentQueue<DemoCaptureHandle> Created { get; } = new();

    public ICaptureHandle CreateForMicrophone(string deviceId)
    {
        float amp = deviceId == "demo-mic-1" ? 0.14f : 0.08f;
        var h = new DemoCaptureHandle($"mic:{deviceId}", amp, 440f, autoFeedAudio);
        Created.Enqueue(h);
        return h;
    }

    public ICaptureHandle CreateForApp(ProcessKey appKey)
    {
        (float amp, float freq) = appKey.ProcessId switch
        {
            1002 => (0.06f, 520f),  // Call B voice (~-24..-31 dB)
            1004 => (0.04f, 660f),  // Game
            1005 => (0.05f, 330f),  // BGM
            _ => (0.0f, 440f)
        };
        var h = new DemoCaptureHandle($"app:{appKey.ProcessId}:{appKey.StartTime}", amp, freq, autoFeedAudio);
        Created.Enqueue(h);
        return h;
    }

    public DemoCaptureHandle? LatestFor(string tag) => Created.LastOrDefault(h => h.Tag == tag);
}

internal sealed class DemoOutputHandle(string deviceId, DestinationKind kind) : IOutputHandle
{
    private readonly Lock gate = new();
    private CaptureState state = CaptureState.Stopped;
    private bool disposed;
    private Timer? drainTimer;
    private readonly float[] scratch = new float[MixFormat.BlockFrames];

    public string DeviceId { get; } = deviceId;
    public DestinationKind Kind { get; } = kind;
    public AudioQueue Queue { get; } = new();
    public bool IsPlaceholder => true;

    public CaptureStatus Status
    {
        get
        {
            lock (gate)
                return new CaptureStatus(state, 0, 0, 0);
        }
    }

    public void Start(ITransferPermit permit)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            state = CaptureState.Running;
            drainTimer?.Dispose();
            drainTimer = new Timer(_ =>
            {
                Queue.Read(scratch);
                if (!permit.TryBegin()) return;
                try { scratch.AsSpan().Clear(); } // Demo consumes the block without a device.
                finally { permit.End(); }
            }, null, 10, 10);
        }
    }

    private static void DrainCallbacks(Timer? timer)
    {
        if (timer is null) return;
        using var done = new ManualResetEvent(false);
        if (timer.Dispose(done)) done.WaitOne();
    }

    public StopResult Stop()
    {
        Timer? t;
        lock (gate)
        {
            t = drainTimer;
            drainTimer = null;
            if (state is CaptureState.Starting or CaptureState.Running)
                state = CaptureState.Stopped;
        }
        DrainCallbacks(t);
        return StopResult.Success;
    }

    public void SimulateLost()
    {
        Timer? t;
        lock (gate)
        {
            t = drainTimer;
            drainTimer = null;
            state = CaptureState.Lost;
        }
        DrainCallbacks(t);
    }

    public void Dispose()
    {
        Timer? t;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            t = drainTimer;
            drainTimer = null;
            state = CaptureState.Stopped;
        }
        DrainCallbacks(t);
    }
}

internal sealed class DemoOutputFactory : IOutputFactory
{
    public ConcurrentQueue<DemoOutputHandle> Created { get; } = new();

    public IOutputHandle CreateVirtualMic(string deviceId)
    {
        var h = new DemoOutputHandle(deviceId, DestinationKind.VirtualMic);
        Created.Enqueue(h);
        return h;
    }

    public IOutputHandle CreateEar(string deviceId)
    {
        var h = new DemoOutputHandle(deviceId, DestinationKind.Ear);
        Created.Enqueue(h);
        return h;
    }

    public DemoOutputHandle? LatestFor(string deviceId) => Created.LastOrDefault(h => h.DeviceId == deviceId);
}

internal sealed class DemoSourceCatalog : ISourceCatalog
{
    private static readonly long BaseTime = new DateTime(2026, 12, 28, 21, 58, 0, DateTimeKind.Local).ToFileTime();
    public static readonly ProcessKey CallAKey = new(1001, BaseTime);
    public static readonly ProcessKey CallBKey = new(1002, BaseTime + TimeSpan.FromMinutes(5).Ticks);
    public static readonly ProcessKey CallCKey = new(1003, BaseTime + TimeSpan.FromMinutes(18).Ticks);
    public static readonly ProcessKey GameKey = new(1004, BaseTime + TimeSpan.FromMinutes(22).Ticks);
    public static readonly ProcessKey BgmKey = new(1005, BaseTime + TimeSpan.FromMinutes(25).Ticks);
    public static readonly ProcessKey ExtraCallKey = new(1006, BaseTime + TimeSpan.FromMinutes(33).Ticks);
    public static readonly ProcessKey BrowserKey = new(1007, BaseTime - TimeSpan.FromMinutes(113).Ticks);

    public bool SupportsApps { get; set; } = true;
    public Func<ProcessKey, ProcessKey, ProcessRelation>? ProcessRelationOverride { get; set; }

    public IReadOnlyList<Microphone> GetMicrophones() =>
    [
        new Microphone("demo-mic-1", "ヘッドセットのマイク"),
        new Microphone("demo-mic-2", "Webカメラのマイク")
    ];

    public IReadOnlyList<PlayingApp> GetApps()
    {
        if (!SupportsApps)
            throw new PlatformNotSupportedException();

        return
        [
            new PlayingApp(CallAKey, "CallAppA.exe"),
            new PlayingApp(CallBKey, "CallAppB.exe"),
            new PlayingApp(ExtraCallKey, "CallAppA.exe"),
            new PlayingApp(BrowserKey, "Browser.exe")
        ];
    }

    public ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second) =>
        ProcessRelationOverride?.Invoke(first, second) ?? ProcessRelation.Unrelated;
}

internal sealed class DemoDestinationCatalog : IDestinationCatalog
{
    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() =>
    [
        new OutputDeviceInfo("demo-vmic-a", "通話Aへ", DestinationKind.VirtualMic, IsPlaceholder: true),
        new OutputDeviceInfo("demo-vmic-b", "通話Bへ", DestinationKind.VirtualMic, IsPlaceholder: true),
        new OutputDeviceInfo("demo-vmic-c", "通話Cへ", DestinationKind.VirtualMic, IsPlaceholder: true),
        new OutputDeviceInfo("demo-vmic-d", "通話Dへ", DestinationKind.VirtualMic, IsPlaceholder: true)
    ];

    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() =>
    [
        new OutputDeviceInfo("demo-ear-1", "ヘッドホン（見本）", DestinationKind.Ear, IsPlaceholder: true),
        new OutputDeviceInfo("demo-ear-2", "スピーカー（見本）", DestinationKind.Ear, IsPlaceholder: true)
    ];
}
