using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.M2.Acceptance.Tests;

[TestClass]
public sealed class PipelineTests
{
    private static readonly float[] A = Tone(500);
    private static readonly float[] B = Tone(700);
    private static readonly float[] C = Tone(1100);
    private static readonly float[] Silence = new float[MixFormat.BlockFrames];
    private static readonly Route On = new(true, 1, false);

    private static float[] Tone(int hz) => Enumerable.Range(0, MixFormat.BlockFrames)
        .Select(i => (float)(0.125 * Math.Sin(2 * Math.PI * hz * i / MixFormat.SampleRate))).ToArray();

    private readonly Input first = new();
    private readonly Input second = new();
    private readonly AudioQueue left = new();
    private readonly AudioQueue right = new();
    private readonly MixEngine engine;
    private Clock clock = null!;
    private readonly SourceId a, b;
    private readonly OutputId x, y;

    public PipelineTests()
    {
        engine = new MixEngine(() => clock = new Clock());
        a = engine.AddSource(first.Capture.Queue);
        b = engine.AddSource(second.Capture.Queue);
        x = engine.AddOutput(left);
        y = engine.AddOutput(right);
        engine.Start();
        clock.AwaitIdle();
    }

    [TestCleanup]
    public void Cleanup()
    {
        engine.Dispose();
        first.Dispose();
        second.Dispose();
    }

    private static void Expect(AudioQueue output, float[] expected)
    {
        var block = new float[MixFormat.BlockFrames];
        Array.Fill(block, float.NaN);
        output.Read(block);
        CollectionAssert.AreEqual(expected, block);
    }

    private void Tick(float[]? input)
    {
        if (input != null) first.Send(input);
        second.Send(B);
        clock.Step();
    }

    private void Prime()
    {
        engine.SetRoute(a, x, On);
        engine.SetRoute(b, y, On);
        // 入出力の待ち行列とミキサーに各1ブロック残す。
        for (int i = 0; i < 5; i++)
        {
            Tick(A);
            Expect(left, i < 3 ? Silence : A);
            Expect(right, i < 3 ? Silence : B);
        }
    }

    [TestMethod]
    public void SelectedMix()
    {
        engine.SetRoute(a, x, On);
        engine.SetRoute(b, x, On);
        engine.SetRoute(b, y, On);
        var sum = A.Zip(B, (u, v) => u + v).ToArray();
        for (int i = 0; i < 8; i++)
        {
            Tick(A);
            Expect(left, i < 3 ? Silence : sum);
            Expect(right, i < 3 ? Silence : B);
        }
    }

    [TestMethod]
    public void Unselected()
    {
        for (int i = 0; i < 8; i++)
        {
            Tick(A);
            Expect(left, Silence);
            Expect(right, Silence);
        }
        Assert.AreEqual(480, left.Stats.QueuedFrames);
        Assert.AreEqual(480, right.Stats.QueuedFrames);
    }

    [TestMethod]
    public void LostAndRestarted()
    {
        Prime();
        first.Lose();
        for (int i = 0; i < 5; i++)
        {
            Tick(null);
            Expect(left, i < 2 ? A : Silence);
            Expect(right, B);
        }
        first.StartCapture();
        for (int i = 0; i < 6; i++)
        {
            Tick(C);
            Expect(left, i < 3 ? Silence : C);
            Expect(right, B);
        }
    }

    [TestMethod]
    public void StalledReader()
    {
        Prime();
        for (int i = 0; i < 100; i++)
        {
            Tick(A);
            Expect(right, B);
        }
        Assert.IsGreaterThan(0L, left.Stats.DroppedFrames);
        // 再開前に取得と合成を新しい音へ進め、出力にだけ古い音を残す。
        for (int i = 0; i < 3; i++)
        {
            Tick(C);
            Expect(right, B);
        }
        left.Flush();
        for (int i = 0; i < 5; i++)
        {
            Tick(C);
            Expect(left, i == 0 ? Silence : C);
            Expect(right, B);
        }
    }

    [TestMethod]
    public void ReplacedSlots()
    {
        Prime();
        engine.RemoveSource(a);
        var replacement = engine.AddSource(first.Capture.Queue);
        engine.RemoveOutput(y);
        var output = engine.AddOutput(right);
        Assert.AreEqual(a.Slot, replacement.Slot);
        Assert.AreEqual(y.Slot, output.Slot);
        for (int i = 0; i < 6; i++)
        {
            Tick(C);
            Expect(left, i < 2 ? A : Silence);
            Expect(right, Silence);
        }
        engine.SetRoute(replacement, output, On);
        for (int i = 0; i < 4; i++) Tick(C);
        Expect(right, Silence);
        Expect(right, Silence);
        Expect(right, C.Select((sample, n) => sample * ((n + 1) / 480f)).ToArray());
        Expect(right, C);
    }

    [TestMethod]
    public async Task OverlappingRestart()
    {
        Prime();
        Tick(A);
        using var stopping = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        clock.OnStop = () =>
        {
            stopping.Set();
            resume.Wait(5000);
        };
        var stop = Task.Run(engine.Stop);
        using var starting = new ManualResetEventSlim();
        Task start;
        try
        {
            Assert.IsTrue(stopping.Wait(5000));
            Expect(left, Silence);
            Expect(right, Silence);
            for (int i = 0; i < 5; i++) first.Send(B);
            start = Task.Run(() =>
            {
                starting.Set();
                engine.Start();
            });
            Assert.IsTrue(starting.Wait(5000));
        }
        finally
        {
            resume.Set();
        }
        await Task.WhenAll(stop, start);
        clock.AwaitIdle();
        for (int i = 0; i < 6; i++)
        {
            Tick(C);
            Expect(left, i < 3 ? Silence : C);
            Expect(right, i < 3 ? Silence : B);
        }
    }

    [TestMethod]
    public void SteadyStateAllocation()
    {
        Prime();
        long capture = first.Allocated, mix = clock.Allocated;
        for (int i = 0; i < 1000; i++)
        {
            Tick(A);
            Expect(left, A);
            Expect(right, B);
        }
        Assert.AreEqual(0L, first.Allocated - capture);
        Assert.AreEqual(0L, clock.Allocated - mix);
    }

    [TestMethod]
    public void DelayBoundary()
    {
        Prime();
        long before = engine.Status.Blocks;
        first.Send(A);
        clock.Step(29); // 19 ms遅れ。2回目は9 ms遅れ。
        Assert.AreEqual(new EngineStatus(EngineState.Running, 0, before + 2, 0, 9, 19), engine.Status);
        for (int i = 0; i < 3; i++) Expect(left, A);
        first.Send(B);
        first.Send(B);
        clock.Step(21); // 次の予定まで1 ms、そこから20 ms遅れ。
        Assert.AreEqual(new EngineStatus(EngineState.Running, 0, before + 3, 2, 20, 20), engine.Status);
        Expect(left, Silence);
        for (int i = 0; i < 5; i++)
        {
            Tick(C);
            Expect(left, i < 2 ? Silence : C);
        }
        Assert.AreEqual(20d, engine.Status.MaxDelayMs);
        Assert.AreEqual(0d, engine.Status.LastDelayMs);
    }
}
