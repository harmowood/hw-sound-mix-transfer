namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RoutingTests
{
    [TestMethod]
    public async Task ColdStart()
    {
        using var b = new Bench();
        Assert.IsEmpty(b.Ports);
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        await b.Ui.SavePresetAsync("previous");
        using var next = new Bench(previous: b.Files["previous"]);
        next.Idle();
        Assert.IsEmpty(next.Ports);
        await next.Ui.LoadPresetAsync("previous");
        next.Idle();
        Assert.AreEqual("previous", next.S.PresetName);
        Assert.AreEqual(AppMode.Stopped, next.S.Mode);
        Assert.AreEqual(EngineState.Stopped, next.Engine.Status.State);
        Assert.IsEmpty(next.Ports);
    }

    [TestMethod]
    public void NewRoutes()
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        Assert.HasCount(4, b.S.Cells);
        Assert.IsTrue(b.S.Cells.Values.All(c => c.CellMuted && !c.Locked && c.VolumePercent == 100));
        for (int i = 0; i < 8; i++)
        {
            b.Tick();
            Level(b["v1"].Read(), 0);
            Level(b["e1"].Read(), 0);
        }
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Expect("v1", .25f);
        b.Expect("e1", 0);
    }

    [TestMethod]
    public void MuteLayers()
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        b.Ui.SetCellVolume(b.A, b.V, 50);
        foreach (int mask in new[] { 1, 3, 2, 6, 7, 5, 4, 0 })
        {
            bool cell = (mask & 1) != 0, row = (mask & 2) != 0, column = (mask & 4) != 0;
            b.Ui.SetRowMute(b.A, row);
            b.Ui.SetColumnMute(b.V, column);
            b.Ui.SetCellMute(b.A, b.V, cell);
            var c = b.S.Cells[(b.A, b.V)];
            Assert.AreEqual((cell, row, column, mask != 0),
                (c.CellMuted, c.IsRowMuted, c.IsColumnMuted, c.EffectivelyMuted));
            Assert.AreEqual(row, c.ExternalMuteReason?.Contains("行") == true);
            Assert.AreEqual(column, c.ExternalMuteReason?.Contains("列") == true);
            b.Expect("v1", mask == 0 ? .125f : 0);
        }
    }

    [TestMethod]
    public void LockedCell()
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        b.Ui.SetFocus(new(FocusArea.Cell, b.A, b.V));
        b.Ui.SetCellVolume(b.A, b.V, 50);
        Assert.IsTrue(b.Ui.HandleTableShortcut("K"));
        b.Ui.SetCellVolume(b.A, b.V, 175);
        foreach (var key in new[] { "+", "-", "0", "M", "L" })
        {
            Assert.IsTrue(b.Ui.HandleTableShortcut(key));
            Assert.AreEqual(50, b.S.Cells[(b.A, b.V)].VolumePercent);
        }
        Assert.IsTrue(b.S.Cells[(b.A, b.V)].Locked);
        Assert.IsTrue(b.S.Cells[(b.A, b.V)].IsListening);
        b.Expect("e1", .125f);
        b.Expect("v1", .125f);
        b.Ui.StopAll();
        b.Idle();
        Assert.AreEqual(AppMode.Stopped, b.S.Mode);
        Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
    }

    [TestMethod]
    public void CheckSendCheck()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start(AppMode.Checking);
        Assert.IsFalse(b.Ports.Any(p => p.Id == "v1"));
        var ear = b["e1"];
        Ok(b.Ui.ToggleListenDestination(b.V));
        b.Expect("e1", .25f);
        b.Ui.StartSend();
        b.Expect("v1", .25f);
        b.Tick();
        b.Tick();
        Assert.IsGreaterThanOrEqualTo(960, b["v1"].Queue.Stats.QueuedFrames);
        b.Ui.StopSend();
        b.Idle();
        Assert.AreEqual(AppMode.Checking, b.S.Mode);
        Level(b["v1"].Read(), 0);
        Assert.IsTrue(b["v1"].Stops > 0);
        Assert.AreSame(ear, b["e1"]);
        Assert.AreEqual(ListeningKind.Destination, b.S.Listening.Kind);
        b.Expect("e1", .25f);
        b.Ui.StartSend();
        b.Expect("v1", .25f);
        b.Ui.StopAll();
        b.Idle();
        Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
    }

    [TestMethod]
    [DataRow(CaptureState.Lost)]
    [DataRow(CaptureState.Failed)]
    public void NoAutomaticReplacement(CaptureState state)
    {
        using var b = new Bench();
        b.Table();
        Ok(b.Ui.AddAppSource(Call(1)));
        int app = b.S.Sources.Last().Id;
        b.Ui.ToggleCellMute(b.B, b.E);
        b.Ui.ToggleCellMute(app, b.V);
        b.Start();
        b.Expect("v1", .25f);
        var source = b["824601"];
        var output = b["v1"];
        source.State = output.State = state;
        b.Ui.Poll();
        b.Idle();
        Assert.IsTrue(b.S.Sources.Last().NeedsReselect && b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).NeedsReselect);
        Assert.AreEqual("", b.S.Sources.Last().Meter.DisplayDb);
        Assert.AreEqual("", b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Meter.DisplayDb);
        b.Expect("e1", -.125f);
        b.Apps = [Call(2)];
        b.Ui.StopAll();
        b.Idle();
        b.Start();
        b.Expect("e1", -.125f);
        Assert.HasCount(1, b.Ports.Where(p => p.Id == "v1"));
        Assert.HasCount(1, b.Ports.Where(p => p.Id.StartsWith("8246")));
        Ok(b.Ui.ReselectSourceToApp(app, Call(2)));
        Ok(b.Ui.ReselectDestination(b.V, Virtual(1)));
        b.Idle();
        b.Ui.SetRowMute(app, false);
        b.Ui.SetColumnMute(b.V, false);
        b.Expect("v1", .25f);
    }

    [TestMethod]
    [DataRow(AppMode.Stopped, "live")]
    [DataRow(AppMode.Checking, "live")]
    [DataRow(AppMode.Sending, "live")]
    [DataRow(AppMode.Stopped, "lost")]
    [DataRow(AppMode.Checking, "lost")]
    [DataRow(AppMode.Sending, "lost")]
    [DataRow(AppMode.Stopped, "empty")]
    [DataRow(AppMode.Checking, "empty")]
    [DataRow(AppMode.Sending, "empty")]
    public async Task Reassign(AppMode mode, string origin)
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Ui.SetCellVolume(b.A, b.V, 50);
        if (origin == "empty")
        {
            await b.Ui.SavePresetAsync("saved");
            b.Mics = [Mic(2), Mic(3)];
            b.Outputs = [Virtual(2)];
            await b.Ui.LoadPresetAsync("saved");
            b.Idle();
            Assert.IsFalse(b.S.Sources[0].Target.IsAssigned || b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Target.IsAssigned);
        }
        if (origin == "lost")
        {
            b.Start();
            b["m1"].State = b["v1"].State = CaptureState.Lost;
            b.Ui.Poll();
            b.Idle();
            b.Ui.StopAll();
            b.Idle();
        }
        b.Start(mode);
        Ok(b.Ui.ReselectSourceToMicrophone(b.A, Mic(3)));
        b.Idle();
        bool sending = mode == AppMode.Sending;
        Assert.AreEqual(sending, b.S.Sources[0].RowMuted);
        if (sending && origin == "live") b.Expect("v1", 0);
        Ok(b.Ui.ReselectDestination(b.V, Virtual(2)));
        b.Idle();
        Assert.AreEqual(sending, b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).ColumnMuted);
        Assert.IsFalse(b.S.Cells[(b.A, b.V)].CellMuted);
        Assert.AreEqual(50, b.S.Cells[(b.A, b.V)].VolumePercent);
        if (sending)
        {
            b.Expect("v2", 0);
            b.Ui.ToggleRowMute(b.A);
            b.Expect("v2", 0);
            b.Ui.ToggleColumnMute(b.V);
        }
        else
        {
            Assert.IsFalse(b.Ports.Any(p => p.Id == "v2"));
            b.Start();
        }
        b.Expect("v2", .125f);
    }
}
