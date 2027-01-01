using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class AppCoreListeningMeterAndConcurrencyTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void C17_ListeningCellAndDestinationSwitchAtomicallyMatchReferenceAndKeepOtherOutputsBitIdentical()
    {
        // Verify BOTH startup orderings (block 0 before output registration vs block 0 after output registration)
        // produce bit-identical virtual mic outputs and match the reference engine!
        float[] vmicBeforeNoListen = RunListeningComparison(enableListening: false, forceBlock0AfterRegister: false, out _);
        float[] vmicAfterWithListen = RunListeningComparison(enableListening: true, forceBlock0AfterRegister: true, out ListeningCheckResult resAfter);
        float[] vmicBeforeWithListen = RunListeningComparison(enableListening: true, forceBlock0AfterRegister: false, out ListeningCheckResult resBefore);

        TestHarness.AssertBitEqual(vmicBeforeNoListen, vmicAfterWithListen);
        TestHarness.AssertBitEqual(vmicBeforeNoListen, vmicBeforeWithListen);

        foreach (ListeningCheckResult res in new[] { resBefore, resAfter })
        {
            Assert.AreEqual(1, res.SwitchPlanApplyDelta, "Listening switch must apply in exactly 1 EnginePlan.");
            TestHarness.AssertBitEqual(res.ExpectedEarAfterSwitch, res.ActualEarAfterSwitch);
            TestHarness.AssertAllZero(res.EarWhileEarColumnMuted);
        }
    }

    private sealed record ListeningCheckResult(
        int SwitchPlanApplyDelta,
        float[] ExpectedEarAfterSwitch,
        float[] ActualEarAfterSwitch,
        float[] EarWhileEarColumnMuted);

    private static float[] RunListeningComparison(
        bool enableListening,
        bool forceBlock0AfterRegister,
        out ListeningCheckResult result)
    {
        int planApplies = 0;
        using var outStartEntered = new ManualResetEventSlim();
        using var outStartRelease = new ManualResetEventSlim();
        using var tsEntered = new ManualResetEventSlim();
        using var tsRelease = new ManualResetEventSlim();

        using var h = new TestHarness(preConfigure: harness =>
        {
            if (forceBlock0AfterRegister)
            {
                harness.ConfigureTimer = t =>
                {
                    t.FirstGetTimestampEntered = tsEntered;
                    t.BlockInFirstGetTimestamp = tsRelease;
                };
            }
            else
            {
                harness.Outputs.Configure = o =>
                {
                    if (o.DeviceId == "vmic-1")
                    {
                        o.StartEntered = outStartEntered;
                        o.BlockInStart = outStartRelease;
                    }
                };
            }
        });
        h.OnEnginePlanApply = () => Interlocked.Increment(ref planApplies);

        int sA = h.Controller.AddMicrophoneSource(new Microphone("mic-a", "A")).ExistingId!.Value;
        int sB = h.Controller.AddMicrophoneSource(new Microphone("mic-b", "B")).ExistingId!.Value;
        int vmic = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int ear = h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "モニター出力", DestinationKind.Ear, false)).ExistingId!.Value;

        // Normal routing: vmic gets A (0.5), B is MUTED on vmic (0.8); ear gets A (0.3).
        h.Controller.SetCellVolume(sA, vmic, 50);
        h.Controller.SetCellMute(sA, vmic, false);
        h.Controller.SetCellVolume(sB, vmic, 80); // muted!
        h.Controller.SetCellVolume(sA, ear, 30);
        h.Controller.SetCellMute(sA, ear, false);

        h.Controller.StartSend();
        if (forceBlock0AfterRegister)
        {
            Assert.IsTrue(tsEntered.Wait(5_000));
            h.Controller.WaitForReconcileIdle();
            tsRelease.Set();
            h.CurrentTimer.WaitForWorkerWaiting(1);
        }
        else
        {
            Assert.IsTrue(outStartEntered.Wait(5_000));
            h.CurrentTimer.WaitForWorkerWaiting(1);
            outStartRelease.Set();
            h.Controller.WaitForReconcileIdle();
        }

        FakeCaptureHandle capA = h.Captures.LatestFor("mic:mic-a")!;
        FakeCaptureHandle capB = h.Captures.LatestFor("mic:mic-b")!;
        FakeOutputHandle outVmic = h.Outputs.LatestFor("vmic-1")!;
        FakeOutputHandle outEar = h.Outputs.LatestFor("ear-1")!;

        // Build parallel reference MixEngine for exact block-3+ ear comparison!
        var refTimer = new FakeEngineTimer();
        using var refEngine = new MixEngine(() => refTimer);
        var refQA = new AudioQueue();
        var refQB = new AudioQueue();
        int refSA = refQA.Start();
        int refSB = refQB.Start();
        var refQEar = new AudioQueue();
        SourceId refSrcA = refEngine.AddSource(refQA);
        SourceId refSrcB = refEngine.AddSource(refQB);
        OutputId refOutEar = refEngine.AddOutput(refQEar);
        refEngine.SetRoutes(refOutEar, [(refSrcA, new Route(true, 0.3f, false))]);
        refEngine.Start();
        refTimer.WaitForWorkerWaiting(1);

        // Settle both engines past initial plan application and fade-in on silence, then flush queues
        // so both startup orderings (block 0 before vs after output registration) begin in the exact same state.
        h.CurrentTimer.StepOneBlock();
        h.CurrentTimer.StepOneBlock();
        refTimer.StepOneBlock();
        refTimer.StepOneBlock();
        capA.Queue.Flush();
        capB.Queue.Flush();
        outVmic.Queue.Flush();
        outEar.Queue.Flush();
        refQA.Flush();
        refQB.Flush();
        refQEar.Flush();

        var vmicAll = new List<float>();
        var actualEarAfterSwitch = new List<float>();
        var expectedEarAfterSwitch = new List<float>();
        var earMutedCapture = new List<float>();
        var buf = new float[Block];
        var refBuf = new float[Block];

        // Prime 1 extra block so AudioQueue prebuffer aligns.
        float[] primeA = TestHarness.MakeSine(500, 0, 0.25f);
        float[] primeB = TestHarness.MakeSine(700, 0, 0.25f);
        capA.WriteAudio(primeA);
        capB.WriteAudio(primeB);
        refQA.Write(refSA, primeA);
        refQB.Write(refSB, primeB);

        int switchDelta = 0;

        for (int b = 0; b < 24; b++)
        {
            if (enableListening && b == 4)
            {
                // Listen to muted cell (sB, vmic) at 80%!
                int before = Volatile.Read(ref planApplies);
                Assert.IsTrue(h.Controller.ToggleListenCell(sB, vmic).Succeeded);
                h.Controller.WaitForReconcileIdle();
                refEngine.SetRoutes(refOutEar, [(refSrcB, new Route(true, 0.8f, false))]);
                switchDelta = Volatile.Read(ref planApplies);
                // Will compute delta after stepping block 4!
                switchDelta = -before;
            }
            else if (enableListening && b == 10)
            {
                // Adjust listened cell volume to 120% while listening!
                h.Controller.SetCellVolume(sB, vmic, 120);
                h.Controller.WaitForReconcileIdle();
                refEngine.SetRoutes(refOutEar, [(refSrcB, new Route(true, 1.2f, false))]);
            }
            else if (enableListening && b == 14)
            {
                // Switch to listening to destination vmic (A at 50%, B muted)!
                Assert.IsTrue(h.Controller.ToggleListenDestination(vmic).Succeeded);
                h.Controller.WaitForReconcileIdle();
                refEngine.SetRoutes(refOutEar, [(refSrcA, new Route(true, 0.5f, false))]);
            }
            else if (enableListening && b == 18)
            {
                // Mute Ear column header -> Ear must go silent!
                h.Controller.SetColumnMute(ear, true);
                h.Controller.WaitForReconcileIdle();
                refEngine.SetRoutes(refOutEar, ReadOnlySpan<(SourceId, Route)>.Empty);
            }

            float[] sigA = TestHarness.MakeSine(500, b + 1, 0.25f);
            float[] sigB = TestHarness.MakeSine(700, b + 1, 0.25f);
            capA.WriteAudio(sigA);
            capB.WriteAudio(sigB);
            refQA.Write(refSA, sigA);
            refQB.Write(refSB, sigB);

            h.CurrentTimer.StepOneBlock();
            refTimer.StepOneBlock();

            if (enableListening && b == 4)
                switchDelta = Volatile.Read(ref planApplies) + switchDelta;

            outVmic.Queue.Read(buf);
            vmicAll.AddRange(buf);

            outEar.Queue.Read(buf);
            refQEar.Read(refBuf);

            // Capture blocks 3+ after switch (blocks 7..9 and 12..13 and 17)
            if (enableListening && b is >= 7 and <= 17)
            {
                actualEarAfterSwitch.AddRange(buf);
                expectedEarAfterSwitch.AddRange(refBuf);
            }

            if (enableListening && b >= 22)
                earMutedCapture.AddRange(buf);
        }

        refEngine.Stop();
        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();

        result = new ListeningCheckResult(
            switchDelta,
            expectedEarAfterSwitch.ToArray(),
            actualEarAfterSwitch.ToArray(),
            earMutedCapture.ToArray());
        return vmicAll.ToArray();
    }

    [TestMethod]
    public void C18_ListeningStopsOnDeleteLossStopAllPresetLoadAndRejectsWhenStoppedOrNoEar()
    {
        using var h = new TestHarness();
        int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;

        // Stopped & no Ear -> rejected
        Assert.IsFalse(h.Controller.ToggleListenCell(s1, v1).Succeeded);
        Assert.IsFalse(h.Controller.ToggleListenDestination(v1).Succeeded);

        // Checking without Ear -> rejected
        h.Controller.StartCheck();
        h.Controller.WaitForReconcileIdle();
        Assert.IsFalse(h.Controller.ToggleListenCell(s1, v1).Succeeded);

        // Add Ear -> listening works
        int ear = h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "モニター出力", DestinationKind.Ear, false)).ExistingId!.Value;
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ToggleListenCell(s1, v1).Succeeded);
        Assert.IsTrue(h.Controller.GetSnapshot().HeadphoneWarningPending);
        h.Controller.DismissHeadphoneWarning();

        // Source lost -> listening stops
        h.Captures.LatestFor("mic:mic-1")!.SimulateLost();
        h.Controller.Poll();
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);

        // Reselect and listen to destination -> Ear lost -> listening stops
        Assert.IsTrue(h.Controller.ReselectSourceToMicrophone(s1, new Microphone("mic-1", "マイク")).Succeeded);
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ToggleListenDestination(v1).Succeeded);
        h.Outputs.LatestFor("ear-1")!.SimulateLost();
        h.Controller.Poll();
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);

        // Reselect Ear -> listen -> StopAll -> restart -> listening stays None!
        Assert.IsTrue(h.Controller.ReselectDestination(ear, new OutputDeviceInfo("ear-1", "モニター出力", DestinationKind.Ear, false)).Succeeded);
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ToggleListenCell(s1, v1).Succeeded);
        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);
        h.Controller.StartCheck();
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);

        // Delete target / Ear / load preset -> stops listening
        Assert.IsTrue(h.Controller.ToggleListenCell(s1, v1).Succeeded);
        h.Controller.RemoveSource(s1);
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);

        int s2 = h.Controller.AddMicrophoneSource(new Microphone("mic-2", "マイク2")).ExistingId!.Value;
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ToggleListenCell(s2, v1).Succeeded);
        h.Controller.ClearMonitorDevice(ear);
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);

        h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "モニター出力", DestinationKind.Ear, false));
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ToggleListenCell(s2, v1).Succeeded);
        h.Presets.Seed("p", PresetSerializer.Serialize(new PresetData("p", true, [], [], [])));
        h.Controller.LoadPresetAsync("p").Wait(TimeSpan.FromSeconds(5));
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);
    }

    [TestMethod]
    public void C19_MetersDecayDbWindowFormattingAutoReduceAndClippingMatchAllRules()
    {
        using var h = new TestHarness();
        Assert.IsTrue(h.Controller.GetSnapshot().AutoReduce);

        int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;

        // Stopped -> empty dB string.
        Assert.AreEqual(string.Empty, h.Controller.GetSnapshot().Sources[0].Meter.DisplayDb);

        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        FakeCaptureHandle cap = h.Captures.LatestFor("mic:mic-1")!;

        // 1. Muted source: source meter shows -6 dB (0.5f), output meter shows 無音!
        cap.WriteAudio(TestHarness.MakeConstant(0.5f, 960));
        h.CurrentTimer.StepOneBlock();
        h.CurrentTimer.StepOneBlock();
        h.Controller.Poll(); // First read immediately shows value!

        AppSnapshot snap1 = h.Controller.GetSnapshot();
        Assert.AreEqual("−6 dB", snap1.Sources[0].Meter.DisplayDb);
        Assert.AreEqual("無音", snap1.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.DisplayDb);
        float initialBarDb = snap1.Sources[0].Meter.BarDb;
        Assert.AreEqual(-6.02f, initialBarDb, 0.2f);

        // 2. Bar decays at 20 dB/s; dB number stays at 1s max until 0.5s refresh & >1s expiry!
        h.Clock.AdvanceMs(250); // 0.25s -> bar drops by ~5 dB, dB still −6 dB (< 0.5s)
        h.CurrentTimer.StepOneBlock();
        h.Controller.Poll();
        Assert.AreEqual(initialBarDb - 5f, h.Controller.GetSnapshot().Sources[0].Meter.BarDb, 0.2f);
        Assert.AreEqual("−6 dB", h.Controller.GetSnapshot().Sources[0].Meter.DisplayDb);

        // Advance > 1 second (simulating delayed poll!) -> old peak expired -> becomes "無音"!
        h.Clock.AdvanceMs(1_100);
        h.CurrentTimer.StepOneBlock();
        h.Controller.Poll();
        Assert.AreEqual("無音", h.Controller.GetSnapshot().Sources[0].Meter.DisplayDb);

        // 3. Boundary dB values: exact -60 dBFS (0.001f) -> "−60 dB", < -60 -> "無音", -0.4 dBFS -> "0 dB", >= 0 dBFS -> "0 dB"
        Assert.AreEqual("−60 dB", MeterTracker.FormatDisplayDb(0.001f));
        Assert.AreEqual("無音", MeterTracker.FormatDisplayDb(0.0009f));
        Assert.AreEqual("0 dB", MeterTracker.FormatDisplayDb(MathF.Pow(10f, -0.4f / 20f)));
        Assert.AreEqual("0 dB", MeterTracker.FormatDisplayDb(1.0f));
        Assert.AreEqual("0 dB", MeterTracker.FormatDisplayDb(1.5f));
        Assert.AreEqual("無音", MeterTracker.FormatDisplayDb(float.NaN));
        Assert.AreEqual("無音", MeterTracker.FormatDisplayDb(float.PositiveInfinity));

        // 4. Non-finite input (NaN / +-Infinity) treated as 0 -> 無音!
        var nonFinite = new float[960];
        nonFinite[0] = float.NaN;
        nonFinite[1] = float.PositiveInfinity;
        nonFinite[2] = float.NegativeInfinity;
        cap.WriteAudio(nonFinite);
        h.Clock.AdvanceMs(600);
        h.CurrentTimer.StepOneBlock();
        h.CurrentTimer.StepOneBlock();
        h.Controller.Poll();
        Assert.AreEqual("無音", h.Controller.GetSnapshot().Sources[0].Meter.DisplayDb);

        // 5. AutoReduce ON (default) with loud input -> IsAutoReducing = true, IsClipping = false.
        h.Controller.SetCellMute(s1, v1, false);
        h.Controller.SetCellVolume(s1, v1, 200);
        h.Controller.WaitForReconcileIdle();
        for (int b = 0; b < 4; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.8f, Block));
            h.CurrentTimer.StepOneBlock();
        }
        h.Clock.AdvanceMs(500);
        h.Controller.Poll();
        Assert.IsTrue(h.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.IsAutoReducing);
        Assert.IsFalse(h.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.IsClipping);

        // 6. AutoReduce OFF with loud input -> IsClipping = true for 2 seconds, then clears!
        h.Controller.SetAutoReduce(false);
        h.Controller.WaitForReconcileIdle();
        for (int b = 0; b < 4; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.8f, Block));
            h.CurrentTimer.StepOneBlock();
        }
        // Step two silent blocks so any underrun fade-out above 1.0 finishes before the 2s countdown begins.
        h.CurrentTimer.StepOneBlock();
        h.CurrentTimer.StepOneBlock();
        h.Clock.AdvanceMs(50);
        h.Controller.Poll();
        Assert.IsTrue(h.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.IsClipping);

        // With silence continuing: after 1.5s still clipping; after >= 2.0s clears!
        h.CurrentTimer.StepOneBlock();
        h.Clock.AdvanceMs(1_500);
        h.Controller.Poll();
        Assert.IsTrue(h.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.IsClipping);

        h.Clock.AdvanceMs(600);
        h.Controller.Poll();
        Assert.IsFalse(h.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.IsClipping);

        // 7. Re-register / Lost / Stopped clears dB history and displays empty!
        cap.SimulateLost();
        h.Controller.Poll();
        Assert.AreEqual(string.Empty, h.Controller.GetSnapshot().Sources[0].Meter.DisplayDb);

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
        h.Controller.Poll();
        Assert.AreEqual(string.Empty, h.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.DisplayDb);
    }

    [TestMethod]
    public void C20_StalledCatalogAndPresetOperationsNeverBlockControlsOrStopAndDiscardStaleResults()
    {
        using var catEntered = new ManualResetEventSlim(false);
        using var catRelease = new ManualResetEventSlim(false);
        using var readEntered = new ManualResetEventSlim(false);
        using var readRelease = new ManualResetEventSlim(false);

        using var h = new TestHarness(preConfigure: harness =>
        {
            harness.SourceCatalog.GetMicrophonesEntered = catEntered;
            harness.SourceCatalog.BlockInGetMicrophones = catRelease;
            harness.SourceCatalog.Microphones.Add(new Microphone("mic-1", "マイク1"));
            harness.Presets.ReadEntered = readEntered;
            harness.Presets.BlockInRead = readRelease;
            harness.Presets.Seed("old", PresetSerializer.Serialize(new PresetData(
                "old",
                true,
                [new PresetSourceData("古い音源", SourceKind.Microphone, false, "mic-1", null)],
                [],
                [])));
            harness.Presets.Seed("new", PresetSerializer.Serialize(new PresetData(
                "new",
                true,
                [new PresetSourceData("新しい音源", SourceKind.Microphone, false, "mic-1", null)],
                [],
                [])));
        });

        // Start catalog open (stalls in GetMicrophones) and preset load (stalls in ReadJson).
        h.Controller.OpenAddSourceOverlay();
        Assert.IsTrue(catEntered.Wait(TimeSpan.FromSeconds(5)));

        Task oldLoad = h.Controller.LoadPresetAsync("old");
        Assert.IsTrue(readEntered.Wait(TimeSpan.FromSeconds(5)));

        // Controls & StopAll return immediately while both are stalled!
        h.Controller.CloseOverlay();
        h.Controller.StopAll(); // bumps presetRequestGen so "old" load MUST be discarded!
        int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-manual", "手動音源")).ExistingId!.Value;
        Assert.AreEqual("手動音源", h.Controller.GetSnapshot().Sources.First(s => s.Id == s1).Name);

        // Release stalled operations -> stale "old" preset must NOT overwrite manual state!
        catRelease.Set();
        readRelease.Set();
        oldLoad.Wait(TimeSpan.FromSeconds(5));
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

        AppSnapshot finalSnap = h.Controller.GetSnapshot();
        Assert.HasCount(1, finalSnap.Sources);
        Assert.AreEqual("手動音源", finalSnap.Sources[0].Name);
    }

    [TestMethod]
    public void C21_PausedReconcileThenMuteDeleteStopAllStartSendEmitsZeroSamplesFromMutedOrDeletedOnFirstBlock()
    {
        using var pauseGate = new ManualResetEventSlim(true);
        using var h = new TestHarness(onBeforeReconcileStep: () => pauseGate.Wait());

        int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "残すミュート音源")).ExistingId!.Value;
        int s2 = h.Controller.AddMicrophoneSource(new Microphone("mic-2", "消す音源")).ExistingId!.Value;
        int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        h.Controller.SetCellMute(s1, v1, false);
        h.Controller.SetCellMute(s2, v1, false);

        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        FakeCaptureHandle cap1 = h.Captures.LatestFor("mic:mic-1")!;
        FakeCaptureHandle cap2 = h.Captures.LatestFor("mic:mic-2")!;
        cap1.WriteAudio(TestHarness.MakeConstant(0.4f, 960));
        cap2.WriteAudio(TestHarness.MakeConstant(0.4f, 960));
        for (int b = 0; b < 4; b++)
        {
            cap1.WriteAudio(TestHarness.MakeConstant(0.4f, Block));
            cap2.WriteAudio(TestHarness.MakeConstant(0.4f, Block));
            h.CurrentTimer.StepOneBlock();
        }

        // Pause reconciler, then Mute s1, Delete s2, StopAll, StartSend!
        pauseGate.Reset();
        h.Controller.SetCellMute(s1, v1, true);
        h.Controller.RemoveSource(s2);
        h.Controller.StopAll();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        h.Controller.StartSend();

        // Resume reconciler -> MixEngine.Start removes all outputs first so zero stale samples leak on block 0!
        pauseGate.Set();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        FakeCaptureHandle newCap1 = h.Captures.LatestFor("mic:mic-1")!;
        FakeOutputHandle newOut = h.Outputs.LatestFor("vmic-1")!;
        newCap1.WriteAudio(TestHarness.MakeConstant(0.5f, 960));
        var block = new float[Block];
        for (int b = 0; b < 6; b++)
        {
            newCap1.WriteAudio(TestHarness.MakeConstant(0.5f, Block));
            h.CurrentTimer.StepOneBlock();
            newOut.Queue.Read(block);
            TestHarness.AssertAllZero(block);
        }

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C22_ReselectDuringPendingVirtualMicRemovalForcesRowMuteSoZeroSamplesReachVirtualMic()
    {
        using var removeEntered = new ManualResetEventSlim(false);
        using var removeRelease = new ManualResetEventSlim(false);
        using var h = new TestHarness(onBeforeRemoveVirtualMic: () =>
        {
            removeEntered.Set();
            removeRelease.Wait();
        });

        int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1")).ExistingId!.Value;
        int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        h.Controller.SetCellMute(s1, v1, false);

        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        // Press StopSend -> reconciler pauses BEFORE removing virtual mic!
        h.Controller.StopSend();
        Assert.IsTrue(removeEntered.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(h.Controller.GetSnapshot().IsStoppingSend);

        // While virtual mic is NOT yet removed, reselect s1 -> MUST force RowMuted = true!
        Assert.IsTrue(h.Controller.ReselectSourceToMicrophone(s1, new Microphone("mic-2", "マイク2")).Succeeded);
        Assert.IsTrue(h.Controller.GetSnapshot().Sources.First(s => s.Id == s1).RowMuted);

        removeRelease.Set();
        h.Controller.WaitForReconcileIdle();
        Assert.IsFalse(h.Controller.GetSnapshot().IsStoppingSend);

        // Even if sending starts again, s1 stays row-muted so 0 samples reach virtual mic!
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        FakeCaptureHandle cap2 = h.Captures.LatestFor("mic:mic-2")!;
        FakeOutputHandle outV = h.Outputs.LatestFor("vmic-1")!;
        cap2.WriteAudio(TestHarness.MakeConstant(0.7f, 960));
        var block = new float[Block];
        for (int b = 0; b < 5; b++)
        {
            cap2.WriteAudio(TestHarness.MakeConstant(0.7f, Block));
            h.CurrentTimer.StepOneBlock();
            outV.Queue.Read(block);
            TestHarness.AssertAllZero(block);
        }

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C23_StopAllFailureMatrixClassifiesRowOnlyVsGlobalErrorsAndStopsAllSiblings()
    {
        // Case A: 2 captures fail Stop() (TimeoutException + IOException), BOTH Queue.Stop() succeed -> Stopped (NOT Error), both rows Failed, output stopped!
        {
            using var h = new TestHarness();
            int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "M1")).ExistingId!.Value;
            int s2 = h.Controller.AddMicrophoneSource(new Microphone("mic-2", "M2")).ExistingId!.Value;
            _ = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "V1", DestinationKind.VirtualMic, false));

            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            h.CurrentTimer.WaitForWorkerWaiting(1);

            FakeCaptureHandle c1 = h.Captures.LatestFor("mic:mic-1")!;
            FakeCaptureHandle c2 = h.Captures.LatestFor("mic:mic-2")!;
            FakeOutputHandle o1 = h.Outputs.LatestFor("vmic-1")!;

            c1.ThrowOnStop = new TimeoutException("cap1 stop timeout");
            c2.ThrowOnStop = new IOException("cap2 stop io");

            h.Controller.StopAll();
            h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

            AppSnapshot snap = h.Controller.GetSnapshot();
            Assert.AreEqual(AppMode.Stopped, snap.Mode);
            Assert.AreEqual(CaptureState.Failed, snap.Sources.First(s => s.Id == s1).RuntimeState);
            Assert.AreEqual(CaptureState.Failed, snap.Sources.First(s => s.Id == s2).RuntimeState);
            Assert.AreEqual(1, c1.StopQueueCalls);
            Assert.AreEqual(1, c2.StopQueueCalls);
            Assert.AreEqual(1, o1.StopCalls);
        }

        // Case B: Capture Stop fails AND Queue.Stop ALSO throws -> Global Error, sibling still stopped!
        {
            using var h = new TestHarness();
            h.Controller.AddMicrophoneSource(new Microphone("mic-1", "M1"));
            h.Controller.AddMicrophoneSource(new Microphone("mic-2", "M2"));
            h.Controller.StartCheck();
            h.Controller.WaitForReconcileIdle();

            FakeCaptureHandle c1 = h.Captures.LatestFor("mic:mic-1")!;
            FakeCaptureHandle c2 = h.Captures.LatestFor("mic:mic-2")!;
            c1.ThrowOnStop = new TimeoutException();
            c1.ThrowOnStopQueue = new InvalidOperationException("queue stop fail");

            h.Controller.StopAll();
            h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

            Assert.AreEqual(AppMode.Error, h.Controller.GetSnapshot().Mode);
            Assert.AreEqual(1, c2.StopCalls);
        }

        // Case C: Output Stop throws -> Global Error WITH audio check warning, captures still stopped!
        {
            using var h = new TestHarness();
            h.Controller.AddMicrophoneSource(new Microphone("mic-1", "M1"));
            h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "V1", DestinationKind.VirtualMic, false));
            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();

            FakeCaptureHandle c1 = h.Captures.LatestFor("mic:mic-1")!;
            FakeOutputHandle o1 = h.Outputs.LatestFor("vmic-1")!;
            o1.ThrowOnStop = new TimeoutException("out stop timeout");

            h.Controller.StopAll();
            h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

            AppSnapshot snap = h.Controller.GetSnapshot();
            Assert.AreEqual(AppMode.Error, snap.Mode);
            Assert.IsTrue(snap.NeedsAudioCheckWarning);
            Assert.AreEqual(1, c1.StopCalls);
        }

        // Case D: MixEngine Stop times out + capture fails row-only simultaneously -> Global Error, capture still stopped!
        {
            using var h = new TestHarness(preConfigure: harness => harness.EngineStopTimeout = TimeSpan.FromMilliseconds(80));
            h.Controller.AddMicrophoneSource(new Microphone("mic-1", "M1"));
            h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "V1", DestinationKind.VirtualMic, false));
            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            h.CurrentTimer.WaitForWorkerWaiting(1);

            FakeEngineTimer hungTimer = h.CurrentTimer;
            hungTimer.IgnoreStop = true;
            FakeCaptureHandle c1 = h.Captures.LatestFor("mic:mic-1")!;
            FakeOutputHandle o1 = h.Outputs.LatestFor("vmic-1")!;
            c1.ThrowOnStop = new IOException();

            h.Controller.StopAll();
            h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

            Assert.AreEqual(AppMode.Error, h.Controller.GetSnapshot().Mode);
            Assert.AreEqual(1, c1.StopCalls);
            Assert.AreEqual(1, o1.StopCalls);
            hungTimer.ReleaseHang();
        }
    }

    [TestMethod]
    public void C24_ListeningSwitchDuringStrongAutoReduceMatchesReferenceEngine()
    {
        RunC24WithBlock0Order(forceBlock0AfterRegister: false);
        RunC24WithBlock0Order(forceBlock0AfterRegister: true);
    }

    private static void RunC24WithBlock0Order(bool forceBlock0AfterRegister)
    {
        using var outStartEntered = new ManualResetEventSlim();
        using var outStartRelease = new ManualResetEventSlim();
        using var tsEntered = new ManualResetEventSlim();
        using var tsRelease = new ManualResetEventSlim();

        using var h = new TestHarness(preConfigure: harness =>
        {
            if (forceBlock0AfterRegister)
            {
                harness.ConfigureTimer = t =>
                {
                    t.FirstGetTimestampEntered = tsEntered;
                    t.BlockInFirstGetTimestamp = tsRelease;
                };
            }
            else
            {
                harness.Outputs.Configure = o =>
                {
                    if (o.DeviceId == "ear-1")
                    {
                        o.StartEntered = outStartEntered;
                        o.BlockInStart = outStartRelease;
                    }
                };
            }
        });

        int sLoud = h.Controller.AddMicrophoneSource(new Microphone("mic-loud", "Loud")).ExistingId!.Value;
        int sQuiet = h.Controller.AddMicrophoneSource(new Microphone("mic-quiet", "Quiet")).ExistingId!.Value;
        int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int ear = h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "モニター出力", DestinationKind.Ear, false)).ExistingId!.Value;

        h.Controller.SetCellVolume(sLoud, v1, 200); // loud!
        h.Controller.SetCellVolume(sQuiet, v1, 50); // quiet!

        h.Controller.StartCheck();
        if (forceBlock0AfterRegister)
        {
            Assert.IsTrue(tsEntered.Wait(5_000));
            h.Controller.WaitForReconcileIdle();
            tsRelease.Set();
            h.CurrentTimer.WaitForWorkerWaiting(1);
        }
        else
        {
            Assert.IsTrue(outStartEntered.Wait(5_000));
            h.CurrentTimer.WaitForWorkerWaiting(1);
            outStartRelease.Set();
            h.Controller.WaitForReconcileIdle();
        }

        Assert.IsTrue(h.Controller.ToggleListenCell(sLoud, v1).Succeeded);
        h.Controller.WaitForReconcileIdle();

        FakeCaptureHandle capLoud = h.Captures.LatestFor("mic:mic-loud")!;
        FakeCaptureHandle capQuiet = h.Captures.LatestFor("mic:mic-quiet")!;
        FakeOutputHandle outEar = h.Outputs.LatestFor("ear-1")!;

        // Reference engine receiving the exact same inputs and SetRoutes switch.
        var refTimer = new FakeEngineTimer();
        using var refEngine = new MixEngine(() => refTimer);
        var refQLoud = new AudioQueue();
        var refQQuiet = new AudioQueue();
        int refSLoud = refQLoud.Start();
        int refSQuiet = refQQuiet.Start();
        var refQEar = new AudioQueue();
        SourceId rLoud = refEngine.AddSource(refQLoud);
        SourceId rQuiet = refEngine.AddSource(refQQuiet);
        OutputId rEar = refEngine.AddOutput(refQEar);
        refEngine.SetRoutes(rEar, [(rLoud, new Route(true, 2.0f, false))]);
        refEngine.Start();
        refTimer.WaitForWorkerWaiting(1);

        // Settle both engines past initial plan application and fade-in on silence, then flush queues.
        h.CurrentTimer.StepOneBlock();
        h.CurrentTimer.StepOneBlock();
        refTimer.StepOneBlock();
        refTimer.StepOneBlock();
        capLoud.Queue.Flush();
        capQuiet.Queue.Flush();
        outEar.Queue.Flush();
        refQLoud.Flush();
        refQQuiet.Flush();
        refQEar.Flush();

        float[] pLoud = TestHarness.MakeSine(500, 0, 0.9f);
        float[] pQuiet = TestHarness.MakeSine(1_100, 0, 0.2f);
        capLoud.WriteAudio(pLoud);
        capQuiet.WriteAudio(pQuiet);
        refQLoud.Write(refSLoud, pLoud);
        refQQuiet.Write(refSQuiet, pQuiet);

        var buf = new float[Block];
        var refBuf = new float[Block];

        // Drive strong AutoReduce on loud source for 6 blocks.
        for (int b = 0; b < 6; b++)
        {
            float[] a = TestHarness.MakeSine(500, b + 1, 0.9f);
            float[] q = TestHarness.MakeSine(1_100, b + 1, 0.2f);
            capLoud.WriteAudio(a);
            capQuiet.WriteAudio(q);
            refQLoud.Write(refSLoud, a);
            refQQuiet.Write(refSQuiet, q);

            h.CurrentTimer.StepOneBlock();
            refTimer.StepOneBlock();
            outEar.Queue.Read(buf);
            refQEar.Read(refBuf);
        }

        h.Controller.Poll();
        Assert.IsTrue(h.Controller.GetSnapshot().Destinations.First(d => d.Id == ear).Meter.IsAutoReducing);

        // Switch listening from loud to quiet!
        Assert.IsTrue(h.Controller.ToggleListenCell(sQuiet, v1).Succeeded);
        h.Controller.WaitForReconcileIdle();
        refEngine.SetRoutes(rEar, [(rQuiet, new Route(true, 0.5f, false))]);

        for (int b = 6; b < 14; b++)
        {
            float[] a = TestHarness.MakeSine(500, b + 1, 0.9f);
            float[] q = TestHarness.MakeSine(1_100, b + 1, 0.2f);
            capLoud.WriteAudio(a);
            capQuiet.WriteAudio(q);
            refQLoud.Write(refSLoud, a);
            refQQuiet.Write(refSQuiet, q);

            h.CurrentTimer.StepOneBlock();
            refTimer.StepOneBlock();
            outEar.Queue.Read(buf);
            refQEar.Read(refBuf);

            // From 3rd block onward after switch (b >= 9), actual and reference must be bit-identical!
            if (b >= 9)
                TestHarness.AssertBitEqual(refBuf, buf);
        }

        refEngine.Stop();
        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C25_EmptyTableAddTwoMoveReselectDeleteMaintainsValidExpectedFocus()
    {
        using var h = new TestHarness();
        h.SourceCatalog.Microphones.Add(new Microphone("mic-1", "マイク1"));
        h.SourceCatalog.Microphones.Add(new Microphone("mic-2", "マイク2"));
        h.SourceCatalog.Microphones.Add(new Microphone("mic-3", "マイク3"));
        h.DestCatalog.VirtualMics.Add(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false));

        // Starts on AddSourceButton in empty table.
        Assert.AreEqual(FocusArea.AddSourceButton, h.Controller.GetSnapshot().Focus.Area);

        // Open AddSource overlay and add 2 sources consecutively -> close moves focus to last added source!
        h.Controller.OpenAddSourceOverlay();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        Assert.AreEqual(FocusArea.OverlayCandidate, h.Controller.GetSnapshot().Focus.Area);
        Assert.AreEqual("mic:mic-1", h.Controller.GetSnapshot().Focus.CandidateKey);

        Assert.IsTrue(h.Controller.SelectOverlayCandidate("mic:mic-1").Succeeded);
        // Focus moves to next selectable candidate (mic-2)
        Assert.AreEqual("mic:mic-2", h.Controller.GetSnapshot().Focus.CandidateKey);

        Assert.IsTrue(h.Controller.SelectOverlayCandidate("mic:mic-2").Succeeded);
        int s2Id = h.Controller.GetSnapshot().Sources[1].Id;
        int s1Id = h.Controller.GetSnapshot().Sources[0].Id;

        h.Controller.CloseOverlay();
        Assert.AreEqual(new FocusTarget(FocusArea.SourceHeader, s2Id), h.Controller.GetSnapshot().Focus);

        // Add destination -> focus moves to destination header after close.
        h.Controller.OpenAddDestinationOverlay();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        Assert.IsTrue(h.Controller.SelectOverlayCandidate("vmic:vmic-1").Succeeded);
        int d1Id = h.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;
        h.Controller.CloseOverlay();
        Assert.AreEqual(new FocusTarget(FocusArea.DestinationHeader, d1Id), h.Controller.GetSnapshot().Focus);

        // The monitor sits between the add button and the virtual mic.
        int monitorId = h.Controller.GetSnapshot().Destinations[0].Id;
        h.Controller.MoveTableFocus(ArrowDirection.Left);
        Assert.AreEqual(new FocusTarget(FocusArea.DestinationHeader, monitorId), h.Controller.GetSnapshot().Focus);
        h.Controller.MoveTableFocus(ArrowDirection.Left);
        Assert.AreEqual(FocusArea.AddDestinationButton, h.Controller.GetSnapshot().Focus.Area);
        h.Controller.MoveTableFocus(ArrowDirection.Left);
        Assert.AreEqual(FocusArea.AddSourceButton, h.Controller.GetSnapshot().Focus.Area);
        h.Controller.MoveTableFocus(ArrowDirection.Down);
        Assert.AreEqual(new FocusTarget(FocusArea.SourceHeader, s1Id), h.Controller.GetSnapshot().Focus);
        h.Controller.MoveTableFocus(ArrowDirection.Right);
        Assert.AreEqual(new FocusTarget(FocusArea.Cell, s1Id, monitorId), h.Controller.GetSnapshot().Focus);
        h.Controller.MoveTableFocus(ArrowDirection.Right);
        Assert.AreEqual(new FocusTarget(FocusArea.Cell, s1Id, d1Id), h.Controller.GetSnapshot().Focus);

        // Reselect s1 via overlay -> closes and returns focus to s1 header.
        h.Controller.OpenReselectSourceOverlay(s1Id);
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        Assert.IsTrue(h.Controller.SelectOverlayCandidate("mic:mic-3").Succeeded);
        Assert.AreEqual(new FocusTarget(FocusArea.SourceHeader, s1Id), h.Controller.GetSnapshot().Focus);

        // Delete s1 -> focus moves to next header (s2); delete s2 -> moves to AddSourceButton!
        h.Controller.RemoveSource(s1Id);
        Assert.AreEqual(new FocusTarget(FocusArea.SourceHeader, s2Id), h.Controller.GetSnapshot().Focus);
        h.Controller.RemoveSource(s2Id);
        Assert.AreEqual(FocusArea.AddSourceButton, h.Controller.GetSnapshot().Focus.Area);
    }

    [TestMethod]
    public void C26_OverlayAllowsStopsBlocksOtherTopBarAndTableKeysHandlesLimitsAndClosesOnError()
    {
        using var h = new TestHarness();
        for (int i = 0; i < MixFormat.MaxSources + 1; i++)
            h.SourceCatalog.Microphones.Add(new Microphone($"mic-{i}", $"マイク{i}"));
        h.DestCatalog.VirtualMics.Add(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false));

        int s0 = h.Controller.AddMicrophoneSource(new Microphone("mic-0", "マイク0")).ExistingId!.Value;
        int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        h.Controller.SetCellMute(s0, v1, false);

        // 1. Open AddSource in Stopped -> StopAll usable, StartCheck/StartSend/Presets disabled.
        h.Controller.OpenAddSourceOverlay();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        AppSnapshot inStopped = h.Controller.GetSnapshot();
        Assert.IsTrue(inStopped.Overlay.IsOpen);
        Assert.IsFalse(inStopped.CanStartCheck);
        Assert.IsFalse(inStopped.CanStartSend);
        Assert.IsFalse(inStopped.CanStopSend);
        Assert.IsFalse(inStopped.CanUsePresetControls);
        Assert.IsTrue(inStopped.CanStopAll);
        h.Controller.CloseOverlay();

        // 2. Open Settings in Checking -> Space toggles AutoReduce immediately, table keys ignored!
        h.Controller.StartCheck();
        h.Controller.WaitForReconcileIdle();
        h.Controller.OpenSettingsOverlay();
        Assert.IsTrue(h.Controller.GetSnapshot().AutoReduce);
        Assert.IsTrue(h.Controller.HandleTableShortcut("Space"));
        Assert.IsFalse(h.Controller.GetSnapshot().AutoReduce);
        Assert.IsFalse(h.Controller.HandleTableShortcut("M")); // table mute blocked!
        Assert.IsFalse(h.Controller.GetSnapshot().Cells[(s0, v1)].CellMuted);
        h.Controller.CloseOverlay();

        // 3. Enter Sending, open AddSource -> StopSend and StopAll work immediately; overlay stays open on StopSend and StopAll!
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        h.Controller.OpenAddSourceOverlay();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        AppSnapshot inSending = h.Controller.GetSnapshot();
        Assert.IsTrue(inSending.CanStopSend);
        Assert.IsTrue(inSending.CanStopAll);
        Assert.IsFalse(inSending.CanUsePresetControls);

        // Tab to StopSendingButton, press StopSend -> focus moves to StopAllButton, overlay stays open!
        h.Controller.SetFocus(new FocusTarget(FocusArea.StopSendingButton));
        h.Controller.StopSend();
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.GetSnapshot().Overlay.IsOpen);
        Assert.AreEqual(AppMode.Checking, h.Controller.GetSnapshot().Mode);
        Assert.AreEqual(FocusArea.StopAllButton, h.Controller.GetSnapshot().Focus.Area);

        // Add up to 16 sources while open -> remaining candidate becomes disabled with limit reason!
        for (int i = 1; i < MixFormat.MaxSources; i++)
            Assert.IsTrue(h.Controller.SelectOverlayCandidate($"mic:mic-{i}").Succeeded);

        AppSnapshot atLimit = h.Controller.GetSnapshot();
        Assert.IsNotNull(atLimit.Overlay.LimitMessage);
        OverlayCandidateSnapshot extraCand = atLimit.Overlay.Candidates.First(c => c.CandidateKey == $"mic:mic-{MixFormat.MaxSources}");
        Assert.IsFalse(extraCand.CanSelect);
        Assert.IsFalse(h.Controller.SelectOverlayCandidate(extraCand.CandidateKey).Succeeded);

        // Refresh while open preserves valid focus (Close button when none selectable).
        h.Controller.RefreshOverlay();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        Assert.AreEqual(FocusArea.OverlayCloseButton, h.Controller.GetSnapshot().Focus.Area);

        // Ctrl+Shift+S works while overlay is open, and overlay stays open!
        Assert.IsTrue(h.Controller.HandleTableShortcut("S", shift: true, ctrl: true));
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, h.Controller.GetSnapshot().Mode);
        Assert.IsTrue(h.Controller.GetSnapshot().Overlay.IsOpen);
        h.Controller.CloseOverlay();

        // 4. Engine Error while overlay is open -> overlay closes automatically and focus moves to ReturnToStoppedButton!
        h.Controller.StartCheck();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        h.Controller.OpenSettingsOverlay();
        Assert.IsTrue(h.Controller.GetSnapshot().Overlay.IsOpen);

        h.CurrentTimer.FailNextWait();
        Assert.IsTrue(SpinWait.SpinUntil(() => h.CurrentEngine.Status.State == EngineState.Failed, 5_000));
        h.Controller.Poll();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

        AppSnapshot errSnap = h.Controller.GetSnapshot();
        Assert.AreEqual(AppMode.Error, errSnap.Mode);
        Assert.IsFalse(errSnap.Overlay.IsOpen);
        Assert.AreEqual(FocusArea.ReturnToStoppedButton, errSnap.Focus.Area);
    }

    [TestMethod]
    public void Review15_DestinationListeningWithAudibleMicrophoneShowsHeadphoneAdvisoryOnce()
    {
        using var h = new TestHarness();
        int mic = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "モニター出力", DestinationKind.Ear, false));

        h.Controller.StartCheck();
        h.Controller.WaitForReconcileIdle();

        // When mic is muted on v1, destination listening does NOT show headphone advisory yet.
        Assert.IsTrue(h.Controller.ToggleListenDestination(v1).Succeeded);
        Assert.IsFalse(h.Controller.GetSnapshot().HeadphoneWarningPending);
        Assert.IsTrue(h.Controller.ToggleListenDestination(v1).Succeeded); // stop listening

        // Unmute mic on v1 -> starting destination listening shows headphone advisory once!
        h.Controller.SetCellMute(mic, v1, false);
        Assert.IsTrue(h.Controller.ToggleListenDestination(v1).Succeeded);
        Assert.IsTrue(h.Controller.GetSnapshot().HeadphoneWarningPending);

        h.Controller.DismissHeadphoneWarning();
        Assert.IsFalse(h.Controller.GetSnapshot().HeadphoneWarningPending);

        // Subsequent destination/cell listening does NOT show advisory a second time.
        Assert.IsTrue(h.Controller.ToggleListenDestination(v1).Succeeded);
        Assert.IsTrue(h.Controller.ToggleListenDestination(v1).Succeeded);
        Assert.IsFalse(h.Controller.GetSnapshot().HeadphoneWarningPending);

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }
}
