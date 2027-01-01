namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class MeterTests
{
    [TestMethod]
    [DataRow(.00099f, "無音")]
    [DataRow(.001f, "−60 dB")]
    [DataRow(.9549926f, "0 dB")]
    [DataRow(1f, "0 dB")]
    [DataRow(2f, "0 dB")]
    [DataRow(float.NaN, "無音")]
    [DataRow(float.PositiveInfinity, "無音")]
    [DataRow(float.NegativeInfinity, "無音")]
    public void FirstReading(float level, string text)
    {
        using var b = new Bench();
        b.Table();
        Assert.IsTrue(b.S.AutoReduce);
        b.Start();
        for (int i = 0; i < 4; i++) b.Tick(level);
        b.Ui.Poll();
        Assert.AreEqual(text, b.S.Sources[0].Meter.DisplayDb);
        Assert.AreEqual("無音", b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.DisplayDb);
        b.Ui.StopAll();
        b.Idle();
        Assert.IsTrue(b.S.Sources.All(s => s.Meter.DisplayDb == ""));
        Assert.IsTrue(b.S.Destinations.All(s => s.Meter.DisplayDb == ""));
    }

    [TestMethod]
    public void SlidingPeak()
    {
        var meter = new MeterTracker();
        void Check(long ms, float peak, float bar, string text)
        {
            meter.UpdateSource(peak, ms, 1000);
            Assert.AreEqual(bar, meter.Snapshot.BarDb, .002f);
            Assert.AreEqual(text, meter.Snapshot.DisplayDb);
        }
        Check(0, .1f, -20, "−20 dB");
        Check(100, 1, 0, "−20 dB");
        Check(499, 0, -7.98f, "−20 dB");
        Check(500, 0, -8, "0 dB");
        Check(1100, 0, -20, "0 dB");
        Check(1600, 0, -30, "無音");
        Check(2100, .1f, -20, "−20 dB");
        Check(3200, .001f, -42, "−60 dB");
        meter.Reset();
        Check(3201, 0, -60, "無音");
    }

    [TestMethod]
    public void ClippingWindow()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Ui.SetAutoReduce(false);
        b.Start();
        for (int i = 0; i < 5; i++) b.Tick(2);
        b.Ui.Poll();
        var m = b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter;
        Assert.IsFalse(m.IsAutoReducing);
        Assert.IsTrue(m.IsClipping);
        Assert.AreEqual("0 dB", m.DisplayDb);
        b.Now = 900;
        b.Tick(2);
        b.Ui.Poll();
        b.Now = 2899;
        b.Ui.Poll();
        Assert.IsTrue(b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.IsClipping);
        b.Now = 2900;
        b.Ui.Poll();
        Assert.IsFalse(b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.IsClipping);
        Assert.AreEqual("無音", b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.DisplayDb);
        b.Ui.StopSend();
        b.Idle();
        b.Ui.Poll();
        Assert.AreEqual("", b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.DisplayDb);
        b.Ui.StartSend();
        b.Idle();
        b.Ui.Poll();
        Assert.AreEqual("無音", b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.DisplayDb);
    }

    [TestMethod]
    public void PeakReadAndReregister()
    {
        var clock = new BlockTimer();
        using var engine = new MixEngine(() => clock);
        var input = new Port("signal", true, null);
        input.Start();
        var source = engine.AddSource(input.Queue);
        var output = engine.AddOutput(new AudioQueue());
        engine.SetRoute(source, output, new(true, .5f, false));
        engine.Start();
        clock.Ready();
        for (int i = 0; i < 5; i++)
        {
            input.Feed(-.5f);
            clock.Tick();
        }
        Assert.AreEqual(.5f, engine.TakeSourcePeak(source));
        Assert.AreEqual(.25f, engine.TakeOutputPeak(output));
        Assert.AreEqual(0f, engine.TakeSourcePeak(source));
        Assert.AreEqual(0f, engine.TakeOutputPeak(output));
        input.Feed(-.5f);
        clock.Tick();
        engine.RemoveSource(source);
        engine.RemoveOutput(output);
        var newSource = engine.AddSource(new AudioQueue());
        var newOutput = engine.AddOutput(new AudioQueue());
        Assert.AreEqual(0f, engine.TakeSourcePeak(newSource));
        Assert.AreEqual(0f, engine.TakeOutputPeak(newOutput));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeSourcePeak(source));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeOutputPeak(output));
    }

    [TestMethod]
    public async Task RemoveDuringPoll()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start();
        b.Expect("v1", .25f);
        var gate = b["m1"].Reading;
        gate.Arm();
        var poll = Task.Run(b.Ui.Poll);
        gate.Wait();
        b.Ui.RemoveSource(b.A);
        b.Ui.RemoveDestination(b.V);
        b.Idle();
        gate.Release();
        await poll.WaitAsync(Watchdog);
        Assert.HasCount(1, b.S.Sources);
        Assert.HasCount(1, b.S.Destinations);
        Assert.AreEqual("−18 dB", b.S.Sources[0].Meter.DisplayDb);
        Assert.AreEqual("無音", b.S.Destinations.Single().Meter.DisplayDb);
    }

    [TestMethod]
    public async Task PreviewMetersMutedRowsZeroOutputsNoListeningPermissionErrorsStalePollAndCleanSwitch()
    {
        using var r = new RecoveryRig();
        var app = Call(1);
        var addMic = r.Ui.AddMicrophoneSource(Mic(1));
        Ok(addMic);
        int micId = addMic.ExistingId!.Value;
        var addApp = r.Ui.AddAppSource(app);
        Ok(addApp);
        int appId = addApp.ExistingId!.Value;
        var addVmic = r.Ui.AddDestination(Virtual(1));
        Ok(addVmic);
        int vmicId = addVmic.ExistingId!.Value;
        var addEar = r.Ui.AddDestination(Ear(1));
        Ok(addEar);
        int earId = addEar.ExistingId!.Value;

        // Unmute all cells and row/col initially to verify Preview STILL creates 0 outputs!
        foreach (var s in r.S.Sources)
            foreach (var d in r.S.Destinations)
                r.Ui.SetCellMute(s.Id, d.Id, false);
        r.Ui.SetAutoReduce(false);

        // Stopped rows show 未取得 with empty DisplayDb.
        Assert.AreEqual("未取得", r.S.Sources[0].StatusText);
        Assert.AreEqual("", r.S.Sources[0].Meter.DisplayDb);

        // Start Preview -> 0 outputs, 0 recordings, listening rejected with exact guidance.
        r.Start(AppMode.Preview);
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
        Assert.AreEqual(0, r.Registrations);
        var rec = new Probe(r, "rec", false, 1);
        r.Ui.StartRecording(rec);
        rec.Record(.25f);
        Assert.AreEqual(0, rec.Starts, "StartRecording must be rejected in Preview.");
        Assert.AreEqual(0, rec.Begins);
        CollectionAssert.AreEqual(new[] { 0, 0, 0 }, rec.Accepted);
        var listenCell = r.Ui.ToggleListenCell(micId, vmicId);
        Assert.IsFalse(listenCell.Succeeded);
        Assert.AreEqual("聴くには［モニター出力で確認］を押してください", listenCell.Message);
        var listenDest = r.Ui.ToggleListenDestination(vmicId);
        Assert.IsFalse(listenDest.Succeeded);
        Assert.AreEqual("聴くには［モニター出力で確認］を押してください", listenDest.Message);
        Assert.IsTrue(r.S.Destinations.All(d => d.Meter == MeterSnapshot.Empty));

        // Mute rows/cells -> source meters STILL show -12 dB (+0.25) and -18 dB (-0.125)!
        r.Ui.SetRowMute(micId, true);
        r.Ui.SetRowMute(appId, true);
        for (int i = 0; i < 4; i++)
        {
            r["m1"].Feed(.25f);
            r[app.Key.ToString()].Feed(-.125f);
            r.Timer.Step.Tick();
        }
        r.Ui.Poll();
        Assert.AreEqual("−12 dB", r.S.Sources.Single(s => s.Id == micId).Meter.DisplayDb);
        Assert.AreEqual("−18 dB", r.S.Sources.Single(s => s.Id == appId).Meter.DisplayDb);
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));

        // Delayed stale Poll across StopAll must NOT revive old peak!
        var pollGate = r.Hold("status:m1");
        var stalePoll = RecoveryRig.Run(r.Ui.Poll);
        pollGate.Wait();
        r.Ui.StopAll();
        r.Idle();
        pollGate.Release();
        await stalePoll.WaitAsync(Watchdog);
        Assert.AreEqual(MeterSnapshot.Empty, r.S.Sources.Single(s => s.Id == micId).Meter);

        // Permission denied (E_ACCESSDENIED = 0x80070005): Microphone vs App message distinction!
        r.Start(AppMode.Preview);
        r["m1"].CustomErrorCode = unchecked((int)0x80070005);
        r["m1"].State = CaptureState.Failed;
        r[app.Key.ToString()].CustomErrorCode = unchecked((int)0x80070005);
        r[app.Key.ToString()].State = CaptureState.Failed;
        r.Ui.Poll();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual("マイクの使用許可を確認してから選び直してください", r.S.Sources.Single(s => s.Id == micId).StatusText);
        Assert.AreEqual("アプリの音を取得できません。選び直してください", r.S.Sources.Single(s => s.Id == appId).StatusText);
        Assert.AreEqual("", r.S.Sources.Single(s => s.Id == micId).Meter.DisplayDb);
        Assert.AreEqual("", r.S.Sources.Single(s => s.Id == appId).Meter.DisplayDb);

        // Reselect both, unmute, start Preview with +0.25, then switch to Sending and feed ONLY +0.0625!
        Ok(r.Ui.ReselectSourceToMicrophone(micId, Mic(1)));
        Ok(r.Ui.ReselectSourceToApp(appId, app));
        r.Ui.SetRowMute(micId, false);
        r.Ui.SetRowMute(appId, false);
        r.Ui.SetCellMute(appId, vmicId, true);
        r.Ui.SetCellMute(appId, earId, true);
        r.Start(AppMode.Preview);
        for (int i = 0; i < 4; i++)
        {
            r["m1"].Feed(.25f);
            r.Timer.Step.Tick();
        }
        r.Ui.Poll();
        Assert.AreEqual("−12 dB", r.S.Sources.Single(s => s.Id == micId).Meter.DisplayDb);

        // Switch Preview -> Sending: old preview audio (+0.25) must NEVER reach outputs; only new +0.0625 arrives!
        r.Ui.StartSend();
        r.Idle();
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        r.Timer.Step.Ready();
        var vmicSamples = new List<float[]>();
        var earSamples = new List<float[]>();
        for (int i = 0; i < 6; i++)
        {
            r["m1"].Feed(.0625f);
            r.Timer.Step.Tick();
            vmicSamples.Add(r["v1"].Read());
            earSamples.Add(r["e1"].Read());
        }
        // Verify ZERO samples of old +0.25 anywhere and exact match against a fresh control with 0.0625!
        foreach (var blk in vmicSamples.Concat(earSamples))
            Assert.IsTrue(blk.All(x => MathF.Abs(x) <= .0625f + 1e-6f), "Old preview audio leaked into switched output!");
        Level(vmicSamples[^1], .0625f);
        Level(earSamples[^1], .0625f);

        // Engine failure during Preview -> Error, ReturnToStoppedFromError -> Stopped (no auto-start).
        r.Ui.StopAll();
        r.Idle();
        r.Start(AppMode.Preview);
        r.Timer.Step.Fail();
        RecoveryRig.Until(() => r.S.Mode == AppMode.Error && r.S.CanReturnToStopped);
        int createsBeforeRecover = r.Creates("m1");
        r.Ui.ReturnToStoppedFromError();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(createsBeforeRecover, r.Creates("m1"));
    }

    [TestMethod]
    [DataRow(AppMode.Checking)]
    [DataRow(AppMode.Sending)]
    public void PreviewSwitchToCheckingOrSendingMatchesControlBitExactly(AppMode target)
    {
        static void SetupRig(RecoveryRig rig)
        {
            var addMic = rig.Ui.AddMicrophoneSource(Mic(1));
            Ok(addMic);
            int micId = addMic.ExistingId!.Value;
            var addVmic = rig.Ui.AddDestination(Virtual(1));
            Ok(addVmic);
            int vmicId = addVmic.ExistingId!.Value;
            var addEar = rig.Ui.AddDestination(Ear(1));
            Ok(addEar);
            int earId = addEar.ExistingId!.Value;
            rig.Ui.SetAutoReduce(false);
            rig.Ui.SetCellMute(micId, vmicId, false);
            rig.Ui.SetCellMute(micId, earId, false);
            rig.Idle();
        }

        // Switched rig: Preview with +0.25 -> switch to target (Checking or Sending) -> feed ONLY +0.0625.
        using var switched = new RecoveryRig();
        SetupRig(switched);
        switched.Start(AppMode.Preview);
        for (int i = 0; i < 4; i++)
        {
            switched["m1"].Feed(.25f);
            switched.Timer.Step.Tick();
        }
        switched.Ui.Poll();
        Assert.AreEqual("−12 dB", switched.S.Sources[0].Meter.DisplayDb);

        if (target == AppMode.Checking) switched.Ui.StartCheck();
        else switched.Ui.StartSend();
        switched.Idle();
        Assert.AreEqual(target, switched.S.Mode);
        Assert.AreEqual(1, switched.Creates("e1"));
        Assert.AreEqual(target == AppMode.Sending ? 1 : 0, switched.Creates("v1"));
        switched.Timer.Step.Ready();

        // Control rig: started directly in target with NO prior preview audio, fed identical +0.0625.
        using var control = new RecoveryRig();
        SetupRig(control);
        control.Start(target);

        for (int i = 0; i < 6; i++)
        {
            switched["m1"].Feed(.0625f);
            switched.Timer.Step.Tick();
            control["m1"].Feed(.0625f);
            control.Timer.Step.Tick();

            float[] swEar = switched["e1"].Read();
            float[] ctEar = control["e1"].Read();
            CollectionAssert.AreEqual(ctEar, swEar, $"Ear block {i} must match control bit-for-bit with 0 leaked preview samples.");

            if (target == AppMode.Sending)
            {
                float[] swVmic = switched["v1"].Read();
                float[] ctVmic = control["v1"].Read();
                CollectionAssert.AreEqual(ctVmic, swVmic, $"VirtualMic block {i} must match control bit-for-bit with 0 leaked preview samples.");
            }
        }
    }
}
