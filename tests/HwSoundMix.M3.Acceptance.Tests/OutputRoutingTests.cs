namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class OutputRoutingTests
{
    [TestMethod]
    public void Cond03_FourTones()
    {
        var full = Mix(true);
        var control = Mix(false);
        CollectionAssert.AreEqual(control.Ear, full.Ear);
        CollectionAssert.AreEqual(control.Mic, full.Mic);
    }

    private static (float[] Ear, short[] Mic) Mix(bool fourth)
    {
        using var r = new RecoveryRig();
        for (int i = 1; i <= 4; i++) Ok(r.Ui.AddMicrophoneSource(Mic(i)));
        Ok(r.Ui.AddDestination(Virtual(1)));
        Ok(r.Ui.AddDestination(Ear(1)));
        r.Ui.SetAutoReduce(false);
        Assert.IsFalse(r.Ui.ReselectDestination(r.E, Virtual(2)).Succeeded);
        Assert.IsFalse(r.Ui.AddDestination(Virtual(1) with { Id = "V1" }).Succeeded);
        r.Start(AppMode.Checking);
        var ear = new List<float>();
        var mic = new List<short>();
        int[] hz = [500, 700, 1100, 1700];
        var tones = hz.Select(f => Enumerable.Range(0, 960)
            .Select(i => f == 1700 && !fourth ? 0f : .125f * MathF.Sin(MathF.Tau * f * (i % 480) / 48000)).ToArray()).ToArray();
        int c = r.S.Sources[2].Id;
        void Phase(int listen, int send, bool initial = false)
        {
            r.Idle();
            for (int tick = 0; tick < 8; tick++)
            {
                for (int i = 0; i < 4; i++)
                {
                    var q = r[$"m{i + 1}"].Queue;
                    q.Write(q.Position.Session, tones[i].AsSpan(0, 960 - q.Stats.QueuedFrames));
                }
                r.Timer.Step.Tick();
                var left = r["e1"].Read();
                float[] right = r.S.Mode == AppMode.Sending ? r["v1"].Read() : new float[480];
                var pcm = new short[480];
                SampleConverter.ToInt16(right, pcm);
                mic.AddRange(pcm);
                ear.AddRange(left);
                if (!initial && tick < 6) continue;
                for (int i = 0; i < 480; i++)
                {
                    float expected = listen == 0 ? 0 : tones[listen - 1][i];
                    float sent = send == 0 ? 0 : tones[send - 1][i];
                    Assert.AreEqual(expected, left[i], 1e-5f);
                    Assert.AreEqual(sent, right[i], 1e-5f);
                }
            }
        }
        Phase(0, 0, true);
        Assert.AreEqual(0, r.Creates("v1"));
        r.Ui.StartSend();
        Phase(0, 0, true);
        r.Ui.SetCellMute(r.A, r.E, false);
        r.Ui.SetCellMute(r.B, r.V, false);
        Phase(1, 2);
        Ok(r.Ui.ToggleListenCell(c, r.V));
        Phase(3, 2);
        r.Ui.SetColumnMute(r.E, true);
        Phase(0, 2);
        r.Ui.SetColumnMute(r.E, false);
        Ok(r.Ui.ToggleListenCell(c, r.V));
        r.Ui.SetRowMute(r.B, true);
        Phase(1, 0);
        r.Ui.SetRowMute(r.B, false);
        r.Ui.SetCellMute(r.A, r.E, true);
        Phase(0, 2);
        r.Ui.SetCellMute(r.A, r.E, false);
        Ok(r.Ui.ReselectDestination(r.V, Virtual(1)));
        Phase(1, 0);
        r.Ui.StopSend();
        Phase(1, 0);
        return (ear.ToArray(), mic.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Cond08_OldPrefixCannotCrossBoundary(bool skip)
    {
        CollectionAssert.AreEqual(RunBoundary(skip, 0), RunBoundary(skip, -.5f));
    }

    private static float[] RunBoundary(bool skip, float old)
    {
        var timer = new BlockTimer();
        using var engine = new MixEngine(() => timer);
        var input = new AudioQueue();
        var output = new AudioQueue();
        int session = input.Start();
        var source = engine.AddSource(input);
        engine.AddSource(new AudioQueue());
        var flag = new OutputStartFlag();
        var id = engine.AddOutput(output, flag);
        engine.SetRoute(source, id, new Route(true, 1, false));
        engine.Start();
        timer.Ready();
        for (int i = 0; i < 4; i++) timer.Tick();
        Assert.AreEqual(0L, output.Position.WritePosition);
        Assert.AreEqual(0f, engine.TakeOutputPeak(id));
        Assert.AreEqual(new OutputStats(1, 0), engine.GetStats(id));
        input.Write(session, Enumerable.Repeat(old, 719).ToArray());
        if (skip) timer.DelayMs = 30;
        Assert.IsTrue(flag.Signal());
        timer.Tick();
        Assert.IsTrue(flag.IsAdopted);
        Assert.AreEqual(skip, engine.Status.SkippedBlocks > 0);
        var result = new List<float>();
        for (int i = 0; i < 8; i++)
        {
            input.Write(session, Enumerable.Repeat(.25f, 480).ToArray());
            timer.Tick();
            var block = new float[480];
            output.Read(block);
            result.AddRange(block);
        }
        Assert.IsTrue(result.Any(x => x == .25f));
        engine.Stop();
        var position = output.Position;
        output.Flush();
        Assert.AreEqual(position, output.Position);
        Assert.IsTrue(flag.IsExpired);
        Assert.IsFalse(flag.Signal());
        timer = new BlockTimer();
        engine.Start();
        timer.Ready();
        timer.Tick();
        Assert.AreEqual(0L, output.Position.WritePosition);
        engine.Stop();
        return result.ToArray();
    }
}
