using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class ReceiverEndedTests
{
    private static DestinationSnapshot Column(RecoveryRig r) =>
        r.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic);

    private static void EndRecording(RecoveryRig r)
    {
        r["v1"].CustomErrorCode = VirtualMicOutput.HResultCaptureEnded;
        r["v1"].State = CaptureState.Lost;
        r.Ui.Poll();
    }

    private static void AssertRejected(RecoveryRig r)
    {
        var before = Column(r);
        Assert.IsFalse(before.CanRewait);
        Assert.IsFalse(r.Ui.RewaitDestination(before.Id).Succeeded);
        Assert.AreEqual(before.RuntimeState, Column(r).RuntimeState);
        Assert.AreEqual(before.ErrorCode, Column(r).ErrorCode);
        Assert.AreEqual(1, r.Creates("v1"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EachRecordingRequiresOneExplicitRewaitAndANewPermit(bool muted)
    {
        using var r = new RecoveryRig();
        r.Table();
        if (muted) r.Ui.ToggleColumnMute(r.V);
        r.Start();
        var old = r["v1"];
        EndRecording(r);
        r.Idle();
        Assert.IsTrue(Column(r).ReceiverEnded);
        Assert.IsTrue(Column(r).CanRewait);
        Assert.AreEqual(1, r.Creates("v1"));
        Assert.AreEqual(1, old.Disposals);
        Ok(r.Ui.RewaitDestination(r.V));
        Assert.IsFalse(r.Ui.RewaitDestination(r.V).Succeeded);
        r.Sound("v1", muted ? 0 : .25f);
        Assert.AreEqual(muted, Column(r).ColumnMuted);
        Assert.AreEqual(2, r.Creates("v1"));
        Assert.AreNotSame(old, r["v1"]);
        Assert.IsTrue(r["v1"].Begins > 0);
        int previous = old.Begins;
        old.Read();
        Assert.AreEqual(previous, old.Begins);
        EndRecording(r);
        r.Idle();
        r.Ui.StopSend();
        r.Idle();
        r.Start();
        Assert.AreEqual(2, r.Creates("v1"));
        Assert.IsTrue(Column(r).CanRewait);
        r.Sound("v2", .25f);
    }

    [TestMethod]
    public void RegistrationDetectsRecordingEndWithoutPoll()
    {
        using var r = new RecoveryRig();
        r.Table();
        // The first status read has sampled Running. The post-registration read must see Lost.
        var hold = r.Hold("status:v1:1");
        r.Ui.StartSend();
        try
        {
            hold.Wait();
            r["v1"].CustomErrorCode = VirtualMicOutput.HResultCaptureEnded;
            r["v1"].State = CaptureState.Lost;
        }
        finally { hold.Release(); }
        r.Idle();
        Assert.IsTrue(Column(r).ReceiverEnded);
        Assert.IsTrue(Column(r).CanRewait);
        Assert.AreEqual(1, r.Creates("v1"));
        Assert.AreEqual(1, r["v1"].Disposals);
        Assert.AreEqual(0, r["v1"].Begins);
    }

    [TestMethod]
    [DataRow(AppMode.Checking)]
    [DataRow(AppMode.Stopped)]
    [DataRow(AppMode.Preview)]
    public void OutsideSendingOnlyClearLoss(AppMode mode)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        EndRecording(r);
        if (mode == AppMode.Checking) r.Ui.StopSend();
        else r.Ui.StopAll();
        r.Idle();
        if (mode == AppMode.Preview) r.Start(mode);
        Assert.IsTrue(Column(r).CanRewait);
        Ok(r.Ui.RewaitDestination(r.V));
        r.Idle();
        Assert.AreEqual(mode, r.S.Mode);
        Assert.AreEqual(1, r.Creates("v1"));
        Assert.IsFalse(Column(r).NeedsReselect);
        Assert.AreEqual(0, Column(r).ErrorCode);
        Assert.AreEqual(CaptureState.Stopped, Column(r).RuntimeState);
        Assert.Contains("録音終了表示を解除しました", r.S.Notice!);
        r.Ui.StartSend();
        r.Idle();
        Assert.AreEqual(2, r.Creates("v1"));
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(1617)]
    public void DeviceLossAndMonitorNeverOfferRewait(int code)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r["v1"].CustomErrorCode = unchecked((int)0x80070000) | code;
        r["e1"].CustomErrorCode = VirtualMicOutput.HResultCaptureEnded;
        r["v1"].State = r["e1"].State = CaptureState.Lost;
        r.Ui.Poll();
        r.Idle();
        foreach (var d in r.S.Destinations.Where(d => d.Target.DeviceId is "v1" or "e1"))
        {
            Assert.AreEqual(CaptureState.Lost, d.RuntimeState);
            Assert.AreEqual("機器がありません", d.StatusText);
            Assert.IsFalse(d.ReceiverEnded);
            Assert.IsFalse(d.CanRewait);
            Assert.IsFalse(r.Ui.RewaitDestination(d.Id).Succeeded);
        }
        AssertRejected(r);
    }

    [TestMethod]
    public async Task UnassignedAndMissingColumnsCannotRewait()
    {
        using var r = new RecoveryRig(previous: RecoveryPresetTests.Legacy) { Virtuals = [] };
        await r.Ui.LoadPresetAsync("previous").WaitAsync(Watchdog);
        Assert.IsFalse(Column(r).Target.IsAssigned);
        Assert.IsFalse(Column(r).CanRewait);
        Assert.IsFalse(r.Ui.RewaitDestination(r.V).Succeeded);
        Assert.IsFalse(r.Ui.RewaitDestination(-1).Succeeded);
        Assert.AreEqual(0, r.Parts.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void OldPartAndUnconfirmedStopBlockRewait(bool timeout)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        var stop = r.Hold("stop:v1");
        try
        {
            EndRecording(r);
            stop.Wait();
            Assert.IsTrue(Column(r).ReceiverEnded);
            AssertRejected(r);
            if (timeout)
            {
                r.Advance(5000);
                Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(r["v1"]));
                r.Idle();
                r.Ui.ReturnToStoppedFromError();
                Assert.Contains("前の出力の終了を確認できません", Column(r).StatusText!);
                AssertRejected(r);
            }
        }
        finally { stop.Release(); }
        r.Idle();
        Assert.AreEqual(!timeout, Column(r).CanRewait);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void OtherPendingStopsBlockRewait(bool all)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        EndRecording(r);
        r.Idle();
        var stop = r.Hold("stop:v2");
        try
        {
            if (all) r.Ui.StopAll();
            else r.Ui.StopSend();
            stop.Wait();
            Assert.IsTrue(all ? r.S.IsStopping : r.S.IsStoppingSend);
            AssertRejected(r);
        }
        finally { stop.Release(); }
        r.Idle();
        Assert.IsTrue(Column(r).CanRewait);
    }

    [TestMethod]
    public void OverlayErrorAndShutdownBlockRewait()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        EndRecording(r);
        r.Idle();
        r.Ui.OpenSettingsOverlay();
        AssertRejected(r);
        r.Ui.CloseOverlay();
        r.Ui.SetExternalOverlayOpen(true);
        AssertRejected(r);
        r.Ui.SetExternalOverlayOpen(false);
        Assert.IsTrue(Column(r).CanRewait);
        r.Timer.Step.Fail();
        Until(() => r.S.Mode == AppMode.Error);
        r.Idle();
        AssertRejected(r);
        r.Ui.ReturnToStoppedFromError();
        Assert.IsTrue(Column(r).CanRewait);
        r.Ui.BeginShutdown();
        AssertRejected(r);
    }

    [TestMethod]
    public void MonitorGapBetweenSnapshotAndClickBlocksRewait()
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        r.Start();
        EndRecording(r);
        r.Idle();
        int id = r.V;
        Assert.IsTrue(Column(r).CanRewait);
        r.AdvanceOnNextRead(5000);
        Assert.IsFalse(r.Ui.RewaitDestination(id).Succeeded);
        Assert.AreEqual(1, r.Creates("v1"));
        Assert.IsTrue(Column(r).ReceiverEnded);
    }
}
