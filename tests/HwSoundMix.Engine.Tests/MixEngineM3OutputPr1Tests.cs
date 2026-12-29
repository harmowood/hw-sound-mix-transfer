using System.Collections.Concurrent;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Engine.Tests;

[TestClass]
public sealed class MixEngineM3OutputPr1Tests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void Cond08_UnadoptedLiveOutputSkipsMixingWritesPeaksAndStatsUntilSignaled()
    {
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var qSrc = new AudioQueue();
        int s = qSrc.Start();
        var qEar = new AudioQueue();
        var qLive = new AudioQueue();
        var flag = new OutputStartFlag();

        SourceId src = engine.AddSource(qSrc);
        OutputId ear = engine.AddOutput(qEar);
        OutputId live = engine.AddOutput(qLive, flag);
        engine.AutoReduce = false;
        engine.SetRoute(src, ear, new Route(true, 1.5f, false));
        engine.SetRoute(src, live, new Route(true, 1.5f, false));

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        // Loud audio that causes clipping on ear while live output is still unadopted (e.g. waiting for capture).
        qSrc.Write(s, MakeConstant(0.9f, 960));
        for (int b = 0; b < 5; b++)
        {
            qSrc.Write(s, MakeConstant(0.9f, Block));
            StepOneBlock(timer);
        }

        Assert.IsGreaterThan(0, qEar.Stats.QueuedFrames);
        Assert.IsGreaterThan(0f, engine.TakeOutputPeak(ear));
        Assert.IsGreaterThan(0L, engine.GetStats(ear).ClippedFrames);

        Assert.AreEqual(0, qLive.Stats.QueuedFrames);
        Assert.AreEqual(0f, engine.TakeOutputPeak(live));
        Assert.AreEqual(new OutputStats(1f, 0), engine.GetStats(live));
        Assert.IsFalse(flag.IsAdopted);

        engine.Stop();
    }

    [TestMethod]
    public void Cond08_SendRestartExcludesPreBoundaryAndStraddlingAudioMatchesZeroedControlAndPreservesEar()
    {
        // Main engine: continuous Ear + restarting live VirtualMic, plus a silent source row (must not block).
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        // Reference engine: same inputs for Ear (no live output) and a zeroed-old-audio control for live output.
        var refTimer = new FakeEngineTimer();
        using var refEngine = new MixEngine(() => refTimer);

        var qSrc = new AudioQueue();
        var qSilent = new AudioQueue();
        int sSrc = qSrc.Start();
        _ = qSilent.Start(); // never receives writes

        var qEar = new AudioQueue();
        var qLive1 = new AudioQueue();
        var flag1 = new OutputStartFlag();

        SourceId src = engine.AddSource(qSrc);
        SourceId silentSrc = engine.AddSource(qSilent);
        OutputId ear = engine.AddOutput(qEar);
        OutputId live1 = engine.AddOutput(qLive1, flag1);
        engine.SetRoutes(ear, [(src, new Route(true, 0.5f, false)), (silentSrc, new Route(true, 0.5f, false))]);
        engine.SetRoutes(live1, [(src, new Route(true, 0.75f, false)), (silentSrc, new Route(true, 0.75f, false))]);

        var qRefEarSrc = new AudioQueue();
        var qRefLiveSrc = new AudioQueue();
        int sRefEar = qRefEarSrc.Start();
        int sRefLive = qRefLiveSrc.Start();
        var qRefEar = new AudioQueue();
        var qRefLive = new AudioQueue();

        SourceId refEarSrc = refEngine.AddSource(qRefEarSrc);
        SourceId refLiveSrc = refEngine.AddSource(qRefLiveSrc);
        OutputId refEar = refEngine.AddOutput(qRefEar);
        OutputId refLive = refEngine.AddOutput(qRefLive);
        refEngine.SetRoute(refEarSrc, refEar, new Route(true, 0.5f, false));
        refEngine.SetRoute(refLiveSrc, refLive, new Route(true, 0.75f, false));

        engine.Start();
        refEngine.Start();
        timer.WaitForWorkerWaiting(1);
        refTimer.WaitForWorkerWaiting(1);

        // Phase 1: old audio (+0.25) flows through both Ear and Live1.
        // Prime qRefLiveSrc with zeros so it exits AudioQueue's 960-frame prebuffer in lockstep with qSrc.
        flag1.Signal();
        float[] old1 = MakeConstant(0.25f, 960);
        qSrc.Write(sSrc, old1);
        qRefEarSrc.Write(sRefEar, old1);
        qRefLiveSrc.Write(sRefLive, new float[960]);
        StepOneBlock(timer);
        StepOneBlock(refTimer);
        StepOneBlock(timer);
        StepOneBlock(refTimer);

        // Stop sending (remove live1) while Ear keeps receiving waiting audio (+0.5).
        engine.RemoveOutput(live1);
        Assert.IsTrue(flag1.IsExpired);

        // Re-register new live2 (still waiting for capture -> not signaled yet).
        var qLive2 = new AudioQueue();
        var flag2 = new OutputStartFlag();
        OutputId live2 = engine.AddOutput(qLive2, flag2);
        engine.SetRoutes(live2, [(src, new Route(true, 0.75f, false)), (silentSrc, new Route(true, 0.75f, false))]);

        // Queue waiting audio: 1,160 frames of +0.5 (2 full blocks + 200 frames into the 3rd block!).
        float[] waiting = MakeConstant(0.5f, 1_160);
        qSrc.Write(sSrc, waiting);
        qRefEarSrc.Write(sRefEar, waiting);
        qRefLiveSrc.Write(sRefLive, new float[1_160]);

        // Run 1 block while live2 is still unadopted: consumes 480 of waiting audio (680 remain in qSrc and qRefLiveSrc).
        StepOneBlock(timer);
        StepOneBlock(refTimer);
        Assert.AreEqual(0, qLive2.Stats.QueuedFrames);

        // Now live2 flushes and signals start boundary while 680 frames of waiting (+0.5) are still queued!
        qLive2.Flush();
        Assert.IsTrue(flag2.Signal());

        // Reset reference live output at the exact same adoption block so its timeline aligns with live2.
        refEngine.RemoveOutput(refLive);
        qRefLive = new AudioQueue();
        refLive = refEngine.AddOutput(qRefLive);
        refEngine.SetRoute(refLiveSrc, refLive, new Route(true, 0.75f, false));

        // Step the adoption block: adopts flag2 with boundary = current WritePosition (after the 680 waiting frames),
        // and reads the first 480 of those 680 waiting frames (200 waiting frames remain in qSrc).
        StepOneBlock(timer);
        StepOneBlock(refTimer);
        Assert.IsTrue(flag2.IsAdopted);

        // Now write 280 frames of new audio (+0.125) to complete the straddling block (200 waiting + 280 new = 480),
        // followed by 2 full blocks (960 frames) of new audio (+0.125).
        float[] newAudio = MakeConstant(0.125f, 280 + 960);
        qSrc.Write(sSrc, newAudio);
        qRefEarSrc.Write(sRefEar, newAudio);
        qRefLiveSrc.Write(sRefLive, newAudio);

        // Step 5 more blocks so all straddling + new blocks propagate through Mixer's 10 ms held block.
        for (int b = 0; b < 5; b++)
        {
            StepOneBlock(timer);
            StepOneBlock(refTimer);
        }

        // Verify live2 matches zeroed-old-audio control bit-for-bit across all 6 blocks (including the straddling block!),
        // with 0 samples of old (+0.25) or waiting (+0.5).
        var actualLiveBlock = new float[Block];
        var refLiveBlock = new float[Block];
        bool sawStraddlingTransition = false;
        bool sawFullNewBlock = false;
        for (int b = 0; b < 6; b++)
        {
            qLive2.Read(actualLiveBlock);
            qRefLive.Read(refLiveBlock);
            AssertSpanBitEqual(refLiveBlock, actualLiveBlock);
            for (int n = 0; n < Block; n++)
            {
                Assert.IsLessThanOrEqualTo(0.125f * 0.75f + 1e-6f, actualLiveBlock[n],
                    $"Pre-boundary audio leaked into live2 at block {b}, sample {n}: {actualLiveBlock[n]}");
            }

            if (actualLiveBlock[0] == 0f && actualLiveBlock[199] == 0f && actualLiveBlock[200] > 0.05f)
                sawStraddlingTransition = true;
            if (actualLiveBlock[0] > 0.05f && actualLiveBlock[Block - 1] > 0.05f)
                sawFullNewBlock = true;
        }
        Assert.IsTrue(sawStraddlingTransition, "Straddling block must have 200 zeros followed by 280 new samples.");
        Assert.IsTrue(sawFullNewBlock, "Full new audio block must arrive on live2 without waiting for silent source.");

        // Verify Ear matches reference Ear bit-for-bit across the entire run!
        var actualEarBlock = new float[Block];
        var refEarBlock = new float[Block];
        for (int b = 0; b < 9; b++)
        {
            qEar.Read(actualEarBlock);
            qRefEar.Read(refEarBlock);
            AssertSpanBitEqual(refEarBlock, actualEarBlock);
        }

        // Changing route/gain after adoption must NOT recreate boundaries (audio continues uninterrupted).
        engine.SetRoutes(live2, [(src, new Route(true, 1.0f, false))]);
        qSrc.Write(sSrc, MakeConstant(0.2f, 960));
        StepOneBlock(timer);
        StepOneBlock(timer);
        StepOneBlock(timer);
        Assert.IsGreaterThan(0.15f, engine.TakeOutputPeak(live2));

        engine.Stop();
    }

    [TestMethod]
    public void Cond08_SkippedBlocksFlushAndSourceReplacementClearBoundaryCorrectly()
    {
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var qSrc = new AudioQueue();
        int s1 = qSrc.Start();
        var qLive = new AudioQueue();
        var flag = new OutputStartFlag();

        SourceId src1 = engine.AddSource(qSrc);
        OutputId live = engine.AddOutput(qLive, flag);
        engine.SetRoute(src1, live, new Route(true, 1f, false));

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        // Queue 1,440 old frames (+0.5), adopt flag, then trigger skipped > 0 (advancing 30 ms -> skipped=3).
        qSrc.Write(s1, MakeConstant(0.5f, 1_440));
        flag.Signal();

        int waitCount = timer.WaitEntryCount;
        timer.AdvanceMs(30); // triggers skipped > 0 -> Flush() before AdoptSignaledOutputs
        timer.WaitForWorkerWaiting(waitCount + 1);
        Assert.IsGreaterThan(0L, engine.Status.SkippedBlocks);

        // Write post-skip new audio (+0.2) -> must NOT be muted by stale boundary!
        qSrc.Write(s1, MakeConstant(0.2f, 960));
        StepOneBlock(timer);
        StepOneBlock(timer);
        StepOneBlock(timer);

        var outBlock = new float[Block];
        bool sawPostSkip = false;
        for (int b = 0; b < 4; b++)
        {
            qLive.Read(outBlock);
            for (int n = 0; n < Block; n++)
            {
                Assert.IsLessThanOrEqualTo(0.2f + 1e-5f, outBlock[n], $"Old pre-skip audio leaked: {outBlock[n]}");
                if (outBlock[n] > 0.15f)
                    sawPostSkip = true;
            }
        }
        Assert.IsTrue(sawPostSkip, "Post-skip audio must reach live output.");

        // Now verify source generation replacement clears old boundary:
        // Re-register a second live output with an active boundary at 1,000, then replace src1 in the same slot.
        var qLive2 = new AudioQueue();
        var flag2 = new OutputStartFlag();
        OutputId live2 = engine.AddOutput(qLive2, flag2);
        engine.SetRoute(src1, live2, new Route(true, 1f, false));
        qSrc.Write(s1, MakeConstant(0.6f, 1_920));
        flag2.Signal();
        StepOneBlock(timer); // adopts live2 with boundary at current WritePosition

        // Replace source in the same slot with a fresh AudioQueue (session starts at 0).
        engine.RemoveSource(src1);
        var qSrc2 = new AudioQueue();
        int s2 = qSrc2.Start();
        SourceId src2 = engine.AddSource(qSrc2);
        Assert.AreEqual(src1.Slot, src2.Slot);
        engine.SetRoute(src2, live2, new Route(true, 1f, false));
        StepOneBlock(timer); // applies source generation change (ResetSource + Flush + clears old boundary)

        qSrc2.Write(s2, MakeConstant(0.3f, 960));
        StepOneBlock(timer);
        StepOneBlock(timer);
        StepOneBlock(timer);

        Assert.IsGreaterThan(0.25f, engine.TakeOutputPeak(live2));

        engine.Stop();
    }

    [TestMethod]
    public void Cond08_StopExpiresOldFlagsStartDoesNotReviveAndLateSignalIsIgnored()
    {
        var timer1 = new FakeEngineTimer();
        var timer2 = new FakeEngineTimer();
        int timerIndex = 0;
        using var engine = new MixEngine(() => Interlocked.Increment(ref timerIndex) == 1 ? timer1 : timer2);

        var qSrc = new AudioQueue();
        int s = qSrc.Start();
        var qAdopted = new AudioQueue();
        var qUnadopted = new AudioQueue();
        var adoptedFlag = new OutputStartFlag();
        var unadoptedFlag = new OutputStartFlag();

        SourceId src = engine.AddSource(qSrc);
        OutputId outAdopted = engine.AddOutput(qAdopted, adoptedFlag);
        OutputId outUnadopted = engine.AddOutput(qUnadopted, unadoptedFlag);
        engine.SetRoute(src, outAdopted, new Route(true, 1f, false));
        engine.SetRoute(src, outUnadopted, new Route(true, 1f, false));

        engine.Start();
        timer1.WaitForWorkerWaiting(1);

        adoptedFlag.Signal();
        qSrc.Write(s, MakeConstant(0.4f, 960));
        StepOneBlock(timer1);
        StepOneBlock(timer1);
        Assert.IsTrue(adoptedFlag.IsAdopted);
        Assert.IsFalse(unadoptedFlag.IsAdopted);

        // Stop must expire both adopted and unadopted flags.
        engine.Stop();
        Assert.IsTrue(adoptedFlag.IsExpired);
        Assert.IsTrue(unadoptedFlag.IsExpired);

        // Late Signal after Stop must be ignored.
        Assert.IsFalse(adoptedFlag.Signal());
        Assert.IsFalse(unadoptedFlag.Signal());

        // Restart WITHOUT removing the old live outputs: Start must NOT revive or auto-adopt them.
        engine.Start();
        timer2.WaitForWorkerWaiting(1);

        qSrc.Write(s, MakeConstant(0.5f, 960));
        for (int b = 0; b < 4; b++)
        {
            qSrc.Write(s, MakeConstant(0.5f, Block));
            StepOneBlock(timer2);
        }

        Assert.IsFalse(unadoptedFlag.Signal());
        Assert.AreEqual(0, qAdopted.Stats.QueuedFrames);
        Assert.AreEqual(0, qUnadopted.Stats.QueuedFrames);
        Assert.AreEqual(0f, engine.TakeOutputPeak(outAdopted));
        Assert.AreEqual(0f, engine.TakeOutputPeak(outUnadopted));
        Assert.AreEqual(new OutputStats(1f, 0), engine.GetStats(outAdopted));
        Assert.AreEqual(new OutputStats(1f, 0), engine.GetStats(outUnadopted));

        // Reusing an old flag for a new registration is rejected.
        engine.RemoveOutput(outAdopted);
        Assert.ThrowsExactly<ArgumentException>(() => engine.AddOutput(qAdopted, adoptedFlag));

        // Fresh registration with a new OutputStartFlag works normally.
        var freshFlag = new OutputStartFlag();
        OutputId outFresh = engine.AddOutput(qAdopted, freshFlag);
        engine.SetRoute(src, outFresh, new Route(true, 1f, false));
        qAdopted.Flush();
        Assert.IsTrue(freshFlag.Signal());
        StepOneBlock(timer2); // adopts freshFlag at current WritePosition
        Assert.IsTrue(freshFlag.IsAdopted);

        qSrc.Write(s, MakeConstant(0.3f, 960));
        StepOneBlock(timer2);
        StepOneBlock(timer2);
        StepOneBlock(timer2);
        Assert.IsGreaterThan(0.25f, engine.TakeOutputPeak(outFresh));

        engine.Stop();
    }

    [TestMethod]
    public void Cond08_AdoptPublishesIsAdoptedOnlyAfterAllInputBoundariesAreRecorded()
    {
        var enteredBeforeCommit = new ManualResetEventSlim(false);
        var allowCommit = new ManualResetEventSlim(false);
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(
            () => timer,
            onBeforeAdoptCommit: () =>
            {
                enteredBeforeCommit.Set();
                allowCommit.Wait();
            });

        var qSrc0 = new AudioQueue();
        var qSrc1 = new AudioQueue();
        int s0 = qSrc0.Start();
        int s1 = qSrc1.Start();
        var qLive = new AudioQueue();
        var flag = new OutputStartFlag();

        SourceId src0 = engine.AddSource(qSrc0);
        SourceId src1 = engine.AddSource(qSrc1);
        OutputId live = engine.AddOutput(qLive, flag);
        engine.SetRoutes(live, [(src0, new Route(true, 1f, false)), (src1, new Route(true, 1f, false))]);

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        // Pre-boundary audio on src0; src1 is empty.
        qSrc0.Write(s0, MakeConstant(0.25f, 960));
        Assert.IsTrue(flag.Signal());

        int waitCount = timer.WaitEntryCount;
        var writerStarted = new ManualResetEventSlim(false);
        var writerDone = new ManualResetEventSlim(false);
        Task writerTask = Task.Run(() =>
        {
            writerStarted.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => flag.IsAdopted, TimeSpan.FromSeconds(5)),
                "OutputStartFlag must publish IsAdopted after boundaries are recorded.");
            qSrc1.Write(s1, MakeConstant(0.4f, 960));
            writerDone.Set();
        });

        try
        {
            Assert.IsTrue(writerStarted.Wait(TimeSpan.FromSeconds(5)));
            timer.AdvanceMs(10);

            // Pause right after ResetOutput + peak reset + all input boundaries recorded, before TryCommitAdopt.
            Assert.IsTrue(enteredBeforeCommit.Wait(TimeSpan.FromSeconds(5)));

            // IsAdopted MUST still be false before commit, so the writer must not have published post-adopt audio yet.
            Assert.IsFalse(flag.IsAdopted);
            Assert.IsFalse(writerDone.Wait(TimeSpan.FromMilliseconds(50)));
            Assert.AreEqual(0, qSrc1.Stats.QueuedFrames);
            Assert.AreEqual(0f, engine.TakeOutputPeak(live));
            Assert.AreEqual(new OutputStats(1f, 0), engine.GetStats(live));

            allowCommit.Set();
            Assert.IsTrue(writerTask.Wait(TimeSpan.FromSeconds(5)));
            timer.WaitForWorkerWaiting(waitCount + 1);
        }
        finally
        {
            allowCommit.Set();
        }

        Assert.IsTrue(flag.IsAdopted);

        // Advance blocks so the 960 frames of 0.4f written after IsAdopted propagate to live.
        StepOneBlock(timer);
        StepOneBlock(timer);
        StepOneBlock(timer);

        // Pre-boundary 0.25f on src0 was excluded, while post-adopt 0.4f on src1 must arrive intact.
        Assert.AreEqual(0.4f, engine.TakeOutputPeak(live), 1e-4f);

        engine.Stop();
    }

    [TestMethod]
    public void Cond08_ExpireDuringAdoptPreparationAbortsAdoptionAndLeavesOutputSilent()
    {
        var enteredBeforeCommit = new ManualResetEventSlim(false);
        var allowCommit = new ManualResetEventSlim(false);
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(
            () => timer,
            onBeforeAdoptCommit: () =>
            {
                enteredBeforeCommit.Set();
                allowCommit.Wait();
            });

        var qSrc = new AudioQueue();
        int s = qSrc.Start();
        var qLive = new AudioQueue();
        var flag = new OutputStartFlag();

        SourceId src = engine.AddSource(qSrc);
        OutputId live = engine.AddOutput(qLive, flag);
        engine.AutoReduce = false;
        engine.SetRoute(src, live, new Route(true, 1.5f, false));

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        qSrc.Write(s, MakeConstant(0.9f, 960));
        Assert.IsTrue(flag.Signal());

        int waitCount = timer.WaitEntryCount;
        try
        {
            timer.AdvanceMs(10);
            Assert.IsTrue(enteredBeforeCommit.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(flag.IsAdopted);

            // Expire the flag mid-adoption before TryCommitAdopt runs.
            flag.Expire();
            Assert.IsTrue(flag.IsExpired);

            allowCommit.Set();
            timer.WaitForWorkerWaiting(waitCount + 1);
        }
        finally
        {
            allowCommit.Set();
        }

        Assert.IsFalse(flag.IsAdopted);
        Assert.IsTrue(flag.IsExpired);

        // Subsequent blocks with loud audio must NOT adopt, mix, write, clip, or update peaks.
        qSrc.Write(s, MakeConstant(0.9f, 960));
        for (int b = 0; b < 4; b++)
        {
            qSrc.Write(s, MakeConstant(0.9f, Block));
            StepOneBlock(timer);
        }

        Assert.AreEqual(0, qLive.Stats.QueuedFrames);
        Assert.AreEqual(0f, engine.TakeOutputPeak(live));
        Assert.AreEqual(new OutputStats(1f, 0), engine.GetStats(live));

        engine.Stop();
    }

    [TestMethod]
    public void Cond08_AudioThreadAllocatesZeroBytesWithLiveOutputBoundaries()
    {
        const int warmupBlocks = 20;
        const int measureBlocks = 1_000;

        long allocBefore = 0;
        long allocAfter = -1;
        var done = new ManualResetEventSlim(false);
        var qSrc = new AudioQueue();
        int sSrc = qSrc.Start();
        float[] audioBlock = MakeConstant(0.3f, Block);
        var qLive = new AudioQueue();
        var flag = new OutputStartFlag();

        var timer = new FakeEngineTimer();
        timer.OnWaitUntil = (targetTicks, entry) =>
        {
            qSrc.Write(sSrc, audioBlock);
            if (entry == warmupBlocks)
                allocBefore = GC.GetAllocatedBytesForCurrentThread();
            else if (entry == warmupBlocks + measureBlocks)
            {
                allocAfter = GC.GetAllocatedBytesForCurrentThread();
                done.Set();
                return (true, TimerWaitResult.StopRequested, 0);
            }

            timer.SetTimeTicks(targetTicks);
            return (true, TimerWaitResult.Ready, 0);
        };

        using var engine = new MixEngine(() => timer);
        qSrc.Write(sSrc, MakeConstant(0.3f, 960));
        SourceId src = engine.AddSource(qSrc);
        OutputId live = engine.AddOutput(qLive, flag);
        engine.SetRoute(src, live, new Route(true, 1f, false));
        flag.Signal();

        engine.Start();
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(10)));
        engine.Stop();

        Assert.AreEqual(0L, allocAfter - allocBefore, $"Audio thread allocated {allocAfter - allocBefore} bytes.");
    }

    [TestMethod]
    public void Cond11_OutputObserverCountsPerEngineAndOutputIdAndDetectsMissingAndDoubleRemovals()
    {
        var observer = new RecordingOutputObserver();
        var timer1 = new FakeEngineTimer();
        var timer2 = new FakeEngineTimer();

        using var engine1 = new MixEngine(() => timer1, outputObserver: observer);
        using var engine2 = new MixEngine(() => timer2, outputObserver: observer);

        var qA = new AudioQueue();
        var qB = new AudioQueue();
        var qC = new AudioQueue();

        // Normal AddOutput & live AddOutput both record (engine, queue, OutputId).
        OutputId idA1 = engine1.AddOutput(qA);
        OutputId idB1 = engine1.AddOutput(qB, new OutputStartFlag());

        // Failed AddOutput (duplicate queue) must NOT record an add.
        Assert.ThrowsExactly<ArgumentException>(() => engine1.AddOutput(qA));

        // Slot reuse on engine1 (new Generation) and same numeric OutputId on engine2 are distinguished by engine ref.
        engine1.RemoveOutput(idA1);
        OutputId idA2 = engine1.AddOutput(qA);
        Assert.AreEqual(idA1.Slot, idA2.Slot);
        Assert.AreNotEqual(idA1.Generation, idA2.Generation);

        OutputId idC_eng2 = engine2.AddOutput(qC);
        Assert.AreEqual(idA1, idC_eng2); // same numeric (Slot=0, Gen=1) on a different engine!

        // Double removal of idA1 throws ArgumentException, yet observer counts entry=2, success=1!
        Assert.ThrowsExactly<ArgumentException>(() => engine1.RemoveOutput(idA1));

        // Unknown OutputId removal throws ArgumentException, yet observer counts entry=1, success=0!
        var unknownId = new OutputId(7, 999);
        Assert.ThrowsExactly<ArgumentException>(() => engine1.RemoveOutput(unknownId));

        // Deliberately omit removing idB1 to verify leak detection (added=1, entered=0, removed=0).
        engine1.RemoveOutput(idA2);
        engine2.RemoveOutput(idC_eng2);

        // Verify per-(engineRef, OutputId) counts.
        Assert.AreEqual(1, observer.CountAdded(engine1, qA, idA1));
        Assert.AreEqual(2, observer.CountRemoveEntered(engine1, idA1));
        Assert.AreEqual(1, observer.CountRemoved(engine1, idA1));

        Assert.AreEqual(1, observer.CountAdded(engine1, qA, idA2));
        Assert.AreEqual(1, observer.CountRemoveEntered(engine1, idA2));
        Assert.AreEqual(1, observer.CountRemoved(engine1, idA2));

        // Missing removal detected!
        Assert.AreEqual(1, observer.CountAdded(engine1, qB, idB1));
        Assert.AreEqual(0, observer.CountRemoveEntered(engine1, idB1));
        Assert.AreEqual(0, observer.CountRemoved(engine1, idB1));

        // Engine2's identical numeric OutputId is tracked independently from engine1's idA1.
        Assert.AreEqual(1, observer.CountAdded(engine2, qC, idC_eng2));
        Assert.AreEqual(1, observer.CountRemoveEntered(engine2, idC_eng2));
        Assert.AreEqual(1, observer.CountRemoved(engine2, idC_eng2));

        // Unknown ID recorded on entry only.
        Assert.AreEqual(1, observer.CountRemoveEntered(engine1, unknownId));
        Assert.AreEqual(0, observer.CountRemoved(engine1, unknownId));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Cond11_ObserverPauseOnAddOrRemoveDoesNotDeadlockConcurrentStop(bool pauseOnAdd)
    {
        var enteredHook = new ManualResetEventSlim(false);
        var releaseHook = new ManualResetEventSlim(false);
        bool armed = false;
        var observer = new RecordingOutputObserver
        {
            OnAddedHook = (_, _, _) =>
            {
                if (!pauseOnAdd || !Volatile.Read(ref armed))
                    return;
                enteredHook.Set();
                releaseHook.Wait();
            },
            OnRemoveEnteredHook = (_, _) =>
            {
                if (pauseOnAdd || !Volatile.Read(ref armed))
                    return;
                enteredHook.Set();
                releaseHook.Wait();
            }
        };

        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer, outputObserver: observer);
        var qInitial = new AudioQueue();
        OutputId initialId = engine.AddOutput(qInitial);

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        Volatile.Write(ref armed, true);
        var qSecond = new AudioQueue();
        OutputId addedSecondId = default;
        Task opTask = pauseOnAdd
            ? Task.Run(() => addedSecondId = engine.AddOutput(qSecond))
            : Task.Run(() => engine.RemoveOutput(initialId));

        try
        {
            Assert.IsTrue(enteredHook.Wait(TimeSpan.FromSeconds(5)), "Observer hook was not reached.");

            // Run Stop() on a separate task and assert it finishes BEFORE releaseHook is released.
            Task stopTask = Task.Run(() => engine.Stop());
            Assert.IsTrue(stopTask.Wait(TimeSpan.FromSeconds(2)),
                "Stop() must complete while observer hook is still paused.");
            Assert.AreEqual(EngineState.Stopped, engine.Status.State);
            Assert.IsFalse(opTask.IsCompleted, "Operation task must still be paused inside observer hook.");
        }
        finally
        {
            releaseHook.Set();
        }

        Assert.IsTrue(opTask.Wait(TimeSpan.FromSeconds(5)));
        if (pauseOnAdd)
        {
            Assert.AreEqual(1, observer.CountAdded(engine, qSecond, addedSecondId));
        }
        else
        {
            Assert.AreEqual(1, observer.CountRemoveEntered(engine, initialId));
            Assert.AreEqual(1, observer.CountRemoved(engine, initialId));
        }
    }

    private static void StepOneBlock(FakeEngineTimer timer)
    {
        int current = timer.WaitEntryCount;
        timer.AdvanceMs(10);
        timer.WaitForWorkerWaiting(current + 1);
    }

    private static float[] MakeConstant(float value, int length)
    {
        var data = new float[length];
        Array.Fill(data, value);
        return data;
    }

    private static void AssertSpanBitEqual(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        Assert.AreEqual(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.AreEqual(
                BitConverter.SingleToInt32Bits(expected[i]),
                BitConverter.SingleToInt32Bits(actual[i]),
                $"Sample mismatch at {i}: expected {expected[i]}, actual {actual[i]}.");
        }
    }

    private sealed class RecordingOutputObserver : IMixEngineOutputObserver
    {
        private readonly ConcurrentQueue<(MixEngine Engine, AudioQueue Queue, OutputId Id)> added = new();
        private readonly ConcurrentQueue<(MixEngine Engine, OutputId Id)> removeEntered = new();
        private readonly ConcurrentQueue<(MixEngine Engine, OutputId Id)> removed = new();

        public Action<MixEngine, AudioQueue, OutputId>? OnAddedHook { get; set; }
        public Action<MixEngine, OutputId>? OnRemoveEnteredHook { get; set; }

        public void OnOutputAdded(MixEngine engine, AudioQueue queue, OutputId outputId)
        {
            added.Enqueue((engine, queue, outputId));
            OnAddedHook?.Invoke(engine, queue, outputId);
        }

        public void OnRemoveOutputEntered(MixEngine engine, OutputId outputId)
        {
            removeEntered.Enqueue((engine, outputId));
            OnRemoveEnteredHook?.Invoke(engine, outputId);
        }

        public void OnOutputRemoved(MixEngine engine, OutputId outputId) =>
            removed.Enqueue((engine, outputId));

        public int CountAdded(MixEngine engine, AudioQueue queue, OutputId id) =>
            added.Count(x => ReferenceEquals(x.Engine, engine) && ReferenceEquals(x.Queue, queue) && x.Id == id);

        public int CountRemoveEntered(MixEngine engine, OutputId id) =>
            removeEntered.Count(x => ReferenceEquals(x.Engine, engine) && x.Id == id);

        public int CountRemoved(MixEngine engine, OutputId id) =>
            removed.Count(x => ReferenceEquals(x.Engine, engine) && x.Id == id);
    }
}
