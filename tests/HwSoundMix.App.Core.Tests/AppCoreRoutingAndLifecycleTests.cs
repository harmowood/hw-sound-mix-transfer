using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class AppCoreRoutingAndLifecycleTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void C01_StartupDoesNotCaptureOrSendEvenWhenPreviousPresetExists()
    {
        using var h = new TestHarness(preConfigure: harness =>
        {
            string saved = PresetSerializer.Serialize(new PresetData(
                "座談会",
                true,
                [new PresetSourceData("マイク", SourceKind.Microphone, false, "mic-1", null)],
                [new PresetDestinationData("通話Aへ", DestinationKind.VirtualMic, false, "vmic-1", null)],
                [new PresetCellData(0, 0, 100, false, false)]));
            harness.Presets.Seed("座談会", saved);
        });

        AppSnapshot snap = h.Controller.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, snap.Mode);
        Assert.IsEmpty(snap.Sources);
        Assert.IsEmpty(snap.Destinations);
        Assert.IsEmpty(h.Captures.Created);
        Assert.IsEmpty(h.Outputs.Created);
        Assert.AreEqual(EngineState.Stopped, h.CurrentEngine.Status.State);
    }

    [TestMethod]
    public void C02_NewlyAddedSourcesAndDestinationsStartMutedAndSilentUntilUnmuted()
    {
        using var h = new TestHarness();
        int srcId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int dstId = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;

        AppSnapshot beforeStart = h.Controller.GetSnapshot();
        Assert.IsTrue(beforeStart.Cells[(srcId, dstId)].CellMuted);
        Assert.IsTrue(beforeStart.Cells[(srcId, dstId)].EffectivelyMuted);

        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        FakeCaptureHandle cap = h.Captures.LatestFor("mic:mic-1")!;
        FakeOutputHandle outH = h.Outputs.LatestFor("vmic-1")!;

        cap.WriteAudio(TestHarness.MakeConstant(0.5f, 960));
        var block = new float[Block];
        for (int b = 0; b < 5; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.5f, Block));
            h.CurrentTimer.StepOneBlock();
            outH.Queue.Read(block);
            TestHarness.AssertAllZero(block);
        }

        // Unmute cell -> audio arrives.
        h.Controller.SetCellMute(srcId, dstId, false);
        h.Controller.WaitForReconcileIdle();
        for (int b = 0; b < 6; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.5f, Block));
            h.CurrentTimer.StepOneBlock();
            outH.Queue.Read(block);
        }

        Assert.AreEqual(0.5f, block[0], 1e-4f);
        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C03_CellRowColumnMutesCombineIndependentlyAndVolumeEditsWhileMutedTakeEffectOnUnmute()
    {
        using var h = new TestHarness();
        int srcId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int dstId = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;

        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        FakeCaptureHandle cap = h.Captures.LatestFor("mic:mic-1")!;
        FakeOutputHandle outH = h.Outputs.LatestFor("vmic-1")!;

        // Change volume to 60% while cell is still muted.
        h.Controller.SetCellVolume(srcId, dstId, 60);
        // Enable row mute, then toggle cell mute while row-muted -> cell's own state and external reason stay distinct!
        h.Controller.SetRowMute(srcId, true);
        h.Controller.SetCellMute(srcId, dstId, false);

        CellSnapshot snapRowMuted = h.Controller.GetSnapshot().Cells[(srcId, dstId)];
        Assert.IsFalse(snapRowMuted.CellMuted);
        Assert.IsTrue(snapRowMuted.IsRowMuted);
        Assert.IsTrue(snapRowMuted.EffectivelyMuted);
        Assert.AreEqual("行でミュート中", snapRowMuted.ExternalMuteReason);

        // Also enable column mute -> reason reflects both, audio remains 0.
        h.Controller.SetColumnMute(dstId, true);
        CellSnapshot snapBoth = h.Controller.GetSnapshot().Cells[(srcId, dstId)];
        Assert.AreEqual("行と列でミュート中", snapBoth.ExternalMuteReason);

        h.Controller.WaitForReconcileIdle();
        cap.WriteAudio(TestHarness.MakeConstant(0.5f, 960));
        var block = new float[Block];
        for (int b = 0; b < 5; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.5f, Block));
            h.CurrentTimer.StepOneBlock();
            outH.Queue.Read(block);
        }
        TestHarness.AssertAllZero(block);

        // Unmute row only -> column mute still silences output.
        h.Controller.SetRowMute(srcId, false);
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual("列でミュート中", h.Controller.GetSnapshot().Cells[(srcId, dstId)].ExternalMuteReason);
        for (int b = 0; b < 4; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.5f, Block));
            h.CurrentTimer.StepOneBlock();
            outH.Queue.Read(block);
        }
        TestHarness.AssertAllZero(block);

        // Unmute column -> arrives at 60% of 0.5 = 0.30!
        h.Controller.SetColumnMute(dstId, false);
        h.Controller.WaitForReconcileIdle();
        for (int b = 0; b < 6; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.5f, Block));
            h.CurrentTimer.StepOneBlock();
            outH.Queue.Read(block);
        }
        Assert.AreEqual(0.30f, block[0], 1e-4f);

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C04_LockedCellBlocksVolumeChangesOnlyWhileAllowingMuteListenAndStopAll()
    {
        using var h = new TestHarness();
        int srcId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int dstId = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        _ = h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "ヘッドホン", DestinationKind.Ear, false));

        h.Controller.SetCellVolume(srcId, dstId, 75);
        h.Controller.ToggleCellLock(srcId, dstId);

        // Volume operations must be blocked while locked.
        h.Controller.SetCellVolume(srcId, dstId, 150);
        h.Controller.AdjustCellVolume(srcId, dstId, 10);
        h.Controller.ResetCellVolume(srcId, dstId);
        Assert.AreEqual(75, h.Controller.GetSnapshot().Cells[(srcId, dstId)].VolumePercent);

        // Mute, Listen, and StopAll still work.
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        h.Controller.ToggleCellMute(srcId, dstId);
        Assert.IsFalse(h.Controller.GetSnapshot().Cells[(srcId, dstId)].CellMuted);

        ActionResult listenRes = h.Controller.ToggleListenCell(srcId, dstId);
        Assert.IsTrue(listenRes.Succeeded);
        Assert.AreEqual(ListeningKind.Cell, h.Controller.GetSnapshot().Listening.Kind);

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, h.Controller.GetSnapshot().Mode);
        Assert.AreEqual(75, h.Controller.GetSnapshot().Cells[(srcId, dstId)].VolumePercent);
    }

    [TestMethod]
    public void C05_ModeTransitionsAcrossStoppedCheckingSendingIncludingListeningKeepExpectedOutputs()
    {
        using var h = new TestHarness();
        int srcId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int vmicId = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int earId = h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "ヘッドホン", DestinationKind.Ear, false)).ExistingId!.Value;

        h.Controller.SetCellMute(srcId, vmicId, false);
        h.Controller.SetCellMute(srcId, earId, false);

        // Stopped -> Checking: Ear registered, VirtualMic NOT registered.
        h.Controller.StartCheck();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        Assert.AreEqual(AppMode.Checking, h.Controller.GetSnapshot().Mode);
        Assert.IsNotNull(h.Outputs.LatestFor("ear-1"));
        Assert.IsNull(h.Outputs.LatestFor("vmic-1"));

        // Start listening in Checking, then Checking -> Sending: Ear stays registered (no duplicate add), VirtualMic added, listening continues!
        Assert.IsTrue(h.Controller.ToggleListenCell(srcId, vmicId).Succeeded);
        h.Controller.WaitForReconcileIdle();
        int earCreateCountBeforeSend = h.Outputs.Created.Count(o => o.DeviceId == "ear-1");

        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, h.Controller.GetSnapshot().Mode);
        Assert.AreEqual(ListeningKind.Cell, h.Controller.GetSnapshot().Listening.Kind);
        Assert.AreEqual(earCreateCountBeforeSend, h.Outputs.Created.Count(o => o.DeviceId == "ear-1"));
        FakeOutputHandle vmicOut = h.Outputs.LatestFor("vmic-1")!;
        Assert.IsNotNull(vmicOut);

        // Feed audio so VirtualMic queue has non-zero audio.
        FakeCaptureHandle cap = h.Captures.LatestFor("mic:mic-1")!;
        cap.WriteAudio(TestHarness.MakeConstant(0.4f, 960));
        for (int b = 0; b < 5; b++)
        {
            cap.WriteAudio(TestHarness.MakeConstant(0.4f, Block));
            h.CurrentTimer.StepOneBlock();
        }
        Assert.IsGreaterThan(0, vmicOut.Queue.Stats.QueuedFrames);

        // Sending -> Checking (StopSend): VirtualMic immediately removed & silent; Ear & listening continue!
        h.Controller.StopSend();
        h.Controller.WaitForReconcileIdle();

        Assert.AreEqual(AppMode.Checking, h.Controller.GetSnapshot().Mode);
        Assert.AreEqual(ListeningKind.Cell, h.Controller.GetSnapshot().Listening.Kind);
        var vmicBlock = new float[Block];
        Array.Fill(vmicBlock, 99f);
        vmicOut.Queue.Read(vmicBlock);
        TestHarness.AssertAllZero(vmicBlock);

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, h.Controller.GetSnapshot().Mode);
        Assert.AreEqual(ListeningKind.None, h.Controller.GetSnapshot().Listening.Kind);
    }

    [TestMethod]
    public void C06_LostOrFailedSourceAndDestinationNeverAutoRestartEvenAfterStopAndRestart()
    {
        using var h = new TestHarness();
        int appRowId = h.Controller.AddAppSource(new PlayingApp(new ProcessKey(100, 1000), "chat.exe")).ExistingId!.Value;
        int micRowId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int vmic1Id = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int vmic2Id = h.Controller.AddDestination(new OutputDeviceInfo("vmic-2", "通話Bへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;

        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        FakeCaptureHandle appCap = h.Captures.LatestFor("app:100:1000")!;
        FakeCaptureHandle micCap = h.Captures.LatestFor("mic:mic-1")!;
        FakeOutputHandle vmic1 = h.Outputs.LatestFor("vmic-1")!;
        FakeOutputHandle vmic2 = h.Outputs.LatestFor("vmic-2")!;

        // Simulate Lost on appRow and Failed on vmic1.
        appCap.SimulateLost();
        vmic1.SimulateFailed();
        h.Controller.Poll();
        h.Controller.WaitForReconcileIdle();

        AppSnapshot snap = h.Controller.GetSnapshot();
        Assert.AreEqual(CaptureState.Lost, snap.Sources.First(s => s.Id == appRowId).RuntimeState);
        Assert.AreEqual(CaptureState.Running, snap.Sources.First(s => s.Id == micRowId).RuntimeState);
        Assert.AreEqual(CaptureState.Failed, snap.Destinations.First(d => d.Id == vmic1Id).RuntimeState);
        Assert.AreEqual(CaptureState.Running, snap.Destinations.First(d => d.Id == vmic2Id).RuntimeState);

        // Same-name app appears in catalog, stop and restart -> lost/failed row & col MUST NOT auto-restart!
        h.SourceCatalog.Apps.Add(new PlayingApp(new ProcessKey(200, 2000), "chat.exe"));
        int appCapCountBefore = h.Captures.Created.Count(c => c.Tag.StartsWith("app:", StringComparison.Ordinal));
        int vmic1CountBefore = h.Outputs.Created.Count(o => o.DeviceId == "vmic-1");

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();

        Assert.AreEqual(appCapCountBefore, h.Captures.Created.Count(c => c.Tag.StartsWith("app:", StringComparison.Ordinal)));
        Assert.AreEqual(vmic1CountBefore, h.Outputs.Created.Count(o => o.DeviceId == "vmic-1"));
        Assert.AreEqual(CaptureState.Lost, h.Controller.GetSnapshot().Sources.First(s => s.Id == appRowId).RuntimeState);
        Assert.AreEqual(CaptureState.Failed, h.Controller.GetSnapshot().Destinations.First(d => d.Id == vmic1Id).RuntimeState);

        // Explicit reselect resumes them.
        Assert.IsTrue(h.Controller.ReselectSourceToApp(appRowId, new PlayingApp(new ProcessKey(200, 2000), "chat.exe")).Succeeded);
        Assert.IsTrue(h.Controller.ReselectDestination(vmic1Id, new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).Succeeded);
        h.Controller.WaitForReconcileIdle();
        h.Controller.Poll();

        Assert.AreEqual(CaptureState.Running, h.Controller.GetSnapshot().Sources.First(s => s.Id == appRowId).RuntimeState);
        Assert.AreEqual(CaptureState.Running, h.Controller.GetSnapshot().Destinations.First(d => d.Id == vmic1Id).RuntimeState);
        Assert.IsNotNull(micCap);
        Assert.IsNotNull(vmic2);

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C07_AssigningDuringSendingForcesMuteUntilUnmutedWhileStoppedAndCheckingPreserveMute()
    {
        using var h = new TestHarness();
        // Prepare a preset with an unassigned App row (unmuted cell to vmic-1!)
        string presetJson = PresetSerializer.Serialize(new PresetData(
            "座談会",
            true,
            [
                new PresetSourceData("通話Aの声", SourceKind.App, false, null, "chat.exe"),
                new PresetSourceData("マイク", SourceKind.Microphone, false, "mic-1", null)
            ],
            [
                new PresetDestinationData("通話Bへ", DestinationKind.VirtualMic, false, "vmic-1", null)
            ],
            [
                new PresetCellData(0, 0, 100, false, false),
                new PresetCellData(1, 0, 100, false, false)
            ]));
        h.Presets.Seed("座談会", presetJson);
        h.SourceCatalog.Microphones.Add(new Microphone("mic-1", "マイク"));
        h.DestCatalog.VirtualMics.Add(new OutputDeviceInfo("vmic-1", "通話Bへ", DestinationKind.VirtualMic, false));

        // 1. Load preset (Stopped): assign in Stopped -> RowMuted stays false.
        h.Controller.LoadPresetAsync("座談会").Wait(TimeSpan.FromSeconds(5));
        int appRowId = h.Controller.GetSnapshot().Sources[0].Id;
        int micRowId = h.Controller.GetSnapshot().Sources[1].Id;
        int vmicId = h.Controller.GetSnapshot().Destinations[0].Id;

        Assert.IsTrue(h.Controller.ReselectSourceToApp(appRowId, new PlayingApp(new ProcessKey(101, 1000), "chat.exe")).Succeeded);
        Assert.IsFalse(h.Controller.GetSnapshot().Sources[0].RowMuted);

        // 2. Enter Checking: reselect running row -> RowMuted stays false.
        h.Controller.StartCheck();
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ReselectSourceToApp(appRowId, new PlayingApp(new ProcessKey(102, 1000), "chat.exe")).Succeeded);
        Assert.IsFalse(h.Controller.GetSnapshot().Sources[0].RowMuted);

        // 3. Reload preset and enter Sending with unassigned app row, then assign -> RowMuted MUST become true & output silent!
        h.Controller.LoadPresetAsync("座談会").Wait(TimeSpan.FromSeconds(5));
        h.Controller.WaitForReconcileIdle();
        appRowId = h.Controller.GetSnapshot().Sources[0].Id;
        micRowId = h.Controller.GetSnapshot().Sources[1].Id;
        vmicId = h.Controller.GetSnapshot().Destinations[0].Id;

        h.Controller.SetRowMute(micRowId, true); // isolate appRow
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        Assert.IsTrue(h.Controller.ReselectSourceToApp(appRowId, new PlayingApp(new ProcessKey(103, 1000), "chat.exe")).Succeeded);
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.GetSnapshot().Sources.First(s => s.Id == appRowId).RowMuted);

        FakeCaptureHandle appCap = h.Captures.LatestFor("app:103:1000")!;
        FakeOutputHandle vmicOut = h.Outputs.LatestFor("vmic-1")!;
        appCap.WriteAudio(TestHarness.MakeConstant(0.6f, 960));
        var block = new float[Block];
        for (int b = 0; b < 5; b++)
        {
            appCap.WriteAudio(TestHarness.MakeConstant(0.6f, Block));
            h.CurrentTimer.StepOneBlock();
            vmicOut.Queue.Read(block);
            TestHarness.AssertAllZero(block);
        }

        // 4. Reselecting a running row during Sending also forces RowMuted = true.
        h.Controller.SetRowMute(appRowId, false);
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ReselectSourceToApp(appRowId, new PlayingApp(new ProcessKey(104, 1000), "chat.exe")).Succeeded);
        Assert.IsTrue(h.Controller.GetSnapshot().Sources.First(s => s.Id == appRowId).RowMuted);

        // 5. Reselecting a lost row during Sending also forces RowMuted = true.
        h.Controller.WaitForReconcileIdle();
        h.Controller.SetRowMute(appRowId, false);
        h.Captures.LatestFor("app:104:1000")!.SimulateLost();
        h.Controller.Poll();
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.ReselectSourceToApp(appRowId, new PlayingApp(new ProcessKey(105, 1000), "chat.exe")).Succeeded);
        Assert.IsTrue(h.Controller.GetSnapshot().Sources.First(s => s.Id == appRowId).RowMuted);

        // 6. Reselecting a destination column during Sending forces ColumnMuted = true.
        Assert.IsFalse(h.Controller.GetSnapshot().Destinations.First(d => d.Id == vmicId).ColumnMuted);
        Assert.IsTrue(h.Controller.ReselectDestination(vmicId, new OutputDeviceInfo("vmic-1", "通話Bへ", DestinationKind.VirtualMic, false)).Succeeded);
        Assert.IsTrue(h.Controller.GetSnapshot().Destinations.First(d => d.Id == vmicId).ColumnMuted);

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C08_StopAllWhileStartBlockedReturnsImmediatelySilencesOutputsAndHandlesRestartAndCancelDuringStop()
    {
        // Part A: Capture Start blocked while already-running output is active -> mute + delete + StopAll returns immediately & silences output!
        {
            using var cap2Entered = new ManualResetEventSlim(false);
            using var cap2Release = new ManualResetEventSlim(false);
            using var h = new TestHarness(preConfigure: harness =>
            {
                harness.Captures.Configure = c =>
                {
                    if (c.Tag == "mic:mic-2")
                    {
                        c.StartEntered = cap2Entered;
                        c.BlockInStart = cap2Release;
                    }
                };
            });

            int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1")).ExistingId!.Value;
            int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
            h.Controller.SetCellMute(s1, v1, false);

            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            h.CurrentTimer.WaitForWorkerWaiting(1);

            FakeCaptureHandle cap1 = h.Captures.LatestFor("mic:mic-1")!;
            FakeOutputHandle out1 = h.Outputs.LatestFor("vmic-1")!;
            cap1.WriteAudio(TestHarness.MakeConstant(0.5f, 960));
            for (int b = 0; b < 5; b++)
            {
                cap1.WriteAudio(TestHarness.MakeConstant(0.5f, Block));
                h.CurrentTimer.StepOneBlock();
            }
            Assert.IsGreaterThan(0, out1.Queue.Stats.QueuedFrames);

            // Add mic-2 whose Start() blocks!
            int s2 = h.Controller.AddMicrophoneSource(new Microphone("mic-2", "マイク2")).ExistingId!.Value;
            Assert.IsTrue(cap2Entered.Wait(TimeSpan.FromSeconds(5)));

            // While mic-2 Start() is blocked: mute s1, delete s2, and StopAll -> ALL return immediately (never block!).
            h.Controller.SetCellMute(s1, v1, true);
            h.Controller.RemoveSource(s2);
            h.Controller.StopAll();

            // Wait for MixEngine.Stop on stop thread while mic-2 is STILL blocked in Start()!
            Assert.IsTrue(SpinWait.SpinUntil(() => h.CurrentEngine.Status.State == EngineState.Stopped, 5_000));
            var block = new float[Block];
            Array.Fill(block, 99f);
            out1.Queue.Read(block);
            TestHarness.AssertAllZero(block);

            // Release blocked mic-2 Start() -> must NOT remain running, and mute/delete remain in target!
            cap2Release.Set();
            h.Controller.WaitForReconcileIdle();

            FakeCaptureHandle cap2 = h.Captures.LatestFor("mic:mic-2")!;
            Assert.IsGreaterThanOrEqualTo(1, cap2.StopCalls);
            Assert.AreEqual(EngineState.Stopped, h.CurrentEngine.Status.State);
            AppSnapshot snap = h.Controller.GetSnapshot();
            Assert.AreEqual(1, snap.Sources.Count);
            Assert.IsTrue(snap.Cells[(s1, v1)].CellMuted);
        }

        // Part B: MixEngine.Start blocked -> StopAll returns immediately; once unblocked engine stops.
        {
            using var openEntered = new ManualResetEventSlim(false);
            using var openRelease = new ManualResetEventSlim(false);
            using var h = new TestHarness(preConfigure: harness =>
            {
                harness.ConfigureTimer = t =>
                {
                    t.TryOpenEntered = openEntered;
                    t.BlockInTryOpen = openRelease;
                };
            });

            h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1"));
            h.Controller.StartCheck();
            Assert.IsTrue(openEntered.Wait(TimeSpan.FromSeconds(5)));

            h.Controller.StopAll(); // returns immediately without waiting for openRelease!
            openRelease.Set();
            h.Controller.WaitForReconcileIdle();

            Assert.AreEqual(AppMode.Stopped, h.Controller.GetSnapshot().Mode);
            Assert.AreEqual(EngineState.Stopped, h.CurrentEngine.Status.State);
        }

        // Part C: StartSend pressed BEFORE StopAll finishes -> waits for StopAll then starts cleanly;
        // pressing StopAll a second time before StopAll finishes cancels the pending StartSend!
        {
            using var stopEntered = new ManualResetEventSlim(false);
            using var stopRelease = new ManualResetEventSlim(false);
            int capCreateNum = 0;
            using var h = new TestHarness(preConfigure: harness =>
            {
                harness.Captures.Configure = c =>
                {
                    if (Interlocked.Increment(ref capCreateNum) == 1)
                    {
                        c.StopEntered = stopEntered;
                        c.BlockInStop = stopRelease;
                    }
                };
            });

            int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1")).ExistingId!.Value;
            int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
            h.Controller.SetCellMute(s1, v1, false);

            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            h.CurrentTimer.WaitForWorkerWaiting(1);

            // Start StopAll (blocked inside cap #1 Stop)
            h.Controller.StopAll();
            Assert.IsTrue(stopEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(h.Controller.GetSnapshot().IsStopping);

            // Press StartSend while StopAll is still running -> must NOT start cap #2 until stopRelease!
            h.Controller.StartSend();
            Assert.AreEqual(1, h.Captures.Created.Count);

            // Release old stop -> now StartSend proceeds and is NOT stopped by the old stop!
            stopRelease.Set();
            h.Controller.WaitForReconcileIdle();

            Assert.AreEqual(AppMode.Sending, h.Controller.GetSnapshot().Mode);
            Assert.AreEqual(EngineState.Running, h.CurrentEngine.Status.State);
            FakeCaptureHandle newCap = h.Captures.Created.Last();
            Assert.AreEqual(CaptureState.Running, newCap.Status.State);
            Assert.AreEqual(0, newCap.StopCalls);

            // Now test canceling pending StartSend with a second StopAll while stop is in flight!
            using var stopEntered2 = new ManualResetEventSlim(false);
            using var stopRelease2 = new ManualResetEventSlim(false);
            newCap.StopEntered = stopEntered2;
            newCap.BlockInStop = stopRelease2;

            h.Controller.StopAll();
            Assert.IsTrue(stopEntered2.Wait(TimeSpan.FromSeconds(5)));
            h.Controller.StartSend();
            h.Controller.StopAll(); // cancels pending StartSend!
            stopRelease2.Set();
            h.Controller.WaitForReconcileIdle();

            Assert.AreEqual(AppMode.Stopped, h.Controller.GetSnapshot().Mode);
            Assert.AreEqual(EngineState.Stopped, h.CurrentEngine.Status.State);
        }
    }

    [TestMethod]
    public void C09_ThousandConsecutiveVolumeChangesCoalesceToLastValueWithoutQueueBacklog()
    {
        using var pauseGate = new ManualResetEventSlim(false);
        using var h = new TestHarness(onBeforeReconcileStep: () => pauseGate.Wait());

        int srcId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int dstId = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        h.Controller.SetCellMute(srcId, dstId, false);

        pauseGate.Set();
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);

        int planApplies = 0;
        h.OnEnginePlanApply = () => Interlocked.Increment(ref planApplies);

        // Pause reconciler and issue 1,000 consecutive volume changes!
        pauseGate.Reset();
        for (int i = 0; i < 1_000; i++)
            h.Controller.SetCellVolume(srcId, dstId, (i % 41) * 5);
        h.Controller.SetCellVolume(srcId, dstId, 135);

        pauseGate.Set();
        h.Controller.WaitForReconcileIdle();
        h.CurrentTimer.StepOneBlock();

        Assert.AreEqual(135, h.Controller.GetSnapshot().Cells[(srcId, dstId)].VolumePercent);
        Assert.IsLessThanOrEqualTo(2, Volatile.Read(ref planApplies), "Volume updates must coalesce rather than queuing 1,000 engine plans.");

        h.Controller.StopAll();
        h.Controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void C10_EngineFailureAndTimeoutStopAllCapturesPreventAutoRestartAndRecoverWithFreshComponents()
    {
        // Case A: Runtime engine exception -> Error, all captures stopped, no auto-restart, ReturnToStopped rebuilds fresh engine.
        {
            using var h = new TestHarness();
            int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1")).ExistingId!.Value;
            int v1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
            h.Controller.SetCellMute(s1, v1, false);

            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            h.CurrentTimer.WaitForWorkerWaiting(1);

            FakeCaptureHandle cap = h.Captures.LatestFor("mic:mic-1")!;
            MixEngine firstEngine = h.CurrentEngine;

            h.CurrentTimer.FailNextWait(unchecked((int)0x80004005));
            Assert.IsTrue(SpinWait.SpinUntil(() => firstEngine.Status.State == EngineState.Failed, 5_000));

            h.Controller.Poll();
            h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

            AppSnapshot errSnap = h.Controller.GetSnapshot();
            Assert.AreEqual(AppMode.Error, errSnap.Mode);
            Assert.AreEqual(1, cap.StopCalls);

            // Does not auto-restart; ReturnToStopped creates fresh MixEngine and stays Stopped.
            h.Controller.ReturnToStoppedFromError();
            Assert.AreEqual(AppMode.Stopped, h.Controller.GetSnapshot().Mode);
            Assert.AreNotSame(firstEngine, h.CurrentEngine);

            // Can cleanly start again with the fresh engine!
            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            Assert.AreEqual(AppMode.Sending, h.Controller.GetSnapshot().Mode);
            Assert.AreEqual(EngineState.Running, h.CurrentEngine.Status.State);

            h.Controller.StopAll();
            h.Controller.WaitForReconcileIdle();
        }

        // Case B: MixEngine.Stop times out -> Error, ReturnToStopped creates fresh unpoisoned MixEngine!
        {
            using var h = new TestHarness(preConfigure: harness =>
            {
                harness.EngineStopTimeout = TimeSpan.FromMilliseconds(80);
            });

            h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1"));
            h.Controller.StartCheck();
            h.Controller.WaitForReconcileIdle();
            h.CurrentTimer.WaitForWorkerWaiting(1);

            FakeEngineTimer hungTimer = h.CurrentTimer;
            hungTimer.IgnoreStop = true;

            h.Controller.StopAll();
            h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

            Assert.AreEqual(AppMode.Error, h.Controller.GetSnapshot().Mode);
            h.Controller.ReturnToStoppedFromError();
            Assert.AreEqual(AppMode.Stopped, h.Controller.GetSnapshot().Mode);

            // Release old timer for clean shutdown, and verify fresh engine starts cleanly.
            hungTimer.ReleaseHang();
            h.Controller.StartCheck();
            h.Controller.WaitForReconcileIdle();
            Assert.AreEqual(AppMode.Checking, h.Controller.GetSnapshot().Mode);

            h.Controller.StopAll();
            h.Controller.WaitForReconcileIdle();
        }
    }
}
