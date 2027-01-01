using System.Collections.Concurrent;
using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

internal sealed class FakeClock : IClock
{
    private long ticks;
    public long Frequency => 10_000_000;
    public Func<long, long>? InterceptGetTimestamp { get; set; }

    public long GetTimestamp()
    {
        long current = Interlocked.Read(ref ticks);
        return InterceptGetTimestamp is { } intercept ? intercept(current) : current;
    }

    public void AdvanceMs(double ms) =>
        Interlocked.Add(ref ticks, (long)Math.Round(ms * 10_000));
}

internal sealed class FakeEngineTimer : IEngineTimer
{
    public const long TicksPerSecond = 10_000_000;
    public const long TicksPerMs = 10_000;

    private readonly object sync = new();
    private long nowTicks;
    private long waitingTargetTicks = -1;
    private int waitEntryCount;
    private bool stopSignaled;
    private bool disposed;
    private bool ignoreStop;
    private bool failNextWait;
    private int failWaitError = unchecked((int)0x80004005);
    private int getTimestampCalls;

    public long Frequency => TicksPerSecond;
    public bool FailOpen { get; set; }
    public int OpenErrorCode { get; set; } = unchecked((int)0x80070057);
    public ManualResetEventSlim? BlockInTryOpen { get; set; }
    public ManualResetEventSlim? TryOpenEntered { get; set; }
    public ManualResetEventSlim? BlockInFirstGetTimestamp { get; set; }
    public ManualResetEventSlim? FirstGetTimestampEntered { get; set; }

    public bool IgnoreStop
    {
        set { lock (sync) ignoreStop = value; }
    }

    public int WaitEntryCount
    {
        get { lock (sync) return waitEntryCount; }
    }

    public bool TryOpen(out int errorCode)
    {
        TryOpenEntered?.Set();
        BlockInTryOpen?.Wait();

        if (FailOpen)
        {
            errorCode = OpenErrorCode;
            return false;
        }

        errorCode = 0;
        return true;
    }

    public long GetTimestamp()
    {
        if (Interlocked.Increment(ref getTimestampCalls) == 1)
        {
            FirstGetTimestampEntered?.Set();
            BlockInFirstGetTimestamp?.Wait();
        }

        lock (sync)
            return nowTicks;
    }

    public void FailNextWait(int hr = unchecked((int)0x80004005))
    {
        lock (sync)
        {
            failNextWait = true;
            failWaitError = hr;
            nowTicks += 10 * TicksPerMs;
            Monitor.PulseAll(sync);
        }
    }

    public void AdvanceMs(double ms)
    {
        lock (sync)
        {
            nowTicks += (long)Math.Round(ms * TicksPerMs);
            Monitor.PulseAll(sync);
        }
    }

    public void StepOneBlock(int timeoutMs = 5_000)
    {
        int current = WaitEntryCount;
        AdvanceMs(10);
        WaitForWorkerWaiting(current + 1, timeoutMs);
    }

    public void ReleaseHang()
    {
        lock (sync)
        {
            ignoreStop = false;
            stopSignaled = true;
            Monitor.PulseAll(sync);
        }
    }

    public void WaitForWorkerWaiting(int minEntries, int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        lock (sync)
        {
            while (waitEntryCount < minEntries || waitingTargetTicks < 0)
            {
                if (stopSignaled || disposed)
                    return;

                int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 0)
                    throw new TimeoutException($"Timed out waiting for engine wait entry {minEntries} (current={waitEntryCount}).");

                Monitor.Wait(sync, remaining);
            }
        }
    }

    public TimerWaitResult WaitUntil(long targetTicks, out int errorCode)
    {
        errorCode = 0;
        lock (sync)
        {
            if (failNextWait)
            {
                failNextWait = false;
                errorCode = failWaitError;
                return TimerWaitResult.Failed;
            }

            if (stopSignaled && !ignoreStop)
                return TimerWaitResult.StopRequested;

            if (nowTicks >= targetTicks)
                return TimerWaitResult.Ready;

            waitEntryCount++;
            waitingTargetTicks = targetTicks;
            Monitor.PulseAll(sync);

            try
            {
                while (true)
                {
                    if (failNextWait)
                    {
                        failNextWait = false;
                        errorCode = failWaitError;
                        return TimerWaitResult.Failed;
                    }

                    if (stopSignaled && !ignoreStop)
                        return TimerWaitResult.StopRequested;

                    if (nowTicks >= targetTicks)
                        return TimerWaitResult.Ready;

                    Monitor.Wait(sync);
                }
            }
            finally
            {
                waitingTargetTicks = -1;
                Monitor.PulseAll(sync);
            }
        }
    }

    public ManualResetEventSlim? StopEntered { get; set; }
    public ManualResetEventSlim? BlockInStop { get; set; }
    public Exception? ThrowOnSignalStop { get; set; }

    public void SignalStop()
    {
        StopEntered?.Set();
        BlockInStop?.Wait();
        lock (sync)
        {
            stopSignaled = true;
            Monitor.PulseAll(sync);
        }
        Exception? ex = ThrowOnSignalStop;
        ThrowOnSignalStop = null;
        if (ex is not null)
            throw ex;
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            stopSignaled = true;
            Monitor.PulseAll(sync);
        }
    }
}

internal sealed class FakeCaptureHandle : ICaptureHandle
{
    private readonly Lock gate = new();
    private CaptureState state = CaptureState.Stopped;
    private int errorCode;
    private long capturedFrames;
    private int session;

    public string Tag { get; }
    public AudioQueue Queue { get; } = new();
    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public int StopQueueCalls { get; private set; }
    public int DisposeCalls { get; private set; }

    public ManualResetEventSlim? BlockInStart { get; set; }
    public ManualResetEventSlim? StartEntered { get; set; }
    public ManualResetEventSlim? BlockInStop { get; set; }
    public ManualResetEventSlim? StopEntered { get; set; }
    public Exception? ThrowOnStart { get; set; }
    public Exception? ThrowOnStop { get; set; }
    public Exception? ThrowOnStopQueue { get; set; }
    public Exception? ThrowOnStatus { get; set; }

    public FakeCaptureHandle(string tag)
    {
        Tag = tag;
    }

    public CaptureStatus Status
    {
        get
        {
            if (ThrowOnStatus is not null)
                throw ThrowOnStatus;
            lock (gate)
                return new CaptureStatus(state, errorCode, capturedFrames, 0);
        }
    }

    public void Start()
    {
        StartEntered?.Set();
        BlockInStart?.Wait();

        if (ThrowOnStart is not null)
            throw ThrowOnStart;

        lock (gate)
        {
            StartCalls++;
            session = Queue.Start();
            capturedFrames = 0;
            state = CaptureState.Running;
            errorCode = 0;
        }
    }

    public void Stop()
    {
        StopEntered?.Set();
        BlockInStop?.Wait();

        lock (gate)
            StopCalls++;

        if (ThrowOnStop is not null)
            throw ThrowOnStop;

        lock (gate)
        {
            Queue.Stop();
            if (state is CaptureState.Starting or CaptureState.Running)
                state = CaptureState.Stopped;
        }
    }

    public void StopQueue()
    {
        lock (gate)
            StopQueueCalls++;

        if (ThrowOnStopQueue is not null)
            throw ThrowOnStopQueue;

        Queue.Stop();
    }

    public void WriteAudio(ReadOnlySpan<float> samples)
    {
        int s;
        lock (gate)
        {
            s = session;
            capturedFrames += samples.Length;
        }
        Queue.Write(s, samples);
    }

    public void SimulateLost(int code = 0)
    {
        Queue.Stop();
        lock (gate)
        {
            state = CaptureState.Lost;
            errorCode = code;
        }
    }

    public void SimulateFailed(int code = unchecked((int)0x80070005))
    {
        Queue.Stop();
        lock (gate)
        {
            state = CaptureState.Failed;
            errorCode = code;
        }
    }

    public void Dispose()
    {
        lock (gate)
            DisposeCalls++;
        Queue.Stop();
    }
}

internal sealed class FakeCaptureFactory : ICaptureFactory
{
    public ConcurrentQueue<FakeCaptureHandle> Created { get; } = new();
    public Action<FakeCaptureHandle>? Configure { get; set; }

    public ICaptureHandle CreateForMicrophone(string deviceId) => Create($"mic:{deviceId}");
    public ICaptureHandle CreateForApp(ProcessKey appKey) => Create($"app:{appKey.ProcessId}:{appKey.StartTime}");

    private FakeCaptureHandle Create(string tag)
    {
        var h = new FakeCaptureHandle(tag);
        Configure?.Invoke(h);
        Created.Enqueue(h);
        return h;
    }

    public FakeCaptureHandle? LatestFor(string tag) => Created.LastOrDefault(h => h.Tag == tag);
}

internal sealed class FakeOutputHandle : IOutputHandle
{
    private readonly Lock gate = new();
    private CaptureState state = CaptureState.Stopped;
    private int errorCode;

    public string DeviceId { get; }
    public DestinationKind Kind { get; }
    public AudioQueue Queue { get; } = new();
    public bool IsPlaceholder { get; set; }
    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public int DisposeCalls { get; private set; }

    public ManualResetEventSlim? BlockInStart { get; set; }
    public ManualResetEventSlim? StartEntered { get; set; }
    public ManualResetEventSlim? BlockInStop { get; set; }
    public ManualResetEventSlim? StopEntered { get; set; }
    public Exception? ThrowOnStart { get; set; }
    public Exception? ThrowOnStop { get; set; }
    public Exception? ThrowOnStatus { get; set; }
    public ManualResetEventSlim? StatusEntered { get; set; }
    public ManualResetEventSlim? BlockInStatus { get; set; }

    public FakeOutputHandle(string deviceId, DestinationKind kind)
    {
        DeviceId = deviceId;
        Kind = kind;
    }

    public CaptureStatus Status
    {
        get
        {
            StatusEntered?.Set();
            BlockInStatus?.Wait();
            if (ThrowOnStatus is not null)
                throw ThrowOnStatus;
            lock (gate)
                return new CaptureStatus(state, errorCode, 0, 0);
        }
    }

    public ITransferPermit Permit { get; private set; } = null!;
    public Action? OnDispose { get; set; }
    public StopResult Result { get; set; } = StopResult.Success;

    public void Start(ITransferPermit permit)
    {
        Permit = permit;
        StartEntered?.Set();
        BlockInStart?.Wait();

        if (ThrowOnStart is not null)
            throw ThrowOnStart;

        lock (gate)
        {
            StartCalls++;
            state = CaptureState.Running;
            errorCode = 0;
        }
    }

    public StopResult Stop()
    {
        StopEntered?.Set();
        BlockInStop?.Wait();

        lock (gate)
            StopCalls++;

        if (ThrowOnStop is not null)
            throw ThrowOnStop;

        lock (gate)
        {
            if (state is CaptureState.Starting or CaptureState.Running)
                state = CaptureState.Stopped;
        }
        return Result;
    }

    public void SimulateLost(int code = unchecked((int)0x88890004))
    {
        lock (gate)
        {
            state = CaptureState.Lost;
            errorCode = code;
        }
    }

    public void SimulateFailed(int code = unchecked((int)0x80004005))
    {
        lock (gate)
        {
            state = CaptureState.Failed;
            errorCode = code;
        }
    }

    public void Dispose()
    {
        OnDispose?.Invoke();
        lock (gate)
            DisposeCalls++;
    }
}

internal sealed class FakeOutputFactory : IOutputFactory
{
    public ConcurrentQueue<FakeOutputHandle> Created { get; } = new();
    public Action<FakeOutputHandle>? Configure { get; set; }

    public IOutputHandle CreateVirtualMic(string deviceId) => Create(deviceId, DestinationKind.VirtualMic);
    public IOutputHandle CreateEar(string deviceId) => Create(deviceId, DestinationKind.Ear);

    private FakeOutputHandle Create(string deviceId, DestinationKind kind)
    {
        var h = new FakeOutputHandle(deviceId, kind);
        Configure?.Invoke(h);
        Created.Enqueue(h);
        return h;
    }

    public FakeOutputHandle? LatestFor(string deviceId) => Created.LastOrDefault(h => h.DeviceId == deviceId);
}

internal sealed class FakeSourceCatalog : ISourceCatalog
{
    public bool SupportsApps { get; set; } = true;
    public List<Microphone> Microphones { get; } = [];
    public List<PlayingApp> Apps { get; } = [];
    public Exception? ThrowOnGetMicrophones { get; set; }
    public Exception? ThrowOnGetApps { get; set; }
    public Func<ProcessKey, ProcessKey, ProcessRelation>? RelationResolver { get; set; }
    public ManualResetEventSlim? BlockInGetMicrophones { get; set; }
    public ManualResetEventSlim? GetMicrophonesEntered { get; set; }

    public IReadOnlyList<Microphone> GetMicrophones()
    {
        GetMicrophonesEntered?.Set();
        BlockInGetMicrophones?.Wait();
        if (ThrowOnGetMicrophones is not null)
            throw ThrowOnGetMicrophones;
        return [.. Microphones];
    }

    public IReadOnlyList<PlayingApp> GetApps()
    {
        if (!SupportsApps)
            throw new PlatformNotSupportedException();
        if (ThrowOnGetApps is not null)
            throw ThrowOnGetApps;
        return [.. Apps];
    }

    public ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second) =>
        RelationResolver is not null ? RelationResolver(first, second) : ProcessRelation.Unrelated;
}

internal sealed class FakeDestinationCatalog : IDestinationCatalog
{
    public List<OutputDeviceInfo> VirtualMics { get; } = [];
    public List<OutputDeviceInfo> PlaybackDevices { get; } = [];
    public Exception? ThrowOnGetVirtualMics { get; set; }
    public Exception? ThrowOnGetPlaybackDevices { get; set; }

    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics()
    {
        if (ThrowOnGetVirtualMics is not null)
            throw ThrowOnGetVirtualMics;
        return [.. VirtualMics];
    }

    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices()
    {
        if (ThrowOnGetPlaybackDevices is not null)
            throw ThrowOnGetPlaybackDevices;
        return [.. PlaybackDevices];
    }
}

internal sealed class InMemoryPresetStore : IPresetStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);

    public Exception? ThrowOnWrite { get; set; }
    public ManualResetEventSlim? BlockInRead { get; set; }
    public ManualResetEventSlim? ReadEntered { get; set; }

    public void Seed(string name, string json)
    {
        lock (gate)
            files[name] = json;
    }

    public string? GetRaw(string name)
    {
        lock (gate)
            return files.GetValueOrDefault(name);
    }

    public IReadOnlyList<string> ListNames()
    {
        lock (gate)
            return files.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string? ReadJson(string name)
    {
        ReadEntered?.Set();
        BlockInRead?.Wait();
        lock (gate)
            return files.GetValueOrDefault(name);
    }

    public void WriteJsonAtomic(string name, string json)
    {
        if (ThrowOnWrite is not null)
            throw ThrowOnWrite;

        lock (gate)
            files[name] = json;
    }

    public void Delete(string name)
    {
        lock (gate)
            files.Remove(name);
    }
}

internal sealed class TestHarness : IDisposable
{
    public FakeClock Clock { get; } = new();
    public FakeCaptureFactory Captures { get; } = new();
    public FakeOutputFactory Outputs { get; } = new();
    public FakeSourceCatalog SourceCatalog { get; } = new();
    public FakeDestinationCatalog DestCatalog { get; } = new();
    public InMemoryPresetStore Presets { get; } = new();
    public List<FakeEngineTimer> Timers { get; } = [];
    public List<MixEngine> Engines { get; } = [];

    public FakeEngineTimer CurrentTimer => Timers[^1];
    public MixEngine CurrentEngine => Engines[^1];

    public Action<FakeEngineTimer>? ConfigureTimer { get; set; }
    public Action? OnAddOutput { get; set; }
    public Action? OnEnginePlanApply { get; set; }
    public TimeSpan EngineStopTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public AppController Controller { get; }

    public TestHarness(
        Action? onBeforeReconcileStep = null,
        Action? onBeforeRemoveVirtualMic = null,
        Action<TestHarness>? preConfigure = null,
        bool enableMonitorGapStop = false)
    {
        preConfigure?.Invoke(this);

        Controller = new AppController(
            engineFactory: () =>
            {
                var eng = new MixEngine(
                    () =>
                    {
                        var t = new FakeEngineTimer();
                        ConfigureTimer?.Invoke(t);
                        Timers.Add(t);
                        return t;
                    },
                    stopTimeout: EngineStopTimeout,
                    useMmcss: false,
                    onAddOutputBeforePlanSwap: () => OnAddOutput?.Invoke(),
                    onAfterPlanApply: () => OnEnginePlanApply?.Invoke());
                Engines.Add(eng);
                return eng;
            },
            captureFactory: Captures,
            outputFactory: Outputs,
            sourceCatalog: SourceCatalog,
            destinationCatalog: DestCatalog,
            presetStore: Presets,
            clock: Clock,
            onBeforeReconcileStep: onBeforeReconcileStep,
            onBeforeRemoveVirtualMic: onBeforeRemoveVirtualMic,
            enableMonitorGapStop: enableMonitorGapStop);
    }

    public static float[] MakeSine(float freqHz, int blockIndex, float amp)
    {
        var data = new float[MixFormat.BlockFrames];
        for (int n = 0; n < data.Length; n++)
        {
            int frame = blockIndex * MixFormat.BlockFrames + n;
            data[n] = amp * MathF.Sin(2f * MathF.PI * freqHz * frame / MixFormat.SampleRate);
        }
        return data;
    }

    public static float[] MakeConstant(float value, int length = MixFormat.BlockFrames)
    {
        var data = new float[length];
        Array.Fill(data, value);
        return data;
    }

    public static void AssertAllZero(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
            Assert.AreEqual(0f, samples[i], $"Expected 0 at {i}, got {samples[i]}.");
    }

    public static void AssertBitEqual(float[] expected, float[] actual)
    {
        Assert.HasCount(expected.Length, actual);
        for (int i = 0; i < expected.Length; i++)
            Assert.AreEqual(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(actual[i]), $"Bit mismatch at {i}.");
    }

    public void Dispose()
    {
        foreach (FakeEngineTimer t in Timers)
            t.ReleaseHang();
        Controller.Dispose();
    }
}
