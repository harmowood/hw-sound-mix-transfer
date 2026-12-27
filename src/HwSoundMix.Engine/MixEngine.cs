using HwSoundMix.Mixing;

namespace HwSoundMix.Engine;

public sealed class MixEngine : IDisposable
{
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(5);

    private readonly Lock opLock = new();
    private readonly Lock statusLock = new();
    private readonly Mixer mixer = new(MixFormat.MaxSources, MixFormat.MaxOutputs);
    private readonly float[] inputBuffer = new float[MixFormat.MaxSources * MixFormat.BlockFrames];
    private readonly float[] outputBuffer = new float[MixFormat.MaxOutputs * MixFormat.BlockFrames];
    private readonly int[] appliedOutputGen = new int[MixFormat.MaxOutputs];
    private readonly long[] sourcePeakState = new long[MixFormat.MaxSources];
    private readonly long[] outputPeakState = new long[MixFormat.MaxOutputs];
    private readonly SourceSlot[] sourceSlots = new SourceSlot[MixFormat.MaxSources];
    private readonly OutputSlot[] outputSlots = new OutputSlot[MixFormat.MaxOutputs];
    private readonly Func<IEngineTimer> timerFactory;
    private readonly TimeSpan stopTimeout;
    private readonly bool useMmcss;
    private readonly Action? onFailAfterMark;
    private readonly Action? onAddOutputBeforePlanSwap;
    private readonly Action? onAfterPlanApply;
    private readonly Action? onAfterReadPlan;

    private MixSettings currentSettings = new(MixFormat.MaxSources, MixFormat.MaxOutputs);
    private EnginePlan currentPlan;
    private int nextSourceGeneration;
    private int nextOutputGeneration;

    private EngineState state = EngineState.Stopped;
    private int errorCode;
    private long blocks;
    private long skippedBlocks;
    private double lastDelayMs;
    private double maxDelayMs;
    private bool stopRequested;
    private bool failedMark;
    private bool disposed;
    private bool poisoned;

    private Thread? workerThread;
    private IEngineTimer? runTimer;

    public MixEngine()
        : this(CreateDefaultTimer, DefaultStopTimeout, useMmcss: true)
    {
    }

    internal MixEngine(
        Func<IEngineTimer> timerFactory,
        TimeSpan? stopTimeout = null,
        bool useMmcss = false,
        Action? onFailAfterMark = null,
        Action? onAddOutputBeforePlanSwap = null,
        Action? onAfterPlanApply = null,
        Action? onAfterReadPlan = null)
    {
        this.timerFactory = timerFactory;
        this.stopTimeout = stopTimeout ?? DefaultStopTimeout;
        this.useMmcss = useMmcss;
        this.onFailAfterMark = onFailAfterMark;
        this.onAddOutputBeforePlanSwap = onAddOutputBeforePlanSwap;
        this.onAfterPlanApply = onAfterPlanApply;
        this.onAfterReadPlan = onAfterReadPlan;
        currentPlan = BuildPlan();
    }

    public EngineStatus Status
    {
        get
        {
            lock (statusLock)
                return new EngineStatus(state, errorCode, blocks, skippedBlocks, lastDelayMs, maxDelayMs);
        }
    }

    public bool AutoReduce
    {
        get
        {
            lock (opLock)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return currentSettings.AutoReduce;
            }
        }
        set
        {
            lock (opLock)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                ThrowIfPoisoned();
                currentSettings = currentSettings.WithAutoReduce(value);
                PublishPlan(BuildPlan());
            }
        }
    }

    public SourceId AddSource(AudioQueue queue)
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfPoisoned();
            ArgumentNullException.ThrowIfNull(queue);
            EnsureNotRegistered(queue);

            int slot = FindFreeSourceSlot();
            if (slot < 0)
                throw new InvalidOperationException("No free source slots available.");

            int gen = ++nextSourceGeneration;
            sourceSlots[slot] = new SourceSlot(queue, gen);
            currentSettings = ClearSourceRoutes(currentSettings, slot);
            PublishPlan(BuildPlan());
            return new SourceId(slot, gen);
        }
    }

    public void RemoveSource(SourceId source)
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfPoisoned();
            ValidateSource(source);

            sourceSlots[source.Slot] = default;
            currentSettings = ClearSourceRoutes(currentSettings, source.Slot);
            PublishPlan(BuildPlan());
        }
    }

    public OutputId AddOutput(AudioQueue queue)
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfPoisoned();
            ArgumentNullException.ThrowIfNull(queue);
            EnsureNotRegistered(queue);

            int slot = FindFreeOutputSlot();
            if (slot < 0)
                throw new InvalidOperationException("No free output slots available.");

            bool shouldStart;
            lock (statusLock)
                shouldStart = state == EngineState.Running && !failedMark;

            int session = shouldStart ? queue.Start() : 0;
            onAddOutputBeforePlanSwap?.Invoke();

            int gen = ++nextOutputGeneration;
            outputSlots[slot] = new OutputSlot(queue, gen, session);
            currentSettings = ClearOutputRoutes(currentSettings, slot);
            EnginePlan newPlan = BuildPlan();

            bool needStop;
            lock (statusLock)
            {
                Volatile.Write(ref currentPlan, newPlan);
                needStop = shouldStart && (state != EngineState.Running || failedMark);
            }

            if (needStop)
                queue.Stop();

            return new OutputId(slot, gen);
        }
    }

    public void RemoveOutput(OutputId output)
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfPoisoned();
            ValidateOutput(output);

            AudioQueue queue = outputSlots[output.Slot].Queue!;
            outputSlots[output.Slot] = default;
            currentSettings = ClearOutputRoutes(currentSettings, output.Slot);
            PublishPlan(BuildPlan());
            queue.Stop();
        }
    }

    public Route GetRoute(SourceId source, OutputId output)
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ValidateSource(source);
            ValidateOutput(output);
            return currentSettings[source.Slot, output.Slot];
        }
    }

    public void SetRoute(SourceId source, OutputId output, Route route)
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfPoisoned();
            ValidateSource(source);
            ValidateOutput(output);

            MixSettings next = currentSettings.With(source.Slot, output.Slot, route);
            currentSettings = next;
            PublishPlan(BuildPlan());
        }
    }

    public void SetRoutes(OutputId output, ReadOnlySpan<(SourceId Source, Route Route)> routes)
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfPoisoned();
            ValidateOutput(output);

            var defaultRoute = new Route(false, 1f, false);
            Span<bool> seen = stackalloc bool[MixFormat.MaxSources];
            Span<Route> desired = stackalloc Route[MixFormat.MaxSources];
            desired.Fill(defaultRoute);

            for (int i = 0; i < routes.Length; i++)
            {
                (SourceId source, Route route) = routes[i];
                ValidateSource(source);
                if (seen[source.Slot])
                    throw new ArgumentException("Duplicate source ID in routes.", nameof(routes));
                if (!float.IsFinite(route.Gain) || route.Gain < 0f || route.Gain > MixFormat.MaxGain)
                    throw new ArgumentOutOfRangeException(nameof(routes), "Route gain must be finite and within [0, MaxGain].");

                seen[source.Slot] = true;
                desired[source.Slot] = route;
            }

            MixSettings next = currentSettings;
            for (int s = 0; s < MixFormat.MaxSources; s++)
            {
                if (next[s, output.Slot] != desired[s])
                    next = next.With(s, output.Slot, desired[s]);
            }

            currentSettings = next;
            PublishPlan(BuildPlan());
        }
    }

    public float TakeSourcePeak(SourceId source)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);

        EnginePlan plan = Volatile.Read(ref currentPlan);
        if ((uint)source.Slot >= (uint)MixFormat.MaxSources ||
            source.Generation <= 0 ||
            plan.Sources[source.Slot].Generation != source.Generation)
        {
            throw new ArgumentException("Invalid or removed source ID.", nameof(source));
        }

        return TakePeak(sourcePeakState, source.Slot, source.Generation);
    }

    public float TakeOutputPeak(OutputId output)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);

        EnginePlan plan = Volatile.Read(ref currentPlan);
        if ((uint)output.Slot >= (uint)MixFormat.MaxOutputs ||
            output.Generation <= 0 ||
            plan.Outputs[output.Slot].Generation != output.Generation)
        {
            throw new ArgumentException("Invalid or removed output ID.", nameof(output));
        }

        return TakePeak(outputPeakState, output.Slot, output.Generation);
    }

    public OutputStats GetStats(OutputId output)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);

        EnginePlan plan = Volatile.Read(ref currentPlan);
        if ((uint)output.Slot >= (uint)MixFormat.MaxOutputs ||
            output.Generation <= 0 ||
            plan.Outputs[output.Slot].Generation != output.Generation)
        {
            throw new ArgumentException("Invalid or removed output ID.", nameof(output));
        }

        if (Volatile.Read(ref appliedOutputGen[output.Slot]) != output.Generation)
            return new OutputStats(1f, 0);

        return mixer.GetStats(output.Slot);
    }

    public void Start()
    {
        lock (opLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfPoisoned();

            lock (statusLock)
            {
                if (state == EngineState.Running)
                    return;
            }

            if (workerThread is not null)
            {
                if (!workerThread.Join(stopTimeout))
                {
                    MarkTimedOut();
                    throw new TimeoutException("Timed out waiting for the previous engine thread to exit.");
                }

                workerThread = null;
                runTimer?.Dispose();
                runTimer = null;
            }

            IEngineTimer timer = timerFactory();
            bool opened;
            int openError;
            try
            {
                opened = timer.TryOpen(out openError);
            }
            catch (Exception ex)
            {
                opened = false;
                openError = ex.HResult;
            }

            if (!opened)
            {
                timer.Dispose();
                lock (statusLock)
                {
                    state = EngineState.Failed;
                    errorCode = openError;
                    blocks = 0;
                    skippedBlocks = 0;
                    lastDelayMs = 0;
                    maxDelayMs = 0;
                }
                return;
            }

            mixer.Reset();
            mixer.Apply(currentSettings);
            Array.Clear(inputBuffer);

            for (int s = 0; s < MixFormat.MaxSources; s++)
            {
                sourceSlots[s].Queue?.Flush();
                Interlocked.Exchange(ref sourcePeakState[s], PackPeak(sourceSlots[s].Generation, 0));
            }

            for (int o = 0; o < MixFormat.MaxOutputs; o++)
            {
                if (outputSlots[o].Queue is { } outQueue)
                {
                    int session = outQueue.Start();
                    outputSlots[o] = outputSlots[o] with { Session = session };
                }

                Volatile.Write(ref appliedOutputGen[o], outputSlots[o].Generation);
                Interlocked.Exchange(ref outputPeakState[o], PackPeak(outputSlots[o].Generation, 0));
            }

            EnginePlan initialPlan = BuildPlan();
            runTimer = timer;

            lock (statusLock)
            {
                Volatile.Write(ref currentPlan, initialPlan);
                state = EngineState.Running;
                errorCode = 0;
                blocks = 0;
                skippedBlocks = 0;
                lastDelayMs = 0;
                maxDelayMs = 0;
                stopRequested = false;
                failedMark = false;
            }

            var thread = new Thread(() => RunWorker(timer, initialPlan))
            {
                IsBackground = true,
                Name = "HwSoundMix.Engine"
            };
            workerThread = thread;
            thread.Start();
        }
    }

    public void Stop()
    {
        lock (opLock)
        {
            if (disposed || poisoned)
                return;

            StopLocked(throwOnTimeout: true);
        }
    }

    public void Dispose()
    {
        lock (opLock)
        {
            if (disposed)
                return;

            if (!poisoned)
                StopLocked(throwOnTimeout: false);

            Volatile.Write(ref disposed, true);
        }
    }

    private void StopLocked(bool throwOnTimeout)
    {
        for (int o = 0; o < MixFormat.MaxOutputs; o++)
            outputSlots[o].Queue?.Stop();

        lock (statusLock)
        {
            stopRequested = true;
            runTimer?.SignalStop();
        }

        if (workerThread is not null)
        {
            if (!workerThread.Join(stopTimeout))
            {
                MarkTimedOut();
                if (throwOnTimeout)
                    throw new TimeoutException("Timed out waiting for the engine thread to stop.");
                return;
            }

            workerThread = null;
            runTimer?.Dispose();
            runTimer = null;
        }

        lock (statusLock)
        {
            if (state == EngineState.Running)
            {
                state = EngineState.Stopped;
                errorCode = 0;
            }
        }
    }

    private void RunWorker(IEngineTimer timer, EnginePlan initialPlan)
    {
        nint mmcssHandle = 0;
        if (useMmcss && OperatingSystem.IsWindows())
        {
            uint taskIndex = 0;
            mmcssHandle = Win32Native.AvSetMmThreadCharacteristicsW("Audio", ref taskIndex);
        }

        try
        {
            EnginePlan lastPlan = initialPlan;
            long freq = timer.Frequency;
            long startTimestamp = timer.GetTimestamp();
            long nextBlockIndex = 0;

            while (!IsStopRequested())
            {
                long scheduledTicks = startTimestamp + (long)(((Int128)nextBlockIndex * freq) / 100);
                long now = timer.GetTimestamp();

                while (now < scheduledTicks)
                {
                    TimerWaitResult waitResult = timer.WaitUntil(scheduledTicks, out int waitError);
                    if (waitResult == TimerWaitResult.StopRequested)
                        return;
                    if (waitResult == TimerWaitResult.Failed)
                    {
                        FailWorker(waitError);
                        return;
                    }

                    now = timer.GetTimestamp();
                }

                if (IsStopRequested())
                    return;

                long delayTicks = now - scheduledTicks;
                if (delayTicks < 0)
                    delayTicks = 0;
                double delayMs = (double)delayTicks * 1000.0 / freq;

                long skipped = 0;
                long candidateSkip = (long)(((Int128)delayTicks * 100) / freq);
                if (candidateSkip >= 2)
                {
                    skipped = candidateSkip;
                    nextBlockIndex += skipped;
                }

                EnginePlan plan = Volatile.Read(ref currentPlan);
                onAfterReadPlan?.Invoke();
                if (!ReferenceEquals(plan, lastPlan))
                {
                    ApplyPlanChanges(lastPlan, plan);
                    lastPlan = plan;
                    onAfterPlanApply?.Invoke();
                }

                if (skipped > 0)
                {
                    mixer.Reset();
                    for (int s = 0; s < MixFormat.MaxSources; s++)
                        plan.Sources[s].Queue?.Flush();
                }

                for (int s = 0; s < MixFormat.MaxSources; s++)
                {
                    SourceSlot srcSlot = plan.Sources[s];
                    Span<float> slice = inputBuffer.AsSpan(s * MixFormat.BlockFrames, MixFormat.BlockFrames);
                    if (srcSlot.Queue is not null)
                    {
                        srcSlot.Queue.Read(slice);
                        RecordPeak(sourcePeakState, s, srcSlot.Generation, ComputeSanitizedPeak(slice));
                    }
                    else
                    {
                        slice.Clear();
                    }
                }

                mixer.Process(inputBuffer, outputBuffer);

                for (int o = 0; o < MixFormat.MaxOutputs; o++)
                {
                    OutputSlot outSlot = plan.Outputs[o];
                    if (outSlot.Queue is not null)
                    {
                        Span<float> outSlice = outputBuffer.AsSpan(o * MixFormat.BlockFrames, MixFormat.BlockFrames);
                        outSlot.Queue.Write(outSlot.Session, outSlice);
                        RecordPeak(outputPeakState, o, outSlot.Generation, ComputeSanitizedPeak(outSlice));
                    }
                }

                nextBlockIndex++;

                lock (statusLock)
                {
                    blocks++;
                    skippedBlocks += skipped;
                    lastDelayMs = delayMs;
                    if (delayMs > maxDelayMs)
                        maxDelayMs = delayMs;
                }
            }
        }
        catch (Exception ex)
        {
            FailWorker(ex.HResult);
        }
        finally
        {
            if (mmcssHandle != 0 && OperatingSystem.IsWindows())
                Win32Native.AvRevertMmThreadCharacteristics(mmcssHandle);
        }
    }

    private void ApplyPlanChanges(EnginePlan prev, EnginePlan next)
    {
        for (int s = 0; s < MixFormat.MaxSources; s++)
        {
            if (prev.Sources[s].Generation != next.Sources[s].Generation)
            {
                mixer.ResetSource(s);
                next.Sources[s].Queue?.Flush();
                Interlocked.Exchange(ref sourcePeakState[s], PackPeak(next.Sources[s].Generation, 0));
            }
        }

        for (int o = 0; o < MixFormat.MaxOutputs; o++)
        {
            if (prev.Outputs[o].Generation != next.Outputs[o].Generation)
            {
                mixer.ResetOutput(o);
                Volatile.Write(ref appliedOutputGen[o], next.Outputs[o].Generation);
                Interlocked.Exchange(ref outputPeakState[o], PackPeak(next.Outputs[o].Generation, 0));
            }
        }

        mixer.Apply(next.Settings);
    }

    private void FailWorker(int hr)
    {
        EnginePlan latestPlan;
        lock (statusLock)
        {
            failedMark = true;
            latestPlan = currentPlan;
        }

        onFailAfterMark?.Invoke();

        for (int o = 0; o < MixFormat.MaxOutputs; o++)
            latestPlan.Outputs[o].Queue?.Stop();

        lock (statusLock)
        {
            if (stopRequested)
                return;

            state = EngineState.Failed;
            errorCode = hr;
        }
    }

    private bool IsStopRequested() => Volatile.Read(ref stopRequested);

    private void MarkTimedOut()
    {
        poisoned = true;
        lock (statusLock)
        {
            state = EngineState.Failed;
            errorCode = Win32Native.ErrorTimeoutHr;
        }
    }

    private void ThrowIfPoisoned()
    {
        if (poisoned)
            throw new InvalidOperationException("This MixEngine can no longer be modified or started after a timeout.");
    }

    private void PublishPlan(EnginePlan plan)
    {
        lock (statusLock)
            Volatile.Write(ref currentPlan, plan);
    }

    private EnginePlan BuildPlan() =>
        new((SourceSlot[])sourceSlots.Clone(), (OutputSlot[])outputSlots.Clone(), currentSettings);

    private void EnsureNotRegistered(AudioQueue queue)
    {
        for (int s = 0; s < MixFormat.MaxSources; s++)
        {
            if (ReferenceEquals(sourceSlots[s].Queue, queue))
                throw new ArgumentException("AudioQueue is already registered as a source.", nameof(queue));
        }

        for (int o = 0; o < MixFormat.MaxOutputs; o++)
        {
            if (ReferenceEquals(outputSlots[o].Queue, queue))
                throw new ArgumentException("AudioQueue is already registered as an output.", nameof(queue));
        }
    }

    private int FindFreeSourceSlot()
    {
        for (int s = 0; s < MixFormat.MaxSources; s++)
        {
            if (sourceSlots[s].Queue is null)
                return s;
        }

        return -1;
    }

    private int FindFreeOutputSlot()
    {
        for (int o = 0; o < MixFormat.MaxOutputs; o++)
        {
            if (outputSlots[o].Queue is null)
                return o;
        }

        return -1;
    }

    private void ValidateSource(SourceId source)
    {
        if ((uint)source.Slot >= (uint)MixFormat.MaxSources ||
            source.Generation <= 0 ||
            sourceSlots[source.Slot].Generation != source.Generation)
        {
            throw new ArgumentException("Invalid or removed source ID.", nameof(source));
        }
    }

    private void ValidateOutput(OutputId output)
    {
        if ((uint)output.Slot >= (uint)MixFormat.MaxOutputs ||
            output.Generation <= 0 ||
            outputSlots[output.Slot].Generation != output.Generation)
        {
            throw new ArgumentException("Invalid or removed output ID.", nameof(output));
        }
    }

    private static MixSettings ClearSourceRoutes(MixSettings settings, int source)
    {
        var defaultRoute = new Route(false, 1f, false);
        for (int o = 0; o < MixFormat.MaxOutputs; o++)
        {
            if (settings[source, o] != defaultRoute)
                settings = settings.With(source, o, defaultRoute);
        }

        return settings;
    }

    private static MixSettings ClearOutputRoutes(MixSettings settings, int output)
    {
        var defaultRoute = new Route(false, 1f, false);
        for (int s = 0; s < MixFormat.MaxSources; s++)
        {
            if (settings[s, output] != defaultRoute)
                settings = settings.With(s, output, defaultRoute);
        }

        return settings;
    }

    private static long PackPeak(int generation, int peakBits) =>
        ((long)generation << 32) | (uint)peakBits;

    private static float ComputeSanitizedPeak(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float sample = samples[i];
            if (!float.IsFinite(sample))
                continue;

            float abs = MathF.Abs(sample);
            if (abs > peak)
                peak = abs;
        }

        return peak;
    }

    private static void RecordPeak(long[] peakState, int slot, int generation, float blockPeak)
    {
        if (blockPeak <= 0f)
            return;

        int newBits = BitConverter.SingleToInt32Bits(blockPeak);
        long observed = Interlocked.Read(ref peakState[slot]);
        while (true)
        {
            int obsGen = (int)(observed >> 32);
            int obsBits = (int)observed;
            if (obsGen == generation && newBits <= obsBits)
                return;

            long desired = PackPeak(generation, newBits);
            long prev = Interlocked.CompareExchange(ref peakState[slot], desired, observed);
            if (prev == observed)
                return;

            observed = prev;
        }
    }

    private static float TakePeak(long[] peakState, int slot, int generation)
    {
        long observed = Interlocked.Read(ref peakState[slot]);
        while (true)
        {
            int obsGen = (int)(observed >> 32);
            if (obsGen != generation)
                return 0f;

            int obsBits = (int)observed;
            if (obsBits == 0)
                return 0f;

            long desired = PackPeak(generation, 0);
            long prev = Interlocked.CompareExchange(ref peakState[slot], desired, observed);
            if (prev == observed)
                return BitConverter.Int32BitsToSingle(obsBits);

            observed = prev;
        }
    }

    private static IEngineTimer CreateDefaultTimer() =>
        OperatingSystem.IsWindows() ? new WindowsEngineTimer() : new PortableEngineTimer();

    private readonly record struct SourceSlot(AudioQueue? Queue, int Generation);
    private readonly record struct OutputSlot(AudioQueue? Queue, int Generation, int Session);

    private sealed class EnginePlan(SourceSlot[] sources, OutputSlot[] outputs, MixSettings settings)
    {
        public readonly SourceSlot[] Sources = sources;
        public readonly OutputSlot[] Outputs = outputs;
        public readonly MixSettings Settings = settings;
    }
}
