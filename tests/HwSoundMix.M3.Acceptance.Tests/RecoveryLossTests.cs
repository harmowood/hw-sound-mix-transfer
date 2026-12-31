using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryLossTests
{
    [TestMethod]
    [DataRow("m1", false)]
    [DataRow("v1", false)]
    [DataRow("e1", false)]
    [DataRow("m1", true)]
    [DataRow("v1", true)]
    [DataRow("e1", true)]
    public void LossSurvivesSameIdReturn(string id, bool beforePoll)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        Ok(r.Ui.ToggleListenCell(r.A, r.V));
        r.Sound("e1", .25f);
        r.Sound("v1", .25f);
        r.Ui.Poll();
        var lost = r[id];
        // A different default is first in the list. The original ID returns later.
        r.Mics = [Mic(3) with { Name = Mic(1).Name }, Mic(2)];
        r.Ears = [Ear(2) with { Name = Ear(1).Name }];
        r.Virtuals = [Virtual(3) with { Name = Virtual(1).Name }, Virtual(2)];
        lost.State = CaptureState.Lost;
        if (beforePoll) r.Ui.StopAll();
        else r.Ui.Poll();
        r.Idle();
        Assert.AreEqual(1, lost.Stops);
        Assert.AreEqual(ListeningTarget.None, r.S.Listening);
        var state = lost.Input ? r.S.Sources[0].RuntimeState :
            r.S.Destinations.Single(d => d.Target.DeviceId == id).RuntimeState;
        Assert.AreEqual(CaptureState.Lost, state);
        if (!beforePoll)
        {
            Assert.IsTrue(r.Parts.Where(p => p != lost).All(p => p.Stops == 0));
            if (lost.Input) r.Sound("v1", 0);
            else Level(lost.Read(), 0);
            if (id == "e1") r.Sound("v2", .25f);
            else r.Sound("e1", -.125f);
            r.Ui.StopAll();
            r.Idle();
        }
        r.Mics = [.. r.Mics, Mic(1)];
        r.Ears = [.. r.Ears, Ear(1)];
        r.Virtuals = [.. r.Virtuals, Virtual(1)];
        r.Start();
        r.Ui.Poll();
        r.Idle();
        Assert.AreEqual(1, r.Creates(id));
        Assert.AreEqual(0, r.Creates("m3") + r.Creates("e2") + r.Creates("v3"));
        if (lost.Input) r.Sound("v1", 0);
        else Level(lost.Read(), 0);
    }

    [TestMethod]
    [DataRow("exit")]
    [DataRow("same-name")]
    [DataRow("reused-pid")]
    [DataRow("child")]
    public void ProcessIdentityMustBeReselected(string change)
    {
        using var r = new RecoveryRig();
        r.Table();
        var app = Call(1);
        Ok(r.Ui.ReselectSourceToApp(r.A, app));
        r.Start();
        r.Sound("v1", .25f);
        var old = r[app.Key.ToString()];
        r.Apps = change switch
        {
            "exit" => [],
            "same-name" => [Call(2)],
            "reused-pid" => [app with { Key = app.Key with { StartTime = app.Key.StartTime + 1 } }],
            "child" => [Call(3) with { Name = "child.exe" }],
            _ => throw new ArgumentException()
        };
        Assert.IsFalse(r.Apps.Any(a => a.Key == app.Key));
        old.State = CaptureState.Lost;
        r.Ui.Poll();
        r.Sound("v1", 0);
        r.Sound("e1", -.125f);
        Assert.AreEqual(1, old.Stops);
        Assert.AreEqual(0, r["m2"].Stops);
        r.Ui.StopAll();
        r.Idle();
        r.Start();
        r.Sound("v1", 0);
        Assert.AreEqual(1, r.Parts.Count(p => p.Input && p.Id != "m2"));
        Assert.IsTrue(r.S.Sources[0].NeedsReselect);
        if (r.Apps.Length != 0)
        {
            Ok(r.Ui.ReselectSourceToApp(r.A, r.Apps[0]));
            r.Sound("v1", 0);
            r.Ui.SetRowMute(r.A, false);
            r.Sound("v1", .25f);
            Assert.AreEqual(1, r.Creates(r.Apps[0].Key.ToString()));
        }
    }

    [TestMethod]
    [DataRow(AppMode.Stopped, false, false)]
    [DataRow(AppMode.Stopped, true, false)]
    [DataRow(AppMode.Checking, false, false)]
    [DataRow(AppMode.Checking, true, false)]
    [DataRow(AppMode.Sending, false, false)]
    [DataRow(AppMode.Sending, true, false)]
    [DataRow(AppMode.Sending, false, true)]
    [DataRow(AppMode.Sending, true, true)]
    public async Task ReselectAndDeliverStalePoll(AppMode mode, bool column, bool removing)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start(mode);
        Pause? stale = null, detach = null;
        Task poll = Task.CompletedTask;
        if (mode == AppMode.Sending || mode == AppMode.Checking && !column)
        {
            string id = column ? "v1" : "m1";
            if (mode == AppMode.Sending) r.Sound("v1", .25f);
            stale = r.Hold("status:" + id);
            r[id].State = CaptureState.Lost;
            poll = Run(r.Ui.Poll);
            stale.Wait();
        }
        if (removing)
        {
            detach = r.Hold("remove");
            r.Ui.StopSend();
            detach.Wait();
        }
        Ok(column ? r.Ui.ReselectDestination(r.V, Virtual(3)) : r.Ui.ReselectSourceToMicrophone(r.A, Mic(3)));
        bool mute = mode == AppMode.Sending;
        Assert.AreEqual(mute, column ? r.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).ColumnMuted : r.S.Sources[0].RowMuted);
        Assert.IsFalse(r.S.Cells[(r.A, r.V)].CellMuted);
        detach?.Release();
        stale?.Release();
        await poll.WaitAsync(Watchdog);
        r.Idle();
        if (r.S.Mode != AppMode.Sending) r.Start();
        string output = column ? "v3" : "v1";
        r.Sound(output, mute ? 0 : .25f);
        if (column) r.Ui.SetColumnMute(r.V, false);
        else r.Ui.SetRowMute(r.A, false);
        r.Sound(output, .25f);
        Assert.AreEqual(1, r.Creates(column ? "v3" : "m3"));
    }

    [TestMethod]
    public void PreviewUndoExcludesRestoredRowAndEmptyTargetsAutoStopPreservingUndoAndNotice()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Ui.SetRowMute(r.A, true);
        r.Ui.SetCellVolume(r.A, r.V, 140);
        r.Ui.ToggleCellLock(r.A, r.V);
        r.Start(AppMode.Preview);
        Assert.AreEqual(1, r.Creates("m1"));
        Assert.AreEqual(1, r.Creates("m2"));

        // Delete row A and Undo during Preview -> restored row has all cells muted, row mute/vol/lock kept, NOT captured!
        r.Ui.RemoveSource(r.A);
        r.Idle();
        Assert.AreEqual(AppMode.Preview, r.S.Mode);
        Ok(r.Ui.Undo());
        r.Idle();

        var restored = r.S.Sources.Single(s => s.Target.MicrophoneId == "m1");
        Assert.IsTrue(restored.RowMuted);
        var cellAV = r.S.Cells[(restored.Id, r.V)];
        Assert.IsTrue(cellAV.CellMuted);
        Assert.AreEqual(140, cellAV.VolumePercent);
        Assert.IsTrue(cellAV.Locked);
        Assert.AreEqual(CaptureState.Stopped, restored.RuntimeState);
        Assert.AreEqual("未取得", restored.StatusText);
        Assert.AreEqual(1, r.Creates("m1"), "Undo-restored row must not be re-captured during the same Preview.");

        // Remove the ONLY remaining eligible row (B) -> Preview auto-stops to Stopped, preserving undoRecord!
        r.Ui.RemoveSource(r.B);
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.IsTrue(r.S.CanUndo, "Auto-stop on deleting last preview source must preserve undoRecord.");

        // Next explicit StartPreview clears preview exclusion so restored row A is now captured!
        r.Start(AppMode.Preview);
        Assert.AreEqual(2, r.Creates("m1"));

        // Lose the last eligible row (A) -> Preview auto-stops to Stopped, keeping Lost state and notice!
        r["m1"].State = CaptureState.Lost;
        r.Ui.Poll();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(CaptureState.Lost, r.S.Sources.Single(s => s.Id == restored.Id).RuntimeState);
        Assert.IsFalse(r.S.CanStartPreview);
    }

    [TestMethod]
    public void ReselectWhileCaptureStartPendingWaitsForOldInputToCloseBeforeStartingNewInput()
    {
        using var r = new RecoveryRig();
        var addA = r.Ui.AddMicrophoneSource(Mic(1));
        Ok(addA);
        int rowId = addA.ExistingId!.Value;

        var startHold = r.Hold("start:m1");
        var stopHold = r.Hold("stop:m1");
        try
        {
            r.Ui.StartPreview();
            startHold.Wait();
            var oldM1 = r["m1"];

            // Reselect the same row to Mic(2) while Mic(1) Start() is still pending.
            Ok(r.Ui.ReselectSourceToMicrophone(rowId, Mic(2)));

            // Trigger a reconcile pass while Mic(1) is still held -> Mic(2) MUST NOT start yet!
            var reconcileHit = r.Hold("reconcile");
            r.Ui.SetRowMute(rowId, true);
            reconcileHit.Wait();
            reconcileHit.Release();
            Assert.AreEqual(0, r.Creates("m2"), "New input must not start while old input Start() is still pending.");

            // Allow Mic(1) Start() to finish, but hold in Stop() -> Mic(2) STILL MUST NOT start!
            startHold.Release();
            stopHold.Wait();
            Assert.AreEqual(0, r.Creates("m2"), "New input must not start before old input Stop() and Dispose() finish.");

            // Release Mic(1) Stop() -> once old input closes and disposes, Mic(2) starts cleanly!
            stopHold.Release();
            r.Idle();
            Assert.AreEqual(1, oldM1.Stops);
            Assert.AreEqual(1, oldM1.Disposals);
            Assert.AreEqual(1, r.Creates("m2"));
            Assert.AreEqual(CaptureState.Running, r["m2"].State);
            Assert.AreEqual(AppMode.Preview, r.S.Mode);

            // Directly verify event ordering: old input Dispose completed strictly before new input Create!
            string[] events = r.Events.ToArray();
            int disposeM1 = Array.IndexOf(events, "dispose:m1");
            int createM2 = Array.IndexOf(events, "create:m2");
            Assert.IsGreaterThanOrEqualTo(0, disposeM1);
            Assert.IsGreaterThanOrEqualTo(0, createM2);
            Assert.IsLessThan(createM2, disposeM1, "Old input must finish disposing before new input is created.");
        }
        finally
        {
            startHold.Release();
            stopHold.Release();
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ReselectOldInputUnconfirmedTimeoutCancelsPendingNewVersionAndStaysZeroAfterLateSuccess(bool whileStarting)
    {
        using var r = new RecoveryRig();
        var addA = r.Ui.AddMicrophoneSource(Mic(1));
        Ok(addA);
        int rowId = addA.ExistingId!.Value;

        Pause? startHold = whileStarting ? r.Hold("start:m1") : null;
        var stopHold = r.Hold("stop:m1");
        try
        {
            if (whileStarting)
            {
                r.Ui.StartPreview();
                startHold!.Wait();
            }
            else
            {
                r.Start(AppMode.Preview);
            }

            var oldM1 = r["m1"];

            // Reselect the same row from Mic(1) to Mic(2) while Mic(1) cannot confirm Stop().
            Ok(r.Ui.ReselectSourceToMicrophone(rowId, Mic(2)));
            startHold?.Release();
            stopHold.Wait();
            Until(() => r.Ui.IsQueueStopComplete(oldM1));
            Assert.AreEqual(0, r.Creates("m2"), "New input must not start while old input Stop() is pending.");

            // Expire the 5-second stop deadline -> Mic(1) becomes Unconfirmed; Mic(2) must NOT start!
            r.Advance(5000);
            r.Idle();

            Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(oldM1));
            Assert.IsTrue(r.S.HasUnconfirmedInputs);
            Assert.AreEqual(0, r.Creates("m2"), "New version (Mic 2) must not auto-start after old version timed out Unconfirmed.");
            var rowAfterTimeout = r.S.Sources.Single(s => s.Id == rowId);
            Assert.AreEqual(CaptureState.Failed, rowAfterTimeout.RuntimeState);
            Assert.AreEqual("取得できません。選び直してください", rowAfterTimeout.StatusText);
            Assert.AreEqual(AppMode.Stopped, r.S.Mode, "Preview with 0 remaining eligible sources must auto-stop.");

            // Late normal completion of Mic(1): still must NOT auto-start Mic(2) until explicit reselect!
            stopHold.Release();
            Until(() => oldM1.Disposals == 1 && !r.S.HasUnconfirmedInputs);
            r.Idle();

            Assert.AreEqual(0, r.Creates("m2"), "Late normal completion must not auto-start Mic(2).");
            Assert.AreEqual(CaptureState.Failed, r.S.Sources.Single(s => s.Id == rowId).RuntimeState);
            Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        }
        finally
        {
            startHold?.Release();
            stopHold.Release();
        }
    }

    [TestMethod]
    [DataRow("undo")]
    [DataRow("direct-add-mic")]
    [DataRow("direct-add-app")]
    public void UndoAndDirectAddDuringNormalDetachDoNotBecomePermanentFailure(string scenario)
    {
        using var r = new RecoveryRig();
        var app = Call(1);
        r.Apps = [app];
        Ok(r.Ui.AddMicrophoneSource(Mic(1)));
        r.Start(AppMode.Preview);
        Assert.AreEqual(CaptureState.Running, r["m1"].State);

        string key = scenario == "direct-add-app" ? app.Key.ToString() : "m2";
        var startHold = r.Hold("start:" + key);
        try
        {
            var add2 = scenario == "direct-add-app"
                ? r.Ui.AddAppSource(app)
                : r.Ui.AddMicrophoneSource(Mic(2));
            Ok(add2);
            int row2Id = add2.ExistingId!.Value;
            startHold.Wait();
            var oldPart = r[key];

            // Delete while Start() is pending -> normal detach (NOT unconfirmed!).
            r.Ui.RemoveSource(row2Id);

            int targetRowId;
            if (scenario == "undo")
            {
                Ok(r.Ui.Undo());
                targetRowId = row2Id;
            }
            else if (scenario == "direct-add-mic")
            {
                var readd = r.Ui.AddMicrophoneSource(Mic(2));
                Ok(readd);
                targetRowId = readd.ExistingId!.Value;
            }
            else
            {
                var readd = r.Ui.AddAppSource(app);
                Ok(readd);
                targetRowId = readd.ExistingId!.Value;
            }

            // Must NOT become permanently Failed or trigger HasUnconfirmedInputs, and must NOT double-open!
            var rowDuringDetach = r.S.Sources.Single(s => s.Id == targetRowId);
            Assert.AreEqual(CaptureState.Stopped, rowDuringDetach.RuntimeState);
            Assert.AreEqual("未取得", rowDuringDetach.StatusText);
            Assert.IsFalse(r.S.HasUnconfirmedInputs);
            Assert.AreEqual(1, r.Creates(key), "Must not create duplicate capture while normal detach is pending.");

            // Let the detached old capture finish normally.
            startHold.Release();
            r.Idle();
            Assert.AreEqual(1, oldPart.Stops);
            Assert.AreEqual(1, oldPart.Disposals);
            Assert.IsFalse(r.S.HasUnconfirmedInputs);

            if (scenario == "undo")
            {
                // Preview Undo keeps restored row excluded (Stopped / 未取得, NOT Failed), and next explicit StartPreview captures it!
                var afterDetach = r.S.Sources.Single(s => s.Id == targetRowId);
                Assert.AreEqual(CaptureState.Stopped, afterDetach.RuntimeState);
                Assert.AreEqual("未取得", afterDetach.StatusText);
                Assert.AreEqual(1, r.Creates(key));

                r.Ui.StopAll();
                r.Idle();
                r.Start(AppMode.Preview);
                Assert.AreEqual(2, r.Creates(key));
                Assert.AreEqual(CaptureState.Running, r[key].State);
            }
            else
            {
                // Direct re-add automatically starts capturing once normal detach finishes!
                Assert.AreEqual(2, r.Creates(key));
                Assert.AreEqual(CaptureState.Running, r[key].State);
                Assert.AreEqual(CaptureState.Running, r.S.Sources.Single(s => s.Id == targetRowId).RuntimeState);
            }
        }
        finally
        {
            startHold.Release();
        }
    }

    [TestMethod]
    public void ReselectOldInputLateSuccessAt5001MsStopWorkerFirstCancelsNewVersionAndClearsUnconfirmed()
    {
        using var r = new RecoveryRig();
        var addA = r.Ui.AddMicrophoneSource(Mic(1));
        Ok(addA);
        int rowId = addA.ExistingId!.Value;

        r.Start(AppMode.Preview);
        var oldM1 = r["m1"];
        var stopHold = r.Hold("stop:m1");
        try
        {
            Ok(r.Ui.ReselectSourceToMicrophone(rowId, Mic(2)));
            stopHold.Wait();
            Until(() => r.Ui.IsQueueStopComplete(oldM1));
            Assert.IsNotNull(oldM1.StopThread);

            // Advance clock to 5,001 ms inside StopWorker's own completion timestamp read so StopWorker finishes Succeeded before monitorThread sees timeout.
            r.AdvanceOnNextReadFrom(oldM1.StopThread!, 5001);
            stopHold.Release();
            Until(() => oldM1.Disposals == 1);
            r.Idle();

            Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(oldM1));
            Assert.AreEqual(0, r.Creates("m2"), "New version (Mic 2) must not auto-start after StopWorker-first deadline overrun.");
            var rowB = r.S.Sources.Single(s => s.Id == rowId);
            Assert.AreEqual(CaptureState.Failed, rowB.RuntimeState);
            Assert.AreEqual("取得できません。選び直してください", rowB.StatusText);
            Assert.AreNotEqual(unchecked((int)0x80070005), rowB.ErrorCode);
            Assert.IsFalse(r.S.HasUnconfirmedInputs, "Old input confirmed Stop + Dispose, so HasUnconfirmedInputs must remain false.");
            Assert.AreEqual(AppMode.Stopped, r.S.Mode);

            // Explicit reselect of Mic(1) works because old input finished and disposed cleanly.
            Ok(r.Ui.ReselectSourceToMicrophone(rowId, Mic(1)));
            r.Start(AppMode.Preview);
            Assert.AreEqual(2, r.Creates("m1"));
            Assert.AreEqual(0, r.Creates("m2"));
        }
        finally
        {
            stopHold.Release();
        }
    }

    [TestMethod]
    public void ReselectOldInputAccessDeniedDoesNotPropagateMicPermissionTextToNewVersion()
    {
        using var r = new RecoveryRig();
        var addA = r.Ui.AddMicrophoneSource(Mic(1));
        Ok(addA);
        int rowId = addA.ExistingId!.Value;

        r.Start(AppMode.Preview);
        var oldM1 = r["m1"];
        var accessDenied = new UnauthorizedAccessException("simulated E_ACCESSDENIED");
        Assert.AreEqual(unchecked((int)0x80070005), accessDenied.HResult);
        oldM1.CustomStopException = accessDenied;

        Ok(r.Ui.ReselectSourceToMicrophone(rowId, Mic(2)));
        r.Idle();

        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(oldM1));
        Assert.AreEqual(unchecked((int)0x80070005), r.Ui.GetStopResult(oldM1)?.ErrorCode);
        Assert.IsTrue(r.S.HasUnconfirmedInputs);
        Assert.AreEqual(0, r.Creates("m2"));

        var rowB = r.S.Sources.Single(s => s.Id == rowId);
        Assert.AreEqual(CaptureState.Failed, rowB.RuntimeState);
        Assert.AreEqual(unchecked((int)0x80004005), rowB.ErrorCode);
        Assert.AreEqual("取得できません。選び直してください", rowB.StatusText);
        Assert.DoesNotContain("マイクの使用許可を確認してから選び直してください", rowB.StatusText!);
    }
}
