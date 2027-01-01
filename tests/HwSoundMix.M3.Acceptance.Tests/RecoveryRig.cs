using System.Collections.Concurrent;

namespace HwSoundMix.M3.Acceptance.Tests;

// One gate per operation and synthetic endpoint. Time advances only at the test's request.
internal sealed class RecoveryRig : ICaptureFactory, IOutputFactory, IClock, ISourceCatalog,
    IDestinationCatalog, IPresetStore, IDisposable
{
    private readonly ConcurrentDictionary<string, Pause> gates = new();
    public readonly ConcurrentQueue<Probe> Parts = new();
    public readonly ConcurrentQueue<string> Events = new();
    public readonly ConcurrentDictionary<string, string> Files = new();
    public Microphone[] Mics = Enumerable.Range(1, 16).Select(Mic).ToArray();
    public OutputDeviceInfo[] Virtuals = Enumerable.Range(1, 7).Select(Virtual).ToArray();
    public OutputDeviceInfo[] Ears = [Ear(1), Ear(2)];
    public PlayingApp[] Apps = [Call(1)];
    public bool CatalogError, WriteError;
    public int Registrations;
    public MixEngine Engine = null!;
    public RecoveryTimer Timer = null!;
    public readonly OutputRegistrationLedger Outputs;
    public readonly AppController Ui;
    public AppSnapshot S => Ui.GetSnapshot();
    public int A => S.Sources[0].Id;
    public int B => S.Sources[1].Id;
    public int V => S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;
    public int E => S.Destinations.Single(d => d.Kind == DestinationKind.Ear).Id;
    public Probe this[string id] => Parts.Last(p => p.Id == id);
    public int Creates(string id) => Parts.Count(p => p.Id == id);
    private long now;
    public long Frequency => 1000;
    // Advance inside the transfer's clock read, so the background monitor cannot go first.
    private Thread? reader;
    private int jump;
    public void AdvanceOnNextRead(int ms) => AdvanceOnNextReadFrom(Thread.CurrentThread, ms);
    public void AdvanceOnNextReadFrom(Thread target, int ms)
    {
        reader = target;
        jump = ms;
    }
    public long GetTimestamp()
    {
        if (Thread.CurrentThread == reader && jump != 0)
            return Interlocked.Add(ref now, Interlocked.Exchange(ref jump, 0));
        return Interlocked.Read(ref now);
    }
    public void Advance(int ms, bool monitor = true)
    {
        Interlocked.Add(ref now, ms);
        if (monitor) Ui.CheckMonitorNow();
    }

    public RecoveryRig(bool gaps = false, string? previous = null, IPresetStore? store = null,
        IMixEngineOutputObserver? outputObserver = null)
    {
        Outputs = new OutputRegistrationLedger(this, outputObserver);
        if (previous != null) Files["previous"] = previous;
        Ui = new(() => Engine = new MixEngine(() => Timer = new(this),
            onAddOutputBeforePlanSwap: () =>
            {
                Interlocked.Increment(ref Registrations);
                Visit("add");
            },
            outputObserver: Outputs), this, this, this, this, store ?? this, this,
            onBeforeReconcileStep: () => Visit("reconcile"),
            onBeforeRemoveVirtualMic: () => Visit("remove"), enableMonitorGapStop: gaps);
        Ui.OnAfterOutputRegistered = () => Visit("committed");
    }

    public Pause Hold(string key)
    {
        var pause = new Pause();
        pause.Arm();
        gates[key] = pause;
        return pause;
    }
    public void Visit(string key)
    {
        Events.Enqueue(key);
        if (gates.TryGetValue(key, out var pause)) pause.Visit();
    }
    public static void Until(Func<bool> done) => Assert.IsTrue(SpinWait.SpinUntil(done, Watchdog), "Missing completion");
    public static Task Run(Action action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    public void Idle() => Ui.WaitForReconcileIdle((int)Watchdog.TotalMilliseconds);
    public StopOutcome? Result(IDisposable part) => Ui.GetStopResult(part)?.Outcome;
    public void Table()
    {
        Ok(Ui.AddMicrophoneSource(Mic(1)));
        Ok(Ui.AddMicrophoneSource(Mic(2)));
        Ok(Ui.AddDestination(Virtual(1)));
        Ok(Ui.AddDestination(Virtual(2)));
        Ok(Ui.AddDestination(Ear(1)));
        Ui.SetAutoReduce(false);
        foreach (var d in S.Destinations)
            Ui.SetCellMute(d.Id == E ? B : A, d.Id, false);
        Idle();
    }
    public void Start(AppMode mode = AppMode.Sending)
    {
        if (mode == AppMode.Sending) Ui.StartSend();
        if (mode == AppMode.Checking) Ui.StartCheck();
        if (mode == AppMode.Preview) Ui.StartPreview();
        Idle();
        Assert.AreEqual(mode, S.Mode);
        if (mode != AppMode.Stopped) Timer.Step.Ready();
    }
    public void Tick(float a = .25f, float b = -.125f)
    {
        foreach (var p in Parts.Where(p => p.Input && p.State == CaptureState.Running))
            p.Feed(p.Id == "m2" ? b : a);
        Timer.Step.Tick();
    }
    public void Sound(string id, float value)
    {
        Idle();
        var port = this[id];
        Assert.AreEqual(CaptureState.Running, port.State);
        for (int i = 0; i < 6; i++)
        {
            Tick();
            foreach (var p in Parts.Where(p => !p.Input && p.Id != "rec" && p.Disposals == 0))
            {
                float[] block = p.Read();
                if (p == port && i >= 4) Level(block, value);
            }
        }
    }
    private Probe Create(string id, bool input)
    {
        var part = new Probe(this, id, input, Creates(id) + 1);
        Parts.Enqueue(part);
        Visit("create:" + id);
        return part;
    }
    public Probe Record(float value = .25f)
    {
        var rec = Create("rec", false);
        Ui.StartRecording(rec);
        rec.Record(value);
        CollectionAssert.AreEqual(new[] { 1, 1, 1 }, rec.Accepted);
        return rec;
    }
    public ICaptureHandle CreateForMicrophone(string id) => Create(id, true);
    public ICaptureHandle CreateForApp(ProcessKey key) => Create(key.ToString(), true);
    public IOutputHandle CreateVirtualMic(string id) => Create(id, false);
    public IOutputHandle CreateEar(string id) => Create(id, false);
    public bool SupportsApps => true;
    public IReadOnlyList<Microphone> GetMicrophones() => CatalogError ? throw new IOException() : Mics;
    public IReadOnlyList<PlayingApp> GetApps() => Apps;
    public ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second) => ProcessRelation.Unrelated;
    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() => CatalogError ? throw new IOException() : Virtuals;
    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() => CatalogError ? throw new IOException() : Ears;
    public IReadOnlyList<string> ListNames() => Files.Keys.ToArray();
    public string? ReadJson(string name)
    {
        var data = Files.GetValueOrDefault(name);
        Visit("read");
        return data;
    }
    public void WriteJsonAtomic(string name, string json)
    {
        if (WriteError) throw new IOException();
        Files[name] = json;
    }
    public void Delete(string name) => Files.TryRemove(name, out _);
    public void Dispose()
    {
        foreach (var gate in gates.Values) gate.Release();
        Ui.Dispose();
    }
}

internal sealed class OutputRegistrationLedger(RecoveryRig rig, IMixEngineOutputObserver? inner) : IMixEngineOutputObserver
{
    public readonly ConcurrentQueue<(MixEngine Engine, AudioQueue Queue, OutputId Id)> Added = new();
    public readonly ConcurrentQueue<(MixEngine Engine, OutputId Id)> RemoveEntered = new();
    public readonly ConcurrentQueue<(MixEngine Engine, OutputId Id)> Removed = new();

    public Func<MixEngine, OutputId, bool>? FailRemoveWhen { get; set; }

    public void OnOutputAdded(MixEngine engine, AudioQueue queue, OutputId outputId)
    {
        Added.Enqueue((engine, queue, outputId));
        inner?.OnOutputAdded(engine, queue, outputId);
        rig.Visit("added");
    }

    public void OnRemoveOutputEntered(MixEngine engine, OutputId outputId)
    {
        RemoveEntered.Enqueue((engine, outputId));
        inner?.OnRemoveOutputEntered(engine, outputId);
        rig.Visit("remove-enter");
        if (FailRemoveWhen?.Invoke(engine, outputId) == true)
            throw new InvalidOperationException($"Simulated RemoveOutput failure for {outputId}.");
    }

    public void OnOutputRemoved(MixEngine engine, OutputId outputId)
    {
        Removed.Enqueue((engine, outputId));
        inner?.OnOutputRemoved(engine, outputId);
    }

    public (MixEngine Engine, OutputId Id)[] AddedFor(AudioQueue queue) =>
        Added.Where(x => ReferenceEquals(x.Queue, queue)).Select(x => (x.Engine, x.Id)).ToArray();

    public int CountRemoveEntered(MixEngine engine, OutputId id) =>
        RemoveEntered.Count(x => ReferenceEquals(x.Engine, engine) && x.Id == id);

    public int CountRemoved(MixEngine engine, OutputId id) =>
        Removed.Count(x => ReferenceEquals(x.Engine, engine) && x.Id == id);

    public void AssertExactCounts(
        IEnumerable<(MixEngine Engine, OutputId Id)> expectedRemoved,
        IEnumerable<(MixEngine Engine, OutputId Id)> expectedActive,
        IEnumerable<(MixEngine Engine, OutputId Id)>? expectedFailed = null)
    {
        var removedList = expectedRemoved.ToList();
        var activeList = expectedActive.ToList();
        var failedList = expectedFailed?.ToList() ?? [];

        foreach (var (engine, id) in removedList)
        {
            Assert.AreEqual(1, CountRemoveEntered(engine, id), $"Expected 1 RemoveOutput entry for {id}.");
            Assert.AreEqual(1, CountRemoved(engine, id), $"Expected 1 RemoveOutput success for {id}.");
        }

        foreach (var (engine, id) in activeList)
        {
            Assert.AreEqual(0, CountRemoveEntered(engine, id), $"Expected 0 RemoveOutput entries for active/unremoved {id}.");
            Assert.AreEqual(0, CountRemoved(engine, id), $"Expected 0 RemoveOutput successes for active/unremoved {id}.");
        }

        foreach (var (engine, id) in failedList)
        {
            Assert.AreEqual(1, CountRemoveEntered(engine, id), $"Expected 1 RemoveOutput entry for failed {id}.");
            Assert.AreEqual(0, CountRemoved(engine, id), $"Expected 0 RemoveOutput successes for failed {id}.");
        }

        Assert.AreEqual(removedList.Count + failedList.Count, RemoveEntered.Count,
            "Unexpected or unknown OutputId entered RemoveOutput.");
        Assert.AreEqual(removedList.Count, Removed.Count,
            "Unexpected or unknown OutputId succeeded in RemoveOutput.");
    }
}

internal sealed class RecoveryTimer(RecoveryRig rig) : IEngineTimer
{
    public readonly BlockTimer Step = new();
    public long Frequency => Step.Frequency;
    public long GetTimestamp() => Step.GetTimestamp();
    public bool TryOpen(out int errorCode)
    {
        rig.Visit("open");
        return Step.TryOpen(out errorCode);
    }
    public TimerWaitResult WaitUntil(long ticks, out int errorCode) => Step.WaitUntil(ticks, out errorCode);
    public void SignalStop()
    {
        rig.Visit("stop:engine");
        Step.SignalStop();
    }
    public void Dispose() => Step.Dispose();
}

internal sealed class Probe(RecoveryRig rig, string id, bool input, int generation) :
    ICaptureHandle, IOutputHandle, IRecordingHandle
{
    public string Id => id;
    public bool Input => input;
    public AudioQueue Queue { get; } = new();
    public bool IsPlaceholder => false;
    public volatile CaptureState State;
    public int CustomErrorCode;
    public CaptureStatus Status
    {
        get
        {
            var state = State;
            rig.Visit($"status:{id}:{Interlocked.Increment(ref statusReads)}");
            rig.Visit("status:" + id);
            int err = CustomErrorCode != 0 ? CustomErrorCode : (state == CaptureState.Lost ? -1 : 0);
            return new(state, err, 0, 0);
        }
    }
    private int session, statusReads;
    private ITransferPermit? permit;
    public int Starts, Stops, Disposals, Ends, Begins, QueueStops;
    public Thread? StopThread;
    public bool StopError, QueueError, DisposeError;
    public Exception? CustomStopException;
    public StopOutcome Outcome = StopOutcome.Succeeded;
    public readonly int[] Accepted = new int[3];
    public readonly ConcurrentQueue<float[]> Delivered = new();
    public void Start(ITransferPermit transfer)
    {
        permit = transfer;
        Start();
    }
    public void Start()
    {
        Interlocked.Increment(ref Starts);
        rig.Visit($"opening:{id}:{generation}");
        rig.Visit("start:" + id);
        if (input) session = Queue.Start();
        State = CaptureState.Running;
    }
    public void Feed(float value)
    {
        int count = 960 - Queue.Stats.QueuedFrames;
        if (count > 0) Queue.Write(session, Enumerable.Repeat(value, count).ToArray());
    }
    public float[] Read(bool fail = false)
    {
        float[] data = new float[480];
        Queue.Read(data);
        return Write(data, 0, fail) ? data : new float[480];
    }
    public void Record(float value, bool fail = false)
    {
        for (int track = 0; track < 3; track++)
            Write(Enumerable.Repeat(value * (track + 1), 480).ToArray(), track, fail);
    }
    private bool Write(float[] data, int track, bool fail)
    {
        rig.Visit("before:" + id);
        if (permit?.TryBegin() != true) return false;
        try
        {
            Interlocked.Increment(ref Begins);
            rig.Visit($"begin:{id}:{generation}:{track}");
            rig.Visit("during:" + id);
            if (fail) throw new IOException();
            Delivered.Enqueue(data);
            Interlocked.Increment(ref Accepted[track]);
            return true;
        }
        finally
        {
            permit.End();
            Interlocked.Increment(ref Ends);
            rig.Visit($"end:{id}:{generation}:{track}");
        }
    }
    void ICaptureHandle.Stop() => Stop();
    public StopResult Stop()
    {
        StopThread = Thread.CurrentThread;
        Interlocked.Increment(ref Stops);
        rig.Visit($"request:{id}:{generation}");
        rig.Visit("stop:" + id);
        if (id == "rec")
            for (int i = 0; i < 3; i++) rig.Visit("finish:" + i);
        if (CustomStopException != null) throw CustomStopException;
        if (StopError) throw new IOException();
        if (State != CaptureState.Lost) State = CaptureState.Stopped;
        return new(Outcome, Outcome == StopOutcome.Succeeded ? null : -1);
    }
    public void StopQueue()
    {
        Interlocked.Increment(ref QueueStops);
        if (QueueError) throw new IOException();
        Queue.Stop();
    }
    public void Dispose()
    {
        rig.Visit("dispose:" + id);
        Interlocked.Increment(ref Disposals);
        if (DisposeError) throw new IOException("Simulated dispose failure");
    }
}
