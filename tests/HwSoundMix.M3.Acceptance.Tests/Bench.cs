global using HwSoundMix.App.Core;
global using HwSoundMix.Capture;
global using HwSoundMix.Engine;
global using HwSoundMix.Mixing;
global using Microsoft.VisualStudio.TestTools.UnitTesting;
global using static HwSoundMix.M3.Acceptance.Tests.Bench;
using System.Collections.Concurrent;

namespace HwSoundMix.M3.Acceptance.Tests;

// A one-shot rendezvous. The watchdog only diagnoses deadlocks.
internal sealed class Pause
{
    private readonly ManualResetEventSlim entered = new();
    private readonly ManualResetEventSlim resume = new();
    private int armed;
    public void Arm() => Interlocked.Exchange(ref armed, 1);
    public void Visit()
    {
        if (Interlocked.Exchange(ref armed, 0) == 0) return;
        entered.Set();
        Await(resume);
    }
    public void Wait() => Await(entered);
    public void Release() => resume.Set();
}

internal sealed class BlockTimer : IEngineTimer
{
    private readonly AutoResetEvent advance = new(false);
    private readonly ManualResetEventSlim ready = new();
    private long now;
    private volatile bool stopping;
    private Thread? worker;
    public Pause Open { get; } = new();
    public Exception? StopError;
    public bool IgnoreStop;
    public int Stops;
    public bool Crash;
    public int DelayMs;
    public long Frequency => 1000;
    public long GetTimestamp() => now;
    public bool TryOpen(out int errorCode)
    {
        Open.Visit();
        errorCode = 0;
        return true;
    }

    public TimerWaitResult WaitUntil(long targetTicks, out int errorCode)
    {
        worker = Thread.CurrentThread;
        ready.Set();
        advance.WaitOne();
        if (Crash) throw new InvalidOperationException("synthetic worker failure");
        errorCode = 0;
        now = targetTicks + Interlocked.Exchange(ref DelayMs, 0);
        return stopping ? TimerWaitResult.StopRequested : TimerWaitResult.Ready;
    }

    public void Ready() => Await(ready);
    public void Tick()
    {
        Ready();
        ready.Reset();
        advance.Set();
        Ready();
    }
    public void Fail()
    {
        Ready();
        Crash = true;
        advance.Set();
        Join();
    }
    public void Join()
    {
        if (worker != null) Assert.IsTrue(worker.Join(Watchdog));
    }
    public void SignalStop()
    {
        Stops++;
        if (!IgnoreStop) WakeForStop();
        if (StopError != null) throw StopError;
    }
    public void WakeForStop()
    {
        stopping = true;
        advance.Set();
    }
    public void Dispose() { }
}

internal sealed class Port(string id, bool input, Pause? opening) : ICaptureHandle, IOutputHandle
{
    public string Id => id;
    public bool Input => input;
    public AudioQueue Queue { get; } = new();
    public bool IsPlaceholder => false;
    public volatile CaptureState State;
    public Pause Reading { get; } = new();
    public CaptureStatus Status
    {
        get
        {
            Reading.Visit();
            return new(State, State is CaptureState.Failed or CaptureState.Lost ? -1 : 0, 0, 0);
        }
    }
    public Pause Closing { get; } = new();
    public Exception? StopError;
    public bool QueueError;
    public int Stops, QueueStops;
    public bool Disposed;
    private int session;

    private ITransferPermit? permit;

    void IOutputHandle.Start(ITransferPermit transferPermit)
    {
        permit = transferPermit;
        Start();
    }

    StopResult IOutputHandle.Stop()
    {
        Stop();
        return StopResult.Success;
    }

    public void Start()
    {
        opening?.Visit();
        if (input) session = Queue.Start();
        State = CaptureState.Running;
    }
    public void Stop()
    {
        Interlocked.Increment(ref Stops);
        Closing.Visit();
        if (StopError != null) throw StopError;
        if (input) Queue.Stop();
        State = CaptureState.Stopped;
    }
    public void StopQueue()
    {
        QueueStops++;
        if (QueueError) throw new IOException();
        Queue.Stop();
    }
    public void Feed(float level)
    {
        // Keep a block in reserve for the 960-frame initial buffer.
        int count = 960 - Queue.Stats.QueuedFrames;
        if (count > 0) Queue.Write(session, Enumerable.Repeat(level, count).ToArray());
    }
    public float[] Read()
    {
        var samples = new float[480];
        Queue.Read(samples);
        if (input) return samples;
        // The independent reference engine attaches queues directly, without Start.
        if (permit is null)
        {
            var reference = new TransferPermit();
            reference.TryActivate();
            permit = reference;
        }
        if (!permit.TryBegin()) return new float[480];
        try { return samples; }
        finally { permit.End(); }
    }
    public void Dispose() => Disposed = true;
}

internal sealed class Bench : ICaptureFactory, IOutputFactory, ISourceCatalog, IDestinationCatalog,
    IPresetStore, IClock, IDisposable
{
    internal static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);
    internal static void Await(ManualResetEventSlim e) => Assert.IsTrue(e.Wait(Watchdog), "Missing event");
    internal static Microphone Mic(int i) => new($"m{i}", $"Mic {i}");
    internal static PlayingApp Call(int i) => new(new(824600 + i,
        new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddSeconds(i).ToFileTimeUtc()), "call.exe");
    internal static OutputDeviceInfo Virtual(int i) => new($"v{i}", $"Virtual {i}", DestinationKind.VirtualMic, false);
    internal static OutputDeviceInfo Ear(int i) => new($"e{i}", $"Ear {i}", DestinationKind.Ear, false);
    internal static void Ok(ActionResult result) => Assert.IsTrue(result.Succeeded, result.Message);
    internal static void Level(float[] samples, float expected) =>
        Assert.IsTrue(samples.All(x => x == expected), $"Expected {expected}, range {samples.Min()}..{samples.Max()}");

    public readonly Pause Apply = new(), Detach = new(), Capture = new(), Catalog = new(), Read = new();
    public readonly ConcurrentQueue<Port> Ports = new();
    public readonly ConcurrentDictionary<string, string> Files = new();
    public readonly AppController Ui;
    public MixEngine Engine { get; private set; } = null!;
    public BlockTimer Timer { get; private set; } = new();
    public int Steps, Plans;
    public long Now;
    public long Frequency => 1000;
    public long GetTimestamp() => Now;
    public bool SupportsApps { get; set; } = true;
    public ProcessRelation Relation = ProcessRelation.Unrelated;
    public Microphone[] Mics = [Mic(1), Mic(2), Mic(3)];
    public PlayingApp[] Apps = [Call(1), Call(2)];
    public OutputDeviceInfo[] Outputs = [Virtual(1), Virtual(2)];
    public string? FailSave;
    public AppSnapshot S => Ui.GetSnapshot();
    public int A => S.Sources[0].Id;
    public int B => S.Sources[1].Id;
    public int V => S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;
    public int E => S.Destinations.Single(d => d.Kind == DestinationKind.Ear).Id;
    public Port this[string id] => Ports.Last(x => x.Id == id);

    public Bench(bool timeout = false, string? previous = null)
    {
        if (previous != null) Files["previous"] = previous;
        bool first = true;
        Ui = new AppController(() => Engine = new MixEngine(() =>
        {
            if (!first) Timer = new();
            first = false;
            return Timer;
        }, stopTimeout: timeout && first ? TimeSpan.Zero : null,
            onAfterPlanApply: () => Interlocked.Increment(ref Plans)),
            this, this, this, this, this, this,
            () => { Interlocked.Increment(ref Steps); Apply.Visit(); }, Detach.Visit);
    }

    public void Table()
    {
        Ok(Ui.AddMicrophoneSource(Mic(1)));
        Ok(Ui.AddMicrophoneSource(Mic(2)));
        Ok(Ui.AddDestination(Virtual(1)));
        Ok(Ui.AddDestination(Ear(1)));
        Idle();
    }
    public void Idle() => Ui.WaitForReconcileIdle((int)Watchdog.TotalMilliseconds);
    public Task Tasks() => Ui.WaitForIdleTasksAsync().WaitAsync(Watchdog);
    public void Start(AppMode mode = AppMode.Sending)
    {
        if (mode == AppMode.Sending) Ui.StartSend();
        if (mode == AppMode.Checking) Ui.StartCheck();
        Idle();
        Assert.AreEqual(mode, S.Mode);
        if (mode == AppMode.Stopped) return;
        Timer.Ready();
        // Discard only the free-running startup block, before any test signal.
        foreach (var p in Ports.Where(p => !p.Input && !p.Disposed)) p.Queue.Flush();
    }
    public void Tick(float a = .25f, float b = -.125f, float? replacement = null)
    {
        foreach (var p in Ports.Where(p => p.Input && p.State == CaptureState.Running))
            p.Feed(p.Id switch { "m2" => b, "m3" => replacement ?? a, _ => a });
        Timer.Tick();
    }
    public void Expect(string id, float level)
    {
        Idle();
        for (int i = 0; i < 6; i++)
        {
            Tick();
            foreach (var p in Ports.Where(p => !p.Input && !p.Disposed))
            {
                var samples = p.Read();
                if (p.Id == id && i >= 4) Level(samples, level);
            }
        }
        Assert.AreEqual(CaptureState.Running, this[id].State);
        Assert.IsFalse(this[id].Disposed);
    }
    private Port Add(string id, bool input)
    {
        var port = new Port(id, input, input ? Capture : null);
        Ports.Enqueue(port);
        return port;
    }
    public ICaptureHandle CreateForMicrophone(string id) => Add(id, true);
    public ICaptureHandle CreateForApp(ProcessKey key) => Add(key.ProcessId.ToString(), true);
    public IOutputHandle CreateVirtualMic(string id) => Add(id, false);
    public IOutputHandle CreateEar(string id) => Add(id, false);
    public IReadOnlyList<Microphone> GetMicrophones()
    {
        var result = Mics;
        Catalog.Visit();
        return result;
    }
    public IReadOnlyList<PlayingApp> GetApps() => Apps;
    public ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second) => Relation;
    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() => Outputs;
    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() => [Ear(1), Ear(2)];
    public IReadOnlyList<string> ListNames() => Files.Keys.ToArray();
    public string? ReadJson(string name)
    {
        var result = Files.GetValueOrDefault(name);
        Read.Visit();
        return result;
    }
    public void WriteJsonAtomic(string name, string json)
    {
        if (FailSave == "write") throw new IOException();
        string staged = json;
        if (FailSave == "replace") throw new UnauthorizedAccessException();
        Files[name] = staged;
    }
    public void Delete(string name) => Files.TryRemove(name, out _);
    public void Dispose()
    {
        Apply.Release();
        Detach.Release();
        Capture.Release();
        Catalog.Release();
        Read.Release();
        Timer.Open.Release();
        foreach (var p in Ports)
        {
            p.Closing.Release();
            p.Reading.Release();
        }
        if (Timer.IgnoreStop) Timer.WakeForStop();
        Ui.Dispose();
    }
}
