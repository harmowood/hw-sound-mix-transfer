using HwSoundMix.Capture;
using static HwSoundMix.M2.Acceptance.Tests.SignalChecks;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.M2.Acceptance.Tests;

[TestClass]
public sealed class CaptureAcceptanceTests
{
    [TestMethod]
    public void RoutingDoesNotStartCapture()
    {
        using var idle = new Input(start: false);
        using var active = new Input();
        var clock = new Clock();
        using var engine = new MixEngine(() => clock);
        var output = new AudioQueue();
        var destination = engine.AddOutput(output);
        engine.SetRoute(engine.AddSource(idle.Capture.Queue), destination, new Route(true, 1, false));
        engine.AddSource(active.Capture.Queue);
        engine.Start();
        clock.AwaitIdle();
        for (int i = 0; i < 6; i++)
        {
            active.Send(B);
            clock.Step();
            Expect(output, Silence);
        }
        Assert.AreEqual(default(CaptureStatus), idle.Capture.Status);
        Assert.AreEqual(0, idle.FactoryCalls);
        Assert.AreEqual(0, idle.Opens);
        Assert.AreEqual(2880L, active.Capture.Status.CapturedFrames);
    }

    [TestMethod]
    public void SeparateStreams()
    {
        using var one = new Input();
        using var two = new Input();
        // 両方を開いたまま、片方だけ先に読み、キューの独立性も確認する。
        for (int i = 0; i < 4; i++)
        {
            one.Send(A);
            two.Send(B);
        }
        for (int i = 0; i < 4; i++) Expect(two.Capture.Queue, B);
        Assert.AreEqual(1920, one.Capture.Queue.Stats.QueuedFrames);
        for (int i = 0; i < 4; i++) Expect(one.Capture.Queue, A);
    }

    [TestMethod]
    [DataRow(0, CaptureState.Lost, DisplayName = "AppExited")]
    [DataRow(unchecked((int)0x88890004), CaptureState.Lost, DisplayName = "MicrophoneRemoved")]
    [DataRow(unchecked((int)0x80004005), CaptureState.Failed, DisplayName = "OsFailure")]
    public void IsolatedFailure(int hr, CaptureState state)
    {
        using var target = new Input();
        using var other = new Input();
        var clock = new Clock();
        using var engine = new MixEngine(() => clock);
        var output = new AudioQueue();
        var destination = engine.AddOutput(output);
        engine.SetRoute(engine.AddSource(other.Capture.Queue), destination, new Route(true, 1, false));
        engine.Start();
        clock.AwaitIdle();
        target.Send(A);
        target.Send(A);
        if (hr == 0) target.Lose();
        else target.FailWait(hr);

        Assert.AreEqual(1, target.Closes, "Stop を待たずに閉じる");

        // 失われた取得に対して Start は呼ばない。別の取得だけを進める。
        var terminal = new CaptureStatus(state, hr, 960, 0);
        for (int i = 0; i < 10; i++)
        {
            other.Send(B);
            clock.Step();
            Expect(output, i < 3 ? Silence : B);
            Assert.AreEqual(terminal, target.Capture.Status);
            Expect(target.Capture.Queue, Silence);
        }
        target.Capture.Stop();
        Assert.AreEqual(terminal, target.Capture.Status);
        Assert.AreEqual(1, target.FactoryCalls);
        Assert.AreEqual(1, target.Opens);
        Assert.AreEqual(1, target.Closes);
        Assert.AreEqual(new CaptureStatus(CaptureState.Running, 0, 4800, 0), other.Capture.Status);
        Assert.AreEqual(1, other.Opens);
        Assert.AreEqual(0, other.Closes);
    }

    [TestMethod]
    public async Task RestartDuringClose()
    {
        using var closing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var requested = new ManualResetEventSlim();
        using var input = new Input();
        input.Send(A);
        input.Send(A);
        input.OnClose = () =>
        {
            closing.Set();
            release.Wait(5000);
        };
        var stop = Task.Run(input.Capture.Stop);
        Task restart;
        try
        {
            Assert.IsTrue(closing.Wait(5000));
            Expect(input.Capture.Queue, Silence);
            restart = Task.Run(() =>
            {
                requested.Set();
                input.StartCapture();
            });
            Assert.IsTrue(requested.Wait(5000));
            Assert.AreEqual(1, input.Opens);
        }
        finally
        {
            release.Set();
        }
        await Task.WhenAll(stop, restart);
        Assert.AreEqual(2, input.Opens);
        Assert.AreEqual(1, input.Closes);
        Assert.AreEqual(new CaptureStatus(CaptureState.Running, 0, 0, 0), input.Capture.Status);
        input.Send(B);
        Expect(input.Capture.Queue, Silence);
        input.Send(B);
        Expect(input.Capture.Queue, B);
        Expect(input.Capture.Queue, B);
    }
}
