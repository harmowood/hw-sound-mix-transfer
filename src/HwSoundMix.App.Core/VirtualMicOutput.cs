using HwSoundMix.Capture;
using HwSoundMix.MicLink;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

internal interface IOutputWaiter
{
    // Returns true if stopHandle was signaled; false if the interval elapsed.
    bool Wait(WaitHandle stopHandle, int milliseconds);
}

internal sealed class WaitHandleOutputWaiter : IOutputWaiter
{
    public static WaitHandleOutputWaiter Instance { get; } = new();

    public bool Wait(WaitHandle stopHandle, int milliseconds) =>
        stopHandle.WaitOne(milliseconds);
}

public enum VirtualMicFailureReason
{
    None,
    InvalidTarget,
    CatalogFailed,
    NoDevice,
    DeviceRemoved,
    VersionMismatch,
    InvalidResponse,
    InUse,
    AccessDenied,
    UnsupportedFormat,
    IoError,
    Stalled,
    CaptureLost
}

internal readonly record struct OverrunCounts(ulong Events, ulong OverrunFrames, ulong MaxEventFrames, ulong SilenceFrames)
{
    public OverrunCounts Merge(OverrunCounts other) =>
        new(Events + other.Events, OverrunFrames + other.OverrunFrames,
            Math.Max(MaxEventFrames, other.MaxEventFrames), SilenceFrames + other.SilenceFrames);
}

// One audio writer and one controller reader (serialized by stateLock). Zero means empty.
// Publish a complete snapshot from the other slot. Never wait for the reader, even at shutdown.
internal sealed class OverrunAccumulator
{
    private readonly OverrunCounts[] slots = new OverrunCounts[2];
    private long sequence, published;

    internal void Add(ulong overrun, ulong silence)
    {
        if (overrun == 0 && silence == 0) return;
        var delta = new OverrunCounts(overrun == 0 ? 0UL : 1UL, overrun, overrun, silence);
        long previous = Volatile.Read(ref published);
        long next = ++sequence;
        ref var slot = ref slots[next & 1];
        slot = previous == 0 ? delta : slots[previous & 1].Merge(delta);
        if (Interlocked.CompareExchange(ref published, next, previous) != previous)
        {
            // The reader took the old batch during Merge. Only this increment remains.
            slot = delta;
            Volatile.Write(ref published, next);
        }
    }

    internal OverrunCounts Take()
    {
        // A reused slot is discarded unless the exact publication is still current.
        // Bound the work even if an unconfirmed worker continues publishing.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            long version = Volatile.Read(ref published);
            if (version == 0) break;
            var counts = slots[version & 1];
            if (Interlocked.CompareExchange(ref published, 0, version) == version) return counts;
        }
        return default;
    }
}

internal sealed class VirtualMicOutput : LiveOutputBase
{
    public const int DefaultTargetQueuedFrames = 1_440;
    public const int PollIntervalMs = 10;
    public const int RefillGapTimeoutMs = 100;
    public const int StallTimeoutMs = 1_000;

    internal const int HResultInvalidArg = unchecked((int)0x80070057);
    internal const int HResultFail = unchecked((int)0x80004005);
    internal const int HResultFileNotFound = unchecked((int)0x80070002);
    internal const int HResultDeviceRemoved = unchecked((int)0x80070651);
    internal const int HResultCaptureEnded = unchecked((int)0xA0040001);
    internal const int HResultTimeout = unchecked((int)0x800705B4);

    private readonly Lock diagLock = new();
    private readonly DestinationKind targetKind;
    private readonly string? deviceId;
    private readonly IDosDeviceQuery dosQuery;
    private readonly Func<MicPort, IMicLinkClient> clientFactory;
    private readonly IOutputWaiter waiter;
    private readonly int targetQueuedFrames;
    private readonly OverrunAccumulator overruns = new();

    internal OverrunCounts TakeOverruns() => overruns.Take();

    // Pre-allocated steady-state buffers (0 bytes allocated per replenishment cycle).
    private readonly float[] readBlock = new float[MixFormat.BlockFrames];
    private readonly short[] pcmBlock = new short[MixFormat.BlockFrames];
    private readonly short[] carryBuffer = new short[MixFormat.BlockFrames];
    private readonly PendingAudioBuffer pendingBuffer = new(MicLinkClient.MaxWriteFrames);

    private VirtualMicFailureReason failureReason;
    private MicLinkError lastMicLinkError;
    private int diagnosticErrorCode;
    private ulong driverSilenceFrames;
    private ulong driverOverrunFrames;
    private long queueDroppedFrames;
    private long queueSilenceFrames;
    private uint? fixedCaptureGeneration;

    public VirtualMicOutput(
        string? deviceId,
        IDosDeviceQuery? dosQuery = null,
        Func<IMicDevice>? openDevice = null,
        IClock? clock = null,
        IOutputWaiter? waiter = null,
        int targetQueuedFrames = DefaultTargetQueuedFrames,
        DestinationKind targetKind = DestinationKind.VirtualMic)
        : this(
            deviceId,
            dosQuery,
            port => openDevice is null ? new MicLinkClient(port) : new MicLinkClient(port, openDevice),
            clock,
            waiter,
            targetQueuedFrames,
            targetKind,
            fromClientFactory: true)
    {
    }

    internal static VirtualMicOutput WithClient(
        string? deviceId,
        IDosDeviceQuery? dosQuery,
        Func<MicPort, IMicLinkClient> clientFactory,
        IClock? clock = null,
        IOutputWaiter? waiter = null,
        int targetQueuedFrames = DefaultTargetQueuedFrames,
        DestinationKind targetKind = DestinationKind.VirtualMic) =>
        new(deviceId, dosQuery, clientFactory, clock, waiter, targetQueuedFrames, targetKind, fromClientFactory: true);

    private VirtualMicOutput(
        string? deviceId,
        IDosDeviceQuery? dosQuery,
        Func<MicPort, IMicLinkClient> clientFactory,
        IClock? clock,
        IOutputWaiter? waiter,
        int targetQueuedFrames,
        DestinationKind targetKind,
        bool fromClientFactory)
        : base(clock, "HwSoundMix.VirtualMic")
    {
        _ = fromClientFactory;
        if (targetQueuedFrames is < 1 or > MicLinkClient.DriverCapacityFrames)
            throw new ArgumentOutOfRangeException(nameof(targetQueuedFrames));

        this.deviceId = deviceId;
        this.targetKind = targetKind;
        this.dosQuery = dosQuery ?? new WindowsDosDeviceQuery();
        this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        this.waiter = waiter ?? WaitHandleOutputWaiter.Instance;
        this.targetQueuedFrames = targetQueuedFrames;
    }

    public VirtualMicFailureReason FailureReason
    {
        get { lock (diagLock) return failureReason; }
    }

    public MicLinkError LastMicLinkError
    {
        get { lock (diagLock) return lastMicLinkError; }
    }

    public ulong DriverSilenceFrames
    {
        get { lock (diagLock) return driverSilenceFrames; }
    }

    public ulong DriverOverrunFrames
    {
        get { lock (diagLock) return driverOverrunFrames; }
    }

    public long QueueDroppedFrames
    {
        get { lock (diagLock) return queueDroppedFrames; }
    }

    public long QueueSilenceFrames
    {
        get { lock (diagLock) return queueSilenceFrames; }
    }

    public uint? FixedCaptureGeneration
    {
        get { lock (diagLock) return fixedCaptureGeneration; }
    }

    // Formatted lazily outside the audio worker thread.
    public string? FailureMessage
    {
        get
        {
            VirtualMicFailureReason reason;
            MicLinkError err;
            lock (diagLock)
            {
                reason = failureReason;
                err = lastMicLinkError;
            }

            if (err.Kind != MicLinkErrorKind.None)
                return err.GetUserMessage();

            return reason switch
            {
                VirtualMicFailureReason.None => null,
                VirtualMicFailureReason.VersionMismatch => "仮想マイクのバージョンが対応していません",
                VirtualMicFailureReason.InvalidResponse => "仮想マイクの応答が正しくありません",
                VirtualMicFailureReason.InUse => "仮想マイクは他のアプリが使用中です",
                VirtualMicFailureReason.AccessDenied => "仮想マイクへのアクセスが拒否されました",
                VirtualMicFailureReason.UnsupportedFormat => "仮想マイクの形式が対応していません",
                VirtualMicFailureReason.NoDevice => "仮想マイクが見つかりません",
                VirtualMicFailureReason.DeviceRemoved => "仮想マイクが取り外されました",
                VirtualMicFailureReason.CaptureLost => "受け手の録音が終了しました",
                VirtualMicFailureReason.Stalled => "仮想マイクへの送信が停滞しました",
                VirtualMicFailureReason.InvalidTarget => "仮想マイクを開けません",
                VirtualMicFailureReason.CatalogFailed => DestinationValidator.VirtualMicQueryFailedMessage,
                _ => "仮想マイクとの通信に失敗しました"
            };
        }
    }

    // Formatted lazily outside the audio worker thread; contains operation name and error code only.
    public string? FailureDetail
    {
        get
        {
            VirtualMicFailureReason reason;
            MicLinkError err;
            int code;
            lock (diagLock)
            {
                reason = failureReason;
                err = lastMicLinkError;
                code = diagnosticErrorCode;
            }

            if (err.Kind != MicLinkErrorKind.None)
                return err.FormatDetail();

            return reason switch
            {
                VirtualMicFailureReason.None => null,
                VirtualMicFailureReason.InvalidTarget => $"ValidateTarget failed (InvalidTarget, error={code})",
                VirtualMicFailureReason.CatalogFailed => $"QueryDosDevice failed (CatalogFailed, error={code})",
                VirtualMicFailureReason.NoDevice => $"QueryDosDevice failed (NoDevice, error={code})",
                VirtualMicFailureReason.CaptureLost => $"CaptureState failed (CaptureLost, error={code})",
                VirtualMicFailureReason.Stalled => $"Refill failed (Stalled, error={code})",
                _ => $"VirtualMic failed ({reason}, error={code})"
            };
        }
    }

    internal Action? OnAfterConnect { get; set; }
    internal Action? OnAfterInitialSilence { get; set; }
    internal Action<int>? OnAfterCycle { get; set; }

    protected override StopResult RunAfterRegistered(LiveOutputContext context)
    {
        if (!context.ShouldContinue())
            return StopResult.Success;

        if (!ValidateOpenTarget(context, out MicPort port))
            return StopResult.Success;

        if (!context.ShouldContinue())
            return StopResult.Success;

        IMicLinkClient client = clientFactory(port);
        StopResult closeResult = StopResult.Success;
        try
        {
            RunSession(context, client);
        }
        finally
        {
            try
            {
                // Close handle immediately without draining so the driver empties its queue.
                client.Dispose();
            }
            catch (Exception ex)
            {
                context.MarkFailed(ex.HResult);
                closeResult = StopResult.Failure(ex);
            }
        }

        return closeResult;
    }

    private bool ValidateOpenTarget(LiveOutputContext context, out MicPort port)
    {
        port = default;
        if (targetKind != DestinationKind.VirtualMic || DestinationValidator.ResolveVirtualMic(deviceId) is not { } mic)
        {
            RecordFailure(VirtualMicFailureReason.InvalidTarget, MicLinkError.None, 87);
            context.MarkFailed(HResultInvalidArg);
            return false;
        }

        // Always query the fixed DOS device name, never concatenating user/preset input.
        DosDeviceQueryResult query = dosQuery.Query(mic.Id);
        switch (query.Status)
        {
            case DosDeviceQueryStatus.Found when string.Equals(
                query.FirstTarget,
                mic.Target,
                StringComparison.Ordinal):
                port = mic.Port;
                return true;

            case DosDeviceQueryStatus.NotFound:
                RecordFailure(VirtualMicFailureReason.NoDevice, MicLinkError.None, query.ErrorCode != 0 ? query.ErrorCode : 2);
                context.MarkLost(HResultFileNotFound);
                return false;

            case DosDeviceQueryStatus.Found:
                RecordFailure(VirtualMicFailureReason.InvalidTarget, MicLinkError.None, query.ErrorCode);
                context.MarkFailed(HResultFail);
                return false;

            default:
                int hr = query.ErrorCode > 0 ? HResultFromWin32(query.ErrorCode) : HResultFail;
                RecordFailure(VirtualMicFailureReason.CatalogFailed, MicLinkError.None, query.ErrorCode);
                context.MarkFailed(hr);
                return false;
        }
    }

    private void RunSession(LiveOutputContext context, IMicLinkClient client)
    {
        MicStatus status;
        try
        {
            if (!client.TryConnect(context.ShouldContinue, out status))
                return;
        }
        catch (MicLinkException ex)
        {
            HandleMicLinkError(context, ex.Error);
            return;
        }

        // Flush any stale samples immediately after opening.
        context.Queue.Flush();
        OnAfterConnect?.Invoke();

        if (!context.ShouldContinue())
            return;

        // Wait for the first capturing=1 reply (including CONNECT reply) without writing any audio.
        if (!status.Capturing)
        {
            context.SetWaitingForCapture();
            while (!status.Capturing)
            {
                if (waiter.Wait(context.StopWaitHandle, PollIntervalMs) || !context.ShouldContinue())
                    return;

                try
                {
                    status = client.Status();
                }
                catch (MicLinkException ex)
                {
                    HandleMicLinkError(context, ex.Error);
                    return;
                }

                if (!context.ShouldContinue())
                    return;
            }
        }

        uint generation = status.Generation;
        lock (diagLock)
            fixedCaptureGeneration = generation;

        // Generation fixed -> flush, transition to Running, and set engine start boundary.
        context.MarkRunningAndSignalStart();

        if (!context.ShouldContinue())
            return;

        IClock clock = context.Clock;
        long frequency = clock.Frequency;

        bool hasFirstAccept = false;
        ulong baselineSilence = 0;
        ulong baselineOverrun = 0;
        ulong lastConsumed = status.Consumed;
        bool stallTracking = false;
        long stallStartTicks = 0;

        int carryOffset = 0;
        int carryCount = 0;
        long carryCreatedTicks = 0;

        pendingBuffer.Clear();

        long lastRefillTicks = clock.GetTimestamp();

        // Initial fill with silence up to targetQueuedFrames (e.g. 1,440 frames = 30 ms).
        int initialNeed = Math.Min(MicLinkClient.MaxWriteFrames, Math.Max(0, targetQueuedFrames - status.Queued));
        if (initialNeed > 0)
        {
            long nowTicks = clock.GetTimestamp();
            pendingBuffer.AppendSilence(initialNeed, nowTicks);

            if (!TryPermittedWrite(context, client, generation, pendingBuffer.GetFrontSpan(initialNeed), out status))
                return;

            lastRefillTicks = nowTicks;
            UpdateDriverDeltas(context, status, ref hasFirstAccept, ref baselineSilence, ref baselineOverrun);

            if (!IsSameCapture(status, generation))
            {
                MarkCaptureLost(context);
                return;
            }

            pendingBuffer.ConsumeFront(status.Accepted);

            if (UpdateAndCheckStall(status, nowTicks, frequency, ref lastConsumed, ref stallTracking, ref stallStartTicks))
            {
                MarkStalled(context);
                return;
            }
        }

        OnAfterInitialSilence?.Invoke();

        // Steady-state ~10 ms replenishment loop (never catches up missed ticks in a burst).
        int cycle = 0;
        while (true)
        {
            if (waiter.Wait(context.StopWaitHandle, PollIntervalMs) || !context.ShouldContinue())
                return;

            try
            {
                status = client.Status();
            }
            catch (MicLinkException ex)
            {
                HandleMicLinkError(context, ex.Error);
                return;
            }

            long nowTicks = clock.GetTimestamp();
            UpdateDriverDeltas(context, status, ref hasFirstAccept, ref baselineSilence, ref baselineOverrun);

            // Evaluate capture loss on the retrieved reply BEFORE checking cancellation so concurrent stop + loss records Lost.
            if (!IsSameCapture(status, generation))
            {
                MarkCaptureLost(context);
                return;
            }

            if (!context.ShouldContinue())
                return;

            if (UpdateAndCheckStall(status, nowTicks, frequency, ref lastConsumed, ref stallTracking, ref stallStartTicks))
            {
                MarkStalled(context);
                return;
            }

            int need = Math.Min(MicLinkClient.MaxWriteFrames, Math.Max(0, targetQueuedFrames - status.Queued));
            if (need > 0)
            {
                // If replenishment was interrupted for >= 100 ms, discard carry/pending and flush queue before refilling.
                if (IsElapsedAtLeastMs(nowTicks - lastRefillTicks, frequency, RefillGapTimeoutMs))
                {
                    pendingBuffer.Clear();
                    carryOffset = 0;
                    carryCount = 0;
                    context.Queue.Flush();
                }
                else
                {
                    pendingBuffer.DropExpired(nowTicks, frequency, RefillGapTimeoutMs);

                    if (carryCount > 0 && IsElapsedAtLeastMs(nowTicks - carryCreatedTicks, frequency, RefillGapTimeoutMs))
                    {
                        carryOffset = 0;
                        carryCount = 0;
                    }
                }

                if (pendingBuffer.TotalFrames < need && carryCount > 0)
                {
                    int fromCarry = Math.Min(carryCount, need - pendingBuffer.TotalFrames);
                    pendingBuffer.Append(carryBuffer.AsSpan(carryOffset, fromCarry), carryCreatedTicks);
                    carryOffset += fromCarry;
                    carryCount -= fromCarry;
                    if (carryCount == 0)
                        carryOffset = 0;
                }

                while (pendingBuffer.TotalFrames < need)
                {
                    context.Queue.Read(readBlock);
                    SampleConverter.ToInt16(readBlock, pcmBlock);

                    int take = Math.Min(MixFormat.BlockFrames, need - pendingBuffer.TotalFrames);
                    pendingBuffer.Append(pcmBlock.AsSpan(0, take), nowTicks);

                    if (take < MixFormat.BlockFrames)
                    {
                        int leftover = MixFormat.BlockFrames - take;
                        pcmBlock.AsSpan(take, leftover).CopyTo(carryBuffer.AsSpan(0, leftover));
                        carryOffset = 0;
                        carryCount = leftover;
                        carryCreatedTicks = nowTicks;
                    }
                }

                if (!TryPermittedWrite(context, client, generation, pendingBuffer.GetFrontSpan(need), out status))
                    return;

                lastRefillTicks = nowTicks;
                UpdateDriverDeltas(context, status, ref hasFirstAccept, ref baselineSilence, ref baselineOverrun);

                if (!IsSameCapture(status, generation))
                {
                    MarkCaptureLost(context);
                    return;
                }

                pendingBuffer.ConsumeFront(status.Accepted);

                if (UpdateAndCheckStall(status, nowTicks, frequency, ref lastConsumed, ref stallTracking, ref stallStartTicks))
                {
                    MarkStalled(context);
                    return;
                }
            }

            cycle++;
            OnAfterCycle?.Invoke(cycle);
        }
    }

    private bool TryPermittedWrite(
        LiveOutputContext context,
        IMicLinkClient client,
        uint generation,
        ReadOnlySpan<short> samples,
        out MicStatus status)
    {
        status = default;
        if (!context.ShouldContinue())
            return false;

        if (!context.TryBeginTransfer())
            return false;

        try
        {
            status = client.Write(generation, samples);
            return true;
        }
        catch (MicLinkException ex)
        {
            // Never retry an indeterminate write.
            HandleMicLinkError(context, ex.Error);
            return false;
        }
        finally
        {
            context.EndTransfer();
        }
    }

    private void UpdateDriverDeltas(
        LiveOutputContext context,
        MicStatus status,
        ref bool hasFirstAccept,
        ref ulong baselineSilence,
        ref ulong baselineOverrun)
    {
        if (!hasFirstAccept && status.Accepted > 0)
        {
            hasFirstAccept = true;
            baselineSilence = status.Silence;
            baselineOverrun = status.Overrun;
        }

        ulong silenceDelta = hasFirstAccept ? status.Silence - baselineSilence : 0;
        ulong overrunDelta = hasFirstAccept ? status.Overrun - baselineOverrun : 0;
        // These counters have a single writer. Subtract the previous good reply (STATUS or WRITE)
        // before updating the existing lifetime totals. No additional diagLock acquisition.
        overruns.Add(overrunDelta - driverOverrunFrames, silenceDelta - driverSilenceFrames);
        QueueStats qs = context.Queue.Stats;

        lock (diagLock)
        {
            driverSilenceFrames = silenceDelta;
            driverOverrunFrames = overrunDelta;
            queueDroppedFrames = qs.DroppedFrames;
            queueSilenceFrames = qs.SilenceFrames;
        }

        long totalDropped = SaturatingAdd(qs.DroppedFrames, overrunDelta);
        long totalSilence = SaturatingAdd(qs.SilenceFrames, silenceDelta);
        context.UpdateCounters(totalDropped, totalSilence);
    }

    private static bool UpdateAndCheckStall(
        MicStatus status,
        long nowTicks,
        long frequency,
        ref ulong lastConsumed,
        ref bool stallTracking,
        ref long stallStartTicks)
    {
        bool advanced = status.Consumed > lastConsumed;
        lastConsumed = status.Consumed;

        if (status.Queued == 0)
        {
            stallTracking = false;
            return false;
        }

        if (!stallTracking || advanced)
        {
            stallTracking = true;
            stallStartTicks = nowTicks;
            return false;
        }

        return IsElapsedAtLeastMs(nowTicks - stallStartTicks, frequency, StallTimeoutMs);
    }

    private void HandleMicLinkError(LiveOutputContext context, MicLinkError error)
    {
        VirtualMicFailureReason reason = error.Kind switch
        {
            MicLinkErrorKind.VersionMismatch => VirtualMicFailureReason.VersionMismatch,
            MicLinkErrorKind.InvalidResponse => VirtualMicFailureReason.InvalidResponse,
            MicLinkErrorKind.InUse => VirtualMicFailureReason.InUse,
            MicLinkErrorKind.AccessDenied => VirtualMicFailureReason.AccessDenied,
            MicLinkErrorKind.UnsupportedFormat => VirtualMicFailureReason.UnsupportedFormat,
            MicLinkErrorKind.NoDevice => VirtualMicFailureReason.NoDevice,
            MicLinkErrorKind.DeviceRemoved => VirtualMicFailureReason.DeviceRemoved,
            _ => VirtualMicFailureReason.IoError
        };

        RecordFailure(reason, error, error.NativeErrorCode);
        if (error.IsLost)
            context.MarkLost(error.HResult);
        else
            context.MarkFailed(error.HResult);
    }

    private void MarkCaptureLost(LiveOutputContext context)
    {
        RecordFailure(VirtualMicFailureReason.CaptureLost, MicLinkError.None, 0);
        context.MarkLost(HResultCaptureEnded);
    }

    private void MarkStalled(LiveOutputContext context)
    {
        RecordFailure(VirtualMicFailureReason.Stalled, MicLinkError.None, 1460);
        context.MarkFailed(HResultTimeout);
    }

    private void RecordFailure(VirtualMicFailureReason reason, MicLinkError micError, int code)
    {
        lock (diagLock)
        {
            failureReason = reason;
            lastMicLinkError = micError;
            diagnosticErrorCode = code;
        }
    }

    private static bool IsSameCapture(MicStatus status, uint generation) =>
        status.Capturing && status.Generation == generation;

    private static bool IsElapsedAtLeastMs(long elapsedTicks, long frequency, long thresholdMs) =>
        elapsedTicks >= 0 && (Int128)elapsedTicks * 1_000 >= (Int128)frequency * thresholdMs;

    private static long SaturatingAdd(long a, ulong b)
    {
        ulong ua = a > 0 ? (ulong)a : 0;
        if (b >= (ulong)long.MaxValue - ua)
            return long.MaxValue;
        return (long)(ua + b);
    }

    private static int HResultFromWin32(int code) =>
        unchecked((int)(0x80070000u | ((uint)code & 0xFFFFu)));

    // Pre-allocated chunked audio buffer that tracks each chunk's original creation timestamp with 0 steady-state allocations.
    private sealed class PendingAudioBuffer(int capacity)
    {
        private struct Chunk
        {
            public int Length;
            public long CreatedTicks;
        }

        private readonly short[] samples = new short[capacity];
        private readonly Chunk[] chunks = new Chunk[capacity];
        private int totalFrames;
        private int chunkCount;

        public int TotalFrames => totalFrames;

        public void Clear()
        {
            totalFrames = 0;
            chunkCount = 0;
        }

        public ReadOnlySpan<short> GetFrontSpan(int count) => samples.AsSpan(0, count);

        public void AppendSilence(int count, long createdTicks)
        {
            if (count <= 0)
                return;

            samples.AsSpan(totalFrames, count).Clear();
            AppendChunk(count, createdTicks);
            totalFrames += count;
        }

        public void Append(ReadOnlySpan<short> data, long createdTicks)
        {
            if (data.IsEmpty)
                return;

            data.CopyTo(samples.AsSpan(totalFrames, data.Length));
            AppendChunk(data.Length, createdTicks);
            totalFrames += data.Length;
        }

        public void DropExpired(long nowTicks, long frequency, long timeoutMs)
        {
            int dropChunks = 0;
            int dropFrames = 0;
            while (dropChunks < chunkCount &&
                   IsElapsedAtLeastMs(nowTicks - chunks[dropChunks].CreatedTicks, frequency, timeoutMs))
            {
                dropFrames += chunks[dropChunks].Length;
                dropChunks++;
            }

            if (dropChunks == 0)
                return;

            if (dropChunks == chunkCount)
            {
                Clear();
                return;
            }

            int remainingFrames = totalFrames - dropFrames;
            samples.AsSpan(dropFrames, remainingFrames).CopyTo(samples.AsSpan(0, remainingFrames));

            int remainingChunks = chunkCount - dropChunks;
            chunks.AsSpan(dropChunks, remainingChunks).CopyTo(chunks.AsSpan(0, remainingChunks));

            totalFrames = remainingFrames;
            chunkCount = remainingChunks;
        }

        public void ConsumeFront(int accepted)
        {
            if (accepted <= 0)
                return;

            if (accepted >= totalFrames)
            {
                Clear();
                return;
            }

            int remainingFrames = totalFrames - accepted;
            samples.AsSpan(accepted, remainingFrames).CopyTo(samples.AsSpan(0, remainingFrames));
            totalFrames = remainingFrames;

            int leftToConsume = accepted;
            int dropChunks = 0;
            while (dropChunks < chunkCount && leftToConsume >= chunks[dropChunks].Length)
            {
                leftToConsume -= chunks[dropChunks].Length;
                dropChunks++;
            }

            if (dropChunks > 0)
            {
                int remainingChunks = chunkCount - dropChunks;
                chunks.AsSpan(dropChunks, remainingChunks).CopyTo(chunks.AsSpan(0, remainingChunks));
                chunkCount = remainingChunks;
            }

            if (leftToConsume > 0 && chunkCount > 0)
                chunks[0].Length -= leftToConsume;
        }

        private void AppendChunk(int length, long createdTicks)
        {
            if (chunkCount > 0 && chunks[chunkCount - 1].CreatedTicks == createdTicks)
            {
                chunks[chunkCount - 1].Length += length;
                return;
            }

            chunks[chunkCount++] = new Chunk { Length = length, CreatedTicks = createdTicks };
        }
    }
}
