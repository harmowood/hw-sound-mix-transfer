using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryDeadlineTests
{
    [TestMethod]
    public void ClearedMonitorCannotReopenUnconfirmedDevice()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        var old = r["e1"];
        var hold = r.Hold("stop:e1");
        r.Ui.ClearMonitorDevice(r.E);
        hold.Wait();
        r.Advance(5000);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(old));
        r.Idle();
        r.Ui.ReturnToStoppedFromError();
        Assert.IsFalse(r.Ui.AddDestination(Ear(1)).Succeeded);
        Assert.IsFalse(r.Ui.ReselectDestination(r.E, Ear(1)).Succeeded);
        Assert.IsNull(r.S.Destinations[0].Target.DeviceId);
        Assert.AreEqual(1, r.Creates("e1"));
        hold.Release();
        Assert.IsTrue(old.StopThread!.Join(Watchdog));
    }

    [TestMethod]
    [DataRow("start:v1")]
    [DataRow("stop:v1")]
    [DataRow("dispose:v1")]
    [DataRow("stop:e1")]
    public void DeadlineIncludesStartStopAndCleanup(string stage)
    {
        using var r = new RecoveryRig();
        r.Table();
        var hold = r.Hold(stage);
        if (stage.StartsWith("start"))
        {
            r.Ui.StartSend();
            hold.Wait();
            r.Ui.StopAll();
        }
        else
        {
            r.Start();
            r.Sound("v1", .25f);
            r.Ui.StopAll();
            hold.Wait();
        }
        var old = r[stage.Split(':')[1]];
        Until(() => r.Parts.Where(p => p != old).All(p => r.Result(p) != null));
        r.Advance(4999);
        r.Ui.StopAll();
        Assert.IsNull(r.Result(old));
        Assert.IsTrue(r.S.IsStopping);
        r.Advance(1);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(old));
        Assert.AreEqual(unchecked((int)0x800705B4), r.Ui.GetStopResult(old)?.ErrorCode);
        Assert.AreEqual(AppMode.Error, r.S.Mode);
        var d = r.S.Destinations.Single(x => x.Target.DeviceId == old.Id);
        Assert.AreEqual(CaptureState.Failed, d.RuntimeState);
        StringAssert.Contains(d.StatusText!, old.Id == "e1" ? "再生機器" : "相手側");
        r.Advance(1);
        hold.Release();
        Until(() => old.Disposals == 1);
        Assert.IsTrue(old.StopThread!.Join(Watchdog));
        Assert.AreEqual(1, old.Disposals);
        r.Idle();
        Assert.AreEqual(AppMode.Error, r.S.Mode);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(old));
        Assert.AreEqual(1, r.Creates(old.Id));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EarlierStopKeepsDeadlineAndBlocksSameEndpoint(bool preset)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var old = r["v1"];
        var hold = r.Hold("stop:v1");
        r.Ui.StopSend();
        hold.Wait();
        r.Advance(2000);
        r.Ui.StopAll();
        Until(() => r.Parts.Where(p => p != old).All(p => r.Result(p) != null));
        r.Advance(2999);
        Assert.IsNull(r.Result(old));
        r.Advance(1);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(old));
        r.Idle();
        Assert.AreEqual(AppMode.Error, r.S.Mode);
        r.Ui.ReturnToStoppedFromError();
        if (preset)
        {
            r.Files["saved"] = RecoveryPresetTests.Legacy;
            await r.Ui.LoadPresetAsync("saved").WaitAsync(Watchdog);
        }
        else
        {
            r.Ui.RemoveDestination(r.V);
            Ok(r.Ui.AddDestination(Virtual(1) with { Id = "V1", Name = "renamed" }));
        }
        r.Start();
        var d = r.S.Destinations.Single(x => x.Target.DeviceId?.ToLowerInvariant() == "v1");
        Assert.AreEqual(CaptureState.Failed, d.RuntimeState);
        StringAssert.Contains(d.StatusText!, "終了を確認できません");
        Assert.IsFalse(r.Ui.ReselectDestination(d.Id, Virtual(1)).Succeeded);
        Assert.AreEqual(1, r.Creates("v1") + r.Creates("V1"));
        Ok(r.Ui.ReselectDestination(d.Id, Virtual(3)));
        r.Idle();
        var alternate = r["v3"];
        hold.Release();
        Assert.IsTrue(old.StopThread!.Join(Watchdog));
        Assert.AreEqual(1, old.Disposals);
        Assert.AreEqual("v3", r.S.Destinations.Single(x => x.Id == d.Id).Target.DeviceId);
        Assert.AreEqual(0, alternate.Stops);
        Assert.AreEqual(1, r.Creates("v1") + r.Creates("V1"));
        Ok(r.Ui.ReselectDestination(d.Id, Virtual(1)));
        r.Idle();
        Assert.AreEqual(1, alternate.Stops);
        Assert.AreEqual(2, r.Creates("v1"));
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(old));
    }
}
