using HwSoundMix.Engine;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

internal sealed class EarOutput : LiveOutputBase
{
    private const int BytesPerStereoFloatFrame = 8;

    private readonly string deviceId;
    private readonly Func<IRenderStream> streamFactory;
    private readonly Func<OutputBlockReader> readerFactory;

    public EarOutput(
        string deviceId,
        Func<IRenderStream>? streamFactory = null,
        IClock? clock = null,
        Func<OutputBlockReader>? readerFactory = null)
        : base(clock, "HwSoundMix.EarOutput")
    {
        this.deviceId = deviceId ?? string.Empty;
        this.streamFactory = streamFactory ?? (() => new WindowsRenderStream());
        this.readerFactory = readerFactory ?? (() => new OutputBlockReader());
    }

    // StopResult can fail independently of the terminal render state. Read only after Stop.
    internal FailureStage CleanupFailureStage { get; private set; } = FailureStage.Stop;

    // Optional test hooks (null in production, zero allocation when unused).
    internal Action? OnAfterFillBeforePermit { get; set; }
    internal Action? OnAfterInitialPrefillBeforeStart { get; set; }

    protected override StopResult RunAfterRegistered(LiveOutputContext context)
    {
        if (!DestinationValidator.IsValidDeviceId(deviceId))
        {
            context.MarkFailed(RenderNative.EInvalidArg, FailureStage.Open);
            return StopResult.Success;
        }

        if (!context.ShouldContinue())
            return StopResult.Success;

        IRenderStream stream = streamFactory();
        bool started = false;
        StopResult cleanupResult = StopResult.Success;

        try
        {
            RunSession(stream, context, ref started);
        }
        catch (Exception ex)
        {
            context.MarkFailed(ex.HResult != 0 ? ex.HResult : RenderNative.EFail);
        }
        finally
        {
            cleanupResult = CleanupStream(stream, context, started);
        }

        return cleanupResult;
    }

    private void RunSession(IRenderStream stream, LiveOutputContext context, ref bool started)
    {
        RenderStreamOpenRequest openRequest = RenderStreamOpenRequest.CreateDefault(deviceId);
        RenderOpResult openResult = stream.Open(openRequest);
        if (!openResult.Succeeded)
        {
            MarkFailure(context, openResult, FailureStage.Open);
            return;
        }

        if (!context.ShouldContinue())
            return;

        RenderOpResult initialState = stream.GetState();
        if (!initialState.Succeeded)
        {
            MarkFailure(context, initialState, FailureStage.GetState);
            return;
        }

        RenderOpResult sizeResult = stream.GetBufferSize(out int bufferFrames);
        if (!sizeResult.Succeeded)
        {
            MarkFailure(context, sizeResult, FailureStage.GetBufferSize);
            return;
        }

        if (bufferFrames <= 0 || (long)bufferFrames * BytesPerStereoFloatFrame > int.MaxValue)
        {
            context.MarkFailed(RenderNative.EInvalidArg, FailureStage.GetBufferSize);
            return;
        }

        OutputBlockReader reader;
        try
        {
            reader = readerFactory();
        }
        catch (Exception ex)
        {
            context.MarkFailed(ex.HResult != 0 ? ex.HResult : RenderNative.EFail);
            return;
        }

        // Initial silence prefill before Start.
        RenderOpResult initialPadResult = stream.GetCurrentPadding(out int initialPadding);
        if (!initialPadResult.Succeeded)
        {
            MarkFailure(context, initialPadResult, FailureStage.InitialPadding);
            return;
        }

        if (initialPadding < 0 || initialPadding > bufferFrames)
        {
            context.MarkFailed(RenderNative.EUnexpected, FailureStage.InitialPadding);
            return;
        }

        int initialFree = bufferFrames - initialPadding;
        if (initialFree > 0)
        {
            if (TryFillAndReleaseBuffer(
                    stream,
                    context,
                    reader: null,
                    framesRequested: initialFree,
                    isInitialSilence: true,
                    clockFrequency: 0,
                    stallTimeoutTicks: 0,
                    lastProgressTicks: 0,
                    lastRefillBaselineTicks: 0) != BufferCommitOutcome.Committed)
            {
                return;
            }
        }

        OnAfterInitialPrefillBeforeStart?.Invoke();

        if (!context.ShouldContinue())
            return;

        RenderOpResult preStartState = stream.GetState();
        if (!preStartState.Succeeded)
        {
            MarkFailure(context, preStartState, FailureStage.GetState);
            return;
        }

        if (!context.ShouldContinue())
            return;

        if (!context.TryBeginTransfer())
            return;

        RenderOpResult startResult;
        try
        {
            startResult = stream.Start();
        }
        finally
        {
            context.EndTransfer();
        }

        if (!startResult.Succeeded)
        {
            MarkFailure(context, startResult, FailureStage.Start);
            return;
        }

        started = true;

        if (!context.ShouldContinue())
            return;

        IClock clock = context.Clock;
        long freq = clock.Frequency;
        long monitorIntervalTicks = Math.Max(1L, freq / 10); // 100 ms
        long stallTimeoutTicks = Math.Max(1L, freq);         // 1,000 ms
        long startTicks = clock.GetTimestamp();
        long lastProgressTicks = startTicks;
        long lastRefillBaselineTicks = startTicks;
        long nextMonitorDeadline = startTicks + monitorIntervalTicks;
        reader.Reset(startTicks);

        context.MarkRunningAndSignalStart();

        while (context.ShouldContinue())
        {
            long now = clock.GetTimestamp();
            if (!CheckDeadlines(
                    stream,
                    context,
                    now,
                    monitorIntervalTicks,
                    stallTimeoutTicks,
                    lastProgressTicks,
                    ref nextMonitorDeadline))
            {
                return;
            }

            int timeoutMs = ComputeWaitTimeoutMs(
                now,
                freq,
                nextMonitorDeadline,
                lastProgressTicks + stallTimeoutTicks);

            RenderWaitResult waitResult = stream.Wait(context.StopWaitHandle, timeoutMs);
            if (waitResult == RenderWaitResult.StopRequested || !context.ShouldContinue())
                return;

            if (waitResult == RenderWaitResult.Error)
            {
                int waitError = stream.LastWaitError != 0 ? stream.LastWaitError : RenderNative.EFail;
                context.MarkFailed(waitError, FailureStage.WaitError);
                return;
            }

            // Always evaluate monotonic deadlines BEFORE handling any render event.
            now = clock.GetTimestamp();
            if (!CheckDeadlines(
                    stream,
                    context,
                    now,
                    monitorIntervalTicks,
                    stallTimeoutTicks,
                    lastProgressTicks,
                    ref nextMonitorDeadline))
            {
                return;
            }

            if (waitResult == RenderWaitResult.TimedOut)
                continue;

            if (!context.ShouldContinue())
                return;

            RenderOpResult padResult = stream.GetCurrentPadding(out int paddingFrames);
            if (!padResult.Succeeded)
            {
                MarkFailure(context, padResult, FailureStage.GetCurrentPadding);
                return;
            }

            if (paddingFrames < 0 || paddingFrames > bufferFrames)
            {
                context.MarkFailed(RenderNative.EUnexpected, FailureStage.GetCurrentPadding);
                return;
            }

            if (!context.ShouldContinue())
                return;

            // Re-read clock after querying the device so monitor/stall deadlines and the
            // 100 ms refill-gap check cannot be bypassed if time advanced during GetCurrentPadding.
            now = clock.GetTimestamp();
            if (!CheckDeadlines(
                    stream,
                    context,
                    now,
                    monitorIntervalTicks,
                    stallTimeoutTicks,
                    lastProgressTicks,
                    ref nextMonitorDeadline))
            {
                return;
            }

            int freeFrames = bufferFrames - paddingFrames;
            if (freeFrames == 0)
                continue;

            if (reader.CheckRefillGap(context.Queue, now, freq))
                lastRefillBaselineTicks = now;

            if (!context.ShouldContinue())
                return;

            BufferCommitOutcome commitOutcome = TryFillAndReleaseBuffer(
                stream,
                context,
                reader,
                freeFrames,
                isInitialSilence: false,
                clockFrequency: freq,
                stallTimeoutTicks: stallTimeoutTicks,
                lastProgressTicks: lastProgressTicks,
                lastRefillBaselineTicks: lastRefillBaselineTicks);

            if (commitOutcome == BufferCommitOutcome.AbortedStopOrFailure)
                return;

            if (commitOutcome == BufferCommitOutcome.AbortedStallDeadline)
            {
                if (!context.ShouldContinue())
                    return;

                // Buffer has already been returned unused via ReleaseBuffer(0, false).
                // Probe device state and close while NOT holding a render buffer.
                long stallNow = clock.GetTimestamp();
                _ = CheckDeadlines(
                    stream,
                    context,
                    stallNow,
                    monitorIntervalTicks,
                    stallTimeoutTicks,
                    lastProgressTicks,
                    ref nextMonitorDeadline);
                return;
            }

            if (commitOutcome == BufferCommitOutcome.AbortedRefillGap)
            {
                if (!context.ShouldContinue())
                    return;

                // Buffer has already been returned unused via ReleaseBuffer(0, false).
                // Re-check monitor/stall deadlines and flush remainder + queue while NOT holding a render buffer.
                long gapNow = clock.GetTimestamp();
                if (!CheckDeadlines(
                        stream,
                        context,
                        gapNow,
                        monitorIntervalTicks,
                        stallTimeoutTicks,
                        lastProgressTicks,
                        ref nextMonitorDeadline))
                {
                    return;
                }

                if (reader.CheckRefillGap(context.Queue, gapNow, freq))
                    lastRefillBaselineTicks = gapNow;
                continue;
            }

            long progressNow = clock.GetTimestamp();
            lastProgressTicks = progressNow;
            lastRefillBaselineTicks = progressNow;
            reader.RecordRefill(progressNow);

            QueueStats stats = context.Queue.Stats;
            context.UpdateCounters(stats.DroppedFrames, stats.SilenceFrames);
        }
    }

    private StopResult CleanupStream(IRenderStream stream, LiveOutputContext context, bool started)
    {
        bool stopConfirmed = !started;
        int stopFailureCode = 0;

        if (started)
        {
            RenderOpResult stopRes;
            try
            {
                stopRes = stream.Stop();
            }
            catch (Exception ex)
            {
                stopRes = RenderOpResult.Fail(ex.HResult != 0 ? ex.HResult : RenderNative.EFail);
            }

            RenderOpResult resetRes;
            try
            {
                resetRes = stream.Reset();
            }
            catch (Exception ex)
            {
                resetRes = RenderOpResult.Fail(ex.HResult != 0 ? ex.HResult : RenderNative.EFail);
            }

            // Record device loss independently of release confirmation so a stream invalidated
            // during Stop/Reset stays Lost (NeedsReselect) instead of falling back to Stopped.
            if (stopRes.IsLost || resetRes.IsLost)
            {
                int lostHr = stopRes.IsLost
                    ? (stopRes.HResult != 0 ? stopRes.HResult : RenderNative.AudclntDeviceInvalidated)
                    : (resetRes.HResult != 0 ? resetRes.HResult : RenderNative.AudclntDeviceInvalidated);
                context.MarkLost(lostHr, FailureStage.StopReset);
            }

            // Confirmed if Stop and Reset both succeeded, or failed specifically due to stream invalidation.
            // A plain API failure (e.g. E_FAIL) is NOT proof that the stream stopped.
            bool stopOkOrInvalidated = stopRes.Succeeded || stopRes.IsLost;
            bool resetOkOrInvalidated = resetRes.Succeeded || resetRes.IsLost;
            stopConfirmed = stopOkOrInvalidated && resetOkOrInvalidated;
            if (!stopConfirmed)
            {
                stopFailureCode = !stopOkOrInvalidated
                    ? (stopRes.HResult != 0 ? stopRes.HResult : RenderNative.EFail)
                    : (resetRes.HResult != 0 ? resetRes.HResult : RenderNative.EFail);
            }
        }

        RenderReleaseResult releaseResult;
        try
        {
            releaseResult = stream.ReleaseAll();
        }
        catch (Exception ex)
        {
            releaseResult = RenderReleaseResult.Incomplete(ex.HResult != 0 ? ex.HResult : RenderNative.EFail);
        }

        if (stopConfirmed && releaseResult.AllReleased)
            return StopResult.Success;

        CleanupFailureStage = !stopConfirmed ? FailureStage.StopReset : FailureStage.ReleaseAll;
        int err = !stopConfirmed
            ? stopFailureCode
            : (releaseResult.ErrorCode != 0 ? releaseResult.ErrorCode : RenderNative.EFail);
        return new StopResult(StopOutcome.Failed, err);
    }

    private enum BufferCommitOutcome
    {
        Committed,
        AbortedStopOrFailure,
        AbortedStallDeadline,
        AbortedRefillGap
    }

    private BufferCommitOutcome TryFillAndReleaseBuffer(
        IRenderStream stream,
        LiveOutputContext context,
        OutputBlockReader? reader,
        int framesRequested,
        bool isInitialSilence,
        long clockFrequency,
        long stallTimeoutTicks,
        long lastProgressTicks,
        long lastRefillBaselineTicks)
    {
        if (!context.ShouldContinue())
            return BufferCommitOutcome.AbortedStopOrFailure;

        RenderOpResult getResult = stream.GetBuffer(framesRequested, out Span<float> stereoBuffer);
        if (!getResult.Succeeded)
        {
            MarkFailure(context, getResult, isInitialSilence ? FailureStage.InitialFill : FailureStage.GetBuffer);
            return BufferCommitOutcome.AbortedStopOrFailure;
        }

        bool releaseAttempted = false;
        BufferCommitOutcome outcome = BufferCommitOutcome.AbortedStopOrFailure;
        try
        {
            outcome = FillAndCommitAcquiredBuffer(
                stream,
                context,
                reader,
                stereoBuffer,
                framesRequested,
                isInitialSilence,
                clockFrequency,
                stallTimeoutTicks,
                lastProgressTicks,
                lastRefillBaselineTicks,
                ref releaseAttempted);
        }
        catch (Exception ex)
        {
            context.MarkFailed(ex.HResult != 0 ? ex.HResult : RenderNative.EFail);
            outcome = BufferCommitOutcome.AbortedStopOrFailure;
        }
        finally
        {
            if (!releaseAttempted)
            {
                releaseAttempted = true;
                if (!ReleaseUnusedBuffer(stream, context))
                    outcome = BufferCommitOutcome.AbortedStopOrFailure;
            }
        }

        return outcome;
    }

    private BufferCommitOutcome FillAndCommitAcquiredBuffer(
        IRenderStream stream,
        LiveOutputContext context,
        OutputBlockReader? reader,
        Span<float> stereoBuffer,
        int framesRequested,
        bool isInitialSilence,
        long clockFrequency,
        long stallTimeoutTicks,
        long lastProgressTicks,
        long lastRefillBaselineTicks,
        ref bool releaseAttempted)
    {
        int expectedSamples = checked(framesRequested * 2);
        if (stereoBuffer.Length != expectedSamples)
        {
            context.MarkFailed(RenderNative.EUnexpected, isInitialSilence ? FailureStage.InitialFill : FailureStage.GetBuffer);
            return BufferCommitOutcome.AbortedStopOrFailure;
        }

        if (!context.ShouldContinue())
            return BufferCommitOutcome.AbortedStopOrFailure;

        bool allSilent;
        if (isInitialSilence)
        {
            stereoBuffer.Clear();
            allSilent = true;
        }
        else
        {
            reader!.FillStereo(context.Queue, stereoBuffer, out allSilent);
            OnAfterFillBeforePermit?.Invoke();
        }

        // Stop / permit revocation ALWAYS takes priority over monotonic deadlines.
        if (!context.ShouldContinue())
            return BufferCommitOutcome.AbortedStopOrFailure;

        // Re-check monotonic stall and refill-gap deadlines right before commit.
        // If exceeded during GetBuffer or fill, return the buffer unused in finally
        // and perform device probing / queue flushing only after releasing the buffer.
        if (!isInitialSilence)
        {
            long commitNow = context.Clock.GetTimestamp();
            if (commitNow - lastProgressTicks >= stallTimeoutTicks)
                return BufferCommitOutcome.AbortedStallDeadline;

            if (IsRefillGapExceeded(commitNow, lastRefillBaselineTicks, clockFrequency))
                return BufferCommitOutcome.AbortedRefillGap;
        }

        if (!context.TryBeginTransfer())
            return BufferCommitOutcome.AbortedStopOrFailure;

        RenderOpResult relResult;
        try
        {
            releaseAttempted = true;
            relResult = stream.ReleaseBuffer(framesRequested, silent: allSilent);
        }
        finally
        {
            context.EndTransfer();
        }

        if (!relResult.Succeeded)
        {
            MarkFailure(context, relResult, isInitialSilence ? FailureStage.InitialFill : FailureStage.ReleaseBuffer);
            return BufferCommitOutcome.AbortedStopOrFailure;
        }

        return BufferCommitOutcome.Committed;
    }

    private static bool IsRefillGapExceeded(long nowTicks, long lastRefillBaselineTicks, long clockFrequency)
    {
        if (clockFrequency <= 0)
            return false;

        long elapsed = nowTicks - lastRefillBaselineTicks;
        return elapsed > 0 && (Int128)elapsed * 1_000 >= (Int128)clockFrequency * 100;
    }

    private static bool ReleaseUnusedBuffer(IRenderStream stream, LiveOutputContext context)
    {
        try
        {
            RenderOpResult rel0 = stream.ReleaseBuffer(0, silent: false);
            if (!rel0.Succeeded)
            {
                MarkFailure(context, rel0, FailureStage.ReleaseBuffer);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            context.MarkFailed(ex.HResult != 0 ? ex.HResult : RenderNative.EFail);
            return false;
        }
    }

    private static bool CheckDeadlines(
        IRenderStream stream,
        LiveOutputContext context,
        long nowTicks,
        long monitorIntervalTicks,
        long stallTimeoutTicks,
        long lastProgressTicks,
        ref long nextMonitorDeadline)
    {
        if (nowTicks - lastProgressTicks >= stallTimeoutTicks)
        {
            RenderOpResult probe = stream.GetState();
            if (!probe.Succeeded)
                MarkFailure(context, probe, FailureStage.GetState);
            else
                context.MarkFailed(RenderNative.ErrorTimeout, FailureStage.StallTimeout);
            return false;
        }

        if (nowTicks >= nextMonitorDeadline)
        {
            RenderOpResult stateRes = stream.GetState();
            if (!stateRes.Succeeded)
            {
                MarkFailure(context, stateRes, FailureStage.GetState);
                return false;
            }

            long elapsedPast = nowTicks - nextMonitorDeadline;
            long steps = (elapsedPast / monitorIntervalTicks) + 1;
            nextMonitorDeadline += steps * monitorIntervalTicks;
        }

        return true;
    }

    private static int ComputeWaitTimeoutMs(
        long nowTicks,
        long clockFrequency,
        long nextMonitorDeadline,
        long stallDeadline)
    {
        long earliest = Math.Min(nextMonitorDeadline, stallDeadline);
        long remainingTicks = earliest - nowTicks;
        if (remainingTicks <= 0 || clockFrequency <= 0)
            return 0;

        Int128 ms = ((Int128)remainingTicks * 1_000 + clockFrequency - 1) / clockFrequency;
        if (ms <= 0)
            return 0;
        return ms > int.MaxValue ? int.MaxValue : (int)ms;
    }

    private static void MarkFailure(LiveOutputContext context, RenderOpResult result, FailureStage stage)
    {
        int hr = result.HResult != 0
            ? result.HResult
            : (result.IsLost ? RenderNative.AudclntDeviceInvalidated : RenderNative.EFail);

        if (result.IsLost)
            context.MarkLost(hr, stage);
        else
            context.MarkFailed(hr, stage);
    }
}
