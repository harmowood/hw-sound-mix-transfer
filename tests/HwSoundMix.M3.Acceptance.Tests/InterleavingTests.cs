namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class InterleavingTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StopDuringStart(bool engine)
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Ui.ToggleCellMute(b.A, b.E);
        Pause gate = engine ? b.Timer.Open : b.Capture;
        if (!engine)
        {
            b.Start();
            b.Expect("v1", .25f);
            b.Tick();
            b.Tick();
        }
        gate.Arm();
        if (engine) b.Ui.StartSend();
        else Ok(b.Ui.AddMicrophoneSource(Mic(3)));
        gate.Wait();
        b.Ui.ToggleRowMute(b.A);
        b.Ui.RemoveSource(b.B);
        b.Ui.StopAll();
        Assert.IsTrue(b.S.Sources[0].RowMuted);
        Assert.IsFalse(b.S.Sources.Any(s => s.Name == Mic(2).Name));
        if (!engine)
        {
            await b.Tasks();
            foreach (var id in new[] { "e1", "v1" })
            {
                Assert.IsGreaterThan(0, b[id].Stops);
                Level(b[id].Read(), 0);
            }
        }
        gate.Release();
        b.Idle();
        Assert.AreEqual(EngineState.Stopped, b.Engine.Status.State);
        Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
        Assert.AreEqual(AppMode.Stopped, b.S.Mode);
        Assert.IsTrue(b.S.Sources[0].RowMuted);
        Assert.IsFalse(b.S.Sources.Any(s => s.Name == Mic(2).Name));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void PendingRestart(bool cancel)
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start();
        var gate = b["m1"].Closing;
        gate.Arm();
        b.Ui.StopAll();
        gate.Wait();
        b.Ui.StartSend();
        Assert.IsTrue(b.S.IsStopping);
        Assert.HasCount(4, b.Ports);
        if (cancel) b.Ui.StopAll();
        gate.Release();
        b.Idle();
        Assert.AreEqual(cancel ? AppMode.Stopped : AppMode.Sending, b.S.Mode);
        if (cancel) Assert.HasCount(4, b.Ports);
        else b.Expect("v1", .25f);
    }

    [TestMethod]
    public void LatestVolume()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start();
        int before = b.Steps;
        b.Apply.Arm();
        b.Ui.SetCellVolume(b.A, b.V, 0);
        b.Apply.Wait();
        for (int i = 1; i < 1000; i++)
            b.Ui.SetCellVolume(b.A, b.V, i % 2 == 0 ? 125 : 75);
        Assert.AreEqual(75, b.S.Cells[(b.A, b.V)].VolumePercent);
        b.Apply.Release();
        b.Expect("v1", .1875f);
        // One operation in progress and a single latest target. A pending
        // event can wake the worker again without an additional volume change.
        Assert.IsLessThanOrEqualTo(3, b.Steps - before);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EngineRecovery(bool timeout)
    {
        using var b = new Bench(timeout);
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start();
        var failed = b.Engine;
        var old = b.Ports.ToArray();
        if (timeout)
        {
            b.Timer.IgnoreStop = true;
            Assert.ThrowsExactly<TimeoutException>(failed.Stop);
            b.Timer.WakeForStop();
            b.Timer.Join();
        }
        else b.Timer.Fail();
        Assert.AreEqual(EngineState.Failed, failed.Status.State);
        b.Ui.Poll();
        b.Idle();
        Assert.AreEqual(AppMode.Error, b.S.Mode);
        Assert.IsTrue(old.All(p => p.Stops > 0));
        b.Ui.ReturnToStoppedFromError();
        b.Idle();
        Assert.AreEqual(AppMode.Stopped, b.S.Mode);
        Assert.AreNotSame(failed, b.Engine);
        Assert.HasCount(old.Length, b.Ports);
        b.Start();
        foreach (var p in old) Assert.AreNotSame(p, b[p.Id]);
        b.Expect("v1", .25f);
    }

    [TestMethod]
    public async Task StaleCatalog()
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        b.Catalog.Arm();
        b.Ui.OpenAddSourceOverlay();
        b.Catalog.Wait();
        var stale = b.Tasks();
        b.Ui.StopAll();
        b.Idle();
        Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
        b.Mics = [Mic(4)];
        b.Ui.RefreshOverlay();
        await b.Tasks();
        b.Catalog.Release();
        await stale;
        Assert.AreEqual("m4", b.S.Overlay.Candidates.Single(c => c.IsMicrophone).DeviceId);
    }

    [TestMethod]
    [DataRow("stop")]
    [DataRow("edit")]
    [DataRow("load")]
    public async Task StalePreset(string action)
    {
        using var b = new Bench();
        b.Table();
        await b.Ui.SavePresetAsync("old");
        b.Ui.RenameSource(b.A, "recent");
        await b.Ui.SavePresetAsync("new");
        b.Start();
        b.Read.Arm();
        var stale = b.Ui.LoadPresetAsync("old");
        b.Read.Wait();
        if (action == "load") await b.Ui.LoadPresetAsync("new").WaitAsync(Watchdog);
        if (action == "edit") b.Ui.ToggleRowMute(b.A);
        if (action == "stop") b.Ui.StopAll();
        b.Idle();
        if (action == "stop") Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
        b.Read.Release();
        await stale;
        b.Idle();
        Assert.AreEqual("recent", b.S.Sources[0].Name);
        Assert.AreEqual(action == "edit", b.S.Sources[0].RowMuted);
    }

    [TestMethod]
    public async Task EditWhileCatalogBlocked()
    {
        using var b = new Bench();
        b.Table();
        await b.Ui.SavePresetAsync("table");
        b.Start();
        b.Catalog.Arm();
        b.Ui.OpenAddSourceOverlay();
        b.Catalog.Wait();
        var old = b.Tasks();
        b.Ui.CloseOverlay();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Expect("v1", .25f);
        await b.Ui.LoadPresetAsync("table").WaitAsync(Watchdog);
        b.Idle();
        b.Catalog.Release();
        await old;
        Assert.IsFalse(b.S.Overlay.IsOpen);
        Assert.IsTrue(b.S.Cells[(b.A, b.V)].CellMuted);
        Assert.AreEqual(AppMode.Stopped, b.S.Mode);
    }

    [TestMethod]
    public void RestartWithoutOldRoutes()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Ui.ToggleCellMute(b.B, b.V);
        b.Start();
        b.Expect("v1", .125f);
        var old = b["v1"];
        b.Apply.Arm();
        b.Ui.ToggleRowMute(b.A);
        b.Apply.Wait();
        b.Ui.RemoveSource(b.B);
        b.Ui.StopAll();
        b.Ui.StartSend();
        b.Apply.Release();
        b.Idle();
        Assert.AreNotSame(old, b["v1"]);
        Assert.HasCount(1, b.S.Sources);
        Assert.IsTrue(b.S.Sources[0].RowMuted);
        for (int i = 0; i < 8; i++)
        {
            b.Tick();
            Level(old.Read(), 0);
            Level(b["v1"].Read(), 0);
        }
        b.Ui.ToggleRowMute(b.A);
        b.Expect("v1", .25f);
    }

    [TestMethod]
    public void ReassignWhileDetaching()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start();
        b.Expect("v1", .25f);
        var old = b["v1"];
        b.Detach.Arm();
        b.Ui.StopSend();
        b.Detach.Wait();
        Assert.IsTrue(b.S.IsStoppingSend);
        Ok(b.Ui.ReselectSourceToMicrophone(b.A, Mic(3)));
        Assert.IsTrue(b.S.Sources[0].RowMuted);
        for (int i = 0; i < 4; i++)
        {
            // Identify the replacement by its opposite polarity.
            b.Tick(replacement: -.5f);
            Assert.IsTrue(old.Read().All(v => v == 0 || v == .25f));
        }
        b.Detach.Release();
        b.Idle();
        Assert.AreEqual(CaptureState.Running, b["m3"].State);
        for (int i = 0; i < 6; i++)
        {
            b.Tick(replacement: -.5f);
            Level(old.Read(), 0);
        }
        b.Ui.StartSend();
        b.Expect("v1", 0);
        b.Ui.ToggleRowMute(b.A);
        b.Expect("v1", .25f);
    }

    public static IEnumerable<object[]> Failures()
    {
        foreach (string targets in new[] { "A", "B", "O", "E", "AB", "AO", "AE", "EO", "AQ", "ABQ" })
            foreach (bool timeout in new[] { true, false })
                yield return [targets, timeout];
    }

    [TestMethod]
    [DynamicData(nameof(Failures))]
    public void StopFailures(string targets, bool timeout)
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        Exception Error() => timeout ? new TimeoutException() : new IOException();
        if (targets.Contains('A')) b["m1"].StopError = Error();
        if (targets.Contains('B')) b["m2"].StopError = Error();
        if (targets.Contains('Q')) b["m1"].QueueError = true;
        if (targets.Contains('O')) b["v1"].StopError = Error();
        if (targets.Contains('E')) b.Timer.StopError = Error();
        b.Ui.StopAll();
        b.Idle();
        Assert.IsGreaterThan(0, b.Timer.Stops);
        Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
        bool global = targets.IndexOfAny(['E', 'O', 'Q']) >= 0;
        Assert.AreEqual(global ? AppMode.Error : AppMode.Stopped, b.S.Mode);
        Assert.AreEqual(targets.Contains('O'), b.S.NeedsAudioCheckWarning);
        if (targets.Contains('O')) Assert.Contains("相手へ音が届いていないか", b.S.ErrorMessage!);
        for (int i = 0; i < 2; i++)
        {
            if (!targets.Contains("AB"[i])) continue;
            var p = b[$"m{i + 1}"];
            Assert.AreEqual(1, p.QueueStops);
            Assert.IsTrue(p.Disposed);
            if (!global) Assert.IsTrue(b.S.Sources[i].NeedsReselect);
        }
        Assert.HasCount(4, b.Ports);
    }

    [TestMethod]
    [DataRow(AppMode.Checking, false)]
    [DataRow(AppMode.Sending, false)]
    [DataRow(AppMode.Checking, true)]
    [DataRow(AppMode.Sending, true)]
    public void PreviewSwitchZeroPartsAndDeadlineBoundary(AppMode target, bool expire)
    {
        // Zero-part synchronous switch: park reconciler at "reconcile" while Stopped FIRST, then StartPreview -> switch!
        if (!expire)
        {
            using var r0 = new RecoveryRig();
            r0.Table();
            var reconcileHold = r0.Hold("reconcile");
            try
            {
                // Request a reconcile pass while Stopped and confirm the reconciler thread is parked on the gate.
                r0.Ui.ToggleRowMute(r0.A);
                reconcileHold.Wait();
                r0.Ui.ToggleRowMute(r0.A);

                r0.Ui.StartPreview();
                Assert.IsEmpty(r0.Parts, "Reconciler is parked before ReconcileOnce so 0 parts are guaranteed.");

                if (target == AppMode.Checking) r0.Ui.StartCheck();
                else r0.Ui.StartSend();

                Assert.AreEqual(target, r0.S.Mode);
                Assert.IsTrue(r0.S.IsStarting);
                Assert.IsFalse(r0.S.IsStopping);
                Assert.IsEmpty(r0.Parts);
            }
            finally { reconcileHold.Release(); }

            r0.Idle();
            Assert.AreEqual(target, r0.S.Mode);
            Assert.IsFalse(r0.S.IsStarting);
            Assert.IsFalse(r0.S.IsStopping);
            Assert.AreEqual(1, r0.Creates("e1"));
            Assert.AreEqual(target == AppMode.Sending ? 1 : 0, r0.Creates("v1"));
        }

        // Timed boundary: 4,999 ms executes switch once and WaitForReconcileIdle returns reconciled; 5,000 ms discards!
        using var r = new RecoveryRig();
        r.Table();
        r.Start(AppMode.Preview);
        var hold = r.Hold("stop:m1");
        try
        {
            if (target == AppMode.Checking) r.Ui.StartCheck();
            else r.Ui.StartSend();
            hold.Wait();

            // During preview stop: all start flags false and direct calls rejected.
            Assert.IsTrue(r.S.IsStopping);
            Assert.IsFalse(r.S.CanStartPreview);
            Assert.IsFalse(r.S.CanStartCheck);
            Assert.IsFalse(r.S.CanStartSend);
            r.Ui.StartPreview();
            r.Ui.StartCheck();
            r.Ui.StartSend();

            if (expire)
                RecoveryRig.Until(() => r.Ui.IsQueueStopComplete(r["m1"]));
            r.Advance(expire ? 5000 : 4999, monitor: false);
            hold.Release();
            r.Idle();

            if (expire)
            {
                Assert.AreEqual(AppMode.Stopped, r.S.Mode);
                Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
            }
            else
            {
                Assert.AreEqual(target, r.S.Mode);
                Assert.IsFalse(r.S.IsStarting);
                Assert.AreEqual(1, r.Creates("e1"));
                Assert.AreEqual(target == AppMode.Sending ? 1 : 0, r.Creates("v1"));
            }
        }
        finally { hold.Release(); }
    }

    [TestMethod]
    [DataRow("fail-before-last")]
    [DataRow("fail-on-last")]
    [DataRow("restop")]
    [DataRow("overlay")]
    [DataRow("settings-overlay")]
    [DataRow("external-overlay")]
    [DataRow("power-suspend")]
    [DataRow("power-resume-only")]
    [DataRow("shutdown")]
    [DataRow("preset-valid")]
    [DataRow("preset-broken")]
    public async Task PreviewSwitchCancellationPaths(string reason)
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        await r.Ui.SavePresetAsync("saved").WaitAsync(Watchdog);
        r.Files["broken"] = "{";
        r.Start(AppMode.Preview);

        var h1 = r.Hold("stop:m1");
        var h2 = r.Hold("stop:m2");
        try
        {
            if (reason == "fail-before-last") r["m1"].StopError = true;
            if (reason == "fail-on-last") r["m2"].StopError = true;

            r.Ui.StartSend();
            h1.Wait();
            h2.Wait();

            Task presetTask = Task.CompletedTask;
            if (reason == "restop") r.Ui.StopAll();
            else if (reason == "overlay") r.Ui.OpenAddSourceOverlay();
            else if (reason == "settings-overlay") r.Ui.OpenSettingsOverlay();
            else if (reason == "external-overlay")
            {
                r.Ui.SetExternalOverlayOpen(true);
                Assert.IsFalse(r.S.CanStartPreview);
                Assert.IsFalse(r.S.CanStartCheck);
                Assert.IsFalse(r.S.CanStartSend);
                // Closing external overlay before stop completes must NOT revive the cancelled reservation.
                r.Ui.SetExternalOverlayOpen(false);
            }
            else if (reason == "power-suspend") r.Ui.OnPowerSuspend();
            else if (reason == "power-resume-only") r.Ui.OnPowerResume(PowerResumeKind.Automatic);
            else if (reason == "shutdown") r.Ui.BeginShutdown();
            else if (reason == "preset-valid") presetTask = r.Ui.LoadPresetAsync("saved");
            else if (reason == "preset-broken") presetTask = r.Ui.LoadPresetAsync("broken");

            if (reason is "preset-valid" or "preset-broken")
                await presetTask.WaitAsync(Watchdog);

            h1.Release();
            RecoveryRig.Until(() => r.Result(r["m1"]) != null);
            h2.Release();
            r.Idle();

            Assert.AreEqual(AppMode.Stopped, r.S.Mode);
            Assert.AreEqual(0, r.Parts.Count(p => !p.Input), $"Switch must be cancelled for {reason}.");
        }
        finally
        {
            h1.Release();
            h2.Release();
        }
    }
}
