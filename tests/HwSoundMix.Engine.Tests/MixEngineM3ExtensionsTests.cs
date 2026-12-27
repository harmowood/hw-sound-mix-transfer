using System.Collections.Concurrent;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Engine.Tests;

[TestClass]
public sealed class MixEngineM3ExtensionsTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void SetRoutes_ReplacesTargetOutputAtomicallyClearsOmittedAndPreservesOtherOutputs()
    {
        int planApplyCount = 0;
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(
            () => timer,
            onAfterPlanApply: () => Interlocked.Increment(ref planApplyCount));

        var qSrc0 = new AudioQueue();
        var qSrc1 = new AudioQueue();
        var qSrc2 = new AudioQueue();
        int s0 = qSrc0.Start();
        int s1 = qSrc1.Start();
        int s2 = qSrc2.Start();

        var qOut0 = new AudioQueue();
        var qOut1 = new AudioQueue();

        SourceId src0 = engine.AddSource(qSrc0);
        SourceId src1 = engine.AddSource(qSrc1);
        SourceId src2 = engine.AddSource(qSrc2);
        OutputId out0 = engine.AddOutput(qOut0);
        OutputId out1 = engine.AddOutput(qOut1);

        var r0 = new Route(true, 0.5f, false);
        var r1 = new Route(true, 1.25f, false);
        var r2 = new Route(true, 0.75f, true);
        engine.SetRoute(src0, out0, r0);
        engine.SetRoute(src1, out0, r1);
        engine.SetRoute(src0, out1, new Route(true, 0.8f, false));
        engine.SetRoute(src2, out1, new Route(true, 0.4f, false));

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        // Prime steady audio so initial plan has been applied.
        qSrc0.Write(s0, MakeConstant(0.2f, 960));
        qSrc1.Write(s1, MakeConstant(0.3f, 960));
        qSrc2.Write(s2, MakeConstant(0.4f, 960));
        StepOneBlock(timer);
        int appliesBefore = Volatile.Read(ref planApplyCount);

        // Replace out0 in a single SetRoutes call: omit src0 & src1 (must reset to default), enable src2 only.
        engine.SetRoutes(out0, [(src2, new Route(true, 0.5f, false))]);

        Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(src0, out0));
        Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(src1, out0));
        Assert.AreEqual(new Route(true, 0.5f, false), engine.GetRoute(src2, out0));

        // Sibling output out1 must be completely untouched.
        Assert.AreEqual(new Route(true, 0.8f, false), engine.GetRoute(src0, out1));
        Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(src1, out1));
        Assert.AreEqual(new Route(true, 0.4f, false), engine.GetRoute(src2, out1));

        // Next block applies the entire replacement as exactly 1 plan.
        StepOneBlock(timer);
        Assert.AreEqual(appliesBefore + 1, Volatile.Read(ref planApplyCount));

        // Empty span clears all sources for out0 in 1 plan without affecting out1.
        engine.SetRoutes(out0, ReadOnlySpan<(SourceId, Route)>.Empty);
        Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(src0, out0));
        Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(src1, out0));
        Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(src2, out0));
        Assert.AreEqual(new Route(true, 0.8f, false), engine.GetRoute(src0, out1));
        Assert.AreEqual(new Route(true, 0.4f, false), engine.GetRoute(src2, out1));

        StepOneBlock(timer);
        Assert.AreEqual(appliesBefore + 2, Volatile.Read(ref planApplyCount));

        // Verify audio on out0 settles to pure 0 while out1 keeps steady non-zero audio.
        var block0 = new float[Block];
        var block1 = new float[Block];
        for (int b = 0; b < 8; b++)
        {
            qSrc0.Write(s0, MakeConstant(0.2f, Block));
            qSrc2.Write(s2, MakeConstant(0.4f, Block));
            StepOneBlock(timer);
            qOut0.Read(block0);
            qOut1.Read(block1);
        }

        AssertAllZero(block0);
        // out1 = 0.2 * 0.8 + 0.4 * 0.4 = 0.32
        Assert.AreEqual(0.32f, block1[0], 1e-4f);

        // Keep reference to r2 used in setup assertion sanity.
        engine.SetRoutes(out0, [(src0, r0), (src2, r2)]);
        Assert.AreEqual(r0, engine.GetRoute(src0, out0));
        Assert.AreEqual(new Route(false, 1f, false), engine.GetRoute(src1, out0));
        Assert.AreEqual(r2, engine.GetRoute(src2, out0));

        engine.Stop();
    }

    [TestMethod]
    public void SetRoutes_InvalidArgumentsDuplicatesPoisonedAndDisposedLeaveStateUnchanged()
    {
        var timer = new FakeEngineTimer();
        var engine = new MixEngine(() => timer, stopTimeout: TimeSpan.FromMilliseconds(100));

        var qSrc0 = new AudioQueue();
        var qSrc1 = new AudioQueue();
        var qOut0 = new AudioQueue();

        SourceId src0 = engine.AddSource(qSrc0);
        SourceId src1 = engine.AddSource(qSrc1);
        OutputId out0 = engine.AddOutput(qOut0);

        var initial0 = new Route(true, 0.6f, false);
        var initial1 = new Route(true, 1.4f, true);
        engine.SetRoute(src0, out0, initial0);
        engine.SetRoute(src1, out0, initial1);

        // Invalid output IDs
        Assert.ThrowsExactly<ArgumentException>(() =>
            engine.SetRoutes(new OutputId(-1, 1), [(src0, new Route(true, 1f, false))]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            engine.SetRoutes(new OutputId(0, 999), [(src0, new Route(true, 1f, false))]));

        // Removed source ID (as second item after a valid first item)
        SourceId tempSrc = engine.AddSource(new AudioQueue());
        engine.RemoveSource(tempSrc);
        Assert.ThrowsExactly<ArgumentException>(() =>
            engine.SetRoutes(out0, [(src0, new Route(true, 1f, false)), (tempSrc, new Route(true, 1f, false))]));
        Assert.AreEqual(initial0, engine.GetRoute(src0, out0));
        Assert.AreEqual(initial1, engine.GetRoute(src1, out0));

        // Duplicate source ID
        Assert.ThrowsExactly<ArgumentException>(() =>
            engine.SetRoutes(out0, [(src0, new Route(true, 0.5f, false)), (src0, new Route(true, 1.0f, false))]));
        Assert.AreEqual(initial0, engine.GetRoute(src0, out0));
        Assert.AreEqual(initial1, engine.GetRoute(src1, out0));

        // Out-of-range / non-finite gains (after valid first item)
        float[] badGains = [-0.01f, 2.01f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        foreach (float badGain in badGains)
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
                engine.SetRoutes(out0, [(src0, new Route(true, 1f, false)), (src1, new Route(true, badGain, false))]));
            Assert.AreEqual(initial0, engine.GetRoute(src0, out0));
            Assert.AreEqual(initial1, engine.GetRoute(src1, out0));
        }

        // Poisoned after Stop timeout -> InvalidOperationException without mutating routes
        timer.IgnoreStop = true;
        engine.Start();
        timer.WaitForWorkerWaiting(1);
        Assert.ThrowsExactly<TimeoutException>(() => engine.Stop());
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            engine.SetRoutes(out0, [(src0, new Route(true, 1f, false))]));
        Assert.AreEqual(initial0, engine.GetRoute(src0, out0));
        Assert.AreEqual(initial1, engine.GetRoute(src1, out0));

        // Disposed -> ObjectDisposedException
        engine.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            engine.SetRoutes(out0, [(src0, new Route(true, 1f, false))]));

        timer.ReleaseHang();
    }

    [TestMethod]
    public void TakePeaks_MeasuresMaxResetsOnTakeAndReflectsMuteAndRouting()
    {
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var qSrc0 = new AudioQueue();
        var qSrc1 = new AudioQueue();
        int s0 = qSrc0.Start();
        int s1 = qSrc1.Start();
        var qOut = new AudioQueue();

        SourceId src0 = engine.AddSource(qSrc0);
        SourceId src1 = engine.AddSource(qSrc1);
        OutputId outId = engine.AddOutput(qOut);

        // Before Start: peaks are 0.
        Assert.AreEqual(0f, engine.TakeSourcePeak(src0));
        Assert.AreEqual(0f, engine.TakeOutputPeak(outId));

        // Route only src0 at 0.5 gain; src1 stays unrouted (muted).
        engine.SetRoutes(outId, [(src0, new Route(true, 0.5f, false))]);

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        // Prime 2 blocks for AudioQueue 960-frame prebuffer:
        // src0 gets -0.4f then +0.8f; src1 (unrouted) gets -0.6f.
        qSrc0.Write(s0, MakeConstant(-0.4f, Block));
        qSrc0.Write(s0, MakeConstant(0.8f, Block));
        qSrc1.Write(s1, MakeConstant(-0.6f, 960));

        // Block 1 reads -0.4f from src0 and -0.6f from src1; output holds initial silence (0).
        StepOneBlock(timer);
        // Block 2 reads +0.8f from src0 and -0.6f from src1; output emits block 1 (-0.4 * 0.5 = -0.2f).
        StepOneBlock(timer);
        // Block 3 reads silence; output emits block 2 (+0.8 * 0.5 = +0.4f).
        StepOneBlock(timer);

        // Max across blocks 1..3 for src0 is 0.8f; unrouted src1 still reports 0.6f.
        Assert.AreEqual(0.8f, engine.TakeSourcePeak(src0), 1e-5f);
        Assert.AreEqual(0.6f, engine.TakeSourcePeak(src1), 1e-5f);

        // Second immediate Take resets to 0.
        Assert.AreEqual(0f, engine.TakeSourcePeak(src0));
        Assert.AreEqual(0f, engine.TakeSourcePeak(src1));

        // Output received only src0 (ramped to 0.5 gain), max abs = 0.4f, never src1.
        Assert.AreEqual(0.4f, engine.TakeOutputPeak(outId), 1e-5f);
        Assert.AreEqual(0f, engine.TakeOutputPeak(outId));

        // Now mute src0 via SetRoutes empty -> source peak still reports audio, output peak becomes 0 after ramp+held.
        engine.SetRoutes(outId, ReadOnlySpan<(SourceId, Route)>.Empty);
        qSrc0.Write(s0, MakeConstant(-0.5f, 960));
        for (int b = 0; b < 4; b++)
        {
            qSrc0.Write(s0, MakeConstant(-0.5f, Block));
            StepOneBlock(timer);
        }

        // Clear transition peaks, then run 2 steady muted blocks.
        _ = engine.TakeSourcePeak(src0);
        _ = engine.TakeOutputPeak(outId);

        qSrc0.Write(s0, MakeConstant(-0.5f, Block));
        StepOneBlock(timer);
        qSrc0.Write(s0, MakeConstant(-0.5f, Block));
        StepOneBlock(timer);

        Assert.AreEqual(0.5f, engine.TakeSourcePeak(src0), 1e-5f);
        Assert.AreEqual(0f, engine.TakeOutputPeak(outId));

        // Stop with unread peak, then Start again -> Start clears leftover peak.
        qSrc0.Write(s0, MakeConstant(0.7f, Block));
        StepOneBlock(timer);
        engine.Stop();

        engine.Start();
        timer.WaitForWorkerWaiting(1);
        Assert.AreEqual(0f, engine.TakeSourcePeak(src0));
        Assert.AreEqual(0f, engine.TakeOutputPeak(outId));

        engine.Stop();
    }

    [TestMethod]
    public void TakePeaks_TreatsNaNAndInfinityAsZero()
    {
        var timer = new FakeEngineTimer();
        using var engine = new MixEngine(() => timer);

        var qSrc = new AudioQueue();
        int s = qSrc.Start();
        var qOut = new AudioQueue();

        SourceId src = engine.AddSource(qSrc);
        OutputId outId = engine.AddOutput(qOut);
        engine.SetRoute(src, outId, new Route(true, 1f, false));

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        // Block 1: only NaN and +-Infinity (2 blocks to pass prebuffer)
        var nonFinite = new float[960];
        for (int i = 0; i < nonFinite.Length; i++)
        {
            nonFinite[i] = (i % 3) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                _ => float.NegativeInfinity
            };
        }

        qSrc.Write(s, nonFinite);
        StepOneBlock(timer);
        StepOneBlock(timer);
        StepOneBlock(timer);

        Assert.AreEqual(0f, engine.TakeSourcePeak(src));
        Assert.AreEqual(0f, engine.TakeOutputPeak(outId));

        // Block with non-finite values mixed with -0.35f -> peak must be 0.35f.
        var mixed = new float[960];
        mixed[0] = float.NaN;
        mixed[1] = float.PositiveInfinity;
        mixed[2] = float.NegativeInfinity;
        mixed[10] = -0.35f;
        mixed[500] = float.NaN;
        mixed[510] = 0.2f;

        qSrc.Write(s, mixed);
        StepOneBlock(timer);
        StepOneBlock(timer);
        StepOneBlock(timer);

        Assert.AreEqual(0.35f, engine.TakeSourcePeak(src), 1e-5f);
        Assert.AreEqual(0.35f, engine.TakeOutputPeak(outId), 1e-5f);

        engine.Stop();
    }

    [TestMethod]
    public void TakePeaks_ValidatesRemovedIdsResetsOnReplacementAndDoesNotBlockDuringStop()
    {
        var timer = new FakeEngineTimer();
        var engine = new MixEngine(() => timer, stopTimeout: TimeSpan.FromMilliseconds(120));

        var qSrc1 = new AudioQueue();
        int s1 = qSrc1.Start();
        var qOut1 = new AudioQueue();

        SourceId src1 = engine.AddSource(qSrc1);
        OutputId out1 = engine.AddOutput(qOut1);
        engine.SetRoute(src1, out1, new Route(true, 1f, false));

        engine.Start();
        timer.WaitForWorkerWaiting(1);

        // Accumulate non-zero peaks without taking them.
        qSrc1.Write(s1, MakeConstant(0.75f, 960));
        StepOneBlock(timer);
        qSrc1.Write(s1, MakeConstant(0.75f, Block));
        StepOneBlock(timer);
        StepOneBlock(timer);

        // Replace source and output in the SAME slots (including re-adding same AudioQueue for source).
        engine.RemoveSource(src1);
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeSourcePeak(src1));
        SourceId src2 = engine.AddSource(qSrc1);
        Assert.AreEqual(src1.Slot, src2.Slot);
        Assert.AreNotEqual(src1.Generation, src2.Generation);

        engine.RemoveOutput(out1);
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeOutputPeak(out1));
        OutputId out2 = engine.AddOutput(new AudioQueue());
        Assert.AreEqual(out1.Slot, out2.Slot);
        Assert.AreNotEqual(out1.Generation, out2.Generation);

        // Immediately BEFORE next block runs ApplyPlanChanges, new IDs MUST return 0 (never previous occupant's 0.75f).
        Assert.AreEqual(0f, engine.TakeSourcePeak(src2));
        Assert.AreEqual(0f, engine.TakeOutputPeak(out2));

        // After ApplyPlanChanges with silent queues, still 0.
        StepOneBlock(timer);
        Assert.AreEqual(0f, engine.TakeSourcePeak(src2));
        Assert.AreEqual(0f, engine.TakeOutputPeak(out2));

        // Invalid IDs throw ArgumentException.
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeSourcePeak(new SourceId(-1, 1)));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeSourcePeak(new SourceId(MixFormat.MaxSources, 1)));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeSourcePeak(new SourceId(0, 0)));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeOutputPeak(new OutputId(-1, 1)));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeOutputPeak(new OutputId(MixFormat.MaxOutputs, 1)));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeOutputPeak(new OutputId(0, 0)));

        // While Stop() is blocked waiting on opLock, TakeSourcePeak / TakeOutputPeak must NOT block!
        timer.IgnoreStop = true;
        bool readDuringStopWait = false;
        Task reader = Task.Run(() =>
        {
            timer.WaitForStopSignaled();
            _ = engine.TakeSourcePeak(src2);
            _ = engine.TakeOutputPeak(out2);
            readDuringStopWait = true;
        });

        Assert.ThrowsExactly<TimeoutException>(() => engine.Stop());
        Assert.IsTrue(reader.Wait(TimeSpan.FromSeconds(2)));
        Assert.IsTrue(readDuringStopWait);

        // Still readable when poisoned before Dispose.
        _ = engine.TakeSourcePeak(src2);
        _ = engine.TakeOutputPeak(out2);

        // After Dispose -> ObjectDisposedException.
        engine.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => engine.TakeSourcePeak(src2));
        Assert.ThrowsExactly<ObjectDisposedException>(() => engine.TakeOutputPeak(out2));

        timer.ReleaseHang();
    }

    [TestMethod]
    public void TakePeaksAndSetRoutes_ConcurrentWithAudioThreadStaysSafeAndFinite()
    {
        var timer = new FakeEngineTimer();
        timer.OnWaitUntil = (targetTicks, _) =>
        {
            timer.SetTimeTicks(targetTicks);
            return (true, TimerWaitResult.Ready, 0);
        };

        using var engine = new MixEngine(() => timer);

        var qSrcA = new AudioQueue();
        var qSrcB = new AudioQueue();
        int sA = qSrcA.Start();
        int sB = qSrcB.Start();
        var qOut = new AudioQueue();

        SourceId srcA = engine.AddSource(qSrcA);
        SourceId srcB = engine.AddSource(qSrcB);
        OutputId outId = engine.AddOutput(qOut);

        engine.Start();

        using var cts = new CancellationTokenSource();
        var unexpected = new ConcurrentQueue<Exception>();
        SourceId activeB = srcB;
        OutputId activeOut = outId;

        Task writerTask = Task.Run(() =>
        {
            float[] buf = MakeConstant(0.4f, Block);
            while (!cts.IsCancellationRequested)
            {
                qSrcA.Write(sA, buf);
                qSrcB.Write(sB, buf);
                Thread.Yield();
            }
        });

        Task controlTask = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 300; i++)
                {
                    OutputId curOut = activeOut;
                    SourceId curB = activeB;
                    if (i % 2 == 0)
                        engine.SetRoutes(curOut, [(srcA, new Route(true, 0.5f, false))]);
                    else
                        engine.SetRoutes(curOut, [(curB, new Route(true, 0.8f, false))]);

                    if (i % 15 == 0)
                    {
                        engine.RemoveSource(curB);
                        activeB = engine.AddSource(qSrcB);
                        engine.RemoveOutput(curOut);
                        activeOut = engine.AddOutput(qOut);
                    }
                }
            }
            catch (Exception ex)
            {
                unexpected.Enqueue(ex);
            }
            finally
            {
                cts.Cancel();
            }
        });

        Task readerTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    float psA = engine.TakeSourcePeak(srcA);
                    Assert.IsTrue(float.IsFinite(psA) && psA >= 0f);
                }
                catch (ArgumentException) { }
                catch (Exception ex) { unexpected.Enqueue(ex); }

                try
                {
                    float psB = engine.TakeSourcePeak(activeB);
                    Assert.IsTrue(float.IsFinite(psB) && psB >= 0f);
                }
                catch (ArgumentException) { }
                catch (Exception ex) { unexpected.Enqueue(ex); }

                try
                {
                    float po = engine.TakeOutputPeak(activeOut);
                    Assert.IsTrue(float.IsFinite(po) && po >= 0f);
                }
                catch (ArgumentException) { }
                catch (Exception ex) { unexpected.Enqueue(ex); }
            }
        });

        Assert.IsTrue(Task.WaitAll([writerTask, controlTask, readerTask], TimeSpan.FromSeconds(10)));
        engine.Stop();

        Assert.IsEmpty(unexpected, unexpected.TryPeek(out Exception? first) ? first.ToString() : string.Empty);
    }

    [TestMethod]
    public void TakePeaks_AllocatesZeroBytesOnAudioThreadAndReaderThread()
    {
        const int warmupBlocks = 20;
        const int measureBlocks = 1_000;

        long audioAllocBefore = 0;
        long audioAllocAfter = -1;
        var done = new ManualResetEventSlim(false);
        var qSrc = new AudioQueue();
        int sSrc = qSrc.Start();
        float[] audioBlock = MakeConstant(0.3f, Block);
        var qOut = new AudioQueue();

        var timer = new FakeEngineTimer();
        timer.OnWaitUntil = (targetTicks, entry) =>
        {
            // Refill source queue on audio thread (AudioQueue.Write is zero-alloc) so peaks are actively non-zero every block.
            qSrc.Write(sSrc, audioBlock);
            if (entry == warmupBlocks)
                audioAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            else if (entry == warmupBlocks + measureBlocks)
            {
                audioAllocAfter = GC.GetAllocatedBytesForCurrentThread();
                done.Set();
                return (true, TimerWaitResult.StopRequested, 0);
            }

            timer.SetTimeTicks(targetTicks);
            return (true, TimerWaitResult.Ready, 0);
        };

        using var engine = new MixEngine(() => timer);
        qSrc.Write(sSrc, MakeConstant(0.3f, 960));

        SourceId src = engine.AddSource(qSrc);
        OutputId outId = engine.AddOutput(qOut);
        engine.SetRoutes(outId, [(src, new Route(true, 1f, false))]);

        // Warm up reader methods before measuring reader allocations.
        _ = engine.TakeSourcePeak(src);
        _ = engine.TakeOutputPeak(outId);

        engine.Start();

        long readerAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            _ = engine.TakeSourcePeak(src);
            _ = engine.TakeOutputPeak(outId);
        }
        long readerAllocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(10)));
        engine.Stop();

        Assert.AreEqual(0L, audioAllocAfter - audioAllocBefore, $"Audio thread allocated {audioAllocAfter - audioAllocBefore} bytes.");
        Assert.AreEqual(0L, readerAllocAfter - readerAllocBefore, $"Reader thread allocated {readerAllocAfter - readerAllocBefore} bytes.");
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

    private static void AssertAllZero(ReadOnlySpan<float> span)
    {
        for (int i = 0; i < span.Length; i++)
            Assert.AreEqual(0f, span[i], $"Expected 0 at index {i}, got {span[i]}.");
    }
}
