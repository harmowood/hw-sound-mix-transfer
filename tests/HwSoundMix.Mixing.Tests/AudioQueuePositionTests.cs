using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Mixing.Tests;

[TestClass]
public sealed class AudioQueuePositionTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void Position_TracksWriteReadAndRealFramesUnderLock()
    {
        var queue = new AudioQueue();
        var block = new float[Block];

        Assert.AreEqual(new QueuePosition(0, 0, 0, false), queue.Position);

        int s1 = queue.Start();
        Assert.AreEqual(new QueuePosition(s1, 0, 0, true), queue.Position);

        // Pre-buffering read returns silence and does NOT advance ReadPosition.
        queue.Write(s1, MakeSequence(1, 480));
        Assert.AreEqual(new QueuePosition(s1, 0, 480, true), queue.Position);
        QueueReadResult r0 = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 0, 0, 0), r0);
        Assert.AreEqual(new QueuePosition(s1, 0, 480, true), queue.Position);

        // Add 680 more (total 1,160 >= 960): read 480, read 480, then partial 200 + 280 silence.
        queue.Write(s1, MakeSequence(481, 680));
        Assert.AreEqual(new QueuePosition(s1, 0, 1_160, true), queue.Position);

        QueueReadResult r1 = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 0, 480, 0), r1);
        Assert.AreEqual(new QueuePosition(s1, 480, 1_160, true), queue.Position);

        QueueReadResult r2 = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 480, 480, 0), r2);
        Assert.AreEqual(new QueuePosition(s1, 960, 1_160, true), queue.Position);

        // Partial underrun: 200 real frames advance ReadPosition; 280 padded zeros do NOT.
        QueueReadResult r3 = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 960, 200, 0), r3);
        Assert.AreEqual(new QueuePosition(s1, 1_160, 1_160, true), queue.Position);

        // Re-buffering silence read does NOT advance ReadPosition.
        QueueReadResult r4 = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 1_160, 0, 0), r4);
        Assert.AreEqual(new QueuePosition(s1, 1_160, 1_160, true), queue.Position);
    }

    [TestMethod]
    public void Position_AdvancesOnWriteOverflowReadOverrunAndRunningFlush()
    {
        var queue = new AudioQueue();
        var block = new float[Block];
        int s1 = queue.Start();

        // Write 12,000 frames in chunks -> 2,400 dropped during Write.
        for (int i = 0; i < 25; i++)
            queue.Write(s1, MakeSequence(i * Block, Block));

        Assert.AreEqual(new QueuePosition(s1, 2_400, 12_000, true), queue.Position);

        // Read trims > 4,800 down to newest 960 (dropping 8,640 more) then reads 480.
        QueueReadResult r1 = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 11_040, 480, 8_640), r1);
        Assert.AreEqual(new QueuePosition(s1, 11_520, 12_000, true), queue.Position);

        // Running Flush advances ReadPosition by remaining 480 and keeps WritePosition unchanged.
        queue.Flush();
        Assert.AreEqual(new QueuePosition(s1, 12_000, 12_000, true), queue.Position);

        // New frames after Flush start cleanly at 12,000.
        queue.Write(s1, MakeSequence(12_000, 960));
        Assert.AreEqual(new QueuePosition(s1, 12_000, 12_960, true), queue.Position);
        QueueReadResult r2 = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 12_000, 480, 0), r2);
        Assert.AreEqual(12_000f, block[0]);

        // Single oversized write (>= Capacity) also preserves WritePosition == ReadPosition + QueuedFrames.
        queue.Write(s1, MakeSequence(20_000, 10_000));
        Assert.AreEqual(new QueuePosition(s1, 12_960 + 10_000 - 9_600, 12_960 + 10_000, true), queue.Position);
    }

    [TestMethod]
    public void Position_FlushWhileStoppedIsNoOpAndOnlyStartResetsToZero()
    {
        var queue = new AudioQueue();
        var block = new float[Block];

        // Flush before first Start is no-op.
        queue.Flush();
        Assert.AreEqual(new QueuePosition(0, 0, 0, false), queue.Position);

        int s1 = queue.Start();
        queue.Write(s1, MakeSequence(1, 960));
        _ = queue.ReadWithInfo(block); // ReadPosition=480, WritePosition=960, count=480
        Assert.AreEqual(new QueuePosition(s1, 480, 960, true), queue.Position);

        // Stop discards remaining 480 without resetting sequence to 0.
        queue.Stop();
        QueuePosition stoppedPos = queue.Position;
        QueueStats stoppedStats = queue.Stats;
        Assert.AreEqual(new QueuePosition(s1, 960, 960, false), stoppedPos);

        // Flush while stopped must be a complete no-op.
        queue.Flush();
        Assert.AreEqual(stoppedPos, queue.Position);
        Assert.AreEqual(stoppedStats, queue.Stats);

        // Read while stopped returns 0 real frames and leaves position unchanged.
        QueueReadResult stoppedRead = queue.ReadWithInfo(block);
        Assert.AreEqual(new QueueReadResult(s1, 960, 0, 0), stoppedRead);
        Assert.AreEqual(stoppedPos, queue.Position);

        // Only a new session via Start() resets sequence numbers to 0.
        int s2 = queue.Start();
        Assert.AreNotEqual(s1, s2);
        Assert.AreEqual(new QueuePosition(s2, 0, 0, true), queue.Position);
    }

    [TestMethod]
    public void ReadWithInfoAndPosition_AllocateZeroBytesAfterWarmup()
    {
        var queue = new AudioQueue();
        int session = queue.Start();
        var chunk = new float[Block];
        var block = new float[Block];

        queue.Write(session, chunk);
        queue.Write(session, chunk);
        _ = queue.ReadWithInfo(block);
        _ = queue.Position;

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            queue.Write(session, chunk);
            _ = queue.Position;
            _ = queue.ReadWithInfo(block);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(0L, allocated);
    }

    private static float[] MakeSequence(int start, int length)
    {
        var data = new float[length];
        for (int i = 0; i < length; i++)
            data[i] = start + i;
        return data;
    }
}
