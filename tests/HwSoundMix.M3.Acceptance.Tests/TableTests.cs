namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class TableTests
{
    private static void Refused(ActionResult r)
    {
        Assert.IsFalse(r.Succeeded);
        Assert.IsFalse(string.IsNullOrWhiteSpace(r.Message));
    }

    [TestMethod]
    public void RenamedDeviceCannotDuplicateOrRestartRunningOutput()
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        foreach (var device in new[] { Ear(1), Virtual(1) })
        {
            var port = b[device.Id];
            Refused(b.Ui.AddDestination(device with { Name = "Renamed" }));
            b.Idle();
            Assert.AreSame(port, b[device.Id]);
            Assert.AreEqual(device.Name, b.S.Destinations.Single(d => d.Kind == device.Kind).Target.DeviceName);
        }
    }

    [TestMethod]
    public async Task UniqueTargets()
    {
        using var b = new Bench();
        b.Table();
        Refused(b.Ui.AddMicrophoneSource(Mic(1)));
        Refused(b.Ui.AddDestination(Virtual(1)));
        Refused(b.Ui.AddDestination(Ear(2)));
        Refused(b.Ui.ReselectSourceToMicrophone(b.B, Mic(1)));
        Ok(b.Ui.AddDestination(Virtual(2)));
        Refused(b.Ui.ReselectDestination(b.V, Virtual(2)));
        b.Ui.OpenAddSourceOverlay();
        await b.Tasks();
        var choices = b.S.Overlay.Candidates.Where(c => c.IsApp).ToArray();
        Assert.HasCount(2, choices);
        Assert.AreEqual(choices[0].DisplayName, choices[1].DisplayName);
        Assert.AreNotEqual(choices[0].DetailText, choices[1].DetailText);
        foreach (var c in choices)
        {
            Assert.Contains("起動", c.DetailText!);
            Ok(b.Ui.SelectOverlayCandidate(c.CandidateKey));
        }
        b.Ui.CloseOverlay();
        Refused(b.Ui.AddAppSource(Call(1)));
        Refused(b.Ui.ReselectSourceToApp(b.A, Call(2)));
        Assert.HasCount(4, b.S.Sources);
        Assert.HasCount(3, b.S.Destinations);
    }

    [TestMethod]
    public async Task UnsupportedApps()
    {
        using var b = new Bench { SupportsApps = false };
        b.Ui.OpenAddSourceOverlay();
        await b.Tasks();
        Assert.IsFalse(b.S.Overlay.AppsSupported);
        Assert.AreEqual("アプリの音を選ぶにはWindows 11が必要です", b.S.Overlay.AppsUnsupportedMessage);
        Assert.IsTrue(b.S.Overlay.Candidates.Any(c => c.IsMicrophone && c.CanSelect));
        Assert.IsFalse(b.S.Overlay.Candidates.Any(c => c.IsApp && c.CanSelect));
        b.Ui.CloseOverlay();
        Refused(b.Ui.AddAppSource(Call(1)));
        Assert.IsEmpty(b.S.Sources);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OverlayCapacity(bool sources)
    {
        using var b = new Bench
        {
            Mics = Enumerable.Range(1, 17).Select(Mic).ToArray(),
            Outputs = Enumerable.Range(1, 9).Select(Virtual).ToArray()
        };
        if (sources) b.Ui.OpenAddSourceOverlay();
        else b.Ui.OpenAddDestinationOverlay();
        await b.Tasks();
        int max = sources ? 16 : 8;
        for (int i = 0; i < max - (sources ? 0 : 1); i++)
        {
            var next = b.S.Overlay.Candidates.First(c => c.CanSelect);
            Assert.AreEqual(next.CandidateKey, b.S.Focus.CandidateKey);
            Ok(b.Ui.SelectOverlayCandidate(next.CandidateKey));
            Assert.IsTrue(b.S.Overlay.IsOpen);
            var added = b.S.Overlay.Candidates.Single(c => c.CandidateKey == next.CandidateKey);
            Assert.IsTrue(added.IsAlreadyAdded);
            Assert.IsFalse(string.IsNullOrEmpty(added.AddedTableName));
        }
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.AreEqual(FocusArea.OverlayCloseButton, b.S.Focus.Area);
            Assert.IsFalse(string.IsNullOrEmpty(b.S.Overlay.LimitMessage));
            Assert.IsTrue(b.S.Overlay.Candidates.All(c => !c.CanSelect && !string.IsNullOrEmpty(c.DisabledReason)));
            Refused(b.Ui.SelectOverlayCandidate(b.S.Overlay.Candidates.Last().CandidateKey));
            if (pass == 0)
            {
                b.Ui.RefreshOverlay();
                await b.Tasks();
            }
        }
        b.Ui.CloseOverlay();
        Refused(sources ? b.Ui.AddMicrophoneSource(Mic(17)) : b.Ui.AddDestination(Virtual(9)));
        Assert.AreEqual(max, sources ? b.S.Sources.Count : b.S.Destinations.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void UndoMuted(bool row)
    {
        using var b = new Bench();
        b.Table();
        foreach (var c in b.S.Cells.Values)
        {
            b.Ui.ToggleCellMute(c.SourceId, c.DestinationId);
            b.Ui.SetCellVolume(c.SourceId, c.DestinationId, 50);
            b.Ui.ToggleCellLock(c.SourceId, c.DestinationId);
        }
        b.Start();
        if (row) b.Ui.RemoveSource(b.A);
        else b.Ui.RemoveDestination(b.V);
        b.Idle();
        Assert.IsTrue(b.S.CanUndo);
        Ok(b.Ui.Undo());
        Assert.IsFalse(b.S.CanUndo);
        Assert.HasCount(4, b.S.Cells);
        foreach (var cell in b.S.Cells.Values)
        {
            bool restored = row ? cell.SourceId == b.A : cell.DestinationId == b.V;
            Assert.AreEqual(restored, cell.CellMuted);
            Assert.IsTrue(cell.Locked);
            Assert.AreEqual(50, cell.VolumePercent);
        }
        b.Expect("v1", row ? -.0625f : 0);
    }

    [TestMethod]
    [DataRow("add")]
    [DataRow("assign")]
    [DataRow("load")]
    public async Task InvalidateUndo(string action)
    {
        using var b = new Bench();
        b.Table();
        await b.Ui.SavePresetAsync("table");
        b.Ui.RemoveSource(b.A);
        if (action == "load") await b.Ui.LoadPresetAsync("table");
        if (action == "add") Ok(b.Ui.AddMicrophoneSource(Mic(1)));
        if (action == "assign") Ok(b.Ui.ReselectSourceToMicrophone(b.A, Mic(1)));
        Assert.IsFalse(b.S.CanUndo);
        Assert.IsFalse(b.Ui.Undo().Succeeded);
        Assert.HasCount(1, b.S.Sources.Where(s => s.Target.MicrophoneId == "m1"));
    }

    [TestMethod]
    public async Task WarningsFollowAppRow()
    {
        using var b = new Bench { Relation = ProcessRelation.Related };
        Ok(b.Ui.AddAppSource(Call(1)));
        Ok(b.Ui.AddAppSource(Call(2)));
        Ok(b.Ui.AddDestination(Virtual(1)));
        await b.Tasks();
        Assert.IsTrue(b.S.Sources.All(s => s.HasParentChildWarning));
        Ok(b.Ui.SetDestinationTargetApp(b.V, b.A));
        b.Ui.ToggleCellMute(b.A, b.V);
        Assert.IsTrue(b.S.Cells[(b.A, b.V)].HasSelfLoopbackWarning);
        Assert.IsFalse(b.S.Cells[(b.A, b.V)].CellMuted);
        Ok(b.Ui.ReselectSourceToApp(b.A, Call(3)));
        Assert.AreEqual(b.A, b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).TargetAppSourceId);
        Ok(b.Ui.ReselectSourceToMicrophone(b.A, Mic(1)));
        Assert.IsNull(b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).TargetAppSourceId);
        Assert.IsFalse(b.Ui.SetDestinationTargetApp(b.V, b.A).Succeeded);
        b.Ui.SetCellMute(b.A, b.V, false);
        Assert.IsFalse(b.S.Cells[(b.A, b.V)].HasSelfLoopbackWarning);
        Ok(b.Ui.SetDestinationTargetApp(b.V, b.B));
        b.Ui.RemoveSource(b.B);
        Assert.IsNull(b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).TargetAppSourceId);
    }

    [TestMethod]
    public async Task KeyboardJourney()
    {
        using var b = new Bench();
        void At(FocusArea area, int id = 0, int second = 0) =>
            Assert.AreEqual(new FocusTarget(area, id, second), b.S.Focus);
        void Choose() => Ok(b.Ui.SelectOverlayCandidate(b.S.Focus.CandidateKey!));
        At(FocusArea.AddSourceButton);
        b.Ui.OpenAddSourceOverlay();
        await b.Tasks();
        Choose();
        Choose();
        b.Ui.CloseOverlay();
        int first = b.A, last = b.B;
        At(FocusArea.SourceHeader, last);
        b.Ui.MoveTableFocus(ArrowDirection.Up);
        At(FocusArea.SourceHeader, first);
        b.Ui.MoveTableFocus(ArrowDirection.Up);
        At(FocusArea.AddSourceButton);
        b.Ui.MoveTableFocus(ArrowDirection.Right);
        At(FocusArea.AddDestinationButton);
        b.Ui.OpenAddDestinationOverlay();
        await b.Tasks();
        Choose();
        Choose();
        b.Ui.CloseOverlay();
        int left = b.V, right = b.S.Destinations.Last().Id;
        At(FocusArea.DestinationHeader, right);
        b.Ui.MoveTableFocus(ArrowDirection.Down);
        At(FocusArea.Cell, first, right);
        b.Ui.MoveTableFocus(ArrowDirection.Left);
        At(FocusArea.Cell, first, left);
        b.Ui.MoveTableFocus(ArrowDirection.Left);
        At(FocusArea.Cell, first, b.E);
        b.Ui.MoveTableFocus(ArrowDirection.Left);
        At(FocusArea.SourceHeader, first);
        b.Ui.OpenReselectSourceOverlay(first);
        await b.Tasks();
        Ok(b.Ui.SelectOverlayCandidate(b.S.Overlay.Candidates.Single(c => c.DeviceId == "m3").CandidateKey));
        Assert.IsFalse(b.S.Overlay.IsOpen);
        At(FocusArea.SourceHeader, first);
        b.Ui.HandleTableShortcut("Delete");
        At(FocusArea.SourceHeader, last);
        b.Ui.HandleTableShortcut("Delete");
        At(FocusArea.AddSourceButton);
        b.Ui.MoveTableFocus(ArrowDirection.Right);
        b.Ui.MoveTableFocus(ArrowDirection.Right);
        At(FocusArea.DestinationHeader, b.E);
        b.Ui.MoveTableFocus(ArrowDirection.Right);
        At(FocusArea.DestinationHeader, left);
        b.Ui.MoveTableFocus(ArrowDirection.Right);
        b.Ui.HandleTableShortcut("Delete");
        At(FocusArea.DestinationHeader, left);
        b.Ui.HandleTableShortcut("Delete");
        At(FocusArea.DestinationHeader, b.E);
    }

    [TestMethod]
    public async Task RefreshMissingChoice()
    {
        using var b = new Bench { Apps = [] };
        b.Ui.OpenAddSourceOverlay();
        await b.Tasks();
        b.Ui.MoveOverlayTab();
        var middle = b.S.Focus;
        Assert.AreEqual(b.S.Overlay.Candidates[1].CandidateKey, middle.CandidateKey);
        b.Ui.RefreshOverlay();
        await b.Tasks();
        Assert.AreEqual(middle, b.S.Focus);
        b.Mics = [Mic(1), Mic(3)];
        b.Ui.RefreshOverlay();
        await b.Tasks();
        Assert.AreEqual(b.S.Overlay.Candidates.Single(c => c.DeviceId == "m3").CandidateKey,
            b.S.Focus.CandidateKey, "消えた項目の次の［追加］へ移る");
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task RefreshLastChoice(bool sources, bool removeAll)
    {
        using var b = new Bench { Apps = [], Outputs = [Virtual(1), Virtual(2), Virtual(3)] };
        if (sources)
        {
            b.Ui.OpenAddSourceOverlay();
        }
        else
        {
            // Keep playback devices visible but unavailable after the virtual mics.
            Ok(b.Ui.AddDestination(Ear(1)));
            b.Ui.OpenAddDestinationOverlay();
        }
        await b.Tasks();
        var choices = b.S.Overlay.Candidates.Where(c => c.CanSelect).ToArray();
        Assert.HasCount(3, choices);
        b.Ui.MoveOverlayTab();
        b.Ui.MoveOverlayTab();
        Assert.AreEqual(choices[2].CandidateKey, b.S.Focus.CandidateKey);

        if (sources) b.Mics = removeAll ? [] : [Mic(1), Mic(2)];
        else b.Outputs = removeAll ? [] : [Virtual(1), Virtual(2)];
        b.Ui.RefreshOverlay();
        await b.Tasks();

        Assert.IsTrue(b.S.Overlay.IsOpen);
        Assert.IsFalse(b.S.Overlay.Candidates.Any(c => c.CandidateKey == choices[2].CandidateKey));
        if (removeAll)
        {
            Assert.IsFalse(b.S.Overlay.Candidates.Any(c => c.CanSelect));
            Assert.AreEqual(FocusArea.OverlayCloseButton, b.S.Focus.Area);
        }
        else
        {
            Assert.AreEqual(FocusArea.OverlayCandidate, b.S.Focus.Area);
            Assert.AreEqual(choices[1].CandidateKey, b.S.Focus.CandidateKey);
        }
    }

    [TestMethod]
    [DataRow(AppMode.Stopped, true)]
    [DataRow(AppMode.Stopped, false)]
    [DataRow(AppMode.Checking, true)]
    [DataRow(AppMode.Checking, false)]
    [DataRow(AppMode.Sending, true)]
    [DataRow(AppMode.Sending, false)]
    public async Task StopWithOverlay(AppMode mode, bool settings)
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.E);
        b.Ui.ToggleCellMute(b.B, b.V);
        b.Start(mode);
        if (settings) b.Ui.OpenSettingsOverlay();
        else b.Ui.OpenAddSourceOverlay();
        await b.Tasks();
        Assert.AreEqual(settings ? FocusArea.OverlayAutoReduceToggle : FocusArea.OverlayCandidate, b.S.Focus.Area);
        Assert.IsFalse(b.S.CanStartCheck || b.S.CanStartSend || b.S.CanUsePresetControls ||
            b.S.CanOpenSettings || b.S.CanAddSource || b.S.CanAddDestination);
        Assert.IsTrue(b.S.CanStopAll);
        Assert.AreEqual(mode == AppMode.Sending, b.S.CanStopSend);
        foreach (var key in new[] { "M", "K", "L", "+", "0", "Delete" })
            Assert.IsFalse(b.Ui.HandleTableShortcut(key));
        b.Ui.StartSend();
        b.Ui.StartCheck();
        Assert.AreEqual(mode, b.S.Mode);
        if (mode != AppMode.Stopped) b.Expect("e1", .25f);
        if (mode == AppMode.Sending)
        {
            b.Expect("v1", -.125f);
            for (int i = 0; i < b.S.Overlay.Candidates.Count + 4 && b.S.Focus.Area != FocusArea.StopSendingButton; i++)
            {
                b.Ui.MoveOverlayTab();
                Assert.AreNotEqual(FocusArea.StopAllButton, b.S.Focus.Area);
            }
            Assert.AreEqual(FocusArea.StopSendingButton, b.S.Focus.Area);
            b.Ui.StopSend();
            b.Idle();
            Assert.AreEqual(FocusArea.StopAllButton, b.S.Focus.Area);
            Assert.IsTrue(b.S.Overlay.IsOpen);
            Assert.AreEqual(AppMode.Checking, b.S.Mode);
            Level(b["v1"].Read(), 0);
        }
        b.Ui.StopAll();
        b.Idle();
        Assert.IsTrue(b.S.Overlay.IsOpen);
        Assert.AreEqual(AppMode.Stopped, b.S.Mode);
        Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
    }

    [TestMethod]
    public async Task ReselectColumnAndClose()
    {
        using var b = new Bench();
        b.Table();
        b.Outputs = [Virtual(1), Virtual(2), Virtual(3)];
        b.Ui.OpenReselectDestinationOverlay(b.V);
        await b.Tasks();
        Assert.IsTrue(b.S.Overlay.Candidates.All(c => c.IsVirtualMic));
        var next = b.S.Overlay.Candidates.Single(c => c.DeviceId == "v2");
        Ok(b.Ui.SelectOverlayCandidate(next.CandidateKey));
        Assert.IsFalse(b.S.Overlay.IsOpen);
        Assert.AreEqual("v2", b.S.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Target.DeviceId);
        var header = new FocusTarget(FocusArea.DestinationHeader, b.V);
        Assert.AreEqual(header, b.S.Focus);
        b.Ui.OpenAddDestinationOverlay();
        await b.Tasks();
        Assert.IsTrue(b.S.Overlay.Candidates.All(c => c.IsVirtualMic));
        b.Ui.HandleTableShortcut("Escape");
        Assert.AreEqual(header, b.S.Focus);
        b.Ui.OpenSettingsOverlay();
        Assert.IsTrue(b.Ui.HandleTableShortcut("Space"));
        Assert.IsFalse(b.S.AutoReduce);
        b.Ui.CloseOverlay();
        Assert.AreEqual(header, b.S.Focus);
    }

    [TestMethod]
    public void ErrorClosesOverlay()
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        b.Ui.OpenSettingsOverlay();
        b.Timer.Fail();
        b.Ui.Poll();
        b.Idle();
        Assert.IsFalse(b.S.Overlay.IsOpen);
        Assert.AreEqual(FocusArea.ReturnToStoppedButton, b.S.Focus.Area);
        b.Ui.ReturnToStoppedFromError();
        Assert.AreEqual(AppMode.Stopped, b.S.Mode);
    }
}
