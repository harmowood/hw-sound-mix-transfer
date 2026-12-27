using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Engine.Tests;

[TestClass]
public sealed class MixEngineTests
{
    private const int Block = MixFormat.BlockFrames;
    private static readonly float[] Frequencies = [500f, 700f, 1_100f, 1_700f];

    [TestMethod]
    public void C01_UnroutedSourcesProduceAllZeroOutputs()
    {
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var sources = new AudioQueue[4];
        var sessions = new int[4];
        for (int i = 0; i < 4; i++)
        {
            sources[i] = new AudioQueue();
            sessions[i] = sources[i].Start();
            engine.AddSource(sources[i]);
        }

        var outputs = new AudioQueue[3];
        for (int i = 0; i < 3; i++)
        {
            outputs[i] = new AudioQueue();
            engine.AddOutput(outputs[i]);
        }

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        var block = new float[Block];
        for (int b = 0; b < 8; b++)
        {
            for (int s = 0; s < 4; s++)
                sources[s].Write(sessions[s], MakeSine(Frequencies[s], b, 0.4f));

            StepOneBlock(timer);
            for (int o = 0; o < 3; o++)
            {
                Array.Fill(block, 99f);
                outputs[o].Read(block);
                AssertAllZero(block);
            }
        }

        engine.Stop();
    }

    [TestMethod]
    public void C02_RoutedMixesMatchSelectedTonesAndFourthSourceIsBitIdentical()
    {
        float[][] silentFourth = RunStandardMixScenario(fourthAmp: 0f, totalBlocks: 24);
        float[][] loudFourth = RunStandardMixScenario(fourthAmp: 1f, totalBlocks: 24);

        for (int o = 0; o < 3; o++)
            AssertBitEqual(silentFourth[o], loudFourth[o]);

        // Verify steady-state spectrum (skip initial 6 blocks of buffering/ramp, measure 10 blocks = 100 ms)
        int start = 6 * Block;
        int len = 10 * Block;
        AssertSelectedTones(silentFourth[0].AsSpan(start, len), expectedPresent: [700, 1_100], expectedAbsent: [500, 1_700]);
        AssertSelectedTones(silentFourth[1].AsSpan(start, len), expectedPresent: [500, 1_100], expectedAbsent: [700, 1_700]);
        AssertSelectedTones(silentFourth[2].AsSpan(start, len), expectedPresent: [500, 700, 1_100], expectedAbsent: [1_700]);
    }

    [TestMethod]
    public void C03_StoppedOrSilentSourceAffectsOnlyItself()
    {
        float[][] baseline = RunC03Scenario(stopSource0AtBlock: -1, stopWritingSource0AtBlock: -1);
        float[][] queueStopped = RunC03Scenario(stopSource0AtBlock: 8, stopWritingSource0AtBlock: -1);
        float[][] writesStopped = RunC03Scenario(stopSource0AtBlock: -1, stopWritingSource0AtBlock: 8);

        // Output 0 (A-out: B + Self, does not include source 0 = A) must be bit-identical to baseline.
        AssertBitEqual(baseline[0], queueStopped[0]);
        AssertBitEqual(baseline[0], writesStopped[0]);

        // Output 1 (B-out: A + Self): after source 0 stops at block 8, 500 Hz (A) disappears while 1100 Hz (Self) remains.
        int tailStart = 14 * Block;
        int tailLen = 10 * Block;
        AssertSelectedTones(queueStopped[1].AsSpan(tailStart, tailLen), expectedPresent: [1_100], expectedAbsent: [500]);
        AssertSelectedTones(writesStopped[1].AsSpan(tailStart, tailLen), expectedPresent: [1_100], expectedAbsent: [500]);

        // Output 2 (All-out: A + B + Self): B and Self remain, A disappears.
        AssertSelectedTones(queueStopped[2].AsSpan(tailStart, tailLen), expectedPresent: [700, 1_100], expectedAbsent: [500]);
        AssertSelectedTones(writesStopped[2].AsSpan(tailStart, tailLen), expectedPresent: [700, 1_100], expectedAbsent: [500]);
    }

    [TestMethod]
    public void C04_PausedOutputFlushResumesWithoutStaleAudioAndDoesNotAffectSiblings()
    {
        var baseline = RunC04Scenario(pauseOutput1: false);
        var paused = RunC04Scenario(pauseOutput1: true);

        // Sibling outputs 0 and 2 must be bit-identical even while output 1 stopped reading for 1 second.
        AssertBitEqual(baseline.Out0, paused.Out0);
        AssertBitEqual(baseline.Out2, paused.Out2);

        // Resumed output 1 must contain only the new 1,700 Hz signal and zero trace of the stale 500 Hz signal from the paused 1 second.
        double dbNew = MeasureDbfs(paused.Out1AfterResume, 1_700);
        double dbStale = MeasureDbfs(paused.Out1AfterResume, 500);
        Assert.IsGreaterThan(-25.0, dbNew, $"Expected new tone >= -25 dBFS, got {dbNew:F1}.");
        Assert.IsLessThan(-90.0, dbStale, $"Stale tone leaked after Flush: {dbStale:F1} dBFS.");
    }

    [TestMethod]
    public void C05_SourceReplacementResetsRoutesFlushesStaleAudioAndResetsGain()
    {
        // Part A: Replace source in same slot within 1 block (different queue with pre-existing audio) -> unrouted stays silent;
        // previous source dies within 10 ms (1 block); once routed, pre-registration audio never appears.
        {
            var timer = new FakeEngineTimer();
            using var engine = new MixEngine(() => timer);

            var qOld = new AudioQueue();
            int sOld = qOld.Start();
            var qOut = new AudioQueue();

            SourceId srcOld = engine.AddSource(qOld);
            OutputId outId = engine.AddOutput(qOut);
            engine.SetRoute(srcOld, outId, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            var block = new float[Block];
            // Prime qOld with 500 Hz and run until steady output.
            qOld.Write(sOld, MakeSine(500, 0, 0.25f));
            for (int b = 1; b <= 5; b++)
            {
                qOld.Write(sOld, MakeSine(500, b, 0.25f));
                StepOneBlock(timer);
                qOut.Read(block);
            }

            // Prepare qNew with stale 1,700 Hz BEFORE registration.
            var qNew = new AudioQueue();
            int sNew = qNew.Start();
            for (int i = 0; i < 4; i++)
                qNew.Write(sNew, MakeSine(1_700, i, 0.5f));

            // Remove old and add new within the same block interval (same slot 0).
            engine.RemoveSource(srcOld);
            SourceId srcNew = engine.AddSource(qNew);
            Assert.AreEqual(srcOld.Slot, srcNew.Slot);
            Assert.AreNotEqual(srcOld.Generation, srcNew.Generation);
            Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(srcNew, outId));

            // Keep writing to qNew while still unrouted -> after at most 1 block (10 ms held), output must be pure zero.
            var capturedWhileUnrouted = new List<float[]>();
            for (int b = 0; b < 6; b++)
            {
                qNew.Write(sNew, MakeSine(700, b, 0.25f));
                StepOneBlock(timer);
                var outBlock = new float[Block];
                qOut.Read(outBlock);
                capturedWhileUnrouted.Add(outBlock);
            }

            // Wait for output prebuffer tail to flush out: last 3 blocks must be exact 0.
            for (int i = 3; i < capturedWhileUnrouted.Count; i++)
                AssertAllZero(capturedWhileUnrouted[i]);

            // Now register another source in same slot WITH stale 1,700 Hz and IMMEDIATELY enable route in same block -> stale 1,700 Hz must be flushed.
            var qNew2 = new AudioQueue();
            int sNew2 = qNew2.Start();
            for (int i = 0; i < 4; i++)
                qNew2.Write(sNew2, MakeSine(1_700, i, 0.5f));

            engine.RemoveSource(srcNew);
            SourceId srcNew2 = engine.AddSource(qNew2);
            engine.SetRoute(srcNew2, outId, new Route(true, 1f, false));

            // Step 1 block so ApplyPlanChanges flushes qNew2, then feed 1,100 Hz.
            StepOneBlock(timer);
            var afterRoute = new List<float>();
            qOut.Read(block);
            afterRoute.AddRange(block);

            qNew2.Write(sNew2, MakeSine(1_100, 0, 0.25f));
            for (int b = 1; b <= 12; b++)
            {
                qNew2.Write(sNew2, MakeSine(1_100, b, 0.25f));
                StepOneBlock(timer);
                qOut.Read(block);
                afterRoute.AddRange(block);
            }

            double dbStale1700 = MeasureDbfs(afterRoute.ToArray(), 1_700);
            double dbNew1100 = MeasureDbfs(afterRoute.ToArray(), 1_100);
            Assert.IsGreaterThan(-25.0, dbNew1100);
            Assert.IsLessThan(-90.0, dbStale1700, $"Pre-registration audio leaked: {dbStale1700:F1} dBFS.");
            engine.Stop();
        }

        // Part B: Re-register the SAME AudioQueue instance within 1 block (tests Generation vs Reference comparison).
        {
            var timer = new FakeEngineTimer();
            using var engine = new MixEngine(() => timer);

            var qSame = new AudioQueue();
            int sSame = qSame.Start();
            var qOut = new AudioQueue();

            SourceId src1 = engine.AddSource(qSame);
            OutputId outId = engine.AddOutput(qOut);
            engine.SetRoute(src1, outId, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            var block = new float[Block];
            // Fill qSame with 500 Hz (4 blocks buffered so 3 blocks remain after 1 read).
            for (int i = 0; i < 4; i++)
                qSame.Write(sSame, MakeSine(500, i, 0.4f));
            StepOneBlock(timer);
            qOut.Read(block);

            // Remove and immediately re-add the SAME AudioQueue within 1 block, then enable route.
            engine.RemoveSource(src1);
            SourceId src2 = engine.AddSource(qSame);
            Assert.AreEqual(src1.Slot, src2.Slot);
            Assert.AreNotEqual(src1.Generation, src2.Generation);
            engine.SetRoute(src2, outId, new Route(true, 1f, false));

            // Step without writing new audio: if Flush happened (Generation compared), qSame becomes empty!
            StepOneBlock(timer);
            Assert.AreEqual(0, qSame.Stats.QueuedFrames, "Same AudioQueue re-registration must still Flush via Generation check.");
            engine.Stop();
        }

        // Part C: Deterministic ResetSource verification — if ResetSource is omitted on source replacement,
        // an unrouted replacement source that receives audio between Flush and Read would leak via stale `from` gain!
        {
            var timer = new FakeEngineTimer();
            var qOld = new AudioQueue();
            int sOld = qOld.Start();
            var qNew = new AudioQueue();
            int sNew = qNew.Start();
            var qOut = new AudioQueue();

            bool injectNewAudio = false;
            using var engine = new MixEngine(
                () => timer,
                onAfterPlanApply: () =>
                {
                    if (injectNewAudio)
                    {
                        injectNewAudio = false;
                        qNew.Write(sNew, MakeConstant(0.5f, 960));
                    }
                });

            SourceId srcOld = engine.AddSource(qOld);
            OutputId outId = engine.AddOutput(qOut);
            engine.SetRoute(srcOld, outId, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            var block = new float[Block];
            // Prime qOld with silence (0) at gain 1.0 so lastGain[0,0] = 1.0 while held[0] stays 0!
            qOld.Write(sOld, new float[960]);
            for (int b = 0; b < 4; b++)
            {
                qOld.Write(sOld, new float[Block]);
                StepOneBlock(timer);
                qOut.Read(block);
            }

            // Replace source 0 with unrouted qNew; hook writes 0.5f into qNew right after ApplyPlanChanges (after Flush, before Read).
            engine.RemoveSource(srcOld);
            engine.AddSource(qNew);
            injectNewAudio = true;

            // Step 3 blocks: if ResetSource(0) was called, from==0 && to==0 -> output stays all zero.
            // If ResetSource(0) was NOT called, from==1 -> to==0 ramps qNew's 0.5f into output!
            for (int b = 0; b < 3; b++)
            {
                StepOneBlock(timer);
                qOut.Read(block);
                AssertAllZero(block);
            }

            engine.Stop();
        }
    }

    [TestMethod]
    public void C06_OutputReplacementNeverLeaksPreviousOutputHeldAudio()
    {
        // Part A: Replace output with a different AudioQueue in the same slot within 1 block and switch route.
        {
            var timer = new FakeEngineTimer();
            using var engine = new MixEngine(() => timer);

            var qSrc0 = new AudioQueue();
            var qSrc1 = new AudioQueue();
            int s0 = qSrc0.Start();
            int s1 = qSrc1.Start();
            var qOutA = new AudioQueue();
            var qOutB = new AudioQueue();

            SourceId src0 = engine.AddSource(qSrc0);
            SourceId src1 = engine.AddSource(qSrc1);
            OutputId outA = engine.AddOutput(qOutA);
            engine.SetRoute(src0, outA, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            var block = new float[Block];
            // Feed loud constant +0.5 on src0, silence on src1 so held[0] contains +0.5.
            qSrc0.Write(s0, MakeConstant(0.5f, 960));
            qSrc1.Write(s1, new float[960]);
            for (int b = 0; b < 4; b++)
            {
                qSrc0.Write(s0, MakeConstant(0.5f, Block));
                qSrc1.Write(s1, new float[Block]);
                StepOneBlock(timer);
                qOutA.Read(block);
            }

            // Replace outA with outB in same slot within 1 block, routing ONLY src1 (which is silent).
            engine.RemoveOutput(outA);
            OutputId outB = engine.AddOutput(qOutB);
            Assert.AreEqual(outA.Slot, outB.Slot);
            Assert.AreNotEqual(outA.Generation, outB.Generation);
            engine.SetRoute(src1, outB, new Route(true, 1f, false));

            // Every single sample written to qOutB must be 0 (not 1 sample of held +0.5 from outA).
            for (int b = 0; b < 5; b++)
            {
                qSrc0.Write(s0, MakeConstant(0.5f, Block));
                qSrc1.Write(s1, new float[Block]);
                StepOneBlock(timer);
                qOutB.Read(block);
                AssertAllZero(block);
            }

            engine.Stop();
        }

        // Part B: Re-register the SAME output AudioQueue within 1 block -> Generation changes -> ResetOutput clears held[0].
        {
            var timer = new FakeEngineTimer();
            using var engine = new MixEngine(() => timer);

            var qSrc0 = new AudioQueue();
            int s0 = qSrc0.Start();
            var qOutSame = new AudioQueue();

            SourceId src0 = engine.AddSource(qSrc0);
            OutputId out1 = engine.AddOutput(qOutSame);
            engine.SetRoute(src0, out1, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            var block = new float[Block];
            qSrc0.Write(s0, MakeConstant(0.5f, 960));
            for (int b = 0; b < 4; b++)
            {
                qSrc0.Write(s0, MakeConstant(0.5f, Block));
                StepOneBlock(timer);
                qOutSame.Read(block);
            }

            engine.RemoveOutput(out1);
            OutputId out2 = engine.AddOutput(qOutSame);
            Assert.AreEqual(out1.Slot, out2.Slot);
            Assert.AreNotEqual(out1.Generation, out2.Generation);

            // Unrouted after re-add: not 1 sample of previous +0.5 may appear.
            for (int b = 0; b < 4; b++)
            {
                qSrc0.Write(s0, MakeConstant(0.5f, Block));
                StepOneBlock(timer);
                qOutSame.Read(block);
                AssertAllZero(block);
            }

            engine.Stop();
        }

        // Part C: RemoveOutput stops the output queue immediately (before the next block) and an in-flight block
        // that already read the old plan must NOT write audio into the removed output queue.
        {
            var timer = new FakeEngineTimer();
            var readPlanEntered = new ManualResetEventSlim(false);
            var allowBlockContinue = new ManualResetEventSlim(false);
            bool armPauseAfterReadPlan = false;

            using var engine = new MixEngine(
                () => timer,
                onAfterReadPlan: () =>
                {
                    if (!Volatile.Read(ref armPauseAfterReadPlan))
                        return;
                    Volatile.Write(ref armPauseAfterReadPlan, false);
                    readPlanEntered.Set();
                    Assert.IsTrue(allowBlockContinue.Wait(TimeSpan.FromSeconds(5)), "Block was not released in time.");
                });

            var qSrc = new AudioQueue();
            int sSrc = qSrc.Start();
            var qOutA = new AudioQueue();
            var qOutB = new AudioQueue();

            SourceId src = engine.AddSource(qSrc);
            OutputId outA = engine.AddOutput(qOutA);
            OutputId outB = engine.AddOutput(qOutB);
            engine.SetRoute(src, outA, new Route(true, 1f, false));
            engine.SetRoute(src, outB, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            var block = new float[Block];
            // Prime qOutA and qOutB with >= 960 frames of loud +0.5 audio.
            qSrc.Write(sSrc, MakeConstant(0.5f, 960));
            for (int b = 0; b < 5; b++)
            {
                qSrc.Write(sSrc, MakeConstant(0.5f, Block));
                StepOneBlock(timer);
            }

            Assert.IsGreaterThanOrEqualTo(960, qOutA.Stats.QueuedFrames);
            Assert.IsGreaterThanOrEqualTo(960, qOutB.Stats.QueuedFrames);

            // (1) RemoveOutput while worker is idle waiting for the next block: queued audio must vanish immediately BEFORE next block!
            engine.RemoveOutput(outA);
            Array.Fill(block, 99f);
            qOutA.Read(block);
            AssertAllZero(block);
            Assert.AreEqual(0, qOutA.Stats.QueuedFrames);
            qOutA.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qOutA.Stats.QueuedFrames, "Removed output queue must reject writes immediately.");

            // (2) Pause worker right AFTER it reads the plan containing outB, then call RemoveOutput(outB), then let the in-flight block finish.
            qSrc.Write(sSrc, MakeConstant(0.5f, Block));
            Volatile.Write(ref armPauseAfterReadPlan, true);
            int entryBefore = timer.WaitEntryCount;
            timer.AdvanceMs(10);
            Assert.IsTrue(readPlanEntered.Wait(TimeSpan.FromSeconds(5)));

            engine.RemoveOutput(outB);
            Array.Fill(block, 99f);
            qOutB.Read(block);
            AssertAllZero(block);
            Assert.AreEqual(0, qOutB.Stats.QueuedFrames);

            // Release the in-flight block (which still holds outB + session 1 in its local plan snapshot) and wait for it to finish.
            allowBlockContinue.Set();
            timer.WaitForWorkerWaiting(entryBefore + 1);

            // The in-flight block's Write into qOutB must have been rejected because qOutB is stopped.
            Assert.AreEqual(0, qOutB.Stats.QueuedFrames, "In-flight block write must be rejected by removed output queue.");
            Array.Fill(block, 99f);
            qOutB.Read(block);
            AssertAllZero(block);

            engine.Stop();
        }
    }

    [TestMethod]
    public void C07_StaleIdsThrowArgumentExceptionAndPreserveNewRegistration()
    {
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var qSrc1 = new AudioQueue();
        var qSrc2 = new AudioQueue();
        var qOut1 = new AudioQueue();
        var qOut2 = new AudioQueue();

        SourceId oldSrc = engine.AddSource(qSrc1);
        OutputId oldOut = engine.AddOutput(qOut1);
        engine.RemoveSource(oldSrc);
        engine.RemoveOutput(oldOut);

        SourceId newSrc = engine.AddSource(qSrc2);
        OutputId newOut = engine.AddOutput(qOut2);
        var activeRoute = new Route(true, 1.5f, false);
        engine.SetRoute(newSrc, newOut, activeRoute);

        // Stale IDs must throw ArgumentException for SetRoute, GetRoute, Remove*, and GetStats.
        Assert.ThrowsExactly<ArgumentException>(() => engine.SetRoute(oldSrc, newOut, new Route(false, 0.5f, true)));
        Assert.ThrowsExactly<ArgumentException>(() => engine.SetRoute(newSrc, oldOut, new Route(false, 0.5f, true)));
        Assert.ThrowsExactly<ArgumentException>(() => engine.GetRoute(oldSrc, newOut));
        Assert.ThrowsExactly<ArgumentException>(() => engine.GetRoute(newSrc, oldOut));
        Assert.ThrowsExactly<ArgumentException>(() => engine.RemoveSource(oldSrc));
        Assert.ThrowsExactly<ArgumentException>(() => engine.RemoveOutput(oldOut));
        Assert.ThrowsExactly<ArgumentException>(() => engine.GetStats(oldOut));

        // New registration and route must be completely unchanged.
        Assert.AreEqual(activeRoute, engine.GetRoute(newSrc, newOut));
        Assert.AreEqual(new OutputStats(1f, 0), engine.GetStats(newOut));
    }

    [TestMethod]
    public void C08_StopAndRestartSilenceImmediatelyFlushStaleKeepPostStartAndResetCounters()
    {
        foreach (int stopDurationMs in new[] { 50, 1_000 })
        {
            int startIndex = 0;
            var timers = new[] { new FakeEngineTimer(), new FakeEngineTimer() };
            using var engine = new MixEngine(() => timers[startIndex++]);

            var qS = new AudioQueue();
            int sessS = qS.Start();
            var qO1 = new AudioQueue();
            var route = new Route(true, 1f, false);
            SourceId sid = engine.AddSource(qS);
            OutputId oid1 = engine.AddOutput(qO1);
            engine.SetRoute(sid, oid1, route);

            engine.Start();
            timers[0].WaitForWorkerWaiting(1);

            var block = new float[Block];
            qS.Write(sessS, MakeSine(500, 0, 0.3f));
            for (int b = 1; b <= 5; b++)
            {
                qS.Write(sessS, MakeSine(500, b, 0.3f));
                StepOneBlock(timers[0]);
            }

            Assert.IsGreaterThan(0L, engine.Status.Blocks);
            Assert.IsGreaterThan(0, qO1.Stats.QueuedFrames);

            // Stop -> output immediately becomes silent BEFORE Stop returns (even while worker has not exited yet)
            // and rejects writes with old session.
            var stopHolding = new ManualResetEventSlim(false);
            var releaseWorkerExit = new ManualResetEventSlim(false);
            timers[0].OnWaitUntil = (_, _) =>
            {
                stopHolding.Set();
                Assert.IsTrue(releaseWorkerExit.Wait(TimeSpan.FromSeconds(5)));
                return (true, TimerWaitResult.StopRequested, 0);
            };
            qS.Write(sessS, MakeSine(500, 6, 0.3f));
            timers[0].AdvanceMs(10);
            Assert.IsTrue(stopHolding.Wait(TimeSpan.FromSeconds(5)));

            Task stopTask = Task.Run(() => engine.Stop());
            timers[0].WaitForStopSignaled();

            // Worker is still alive inside OnWaitUntil (Stop has NOT returned yet), yet qO1 must ALREADY be silent and stopped!
            Assert.IsFalse(stopTask.IsCompleted, "Stop must still be waiting for the worker thread.");
            Array.Fill(block, 99f);
            qO1.Read(block);
            AssertAllZero(block);
            qO1.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qO1.Stats.QueuedFrames, "Output queue must be stopped BEFORE waiting for worker exit.");

            releaseWorkerExit.Set();
            Assert.IsTrue(stopTask.Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(EngineState.Stopped, engine.Status.State);

            // Register second output while stopped -> must remain stopped until Start().
            var qO2 = new AudioQueue();
            OutputId oid2 = engine.AddOutput(qO2);
            engine.SetRoute(sid, oid2, route);
            qO2.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qO2.Stats.QueuedFrames, "Output added while stopped must remain stopped until Start.");

            // Keep writing negative constant (-0.4f) during stop (50 ms or 1,000 ms).
            int stopBlocks = stopDurationMs / 10;
            for (int b = 0; b < stopBlocks; b++)
                qS.Write(sessS, MakeConstant(-0.4f, Block));

            // Restart: route persists, Status counters reset to 0, source is flushed before Start() returns.
            // Immediately after Start() returns, write positive constant (+0.25f, 960 frames) and nothing else for 5 blocks:
            // - every sample must be >= 0 (zero leak from pre-stop 500 Hz / during-stop -0.4f)
            // - peak must reach > 0.2f (post-start audio written right after Start() was NOT discarded)
            engine.Start();
            Assert.AreEqual(route, engine.GetRoute(sid, oid1));
            Assert.AreEqual(route, engine.GetRoute(sid, oid2));
            qS.Write(sessS, MakeConstant(0.25f, 960));

            timers[1].WaitForWorkerWaiting(1);
            Assert.AreEqual(1L, engine.Status.Blocks);
            Assert.AreEqual(0L, engine.Status.SkippedBlocks);

            float maxOut1 = 0f;
            float maxOut2 = 0f;
            for (int b = 0; b < 5; b++)
            {
                StepOneBlock(timers[1]);
                qO1.Read(block);
                foreach (float sample in block)
                {
                    Assert.IsGreaterThanOrEqualTo(0f, sample, "Pre-stop or during-stop audio leaked after Start.");
                    if (sample > maxOut1) maxOut1 = sample;
                }

                qO2.Read(block);
                foreach (float sample in block)
                {
                    Assert.IsGreaterThanOrEqualTo(0f, sample, "Pre-stop or during-stop audio leaked into newly added output.");
                    if (sample > maxOut2) maxOut2 = sample;
                }
            }

            Assert.IsGreaterThan(0.2f, maxOut1, "Post-start audio must not be discarded on output 1.");
            Assert.IsGreaterThan(0.2f, maxOut2, "Post-start audio must not be discarded on output 2.");

            // Then feed steady 1,100 Hz and verify clean spectrum over 10 steady blocks (skipping initial ramp).
            var out1Samples = new List<float>();
            var out2Samples = new List<float>();
            qS.Write(sessS, MakeSine(1_100, 0, 0.3f));
            for (int b = 1; b <= 16; b++)
            {
                qS.Write(sessS, MakeSine(1_100, b, 0.3f));
                StepOneBlock(timers[1]);
                qO1.Read(block);
                if (b >= 7) out1Samples.AddRange(block);
                qO2.Read(block);
                if (b >= 7) out2Samples.AddRange(block);
            }

            foreach (float[] samples in new[] { out1Samples.ToArray(), out2Samples.ToArray() })
            {
                Assert.IsGreaterThan(-25.0, MeasureDbfs(samples, 1_100));
                Assert.IsLessThan(-90.0, MeasureDbfs(samples, 500));
                Assert.IsLessThan(-90.0, MeasureDbfs(samples, 700));
            }

            engine.Stop();
        }
    }

    [TestMethod]
    public void C09_DelayHandlingThresholdsSkipResetFlushAndNonAccumulatingBacklog()
    {
        // Part A: 10 ms, 19 ms (no skip), 20 ms (skip 2 + Mixer.Reset + Flush), 100 ms (skip 10), 10 s (skip 1000),
        // early wakeup re-waits & delay >= 0, and removed source during delay is neither flushed nor read.
        {
            var timer = new FakeEngineTimer();
            using var engine = new MixEngine(() => timer);

            var qSrc = new AudioQueue();
            int sSrc = qSrc.Start();
            var qRemoved = new AudioQueue();
            int sRemoved = qRemoved.Start();
            var qOut = new AudioQueue();

            SourceId src = engine.AddSource(qSrc);
            SourceId removedSrc = engine.AddSource(qRemoved);
            OutputId outId = engine.AddOutput(qOut);
            engine.SetRoute(src, outId, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1); // block 0 done, waiting for 10 ms

            var block = new float[Block];
            // Early wakeup: timer wakes 2 ms early, must re-wait until scheduled 10 ms and record delay >= 0.
            timer.QueueEarlyWakeupMs(2.0);
            timer.AdvanceMs(1.0); // now=1ms, early wakeup fires -> now=8ms < 10ms -> must re-wait!
            timer.WaitForWorkerWaiting(2); // re-entered WaitUntil for same 10 ms target!
            Assert.AreEqual(1L, engine.Status.Blocks);
            timer.SetTimeTicks(10 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(3); // block 1 done, waiting for 20 ms
            Assert.AreEqual(2L, engine.Status.Blocks);
            Assert.IsGreaterThanOrEqualTo(0.0, engine.Status.LastDelayMs);

            // Delay 10 ms (scheduled 20 ms -> now 30 ms): 10 ms < 20 ms -> no skip, catches up 2 blocks (20 & 30 ms).
            long blocksBefore = engine.Status.Blocks;
            timer.SetTimeTicks(30 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(4); // block at 20 ms and 30 ms both ran, now waiting for 40 ms
            Assert.AreEqual(blocksBefore + 2, engine.Status.Blocks);
            Assert.AreEqual(0L, engine.Status.SkippedBlocks);
            Assert.AreEqual(0.0, engine.Status.LastDelayMs, 1e-6);
            Assert.AreEqual(10.0, engine.Status.MaxDelayMs, 1e-6, "MaxDelayMs must retain 10 ms even after catch-up block had 0 ms delay.");

            // Delay 19 ms (scheduled 40 ms -> now 59 ms): 19 ms < 20 ms -> no skip, catches up 2 blocks (40 & 50 ms), waits for 60 ms.
            blocksBefore = engine.Status.Blocks;
            timer.SetTimeTicks(59 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(5);
            Assert.AreEqual(blocksBefore + 2, engine.Status.Blocks);
            Assert.AreEqual(0L, engine.Status.SkippedBlocks);
            Assert.AreEqual(9.0, engine.Status.LastDelayMs, 1e-6);
            Assert.AreEqual(19.0, engine.Status.MaxDelayMs, 1e-6, "MaxDelayMs must retain 19 ms after subsequent 9 ms block.");

            // Prime qSrc with loud 500 Hz (5 blocks) so both Mixer.held and qSrc have stale 500 Hz.
            qSrc.Write(sSrc, MakeSine(500, 0, 0.5f));
            for (int b = 1; b <= 4; b++)
                qSrc.Write(sSrc, MakeSine(500, b, 0.5f));
            // Process 2 normal blocks (60 ms, 70 ms) so held[0] definitely contains 500 Hz and qSrc still has >= 960 frames.
            timer.SetTimeTicks(60 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(6);
            timer.SetTimeTicks(70 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(7);
            qOut.Read(block); // drain
            qOut.Read(block);
            qSrc.Write(sSrc, MakeSine(500, 5, 0.5f));
            qSrc.Write(sSrc, MakeSine(500, 6, 0.5f));
            Assert.IsGreaterThanOrEqualTo(960, qSrc.Stats.QueuedFrames);

            // Also put 960 frames in qRemoved, then RemoveSource(removedSrc) BEFORE the 20 ms skip!
            qRemoved.Write(sRemoved, MakeConstant(0.3f, 960));
            engine.RemoveSource(removedSrc);

            // Delay exactly 20 ms (scheduled 80 ms -> now 100 ms): must skip 2 blocks, call Mixer.Reset, Flush qSrc,
            // and MUST NOT flush or read qRemoved!
            blocksBefore = engine.Status.Blocks;
            qOut.Flush();
            timer.SetTimeTicks(100 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(8); // waiting for 110 ms
            Assert.AreEqual(blocksBefore + 1, engine.Status.Blocks);
            Assert.AreEqual(2L, engine.Status.SkippedBlocks);
            Assert.AreEqual(0, qSrc.Stats.QueuedFrames, "Skip must Flush active source queues.");
            Assert.AreEqual(960, qRemoved.Stats.QueuedFrames, "Removed source must NOT be flushed or read during skip.");

            // Next normal block at 110 ms (with no new audio written to qSrc) -> both blocks after skip must be pure zero (no old held 500 Hz!).
            timer.SetTimeTicks(110 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(9);
            qOut.Read(block);
            AssertAllZero(block);
            qOut.Read(block);
            AssertAllZero(block);

            // Delay 100 ms (scheduled 120 ms -> now 220 ms): skips 10 blocks, returns to normal at 230 ms.
            timer.SetTimeTicks(220 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(10);
            Assert.AreEqual(12L, engine.Status.SkippedBlocks);
            Assert.AreEqual(100.0, engine.Status.LastDelayMs, 1e-6);
            Assert.AreEqual(100.0, engine.Status.MaxDelayMs, 1e-6);
            timer.SetTimeTicks(230 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(11);
            Assert.AreEqual(0.0, engine.Status.LastDelayMs, 1e-6);
            Assert.AreEqual(100.0, engine.Status.MaxDelayMs, 1e-6, "MaxDelayMs must not decrease after a 0 ms block.");

            // Prime qSrc again with 500 Hz, then delay 10 seconds (scheduled 240 ms -> now 10,240 ms): skips 1,000 blocks and outputs zero old audio!
            qSrc.Write(sSrc, MakeSine(500, 0, 0.5f));
            qSrc.Write(sSrc, MakeSine(500, 1, 0.5f));
            qSrc.Write(sSrc, MakeSine(500, 2, 0.5f));
            timer.SetTimeTicks(240 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(12);
            timer.SetTimeTicks(250 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(13);
            qOut.Flush();

            timer.SetTimeTicks(10_260 * FakeEngineTimer.TicksPerMs); // scheduled 260 ms -> +10,000 ms
            timer.WaitForWorkerWaiting(14);
            Assert.AreEqual(1_012L, engine.Status.SkippedBlocks);
            Assert.AreEqual(10_000.0, engine.Status.MaxDelayMs, 1e-6);
            timer.SetTimeTicks(10_270 * FakeEngineTimer.TicksPerMs);
            timer.WaitForWorkerWaiting(15);
            Assert.AreEqual(0.0, engine.Status.LastDelayMs, 1e-6);
            Assert.AreEqual(10_000.0, engine.Status.MaxDelayMs, 1e-6);
            qOut.Read(block);
            AssertAllZero(block);
            qOut.Read(block);
            AssertAllZero(block);

            engine.Stop();
        }

        // Part B: Repeat 19 ms delay 50 times with steady 10 ms output consumer (worst-case phase phi = 5 ms):
        // max queued frames in output must not exceed pre-delay max + 480 (960 + 480 = 1,440) and never accumulate!
        {
            var timer = new FakeEngineTimer();
            using var engine = new MixEngine(() => timer);

            var qOut = new AudioQueue();
            engine.AddOutput(qOut);
            engine.Start();
            timer.WaitForWorkerWaiting(1); // block 0 written at t=0

            var block = new float[Block];
            long nextReadMs = 5; // phase phi = 5 ms
            long currentMs = 0;
            int waitEntries = 1;

            void AdvanceSimulated(long targetMs, ref int maxQueued)
            {
                while (currentMs < targetMs)
                {
                    long nextStep = Math.Min(targetMs, nextReadMs);
                    if (nextStep == nextReadMs && nextStep < targetMs)
                    {
                        currentMs = nextStep;
                        qOut.Read(block);
                        nextReadMs += 10;
                    }
                    else
                    {
                        currentMs = targetMs;
                    }
                }

                // Deliver engine wakeup at targetMs
                timer.SetTimeTicks(targetMs * FakeEngineTimer.TicksPerMs);
                waitEntries++;
                timer.WaitForWorkerWaiting(waitEntries);
                int q = qOut.Stats.QueuedFrames;
                if (q > maxQueued)
                    maxQueued = q;

                if (nextReadMs == targetMs)
                {
                    qOut.Read(block);
                    nextReadMs += 10;
                }
            }

            // Settle for 10 normal blocks (10..100 ms) and measure baseline max queued frames.
            int baselineMax = 0;
            long scheduledMs = 10;
            for (int i = 0; i < 10; i++)
            {
                AdvanceSimulated(scheduledMs, ref baselineMax);
                scheduledMs += 10;
            }

            Assert.AreEqual(960, baselineMax);

            // Repeat 19 ms delay 50 times (each time followed by 3 normal blocks).
            int delayMax = 0;
            for (int rep = 0; rep < 50; rep++)
            {
                // Delay scheduledMs by 19 ms -> engine processes 2 blocks (scheduledMs and scheduledMs + 10) immediately.
                AdvanceSimulated(scheduledMs + 19, ref delayMax);
                scheduledMs += 20;

                // 3 normal blocks
                for (int n = 0; n < 3; n++)
                {
                    AdvanceSimulated(scheduledMs, ref delayMax);
                    scheduledMs += 10;
                }
            }

            Assert.AreEqual(0L, engine.Status.SkippedBlocks);
            Assert.IsLessThanOrEqualTo(baselineMax + Block, delayMax,
                $"Output queue backlog grew beyond baselineMax + 480 ({baselineMax + Block}): observed {delayMax}.");
            engine.Stop();
        }
    }

    [TestMethod]
    public void C10_WorkerExceptionStopAddOutputRacesAndTimerOpenFailure()
    {
        // Case 1: Worker throws exception -> Failed with HResult, output immediately silent & stopped, Start() recovers, timer disposed.
        {
            int run = 0;
            var t1 = new FakeEngineTimer();
            var t2 = new FakeEngineTimer();
            var expectedEx = new InvalidOperationException("Simulated timer failure");
            t1.OnWaitUntil = (_, entry) =>
            {
                if (entry == 2)
                    throw expectedEx;
                return (false, default, 0);
            };

            using var engine = new MixEngine(() => run++ == 0 ? t1 : t2);
            var qOut = new AudioQueue();
            engine.AddOutput(qOut);

            engine.Start();
            t1.WaitForWorkerWaiting(1);
            t1.AdvanceMs(10); // block 1 runs, then wait entry 2 throws!

            WaitUntil(() => engine.Status.State == EngineState.Failed);
            Assert.AreEqual(expectedEx.HResult, engine.Status.ErrorCode);

            // Output queue must be stopped (silent and rejecting writes with session 1).
            var block = new float[Block];
            Array.Fill(block, 99f);
            qOut.Read(block);
            AssertAllZero(block);
            qOut.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qOut.Stats.QueuedFrames, "Output queue must be stopped on worker exception.");

            // Restart recovers cleanly and disposes the old timer.
            engine.Start();
            t2.WaitForWorkerWaiting(1);
            Assert.AreEqual(EngineState.Running, engine.Status.State);
            Assert.AreEqual(0, engine.Status.ErrorCode);
            Assert.AreEqual(1, t1.DisposeCalls);
            engine.Stop();
            Assert.AreEqual(1, t2.DisposeCalls);
        }

        // Case 2: Deterministic race — Stop() BEFORE exception finishes -> state MUST be Stopped.
        {
            var timer = new FakeEngineTimer();
            var failMarked = new ManualResetEventSlim(false);
            var allowFailContinue = new ManualResetEventSlim(false);

            timer.OnWaitUntil = (_, entry) =>
            {
                if (entry == 2)
                    throw new InvalidOperationException("Late failure after Stop");
                return (false, default, 0);
            };

            using var engine = new MixEngine(
                () => timer,
                onFailAfterMark: () =>
                {
                    failMarked.Set();
                    allowFailContinue.Wait(TimeSpan.FromSeconds(5));
                });

            var qOut = new AudioQueue();
            engine.AddOutput(qOut);
            engine.Start();
            timer.WaitForWorkerWaiting(1);
            timer.AdvanceMs(10); // triggers exception -> hits onFailAfterMark

            Assert.IsTrue(failMarked.Wait(TimeSpan.FromSeconds(5)));

            // Call Stop() while worker is paused inside FailWorker (before final state check).
            // Stop() sets stopRequested = true and calls timer.SignalStop() under statusLock before Join.
            Task stopTask = Task.Run(() => engine.Stop());
            timer.WaitForStopSignaled();
            allowFailContinue.Set();
            stopTask.Wait(TimeSpan.FromSeconds(5));

            Assert.AreEqual(EngineState.Stopped, engine.Status.State);
            Assert.AreEqual(0, engine.Status.ErrorCode);
        }

        // Case 3: Deterministic race — Exception completes BEFORE Stop() -> state MUST remain Failed.
        {
            var timer = new FakeEngineTimer();
            timer.OnWaitUntil = (_, entry) =>
            {
                if (entry == 2)
                    throw new InvalidOperationException("Early failure before Stop");
                return (false, default, 0);
            };

            using var engine = new MixEngine(() => timer);
            engine.Start();
            timer.WaitForWorkerWaiting(1);
            timer.AdvanceMs(10);
            WaitUntil(() => engine.Status.State == EngineState.Failed);
            int hr = engine.Status.ErrorCode;

            engine.Stop();
            Assert.AreEqual(EngineState.Failed, engine.Status.State);
            Assert.AreEqual(hr, engine.Status.ErrorCode);
        }

        // Case 4: Deterministic race — AddOutput starts queue, then worker fails BEFORE AddOutput swaps plan ->
        // AddOutput MUST detect failedMark and stop its own queue!
        {
            var timer = new FakeEngineTimer();
            var addOutStartedQueue = new ManualResetEventSlim(false);
            var workerFailed = new ManualResetEventSlim(false);
            bool armAddOutputHook = false;

            timer.OnWaitUntil = (_, entry) =>
            {
                if (entry == 2)
                    throw new InvalidOperationException("Concurrent fail during AddOutput");
                return (false, default, 0);
            };

            using var engine = new MixEngine(
                () => timer,
                onAddOutputBeforePlanSwap: () =>
                {
                    if (!Volatile.Read(ref armAddOutputHook))
                        return;
                    addOutStartedQueue.Set();
                    Assert.IsTrue(workerFailed.Wait(TimeSpan.FromSeconds(5)), "Worker did not fail in time.");
                });

            var qExisting = new AudioQueue();
            engine.AddOutput(qExisting);
            engine.Start();
            timer.WaitForWorkerWaiting(1);

            Volatile.Write(ref armAddOutputHook, true);
            var qLate = new AudioQueue();
            Task<OutputId> addTask = Task.Run(() => engine.AddOutput(qLate));
            Assert.IsTrue(addOutStartedQueue.Wait(TimeSpan.FromSeconds(5)));

            // Now fail the worker completely while AddOutput is paused between qLate.Start() and plan swap!
            timer.AdvanceMs(10);
            WaitUntil(() => engine.Status.State == EngineState.Failed);
            workerFailed.Set();
            Assert.IsTrue(addTask.Wait(TimeSpan.FromSeconds(5)));

            // Both qExisting AND qLate must be stopped (neither may remain running!).
            qExisting.Write(1, MakeConstant(0.5f, Block));
            qLate.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qExisting.Stats.QueuedFrames, "Existing output must be stopped.");
            Assert.AreEqual(0, qLate.Stats.QueuedFrames, "Output added concurrently with worker failure must NOT remain running.");
        }

        // Case 5: Timer creation fails (TryOpen returns false) and timer wait fails (SetWaitableTimerEx error)
        {
            int run = 0;
            var badOpenTimer = new FakeEngineTimer { FailOpen = true, OpenErrorCode = unchecked((int)0x80070057) };
            var badWaitTimer = new FakeEngineTimer
            {
                OnWaitUntil = (_, entry) => entry == 2
                    ? (true, TimerWaitResult.Failed, unchecked((int)0x80070006))
                    : (false, default, 0)
            };
            var goodTimer = new FakeEngineTimer();

            using var engine = new MixEngine(() => run++ switch
            {
                0 => badOpenTimer,
                1 => badWaitTimer,
                _ => goodTimer
            });
            var qOut = new AudioQueue();
            engine.AddOutput(qOut);

            // TryOpen failure: Start does NOT throw, sets Failed + ErrorCode, outputs stay stopped.
            engine.Start();
            Assert.AreEqual(EngineState.Failed, engine.Status.State);
            Assert.AreEqual(unchecked((int)0x80070057), engine.Status.ErrorCode);
            Assert.AreEqual(1, badOpenTimer.DisposeCalls);
            qOut.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qOut.Stats.QueuedFrames);

            // WaitUntil failure: transitions to Failed + ErrorCode, stops outputs.
            engine.Start();
            badWaitTimer.WaitForWorkerWaiting(1);
            badWaitTimer.AdvanceMs(10);
            WaitUntil(() => engine.Status.State == EngineState.Failed);
            Assert.AreEqual(unchecked((int)0x80070006), engine.Status.ErrorCode);
            qOut.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qOut.Stats.QueuedFrames);

            // Can recover on subsequent Start().
            engine.Start();
            goodTimer.WaitForWorkerWaiting(1);
            Assert.AreEqual(EngineState.Running, engine.Status.State);
            Assert.AreEqual(0, engine.Status.ErrorCode);
            Assert.AreEqual(1, badWaitTimer.DisposeCalls);
            engine.Stop();
            Assert.AreEqual(1, goodTimer.DisposeCalls);
        }
    }

    [TestMethod]
    public void C11_MultiThreadStressStartStopMutationsAndSingleWorkerInvariant()
    {
        int activeWorkers = 0;
        int maxConcurrentWorkers = 0;
        int totalTimersCreated = 0;
        int totalTimersDisposed = 0;

        IEngineTimer CreateStressTimer()
        {
            Interlocked.Increment(ref totalTimersCreated);
            bool entered = false;
            var t = new FakeEngineTimer();
            t.OnWorkerWaitEntered = entry =>
            {
                if (!entered)
                {
                    entered = true;
                    int cur = Interlocked.Increment(ref activeWorkers);
                    int prev;
                    do
                    {
                        prev = Volatile.Read(ref maxConcurrentWorkers);
                    } while (cur > prev && Interlocked.CompareExchange(ref maxConcurrentWorkers, cur, prev) != prev);
                }
            };
            t.OnWaitUntil = (_, _) =>
            {
                Thread.Yield();
                t.AdvanceMs(10);
                return (false, default, 0);
            };
            t.OnDisposed = () =>
            {
                if (entered)
                {
                    entered = false;
                    Interlocked.Decrement(ref activeWorkers);
                }

                Interlocked.Increment(ref totalTimersDisposed);
            };
            return t;
        }

        using var engine = new MixEngine(CreateStressTimer);
        var srcQueues = Enumerable.Range(0, 4).Select(_ => new AudioQueue()).ToArray();
        var outQueues = Enumerable.Range(0, 4).Select(_ => new AudioQueue()).ToArray();
        foreach (var q in srcQueues)
            q.Start();

        var unexpected = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        Task[] tasks =
        [
            Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        engine.Start();
                        Thread.Yield();
                        engine.Stop();
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                    }
                    catch (Exception ex)
                    {
                        unexpected.Enqueue(ex);
                    }
                }
            }),
            Task.Run(() =>
            {
                var ids = new List<SourceId>();
                int i = 0;
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        if (ids.Count < 2)
                        {
                            ids.Add(engine.AddSource(srcQueues[i++ % srcQueues.Length]));
                        }
                        else
                        {
                            SourceId id = ids[0];
                            ids.RemoveAt(0);
                            engine.RemoveSource(id);
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                    }
                    catch (Exception ex)
                    {
                        unexpected.Enqueue(ex);
                    }
                }
            }),
            Task.Run(() =>
            {
                var ids = new List<OutputId>();
                int i = 0;
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        if (ids.Count < 2)
                        {
                            OutputId id = engine.AddOutput(outQueues[i++ % outQueues.Length]);
                            ids.Add(id);
                            _ = engine.GetStats(id);
                        }
                        else
                        {
                            OutputId id = ids[0];
                            ids.RemoveAt(0);
                            engine.RemoveOutput(id);
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                    }
                    catch (Exception ex)
                    {
                        unexpected.Enqueue(ex);
                    }
                }
            }),
            Task.Run(() =>
            {
                bool auto = true;
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        auto = !auto;
                        engine.AutoReduce = auto;
                        _ = engine.Status;
                        engine.SetRoute(new SourceId(0, 1), new OutputId(0, 1), new Route(true, 1f, false));
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                    }
                    catch (Exception ex)
                    {
                        unexpected.Enqueue(ex);
                    }
                }
            })
        ];

        Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(10)), "Stress tasks deadlocked.");
        engine.Stop();

        Assert.IsEmpty(unexpected, unexpected.TryPeek(out var ex0) ? ex0.ToString() : string.Empty);
        Assert.IsLessThanOrEqualTo(1, maxConcurrentWorkers, $"Concurrent workers exceeded 1: {maxConcurrentWorkers}");
        Assert.AreEqual(totalTimersCreated, totalTimersDisposed, "Every created timer must be disposed.");
    }

    [TestMethod]
    public void C12_WorkerExitTimeoutSetsFailedPreservesHandlesAndEnforcesPoisonedContract()
    {
        // Case 1: Stop() times out; output queue is ALREADY silent & stopped before Stop returns (and after timeout);
        // Status and GetStats stay readable during wait; timer not disposed; poisoned operations throw.
        {
            var timer = new FakeEngineTimer();
            var engine = new MixEngine(() => timer, stopTimeout: TimeSpan.FromMilliseconds(150));

            var qSrc = new AudioQueue();
            int sSrc = qSrc.Start();
            var qOut = new AudioQueue();
            SourceId src = engine.AddSource(qSrc);
            OutputId outId = engine.AddOutput(qOut);
            engine.SetRoute(src, outId, new Route(true, 1f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            // Populate qOut with >= 960 frames of non-zero audio before hanging the worker.
            qSrc.Write(sSrc, MakeConstant(0.5f, 960));
            for (int b = 0; b < 4; b++)
            {
                qSrc.Write(sSrc, MakeConstant(0.5f, Block));
                StepOneBlock(timer);
            }

            Assert.IsGreaterThanOrEqualTo(960, qOut.Stats.QueuedFrames);

            // Now ignore stop so worker hangs in WaitUntil and Stop() times out.
            timer.IgnoreStop = true;

            bool readStatusDuringWait = false;
            bool readStatsDuringWait = false;
            bool outputSilentDuringWait = false;
            bool outputRejectedWriteDuringWait = false;
            Task reader = Task.Run(() =>
            {
                timer.WaitForStopSignaled();
                _ = engine.Status;
                readStatusDuringWait = true;
                _ = engine.GetStats(outId);
                readStatsDuringWait = true;

                var block = new float[Block];
                Array.Fill(block, 99f);
                qOut.Read(block);
                outputSilentDuringWait = block.All(x => x == 0f);
                qOut.Write(1, MakeConstant(0.5f, Block));
                outputRejectedWriteDuringWait = qOut.Stats.QueuedFrames == 0;
            });

            Assert.ThrowsExactly<TimeoutException>(() => engine.Stop());
            Assert.IsTrue(reader.Wait(TimeSpan.FromSeconds(2)));
            Assert.IsTrue(readStatusDuringWait);
            Assert.IsTrue(readStatsDuringWait);
            Assert.IsTrue(outputSilentDuringWait, "Output must already be silent while Stop() is waiting.");
            Assert.IsTrue(outputRejectedWriteDuringWait, "Output must reject writes while Stop() is waiting.");

            // After TimeoutException, output must still be silent and stopped.
            var afterBlock = new float[Block];
            Array.Fill(afterBlock, 99f);
            qOut.Read(afterBlock);
            AssertAllZero(afterBlock);
            qOut.Write(1, MakeConstant(0.5f, Block));
            Assert.AreEqual(0, qOut.Stats.QueuedFrames);

            Assert.AreEqual(EngineState.Failed, engine.Status.State);
            Assert.AreEqual(Win32Native.ErrorTimeoutHr, engine.Status.ErrorCode);
            Assert.AreEqual(0, timer.DisposeCalls, "Timed-out timer must NOT be disposed while thread still uses it.");

            // Poisoned contract: mutations and Start throw InvalidOperationException; Stop & Dispose return immediately without throwing.
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.Start());
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.AddSource(new AudioQueue()));
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.RemoveSource(src));
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.AddOutput(new AudioQueue()));
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.RemoveOutput(outId));
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.SetRoute(src, outId, new Route(true, 1f, false)));
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.AutoReduce = false);

            // Reads still work before Dispose
            _ = engine.GetRoute(src, outId);
            _ = engine.GetStats(outId);
            _ = engine.AutoReduce;

            engine.Stop(); // returns immediately without throwing
            engine.Dispose(); // returns immediately without throwing
            engine.Dispose(); // idempotent

            // After Dispose: Stop, Dispose, Status allowed; everything else throws ObjectDisposedException.
            engine.Stop();
            Assert.AreEqual(EngineState.Failed, engine.Status.State);
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.Start());
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.AddSource(new AudioQueue()));
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.RemoveSource(src));
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.AddOutput(new AudioQueue()));
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.RemoveOutput(outId));
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.GetRoute(src, outId));
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.SetRoute(src, outId, new Route(true, 1f, false)));
            Assert.ThrowsExactly<ObjectDisposedException>(() => _ = engine.AutoReduce);
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.AutoReduce = false);
            Assert.ThrowsExactly<ObjectDisposedException>(() => engine.GetStats(outId));

            timer.ReleaseHang();
        }

        // Case 2: Dispose() directly on hung worker must NOT throw.
        {
            var timer = new FakeEngineTimer { IgnoreStop = true };
            var engine = new MixEngine(() => timer, stopTimeout: TimeSpan.FromMilliseconds(80));
            engine.Start();
            timer.WaitForWorkerWaiting(1);

            engine.Dispose();
            engine.Dispose();
            Assert.AreEqual(EngineState.Failed, engine.Status.State);
            Assert.AreEqual(Win32Native.ErrorTimeoutHr, engine.Status.ErrorCode);
            Assert.AreEqual(0, timer.DisposeCalls);

            timer.ReleaseHang();
        }
    }

    [TestMethod]
    public void C13_AudioThreadAllocatesZeroBytesOver1000Blocks()
    {
        const int warmupBlocks = 20;
        const int measureBlocks = 1_000;

        long allocBefore = 0;
        long allocAfter = -1;
        var done = new ManualResetEventSlim(false);

        var timer = new FakeEngineTimer();
        timer.OnWaitUntil = (targetTicks, entry) =>
        {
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
        var qSrc = new AudioQueue();
        int sSrc = qSrc.Start();
        qSrc.Write(sSrc, MakeConstant(0.25f, 960));
        var qOut = new AudioQueue();

        SourceId src = engine.AddSource(qSrc);
        OutputId outId = engine.AddOutput(qOut);
        engine.SetRoute(src, outId, new Route(true, 1f, false));

        engine.Start();
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(10)));
        engine.Stop();

        Assert.AreEqual(0L, allocAfter - allocBefore, $"Audio thread allocated {allocAfter - allocBefore} bytes over {measureBlocks} blocks.");
    }

    [TestMethod]
    public void C14_ExceptionsSingleMethodBehaviorsAutoReduceAndStatsAfterReplacement()
    {
        // --- AudioQueue.Flush unit behavior ---
        {
            var q = new AudioQueue();
            var block = new float[Block];

            // Stopped: Flush is a no-op.
            q.Flush();
            Assert.AreEqual(new QueueStats(0, 0, 0), q.Stats);

            int s = q.Start();
            q.Write(s, MakeConstant(0.5f, 960));
            q.Read(block); // 480 left
            q.Read(block); // 0 left
            q.Read(block); // 480 silenceFrames
            q.Write(s, MakeConstant(0.8f, 960));
            QueueStats beforeFlush = q.Stats;
            Assert.AreEqual(960, beforeFlush.QueuedFrames);
            Assert.AreEqual(480L, beforeFlush.SilenceFrames);

            // Flush clears queue, keeps session & stats unchanged, re-enters initial prebuffer (960 frames, does not count SilenceFrames).
            q.Flush();
            Assert.AreEqual(0, q.Stats.QueuedFrames);
            Assert.AreEqual(beforeFlush.SilenceFrames, q.Stats.SilenceFrames);
            Assert.AreEqual(beforeFlush.DroppedFrames, q.Stats.DroppedFrames);

            // Write 480 (< 960): Read outputs silence and does NOT increase SilenceFrames.
            q.Write(s, MakeConstant(0.25f, Block));
            Array.Fill(block, 99f);
            q.Read(block);
            AssertAllZero(block);
            Assert.AreEqual(beforeFlush.SilenceFrames, q.Stats.SilenceFrames);

            // Write another 480 (total 960) with same session -> reads new audio (0.25f, never 0.8f).
            q.Write(s, MakeConstant(0.25f, Block));
            q.Read(block);
            Assert.AreEqual(0.25f, block[0]);
            Assert.AreEqual(0.25f, block[Block - 1]);
        }

        // --- Mixer.ResetSource & Mixer.ResetOutput unit behavior ---
        {
            var mixer = new Mixer(2, 2);
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mixer.ResetSource(-1));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mixer.ResetSource(2));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mixer.ResetOutput(-1));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mixer.ResetOutput(2));

            var settings = new MixSettings(2, 2)
                .WithAutoReduce(false)
                .With(0, 0, new Route(true, 1f, false))
                .With(1, 0, new Route(true, 1f, false))
                .With(0, 1, new Route(true, 2f, false));
            mixer.Apply(settings);

            var inputs = new float[2 * Block];
            var outputs = new float[2 * Block];
            Array.Fill(inputs, 0.6f, 0, Block); // src 0 -> out 1 gets 1.2 (clips!)
            Array.Fill(inputs, 0.2f, Block, Block); // src 1 -> out 0 gets 0.2
            mixer.Process(inputs, outputs);
            mixer.Process(inputs, outputs);
            Assert.IsGreaterThan(0L, mixer.GetStats(1).ClippedFrames);

            // ResetSource(0) resets only source 0's from gain; source 1 stays steady; output 1 stats unaffected.
            long out1Clips = mixer.GetStats(1).ClippedFrames;
            mixer.ResetSource(0);
            Assert.AreEqual(out1Clips, mixer.GetStats(1).ClippedFrames);

            // ResetOutput(1) clears output 1's held audio, stats, and from gains, while output 0 is untouched.
            mixer.ResetOutput(1);
            Assert.AreEqual(new OutputStats(1f, 0), mixer.GetStats(1));

            Array.Clear(inputs);
            mixer.Process(inputs, outputs);
            // Output 1 had held cleared -> pure 0. Output 0 still had its held block -> non-zero!
            AssertAllZero(outputs.AsSpan(Block, Block));
            Assert.IsGreaterThan(0.1f, outputs[0]);
        }

        // --- MixEngine exception table, AutoReduce default & toggle, and GetStats right after output replacement ---
        {
            var timer = new FakeEngineTimer();
            using var engine = new MixEngine(() => timer);

            Assert.IsTrue(engine.AutoReduce);
            Assert.ThrowsExactly<ArgumentNullException>(() => engine.AddSource(null!));
            Assert.ThrowsExactly<ArgumentNullException>(() => engine.AddOutput(null!));

            // Fill all 16 sources and 8 outputs; duplicates and 17th/9th throw without mutating state.
            var srcs = new SourceId[MixFormat.MaxSources];
            var srcQs = new AudioQueue[MixFormat.MaxSources];
            for (int i = 0; i < MixFormat.MaxSources; i++)
            {
                srcQs[i] = new AudioQueue();
                srcs[i] = engine.AddSource(srcQs[i]);
            }

            Assert.ThrowsExactly<ArgumentException>(() => engine.AddSource(srcQs[0]));
            Assert.ThrowsExactly<ArgumentException>(() => engine.AddOutput(srcQs[0]));
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.AddSource(new AudioQueue()));

            var outs = new OutputId[MixFormat.MaxOutputs];
            var outQs = new AudioQueue[MixFormat.MaxOutputs];
            for (int i = 0; i < MixFormat.MaxOutputs; i++)
            {
                outQs[i] = new AudioQueue();
                outs[i] = engine.AddOutput(outQs[i]);
            }

            Assert.ThrowsExactly<ArgumentException>(() => engine.AddOutput(outQs[0]));
            Assert.ThrowsExactly<ArgumentException>(() => engine.AddSource(outQs[0]));
            Assert.ThrowsExactly<InvalidOperationException>(() => engine.AddOutput(new AudioQueue()));

            // Invalid route gains throw ArgumentOutOfRangeException without changing existing route.
            engine.SetRoute(srcs[0], outs[0], new Route(true, 1.5f, false));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => engine.SetRoute(srcs[0], outs[0], new Route(true, -0.1f, false)));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => engine.SetRoute(srcs[0], outs[0], new Route(true, 2.1f, false)));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => engine.SetRoute(srcs[0], outs[0], new Route(true, float.NaN, false)));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => engine.SetRoute(srcs[0], outs[0], new Route(true, float.PositiveInfinity, false)));
            Assert.AreEqual(new Route(true, 1.5f, false), engine.GetRoute(srcs[0], outs[0]));

            // Non-existent IDs throw ArgumentException.
            Assert.ThrowsExactly<ArgumentException>(() => engine.RemoveSource(new SourceId(-1, 1)));
            Assert.ThrowsExactly<ArgumentException>(() => engine.RemoveSource(new SourceId(0, 0)));
            Assert.ThrowsExactly<ArgumentException>(() => engine.RemoveOutput(new OutputId(99, 1)));
            Assert.ThrowsExactly<ArgumentException>(() => engine.GetStats(new OutputId(0, 999)));

            // AutoReduce OFF produces ClippedFrames on loud input; replacing output immediately reports (1, 0) BEFORE next block!
            int s0 = srcQs[0].Start();
            engine.AutoReduce = false;
            Assert.IsFalse(engine.AutoReduce);
            engine.SetRoute(srcs[0], outs[0], new Route(true, 2f, false));

            engine.Start();
            timer.WaitForWorkerWaiting(1);

            srcQs[0].Write(s0, MakeConstant(1f, 960));
            for (int b = 0; b < 4; b++)
            {
                srcQs[0].Write(s0, MakeConstant(1f, Block));
                StepOneBlock(timer);
            }

            Assert.IsGreaterThan(0L, engine.GetStats(outs[0]).ClippedFrames);

            // Replace output 0 while worker is paused waiting for next block -> GetStats MUST immediately return (1, 0)!
            engine.RemoveOutput(outs[0]);
            OutputId replacement = engine.AddOutput(new AudioQueue());
            Assert.AreEqual(outs[0].Slot, replacement.Slot);
            Assert.AreEqual(new OutputStats(1f, 0), engine.GetStats(replacement));

            engine.Stop();
        }
    }

    // --- Helpers ---

    private static void StepOneBlock(FakeEngineTimer timer)
    {
        int current = timer.WaitEntryCount;
        timer.AdvanceMs(10);
        timer.WaitForWorkerWaiting(current + 1);
    }

    private static float[][] RunStandardMixScenario(float fourthAmp, int totalBlocks)
    {
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var srcQueues = new AudioQueue[4];
        var srcSessions = new int[4];
        var srcIds = new SourceId[4];
        for (int i = 0; i < 4; i++)
        {
            srcQueues[i] = new AudioQueue();
            srcSessions[i] = srcQueues[i].Start();
            srcIds[i] = engine.AddSource(srcQueues[i]);
        }

        var outQueues = new AudioQueue[3];
        var outIds = new OutputId[3];
        for (int i = 0; i < 3; i++)
        {
            outQueues[i] = new AudioQueue();
            outIds[i] = engine.AddOutput(outQueues[i]);
        }

        var on = new Route(true, 1f, false);
        // Output 0 (for A): B (1) + Self (2)
        engine.SetRoute(srcIds[1], outIds[0], on);
        engine.SetRoute(srcIds[2], outIds[0], on);
        // Output 1 (for B): A (0) + Self (2)
        engine.SetRoute(srcIds[0], outIds[1], on);
        engine.SetRoute(srcIds[2], outIds[1], on);
        // Output 2 (All): A (0) + B (1) + Self (2)
        engine.SetRoute(srcIds[0], outIds[2], on);
        engine.SetRoute(srcIds[1], outIds[2], on);
        engine.SetRoute(srcIds[2], outIds[2], on);

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        float[] amps = [0.2f, 0.2f, 0.2f, fourthAmp];
        var results = Enumerable.Range(0, 3).Select(_ => new float[totalBlocks * Block]).ToArray();
        var block = new float[Block];

        // Prime 1 extra block so source prebuffer (960) exits on block 1.
        for (int s = 0; s < 4; s++)
            srcQueues[s].Write(srcSessions[s], MakeSine(Frequencies[s], 0, amps[s]));

        for (int b = 0; b < totalBlocks; b++)
        {
            for (int s = 0; s < 4; s++)
                srcQueues[s].Write(srcSessions[s], MakeSine(Frequencies[s], b + 1, amps[s]));

            StepOneBlock(timer);
            for (int o = 0; o < 3; o++)
            {
                outQueues[o].Read(block);
                block.CopyTo(results[o], b * Block);
            }
        }

        engine.Stop();
        return results;
    }

    private static float[][] RunC03Scenario(int stopSource0AtBlock, int stopWritingSource0AtBlock)
    {
        const int totalBlocks = 26;
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var srcQueues = new AudioQueue[3];
        var srcSessions = new int[3];
        var srcIds = new SourceId[3];
        for (int i = 0; i < 3; i++)
        {
            srcQueues[i] = new AudioQueue();
            srcSessions[i] = srcQueues[i].Start();
            srcIds[i] = engine.AddSource(srcQueues[i]);
        }

        var outQueues = new AudioQueue[3];
        var outIds = new OutputId[3];
        for (int i = 0; i < 3; i++)
        {
            outQueues[i] = new AudioQueue();
            outIds[i] = engine.AddOutput(outQueues[i]);
        }

        var on = new Route(true, 1f, false);
        engine.SetRoute(srcIds[1], outIds[0], on);
        engine.SetRoute(srcIds[2], outIds[0], on);
        engine.SetRoute(srcIds[0], outIds[1], on);
        engine.SetRoute(srcIds[2], outIds[1], on);
        engine.SetRoute(srcIds[0], outIds[2], on);
        engine.SetRoute(srcIds[1], outIds[2], on);
        engine.SetRoute(srcIds[2], outIds[2], on);

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        var results = Enumerable.Range(0, 3).Select(_ => new float[totalBlocks * Block]).ToArray();
        var block = new float[Block];

        for (int s = 0; s < 3; s++)
            srcQueues[s].Write(srcSessions[s], MakeSine(Frequencies[s], 0, 0.2f));

        for (int b = 0; b < totalBlocks; b++)
        {
            if (b == stopSource0AtBlock)
                srcQueues[0].Stop();

            for (int s = 0; s < 3; s++)
            {
                if (s == 0 && stopWritingSource0AtBlock >= 0 && b >= stopWritingSource0AtBlock)
                    continue;
                srcQueues[s].Write(srcSessions[s], MakeSine(Frequencies[s], b + 1, 0.2f));
            }

            StepOneBlock(timer);
            for (int o = 0; o < 3; o++)
            {
                outQueues[o].Read(block);
                block.CopyTo(results[o], b * Block);
            }
        }

        engine.Stop();
        return results;
    }

    private static (float[] Out0, float[] Out2, float[] Out1AfterResume) RunC04Scenario(bool pauseOutput1)
    {
        const int beforePauseBlocks = 10;
        const int pauseBlocks = 100; // 1 second
        const int afterResumeBlocks = 16;
        int totalBlocks = beforePauseBlocks + pauseBlocks + afterResumeBlocks;

        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var srcQueues = new AudioQueue[3];
        var srcSessions = new int[3];
        var srcIds = new SourceId[3];
        for (int i = 0; i < 3; i++)
        {
            srcQueues[i] = new AudioQueue();
            srcSessions[i] = srcQueues[i].Start();
            srcIds[i] = engine.AddSource(srcQueues[i]);
        }

        var outQueues = new AudioQueue[3];
        var outIds = new OutputId[3];
        for (int i = 0; i < 3; i++)
        {
            outQueues[i] = new AudioQueue();
            outIds[i] = engine.AddOutput(outQueues[i]);
        }

        var on = new Route(true, 1f, false);
        engine.SetRoute(srcIds[0], outIds[0], on);
        engine.SetRoute(srcIds[1], outIds[1], on);
        engine.SetRoute(srcIds[2], outIds[2], on);

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        var out0 = new float[totalBlocks * Block];
        var out2 = new float[totalBlocks * Block];
        var out1After = new float[afterResumeBlocks * Block];
        var block = new float[Block];

        srcQueues[0].Write(srcSessions[0], MakeSine(700, 0, 0.2f));
        srcQueues[1].Write(srcSessions[1], MakeSine(500, 0, 0.2f));
        srcQueues[2].Write(srcSessions[2], MakeSine(1_100, 0, 0.2f));

        for (int b = 0; b < totalBlocks; b++)
        {
            // Switch src 1 to 1,700 Hz 5 blocks before resume so source/mixer pipelines carry 1,700 Hz,
            // while outQueues[1] still holds stale 500 Hz from the 1-second pause until Flush() clears it.
            bool inAfterPhase = b >= beforePauseBlocks + pauseBlocks;
            bool src1IsNewTone = b >= beforePauseBlocks + pauseBlocks - 5;
            if (pauseOutput1 && b == beforePauseBlocks + pauseBlocks)
                outQueues[1].Flush();

            srcQueues[0].Write(srcSessions[0], MakeSine(700, b + 1, 0.2f));
            srcQueues[1].Write(srcSessions[1], MakeSine(src1IsNewTone ? 1_700 : 500, b + 1, 0.2f));
            srcQueues[2].Write(srcSessions[2], MakeSine(1_100, b + 1, 0.2f));

            StepOneBlock(timer);

            outQueues[0].Read(block);
            block.CopyTo(out0, b * Block);

            outQueues[2].Read(block);
            block.CopyTo(out2, b * Block);

            bool readingOut1 = !pauseOutput1 || b < beforePauseBlocks || inAfterPhase;
            if (readingOut1)
            {
                outQueues[1].Read(block);
                if (inAfterPhase)
                    block.CopyTo(out1After, (b - beforePauseBlocks - pauseBlocks) * Block);
            }
        }

        engine.Stop();
        return (out0, out2, out1After);
    }

    private static float[] MakeSine(float freqHz, int blockIndex, float amplitude)
    {
        var data = new float[Block];
        for (int n = 0; n < Block; n++)
        {
            int frame = blockIndex * Block + n;
            data[n] = amplitude * MathF.Sin(2f * MathF.PI * freqHz * frame / MixFormat.SampleRate);
        }

        return data;
    }

    private static float[] MakeConstant(float value, int length)
    {
        var data = new float[length];
        Array.Fill(data, value);
        return data;
    }

    private static void AssertAllZero(ReadOnlySpan<float> span)
    {
        for (int i = 0; i < span.Length; i++)
            Assert.AreEqual(0f, span[i], $"Expected 0 at index {i}, got {span[i]}.");
    }

    private static void AssertBitEqual(float[] expected, float[] actual)
    {
        Assert.HasCount(expected.Length, actual);
        for (int i = 0; i < expected.Length; i++)
            Assert.AreEqual(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(actual[i]), $"Bit mismatch at {i}.");
    }

    private static double MeasureDbfs(ReadOnlySpan<float> samples, double freqHz)
    {
        double re = 0;
        double im = 0;
        double omega = 2.0 * Math.PI * freqHz / MixFormat.SampleRate;
        for (int i = 0; i < samples.Length; i++)
        {
            double angle = omega * i;
            re += samples[i] * Math.Cos(angle);
            im -= samples[i] * Math.Sin(angle);
        }

        double amp = 2.0 * Math.Sqrt(re * re + im * im) / samples.Length;
        return 20.0 * Math.Log10(Math.Max(amp, 1e-10));
    }

    private static void AssertSelectedTones(ReadOnlySpan<float> samples, double[] expectedPresent, double[] expectedAbsent)
    {
        foreach (double f in expectedPresent)
        {
            double db = MeasureDbfs(samples, f);
            Assert.IsGreaterThan(-25.0, db, $"Expected {f} Hz present, got {db:F1} dBFS.");
        }

        foreach (double f in expectedAbsent)
        {
            double db = MeasureDbfs(samples, f);
            Assert.IsLessThan(-90.0, db, $"Expected {f} Hz absent, got {db:F1} dBFS.");
        }
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 5_000)
    {
        if (!SpinWait.SpinUntil(predicate, timeoutMs))
            Assert.Fail("Condition not met within timeout.");
    }
}
