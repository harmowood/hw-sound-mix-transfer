using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryOutputRegistrationTests
{
    [TestMethod]
    [DataRow("start:v3", "delete")]
    [DataRow("status:v3:1", "delete")]
    [DataRow("add", "delete")]
    [DataRow("added", "delete")]
    [DataRow("status:v3:2", "delete")]
    [DataRow("committed", "delete")]
    [DataRow("status:v3:1", "reselect")]
    [DataRow("add", "reselect")]
    [DataRow("added", "reselect")]
    [DataRow("status:v3:2", "reselect")]
    [DataRow("committed", "reselect")]
    [DataRow("start:v3", "stopsend")]
    [DataRow("status:v3:1", "stopsend")]
    [DataRow("add", "stopsend")]
    [DataRow("added", "stopsend")]
    [DataRow("status:v3:2", "stopsend")]
    [DataRow("committed", "stopsend")]
    [DataRow("add", "duplicate")]
    [DataRow("added", "duplicate")]
    [DataRow("status:v3:2", "duplicate")]
    [DataRow("committed", "duplicate")]
    [DataRow("committed", "loss")]
    public async Task Cond11_CancelAcrossRegistrationStagesRemovesEachTargetIdExactlyOnce(string stage, string action)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();

        var v1 = r["v1"];
        var v2 = r["v2"];
        var e1 = r["e1"];
        var v1Id = r.Outputs.AddedFor(v1.Queue).Single();
        var v2Id = r.Outputs.AddedFor(v2.Queue).Single();
        var e1Id = r.Outputs.AddedFor(e1.Queue).Single();

        Pause hold = r.Hold(stage);
        Ok(r.Ui.AddDestination(Virtual(3)));
        Probe v3;
        try
        {
            hold.Wait();

            int v3DestId = r.S.Destinations.Single(d => d.Target.DeviceId == "v3").Id;
            v3 = r["v3"];

            await Run(() =>
            {
                switch (action)
                {
                    case "delete":
                        r.Ui.RemoveDestination(v3DestId);
                        break;
                    case "reselect":
                        Ok(r.Ui.ReselectDestination(v3DestId, Virtual(4)));
                        break;
                    case "stopsend":
                        r.Ui.StopSend();
                        break;
                    case "duplicate":
                        r.Ui.RemoveDestination(v3DestId);
                        r.Ui.StopSend();
                        break;
                    case "loss":
                        v3.State = CaptureState.Lost;
                        r.Ui.Poll();
                        break;
                }
            }).WaitAsync(Watchdog);
        }
        finally
        {
            hold.Release();
        }

        r.Idle();
        Until(() => v3.Disposals == 1);

        var v3Added = r.Outputs.AddedFor(v3.Queue);
        if (stage == "start:v3")
            Assert.IsEmpty(v3Added, "Cancelled before registration must not add to MixEngine.");
        else
            Assert.HasCount(1, v3Added, "Cancelled during or after AddOutput must record 1 added ID.");

        var expectedRemoved = new List<(MixEngine, OutputId)>(v3Added);
        var expectedActive = new List<(MixEngine, OutputId)> { e1Id };

        if (action is "stopsend" or "duplicate")
        {
            expectedRemoved.Add(v1Id);
            expectedRemoved.Add(v2Id);
        }
        else
        {
            expectedActive.Add(v1Id);
            expectedActive.Add(v2Id);
            if (action == "reselect")
                expectedActive.AddRange(r.Outputs.AddedFor(r["v4"].Queue));
        }

        r.Outputs.AssertExactCounts(expectedRemoved, expectedActive);
    }

    [TestMethod]
    [DataRow("add")]
    [DataRow("added")]
    [DataRow("status:v3:2")]
    [DataRow("committed")]
    [DataRow("remove-enter")]
    public async Task Cond11_FullStopInterruptAndSameEngineRestartCountsEachIdOnce(string stage)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();

        MixEngine engine1 = r.Engine;
        var v1 = r["v1"];
        var v2 = r["v2"];
        var e1 = r["e1"];
        var v1Id = r.Outputs.AddedFor(v1.Queue).Single();
        var v2Id = r.Outputs.AddedFor(v2.Queue).Single();
        var e1Id = r.Outputs.AddedFor(e1.Queue).Single();

        Probe? v3 = null;
        Pause hold = r.Hold(stage);
        try
        {
            if (stage == "remove-enter")
            {
                r.Ui.StopSend();
                hold.Wait();
            }
            else
            {
                Ok(r.Ui.AddDestination(Virtual(3)));
                hold.Wait();
                v3 = r["v3"];
            }

            // Interrupt with StopAll while registration or removal is in progress.
            await Run(r.Ui.StopAll).WaitAsync(Watchdog);
        }
        finally
        {
            hold.Release();
        }

        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);

        // Before restarting the same engine, outputs stopped ONLY by StopAll remain registered (not yet counted removed).
        if (stage == "remove-enter")
        {
            r.Outputs.AssertExactCounts(
                expectedRemoved: [v1Id, v2Id],
                expectedActive: [e1Id]);
        }
        else if (stage == "committed")
        {
            var v3Id = r.Outputs.AddedFor(v3!.Queue).Single();
            r.Outputs.AssertExactCounts(
                expectedRemoved: [],
                expectedActive: [v1Id, v2Id, e1Id, v3Id]);
        }
        else
        {
            var v3Id = r.Outputs.AddedFor(v3!.Queue).Single();
            r.Outputs.AssertExactCounts(
                expectedRemoved: [v3Id],
                expectedActive: [v1Id, v2Id, e1Id]);
        }

        // Restart on the SAME MixEngine: EnsureEngineStarted must remove every remaining old registration once.
        r.Start();
        Assert.AreSame(engine1, r.Engine);

        var newV1Id = r.Outputs.AddedFor(r["v1"].Queue).Single();
        var newV2Id = r.Outputs.AddedFor(r["v2"].Queue).Single();
        var newE1Id = r.Outputs.AddedFor(r["e1"].Queue).Single();

        var expectedOldRemoved = new List<(MixEngine, OutputId)> { v1Id, v2Id, e1Id };
        var expectedNewActive = new List<(MixEngine, OutputId)> { newV1Id, newV2Id, newE1Id };
        if (v3 != null)
        {
            expectedOldRemoved.Add(r.Outputs.AddedFor(v3.Queue).Single());
            expectedNewActive.Add(r.Outputs.AddedFor(r["v3"].Queue).Single());
        }

        r.Outputs.AssertExactCounts(expectedOldRemoved, expectedNewActive);
    }

    [TestMethod]
    public async Task Cond11_DuplicateCancelDuringRemoveEnterRemovesEachTargetIdOnce()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();

        var v1 = r["v1"];
        var v2 = r["v2"];
        var e1 = r["e1"];
        var v1Id = r.Outputs.AddedFor(v1.Queue).Single();
        var v2Id = r.Outputs.AddedFor(v2.Queue).Single();
        var e1Id = r.Outputs.AddedFor(e1.Queue).Single();

        Pause hold = r.Hold("remove-enter");
        r.Ui.StopSend();
        try
        {
            hold.Wait();

            // Overlapping deletion while StopSend removal is already at RemoveOutput entry.
            await Run(() => r.Ui.RemoveDestination(r.V)).WaitAsync(Watchdog);
        }
        finally
        {
            hold.Release();
        }
        r.Idle();

        Assert.AreEqual(AppMode.Checking, r.S.Mode);
        r.Outputs.AssertExactCounts(
            expectedRemoved: [v1Id, v2Id],
            expectedActive: [e1Id]);
    }

    [TestMethod]
    public void Cond11_SlotReuseIntentionalRemoveFailureAndEngineReplacementDistinguishByEngineRef()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();

        MixEngine engine1 = r.Engine;
        var v1Id = r.Outputs.AddedFor(r["v1"].Queue).Single();
        var v2Id = r.Outputs.AddedFor(r["v2"].Queue).Single();
        var e1Id = r.Outputs.AddedFor(r["e1"].Queue).Single();

        // Delete v1 and add v3 to reuse v1's slot with a higher generation.
        r.Ui.RemoveDestination(r.V);
        r.Idle();
        Ok(r.Ui.AddDestination(Virtual(3)));
        r.Idle();
        var v3Id = r.Outputs.AddedFor(r["v3"].Queue).Single();
        Assert.AreEqual(v1Id.Id.Slot, v3Id.Id.Slot);
        Assert.AreNotEqual(v1Id.Id.Generation, v3Id.Id.Generation);

        r.Outputs.AssertExactCounts(
            expectedRemoved: [v1Id],
            expectedActive: [v2Id, e1Id, v3Id]);

        // Intentional RemoveOutput failure on v2 must record entry=1, success=0 and move AppController to Error.
        r.Outputs.FailRemoveWhen = (eng, id) => ReferenceEquals(eng, engine1) && id == v2Id.Id;
        int v2DestId = r.S.Destinations.Single(d => d.Target.DeviceId == "v2").Id;
        r.Ui.RemoveDestination(v2DestId);
        r.Idle();

        Assert.AreEqual(AppMode.Error, r.S.Mode);
        r.Outputs.AssertExactCounts(
            expectedRemoved: [v1Id],
            expectedActive: [e1Id, v3Id],
            expectedFailed: [v2Id]);

        // Recover by replacing MixEngine: new engine2 gets the same numeric OutputIds (Slot=0..1, Gen=1..2),
        // which must be tracked separately from discarded engine1's IDs.
        r.Outputs.FailRemoveWhen = null;
        r.Ui.ReturnToStoppedFromError();
        r.Start();
        MixEngine engine2 = r.Engine;
        Assert.AreNotSame(engine1, engine2);

        var e1OnEng2 = r.Outputs.AddedFor(r["e1"].Queue).Single();
        var v3OnEng2 = r.Outputs.AddedFor(r["v3"].Queue).Single();
        Assert.AreSame(engine2, e1OnEng2.Engine);
        Assert.AreSame(engine2, v3OnEng2.Engine);

        // StopSend on engine2 removes only v3OnEng2 (1/1), leaving e1OnEng2 active (0/0) and engine1 untouched.
        r.Ui.StopSend();
        r.Idle();
        Assert.AreEqual(AppMode.Checking, r.S.Mode);

        r.Outputs.AssertExactCounts(
            expectedRemoved: [v1Id, v3OnEng2],
            expectedActive: [e1Id, v3Id, e1OnEng2],
            expectedFailed: [v2Id]);
    }

    [TestMethod]
    [DataRow("added")]
    [DataRow("status:v3:2")]
    public async Task Cond11_WaitForReconcileIdleWaitsForCancelledRegistrationCleanup(string stage)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();

        var v1Id = r.Outputs.AddedFor(r["v1"].Queue).Single();
        var v2Id = r.Outputs.AddedFor(r["v2"].Queue).Single();
        var e1Id = r.Outputs.AddedFor(r["e1"].Queue).Single();

        Probe v3;
        Pause hold = r.Hold(stage);
        var waitingForRegistration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Ui.OnWaitingForRegistrationIdle = () => waitingForRegistration.TrySetResult();
        Task idle;
        try
        {
            Ok(r.Ui.AddDestination(Virtual(3)));
            hold.Wait();
            v3 = r["v3"];

            await Run(r.Ui.StopAll).WaitAsync(Watchdog);
            Until(() => r.S.Mode == AppMode.Stopped && !r.S.IsStopping);

            // Prove WaitForReconcileIdle keeps waiting specifically because registration.Pending > 0
            // after every legacy idle condition has already been satisfied.
            idle = Run(r.Idle);
            Task first = await Task.WhenAny(waitingForRegistration.Task, idle).WaitAsync(Watchdog);
            Assert.AreSame(waitingForRegistration.Task, first,
                "WaitForReconcileIdle must remain waiting until cancelled registration cleanup completes.");
        }
        finally
        {
            r.Ui.OnWaitingForRegistrationIdle = null;
            hold.Release();
        }

        await idle.WaitAsync(Watchdog);

        var v3Id = r.Outputs.AddedFor(v3.Queue).Single();
        r.Outputs.AssertExactCounts(
            expectedRemoved: [v3Id],
            expectedActive: [v1Id, v2Id, e1Id]);
    }
}
