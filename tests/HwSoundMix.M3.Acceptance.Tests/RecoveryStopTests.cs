using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryStopTests
{
    [TestMethod]
    public void SendStopRevokesBothColumnsAndKeepsListening()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        Ok(r.Ui.ToggleListenDestination(r.V));
        r.Sound("v1", .25f);
        r.Sound("v2", .25f);
        r.Sound("e1", .25f);
        var rec = r.Record();
        var old = new[] { r["v1"], r["v2"] };
        var hold = r.Hold("stop:v1");
        r.Ui.StopSend();
        hold.Wait();
        Assert.AreEqual(ListeningKind.Destination, r.S.Listening.Kind);
        for (int i = 0; i < 5; i++)
        {
            r.Tick();
            Level(r["e1"].Read(), .25f);
            foreach (var p in old)
            {
                int count = p.Begins;
                Level(p.Read(), 0);
                Assert.AreEqual(count, p.Begins);
            }
        }
        rec.Record(.5f);
        CollectionAssert.AreEqual(new[] { 2, 2, 2 }, rec.Accepted);
        Assert.AreEqual(0, r["m1"].Stops);
        r.Ui.StartSend();
        Assert.AreEqual(1, r.Creates("v1"));
        hold.Release();
        r.Sound("v1", .25f);
        foreach (var p in old)
        {
            Assert.AreEqual(1, p.Stops);
            Assert.AreNotSame(p, r[p.Id]);
        }
    }

    [TestMethod]
    [DataRow("start:m3", false)]
    [DataRow("start:m3", true)]
    [DataRow("create:v3", false)]
    [DataRow("start:v3", false)]
    [DataRow("create:v3", true)]
    [DataRow("start:v3", true)]
    public void RegisteredStopsDoNotWaitForStart(string stage, bool single)
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        int registrations = r.Registrations;
        var hold = r.Hold(stage);
        bool input = stage.EndsWith("m3");
        Ok(input ? r.Ui.AddMicrophoneSource(Mic(3)) : r.Ui.AddDestination(Virtual(3)));
        hold.Wait();
        if (single) r.Ui.RemoveDestination(r.V);
        else r.Ui.StopSend();
        Until(() => r.Result(r["v1"]) == StopOutcome.Succeeded &&
            (single || r.Result(r["v2"]) == StopOutcome.Succeeded));
        Assert.AreEqual(0, r["v1"].Queue.Stats.QueuedFrames);
        if (!single) Assert.AreEqual(0, r["v2"].Queue.Stats.QueuedFrames);
        Assert.AreEqual(single ? 0 : 1, r["v2"].Stops);
        for (int i = 0; i < 101; i++) r.Advance(50);
        Assert.AreEqual(single ? AppMode.Sending : AppMode.Checking, r.S.Mode);
        Assert.IsFalse(r.S.IsStoppingSend);
        hold.Release();
        r.Idle();
        if (!single && !input)
        {
            Until(() => r["v3"].Disposals == 1);
            Assert.AreEqual(registrations, r.Registrations);
            Level(r["v3"].Read(), 0);
            Assert.AreEqual(0, r["v3"].Begins);
        }
    }

    [TestMethod]
    [DataRow("create:v3")]
    [DataRow("start:v3")]
    public void DeletePendingColumnWithoutBlockingOtherOutputs(string stage)
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var hold = r.Hold(stage);
        int registrations = r.Registrations;
        Ok(r.Ui.AddDestination(Virtual(3)));
        hold.Wait();
        r.Ui.RemoveDestination(r.S.Destinations.Single(d => d.Target.DeviceId == "v3").Id);
        for (int i = 0; i < 101; i++) r.Advance(50);
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        r.Tick();
        Level(r["v1"].Read(), .25f);
        hold.Release();
        Until(() => r["v3"].Disposals == 1);
        r.Idle();
        Assert.AreEqual(registrations, r.Registrations);
        Level(r["v3"].Read(), 0);
        Assert.AreEqual(0, r["v3"].Begins);
    }

    [TestMethod]
    [DataRow(AppMode.Stopped, false, false)]
    [DataRow(AppMode.Checking, false, false)]
    [DataRow(AppMode.Checking, true, false)]
    [DataRow(AppMode.Sending, false, false)]
    [DataRow(AppMode.Sending, true, false)]
    [DataRow(AppMode.Sending, true, true)]
    [DataRow(AppMode.Sending, false, true)]
    public void RepeatedEmergencyStop(AppMode mode, bool recording, bool removing)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start(mode);
        var rec = recording ? r.Record() : null;
        if (mode != AppMode.Stopped)
        {
            Ok(r.Ui.ToggleListenCell(r.A, r.V));
            r.Sound("e1", .25f);
            if (mode == AppMode.Sending)
            {
                r.Sound("v1", .25f);
                r.Sound("v2", .25f);
            }
            r.Ui.Poll();
            Assert.IsTrue(r.S.Sources[0].Meter.BarDb > -60);
        }
        var hold = r.Hold("remove");
        if (removing)
        {
            r.Ui.StopSend();
            hold.Wait();
        }
        r.Ui.StopAll();
        r.Ui.StopAll();
        if (removing) Until(() => r.Parts.All(p => p.Stops == 1));
        hold.Release();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(ListeningTarget.None, r.S.Listening);
        foreach (var m in r.S.Sources.Select(s => s.Meter).Concat(r.S.Destinations.Select(d => d.Meter)))
            Assert.AreEqual(-60f, m.BarDb);
        foreach (var p in r.Parts)
        {
            Assert.AreEqual(1, p.Stops);
            Assert.AreEqual(1, p.Disposals);
            if (!p.Input && p != rec) Level(p.Read(), 0);
        }
        rec?.Record(.5f);
        if (rec != null) CollectionAssert.AreEqual(new[] { 1, 1, 1 }, rec.Accepted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AllTwentySixEnterBeforeAnyReturns(bool expire)
    {
        using var r = new RecoveryRig();
        r.Table();
        for (int i = 3; i <= 16; i++) Ok(r.Ui.AddMicrophoneSource(Mic(i)));
        for (int i = 3; i <= 7; i++) Ok(r.Ui.AddDestination(Virtual(i)));
        r.Start();
        r.Record();
        IDisposable[] targets = [r.Engine, .. r.Parts];
        Assert.AreEqual(26, targets.Length);
        var holds = r.Parts.Select(p => r.Hold("stop:" + p.Id)).Append(r.Hold("stop:engine")).ToArray();
        await Run(() =>
        {
            r.Ui.StopAll();
            foreach (var h in holds) h.Wait();
            r.Advance(4999);
            r.Ui.StopAll();
            Assert.IsTrue(targets.All(p => r.Result(p) == null));
            if (expire)
            {
                r.Advance(1);
                Until(() => targets.All(p => r.Result(p) != null));
                foreach (var p in targets) Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(p));
            }
            foreach (var h in holds) h.Release();
        }).WaitAsync(Watchdog);
        r.Idle();
        Until(() => r.Parts.All(p => p.Disposals == 1));
        foreach (var p in targets)
            Assert.AreEqual(expire ? StopOutcome.Unconfirmed : StopOutcome.Succeeded, r.Result(p));
    }

    [TestMethod]
    [DataRow("v1", false, false)]
    [DataRow("rec", false, false)]
    [DataRow("v1", true, false)]
    [DataRow("rec", true, false)]
    [DataRow("v1", true, true)]
    [DataRow("rec", true, true)]
    public async Task TransferBoundary(string id, bool admitted, bool fail)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var p = id == "rec" ? r.Record() : r[id];
        r.Tick();
        int begins = p.Begins, delivered = p.Delivered.Count;
        var hold = r.Hold((admitted ? "during:" : "before:") + id);
        void Transfer()
        {
            if (id == "rec") p.Record(.5f, fail);
            else p.Read(fail);
        }
        var task = Run(Transfer);
        hold.Wait();
        r.Ui.StopAll();
        Until(() => p.Stops == 1);
        if (admitted)
        {
            Assert.IsNull(r.Result(p));
            Assert.AreEqual(0, p.Disposals);
        }
        hold.Release();
        if (fail) await Assert.ThrowsExactlyAsync<IOException>(() => task.WaitAsync(Watchdog));
        else await task.WaitAsync(Watchdog);
        r.Idle();
        Transfer();
        Assert.AreEqual(begins + (admitted ? 1 : 0), p.Begins);
        Assert.AreEqual(p.Begins, p.Ends);
        Assert.AreEqual(delivered + (admitted && !fail ? 1 : 0), p.Delivered.Count);
        Assert.AreEqual(StopOutcome.Succeeded, r.Result(p));
    }

    [TestMethod]
    [DataRow("start:v3", true)]
    [DataRow("start:v3", false)]
    [DataRow("status:v3:1", true)]
    [DataRow("status:v3:1", false)]
    [DataRow("add", true)]
    [DataRow("add", false)]
    [DataRow("status:v3:2", true)]
    [DataRow("status:v3:2", false)]
    public async Task CancelAroundRegistration(string stage, bool single)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        int before = r.Registrations;
        var hold = r.Hold(stage);
        Ok(r.Ui.AddDestination(Virtual(3)));
        hold.Wait();
        int id = r.S.Destinations.Single(d => d.Target.DeviceId == "v3").Id;
        await Run(() =>
        {
            if (single) r.Ui.RemoveDestination(id);
            else r.Ui.StopSend();
        }).WaitAsync(Watchdog);
        var old = r["v3"];
        Level(old.Read(), 0);
        hold.Release();
        r.Idle();
        Until(() => old.Disposals == 1);
        Level(old.Read(), 0);
        Assert.AreEqual(0, old.Begins);
        Assert.AreEqual(1, old.Stops);
        Assert.AreEqual(single ? AppMode.Sending : AppMode.Checking, r.S.Mode);
        // A stale registration makes the real engine reject the same queue.
        int registrations = r.Registrations - before;
        var probeId = r.Engine.AddOutput(old.Queue);
        r.Engine.RemoveOutput(probeId);
        // The first status read follows the registration worker's cancellation check.
        Assert.AreEqual(stage == "start:v3" ? 0 : 1, registrations);
    }

    [TestMethod]
    [DataRow("create:m3")]
    [DataRow("status:m3:1")]
    [DataRow("start:m3")]
    [DataRow("create:v3")]
    [DataRow("start:v3")]
    [DataRow("add")]
    [DataRow("remove")]
    [DataRow("stop:m2")]
    [DataRow("open")]
    public async Task EmergencyDuringLifecycle(string stage)
    {
        using var r = new RecoveryRig();
        r.Table();
        Pause hold;
        if (stage == "open")
        {
            hold = r.Hold(stage);
            r.Ui.StartSend();
        }
        else
        {
            r.Start();
            r.Sound("v1", .25f);
            hold = r.Hold(stage);
            if (stage == "remove") r.Ui.RemoveDestination(r.V);
            else if (stage == "stop:m2") r.Ui.RemoveSource(r.B);
            else Ok(stage.Contains("m3") ? r.Ui.AddMicrophoneSource(Mic(3)) : r.Ui.AddDestination(Virtual(3)));
        }
        hold.Wait();
        var old = r.Parts.ToArray();
        await Run(r.Ui.StopAll).WaitAsync(Watchdog);
        Until(() => r["m1"].Stops == 1);
        hold.Release();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        foreach (var p in old)
        {
            Assert.AreEqual(1, p.Disposals);
            if (!p.Input) Level(p.Read(), 0);
        }
        r.Start();
        foreach (var p in old.Where(p => p.Input)) p.Feed(.75f);
        for (int i = 0; i < 4; i++)
        {
            r.Tick(0, 0);
            Level(r["e1"].Read(), 0);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PreviewAllSeventeenEnterBeforeAnyReturns(bool expire)
    {
        using var r = new RecoveryRig();
        for (int i = 1; i <= 16; i++) Ok(r.Ui.AddMicrophoneSource(Mic(i)));
        Ok(r.Ui.AddDestination(Virtual(1)));
        Ok(r.Ui.AddDestination(Ear(1)));
        foreach (var s in r.S.Sources)
            foreach (var d in r.S.Destinations)
                r.Ui.SetCellMute(s.Id, d.Id, false);
        r.Start(AppMode.Preview);
        Assert.AreEqual(16, r.Parts.Count);
        Assert.IsTrue(r.Parts.All(p => p.Input));
        Assert.AreEqual(0, r.Registrations);
        r.Tick(.25f, -.125f);
        r.Ui.Poll();
        Assert.IsTrue(r.S.Sources.Any(s => s.Meter.DisplayDb != ""));

        IDisposable[] targets = [r.Engine, .. r.Parts];
        Assert.AreEqual(17, targets.Length);
        var holds = r.Parts.Select(p => r.Hold("stop:" + p.Id)).Append(r.Hold("stop:engine")).ToArray();
        await Run(() =>
        {
            r.Ui.StopAll();
            Assert.IsTrue(r.S.Sources.All(s => s.Meter == MeterSnapshot.Empty));
            foreach (var h in holds) h.Wait();
            r.Advance(4999);
            r.Ui.StopAll();
            Assert.IsTrue(targets.All(p => r.Result(p) == null));
            if (expire)
            {
                r.Advance(1);
                Until(() => targets.All(p => r.Result(p) != null));
                foreach (var p in targets) Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(p));
            }
            foreach (var h in holds) h.Release();
        }).WaitAsync(Watchdog);
        r.Idle();
        Until(() => r.Parts.All(p => p.Disposals == 1));
        foreach (var p in targets)
            Assert.AreEqual(expire ? StopOutcome.Unconfirmed : StopOutcome.Succeeded, r.Result(p));
        foreach (var p in r.Parts)
        {
            Assert.AreEqual(1, p.Stops);
            Assert.AreEqual(1, p.Disposals);
        }
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
    }

    [TestMethod]
    [DataRow("create:m3")]
    [DataRow("start:m3")]
    [DataRow("stop:m2")]
    [DataRow("switch-restop")]
    [DataRow("shutdown")]
    public async Task PreviewLifecycleStopRepeatedSwitchAndShutdown(string stage)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start(AppMode.Preview);
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
        r.Tick(.25f, -.125f);
        r.Ui.Poll();
        Assert.IsTrue(r.S.Sources[0].Meter.BarDb > -60f);

        Pause hold;
        if (stage is "create:m3" or "start:m3")
        {
            hold = r.Hold(stage);
            Ok(r.Ui.AddMicrophoneSource(Mic(3)));
            hold.Wait();
            await Run(() => { r.Ui.StopAll(); r.Ui.StopAll(); }).WaitAsync(Watchdog);
        }
        else if (stage == "stop:m2")
        {
            hold = r.Hold(stage);
            r.Ui.RemoveSource(r.B);
            hold.Wait();
            await Run(r.Ui.StopAll).WaitAsync(Watchdog);
        }
        else if (stage == "switch-restop")
        {
            hold = r.Hold("stop:m1");
            r.Ui.StartCheck();
            hold.Wait();
            Assert.IsTrue(r.S.IsStopping);
            Assert.IsFalse(r.S.CanStartPreview);
            Assert.IsFalse(r.S.CanStartCheck);
            Assert.IsFalse(r.S.CanStartSend);
            r.Ui.StopAll();
            r.Ui.StopAll();
        }
        else
        {
            hold = r.Hold("stop:m1");
            r.Ui.BeginShutdown();
            r.Ui.StopAll();
            hold.Wait();
        }

        Assert.IsTrue(r.S.Sources.All(s => s.Meter == MeterSnapshot.Empty));
        var old = r.Parts.ToArray();
        hold.Release();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
        foreach (var p in old)
        {
            Assert.AreEqual(1, p.Stops);
            Assert.AreEqual(1, p.Disposals);
        }
    }

    [TestMethod]
    public void PreviewTimeoutWithQueueStoppedBlocksReacquisitionAndReservation()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start(AppMode.Preview);
        var m1 = r["m1"];
        var hold = r.Hold("stop:m1");
        try
        {
            r.Ui.StartSend();
            hold.Wait();
            Until(() => r.Ui.IsQueueStopComplete(m1));
            r.Advance(5000);
            Until(() => !r.S.IsStopping);

            Assert.AreEqual(AppMode.Stopped, r.S.Mode);
            Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(m1));
            Assert.IsTrue(r.S.HasUnconfirmedInputs);
            Assert.AreEqual(0, r.Parts.Count(p => !p.Input), "Switch reservation must not execute after timeout.");
            Assert.AreEqual(1, r.Creates("m1"), "Unconfirmed input must not be re-acquired.");
            Assert.AreEqual(CaptureState.Failed, r.S.Sources[0].RuntimeState);

            // Re-starting preview still never re-acquires m1!
            r.Ui.StartPreview();
            r.Idle();
            Assert.AreEqual(1, r.Creates("m1"));
        }
        finally
        {
            hold.Release();
            Until(() => m1.Disposals == 1);
        }
    }
}
