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
        mic.Limit = 701;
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
    public void CaptureObservedByLastPollWinsOverTimeout()
    {
        mic.StepMs = 16;
        mic.Capturing = false;
        mic.Before = _ => mic.Capturing = mic.NowMs >= 1000;
        Assert.AreEqual(new SendResult(0, null, 144000), mic.Sender.Send(delay: 0, wait: 1));
        Assert.AreEqual(1008L, mic.FirstWriteMs);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void LastDrainPollChecksCompletionBeforeTimeout(bool completed)
    {
        mic.Before = cmd =>
        {
            if (cmd == FakeMic.Write && mic.Received.Count == 143520)
            {
                mic.StepMs = 16;
                mic.Rate = 0;
            }
            if (completed && mic.NowMs >= 3900)
            {
                mic.Queued = 0;
                mic.Consumed = 144000;
            }
        };
        var result = mic.Sender.Send(delay: 0);
        Assert.AreEqual(3908L, mic.NowMs);
        Assert.AreEqual(completed ? new SendResult(0, null, 144000) : new SendResult(1, "DRAIN_TIMEOUT", 144000), result);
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
    [DataRow(true)]
    [DataRow(false)]
    public void CountersAreCheckedWhileWaitingForCaptureAndDuringDelay(bool capturing)
    {
        mic.Capturing = capturing;
        mic.Before = _ =>
        {
            if (mic.NowMs == 10)
                mic.Overrun = 2;
            if (mic.NowMs == 20)
                mic.Overrun = 1;
        };
        Assert.AreEqual(new SendResult(1, "PROTOCOL"), mic.Sender.Send());
        Assert.AreEqual(20L, mic.NowMs);
        Assert.AreEqual(0, mic.Writes);
    }

    [TestMethod]
    [DataRow(32)]
    [DataRow(40)]
    [DataRow(48)]
    public void CountersCannotDecreaseDuringSending(int offset)
    {
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Write && mic.Writes == 1)
                data[offset] = 1;
            return 56;
        };
        mic.Rate = 0;
        Assert.AreEqual(new SendResult(1, "PROTOCOL", 4800), mic.Sender.Send(0));
        Assert.AreEqual(10L, mic.NowMs);
    }

    [TestMethod]
    public void DrainChecksSilenceAgainstPreviousReplyEvenAboveBaseline()
    {
        mic.Before = _ =>
        {
            if (mic.NowMs == 2910)
                mic.Silence = 20;
            if (mic.NowMs == 2920)
                mic.Silence = 19;
        };
        Assert.AreEqual(new SendResult(1, "PROTOCOL", 144000), mic.Sender.Send(0));
        Assert.AreEqual(2920L, mic.NowMs);
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(10, 4800)]
    [DataRow(2910, 144000)]
    public void ConsumptionCannotExceedAcceptedTotal(int at, int sent)
    {
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd != FakeMic.Connect && mic.NowMs == at)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data[32..], (ulong)mic.Received.Count + 1);
            return 56;
        };
        Assert.AreEqual(new SendResult(1, "PROTOCOL", sent), mic.Sender.Send(delay: 0));
        Assert.AreEqual((long)at, mic.NowMs);
    }

    [TestMethod]
    [DataRow(true, true, true, true, "PROTOCOL")]
    [DataRow(false, true, true, true, "INTERRUPTED")]
    [DataRow(false, false, true, true, "UNDERRUN")]
    [DataRow(false, false, false, true, "OVERRUN")]
    [DataRow(false, false, false, false, "STALLED")]
    public void FailuresOnSameReplyRespectPriority(bool invalid, bool stopped, bool silence, bool overrun, string error)
    {
        mic.Rate = 0;
        mic.Before = _ =>
        {
            if (mic.NowMs == 1000)
            {
                if (invalid) mic.Consumed = 4801;
                if (stopped) mic.Capturing = false;
                if (silence) mic.Silence++;
                if (overrun) mic.Overrun++;
            }
        };
        Assert.AreEqual(error, mic.Sender.Send(delay: 0).Error);
        Assert.AreEqual(1000L, mic.NowMs);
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
                else
                    mic.Consumed = 144000;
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
                if (restart)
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
        var sender = new MicSender(MicPort.Mic1, () => mic.Closed ? next : mic, next);
        Assert.AreEqual(new SendResult(1, "CANCELED", 4800), sender.Send(0, token: stop.Token));
        Assert.AreEqual(0L, next.NowMs);
        Assert.IsTrue(mic.Closed);
        Assert.AreEqual(new SendResult(3, "CANCELED"), sender.Send(token: stop.Token));
        Assert.IsFalse(next.Closed);
        Assert.AreEqual(new SendResult(0, null, 144000), sender.Send(0));
        CollectionAssert.AreEqual(TestToneGenerator.Generate(), next.Received);
    }
}
