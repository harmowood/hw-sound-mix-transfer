using System.Collections.Concurrent;
using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class EarOutputPr3Tests
{
    private const float UnwrittenSentinel = -999.25f;

    [TestMethod]
    [DataRow("Open")]
    [DataRow("GetState")]
    [DataRow("GetBufferSize")]
    [DataRow("InitialPadding")]
    [DataRow("InitialFill")]
    [DataRow("Start")]
    [DataRow("WaitError")]
    [DataRow("StallTimeout")]
    [DataRow("GetCurrentPadding")]
    [DataRow("GetBuffer")]
    [DataRow("ReleaseBuffer")]
    [DataRow("StopReset")]
    [DataRow("StopReset", true)]
    [DataRow("ReleaseAll")]
    [DataRow("Exception")]
    public void Diagnostics_ReportEarFailureOnceAcrossPollAndStop(string stage, bool lost = false)
    {
        var clock = new FakeClock();
        var stream = new FakeRenderStream(clock, 480);
        int hr = lost ? RenderNative.AudclntDeviceInvalidated : unchecked((int)0x80070005);
        RenderOpResult failure = lost ? RenderOpResult.Lost(hr) : RenderOpResult.Fail(hr);
        switch (stage)
        {
            case "Open": stream.OpenResult = failure; break;
            case "GetState": stream.GetStateResult = failure; break;
            case "GetBufferSize": stream.BufferSizeResult = failure; break;
            case "InitialPadding": stream.GetCurrentPaddingResultProvider = (_, _) => failure; break;
            case "InitialFill": stream.GetBufferResultProvider = (_, _) => failure; break;
            case "Start": stream.StartResult = failure; break;
            case "GetCurrentPadding":
                stream.GetCurrentPaddingResultProvider = (_, started) => started ? failure : RenderOpResult.Ok;
                break;
            case "GetBuffer":
                stream.GetBufferResultProvider = (_, started) => started ? failure : RenderOpResult.Ok;
                break;
            case "ReleaseBuffer":
                stream.ReleaseBufferResultProvider = (_, _, started) => started ? failure : RenderOpResult.Ok;
                break;
            case "StopReset": stream.ResetResult = failure; break;
            case "ReleaseAll": stream.ReleaseAllResult = RenderReleaseResult.Incomplete(hr); break;
            case "StallTimeout": hr = RenderNative.ErrorTimeout; break;
            case "Exception": stream.PaddingValueProvider = (_, _) => throw new UnauthorizedAccessException(); break;
        }

        var entries = new ConcurrentQueue<FailureEvent>();
        var ear = new EarOutput("ear-private", () => stream, clock);
        var factory = new DelegateOutputFactory(_ => ear, _ => throw new InvalidOperationException());
        bool stopping = stage is "StopReset" or "ReleaseAll";
        using (var controller = new AppController(
            () => new MixEngine(() => new FakeEngineTimer()), new FakeCaptureFactory(), factory,
            new FakeSourceCatalog(), new FakeDestinationCatalog(), new InMemoryPresetStore(), clock,
            diagnostics: new DiagnosticLog(write: entries.Enqueue)))
        {
            Assert.IsTrue(controller.AddDestination(new OutputDeviceInfo(
                "ear-private", "Private device", DestinationKind.Ear, false)).Succeeded);
            controller.StartCheck();
            controller.WaitForReconcileIdle();
            if (stopping)
            {
                stream.WaitForWaitEntryCount(1);
                controller.StopAll();
            }
            else
            {
                if (stage is "WaitError" or "StallTimeout" or "GetCurrentPadding" or "GetBuffer" or "ReleaseBuffer")
                {
                    stream.WaitForWaitEntryCount(1);
                    if (stage == "WaitError") stream.TriggerWaitError(hr);
                    else if (stage == "StallTimeout")
                    {
                        clock.AdvanceMs(1000);
                        stream.TriggerTimeout();
                    }
                    else stream.TriggerRenderEvent();
                }
                WaitUntil(() => !ear.HasActiveWorker);
                controller.Poll();
                controller.Poll();
            }
            controller.WaitForReconcileIdle();
        }

        FailureEvent entry = entries.Single();
        Assert.AreEqual(DiagnosticTarget.Ear, entry.Target);
        Assert.AreEqual(stage, entry.Stage.ToString());
        Assert.AreEqual(hr, entry.ErrorCode);
        Assert.AreEqual(lost ? CaptureState.Lost : CaptureState.Failed, entry.State);
        Assert.AreEqual(stopping ? AppMode.Stopped : AppMode.Checking, entry.Mode);
    }

    [TestMethod]
    public void Cond04_OpenRequestMatchesWasapiSharedConvertSpecAndRejectsInvalidCapacities()
    {
        // 1. Verify exact WASAPI shared-mode & auto-convert request parameters on a valid stream.
        var clock = new FakeClock();
        var validStream = new FakeRenderStream(clock, bufferFrames: 480);
        using (var ear = new EarOutput("{0.0.0.00000000}.{ear-1}", () => validStream, clock))
        {
            var permit = CreateActivePermit();
            ear.Start(permit);
            validStream.WaitForStartCount(1);
            Assert.IsTrue(validStream.LastOpenRequest.HasValue);
            RenderStreamOpenRequest req = validStream.LastOpenRequest.Value;

            Assert.AreEqual("{0.0.0.00000000}.{ear-1}", req.DeviceId);
            Assert.AreEqual(RenderNative.AudclntShareModeShared, req.ShareMode);
            Assert.AreEqual(
                RenderNative.AudclntStreamFlagsEventCallback |
                RenderNative.AudclntStreamFlagsAutoConvertPcm |
                RenderNative.AudclntStreamFlagsSrcDefaultQuality,
                req.StreamFlags);
            Assert.AreEqual(0L, req.BufferDurationHns);
            Assert.AreEqual(0L, req.PeriodicityHns);
            Assert.AreEqual(48_000, req.SampleRate);
            Assert.AreEqual(2, req.Channels);
            Assert.AreEqual(32, req.BitsPerSample);
            Assert.AreEqual(8, req.BlockAlign);
            Assert.AreEqual(384_000, req.AvgBytesPerSec);

            StopResult stop = ear.Stop();
            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(1, validStream.StopCount);
            Assert.AreEqual(1, validStream.ResetCount);
            Assert.AreEqual(1, validStream.ReleaseAllCount);
            Assert.IsFalse(validStream.CrossThreadViolation);
        }

        // 2. Reject invalid buffer sizes: 0, negative, byte multiplication overflow.
        foreach (int badFrames in new[] { 0, -1, int.MaxValue / 4 })
        {
            var s = new FakeRenderStream(clock, bufferFrames: badFrames);
            using var ear = new EarOutput("ear-bad-size", () => s, clock);
            ear.Start(CreateActivePermit());
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome, $"badFrames={badFrames} should confirm cleanup.");
            Assert.AreEqual(CaptureState.Failed, ear.Status.State, $"badFrames={badFrames} must fail.");
            Assert.AreEqual(0, s.StartCount, $"badFrames={badFrames} must not start.");
            Assert.AreEqual(1, s.ReleaseAllCount, $"badFrames={badFrames} must release on owner thread.");
            Assert.IsFalse(s.CrossThreadViolation);
        }

        // 3. Reject workspace allocation failure (OOM) without starting.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            using var ear = new EarOutput(
                "ear-oom",
                () => s,
                clock,
                readerFactory: () => throw new OutOfMemoryException("Simulated workspace OOM"));
            ear.Start(CreateActivePermit());
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(0, s.StartCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 4. Unsupported format during Open fails cleanly without retrying exclusive mode or another device.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480)
            {
                OpenResult = RenderOpResult.Fail(RenderNative.AudclntUnsupportedFormat)
            };
            using var ear = new EarOutput("ear-unsupported", () => s, clock);
            ear.Start(CreateActivePermit());
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(RenderNative.AudclntUnsupportedFormat, ear.Status.ErrorCode);
            Assert.AreEqual(1, s.OpenCount, "Must not fall back to exclusive mode or another device.");
            Assert.AreEqual(0, s.StartCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 5. Invalid device IDs are rejected before Open.
        foreach (string badId in new[] { "", "   ", "ear\0bad" })
        {
            int factoryCalls = 0;
            using var ear = new EarOutput(badId, () => { factoryCalls++; return new FakeRenderStream(clock, 480); }, clock);
            ear.Start(CreateActivePermit());
            WaitUntil(() => !ear.HasActiveWorker);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(0, factoryCalls);
        }
    }

    [TestMethod]
    public void Cond04_CapacitiesAndFreeSizes_SequentialOrderRemainderStereoSanitizationAndFlags()
    {
        var clock = new FakeClock();
        // Capacity 960, varying free spaces: 1, 239, 480, 721, 0 (P==B), 0 (P==B), 240, 720, 480.
        int[] freeSequence = [1, 239, 480, 721, 0, 0, 240, 720, 480];
        int padCall = 0;

        var stream = new FakeRenderStream(clock, bufferFrames: 960)
        {
            FillSentinelBeforeGetBuffer = true,
            RecordReleasedAudio = true,
            PaddingValueProvider = (int capacity, bool started) =>
            {
                if (!started)
                    return 0; // initial prefill: P = 0 -> free = 960
                int free = padCall < freeSequence.Length ? freeSequence[padCall++] : 480;
                return capacity - free;
            }
        };

        using var ear = new EarOutput("ear-seq", () => stream, clock);
        int session = ear.Queue.Start();

        ear.Start(CreateActivePermit());
        stream.WaitForStartCount(1);
        stream.WaitForWaitEntryCount(1);

        // Initial silence prefill must have happened once with silent=true and all zeros (no sentinel left).
        Assert.AreEqual(1, stream.GetBufferCount);
        Assert.AreEqual(1, stream.ReleaseBufferCount);
        Assert.AreEqual(1, stream.SilentFlagReleaseCount);
        Assert.IsFalse(stream.UnwrittenSentinelViolation);

        // Feed 5 blocks (2,400 frames = 1+239+480+721+240+719 -> plus 1 extra frame, total 2,401 frames).
        // Include special sanitization values at known indices:
        // idx 0: NaN -> 0
        // idx 1: +Inf -> 0
        // idx 2: -Inf -> 0
        // idx 3: 1.75f -> 1.0f
        // idx 4: -2.25f -> -1.0f
        // idx 5: -0.0f -> 0.0f
        // idx 6..2399: (idx % 1000 + 1) * 0.0005f
        const int totalInputFrames = 2400; // 5 * 480
        var rawInput = new float[totalInputFrames];
        var expected = new float[totalInputFrames];
        for (int i = 0; i < totalInputFrames; i++)
        {
            float v = i switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                2 => float.NegativeInfinity,
                3 => 1.75f,
                4 => -2.25f,
                5 => -0.0f,
                _ => ((i % 1000) + 1) * 0.0005f
            };
            rawInput[i] = v;
            expected[i] = i switch
            {
                0 or 1 or 2 or 5 => 0f,
                3 => 1f,
                4 => -1f,
                _ => v
            };
        }

        ear.Queue.Write(session, rawInput);

        // Trigger render events for every entry in freeSequence (including duplicate 0-free P==B events).
        int expectedWaits = 1;
        for (int i = 0; i < freeSequence.Length; i++)
        {
            clock.AdvanceMs(5);
            stream.TriggerRenderEvent();
            expectedWaits++;
            stream.WaitForWaitEntryCount(expectedWaits);
        }

        StopResult stop = ear.Stop();
        Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
        Assert.IsFalse(stream.CrossThreadViolation);
        Assert.IsFalse(stream.DoubleGetViolation);
        Assert.IsFalse(stream.DoubleReleaseViolation);
        Assert.IsFalse(stream.UnwrittenSentinelViolation);
        Assert.IsFalse(stream.StereoMismatchViolation);
        Assert.IsFalse(stream.NonFiniteOrRangeViolation);
        Assert.AreEqual(stream.GetBufferCount, stream.ReleaseBufferCount);

        // Total released after initial prefill: 1 + 239 + 480 + 721 + 0 + 0 + 240 + 720 + 480 = 2,881 frames.
        // First 960 frames were initial prefill (silent), followed by 2,400 input frames, followed by 481 silent underrun frames.
        int prefillFrames = 960;
        int totalPostStartFrames = 1 + 239 + 480 + 721 + 240 + 720 + 480;
        Assert.AreEqual(prefillFrames + totalPostStartFrames, stream.RecordedLeft.Count);

        for (int i = 0; i < totalInputFrames; i++)
        {
            Assert.AreEqual(expected[i], stream.RecordedLeft[prefillFrames + i], 1e-6f, $"Mismatch at frame {i}");
        }

        // Remaining 481 frames after the 2,400 input frames must be 0 (underrun silence, never replaying input).
        for (int i = totalInputFrames; i < totalPostStartFrames; i++)
        {
            Assert.AreEqual(0f, stream.RecordedLeft[prefillFrames + i], $"Expected silence at post-input frame {i}");
        }

        // Check silent flag behavior:
        // Event 0: 1 frame (idx 0 = NaN -> 0) -> ALL SILENT -> silent flag true!
        // Event 1: 239 frames (contains non-zero) -> silent flag false!
        // Event 2 (480), 3 (721), 6 (240): non-zero -> silent flag false!
        // Event 7 (720): 719 non-zero + 1 zero (partial silence) -> silent flag FALSE, silent tail explicitly 0!
        // Event 8 (480): all underrun zeros -> silent flag TRUE!
        // Plus initial prefill (960) -> silent flag TRUE!
        // Total silent releases = initial(1) + event0(1) + event8(1) = 3.
        Assert.AreEqual(3, stream.SilentFlagReleaseCount);
        // P == B events (indices 4 and 5) must NOT have called GetBuffer or ReleaseBuffer!
        // Total GetBuffer calls = 1 (initial) + 7 (non-zero free events) = 8.
        Assert.AreEqual(8, stream.GetBufferCount);
    }

    [TestMethod]
    public void Cond04_InvalidPaddingAndApiFailures_NeverDoubleRelease()
    {
        var clock = new FakeClock();

        // 1. P > B -> Failed, no GetBuffer for invalid padding.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480)
            {
                PaddingValueProvider = (cap, started) => started ? cap + 1 : 0
            };
            using var ear = new EarOutput("ear-p-gt-b", () => s, clock);
            ear.Start(CreateActivePermit());
            s.WaitForWaitEntryCount(1);
            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(1, s.GetBufferCount, "Only initial prefill should have called GetBuffer.");
            Assert.AreEqual(1, s.ReleaseBufferCount);
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 2. P < 0 -> Failed.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480)
            {
                PaddingValueProvider = (cap, started) => started ? -1 : 0
            };
            using var ear = new EarOutput("ear-p-neg", () => s, clock);
            ear.Start(CreateActivePermit());
            s.WaitForWaitEntryCount(1);
            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 3. GetBuffer fails -> Failed, no mismatched ReleaseBuffer.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480)
            {
                GetBufferResultProvider = (frames, started) => started ? RenderOpResult.Fail(RenderNative.EFail) : RenderOpResult.Ok
            };
            using var ear = new EarOutput("ear-getbuf-fail", () => s, clock);
            ear.Start(CreateActivePermit());
            s.WaitForWaitEntryCount(1);
            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(1, s.ReleaseBufferCount, "Failed GetBuffer must not call ReleaseBuffer.");
            Assert.IsFalse(s.DoubleReleaseViolation);
        }

        // 4. ReleaseBuffer returns E_FAIL -> Failed, NEVER double-released, End balanced 1:1 with TryBegin.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480)
            {
                ReleaseBufferResultProvider = (frames, silent, started) =>
                    started ? RenderOpResult.Fail(RenderNative.EFail) : RenderOpResult.Ok
            };
            var permit = new TrackingTransferPermit();
            using var ear = new EarOutput("ear-rel-fail", () => s, clock);
            ear.Start(permit);
            s.WaitForWaitEntryCount(1);
            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.IsFalse(s.DoubleReleaseViolation, "ReleaseBuffer failure must never trigger a second ReleaseBuffer.");
            Assert.AreEqual(2, s.GetBufferCount);
            Assert.AreEqual(2, s.ReleaseBufferCount);
            Assert.AreEqual(permit.BeginSuccessCount, permit.EndCount);
            Assert.AreEqual(0, permit.InFlight);
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 5. ReleaseBuffer throws exception -> Failed, NEVER double-released, End balanced 1:1 with TryBegin.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480)
            {
                OnReleaseBuffer = (frames, silent, started) =>
                {
                    if (started)
                        throw new InvalidOperationException("Simulated ReleaseBuffer throw");
                }
            };
            var permit = new TrackingTransferPermit();
            using var ear = new EarOutput("ear-rel-throw", () => s, clock);
            ear.Start(permit);
            s.WaitForWaitEntryCount(1);
            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.IsFalse(s.DoubleReleaseViolation);
            Assert.AreEqual(2, s.GetBufferCount);
            Assert.AreEqual(2, s.ReleaseBufferCount);
            Assert.AreEqual(permit.BeginSuccessCount, permit.EndCount);
            Assert.AreEqual(0, permit.InFlight);
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }
    }

    [TestMethod]
    public void Cond05_PrebufferUnderrunOverrunAndRefillGap99Vs100Ms()
    {
        var clock = new FakeClock();
        long freq = clock.Frequency;

        // 1. Prebuffer (960 frames), sequential read, underrun silence without replay, overrun trim to newest 960.
        {
            var queue = new AudioQueue();
            int session = queue.Start();
            var reader = new OutputBlockReader();
            reader.Reset(clock.GetTimestamp());

            var dst = new float[480 * 2];

            // Only 480 frames queued (< 960 prebuffer) -> outputs silence.
            var firstBlock = MakeRamp(startIndex: 1, count: 480);
            queue.Write(session, firstBlock);
            reader.FillStereo(queue, dst, out bool allSilent);
            Assert.IsTrue(allSilent);
            Assert.IsTrue(dst.All(x => x == 0f));

            // Add another 480 frames (total 960 == prebuffer) -> now emits firstBlock in exact order.
            var secondBlock = MakeRamp(startIndex: 481, count: 480);
            queue.Write(session, secondBlock);
            reader.FillStereo(queue, dst, out allSilent);
            Assert.IsFalse(allSilent);
            AssertRampStereo(dst, startIndex: 1, count: 480);

            reader.FillStereo(queue, dst, out allSilent);
            Assert.IsFalse(allSilent);
            AssertRampStereo(dst, startIndex: 481, count: 480);

            // Underrun: queue is empty -> outputs zeros, never replays secondBlock!
            reader.FillStereo(queue, dst, out allSilent);
            Assert.IsTrue(allSilent);
            Assert.IsTrue(dst.All(x => x == 0f));

            // Overrun: write 5,280 frames (> 4,800 threshold) -> trims to newest 960 frames (indices 4321..5280).
            var overrun = MakeRamp(startIndex: 1, count: 5280);
            queue.Write(session, overrun);
            reader.FillStereo(queue, dst, out allSilent);
            Assert.IsFalse(allSilent);
            AssertRampStereo(dst, startIndex: 4321, count: 480);
            reader.FillStereo(queue, dst, out allSilent);
            Assert.IsFalse(allSilent);
            AssertRampStereo(dst, startIndex: 4801, count: 480);
        }

        // 2. Refill gap 99 ms keeps remainder & queued audio; 100 ms discards remainder & calls Flush().
        {
            var queue = new AudioQueue();
            int session = queue.Start();
            var reader = new OutputBlockReader();
            reader.Reset(clock.GetTimestamp());

            // Write 960 frames (indices 1..960), read 200 frames -> 280 frames left in remainder!
            queue.Write(session, MakeRamp(startIndex: 1, count: 960));
            var smallDst = new float[200 * 2];
            reader.FillStereo(queue, smallDst, out bool allSilent);
            Assert.IsFalse(allSilent);
            AssertRampStereo(smallDst, startIndex: 1, count: 200);
            Assert.AreEqual(280, reader.RemainingFrames);
            reader.RecordRefill(clock.GetTimestamp());

            // Advance 99 ms -> must NOT discard remainder or flush queue!
            clock.AdvanceMs(99);
            bool flushed99 = reader.CheckRefillGap(queue, clock.GetTimestamp(), freq);
            Assert.IsFalse(flushed99, "99 ms gap must keep remainder and queue.");
            Assert.AreEqual(280, reader.RemainingFrames);

            var next100 = new float[100 * 2];
            reader.FillStereo(queue, next100, out allSilent);
            Assert.IsFalse(allSilent);
            AssertRampStereo(next100, startIndex: 201, count: 100);
            Assert.AreEqual(180, reader.RemainingFrames);
            reader.RecordRefill(clock.GetTimestamp());

            // Advance exactly 100 ms -> MUST discard remainder (180 frames) and Flush() queue (remaining 480 frames)!
            clock.AdvanceMs(100);
            bool flushed100 = reader.CheckRefillGap(queue, clock.GetTimestamp(), freq);
            Assert.IsTrue(flushed100, "100 ms gap must discard remainder and flush queue.");
            Assert.AreEqual(0, reader.RemainingFrames);
            Assert.AreEqual(0, queue.Stats.QueuedFrames);

            // Reading now yields pure silence (no replay of old remainder or stale queued samples).
            var postFlushDst = new float[480 * 2];
            reader.FillStereo(queue, postFlushDst, out allSilent);
            Assert.IsTrue(allSilent);
            Assert.IsTrue(postFlushDst.All(x => x == 0f));

            // New samples after 960 prebuffer play cleanly.
            queue.Write(session, MakeRamp(startIndex: 10001, count: 960));
            reader.FillStereo(queue, postFlushDst, out allSilent);
            Assert.IsFalse(allSilent);
            AssertRampStereo(postFlushDst, startIndex: 10001, count: 480);
        }
    }

    [TestMethod]
    public void Cond05_FifteenMinuteDrift_ZeroAndPlusMinus200Ppm_AndSiblingIsolation()
    {
        const int blocksIn15Minutes = 90_000; // 90,000 * 10 ms = 900 s = 15 minutes
        const int blockFrames = MixFormat.BlockFrames; // 480

        // 1. 0 ppm: 0 underruns and 0 drops after initial 960-frame prebuffer; exact order across 43.2M frames.
        {
            var queue = new AudioQueue();
            int session = queue.Start();
            var reader = new OutputBlockReader();
            reader.Reset(0);

            var writeBuf = new float[blockFrames];
            var stereoBuf = new float[blockFrames * 2];
            long writeSeq = 1;
            long expectedReadSeq = 1;

            // Initial 2 blocks (960 frames) prebuffer.
            for (int p = 0; p < 2; p++)
            {
                FillTaggedBlock(writeBuf, ref writeSeq);
                queue.Write(session, writeBuf);
            }

            for (int b = 0; b < blocksIn15Minutes; b++)
            {
                reader.FillStereo(queue, stereoBuf, out bool allSilent);
                Assert.IsFalse(allSilent);
                Assert.AreEqual(EncodeSample(expectedReadSeq), stereoBuf[0], 1e-6f);
                Assert.AreEqual(EncodeSample(expectedReadSeq + blockFrames - 1), stereoBuf[(blockFrames - 1) * 2], 1e-6f);
                expectedReadSeq += blockFrames;

                FillTaggedBlock(writeBuf, ref writeSeq);
                queue.Write(session, writeBuf);
            }

            QueueStats stats = queue.Stats;
            Assert.AreEqual(0L, stats.DroppedFrames, "0 ppm must have 0 dropped frames.");
            Assert.AreEqual(0L, stats.SilenceFrames, "0 ppm must have 0 silence frames after prebuffer.");
        }

        // 2. +200 ppm (faster device: consumes 480 * 1.0002 = 480.096 frames per 10 ms -> ~8,640 extra frames in 15 min).
        {
            var queue = new AudioQueue();
            int session = queue.Start();
            var reader = new OutputBlockReader();
            reader.Reset(0);

            var writeBuf = new float[blockFrames];
            var stereoBuf = new float[512 * 2];
            long writeSeq = 1;
            long lastObservedTag = 0;
            long ppmAccum = 0;

            for (int p = 0; p < 2; p++)
            {
                FillStrictMonotonicTagBlock(writeBuf, ref writeSeq);
                queue.Write(session, writeBuf);
            }

            for (int b = 0; b < blocksIn15Minutes; b++)
            {
                // Exact rational +200 ppm: 480 * 200 / 1_000_000 = 96 / 1000 extra frames per block.
                ppmAccum += 96;
                int extra = (int)(ppmAccum / 1000);
                ppmAccum %= 1000;
                int consume = blockFrames + extra;

                Span<float> dst = stereoBuf.AsSpan(0, consume * 2);
                reader.FillStereo(queue, dst, out _);

                // Verify NO sample is ever replayed (non-zero monotonic tag strictly increases).
                for (int i = 0; i < consume; i++)
                {
                    float sample = dst[i * 2];
                    if (sample != 0f)
                    {
                        long tag = DecodeMonotonicTag(sample);
                        if (tag <= lastObservedTag)
                            Assert.Fail($"Replay detected at block {b}, frame {i}: tag={tag}, last={lastObservedTag}");
                        lastObservedTag = tag;
                    }
                }

                FillStrictMonotonicTagBlock(writeBuf, ref writeSeq);
                queue.Write(session, writeBuf);
            }

            QueueStats stats = queue.Stats;
            Assert.AreEqual(0L, stats.DroppedFrames, "+200 ppm should not drop frames.");
            Assert.IsGreaterThan(0L, stats.SilenceFrames, "+200 ppm must produce underrun silence frames.");
        }

        // 3. -200 ppm (slower device: consumes 480 * 0.9998 = 479.904 frames per 10 ms -> trims >4,800 to 960).
        {
            var queue = new AudioQueue();
            int session = queue.Start();
            var reader = new OutputBlockReader();
            reader.Reset(0);

            var writeBuf = new float[blockFrames];
            var stereoBuf = new float[blockFrames * 2];
            long writeSeq = 1;
            long lastObservedTag = 0;
            long ppmAccum = 0;

            for (int p = 0; p < 2; p++)
            {
                FillStrictMonotonicTagBlock(writeBuf, ref writeSeq);
                queue.Write(session, writeBuf);
            }

            for (int b = 0; b < blocksIn15Minutes; b++)
            {
                ppmAccum += 96;
                int fewer = (int)(ppmAccum / 1000);
                ppmAccum %= 1000;
                int consume = blockFrames - fewer;

                Span<float> dst = stereoBuf.AsSpan(0, consume * 2);
                reader.FillStereo(queue, dst, out bool allSilent);
                Assert.IsFalse(allSilent, "-200 ppm should not underrun.");

                for (int i = 0; i < consume; i++)
                {
                    long tag = DecodeMonotonicTag(dst[i * 2]);
                    if (tag <= lastObservedTag)
                        Assert.Fail($"Replay detected at block {b}, frame {i}: tag={tag}, last={lastObservedTag}");
                    lastObservedTag = tag;
                }

                Assert.IsLessThanOrEqualTo(4_800, queue.Stats.QueuedFrames, "Latency must remain bounded.");

                FillStrictMonotonicTagBlock(writeBuf, ref writeSeq);
                queue.Write(session, writeBuf);
            }

            QueueStats stats = queue.Stats;
            Assert.IsGreaterThan(0L, stats.DroppedFrames, "-200 ppm must trim excess queued frames.");
            Assert.AreEqual(0L, stats.SilenceFrames, "-200 ppm must have 0 silence frames.");
        }

        // 4. Sibling isolation via MixEngine: 1 blocked/stalled EarOutput does not affect sibling output.
        {
            var timer = new FakeEngineTimer();
            var clock = new FakeClock();
            using var engine = new MixEngine(() => timer);

            var sourceQueue = new AudioQueue();
            int srcSession = sourceQueue.Start();
            SourceId srcId = engine.AddSource(sourceQueue);

            var stalledStream = new FakeRenderStream(clock, bufferFrames: 480);
            using var stalledEar = new EarOutput("ear-stalled", () => stalledStream, clock);
            OutputId stalledId = engine.AddOutput(stalledEar.Queue);

            var siblingQueue = new AudioQueue();
            OutputId siblingId = engine.AddOutput(siblingQueue);

            engine.SetRoute(srcId, stalledId, new Route(true, 1f, false));
            engine.SetRoute(srcId, siblingId, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            stalledEar.Start(CreateActivePermit());
            stalledStream.WaitForWaitEntryCount(1); // Ear is now blocked in Wait (never consuming!)

            var block = new float[blockFrames];
            Array.Fill(block, 0.25f);
            var siblingRead = new float[blockFrames];

            // Run 25 blocks while stalledEar never reads (its queue even hits overrun/overflow)
            // and verify siblingQueue receives continuous audio with 0 drops and 0 underruns after initial prebuffer.
            int nonZeroSiblingBlocks = 0;
            for (int i = 0; i < 25; i++)
            {
                sourceQueue.Write(srcSession, block);
                timer.StepOneBlock();
                siblingQueue.Read(siblingRead);
                if (i >= 3)
                {
                    Assert.IsTrue(siblingRead.All(x => MathF.Abs(x - 0.25f) < 0.01f), $"Sibling must receive clean audio at block {i}.");
                    nonZeroSiblingBlocks++;
                }
            }

            Assert.AreEqual(22, nonZeroSiblingBlocks);
            Assert.AreEqual(0L, siblingQueue.Stats.DroppedFrames, "Sibling must not drop frames due to stalled Ear.");
            Assert.AreEqual(0L, siblingQueue.Stats.SilenceFrames, "Sibling must not underrun due to stalled Ear.");
            stalledEar.Stop();
            engine.Stop();
        }
    }

    [TestMethod]
    public void Cond07_CancellationPermitRevocationAndExceptions_ZeroNewPermitsAndBalancedEnd()
    {
        var clock = new FakeClock();

        // 1. Stop before registration signal -> Open never called.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            var reg = new RegistrationSignal();
            var startFlag = new OutputStartFlag();
            var root = new TransferPermit();
            Assert.IsTrue(root.TryActivate());
            var col = new TransferPermit(root); // not yet activated (waiting for registration)

            using var ear = new EarOutput("ear-pre-reg", () => s, clock);
            ear.AttachRegistration(reg, startFlag);
            ear.Start(col);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(0, s.OpenCount);
            Assert.AreEqual(0, s.StartCount);
            reg.CloseReservations();
            Assert.AreEqual(1, reg.DisposeCount);
        }

        // 2. Permit revoked after initial prefill, before Start -> StartCount == 0, ReleaseAllCount == 1.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            var root = new TransferPermit();
            Assert.IsTrue(root.TryActivate());
            var col = new TransferPermit(root);
            Assert.IsTrue(col.TryActivate());

            using var ear = new EarOutput("ear-revoke-before-start", () => s, clock)
            {
                OnAfterInitialPrefillBeforeStart = () => col.Revoke()
            };
            ear.Start(col);
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(0, s.StartCount, "Revoked permit before Start must never call Start.");
            Assert.AreEqual(0, s.StopCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
            Assert.AreEqual(s.GetBufferCount, s.ReleaseBufferCount);
        }

        // 3. Cancel right after FillStereo (before TryBegin) -> ReleaseBuffer(0, false) called once, TryBegin skipped.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            var permit = new TrackingTransferPermit();
            using var ear = new EarOutput("ear-cancel-after-fill", () => s, clock);
            ear.OnAfterFillBeforePermit = () => permit.Disable();

            ear.Start(permit);
            s.WaitForWaitEntryCount(1);
            int beginsBefore = permit.BeginAttemptCount;

            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(beginsBefore, permit.BeginAttemptCount, "ShouldContinue check before TryBegin must prevent TryBegin.");
            Assert.AreEqual(1, s.ZeroFrameReleaseCount, "Acquired buffer must be returned unused with ReleaseBuffer(0, false).");
            Assert.AreEqual(s.GetBufferCount, s.ReleaseBufferCount);
            Assert.AreEqual(permit.BeginSuccessCount, permit.EndCount);
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 4. Permit rejects at TryBegin() after GetBuffer -> ReleaseBuffer(0, false), 0 admitted transfers, balanced End.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            var permit = new TrackingTransferPermit();
            using var ear = new EarOutput("ear-reject-trybegin", () => s, clock);

            ear.Start(permit);
            s.WaitForWaitEntryCount(1);
            int successBefore = permit.BeginSuccessCount;
            permit.RejectNextTryBegin = true;

            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(successBefore, permit.BeginSuccessCount, "Rejected TryBegin must not admit a transfer.");
            Assert.AreEqual(1, s.ZeroFrameReleaseCount);
            Assert.AreEqual(s.GetBufferCount, s.ReleaseBufferCount);
            Assert.AreEqual(permit.BeginSuccessCount, permit.EndCount);
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 5. Exception during buffer preparation -> ReleaseBuffer(0, false) called once, TryBegin NOT called.
        {
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            var permit = new TrackingTransferPermit();
            using var ear = new EarOutput("ear-prep-throw", () => s, clock)
            {
                OnAfterFillBeforePermit = () => throw new InvalidOperationException("Simulated prep error")
            };

            ear.Start(permit);
            s.WaitForWaitEntryCount(1);
            int beginsBefore = permit.BeginAttemptCount;

            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(beginsBefore, permit.BeginAttemptCount);
            Assert.AreEqual(1, s.ZeroFrameReleaseCount);
            Assert.AreEqual(s.GetBufferCount, s.ReleaseBufferCount);
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }

        // 6. Parent permit revoked while ReleaseBuffer is in progress -> 0 new permits after revocation, balanced End.
        {
            var enteredRelease = new ManualResetEventSlim(false);
            var releaseGate = new ManualResetEventSlim(false);
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            var root = new TransferPermit();
            Assert.IsTrue(root.TryActivate());
            var col = new TransferPermit(root);
            Assert.IsTrue(col.TryActivate());

            s.OnReleaseBuffer = (frames, silent, started) =>
            {
                if (started)
                {
                    enteredRelease.Set();
                    releaseGate.Wait();
                }
            };

            using var ear = new EarOutput("ear-inflight-revoke", () => s, clock);
            ear.Start(col);
            s.WaitForWaitEntryCount(1);

            try
            {
                s.TriggerRenderEvent();
                Assert.IsTrue(enteredRelease.Wait(TimeSpan.FromSeconds(5)));

                // Revoke parent while ReleaseBuffer is active!
                root.Revoke();
            }
            finally
            {
                releaseGate.Set();
            }

            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(0, col.InFlight);
            Assert.AreEqual(1, s.NonZeroReleaseCount - 1, "Only the already-permitted in-flight release may run.");
            Assert.AreEqual(1, s.StopCount);
            Assert.AreEqual(1, s.ResetCount);
            Assert.AreEqual(1, s.ReleaseAllCount);
        }
    }

    [TestMethod]
    public void Cond07_09_StopConfirmation_InvalidatedConfirmedVsApiFailureAndIncompleteReleaseInController()
    {
        // 1. Invalidation on Stop/Reset WITH ReleaseAll confirmed -> ONLY that Ear column stops (no full stop, no auto-reconnect).
        {
            var clock = new FakeClock();
            var earStream = new FakeRenderStream(clock, bufferFrames: 480)
            {
                StopResult = RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated),
                ResetResult = RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated),
                ReleaseAllResult = RenderReleaseResult.Confirmed
            };

            using var controller = CreateControllerWithCustomEarStream(clock, earStream, out FakeOutputHandle vmicHandle, out Func<int> getEarCreateCount);
            earStream.WaitForWaitEntryCount(1);

            // Inject AUDCLNT_E_DEVICE_INVALIDATED on next GetCurrentPadding.
            earStream.GetCurrentPaddingResultProvider = (_, started) =>
                started ? RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated) : RenderOpResult.Ok;
            earStream.TriggerRenderEvent();

            WaitUntil(() =>
            {
                controller.Poll();
                return controller.GetSnapshot().Destinations.Single(d => d.Kind == DestinationKind.Ear).RuntimeState == CaptureState.Lost;
            });
            controller.WaitForReconcileIdle();
            controller.Poll();

            AppSnapshot snap = controller.GetSnapshot();
            Assert.AreEqual(AppMode.Sending, snap.Mode, "Confirmed invalidated Ear stop must NOT trigger full stop.");
            Assert.IsFalse(snap.NeedsAudioCheckWarning, "Confirmed invalidated Ear stop must NOT show audio warning.");
            Assert.AreEqual(CaptureState.Lost, snap.Destinations.Single(d => d.Kind == DestinationKind.Ear).RuntimeState);
            Assert.IsTrue(snap.Destinations.Single(d => d.Kind == DestinationKind.Ear).NeedsReselect);
            Assert.AreEqual(CaptureState.Running, snap.Destinations.Single(d => d.Kind == DestinationKind.VirtualMic).RuntimeState);
            Assert.AreEqual(0, vmicHandle.StopCalls, "Sibling virtual mic must keep running.");
            Assert.AreEqual(1, getEarCreateCount(), "Same Ear ID returning in catalog must never auto-reconnect.");

            controller.StopAll();
            controller.WaitForReconcileIdle();
        }

        // 2. Plain API failure (E_FAIL) on Stop -> NOT proof of stop -> AppController triggers full stop + warning.
        {
            var clock = new FakeClock();
            var earStream = new FakeRenderStream(clock, bufferFrames: 480)
            {
                StopResult = RenderOpResult.Fail(RenderNative.EFail),
                ResetResult = RenderOpResult.Ok,
                ReleaseAllResult = RenderReleaseResult.Confirmed
            };

            using var controller = CreateControllerWithCustomEarStream(clock, earStream, out _, out _);
            earStream.WaitForWaitEntryCount(1);

            earStream.GetCurrentPaddingResultProvider = (_, started) =>
                started ? RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated) : RenderOpResult.Ok;
            earStream.TriggerRenderEvent();

            WaitUntil(() =>
            {
                controller.Poll();
                AppSnapshot s = controller.GetSnapshot();
                return s.Mode == AppMode.Error && s.NeedsAudioCheckWarning;
            });
            controller.WaitForReconcileIdle();

            AppSnapshot snap = controller.GetSnapshot();
            Assert.AreEqual(AppMode.Error, snap.Mode, "Plain API failure on Stop must escalate to full stop.");
            Assert.IsTrue(snap.NeedsAudioCheckWarning);
            StringAssert.Contains(snap.ErrorMessage ?? string.Empty, "相手へ音が届いていないか確かめてください");
        }

        // 3. Incomplete ReleaseAll (even when Stop/Reset confirmed invalidated) -> full stop + warning.
        {
            var clock = new FakeClock();
            var earStream = new FakeRenderStream(clock, bufferFrames: 480)
            {
                StopResult = RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated),
                ResetResult = RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated),
                ReleaseAllResult = RenderReleaseResult.Incomplete(RenderNative.EFail)
            };

            using var controller = CreateControllerWithCustomEarStream(clock, earStream, out _, out _);
            earStream.WaitForWaitEntryCount(1);

            earStream.GetCurrentPaddingResultProvider = (_, started) =>
                started ? RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated) : RenderOpResult.Ok;
            earStream.TriggerRenderEvent();

            WaitUntil(() =>
            {
                controller.Poll();
                AppSnapshot s = controller.GetSnapshot();
                return s.Mode == AppMode.Error && s.NeedsAudioCheckWarning;
            });
            controller.WaitForReconcileIdle();

            AppSnapshot snap = controller.GetSnapshot();
            Assert.AreEqual(AppMode.Error, snap.Mode, "Incomplete ReleaseAll must escalate to full stop.");
            Assert.IsTrue(snap.NeedsAudioCheckWarning);
            StringAssert.Contains(snap.ErrorMessage ?? string.Empty, "相手へ音が届いていないか確かめてください");
        }
    }

    [TestMethod]
    public void Cond09_Monitor100Ms_Stall999MsVs1000Ms_AndConsumptionSilenceProgress()
    {
        // 1. No render events: 100 ms GetState runs on schedule; 999 ms still Running; 1,000 ms probes GetState -> Failed(ErrorTimeout).
        {
            var clock = new FakeClock();
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            using var ear = new EarOutput("ear-stall-no-events", () => s, clock);
            ear.Start(CreateActivePermit());
            s.WaitForWaitEntryCount(1);

            // Initial GetState calls: 1 right after Open + 1 right before Start = 2.
            Assert.AreEqual(2, s.GetStateCount);
            Assert.AreEqual(100, s.LastWaitTimeoutMs);

            // Advance 9 * 100 ms = 900 ms via timeouts -> 9 monitor GetState checks.
            int waitCount = 1;
            for (int step = 1; step <= 9; step++)
            {
                clock.AdvanceMs(100);
                s.TriggerTimeout();
                waitCount++;
                s.WaitForWaitEntryCount(waitCount);
                Assert.AreEqual(2 + step, s.GetStateCount, $"Expected 100 ms monitor GetState at {step * 100} ms.");
                Assert.AreEqual(CaptureState.Running, ear.Status.State);
            }

            // Advance to 999 ms (99 ms past 900 ms): still Running, next timeout must be 1 ms!
            clock.AdvanceMs(99);
            s.TriggerTimeout();
            waitCount++;
            s.WaitForWaitEntryCount(waitCount);
            Assert.AreEqual(CaptureState.Running, ear.Status.State);
            Assert.AreEqual(1, s.LastWaitTimeoutMs, "At 999 ms, wait timeout must be capped to remaining 1 ms.");

            // Advance 1 ms to 1,000 ms -> probes GetState (Active) -> Failed(ErrorTimeout)!
            clock.AdvanceMs(1);
            s.TriggerTimeout();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(RenderNative.ErrorTimeout, ear.Status.ErrorCode);
            Assert.AreEqual(12, s.GetStateCount, "Stall at 1,000 ms must probe GetState once.");
        }

        // 2. Stall at 1,000 ms when device became inactive -> probes GetState -> Lost (not Failed).
        {
            var clock = new FakeClock();
            var s = new FakeRenderStream(clock, bufferFrames: 480);
            using var ear = new EarOutput("ear-stall-lost", () => s, clock);
            ear.Start(CreateActivePermit());
            s.WaitForWaitEntryCount(1);

            s.GetStateResult = RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated);
            clock.AdvanceMs(1_000);
            s.TriggerTimeout();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Lost, ear.Status.State);
            Assert.AreEqual(RenderNative.AudclntDeviceInvalidated, ear.Status.ErrorCode);
        }

        // 3. Rapid/burst render events + P == B stuck: 100 ms monitor is NOT delayed; consumption-driven silence at 999 ms resets progress!
        {
            var clock = new FakeClock();
            bool allowConsumeOnce = false;
            var s = new FakeRenderStream(clock, bufferFrames: 480)
            {
                PaddingValueProvider = (cap, started) =>
                {
                    if (!started)
                        return 0;
                    if (allowConsumeOnce)
                    {
                        allowConsumeOnce = false;
                        return cap - 240; // P < B -> consumption-driven silence fill!
                    }
                    return cap; // P == B stuck!
                }
            };

            using var ear = new EarOutput("ear-burst-and-progress", () => s, clock);
            ear.Start(CreateActivePermit());
            s.WaitForWaitEntryCount(1);

            int waitCount = 1;
            int getStateBefore = s.GetStateCount;

            // Fire rapid render events every 10 ms up to 200 ms while P == B.
            for (int ms = 10; ms <= 200; ms += 10)
            {
                clock.AdvanceMs(10);
                s.TriggerRenderEvent();
                waitCount++;
                s.WaitForWaitEntryCount(waitCount);
            }

            // Even though Wait NEVER timed out (only RenderEvent), GetState MUST have run at 100 ms and 200 ms!
            Assert.AreEqual(getStateBefore + 2, s.GetStateCount, "Render events must never extend 100 ms GetState deadline.");
            Assert.AreEqual(1, s.GetBufferCount, "P == B must never call GetBuffer.");

            // Jump to 999 ms and allow ONE consumption-driven silence fill (P < B, ReleaseBuffer(240, silent: true)).
            clock.AdvanceMs(799); // now = 999 ms
            allowConsumeOnce = true;
            s.TriggerRenderEvent();
            waitCount++;
            s.WaitForWaitEntryCount(waitCount);

            Assert.AreEqual(CaptureState.Running, ear.Status.State, "Progress at 999 ms must keep stream running.");
            Assert.AreEqual(2, s.GetBufferCount);
            Assert.AreEqual(2, s.SilentFlagReleaseCount, "Consumption-driven silence fill must set silent flag and update progress.");

            // Advance 500 ms (to 1,499 ms, only 500 ms since progress at 999 ms) -> still Running!
            clock.AdvanceMs(500);
            s.TriggerRenderEvent(); // P == B
            waitCount++;
            s.WaitForWaitEntryCount(waitCount);
            Assert.AreEqual(CaptureState.Running, ear.Status.State);

            // Advance another 500 ms (to 1,999 ms == 1,000 ms since last progress at 999 ms).
            // Even if P < B would be available now, deadline MUST be checked BEFORE writing!
            allowConsumeOnce = true;
            clock.AdvanceMs(500);
            s.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);

            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(RenderNative.ErrorTimeout, ear.Status.ErrorCode);
            Assert.AreEqual(2, s.GetBufferCount, "Stall deadline must be checked BEFORE writing.");
        }
    }

    [TestMethod]
    public void Cond12_SteadyState1000Blocks_ZeroBytesAllocatedOnWorkerThread()
    {
        var clock = new FakeClock();
        const int warmupBlocks = 20;
        const int measuredBlocks = 1_000;
        const int totalBlocks = warmupBlocks + measuredBlocks;

        var preallocatedAudio = new float[MixFormat.BlockFrames];
        for (int i = 0; i < preallocatedAudio.Length; i++)
            preallocatedAudio[i] = 0.25f;

        EarOutput? earRef = null;
        int queueSession = 0;

        var stream = new FakeRenderStream(clock, bufferFrames: 480)
        {
            RecordReleasedAudio = false,
            FillSentinelBeforeGetBuffer = false,
            FastBatchRemaining = totalBlocks,
            FastStepMs = 10,
            AllocMeasureStartBlock = warmupBlocks,
            AllocMeasureEndBlock = totalBlocks,
            OnBeforeSteadyGetCurrentPadding = () =>
            {
                // Feed real non-zero audio on every block with zero heap allocation.
                earRef!.Queue.Write(queueSession, preallocatedAudio);
            }
        };

        using var ear = new EarOutput("ear-zero-alloc", () => stream, clock);
        earRef = ear;
        queueSession = ear.Queue.Start();

        var permit = CreateActivePermit();
        ear.Start(permit);
        stream.WaitForAllocMeasurementCompleted();

        StopResult stop = ear.Stop();
        Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
        Assert.IsTrue(stream.AllocMeasurementCompleted);
        Assert.IsGreaterThanOrEqualTo(10, stream.GetStateCount - 2, "100 ms GetState monitor should also run inside the 1,000-block window.");
        Assert.IsGreaterThan(measuredBlocks - 5, stream.NonZeroReleaseCount - stream.SilentFlagReleaseCount,
            "Steady-state loop must exercise non-zero stereo expansion.");
        Assert.AreEqual(0L, stream.MeasuredWorkerAllocatedBytes,
            $"Steady-state 1,000-block processing must allocate 0 bytes on worker thread (actual={stream.MeasuredWorkerAllocatedBytes}).");
    }

    [TestMethod]
    public void Fix1_StopOrResetInvalidatedDuringFullStopRecordsLostAndRequiresReselect()
    {
        foreach (bool failOnStop in new[] { true, false })
        {
            var clock = new FakeClock();
            var earInfo = new OutputDeviceInfo("ear-real-1", "Headphones", DestinationKind.Ear, IsPlaceholder: false);
            var earStream1 = new FakeRenderStream(clock, bufferFrames: 480)
            {
                StopResult = failOnStop
                    ? RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated)
                    : RenderOpResult.Ok,
                ResetResult = RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated),
                ReleaseAllResult = RenderReleaseResult.Confirmed
            };
            var earStream2 = new FakeRenderStream(clock, bufferFrames: 480);

            var destCatalog = new FakeDestinationCatalog();
            destCatalog.PlaybackDevices.Add(earInfo);

            int earCreateCount = 0;
            var factory = new DelegateOutputFactory(
                createEar: id =>
                {
                    int n = Interlocked.Increment(ref earCreateCount);
                    return new EarOutput(id, () => n == 1 ? earStream1 : earStream2, clock);
                },
                createVirtualMic: id => new FakeOutputHandle(id, DestinationKind.VirtualMic) { IsPlaceholder = false });

            using var controller = new AppController(
                () => new MixEngine(() => new FakeEngineTimer()),
                new FakeCaptureFactory(),
                factory,
                new FakeSourceCatalog(),
                destCatalog,
                new InMemoryPresetStore(),
                clock);

            ActionResult added = controller.AddDestination(earInfo);
            Assert.IsTrue(added.Succeeded);
            int earDestId = added.ExistingId!.Value;

            controller.StartCheck();
            controller.WaitForReconcileIdle();
            earStream1.WaitForWaitEntryCount(1);

            // Full stop while running: Stop (or Reset) returns AUDCLNT_E_DEVICE_INVALIDATED for the first time.
            controller.StopAll();
            controller.WaitForReconcileIdle();
            controller.Poll();

            AppSnapshot afterStop = controller.GetSnapshot();
            Assert.AreEqual(AppMode.Stopped, afterStop.Mode, $"failOnStop={failOnStop}: confirmed release should not escalate to Error.");
            Assert.IsFalse(afterStop.NeedsAudioCheckWarning);

            DestinationSnapshot earSnap = afterStop.Destinations.Single(d => d.Id == earDestId);
            Assert.AreEqual(CaptureState.Lost, earSnap.RuntimeState, $"failOnStop={failOnStop}: invalidation on Stop/Reset must record Lost.");
            Assert.AreEqual(RenderNative.AudclntDeviceInvalidated, earSnap.ErrorCode);
            Assert.IsTrue(earSnap.NeedsReselect, $"failOnStop={failOnStop}: Lost Ear must require explicit reselect.");

            // Even though the same ID is still present in catalog, restarting must NOT reopen without reselect.
            controller.StartCheck();
            controller.WaitForReconcileIdle();
            controller.Poll();

            Assert.AreEqual(1, Volatile.Read(ref earCreateCount),
                $"failOnStop={failOnStop}: same ID must not resume without ReselectDestination.");
            Assert.AreEqual(CaptureState.Lost, controller.GetSnapshot().Destinations.Single(d => d.Id == earDestId).RuntimeState);

            // Explicit ReselectDestination allows reopening.
            Assert.IsTrue(controller.ReselectDestination(earDestId, earInfo).Succeeded);
            controller.WaitForReconcileIdle();
            earStream2.WaitForWaitEntryCount(1);
            Assert.AreEqual(2, Volatile.Read(ref earCreateCount));

            controller.StopAll();
            controller.WaitForReconcileIdle();
        }
    }

    [TestMethod]
    public void Fix2_ClockAdvancingInsideGetCurrentPaddingTriggersRefillGapAndStallDeadlineBeforeWrite()
    {
        // 1. Refill gap 99 ms -> 100 ms during GetCurrentPadding:
        //    must run 100 ms monitor check, discard remainder + Flush queue, and NOT send stale audio.
        {
            var clock = new FakeClock();
            bool advanceInsidePadding = false;
            var stream = new FakeRenderStream(clock, bufferFrames: 960)
            {
                RecordReleasedAudio = true,
                PaddingValueProvider = (cap, started) => started ? cap - 200 : 0, // 200 free frames per steady event
                OnBeforeSteadyGetCurrentPadding = () =>
                {
                    if (advanceInsidePadding)
                    {
                        advanceInsidePadding = false;
                        clock.AdvanceMs(1); // 99 ms -> 100 ms inside device query!
                    }
                }
            };

            using var ear = new EarOutput("ear-pad-gap", () => stream, clock);
            int session = ear.Queue.Start();
            ear.Start(CreateActivePermit());
            stream.WaitForWaitEntryCount(1);

            // Write 960 frames (indices 1..960), consume 200 frames -> 280 frames remain in OutputBlockReader!
            ear.Queue.Write(session, MakeRamp(startIndex: 1, count: 960));
            stream.TriggerRenderEvent();
            stream.WaitForWaitEntryCount(2);

            int stateCountBeforeGap = stream.GetStateCount;
            int samplesBeforeGap = stream.RecordedLeft.Count;
            Assert.AreEqual(960 + 200, samplesBeforeGap);
            Assert.AreEqual(EncodeSample(1), stream.RecordedLeft[960], 1e-6f);

            // Advance 99 ms before waking, and advance +1 ms (to 100 ms) INSIDE GetCurrentPadding.
            clock.AdvanceMs(99);
            advanceInsidePadding = true;
            stream.TriggerRenderEvent();
            stream.WaitForWaitEntryCount(3);

            StopResult stop = ear.Stop();
            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);

            // Monitor deadline (100 ms) must have fired after GetCurrentPadding.
            Assert.AreEqual(stateCountBeforeGap + 1, stream.GetStateCount,
                "100 ms monitor deadline crossed during GetCurrentPadding must run before refill.");

            // All 200 newly written frames MUST be silence (old 280-frame remainder & queued audio discarded!).
            Assert.AreEqual(samplesBeforeGap + 200, stream.RecordedLeft.Count);
            for (int i = 0; i < 200; i++)
            {
                Assert.AreEqual(0f, stream.RecordedLeft[samplesBeforeGap + i],
                    $"Stale remainder or queued sample leaked at offset {i} after 99->100 ms GetCurrentPadding.");
            }
            Assert.AreEqual(2, stream.SilentFlagReleaseCount, "Post-flush silence refill must set SILENT flag.");
        }

        // 2. Stall deadline 999 ms -> 1,000 ms during GetCurrentPadding (device Active -> Failed(ErrorTimeout), 0 writes).
        {
            var clock = new FakeClock();
            var stream = new FakeRenderStream(clock, bufferFrames: 480)
            {
                PaddingValueProvider = (cap, started) => started ? cap - 240 : 0, // free space exists!
                OnBeforeSteadyGetCurrentPadding = () => clock.AdvanceMs(1) // 999 ms -> 1,000 ms inside GetCurrentPadding!
            };

            using var ear = new EarOutput("ear-pad-stall-timeout", () => stream, clock);
            ear.Start(CreateActivePermit());
            stream.WaitForWaitEntryCount(1);

            clock.AdvanceMs(999);
            stream.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(RenderNative.ErrorTimeout, ear.Status.ErrorCode);
            Assert.AreEqual(1, stream.GetBufferCount, "Stall reaching 1,000 ms during GetCurrentPadding must NOT write.");
            Assert.AreEqual(1, stream.ReleaseBufferCount);
        }

        // 3. Stall deadline 999 ms -> 1,000 ms during GetCurrentPadding when device became Lost -> Lost, 0 writes.
        {
            var clock = new FakeClock();
            var stream = new FakeRenderStream(clock, bufferFrames: 480)
            {
                PaddingValueProvider = (cap, started) => started ? cap - 240 : 0,
                OnBeforeSteadyGetCurrentPadding = () => clock.AdvanceMs(1)
            };

            using var ear = new EarOutput("ear-pad-stall-lost", () => stream, clock);
            ear.Start(CreateActivePermit());
            stream.WaitForWaitEntryCount(1);

            // Advance 900 ms with Active device so monitor checks pass, then lose device at 999 ms -> 1,000 ms.
            clock.AdvanceMs(999);
            stream.OnBeforeSteadyGetCurrentPadding = () =>
            {
                stream.GetStateResult = RenderOpResult.Lost(RenderNative.AudclntDeviceInvalidated);
                clock.AdvanceMs(1);
            };
            stream.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Lost, ear.Status.State);
            Assert.AreEqual(1, stream.GetBufferCount, "Must not write when stall probe detects Lost.");
        }
    }

    [TestMethod]
    public void Fix2b_ClockAdvancingDuringGetBufferOrFillBeforeCommit_AbortsWithoutSendingStaleOrStalledAudio()
    {
        // Cases 1 & 2: 99 ms -> 100 ms refill gap crossed during GetBuffer or during OnAfterFillBeforePermit.
        foreach (bool advanceInGetBuffer in new[] { true, false })
        {
            var clock = new FakeClock();
            bool armed = false;
            var stream = new FakeRenderStream(clock, bufferFrames: 960)
            {
                RecordReleasedAudio = true,
                PaddingValueProvider = (cap, started) => started ? cap - 200 : 0 // 200 free frames per steady event
            };
            var permit = new TrackingTransferPermit();

            using var ear = new EarOutput("ear-commit-gap", () => stream, clock);
            if (advanceInGetBuffer)
            {
                stream.OnGetBuffer = (_, started) =>
                {
                    if (started && armed)
                    {
                        armed = false;
                        clock.AdvanceMs(1); // 99 ms -> 100 ms during GetBuffer
                    }
                };
            }
            else
            {
                ear.OnAfterFillBeforePermit = () =>
                {
                    if (armed)
                    {
                        armed = false;
                        clock.AdvanceMs(1); // 99 ms -> 100 ms during fill before permit
                    }
                };
            }

            int session = ear.Queue.Start();
            ear.Start(permit);
            stream.WaitForWaitEntryCount(1);

            // Feed 960 frames (indices 1..960), consume 200 -> 280 frames left in remainder + 480 in queue!
            ear.Queue.Write(session, MakeRamp(startIndex: 1, count: 960));
            stream.TriggerRenderEvent();
            stream.WaitForWaitEntryCount(2);

            int samplesBefore = stream.RecordedLeft.Count;
            int nonZeroBefore = stream.NonZeroReleaseCount;
            int beginsBefore = permit.BeginAttemptCount;
            int stateCountBefore = stream.GetStateCount;
            Assert.AreEqual(960 + 200, samplesBefore);

            // Advance 99 ms, then cross 100 ms inside GetBuffer / OnAfterFillBeforePermit!
            clock.AdvanceMs(99);
            armed = true;
            stream.TriggerRenderEvent();
            stream.WaitForWaitEntryCount(3);

            string label = advanceInGetBuffer ? "GetBuffer" : "OnAfterFillBeforePermit";
            Assert.AreEqual(1, stream.ZeroFrameReleaseCount, $"{label} 99->100ms must return buffer with ReleaseBuffer(0, false) once.");
            Assert.AreEqual(nonZeroBefore, stream.NonZeroReleaseCount, $"{label} 99->100ms must send 0 stale frames.");
            Assert.AreEqual(samplesBefore, stream.RecordedLeft.Count, $"{label} 99->100ms must not commit stale audio.");
            Assert.AreEqual(beginsBefore, permit.BeginAttemptCount, $"{label} 99->100ms must abort before TryBegin.");
            Assert.AreEqual(0, ear.Queue.Stats.QueuedFrames, $"{label} 99->100ms must flush queued audio after releasing buffer.");
            Assert.AreEqual(stateCountBefore + 1, stream.GetStateCount, $"{label} 99->100ms must run 100 ms monitor check after releasing buffer.");
            Assert.IsFalse(stream.QueryWhileBufferHeldViolation, $"{label} 99->100ms must NOT query GetState while holding buffer.");
            Assert.IsFalse(stream.DoubleReleaseViolation);
            Assert.AreEqual(stream.GetBufferCount, stream.ReleaseBufferCount);

            // Subsequent render event after flush must output pure silence (0 stale remainder leaked!).
            clock.AdvanceMs(10);
            stream.TriggerRenderEvent();
            stream.WaitForWaitEntryCount(4);
            Assert.AreEqual(samplesBefore + 200, stream.RecordedLeft.Count);
            for (int i = 0; i < 200; i++)
            {
                Assert.AreEqual(0f, stream.RecordedLeft[samplesBefore + i],
                    $"{label}: stale remainder leaked at frame {i} on next refill.");
            }

            StopResult stop = ear.Stop();
            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
        }

        // Cases 3 & 4: 999 ms -> 1,000 ms stall deadline crossed during GetBuffer or during OnAfterFillBeforePermit.
        foreach (bool advanceInGetBuffer in new[] { true, false })
        {
            var clock = new FakeClock();
            bool armed = false;
            var stream = new FakeRenderStream(clock, bufferFrames: 480)
            {
                RecordReleasedAudio = true,
                PaddingValueProvider = (cap, started) => started ? cap - 240 : 0
            };
            var permit = new TrackingTransferPermit();

            using var ear = new EarOutput("ear-commit-stall", () => stream, clock);
            if (advanceInGetBuffer)
            {
                stream.OnGetBuffer = (_, started) =>
                {
                    if (started && armed)
                    {
                        armed = false;
                        clock.AdvanceMs(1); // 999 ms -> 1,000 ms during GetBuffer
                    }
                };
            }
            else
            {
                ear.OnAfterFillBeforePermit = () =>
                {
                    if (armed)
                    {
                        armed = false;
                        clock.AdvanceMs(1); // 999 ms -> 1,000 ms during fill before permit
                    }
                };
            }

            int session = ear.Queue.Start();
            ear.Start(permit);
            stream.WaitForWaitEntryCount(1);

            ear.Queue.Write(session, MakeRamp(startIndex: 1, count: 960));
            int nonZeroBefore = stream.NonZeroReleaseCount;
            int beginsBefore = permit.BeginAttemptCount;

            // Advance 999 ms, then cross 1,000 ms inside GetBuffer / OnAfterFillBeforePermit!
            clock.AdvanceMs(999);
            armed = true;
            stream.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            string label = advanceInGetBuffer ? "GetBuffer" : "OnAfterFillBeforePermit";
            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State, $"{label} 999->1000ms must close as Failed(ErrorTimeout).");
            Assert.AreEqual(RenderNative.ErrorTimeout, ear.Status.ErrorCode);
            Assert.AreEqual(1, stream.ZeroFrameReleaseCount, $"{label} 999->1000ms must return buffer with ReleaseBuffer(0, false) once.");
            Assert.AreEqual(nonZeroBefore, stream.NonZeroReleaseCount, $"{label} 999->1000ms must commit 0 frames after stall.");
            Assert.AreEqual(beginsBefore, permit.BeginAttemptCount, $"{label} 999->1000ms must abort before TryBegin.");
            Assert.IsFalse(stream.QueryWhileBufferHeldViolation, $"{label} 999->1000ms must NOT probe GetState while holding buffer.");
            Assert.IsFalse(stream.DoubleReleaseViolation);
            Assert.AreEqual(stream.GetBufferCount, stream.ReleaseBufferCount);
            Assert.AreEqual(1, stream.StopCount);
            Assert.AreEqual(1, stream.ResetCount);
            Assert.AreEqual(1, stream.ReleaseAllCount);
        }
    }

    [TestMethod]
    public void Fix3_UnusedReleaseFailureOrExceptionOnRefillGap_FailsImmediatelyWithoutFurtherOutput()
    {
        foreach (bool throwException in new[] { false, true })
        {
            var clock = new FakeClock();
            bool armed = false;
            var stream = new FakeRenderStream(clock, bufferFrames: 960)
            {
                RecordReleasedAudio = true,
                PaddingValueProvider = (cap, started) => started ? cap - 200 : 0
            };

            if (throwException)
            {
                stream.OnReleaseBuffer = (frames, _, started) =>
                {
                    if (started && frames == 0)
                        throw new InvalidOperationException("Simulated ReleaseBuffer(0, false) exception");
                };
            }
            else
            {
                stream.ReleaseBufferResultProvider = (frames, _, started) =>
                    started && frames == 0 ? RenderOpResult.Fail(RenderNative.EFail) : RenderOpResult.Ok;
            }

            using var ear = new EarOutput("ear-unused-rel-fail", () => stream, clock)
            {
                OnAfterFillBeforePermit = () =>
                {
                    if (armed)
                    {
                        armed = false;
                        clock.AdvanceMs(1); // 99 ms -> 100 ms -> triggers AbortedRefillGap -> ReleaseBuffer(0, false)
                    }
                }
            };

            int session = ear.Queue.Start();
            ear.Start(CreateActivePermit());
            stream.WaitForWaitEntryCount(1);

            ear.Queue.Write(session, MakeRamp(startIndex: 1, count: 960));
            stream.TriggerRenderEvent();
            stream.WaitForWaitEntryCount(2);

            int nonZeroBefore = stream.NonZeroReleaseCount;
            int samplesBefore = stream.RecordedLeft.Count;

            clock.AdvanceMs(99);
            armed = true;
            stream.TriggerRenderEvent();

            // Must exit immediately as Failed rather than continuing to wait for another render event!
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            string label = throwException ? "throw" : "E_FAIL";
            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome, $"{label}: cleanup should confirm stop.");
            Assert.AreEqual(CaptureState.Failed, ear.Status.State, $"{label}: ReleaseBuffer(0, false) failure must fail output.");
            Assert.AreEqual(1, stream.ZeroFrameReleaseCount, $"{label}: ReleaseBuffer(0, false) must be called once.");
            Assert.AreEqual(nonZeroBefore, stream.NonZeroReleaseCount, $"{label}: no further audio may be committed.");
            Assert.AreEqual(samplesBefore, stream.RecordedLeft.Count);
            Assert.IsFalse(stream.DoubleReleaseViolation);
            Assert.AreEqual(stream.GetBufferCount, stream.ReleaseBufferCount);
            Assert.AreEqual(1, stream.StopCount);
            Assert.AreEqual(1, stream.ResetCount);
            Assert.AreEqual(1, stream.ReleaseAllCount);
        }
    }

    [TestMethod]
    public void Fix3_StopRequestedWhileAt999To1000MsBoundary_TakesPriorityOverStallTimeout()
    {
        // Test all 3 stages: during GetBuffer, during OnAfterFillBeforePermit, and during ReleaseBuffer(0, false) after stall abort.
        foreach (string stage in new[] { "GetBuffer", "OnAfterFillBeforePermit", "ReleaseUnusedBuffer" })
        {
            var clock = new FakeClock();
            var entered = new ManualResetEventSlim(false);
            var resume = new ManualResetEventSlim(false);
            bool armed = false;

            var stream = new FakeRenderStream(clock, bufferFrames: 480)
            {
                PaddingValueProvider = (cap, started) => started ? cap - 240 : 0
            };

            using var ear = new EarOutput($"ear-stop-priority-{stage}", () => stream, clock);
            if (stage == "GetBuffer")
            {
                stream.OnGetBuffer = (_, started) =>
                {
                    if (started && armed)
                    {
                        armed = false;
                        entered.Set();
                        resume.Wait();
                    }
                };
            }
            else if (stage == "OnAfterFillBeforePermit")
            {
                ear.OnAfterFillBeforePermit = () =>
                {
                    if (armed)
                    {
                        armed = false;
                        entered.Set();
                        resume.Wait();
                    }
                };
            }
            else
            {
                // Advance to 1,000 ms in OnAfterFillBeforePermit (so AbortedStallDeadline is chosen),
                // then pause inside ReleaseBuffer(0, false) while Stop() arrives before CheckDeadlines runs!
                ear.OnAfterFillBeforePermit = () =>
                {
                    if (armed)
                    {
                        armed = false;
                        clock.AdvanceMs(1);
                    }
                };
                stream.OnReleaseBuffer = (frames, _, started) =>
                {
                    if (started && frames == 0)
                    {
                        entered.Set();
                        resume.Wait();
                    }
                };
            }

            ear.Start(CreateActivePermit());
            stream.WaitForWaitEntryCount(1);

            Task<StopResult>? stopTask = null;
            try
            {
                clock.AdvanceMs(999);
                armed = true;
                stream.TriggerRenderEvent();
                Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)), $"{stage}: worker did not reach pause point.");

                stopTask = Task.Run(() => ear.Stop());
                WaitUntil(() => ear.IsStopRequested);

                if (stage != "ReleaseUnusedBuffer")
                    clock.AdvanceMs(1); // 999 ms -> 1,000 ms AFTER stop request was accepted!
            }
            finally
            {
                resume.Set();
            }

            Assert.IsNotNull(stopTask);
            Assert.IsTrue(stopTask.Wait(TimeSpan.FromSeconds(5)), $"{stage}: Stop() timed out.");
            Assert.AreEqual(StopOutcome.Succeeded, stopTask.Result.Outcome, $"{stage}: Stop() should succeed.");
            Assert.AreEqual(CaptureState.Stopped, ear.Status.State,
                $"{stage}: stop request must take priority over 1 s stall timeout (must not become Failed 0x800705B4).");
            Assert.AreEqual(0, ear.Status.ErrorCode, $"{stage}: stopped output must have ErrorCode 0.");
            Assert.AreEqual(1, stream.ZeroFrameReleaseCount, $"{stage}: acquired buffer must be returned unused once.");
            Assert.AreEqual(stream.GetBufferCount, stream.ReleaseBufferCount);
            Assert.IsFalse(stream.DoubleReleaseViolation);
            Assert.IsFalse(stream.QueryWhileBufferHeldViolation);
            Assert.AreEqual(1, stream.StopCount);
            Assert.AreEqual(1, stream.ResetCount);
            Assert.AreEqual(1, stream.ReleaseAllCount);
        }
    }

    [TestMethod]
    public void Fix4_PermitCheckExceptionsAfterGetBufferAlwaysReleaseUnusedBufferOnce()
    {
        var clock = new FakeClock();

        // 1. IsEnabled() throws after GetBuffer succeeded in steady state -> ReleaseBuffer(0, false) called once.
        {
            var stream = new FakeRenderStream(clock, bufferFrames: 480);
            var permit = new TrackingTransferPermit();
            using var ear = new EarOutput("ear-isenabled-throw", () => stream, clock)
            {
                OnAfterFillBeforePermit = () => permit.ThrowOnNextIsEnabled = true
            };

            ear.Start(permit);
            stream.WaitForWaitEntryCount(1);
            stream.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(1, stream.ZeroFrameReleaseCount, "IsEnabled() exception must still return acquired buffer with ReleaseBuffer(0, false).");
            Assert.AreEqual(stream.GetBufferCount, stream.ReleaseBufferCount);
            Assert.IsFalse(stream.DoubleReleaseViolation);
            Assert.AreEqual(permit.BeginSuccessCount, permit.EndCount);
            Assert.AreEqual(1, stream.StopCount);
            Assert.AreEqual(1, stream.ResetCount);
            Assert.AreEqual(1, stream.ReleaseAllCount);
        }

        // 2. TryBegin() throws after GetBuffer succeeded in steady state -> ReleaseBuffer(0, false) called once.
        {
            var stream = new FakeRenderStream(clock, bufferFrames: 480);
            var permit = new TrackingTransferPermit();
            using var ear = new EarOutput("ear-trybegin-throw", () => stream, clock)
            {
                OnAfterFillBeforePermit = () => permit.ThrowOnNextTryBegin = true
            };

            ear.Start(permit);
            stream.WaitForWaitEntryCount(1);
            stream.TriggerRenderEvent();
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(1, stream.ZeroFrameReleaseCount, "TryBegin() exception must still return acquired buffer with ReleaseBuffer(0, false).");
            Assert.AreEqual(stream.GetBufferCount, stream.ReleaseBufferCount);
            Assert.IsFalse(stream.DoubleReleaseViolation);
            Assert.AreEqual(permit.BeginSuccessCount, permit.EndCount);
            Assert.AreEqual(1, stream.StopCount);
            Assert.AreEqual(1, stream.ResetCount);
            Assert.AreEqual(1, stream.ReleaseAllCount);
        }

        // 3. TryBegin() throws after GetBuffer succeeded during initial silence prefill -> ReleaseBuffer(0, false) once, Start never called.
        {
            var stream = new FakeRenderStream(clock, bufferFrames: 480);
            var permit = new TrackingTransferPermit { ThrowOnNextTryBegin = true };
            using var ear = new EarOutput("ear-init-trybegin-throw", () => stream, clock);

            ear.Start(permit);
            WaitUntil(() => !ear.HasActiveWorker);
            StopResult stop = ear.Stop();

            Assert.AreEqual(StopOutcome.Succeeded, stop.Outcome);
            Assert.AreEqual(CaptureState.Failed, ear.Status.State);
            Assert.AreEqual(0, stream.StartCount);
            Assert.AreEqual(1, stream.GetBufferCount);
            Assert.AreEqual(1, stream.ReleaseBufferCount);
            Assert.AreEqual(1, stream.ZeroFrameReleaseCount);
            Assert.IsFalse(stream.DoubleReleaseViolation);
            Assert.AreEqual(1, stream.ReleaseAllCount);
        }
    }

    private static TransferPermit CreateActivePermit()
    {
        var permit = new TransferPermit();
        Assert.IsTrue(permit.TryActivate());
        return permit;
    }

    private static AppController CreateControllerWithCustomEarStream(
        FakeClock clock,
        FakeRenderStream earStream,
        out FakeOutputHandle vmicHandle,
        out Func<int> getEarCreateCount)
    {
        var earInfo = new OutputDeviceInfo("ear-real-1", "Headphones", DestinationKind.Ear, IsPlaceholder: false);
        var vmicInfo = new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId,
            DestinationValidator.VirtualMicDisplayName,
            DestinationKind.VirtualMic,
            IsPlaceholder: false);

        var destCatalog = new FakeDestinationCatalog();
        destCatalog.PlaybackDevices.Add(earInfo);
        destCatalog.VirtualMics.Add(vmicInfo);

        FakeOutputHandle? capturedVmic = null;
        int earCreateCount = 0;
        var factory = new DelegateOutputFactory(
            createEar: id =>
            {
                Interlocked.Increment(ref earCreateCount);
                return new EarOutput(id, () => earStream, clock);
            },
            createVirtualMic: id =>
            {
                capturedVmic = new FakeOutputHandle(id, DestinationKind.VirtualMic) { IsPlaceholder = false };
                return capturedVmic;
            });

        var controller = new AppController(
            () => new MixEngine(() => new FakeEngineTimer()),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            destCatalog,
            new InMemoryPresetStore(),
            clock);

        Assert.IsTrue(controller.AddDestination(earInfo).Succeeded);
        Assert.IsTrue(controller.AddDestination(vmicInfo).Succeeded);

        // Start checking (opens Ear) then start sending (opens VirtualMic alongside Ear).
        controller.StartCheck();
        controller.WaitForReconcileIdle();
        controller.StartSend();
        controller.WaitForReconcileIdle();

        vmicHandle = capturedVmic!;
        getEarCreateCount = () => Volatile.Read(ref earCreateCount);
        return controller;
    }

    private static float[] MakeRamp(int startIndex, int count)
    {
        var data = new float[count];
        for (int i = 0; i < count; i++)
            data[i] = EncodeSample(startIndex + i);
        return data;
    }

    private static float EncodeSample(long index) => ((index % 1000) + 1) * 0.0005f;

    private static void AssertRampStereo(float[] stereo, int startIndex, int count)
    {
        for (int i = 0; i < count; i++)
        {
            float exp = EncodeSample(startIndex + i);
            Assert.AreEqual(exp, stereo[i * 2], 1e-6f, $"L mismatch at offset {i}");
            Assert.AreEqual(exp, stereo[i * 2 + 1], 1e-6f, $"R mismatch at offset {i}");
        }
    }

    private static void FillTaggedBlock(float[] block, ref long nextSeq)
    {
        for (int i = 0; i < block.Length; i++)
            block[i] = EncodeSample(nextSeq++);
    }

    private static void FillStrictMonotonicTagBlock(float[] block, ref long nextSeq)
    {
        // Encode monotonic integer tags into exact representable float range (0, 1] using 1..16,000,000?
        // Over 90,000 * 480 = 43.2M frames, use exact block-granular + frame-granular float or 24-bit?
        // Wait: float32 has 24 bits of exact mantissa (up to 16,777,216). Use 1..16M with block index?
        // Even better: encode block index (1..90,005 -> exact in float32!) * 1e-5f? No, we want frame-level monotonicity!
        // Within 15 min, 43.2M frames -> divide by 4? No, compare >= when same float step?
        // Wait: we can encode (nextSeq) with 480-frame resolution (block number 1..90,010) OR store exact int bits in a scaled float!
        // Actually: block index (1..90,010) fits with 7 bits to spare in 24-bit float mantissa!
        // Wait: 90,010 * 128 = 11,521,280 < 16,777,216! So if we increment tag by 1 every 4 frames (or use blockTag),
        // even simpler: use exact integer step `seq / 4`? Wait: if we compare `tag >= lastObservedTag` and assert block-level strict progress!
        // Let's keep it exact per-frame by testing within float32 exact precision? No, wait: float32 subnormals/exponents!
        // Better: `int blockTag = (int)((nextSeq - 1) / 480) + 1` -> wait: what if a frame repeats within the same block?
        // In float32, positive floats in (0, 1] have ~1,000,000,000 distinct representable bit patterns (0x00800000 .. 0x3F800000 = 1,056,964,608 distinct values)!
        // BitConverter.Int32BitsToSingle(0x10000000 + (int)nextSeq) is strictly increasing, finite, in (0, 1], and 100% lossless for 43.2M frames!!
        for (int i = 0; i < block.Length; i++)
        {
            block[i] = BitConverter.Int32BitsToSingle(0x10000000 + (int)nextSeq);
            nextSeq++;
        }
    }

    private static long DecodeMonotonicTag(float sample) =>
        BitConverter.SingleToInt32Bits(sample) - 0x10000000;

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for condition.");
            Thread.Yield();
        }
    }

    private sealed class DelegateOutputFactory(
        Func<string, IOutputHandle> createEar,
        Func<string, IOutputHandle> createVirtualMic) : IOutputFactory
    {
        public IOutputHandle CreateEar(string deviceId) => createEar(deviceId);
        public IOutputHandle CreateVirtualMic(string deviceId) => createVirtualMic(deviceId);
    }

    private sealed class TrackingTransferPermit : ILiveTransferPermit
    {
        private readonly Lock gate = new();
        private bool revoked;
        private bool disabled;
        private int inFlight;
        private int beginAttempts;
        private int beginSuccesses;
        private int ends;

        public bool RejectNextTryBegin { get; set; }
        public bool ThrowOnNextIsEnabled { get; set; }
        public bool ThrowOnNextTryBegin { get; set; }
        public int InFlight { get { lock (gate) return inFlight; } }
        public int BeginAttemptCount { get { lock (gate) return beginAttempts; } }
        public int BeginSuccessCount { get { lock (gate) return beginSuccesses; } }
        public int EndCount { get { lock (gate) return ends; } }

        public void Disable() { lock (gate) disabled = true; }
        public void Revoke() { lock (gate) { revoked = true; disabled = true; } }

        public bool IsRevoked() { lock (gate) return revoked; }
        public bool IsEnabled()
        {
            lock (gate)
            {
                if (ThrowOnNextIsEnabled)
                {
                    ThrowOnNextIsEnabled = false;
                    throw new InvalidOperationException("Simulated IsEnabled exception");
                }
                return !revoked && !disabled;
            }
        }

        public bool TryBegin()
        {
            lock (gate)
            {
                beginAttempts++;
                if (ThrowOnNextTryBegin)
                {
                    ThrowOnNextTryBegin = false;
                    throw new InvalidOperationException("Simulated TryBegin exception");
                }
                if (revoked || disabled || RejectNextTryBegin)
                {
                    RejectNextTryBegin = false;
                    return false;
                }

                inFlight++;
                beginSuccesses++;
                return true;
            }
        }

        public void End()
        {
            lock (gate)
            {
                if (inFlight <= 0)
                    throw new InvalidOperationException("Unbalanced End().");
                inFlight--;
                ends++;
            }
        }
    }

    private sealed class FakeRenderStream : IRenderStream
    {
        private readonly FakeClock clock;
        private readonly int bufferFrames;
        private readonly float[] scratch;
        private readonly AutoResetEvent wakeSignal = new(false);
        private readonly WaitHandle[] waitHandles = new WaitHandle[2];
        private readonly ManualResetEventSlim allocDoneEvent = new(false);
        private readonly object sync = new();

        private int ownerThreadId;
        private bool started;
        private bool bufferHeld;
        private RenderWaitResult nextWake = RenderWaitResult.TimedOut;
        private int nextWaitError;
        private int waitEntryCount;
        private int startCount;
        private int steadyBlockCount;
        private long allocStartBytes;

        public FakeRenderStream(FakeClock clock, int bufferFrames)
        {
            this.clock = clock;
            this.bufferFrames = bufferFrames;
            int scratchFrames = bufferFrames > 0 && bufferFrames <= 65_536 ? bufferFrames : 1024;
            scratch = new float[scratchFrames * 2];
        }

        public int LastWaitError { get; private set; }
        public RenderStreamOpenRequest? LastOpenRequest { get; private set; }
        public RenderOpResult OpenResult { get; set; } = RenderOpResult.Ok;
        public RenderOpResult GetStateResult { get; set; } = RenderOpResult.Ok;
        public RenderOpResult BufferSizeResult { get; set; } = RenderOpResult.Ok;
        public RenderOpResult StartResult { get; set; } = RenderOpResult.Ok;
        public RenderOpResult StopResult { get; set; } = RenderOpResult.Ok;
        public RenderOpResult ResetResult { get; set; } = RenderOpResult.Ok;
        public RenderReleaseResult ReleaseAllResult { get; set; } = RenderReleaseResult.Confirmed;

        public Func<int, bool, RenderOpResult>? GetCurrentPaddingResultProvider { get; set; }
        public Func<int, bool, int>? PaddingValueProvider { get; set; }
        public Action? OnBeforeSteadyGetCurrentPadding { get; set; }
        public Func<int, bool, RenderOpResult>? GetBufferResultProvider { get; set; }
        public Action<int, bool>? OnGetBuffer { get; set; }
        public Func<int, bool, bool, RenderOpResult>? ReleaseBufferResultProvider { get; set; }
        public Action<int, bool, bool>? OnReleaseBuffer { get; set; }

        public bool FillSentinelBeforeGetBuffer { get; set; }
        public bool RecordReleasedAudio { get; set; }
        public List<float> RecordedLeft { get; } = [];
        public List<float> RecordedRight { get; } = [];

        public int FastBatchRemaining { get; set; }
        public double FastStepMs { get; set; }
        public int AllocMeasureStartBlock { get; set; } = -1;
        public int AllocMeasureEndBlock { get; set; } = -1;
        public bool AllocMeasurementCompleted { get; private set; }
        public long MeasuredWorkerAllocatedBytes { get; private set; }

        public int OpenCount { get; private set; }
        public int GetStateCount { get; private set; }
        public int GetBufferCount { get; private set; }
        public int ReleaseBufferCount { get; private set; }
        public int ZeroFrameReleaseCount { get; private set; }
        public int NonZeroReleaseCount { get; private set; }
        public int SilentFlagReleaseCount { get; private set; }
        public int StartCount => Volatile.Read(ref startCount);
        public int StopCount { get; private set; }
        public int ResetCount { get; private set; }
        public int ReleaseAllCount { get; private set; }
        public int LastWaitTimeoutMs { get; private set; }

        public bool CrossThreadViolation { get; private set; }
        public bool DoubleGetViolation { get; private set; }
        public bool DoubleReleaseViolation { get; private set; }
        public bool QueryWhileBufferHeldViolation { get; private set; }
        public bool UnwrittenSentinelViolation { get; private set; }
        public bool StereoMismatchViolation { get; private set; }
        public bool NonFiniteOrRangeViolation { get; private set; }

        public void TriggerRenderEvent()
        {
            lock (sync)
                nextWake = RenderWaitResult.RenderEvent;
            wakeSignal.Set();
        }

        public void TriggerTimeout()
        {
            lock (sync)
            {
                nextWaitError = 0;
                nextWake = RenderWaitResult.TimedOut;
            }
            wakeSignal.Set();
        }

        public void TriggerWaitError(int hr)
        {
            lock (sync)
            {
                nextWaitError = hr;
                nextWake = RenderWaitResult.Error;
            }
            wakeSignal.Set();
        }

        public void WaitForStartCount(int minCount, int timeoutMs = 5_000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (sync)
            {
                while (startCount < minCount)
                {
                    int rem = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (rem <= 0)
                        throw new TimeoutException($"Timed out waiting for StartCount={minCount}.");
                    Monitor.Wait(sync, rem);
                }
            }
        }

        public void WaitForWaitEntryCount(int minCount, int timeoutMs = 5_000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (sync)
            {
                while (waitEntryCount < minCount)
                {
                    int rem = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (rem <= 0)
                        throw new TimeoutException($"Timed out waiting for WaitEntryCount={minCount} (current={waitEntryCount}).");
                    Monitor.Wait(sync, rem);
                }
            }
        }

        public void WaitForAllocMeasurementCompleted(int timeoutMs = 10_000)
        {
            if (!allocDoneEvent.Wait(timeoutMs))
                throw new TimeoutException("Timed out waiting for steady-state allocation measurement.");
        }

        public RenderOpResult Open(RenderStreamOpenRequest request)
        {
            ownerThreadId = Environment.CurrentManagedThreadId;
            OpenCount++;
            LastOpenRequest = request;
            return OpenResult;
        }

        public RenderOpResult GetState()
        {
            CheckThread();
            if (bufferHeld)
                QueryWhileBufferHeldViolation = true;
            GetStateCount++;
            return GetStateResult;
        }

        public RenderOpResult GetBufferSize(out int frames)
        {
            CheckThread();
            frames = bufferFrames;
            return BufferSizeResult;
        }

        public RenderOpResult GetCurrentPadding(out int paddingFrames)
        {
            CheckThread();
            paddingFrames = 0;

            if (started)
                OnBeforeSteadyGetCurrentPadding?.Invoke();

            if (GetCurrentPaddingResultProvider is not null)
            {
                RenderOpResult res = GetCurrentPaddingResultProvider(bufferFrames, started);
                if (!res.Succeeded)
                    return res;
            }

            paddingFrames = PaddingValueProvider is not null
                ? PaddingValueProvider(bufferFrames, started)
                : 0;
            return RenderOpResult.Ok;
        }

        public RenderOpResult GetBuffer(int framesRequested, out Span<float> stereoBuffer)
        {
            CheckThread();
            stereoBuffer = Span<float>.Empty;

            if (GetBufferResultProvider is not null)
            {
                RenderOpResult res = GetBufferResultProvider(framesRequested, started);
                if (!res.Succeeded)
                    return res;
            }

            if (bufferHeld)
                DoubleGetViolation = true;

            bufferHeld = true;
            GetBufferCount++;
            OnGetBuffer?.Invoke(framesRequested, started);

            Span<float> slice = scratch.AsSpan(0, framesRequested * 2);
            if (FillSentinelBeforeGetBuffer)
                slice.Fill(UnwrittenSentinel);

            stereoBuffer = slice;
            return RenderOpResult.Ok;
        }

        public RenderOpResult ReleaseBuffer(int framesWritten, bool silent)
        {
            CheckThread();
            ReleaseBufferCount++;

            if (!bufferHeld)
                DoubleReleaseViolation = true;
            bufferHeld = false;

            if (framesWritten == 0)
            {
                ZeroFrameReleaseCount++;
            }
            else
            {
                NonZeroReleaseCount++;
                if (silent)
                    SilentFlagReleaseCount++;

                int samples = framesWritten * 2;
                for (int i = 0; i < framesWritten; i++)
                {
                    float l = scratch[i * 2];
                    float r = scratch[i * 2 + 1];
                    if (FillSentinelBeforeGetBuffer && (l == UnwrittenSentinel || r == UnwrittenSentinel))
                        UnwrittenSentinelViolation = true;
                    if (l != r)
                        StereoMismatchViolation = true;
                    if (!float.IsFinite(l) || l < -1f || l > 1f)
                        NonFiniteOrRangeViolation = true;

                    if (RecordReleasedAudio)
                    {
                        RecordedLeft.Add(l);
                        RecordedRight.Add(r);
                    }
                }

                if (started && AllocMeasureStartBlock >= 0 && AllocMeasureEndBlock > AllocMeasureStartBlock)
                {
                    steadyBlockCount++;
                    if (steadyBlockCount == AllocMeasureStartBlock)
                    {
                        allocStartBytes = GC.GetAllocatedBytesForCurrentThread();
                    }
                    else if (steadyBlockCount == AllocMeasureEndBlock)
                    {
                        MeasuredWorkerAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocStartBytes;
                        AllocMeasurementCompleted = true;
                        allocDoneEvent.Set();
                    }
                }
            }

            OnReleaseBuffer?.Invoke(framesWritten, silent, started);

            if (ReleaseBufferResultProvider is not null)
                return ReleaseBufferResultProvider(framesWritten, silent, started);

            return RenderOpResult.Ok;
        }

        public RenderOpResult Start()
        {
            CheckThread();
            if (!StartResult.Succeeded)
                return StartResult;

            started = true;
            lock (sync)
            {
                startCount++;
                Monitor.PulseAll(sync);
            }
            return RenderOpResult.Ok;
        }

        public RenderOpResult Stop()
        {
            CheckThread();
            StopCount++;
            return StopResult;
        }

        public RenderOpResult Reset()
        {
            CheckThread();
            ResetCount++;
            return ResetResult;
        }

        public RenderWaitResult Wait(WaitHandle stopSignal, int timeoutMs)
        {
            CheckThread();
            LastWaitError = 0;
            LastWaitTimeoutMs = timeoutMs;

            if (FastBatchRemaining > 0)
            {
                if (stopSignal.WaitOne(0))
                    return RenderWaitResult.StopRequested;

                FastBatchRemaining--;
                if (FastStepMs > 0)
                    clock.AdvanceMs(FastStepMs);
                return RenderWaitResult.RenderEvent;
            }

            if (waitHandles[0] is null)
            {
                waitHandles[0] = stopSignal;
                waitHandles[1] = wakeSignal;
            }

            lock (sync)
            {
                waitEntryCount++;
                Monitor.PulseAll(sync);
            }

            int idx = WaitHandle.WaitAny(waitHandles);
            if (idx == 0)
                return RenderWaitResult.StopRequested;

            lock (sync)
            {
                LastWaitError = nextWaitError;
                return nextWake;
            }
        }

        public RenderReleaseResult ReleaseAll()
        {
            CheckThread();
            ReleaseAllCount++;
            return ReleaseAllResult;
        }

        private void CheckThread()
        {
            if (ownerThreadId != 0 && Environment.CurrentManagedThreadId != ownerThreadId)
                CrossThreadViolation = true;
        }
    }
}
