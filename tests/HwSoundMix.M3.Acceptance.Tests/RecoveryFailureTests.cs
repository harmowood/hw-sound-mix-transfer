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
            Assert.AreEqual(
                p.StopError ? (p.Input ? StopOutcome.Unconfirmed : StopOutcome.Failed) : StopOutcome.Succeeded,
                r.Result(p));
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

    [TestMethod]
    [DataRow(AppMode.Preview, false, "timeout")]
    [DataRow(AppMode.Preview, false, "other")]
    [DataRow(AppMode.Preview, false, "dispose")]
    [DataRow(AppMode.Preview, true, "timeout")]
    [DataRow(AppMode.Preview, true, "other")]
    [DataRow(AppMode.Preview, true, "dispose")]
    [DataRow(AppMode.Checking, false, "timeout")]
    [DataRow(AppMode.Checking, true, "other")]
    [DataRow(AppMode.Sending, false, "dispose")]
    [DataRow(AppMode.Sending, true, "timeout")]
    public async Task UnconfirmedInputFaultsBlockAllOperationsAndPersistAfterRowDelete(
        AppMode mode, bool isApp, string faultKind)
    {
        using var r = new RecoveryRig();
        var app = Call(1);
        r.Apps = [app];
        var addSrc = isApp ? r.Ui.AddAppSource(app) : r.Ui.AddMicrophoneSource(Mic(1));
        Ok(addSrc);
        int srcId = addSrc.ExistingId!.Value;
        Ok(r.Ui.AddMicrophoneSource(Mic(2)));
        Ok(r.Ui.AddDestination(Virtual(1)));
        Ok(r.Ui.AddDestination(Ear(1)));
        await r.Ui.SavePresetAsync("saved").WaitAsync(Watchdog);

        r.Start(mode);
        string key = isApp ? app.Key.ToString() : "m1";
        var part = r[key];
        if (faultKind == "timeout") part.CustomStopException = new TimeoutException("early timeout");
        else if (faultKind == "other") part.CustomStopException = new IOException("unknown exit");
        else part.DisposeError = true;

        r.Ui.StopAll();
        r.Idle();

        // QueueStopped == true -> row-only failure (app stays Stopped), yet Unconfirmed!
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(part));
        Assert.IsTrue(r.S.HasUnconfirmedInputs);
        var srcSnap = r.S.Sources.Single(s => s.Id == srcId);
        Assert.AreEqual(CaptureState.Failed, srcSnap.RuntimeState);
        string expectedMsg = isApp
            ? "アプリ音声の取得終了を確認できません"
            : "マイクの終了を確認できません。使用状況を確認してください";
        Assert.AreEqual(expectedMsg, srcSnap.StatusText);

        // 1. ReselectSource rejected and preserves selection.
        var reselectRes = isApp
            ? r.Ui.ReselectSourceToApp(srcId, app)
            : r.Ui.ReselectSourceToMicrophone(srcId, Mic(1));
        Assert.IsFalse(reselectRes.Succeeded);
        Assert.AreEqual(expectedMsg, reselectRes.Message);

        // 2. Overlay candidate CanSelect == false both initially and on refresh.
        r.Ui.OpenReselectSourceOverlay(srcId);
        await r.Ui.WaitForIdleTasksAsync().WaitAsync(Watchdog);
        var cand = r.S.Overlay.Candidates.Single(c => isApp ? c.AppKey == app.Key : c.DeviceId == "m1");
        Assert.IsFalse(cand.CanSelect);
        Assert.AreEqual(expectedMsg, cand.DisabledReason);
        r.Ui.CloseOverlay();

        // 3. Remove row -> HasUnconfirmedInputs STILL remains true!
        r.Ui.RemoveSource(srcId);
        Assert.IsTrue(r.S.HasUnconfirmedInputs);

        // 4. Undo -> restored row is immediately Failed, 0 new captures!
        Ok(r.Ui.Undo());
        var undone = r.S.Sources.Single(s => s.Id == srcId);
        Assert.AreEqual(CaptureState.Failed, undone.RuntimeState);
        Assert.AreEqual(expectedMsg, undone.StatusText);

        // 5. Remove again & direct Add -> returns new ID, immediately Failed, 0 new captures!
        r.Ui.RemoveSource(srcId);
        var readdRes = isApp ? r.Ui.AddAppSource(app) : r.Ui.AddMicrophoneSource(Mic(1));
        Ok(readdRes);
        int readdedId = readdRes.ExistingId!.Value;
        var readded = r.S.Sources.Single(s => s.Id == readdedId);
        Assert.AreEqual(CaptureState.Failed, readded.RuntimeState);
        Assert.AreEqual(expectedMsg, readded.StatusText);

        r.Start(mode);
        Assert.AreEqual(1, r.Creates(key));
        r.Ui.StopAll();
        r.Idle();

        // 6. Load preset: mic matched by MicrophoneId ?? SavedMicrophoneId is Failed; app is unassigned and NOT matched by name.
        if (!isApp)
        {
            r.Mics = []; // Force SavedMicrophoneId fallback check too!
            await r.Ui.LoadPresetAsync("saved").WaitAsync(Watchdog);
            var loadedMissingMic = r.S.Sources[0];
            Assert.AreEqual(CaptureState.Failed, loadedMissingMic.RuntimeState);
            Assert.AreEqual(expectedMsg, loadedMissingMic.StatusText);

            r.Mics = Enumerable.Range(1, 16).Select(Mic).ToArray();
            await r.Ui.LoadPresetAsync("saved").WaitAsync(Watchdog);
            var loadedMic = r.S.Sources[0];
            Assert.AreEqual(CaptureState.Failed, loadedMic.RuntimeState);
            Assert.AreEqual(expectedMsg, loadedMic.StatusText);
            r.Start(mode);
            Assert.AreEqual(1, r.Creates(key));
        }
        else
        {
            await r.Ui.LoadPresetAsync("saved").WaitAsync(Watchdog);
            var loadedApp = r.S.Sources[0];
            Assert.IsFalse(loadedApp.Target.IsAssigned);
            Assert.AreEqual("アプリを選んでください", loadedApp.StatusText);
            Assert.IsTrue(r.S.HasUnconfirmedInputs);
        }
    }

    [TestMethod]
    public async Task ConfirmedInputExitWithQueueErrorIsFailedNotUnconfirmed_AndLateSuccessReleasesRestriction()
    {
        // Part A: Confirmed Stop + Dispose with QueueError -> StopOutcome.Failed (NOT Unconfirmed), whole Error.
        using (var r = new RecoveryRig())
        {
            r.Table();
            r.Start(AppMode.Preview);
            var m1 = r["m1"];
            m1.QueueError = true;
            r.Ui.StopAll();
            r.Idle();
            Assert.AreEqual(AppMode.Error, r.S.Mode);
            Assert.AreEqual(StopOutcome.Failed, r.Result(m1));
            Assert.IsFalse(r.S.HasUnconfirmedInputs);
        }

        // Part B: Timeout at 5000ms -> Unconfirmed; late normal Stop + Dispose releases restriction so reselect works.
        using (var r = new RecoveryRig())
        {
            r.Table();
            r.Start(AppMode.Preview);
            var m1 = r["m1"];
            var hold = r.Hold("stop:m1");
            try
            {
                r.Ui.StopAll();
                hold.Wait();
                Until(() => r.Ui.IsQueueStopComplete(m1));
                r.Advance(5000);
                Until(() => !r.S.IsStopping);
                Assert.AreEqual(AppMode.Stopped, r.S.Mode);
                Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(m1));
                Assert.IsTrue(r.S.HasUnconfirmedInputs);
                Assert.AreEqual("マイクの終了を確認できません。使用状況を確認してください", r.S.Sources[0].StatusText);

                r.Ui.OpenReselectSourceOverlay(r.A);
                await r.Ui.WaitForIdleTasksAsync().WaitAsync(Watchdog);
                Assert.IsFalse(r.S.Overlay.Candidates.Single(c => c.DeviceId == "m1").CanSelect);

                hold.Release();
                Until(() => m1.Disposals == 1 && !r.S.HasUnconfirmedInputs);

                // Overlay auto-refreshed and allows selection; row remains Failed until explicit reselect!
                Assert.IsTrue(r.S.Overlay.Candidates.Single(c => c.DeviceId == "m1").CanSelect);
                Assert.AreEqual(CaptureState.Failed, r.S.Sources[0].RuntimeState);
                Assert.AreEqual("取得できません。選び直してください", r.S.Sources[0].StatusText);
                Assert.AreEqual(1, r.Creates("m1"));
                r.Ui.CloseOverlay();

                Ok(r.Ui.ReselectSourceToMicrophone(r.A, Mic(1)));
                r.Start(AppMode.Preview);
                Assert.AreEqual(2, r.Creates("m1"));
            }
            finally { hold.Release(); }
        }
    }
}
