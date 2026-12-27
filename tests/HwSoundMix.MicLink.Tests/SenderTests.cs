using HwSoundMix.TestTone;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.MicLink.Tests;

[TestClass]
public sealed class SenderTests
{
    private readonly FakeMic mic = new();

    [TestMethod]
    public void PartialWritesDeliverExactToneAndPassWaveAnalysis()
    {
        mic.Before = cmd =>
        {
            if (cmd == FakeMic.Write && mic.Writes == 0)
                mic.Limit = 0;
            else
                mic.Limit = 701;
        };
        Assert.AreEqual(new SendResult(0, null, 144000), mic.Sender.Send(delay: 0));
        CollectionAssert.AreEqual(TestToneGenerator.Generate(), mic.Received);
        float[] samples = mic.Received.Select(s => s / 32768f).ToArray();
        Assert.IsEmpty(ToneAnalyzer.Analyze(samples, 48000).Codes);
        Assert.AreEqual(144000UL, mic.Consumed);
        Assert.AreEqual(0, mic.Queued);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    public void RepeatInsertsExactlyOneSecondAndNoTrailingGap()
    {
        mic.Limit = 911;
        mic.Rate = 437;
        Assert.AreEqual(new SendResult(0, null, 336000), mic.Sender.Send(delay: 0, repeat: 2));
        short[] tone = TestToneGenerator.Generate();
        short[] expected = [.. tone, .. new short[48000], .. tone];
        CollectionAssert.AreEqual(expected, mic.Received);
        Assert.IsGreaterThan(0UL, mic.Silence);
    }

    [TestMethod]
    public void DelayStartsWhenCaptureIsObserved()
    {
        mic.Capturing = false;
        mic.Before = _ => mic.Capturing = mic.NowMs >= 250;
        Assert.AreEqual(new SendResult(0, null, 144000), mic.Sender.Send());
        Assert.AreEqual(3250L, mic.FirstWriteMs);
    }

    [TestMethod]
    public void NoCaptureTimesOutWithoutWriting()
    {
        mic.Capturing = false;
        Assert.AreEqual(new SendResult(1, "WAIT_TIMEOUT"), mic.Sender.Send());
        Assert.AreEqual(60_000L, mic.NowMs);
        Assert.AreEqual(6000, mic.Polls);
        Assert.AreEqual(0, mic.Writes);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    public void BriefPauseRecoversWithoutReplaying()
    {
        mic.Rate = 0;
        mic.Before = _ =>
        {
            if (mic.NowMs == 990)
                mic.Rate = 480;
        };
        Assert.AreEqual(new SendResult(0, null, 144000), mic.Sender.Send(delay: 0));
        CollectionAssert.AreEqual(TestToneGenerator.Generate(), mic.Received);
    }

    [TestMethod]
    public void FullQueueWithoutProgressStallsAfterOneSecond()
    {
        mic.Rate = 0;
        Assert.AreEqual(new SendResult(1, "STALLED", 4800), mic.Sender.Send(delay: 0));
        Assert.AreEqual(1000L, mic.NowMs);
        Assert.AreEqual(1, mic.Writes);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    public void UnexpectedSilenceStopsBeforeNextWrite()
    {
        mic.Rate = 5000;
        Assert.AreEqual(new SendResult(1, "UNDERRUN", 4800, 200), mic.Sender.Send(delay: 0));
        Assert.AreEqual(1, mic.Writes);
    }

    [TestMethod]
    public void OverrunDuringSendingStopsBeforeNextWrite()
    {
        mic.Before = cmd =>
        {
            if (cmd == FakeMic.Status)
                mic.Overrun += 960;
        };
        Assert.AreEqual(new SendResult(1, "OVERRUN", 4800, 0, 960), mic.Sender.Send(delay: 0));
        Assert.AreEqual(1, mic.Writes);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ChecksCountersThroughFinalWriteAndOverrunThroughDrain(bool onLastWrite)
    {
        mic.Before = cmd =>
        {
            if (cmd == FakeMic.Write && mic.Received.Count == 0)
            {
                mic.Silence = 10;
                mic.Overrun = 20;
            }
            if (onLastWrite && cmd == FakeMic.Write && mic.Received.Count == 143520)
                mic.Silence += 111;
            if (!onLastWrite && mic.Consumed == 144000)
            {
                mic.Silence += 222;
                mic.Overrun += 333;
            }
        };
        var expected = onLastWrite ? new SendResult(1, "UNDERRUN", 144000, 111)
            : new SendResult(1, "OVERRUN", 144000, 0, 333);
        Assert.AreEqual(expected, mic.Sender.Send(delay: 0));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DrainRequiresBothEmptyQueueAndExactConsumption(bool empty)
    {
        mic.Before = _ =>
        {
            if (mic.Received.Count == 144000)
            {
                mic.Rate = 0;
                if (empty)
                    mic.Queued = 0;
            }
        };
        Assert.AreEqual(new SendResult(1, "DRAIN_TIMEOUT", 144000), mic.Sender.Send(delay: 0));
        Assert.AreEqual(3900L, mic.NowMs);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(1, 10, false, false, 0)]
    [DataRow(1, 10, true, false, 0)]
    [DataRow(0, 10, false, false, 4800)]
    [DataRow(0, 10, true, false, 4800)]
    [DataRow(0, 10, false, true, 4800)]
    [DataRow(0, 10, true, true, 4800)]
    [DataRow(0, 2910, false, false, 144000)]
    [DataRow(0, 2910, true, false, 144000)]
    public void CaptureChangeStopsImmediately(int delay, int at, bool restart, bool duringWrite, int sent)
    {
        mic.Before = cmd =>
        {
            if (mic.NowMs == at && (!duringWrite || cmd == FakeMic.Write))
            {
                mic.Capturing = restart;
                mic.Generation++;
                mic.Queued = 0;
            }
        };
        Assert.AreEqual(new SendResult(1, "INTERRUPTED", sent), mic.Sender.Send(delay));
        Assert.AreEqual((long)at, mic.NowMs);
        Assert.AreEqual(sent, mic.Received.Count);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(2910, 144000)]
    public void CancellationWhileWaitingOrDrainingClosesImmediately(int at, int sent)
    {
        using var stop = new CancellationTokenSource();
        mic.Before = _ =>
        {
            if (mic.NowMs == at)
                stop.Cancel();
        };
        Assert.AreEqual(new SendResult(1, "CANCELED", sent), mic.Sender.Send(0, token: stop.Token));
        Assert.AreEqual((long)at, mic.NowMs);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    public void CancellationClosesWithoutDrainingAndNextSendStartsFresh()
    {
        using var stop = new CancellationTokenSource();
        mic.Before = cmd =>
        {
            if (cmd == FakeMic.Write)
                stop.Cancel();
        };
        var next = new FakeMic();
        var sender = new MicSender(() => mic.Closed ? next : mic, next);
        Assert.AreEqual(new SendResult(1, "CANCELED", 4800), sender.Send(0, token: stop.Token));
        Assert.AreEqual(0L, next.NowMs);
        Assert.IsTrue(mic.Closed);
        Assert.AreEqual(new SendResult(3, "CANCELED"), sender.Send(token: stop.Token));
        Assert.IsFalse(next.Closed);
        Assert.AreEqual(new SendResult(0, null, 144000), sender.Send(0));
        CollectionAssert.AreEqual(TestToneGenerator.Generate(), next.Received);
    }
}
