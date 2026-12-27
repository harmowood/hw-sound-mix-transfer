using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Mixing.Tests;

[TestClass]
public sealed class AudioQueueTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void C09_UnderrunFillsZerosDoesNotReplayOldAudioAndTracksSilenceFrames()
    {
        var queue = new AudioQueue();
        int session = queue.Start();
        var block = new float[Block];

        // Initial pre-buffer wait (< 960 frames) outputs silence and does NOT count in SilenceFrames.
        queue.Write(session, MakeSequence(1, 480));
        Array.Fill(block, 99f);
        queue.Read(block);
        AssertAllZero(block);
        Assert.AreEqual(new QueueStats(480, 0, 0), queue.Stats);

        // Add 680 more frames (total 1,160 >= 960): exits initial pre-buffer.
        queue.Write(session, MakeSequence(481, 680));
        queue.Read(block); // reads 1..480, 680 remain
        AssertSequence(block, 1, 480);

        queue.Read(block); // reads 481..960, 200 remain
        AssertSequence(block, 481, 480);

        // Partial underrun: 200 available + 280 zeros, enters re-buffering.
        Array.Fill(block, 99f);
        queue.Read(block);
        AssertSequence(block.AsSpan(0, 200), 961, 200);
        AssertAllZero(block.AsSpan(200));
        Assert.AreEqual(new QueueStats(0, 280, 0), queue.Stats);

        // Write 480 new frames (< 960): still re-buffering, outputs silence and DOES count in SilenceFrames.
        queue.Write(session, MakeSequence(5001, 480));
        Array.Fill(block, 99f);
        queue.Read(block);
        AssertAllZero(block);
        Assert.AreEqual(new QueueStats(480, 280 + 480, 0), queue.Stats);

        // Write another 480 frames (total 960): resumes with the new audio, never replaying old samples.
        queue.Write(session, MakeSequence(5481, 480));
        queue.Read(block);
        AssertSequence(block, 5001, 480);
        queue.Read(block);
        AssertSequence(block, 5481, 480);
        Assert.AreEqual(new QueueStats(0, 760, 0), queue.Stats);
    }

    [TestMethod]
    public void C10_RejectsWritesBeforeStartAfterStopAndWithWrongSession()
    {
        var queue = new AudioQueue();
        var block = new float[Block];
        float[] tone = MakeSequence(100, 960);

        // Before Start: guessed session numbers 0 and 1 are rejected and not counted.
        queue.Write(0, tone);
        queue.Write(1, tone);
        Assert.AreEqual(new QueueStats(0, 0, 0), queue.Stats);
        Array.Fill(block, 99f);
        queue.Read(block);
        AssertAllZero(block);
        Assert.AreEqual(new QueueStats(0, 0, 0), queue.Stats);

        // Start session 1, populate, then Stop.
        int s1 = queue.Start();
        queue.Write(s1, tone);
        queue.Write(s1 + 1, tone); // guessed next session rejected
        Assert.AreEqual(new QueueStats(960, 0, 0), queue.Stats);

        // Generate 100 dropped frames via overrun check isn't needed; verify Stop clears queue but keeps counters.
        queue.Read(block); // 480 left
        queue.Read(block); // 0 left
        queue.Read(block); // 480 silence frames
        Assert.AreEqual(480L, queue.Stats.SilenceFrames);

        queue.Stop();
        Assert.AreEqual(new QueueStats(0, 480, 0), queue.Stats);

        // After Stop: old session and guessed next session are rejected; Read is silence and not counted.
        queue.Write(s1, tone);
        queue.Write(s1 + 1, tone);
        Array.Fill(block, 99f);
        queue.Read(block);
        AssertAllZero(block);
        Assert.AreEqual(new QueueStats(0, 480, 0), queue.Stats);

        // Restart: new session resets stats, rejects old s1 and guessed s2 + 1.
        int s2 = queue.Start();
        Assert.AreNotEqual(s1, s2);
        Assert.AreEqual(new QueueStats(0, 0, 0), queue.Stats);

        queue.Write(s1, tone);
        queue.Write(s2 + 1, tone);
        Assert.AreEqual(new QueueStats(0, 0, 0), queue.Stats);
        queue.Read(block);
        AssertAllZero(block);

        // Only s2 is accepted.
        queue.Write(s2, MakeSequence(2000, 960));
        queue.Read(block);
        AssertSequence(block, 2000, 480);
    }

    [TestMethod]
    public void C11_OverflowInChunksAndSingleLargeWriteKeepNewest960AndCountDropped()
    {
        // Case A: Multiple writes exceeding 9,600 capacity (12,000 total).
        var queue = new AudioQueue();
        int s1 = queue.Start();
        for (int i = 0; i < 25; i++)
            queue.Write(s1, MakeSequence(i * Block, Block)); // 0..11999

        Assert.AreEqual(new QueueStats(9_600, 0, 2_400), queue.Stats);

        var block = new float[Block];
        queue.Read(block); // > 4,800 trims to newest 960 (11040..11999), dropping 8,640 more
        AssertSequence(block, 11_040, 480);
        Assert.AreEqual(new QueueStats(480, 0, 11_040), queue.Stats);

        queue.Read(block);
        AssertSequence(block, 11_520, 480);
        Assert.AreEqual(new QueueStats(0, 0, 11_040), queue.Stats);

        // Case B: Single write longer than 9,600 (existing 480 + single 12,000 -> total 12,480 written).
        int s2 = queue.Start();
        queue.Write(s2, MakeSequence(1, 480));
        queue.Write(s2, MakeSequence(10_000, 12_000)); // 10000..21999
        Assert.AreEqual(new QueueStats(9_600, 0, 480 + 2_400), queue.Stats);

        queue.Read(block); // trims to newest 960 (21040..21999), dropping 8,640 more
        AssertSequence(block, 21_040, 480);
        Assert.AreEqual(new QueueStats(480, 0, 480 + 2_400 + 8_640), queue.Stats);

        queue.Read(block);
        AssertSequence(block, 21_520, 480);
    }

    [TestMethod]
    public void C13_TwoThreadReadWritePreservesSampleOrder()
    {
        var queue = new AudioQueue();
        int session = queue.Start();
        const int totalFrames = 48_000;

        Task writer = Task.Run(() =>
        {
            var chunk = new float[Block];
            for (int next = 1; next <= totalFrames; next += Block)
            {
                for (int i = 0; i < Block; i++)
                    chunk[i] = next + i;
                queue.Write(session, chunk);
                if ((next / Block) % 4 == 0)
                    Thread.Yield();
            }
        });

        var block = new float[Block];
        int lastSeen = 0;
        long receivedFrames = 0;

        void ReadAndVerify()
        {
            queue.Read(block);
            for (int i = 0; i < Block; i++)
            {
                float v = block[i];
                if (v == 0f)
                    continue;
                int seq = (int)v;
                Assert.IsGreaterThan(lastSeen, seq, $"Out-of-order sample: {seq} after {lastSeen}.");
                lastSeen = seq;
                receivedFrames++;
            }
        }

        while (!writer.IsCompleted)
            ReadAndVerify();

        writer.Wait();

        // Drain any remaining readable blocks; stop immediately if re-buffering (< 960 queued) prevents progress.
        while (true)
        {
            int beforeQueued = queue.Stats.QueuedFrames;
            if (beforeQueued < Block)
                break;

            ReadAndVerify();
            if (queue.Stats.QueuedFrames == beforeQueued)
                break;
        }

        QueueStats stats = queue.Stats;
        Assert.IsGreaterThan(0L, receivedFrames);
        Assert.AreEqual((long)totalFrames, receivedFrames + stats.DroppedFrames + stats.QueuedFrames);
    }

    [TestMethod]
    public void C14_QueueReadAndWriteAllocateZeroBytesAfterWarmup()
    {
        var queue = new AudioQueue();
        int session = queue.Start();
        var chunk = new float[Block];
        var block = new float[Block];

        // Warmup
        queue.Write(session, chunk);
        queue.Write(session, chunk);
        queue.Read(block);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            queue.Write(session, chunk);
            queue.Read(block);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(0L, allocated);
    }

    [TestMethod]
    public void C17_QueueReadInvalidLengthThrowsAndPreservesStateAndBuffer()
    {
        var queue = new AudioQueue();
        int session = queue.Start();
        queue.Write(session, MakeSequence(1, 960));
        QueueStats before = queue.Stats;

        var shortBuf = new float[479];
        var longBuf = new float[481];
        Array.Fill(shortBuf, 55f);
        Array.Fill(longBuf, 66f);

        Assert.ThrowsExactly<ArgumentException>(() => queue.Read([]));
        Assert.ThrowsExactly<ArgumentException>(() => queue.Read(shortBuf));
        Assert.ThrowsExactly<ArgumentException>(() => queue.Read(longBuf));

        Assert.AreEqual(before, queue.Stats);
        foreach (float sample in shortBuf)
            Assert.AreEqual(55f, sample);
        foreach (float sample in longBuf)
            Assert.AreEqual(66f, sample);
    }

    private static float[] MakeSequence(int start, int length)
    {
        var data = new float[length];
        for (int i = 0; i < length; i++)
            data[i] = start + i;
        return data;
    }

    private static void AssertAllZero(ReadOnlySpan<float> span)
    {
        foreach (float sample in span)
            Assert.AreEqual(0f, sample);
    }

    private static void AssertSequence(ReadOnlySpan<float> span, int start, int length)
    {
        Assert.AreEqual(length, span.Length);
        for (int i = 0; i < length; i++)
            Assert.AreEqual(start + i, span[i]);
    }
}
