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
        Assert.AreEqual(mute, column ? r.S.Destinations[0].ColumnMuted : r.S.Sources[0].RowMuted);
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
}
