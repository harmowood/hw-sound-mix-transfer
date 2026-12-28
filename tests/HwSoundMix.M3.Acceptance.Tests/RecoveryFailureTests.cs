using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryFailureTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void WorkerFailureWithoutUiPoll(bool stopToo)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        r.Record();
        var engine = r.Engine;
        var old = r.Parts.ToArray();
        var hold = r.Hold("stop:v1");
        r.Timer.Step.Fail();
        if (stopToo) r.Ui.StopAll();
        hold.Wait();
        Until(() => r.S.Mode == AppMode.Error);
        Assert.IsFalse(r.S.CanReturnToStopped);
        r.Ui.ReturnToStoppedFromError();
        Assert.AreEqual(AppMode.Error, r.S.Mode);
        hold.Release();
        r.Idle();
        Assert.IsTrue(r.S.CanReturnToStopped);
        Assert.IsTrue(old.All(p => p.Stops == 1));
        r.Ui.ReturnToStoppedFromError();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreNotSame(engine, r.Engine);
        Assert.AreEqual(old.Length, r.Parts.Count);
        Level(r["v1"].Read(), 0);
        r.Start();
        r.Sound("v1", .25f);
        Assert.AreEqual(1, r.Creates("rec"));
        foreach (var p in old.Where(p => p.Id != "rec")) Assert.AreNotSame(p, r[p.Id]);
    }

    [TestMethod]
    [DataRow("rows", false)]
    [DataRow("queue", false)]
    [DataRow("engine", false)]
    [DataRow("output", false)]
    [DataRow("recording", false)]
    [DataRow("all", false)]
    [DataRow("all", true)]
    [DataRow("mixed", false)]
    [DataRow("mixed", true)]
    public void ExceptionsAndCompletionOrder(string fault, bool reverse)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var rec = r.Record();
        bool rows = fault is "rows" or "queue" or "all" or "mixed";
        r["m1"].StopError = r["m2"].StopError = rows;
        r["m1"].QueueError = fault == "queue";
        r["v1"].StopError = fault is "output" or "all";
        rec.StopError = fault is "recording" or "all";
        if (fault == "mixed") rec.StopError = true;
        bool engine = fault is "engine" or "all";
        if (engine) r.Timer.Step.StopError = new IOException();
        var targets = new Dictionary<string, IDisposable> { ["engine"] = r.Engine };
        foreach (var p in r.Parts) targets.Add(p.Id, p);
        var gates = targets.Keys.ToDictionary(id => id, id => r.Hold("stop:" + id));
        r.Ui.StopAll();
        foreach (var h in gates.Values) h.Wait();
        foreach (string id in reverse ? targets.Keys.Reverse() : targets.Keys)
        {
            gates[id].Release();
            Until(() => r.Result(targets[id]) != null);
        }
        r.Idle();
        Assert.AreEqual(fault == "rows" ? AppMode.Stopped : AppMode.Error, r.S.Mode);
        foreach (var p in r.Parts)
        {
            Assert.AreEqual(1, p.Stops);
            Assert.AreEqual(1, p.Disposals);
            Assert.AreEqual(p.StopError ? StopOutcome.Failed : StopOutcome.Succeeded, r.Result(p));
            if (p.Input) Assert.IsTrue(p.QueueStops > 0);
        }
        Assert.AreEqual(engine ? StopOutcome.Failed : StopOutcome.Succeeded, r.Result(r.Engine));
        if (rows && fault != "queue") Assert.IsTrue(r.S.Sources.All(s => s.RuntimeState == CaptureState.Failed));
        if (rec.StopError) StringAssert.Contains(r.S.ErrorMessage!, "録音");
        if (r["v1"].StopError) StringAssert.Contains(r.S.ErrorMessage!, "相手へ音");
    }

    [TestMethod]
    [DataRow(StopOutcome.Failed, StopOutcome.Succeeded)]
    [DataRow(StopOutcome.Unconfirmed, StopOutcome.Succeeded)]
    [DataRow(StopOutcome.Succeeded, StopOutcome.Failed)]
    [DataRow(StopOutcome.Succeeded, StopOutcome.Unconfirmed)]
    [DataRow(StopOutcome.Failed, StopOutcome.Unconfirmed)]
    [DataRow(StopOutcome.Unconfirmed, StopOutcome.Failed)]
    public void SeparateResultsAndWarnings(StopOutcome output, StopOutcome recording)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        var rec = r.Record();
        r["v1"].Outcome = output;
        rec.Outcome = recording;
        r.Ui.StopAll();
        r.Idle();
        Assert.IsTrue(r.Parts.All(p => p.Stops == 1));
        Assert.AreEqual(AppMode.Error, r.S.Mode);
        Assert.AreEqual(output, r.Result(r["v1"]));
        Assert.AreEqual(recording, r.Result(rec));
        if (output != StopOutcome.Succeeded) StringAssert.Contains(r.S.ErrorMessage!, "相手へ音");
        if (recording != StopOutcome.Succeeded) StringAssert.Contains(r.S.ErrorMessage!, "録音");
    }
}
