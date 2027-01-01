global using HwSoundMix.App.Core;
global using HwSoundMix.Capture;
global using HwSoundMix.Engine;
global using HwSoundMix.Mixing;
global using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Concurrent;

namespace HwSoundMix.M4.Acceptance.Tests;

// 1ブロックずつ進める仮の時計。実時間の上限は停止の検出だけに使う。
internal sealed class StepTimer : IEngineTimer
{
    private readonly AutoResetEvent idle = new(false);
    private readonly AutoResetEvent advance = new(false);
    private long now;
    private volatile bool stopping;
    public int Stops, Disposals;
    public Thread? Worker;

    // 合成スレッド自身が、ブロックの処理を終えるたびに記録する累計の割り当て量。
    public long Allocated;

    // 次の時刻をこの分だけ遅らせ、処理の遅れを起こす。
    public long LateTicks;

    public long Frequency => 1000;
    public long GetTimestamp() => now;

    public bool TryOpen(out int errorCode)
    {
        errorCode = 0;
        return true;
    }

    public TimerWaitResult WaitUntil(long targetTicks, out int errorCode)
    {
        errorCode = 0;
        Worker = Thread.CurrentThread;
        Allocated = GC.GetAllocatedBytesForCurrentThread();
        idle.Set();
        advance.WaitOne();
        if (stopping) return TimerWaitResult.StopRequested;
        now = targetTicks + Interlocked.Exchange(ref LateTicks, 0);
        return TimerWaitResult.Ready;
    }

    public void AwaitIdle() => Assert.IsTrue(idle.WaitOne(FiveAppsRig.Watchdog), "合成が応答しません");

    // 合成の完了を待たずに1ブロック進める。
    public void StepWithoutWaiting() => advance.Set();

    public void Step()
    {
        advance.Set();
        AwaitIdle();
    }

    public void SignalStop()
    {
        Interlocked.Increment(ref Stops);
        stopping = true;
        advance.Set();
    }

    public void Dispose() => Interlocked.Increment(ref Disposals);
}

// 停止処理を途中で止める待機点。解除を忘れても、上限で失敗として戻る。
internal sealed class StopHold
{
    private readonly ManualResetEventSlim entered = new(), released = new();

    public void Visit()
    {
        entered.Set();
        if (!released.Wait(FiveAppsRig.Watchdog)) throw new TimeoutException("停止の待機が解除されません");
    }

    public void AwaitEntered() => Assert.IsTrue(entered.Wait(FiveAppsRig.Watchdog), "停止処理に届きません");
    public void Release() => released.Set();
}

// 取得と出力で共用する仮の機器。
internal sealed class Port(string id, bool input) : ICaptureHandle, IOutputHandle
{
    private int session;
    private ITransferPermit? permit;
    public string Id => id;
    public bool Input => input;
    public AudioQueue Queue { get; } = new();
    public bool IsPlaceholder => false;
    public volatile CaptureState State;
    public CaptureStatus Status => new(State, State == CaptureState.Lost ? -1 : 0, Fed, 0);
    public int Starts, Stops, Disposals;

    public volatile StopHold? Hold;

    // 入力へ書いた合計。次に書く音の位置も表す。
    public int Fed;

    public void Start()
    {
        Interlocked.Increment(ref Starts);
        if (input) session = Queue.Start();
        State = CaptureState.Running;
    }

    void IOutputHandle.Start(ITransferPermit transferPermit)
    {
        permit = transferPermit;
        Start();
    }

    public void Stop()
    {
        Interlocked.Increment(ref Stops);
        Hold?.Visit();
        if (State != CaptureState.Lost) State = CaptureState.Stopped;
    }

    StopResult IOutputHandle.Stop()
    {
        Stop();
        return StopResult.Success;
    }

    public void Dispose() => Interlocked.Increment(ref Disposals);

    // 先読みの960フレームを保つ。1周期分の表を繰り返し、ブロックの境目でも位相を途切れさせない。
    public void Feed(float[] wave)
    {
        int count = 2 * MixFormat.BlockFrames - Queue.Stats.QueuedFrames;
        while (count > 0)
        {
            int start = Fed % wave.Length;
            int length = Math.Min(count, wave.Length - start);
            Queue.Write(session, wave.AsSpan(start, length));
            Fed += length;
            count -= length;
        }
    }

    public void Read(float[] block)
    {
        Queue.Read(block);
        Assert.IsTrue(permit!.TryBegin(), $"{id}への転送が許可されていません");
        permit.End();
    }
}

internal sealed class FiveAppsRig : ICaptureFactory, IOutputFactory, ISourceCatalog, IDestinationCatalog,
    IPresetStore, IClock, IMixEngineOutputObserver, IDisposable
{
    public const int AppCount = 5;
    public const string MicId = "m1", EarId = "e1";

    // 入力から読み取りまでの遅れ。自動音量調整の保持と、出力の先読みが1ブロックずつ。
    public const int DelayFrames = 2 * MixFormat.BlockFrames;

    public static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);
    public static readonly string[] OutputIds =
        [.. Enumerable.Range(1, AppCount).Select(VirtualId), EarId];

    public static string VirtualId(int i) => $"v{i}";
    public static string AppId(int i) => PortId(Voice(i).Key);
    public static string PortId(ProcessKey key) => $"app:{key.ProcessId}:{key.StartTime}";
    public static PlayingApp Voice(int i) => new(new ProcessKey(824600 + i,
        new DateTime(2026, 1, 1, 12, 0, i, DateTimeKind.Utc).ToFileTimeUtc()), $"voice{i}.exe");
    public static Microphone Mic(int i) => new($"m{i}", $"Mic {i}");
    public static OutputDeviceInfo Virtual(int i) => new(VirtualId(i), $"Virtual {i}", DestinationKind.VirtualMic, false);
    public static OutputDeviceInfo Ear(int i) => new($"e{i}", $"Ear {i}", DestinationKind.Ear, false);
    public static void Ok(ActionResult result) => Assert.IsTrue(result.Succeeded, result.Message);

    // マイク、アプリ1〜5、検査用アプリ6の順。
    public static readonly string[] SourceIds = [MicId, .. Enumerable.Range(1, AppCount + 1).Select(AppId)];

    private readonly ConcurrentDictionary<AudioQueue, OutputId> outputIds = new();
    private readonly Dictionary<string, List<float>> recorded = OutputIds.ToDictionary(id => id, _ => new List<float>());
    private readonly float[] block = new float[MixFormat.BlockFrames];
    private long now;
    public readonly ConcurrentQueue<Port> Ports = new();
    public readonly ConcurrentQueue<StepTimer> Timers = new();
    public readonly ConcurrentDictionary<string, string> Files;
    public readonly Dictionary<string, float[]> Waves = [];
    public readonly AppController Ui;
    public MixEngine Engine = null!;
    public Microphone[] Mics = [Mic(1)];
    public PlayingApp[] Apps = Enumerable.Range(1, AppCount + 1).Select(Voice).ToArray();
    public OutputDeviceInfo[] Virtuals = Enumerable.Range(1, AppCount).Select(Virtual).ToArray();
    public OutputDeviceInfo[] Ears = [Ear(1)];
    public int Blocks;

    public FiveAppsRig(ConcurrentDictionary<string, string>? files = null, DiagnosticLog? diagnostics = null)
    {
        Files = files ?? new();
        Ui = new AppController(() => Engine = new MixEngine(() =>
        {
            var timer = new StepTimer();
            Timers.Enqueue(timer);
            return timer;
        }, outputObserver: this), this, this, this, this, this, this, diagnostics: diagnostics);
    }

    public AppSnapshot S => Ui.GetSnapshot();
    public StepTimer Timer => Timers.Single();
    public Port this[string id] => Ports.Single(p => p.Id == id);
    public IEnumerable<Port> Inputs => Ports.Where(p => p.Input);
    public IEnumerable<Port> Outputs => Ports.Where(p => !p.Input);
    public float[] Recorded(string outputId) => recorded[outputId].ToArray();
    public OutputStats Stats(string outputId) => Engine.GetStats(outputIds[this[outputId].Queue]);

    public static string IdOf(SourceSnapshot s) =>
        s.Target.Kind == SourceKind.Microphone ? s.Target.MicrophoneId! : PortId(s.Target.AppKey!.Value);
    public SourceSnapshot Source(string id) => S.Sources.Single(s => IdOf(s) == id);
    public DestinationSnapshot Destination(string id) => S.Destinations.Single(d => d.Target.DeviceId == id);

    // アプリ自身の音だけを、そのアプリへの送り先から除く。検査用アプリはどこへも送らない。
    public static bool Selected(int source, int output) => source <= AppCount && source != output + 1;

    public void Table(bool withUnselected = false)
    {
        Ok(Ui.AddMicrophoneSource(Mic(1)));
        for (int i = 1; i <= AppCount + (withUnselected ? 1 : 0); i++) Ok(Ui.AddAppSource(Voice(i)));
        for (int i = 1; i <= AppCount; i++) Ok(Ui.AddDestination(Virtual(i)));
        Ok(Ui.AddDestination(Ear(1)));
        for (int o = 0; o < OutputIds.Length; o++)
        {
            int destination = Destination(OutputIds[o]).Id;
            if (o < AppCount) Ok(Ui.SetDestinationTargetApp(destination, Source(AppId(o + 1)).Id));
            for (int s = 0; s <= AppCount; s++)
                Ui.SetCellMute(Source(SourceIds[s]).Id, destination, !Selected(s, o));
        }
    }

    public void Idle() => Ui.WaitForReconcileIdle((int)Watchdog.TotalMilliseconds);

    public void Start()
    {
        Ui.StartSend();
        Idle();
        Assert.AreEqual(AppMode.Sending, S.Mode);
        Timer.AwaitIdle();

        // 開始直後の1ブロックは、出力の登録と前後する。捨てて、経路の音量変化も無音のうちに終える。
        foreach (Port output in Outputs) output.Queue.Flush();
        for (int i = 0; i < 4; i++) Tick();
        foreach (List<float> samples in recorded.Values) samples.Clear();
        Blocks = 0;
    }

    public void Pump(int blocks)
    {
        for (int i = 0; i < blocks; i++)
        {
            FeedInputs();
            Tick();
        }
    }

    public void FeedInputs()
    {
        foreach (Port input in Ports)
            if (input.Input && input.State == CaptureState.Running) input.Feed(Waves[input.Id]);
    }

    private void Tick()
    {
        Timer.Step();
        ReadOutputs();
    }

    // 合成を終えた1ブロックを、全出力から読む。
    public void ReadOutputs()
    {
        Blocks++;
        foreach (Port output in Ports)
        {
            if (output.Input) continue;
            output.Read(block);
            recorded[output.Id].AddRange(block);
        }
    }

    // 画面の50ms監視に相当する。
    public void Poll()
    {
        Interlocked.Add(ref now, 50);
        Ui.Poll();
    }

    public void AdvanceClock(long milliseconds)
    {
        Interlocked.Add(ref now, milliseconds);
        Ui.CheckMonitorNow();
    }

    public long Frequency => 1000;
    public long GetTimestamp() => Interlocked.Read(ref now);

    private Port Create(string id, bool input)
    {
        var port = new Port(id, input);
        Ports.Enqueue(port);
        return port;
    }

    public ICaptureHandle CreateForMicrophone(string deviceId) => Create(deviceId, true);
    public ICaptureHandle CreateForApp(ProcessKey appKey) => Create(PortId(appKey), true);
    public IOutputHandle CreateVirtualMic(string deviceId) => Create(deviceId, false);
    public IOutputHandle CreateEar(string deviceId) => Create(deviceId, false);
    public bool SupportsApps => true;
    public IReadOnlyList<Microphone> GetMicrophones() => Mics;
    public IReadOnlyList<PlayingApp> GetApps() => Apps;
    public ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second) => ProcessRelation.Unrelated;
    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() => Virtuals;
    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() => Ears;
    public IReadOnlyList<string> ListNames() => Files.Keys.ToArray();
    public string? ReadJson(string name) => Files.GetValueOrDefault(name);
    public void WriteJsonAtomic(string name, string json) => Files[name] = json;
    public void Delete(string name) => Files.TryRemove(name, out _);
    public void OnOutputAdded(MixEngine engine, AudioQueue queue, OutputId outputId) => outputIds[queue] = outputId;
    public void OnRemoveOutputEntered(MixEngine engine, OutputId outputId) { }
    public void OnOutputRemoved(MixEngine engine, OutputId outputId) { }
    public void Dispose() => Ui.Dispose();
}
