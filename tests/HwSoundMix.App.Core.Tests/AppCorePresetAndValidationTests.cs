using HwSoundMix.Capture;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class AppCorePresetAndValidationTests
{
    [TestMethod]
    public async Task DeviceNamesComeFromCurrentCatalogAndNeverIdentifyOrPersistTargets()
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        var ear = new OutputDeviceInfo("e", "OldHeadphones", DestinationKind.Ear, false);
        var mic = new OutputDeviceInfo("v", "OldInput", DestinationKind.VirtualMic, false);
        Assert.IsTrue(ui.AddDestination(ear).Succeeded);
        int id = ui.AddDestination(mic).ExistingId!.Value;
        ui.RenameDestination(id, "Call");
        var before = ui.GetSnapshot().Destinations;
        Assert.AreEqual(ear.Name, before[0].Target.DeviceName);
        Assert.AreEqual(mic.Name, before[1].Target.DeviceName);
        await ui.SavePresetAsync("names");
        string json = h.Presets.GetRaw("names")!;
        Assert.DoesNotContain("devicename", json.ToLowerInvariant());
        Assert.DoesNotContain(ear.Name, json);
        Assert.DoesNotContain(mic.Name, json);

        h.DestCatalog.PlaybackDevices.Add(ear with { Name = "NewHeadphones" });
        h.DestCatalog.VirtualMics.Add(mic with { Name = "NewInput" });
        await ui.LoadPresetAsync("names");
        var after = ui.GetSnapshot().Destinations;
        Assert.AreEqual("NewHeadphones", after[0].Target.DeviceName);
        Assert.AreEqual("NewInput", after[1].Target.DeviceName);
        Assert.AreEqual("Call", after[1].Name);
        for (int i = 0; i < 2; i++)
        {
            Assert.AreEqual(before[i].Target, after[i].Target);
            Assert.AreEqual(before[i].Target.GetHashCode(), after[i].Target.GetHashCode());
        }
        ui.ClearMonitorDevice(after[0].Id);
        Assert.IsNull(ui.GetSnapshot().Destinations[0].Target.DeviceName);
    }

    [TestMethod]
    public async Task MonitorStartsSilentAndSurvivesDeleteAndBrokenPreset()
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        h.DestCatalog.PlaybackDevices.Add(new OutputDeviceInfo("default", "既定", DestinationKind.Ear, false));
        var monitor = ui.GetSnapshot().Destinations.Single();
        Assert.AreEqual(DestinationKind.Ear, monitor.Kind);
        Assert.IsNull(monitor.Target.DeviceId);
        int source = ui.AddMicrophoneSource(new Microphone("m", "Mic")).ExistingId!.Value;
        var cell = ui.GetSnapshot().Cells[(source, monitor.Id)];
        Assert.AreEqual((100, true, false), (cell.VolumePercent, cell.CellMuted, cell.Locked));
        ui.SetCellMute(source, monitor.Id, false);
        ui.StartCheck();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Checking, ui.GetSnapshot().Mode);
        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        Assert.IsEmpty(h.Outputs.Created);
        ui.StopAll();
        ui.WaitForReconcileIdle();
        Assert.IsTrue(ui.AddDestination(h.DestCatalog.PlaybackDevices.Single()).Succeeded);
        ui.RemoveSource(source);
        ui.SetFocus(new FocusTarget(FocusArea.DestinationHeader, monitor.Id));
        Assert.IsTrue(ui.HandleTableShortcut("Delete"));
        ui.RemoveDestination(monitor.Id);
        Assert.AreEqual("default", ui.GetSnapshot().Destinations.Single().Target.DeviceId);
        Assert.IsTrue(ui.Undo().Succeeded);
        Assert.AreEqual(source, ui.GetSnapshot().Sources.Single().Id);

        h.Presets.Seed("broken", "{");
        await ui.LoadPresetAsync("broken");
        var reset = ui.GetSnapshot().Destinations.Single();
        Assert.AreNotEqual(monitor.Id, reset.Id);
        Assert.AreEqual(DestinationTarget.Unassigned(DestinationKind.Ear, null), reset.Target);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task LegacyPresetKeepsEachRouteWhenMonitorMovesOrIsInserted(int monitorIndex)
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        var outputs = new List<PresetDestinationData>
        {
            new("A", DestinationKind.VirtualMic, false, "a", 1),
            new("B", DestinationKind.VirtualMic, true, "b", 0)
        };
        if (monitorIndex >= 0)
            outputs.Insert(monitorIndex, new("ヘッドホン", DestinationKind.Ear, true, "ear", null));
        if (monitorIndex == 2)
            h.DestCatalog.PlaybackDevices.Add(new OutputDeviceInfo("ear", "再生", DestinationKind.Ear, false));
        var cells = (from row in Enumerable.Range(0, 2)
                     from col in Enumerable.Range(0, outputs.Count)
                     select new PresetCellData(row, col, 50 + row * 20 + col * 5, row == col, col == 1)).ToArray();
        h.Presets.Seed("legacy", PresetSerializer.Serialize(new PresetData("legacy", true,
            [new("one", SourceKind.App, false, null, "one.exe"), new("two", SourceKind.App, false, null, "two.exe")],
            outputs, cells)));
        int previous = ui.GetSnapshot().Destinations[0].Id;
        await ui.LoadPresetAsync("legacy");
        var snap = ui.GetSnapshot();
        var monitor = snap.Destinations[0];
        Assert.AreNotEqual(previous, monitor.Id);
        Assert.AreEqual(DestinationKind.Ear, monitor.Kind);
        CollectionAssert.AreEqual(new[] { "A", "B" }, snap.Destinations.Skip(1).Select(d => d.Name).ToArray());
        Assert.HasCount(6, snap.Cells);
        Assert.AreEqual(monitorIndex == 2 ? "ear" : null, monitor.Target.DeviceId);
        Assert.AreEqual(monitorIndex == 1 ? "ear" : null, monitor.Target.SavedDeviceId);
        foreach (var original in cells)
        {
            var output = outputs[original.DestinationIndex];
            var dest = snap.Destinations.Single(d => d.Name == output.Name);
            Assert.AreEqual(output.ColumnMuted, dest.ColumnMuted);
            Assert.AreEqual(output.TargetAppSourceIndex is int index ? snap.Sources[index].Id : (int?)null, dest.TargetAppSourceId);
            var cell = snap.Cells[(snap.Sources[original.SourceIndex].Id, dest.Id)];
            Assert.AreEqual((original.VolumePercent, original.Muted, original.Locked),
                (cell.VolumePercent, cell.CellMuted, cell.Locked));
        }
        if (monitorIndex < 0)
        {
            foreach (var source in snap.Sources)
            {
                var cell = snap.Cells[(source.Id, monitor.Id)];
                Assert.AreEqual((100, true, false), (cell.VolumePercent, cell.CellMuted, cell.Locked));
            }
        }
    }

    [TestMethod]
    public async Task SevenVirtualMicsLeaveMonitorSelectableAndEightMicPresetIsRejectedIntact()
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        var outputs = Enumerable.Range(1, 8)
            .Select(i => new PresetDestinationData($"mic{i}", DestinationKind.VirtualMic, false, $"v{i}", null)).ToArray();
        foreach (var output in outputs)
            Assert.AreEqual(output != outputs[^1], ui.AddDestination(new OutputDeviceInfo(
                output.DeviceId!, output.Name, output.Kind, false)).Succeeded);
        var device = new OutputDeviceInfo("ear", "Monitor", DestinationKind.Ear, false);
        Assert.IsTrue(ui.AddDestination(device).Succeeded);
        Assert.IsFalse(ui.AddDestination(device).Succeeded);
        var before = ui.GetSnapshot().Destinations.ToArray();
        Assert.HasCount(8, before);
        string raw = PresetSerializer.Serialize(new PresetData("eight", true, [], outputs, []));
        h.Presets.Seed("eight", raw);
        await ui.LoadPresetAsync("eight");
        CollectionAssert.AreEqual(before, ui.GetSnapshot().Destinations.ToArray());
        Assert.Contains("仮想マイクが8列", ui.GetSnapshot().Notice!);
        Assert.AreEqual(raw, h.Presets.GetRaw("eight"));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ClearMonitorStopsOutputAndPersistsUnassigned(bool send, bool listen)
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        int source = ui.AddMicrophoneSource(new Microphone("m", "Mic")).ExistingId!.Value;
        int vmic = ui.AddDestination(new OutputDeviceInfo("v", "V", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        var device = new OutputDeviceInfo("e", "E", DestinationKind.Ear, false);
        h.DestCatalog.PlaybackDevices.Add(device);
        int ear = ui.AddDestination(device).ExistingId!.Value;
        ui.SetCellVolume(source, ear, 75);
        ui.SetCellMute(source, ear, false);
        ui.ToggleCellLock(source, ear);
        if (send) ui.StartSend();
        else ui.StartCheck();
        ui.WaitForReconcileIdle();
        if (listen) Assert.IsTrue(ui.ToggleListenCell(source, vmic).Succeeded);
        ui.WaitForReconcileIdle();
        var output = h.Outputs.LatestFor("e")!;
        ui.ClearMonitorDevice(ear);
        ui.WaitForReconcileIdle();
        Assert.AreEqual(1, output.StopCalls);
        Assert.AreEqual(ListeningKind.None, ui.GetSnapshot().Listening.Kind);
        Assert.AreEqual(send ? AppMode.Sending : AppMode.Checking, ui.GetSnapshot().Mode);
        Assert.AreEqual(DestinationTarget.Unassigned(DestinationKind.Ear, null), ui.GetSnapshot().Destinations[0].Target);
        Assert.IsFalse(ui.GetSnapshot().CanUndo);
        await ui.SavePresetAsync("clear");
        await ui.LoadPresetAsync("clear");
        var snap = ui.GetSnapshot();
        Assert.AreEqual(DestinationTarget.Unassigned(DestinationKind.Ear, null), snap.Destinations[0].Target);
        var cell = snap.Cells[(snap.Sources.Single().Id, snap.Destinations[0].Id)];
        Assert.AreEqual((75, false, true), (cell.VolumePercent, cell.CellMuted, cell.Locked));
    }

    [TestMethod]
    public void C11_PresetSaveAndLoadPreservesAllFieldsStopsSendingOmitsPidAndFolderAndLeavesAppsUnassigned()
    {
        using var h = new TestHarness();
        h.SourceCatalog.Microphones.Add(new Microphone("mic-1", "ヘッドセット"));
        h.DestCatalog.VirtualMics.Add(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false));
        h.DestCatalog.PlaybackDevices.Add(new OutputDeviceInfo("ear-1", "ヘッドホン", DestinationKind.Ear, false));

        int micId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "自分のマイク")).ExistingId!.Value;
        int missingMicId = h.Controller.AddMicrophoneSource(new Microphone("mic-gone", "抜いたマイク")).ExistingId!.Value;
        int appId = h.Controller.AddAppSource(new PlayingApp(new ProcessKey(43210, 999_999), @"C:\Users\secret\App\chat.exe")).ExistingId!.Value;
        int vmicId = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int earId = h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "モニター出力", DestinationKind.Ear, false)).ExistingId!.Value;

        h.Controller.SetAutoReduce(false);
        h.Controller.SetRowMute(missingMicId, true);
        h.Controller.SetColumnMute(earId, true);
        Assert.IsTrue(h.Controller.SetDestinationTargetApp(vmicId, appId).Succeeded);
        h.Controller.SetCellVolume(micId, vmicId, 125);
        h.Controller.SetCellMute(micId, vmicId, false);
        h.Controller.ToggleCellLock(micId, vmicId);

        h.Controller.SavePresetAsync("座談会").Wait(TimeSpan.FromSeconds(5));

        // Verify saved JSON contains NO PID, NO folder/username path!
        string raw = h.Presets.GetRaw("座談会")!;
        Assert.IsNotNull(raw);
        Assert.DoesNotContain("43210", raw);
        Assert.DoesNotContain("secret", raw);
        Assert.DoesNotContain(@"C:\", raw);
        Assert.Contains("chat.exe", raw);

        // Start sending, then load preset while Sending -> must transition to Stopped!
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, h.Controller.GetSnapshot().Mode);

        h.Controller.LoadPresetAsync("座談会").Wait(TimeSpan.FromSeconds(5));
        h.Controller.WaitForReconcileIdle();

        AppSnapshot loaded = h.Controller.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, loaded.Mode);
        Assert.AreEqual("座談会", loaded.PresetName);
        Assert.IsFalse(loaded.AutoReduce);
        Assert.HasCount(3, loaded.Sources);
        Assert.HasCount(2, loaded.Destinations);

        // Mic-1 found -> assigned; mic-gone missing -> unassigned; app -> always unassigned!
        SourceSnapshot s0 = loaded.Sources[0];
        SourceSnapshot s1 = loaded.Sources[1];
        SourceSnapshot s2 = loaded.Sources[2];
        Assert.IsTrue(s0.Target.IsAssigned);
        Assert.IsFalse(s1.Target.IsAssigned);
        Assert.AreEqual("機器を選んでください", s1.StatusText);
        Assert.IsTrue(s1.RowMuted);
        Assert.IsFalse(s2.Target.IsAssigned);
        Assert.AreEqual("アプリを選んでください", s2.StatusText);
        Assert.AreEqual("chat.exe", s2.Target.AppExeName);

        // Destination fields & TargetAppSourceId restored
        DestinationSnapshot d0 = loaded.Destinations.First(d => d.Kind == DestinationKind.VirtualMic);
        DestinationSnapshot d1 = loaded.Destinations.Single(d => d.Kind == DestinationKind.Ear);
        Assert.AreEqual(s2.Id, d0.TargetAppSourceId);
        Assert.IsTrue(d1.ColumnMuted);

        // Cell settings restored including Locked!
        CellSnapshot c00 = loaded.Cells[(s0.Id, d0.Id)];
        Assert.AreEqual(125, c00.VolumePercent);
        Assert.IsFalse(c00.CellMuted);
        Assert.IsTrue(c00.Locked);
    }

    [TestMethod]
    public void C12_CorruptOrOutOfRangePresetStartsEmptyAndPreservesOriginalFile()
    {
        using var h = new TestHarness();
        h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク"));

        const string corruptJson = "{ broken json";
        h.Presets.Seed("broken", corruptJson);
        h.Controller.LoadPresetAsync("broken").Wait(TimeSpan.FromSeconds(5));

        AppSnapshot snap1 = h.Controller.GetSnapshot();
        Assert.IsEmpty(snap1.Sources);
        Assert.AreEqual(DestinationKind.Ear, snap1.Destinations.Single().Kind);
        Assert.AreEqual(corruptJson, h.Presets.GetRaw("broken"));

        // Out-of-range volume (250%)
        string outOfRange = """
        {
          "version": 1,
          "name": "badvol",
          "autoReduce": true,
          "sources": [{ "name": "M", "kind": "Microphone", "rowMuted": false, "microphoneId": "mic-1", "appExeName": null }],
          "destinations": [{ "name": "D", "kind": "VirtualMic", "columnMuted": false, "deviceId": "vmic-1", "targetAppSourceIndex": null }],
          "cells": [{ "sourceIndex": 0, "destinationIndex": 0, "volumePercent": 250, "muted": false, "locked": false }]
        }
        """;
        h.Presets.Seed("badvol", outOfRange);
        h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク"));
        h.Controller.LoadPresetAsync("badvol").Wait(TimeSpan.FromSeconds(5));

        AppSnapshot snap2 = h.Controller.GetSnapshot();
        Assert.IsEmpty(snap2.Sources);
        Assert.AreEqual(DestinationKind.Ear, snap2.Destinations.Single().Kind);
        Assert.AreEqual(outOfRange, h.Presets.GetRaw("badvol"));
    }

    [TestMethod]
    public void C13_FailedPresetSavePreservesUiStateAndExistingSavedFile()
    {
        using var h = new TestHarness();
        int micId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "元のマイク")).ExistingId!.Value;
        h.Controller.SavePresetAsync("座談会").Wait(TimeSpan.FromSeconds(5));
        string originalFile = h.Presets.GetRaw("座談会")!;

        // Modify UI state, then simulate write/replace failure.
        h.Controller.RenameSource(micId, "変更後のマイク");
        h.Presets.ThrowOnWrite = new IOException("Disk full");
        h.Controller.SavePresetAsync("座談会").Wait(TimeSpan.FromSeconds(5));

        Assert.AreEqual("変更後のマイク", h.Controller.GetSnapshot().Sources[0].Name);
        Assert.AreEqual(originalFile, h.Presets.GetRaw("座談会"));
        Assert.IsNotNull(h.Controller.GetSnapshot().Notice);

        // Also verify real LocalFilePresetStore atomic write preserves existing file on temp write failure (isolated temp folder).
        string tempDir = Path.Combine(Path.GetTempPath(), "hw-sound-mix-preset-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var fileStore = new LocalFilePresetStore(tempDir);
            fileStore.WriteJsonAtomic("test", "{\"ok\":1}");
            Assert.AreEqual("{\"ok\":1}", fileStore.ReadJson("test"));
            Assert.ThrowsExactly<ArgumentException>(() => fileStore.WriteJsonAtomic("../escape", "{}"));
            Assert.AreEqual("{\"ok\":1}", fileStore.ReadJson("test"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void C14_LimitsDuplicatesSameNameAppsAndUnsupportedOsBehaveAsDesigned()
    {
        using var h = new TestHarness();

        // 16 sources allowed; 17th rejected with reason.
        for (int i = 0; i < MixFormat.MaxSources; i++)
            Assert.IsTrue(h.Controller.AddMicrophoneSource(new Microphone($"mic-{i}", $"マイク{i}")).Succeeded);

        ActionResult src17 = h.Controller.AddMicrophoneSource(new Microphone("mic-16", "マイク16"));
        Assert.IsFalse(src17.Succeeded);
        Assert.IsFalse(string.IsNullOrWhiteSpace(src17.Message));
        Assert.IsFalse(h.Controller.GetSnapshot().CanAddSource);
        Assert.IsFalse(string.IsNullOrWhiteSpace(h.Controller.GetSnapshot().AddSourceDisabledReason));

        // 8 destinations (including 1 Ear); 2nd Ear rejected; 9th dest rejected.
        Assert.IsTrue(h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "ヘッドホン1", DestinationKind.Ear, false)).Succeeded);
        ActionResult ear2 = h.Controller.AddDestination(new OutputDeviceInfo("ear-2", "ヘッドホン2", DestinationKind.Ear, false));
        Assert.IsFalse(ear2.Succeeded);

        for (int i = 0; i < MixFormat.MaxOutputs - 1; i++)
            Assert.IsTrue(h.Controller.AddDestination(new OutputDeviceInfo($"vmic-{i}", $"仮想マイク{i}", DestinationKind.VirtualMic, false)).Succeeded);

        ActionResult dst9 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-extra", "仮想マイクExtra", DestinationKind.VirtualMic, false));
        Assert.IsFalse(dst9.Succeeded);
        Assert.IsFalse(h.Controller.GetSnapshot().CanAddDestination);

        // Duplicate mic & duplicate vmic rejected and point to existing ID.
        h.Controller.RemoveSource(h.Controller.GetSnapshot().Sources[^1].Id);
        h.Controller.RemoveDestination(h.Controller.GetSnapshot().Destinations[^1].Id);
        ActionResult dupMic = h.Controller.AddMicrophoneSource(new Microphone("mic-0", "別名"));
        Assert.IsFalse(dupMic.Succeeded);
        Assert.AreEqual(h.Controller.GetSnapshot().Sources[0].Id, dupMic.ExistingId);

        ActionResult dupVmic = h.Controller.AddDestination(new OutputDeviceInfo("vmic-0", "別名", DestinationKind.VirtualMic, false));
        Assert.IsFalse(dupVmic.Succeeded);

        // Two same-name apps distinguished by launch time!
        long ft1 = new DateTime(2026, 12, 28, 21, 58, 10, DateTimeKind.Local).ToFileTime();
        long ft2 = new DateTime(2026, 12, 28, 22, 03, 25, DateTimeKind.Local).ToFileTime();
        h.SourceCatalog.Apps.Add(new PlayingApp(new ProcessKey(1001, ft1), "chat.exe"));
        h.SourceCatalog.Apps.Add(new PlayingApp(new ProcessKey(1002, ft2), "chat.exe"));
        h.Controller.OpenAddSourceOverlay();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

        OverlaySnapshot ov = h.Controller.GetSnapshot().Overlay;
        var appCands = ov.Candidates.Where(c => c.IsApp).ToList();
        Assert.HasCount(2, appCands);
        Assert.AreNotEqual(appCands[0].DetailText, appCands[1].DetailText);
        h.Controller.CloseOverlay();

        // SupportsApps == false -> message shown, microphones still usable.
        h.SourceCatalog.SupportsApps = false;
        h.Controller.OpenAddSourceOverlay();
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        OverlaySnapshot ovUnsupported = h.Controller.GetSnapshot().Overlay;
        Assert.IsFalse(ovUnsupported.AppsSupported);
        Assert.Contains("Windows 11", ovUnsupported.AppsUnsupportedMessage!);
        h.Controller.CloseOverlay();
    }

    [TestMethod]
    public void C15_DeleteAndUndoRestoresMutedWithVolumeAndLockAndInvalidatesOnInterveningOps()
    {
        using var h = new TestHarness();
        int s1 = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1")).ExistingId!.Value;
        int d1 = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;

        h.Controller.SetCellVolume(s1, d1, 140);
        h.Controller.SetCellMute(s1, d1, false);
        h.Controller.ToggleCellLock(s1, d1);

        // Delete source -> Undo restores with Muted=true, Volume=140, Locked=true.
        h.Controller.RemoveSource(s1);
        Assert.IsEmpty(h.Controller.GetSnapshot().Sources);
        Assert.IsTrue(h.Controller.GetSnapshot().CanUndo);

        Assert.IsTrue(h.Controller.Undo().Succeeded);
        AppSnapshot restored = h.Controller.GetSnapshot();
        Assert.HasCount(1, restored.Sources);
        CellSnapshot restoredCell = restored.Cells[(s1, d1)];
        Assert.IsTrue(restoredCell.CellMuted);
        Assert.AreEqual(140, restoredCell.VolumePercent);
        Assert.IsTrue(restoredCell.Locked);
        Assert.IsFalse(restored.CanUndo);

        // Intervening Add invalidates Undo (prevents duplicates too).
        h.Controller.RemoveSource(s1);
        Assert.IsTrue(h.Controller.GetSnapshot().CanUndo);
        h.Controller.AddMicrophoneSource(new Microphone("mic-1", "再追加マイク1"));
        Assert.IsFalse(h.Controller.GetSnapshot().CanUndo);
        Assert.IsFalse(h.Controller.Undo().Succeeded);
        Assert.HasCount(1, h.Controller.GetSnapshot().Sources);

        // Intervening Reselect invalidates Undo.
        int s2 = h.Controller.AddMicrophoneSource(new Microphone("mic-2", "マイク2")).ExistingId!.Value;
        int sKeep = h.Controller.GetSnapshot().Sources[0].Id;
        h.Controller.RemoveSource(s2);
        Assert.IsTrue(h.Controller.GetSnapshot().CanUndo);
        h.Controller.ReselectSourceToMicrophone(sKeep, new Microphone("mic-3", "マイク3"));
        Assert.IsFalse(h.Controller.GetSnapshot().CanUndo);

        // Intervening Preset Load invalidates Undo.
        h.Controller.RemoveDestination(d1);
        Assert.IsTrue(h.Controller.GetSnapshot().CanUndo);
        h.Presets.Seed("empty", PresetSerializer.Serialize(new PresetData("empty", true, [], [], [])));
        h.Controller.LoadPresetAsync("empty").Wait(TimeSpan.FromSeconds(5));
        Assert.IsFalse(h.Controller.GetSnapshot().CanUndo);
    }

    [TestMethod]
    public void C16_SelfLoopbackAndParentChildWarningsAndTargetAppRulesWorkCorrectly()
    {
        var parentKey = new ProcessKey(100, 1000);
        var childKey = new ProcessKey(200, 2000);
        var otherKey = new ProcessKey(300, 3000);

        using var h = new TestHarness(preConfigure: harness =>
        {
            harness.SourceCatalog.RelationResolver = (a, b) =>
                (a == parentKey && b == childKey) || (a == childKey && b == parentKey)
                    ? ProcessRelation.Related
                    : ProcessRelation.Unrelated;
        });

        int micId = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク")).ExistingId!.Value;
        int parentId = h.Controller.AddAppSource(new PlayingApp(parentKey, "launcher.exe")).ExistingId!.Value;
        int childId = h.Controller.AddAppSource(new PlayingApp(childKey, "game.exe")).ExistingId!.Value;
        int vmicId = h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false)).ExistingId!.Value;

        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

        // Parent-child warning appears on both rows; operations remain allowed.
        AppSnapshot snap = h.Controller.GetSnapshot();
        Assert.IsTrue(snap.Sources.First(s => s.Id == parentId).HasParentChildWarning);
        Assert.IsTrue(snap.Sources.First(s => s.Id == childId).HasParentChildWarning);
        Assert.IsFalse(snap.Sources.First(s => s.Id == micId).HasParentChildWarning);

        // Mic row CANNOT be designated as TargetApp.
        Assert.IsFalse(h.Controller.SetDestinationTargetApp(vmicId, micId).Succeeded);

        // Designate App row as TargetApp; unmuting its cell triggers self-loopback warning without blocking.
        Assert.IsTrue(h.Controller.SetDestinationTargetApp(vmicId, parentId).Succeeded);
        h.Controller.SetCellMute(parentId, vmicId, false);
        Assert.IsTrue(h.Controller.GetSnapshot().Cells[(parentId, vmicId)].HasSelfLoopbackWarning);

        // Reselecting to another App preserves TargetApp designation.
        Assert.IsTrue(h.Controller.ReselectSourceToApp(parentId, new PlayingApp(otherKey, "other.exe")).Succeeded);
        h.Controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        Assert.AreEqual(parentId, h.Controller.GetSnapshot().Destinations.First(d => d.Id == vmicId).TargetAppSourceId);
        Assert.IsFalse(h.Controller.GetSnapshot().Sources.First(s => s.Id == childId).HasParentChildWarning);

        // Reselecting to Microphone clears TargetApp designation; sending it produces NO warning!
        Assert.IsTrue(h.Controller.ReselectSourceToMicrophone(parentId, new Microphone("mic-2", "マイク2")).Succeeded);
        Assert.IsNull(h.Controller.GetSnapshot().Destinations.First(d => d.Id == vmicId).TargetAppSourceId);
        h.Controller.SetCellMute(parentId, vmicId, false);
        Assert.IsFalse(h.Controller.GetSnapshot().Cells[(parentId, vmicId)].HasSelfLoopbackWarning);

        // Deleting a designated TargetApp row also clears TargetApp.
        Assert.IsTrue(h.Controller.SetDestinationTargetApp(vmicId, childId).Succeeded);
        h.Controller.RemoveSource(childId);
        Assert.IsNull(h.Controller.GetSnapshot().Destinations.First(d => d.Id == vmicId).TargetAppSourceId);
    }

    [TestMethod]
    public void Review02_PresetLoadWhileSendingTransitionsToStoppedAtomicallyAndIsolatesOldStopFailure()
    {
        // Load a preset with an unmuted route while currently Sending; old capture fails row-only on Stop.
        // The new preset MUST NOT start sending even briefly, and the old capture failure MUST NOT mark the new table's rows Failed!
        using var h = new TestHarness();
        h.SourceCatalog.Microphones.Add(new Microphone("mic-new", "新しいマイク"));
        h.DestCatalog.VirtualMics.Add(new OutputDeviceInfo("vmic-new", "新しい通話", DestinationKind.VirtualMic, false));

        string presetJson = PresetSerializer.Serialize(new PresetData(
            "loaded",
            true,
            [new PresetSourceData("新しいマイク", SourceKind.Microphone, false, "mic-new", null)],
            [new PresetDestinationData("新しい通話", DestinationKind.VirtualMic, false, "vmic-new", null)],
            [new PresetCellData(0, 0, 100, false, false)]));
        h.Presets.Seed("loaded", presetJson);

        h.Controller.AddMicrophoneSource(new Microphone("mic-old", "古いマイク"));
        h.Controller.AddDestination(new OutputDeviceInfo("vmic-old", "古い通話", DestinationKind.VirtualMic, false));
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();

        FakeCaptureHandle oldCap = h.Captures.LatestFor("mic:mic-old")!;
        oldCap.ThrowOnStop = new IOException("old stop row-only fail");

        Assert.IsTrue(h.Controller.LoadPresetAsync("loaded").Wait(5_000));
        h.Controller.WaitForReconcileIdle();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));

        AppSnapshot snap = h.Controller.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, snap.Mode);
        Assert.IsNull(h.Captures.LatestFor("mic:mic-new"), "New preset's microphone must never be started during preset load.");
        Assert.IsNull(h.Outputs.LatestFor("vmic-new"), "New preset's virtual mic must never be started during preset load.");
        Assert.HasCount(1, snap.Sources);
        Assert.AreEqual(CaptureState.Stopped, snap.Sources[0].RuntimeState, "Old capture stop failure must not corrupt new table's row.");
    }

    [TestMethod]
    public void Review12_PresetLoadWhileSendingPreservesNoticeForBothBrokenAndValidPresets()
    {
        // R3: Broken preset while Sending keeps Notice.
        {
            using var h = new TestHarness(preConfigure: x => x.Presets.Seed("p", "{broken"));
            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            Assert.IsTrue(h.Controller.LoadPresetAsync("p").Wait(5_000));
            Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
            Assert.IsNotNull(h.Controller.GetSnapshot().Notice);
        }

        // Valid preset while Sending keeps Notice.
        {
            using var h = new TestHarness(preConfigure: x =>
                x.Presets.Seed("ok", PresetSerializer.Serialize(new PresetData("ok", true, [], [], []))));
            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();
            Assert.IsTrue(h.Controller.LoadPresetAsync("ok").Wait(5_000));
            Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
            Assert.IsNotNull(h.Controller.GetSnapshot().Notice);
            Assert.Contains("ok", h.Controller.GetSnapshot().Notice!);
        }
    }

    [TestMethod]
    public void Review13_MissingDestinationAndMicrophoneDeviceIdsSurvivePresetResaveWithoutBlockingReselect()
    {
        // R7: Missing destination device ID AND missing microphone ID survive load -> resave!
        using var h = new TestHarness(preConfigure: x => x.Presets.Seed(
            "p",
            PresetSerializer.Serialize(new PresetData(
                "p",
                true,
                [new PresetSourceData("消えたマイク", SourceKind.Microphone, false, "gone-mic", null)],
                [new PresetDestinationData("消えた通話", DestinationKind.VirtualMic, false, "gone-vmic", null)],
                [new PresetCellData(0, 0, 100, true, false)]))));

        Assert.IsTrue(h.Controller.LoadPresetAsync("p").Wait(5_000));

        AppSnapshot loaded = h.Controller.GetSnapshot();
        Assert.IsFalse(loaded.Sources[0].Target.IsAssigned);
        Assert.IsFalse(loaded.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Target.IsAssigned);
        Assert.IsNull(loaded.Sources[0].Target.AppExeName, "Missing mic ID must not be stored in AppExeName.");

        Assert.IsTrue(h.Controller.SavePresetAsync("p").Wait(5_000));
        string raw = h.Presets.GetRaw("p")!;
        Assert.Contains("gone-mic", raw);
        Assert.Contains("gone-vmic", raw);

        // Saved ID must NOT trigger duplicate rejection when adding the same device if it later returns!
        Assert.IsTrue(h.Controller.AddMicrophoneSource(new Microphone("gone-mic", "戻ったマイク")).Succeeded);
        Assert.IsTrue(h.Controller.AddDestination(new OutputDeviceInfo("gone-vmic", "戻った通話", DestinationKind.VirtualMic, false)).Succeeded);
    }

    [TestMethod]
    public void Review14_OverlayReportsCatalogFailuresAndPresetLoadIsolatesCatalogFailures()
    {
        // Part A: Overlay reports which catalog failed and provides error message without pretending list is empty.
        using var h = new TestHarness(preConfigure: x =>
        {
            x.SourceCatalog.ThrowOnGetMicrophones = new IOException("mic enum fail");
            x.SourceCatalog.Apps.Add(new PlayingApp(new ProcessKey(10, 100), "chat.exe"));
            x.DestCatalog.VirtualMics.Add(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false));
            x.DestCatalog.ThrowOnGetPlaybackDevices = new IOException("playback enum fail");
        });

        h.Controller.OpenAddSourceOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        OverlaySnapshot srcOverlay = h.Controller.GetSnapshot().Overlay;
        Assert.AreEqual(CatalogLoadFailure.Microphones, srcOverlay.LoadFailures);
        Assert.AreEqual("一覧を取得できませんでした。更新してください", srcOverlay.LoadErrorMessage);
        Assert.HasCount(1, srcOverlay.Candidates); // Apps still loaded!
        h.Controller.CloseOverlay();

        h.Controller.OpenAddDestinationOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        OverlaySnapshot dstOverlay = h.Controller.GetSnapshot().Overlay;
        Assert.AreEqual(CatalogLoadFailure.None, dstOverlay.LoadFailures);
        Assert.IsTrue(dstOverlay.Candidates.Single().IsVirtualMic);
        h.Controller.CloseOverlay();
        h.Controller.OpenReselectDestinationOverlay(h.Controller.GetSnapshot().Destinations[0].Id);
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        dstOverlay = h.Controller.GetSnapshot().Overlay;
        Assert.AreEqual(CatalogLoadFailure.PlaybackDevices, dstOverlay.LoadFailures);
        Assert.AreEqual("一覧を取得できませんでした。更新してください", dstOverlay.LoadErrorMessage);
        Assert.IsEmpty(dstOverlay.Candidates);
        h.Controller.CloseOverlay();

        // Part B: LoadPresetAsync isolates catalog failures so VirtualMic still resolves when GetMicrophones throws!
        h.Presets.Seed("p", PresetSerializer.Serialize(new PresetData(
            "p",
            true,
            [new PresetSourceData("マイク", SourceKind.Microphone, false, "mic-1", null)],
            [new PresetDestinationData("通話Aへ", DestinationKind.VirtualMic, false, "vmic-1", null)],
            [new PresetCellData(0, 0, 100, true, false)])));

        Assert.IsTrue(h.Controller.LoadPresetAsync("p").Wait(5_000));
        AppSnapshot loaded = h.Controller.GetSnapshot();
        Assert.IsFalse(loaded.Sources[0].Target.IsAssigned);
        Assert.IsTrue(loaded.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Target.IsAssigned, "VirtualMic must still resolve when microphone enumeration fails.");
    }

    [TestMethod]
    public void AppCoreStage3_PublicConstructorSanitizedPresetErrorsAndPlaceholderNotice()
    {
        var captures = new FakeCaptureFactory();
        var outputs = new FakeOutputFactory();
        var srcCat = new FakeSourceCatalog();
        var dstCat = new FakeDestinationCatalog();
        var presets = new InMemoryPresetStore
        {
            ThrowOnWrite = new IOException(@"Access to C:\Users\secret\presets\a.json denied")
        };

        using var controller = new AppController(captures, outputs, srcCat, dstCat, presets, new FakeClock());
        Assert.AreEqual(AppMode.Stopped, controller.GetSnapshot().Mode);

        // Placeholder destination surfaces always-visible notice explaining neither remote nor ear receives real sound.
        controller.AddDestination(new OutputDeviceInfo("ph-1", "仮の仮想マイク", DestinationKind.VirtualMic, IsPlaceholder: true));
        AppSnapshot phSnap = controller.GetSnapshot();
        Assert.IsTrue(phSnap.UsingPlaceholderOutputs);
        Assert.IsNotNull(phSnap.PlaceholderNotice);
        Assert.Contains("相手へもモニター出力へも", phSnap.PlaceholderNotice);

        // Preset save failure does NOT expose raw exception message or path/username in Notice!
        Assert.IsTrue(controller.SavePresetAsync("a").Wait(5_000));
        string? notice = controller.GetSnapshot().Notice;
        Assert.IsNotNull(notice);
        Assert.DoesNotContain("secret", notice);
        Assert.DoesNotContain(@"C:\", notice);
        Assert.DoesNotContain("denied", notice);
    }

    [TestMethod]
    public void OverlayLoadAndRefreshPreserveStopButtonFocusIncludingCatchPath()
    {
        // Case A & B: Async initial load and Refresh must NOT steal focus from StopAllButton or StopSendingButton.
        using (var h = new TestHarness())
        {
            h.SourceCatalog.Microphones.Add(new Microphone("mic-1", "マイク1"));
            h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false));
            h.Controller.StartSend();
            h.Controller.WaitForReconcileIdle();

            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            h.SourceCatalog.GetMicrophonesEntered = entered;
            h.SourceCatalog.BlockInGetMicrophones = release;

            h.Controller.OpenAddSourceOverlay();
            Assert.IsTrue(entered.Wait(5_000));

            // User tabs to StopAllButton while overlay list is still loading.
            h.Controller.SetFocus(new FocusTarget(FocusArea.StopAllButton));
            release.Set();
            Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
            Assert.AreEqual(FocusArea.StopAllButton, h.Controller.GetSnapshot().Focus.Area);

            // User triggers Refresh, then tabs to StopSendingButton while refresh is in flight.
            entered.Reset();
            release.Reset();
            h.Controller.RefreshOverlay();
            Assert.IsTrue(entered.Wait(5_000));
            h.Controller.SetFocus(new FocusTarget(FocusArea.StopSendingButton));
            release.Set();
            Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
            Assert.AreEqual(FocusArea.StopSendingButton, h.Controller.GetSnapshot().Focus.Area);
        }

        // Case C: Outer catch path in FetchOverlayCandidates must also preserve StopAllButton focus.
        var catchEntered = new ManualResetEventSlim(false);
        var catchRelease = new ManualResetEventSlim(false);
        var throwingCatalog = new ThrowOnBackgroundSupportsAppsCatalog(catchEntered, catchRelease);
        using (var controller = new AppController(
            new FakeCaptureFactory(),
            new FakeOutputFactory(),
            throwingCatalog,
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            new FakeClock()))
        {
            controller.OpenAddSourceOverlay();
            Assert.IsTrue(catchEntered.Wait(5_000));
            controller.SetFocus(new FocusTarget(FocusArea.StopAllButton));
            catchRelease.Set();
            Assert.IsTrue(controller.WaitForIdleTasksAsync().Wait(5_000));

            AppSnapshot snap = controller.GetSnapshot();
            Assert.IsFalse(snap.Overlay.IsLoading);
            Assert.AreNotEqual(CatalogLoadFailure.None, snap.Overlay.LoadFailures);
            Assert.AreEqual(FocusArea.StopAllButton, snap.Focus.Area);
        }
    }

    [TestMethod]
    public void C14_UnsupportedAppsRejectsAddAndReselectWithoutMutatingState()
    {
        using var h = new TestHarness(preConfigure: x =>
        {
            x.SourceCatalog.SupportsApps = false;
            x.SourceCatalog.Microphones.Add(new Microphone("mic-1", "マイク1"));
        });

        h.Controller.OpenAddSourceOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        string expectedMsg = h.Controller.GetSnapshot().Overlay.AppsUnsupportedMessage!;
        Assert.AreEqual("アプリの音を選ぶにはWindows 11が必要です", expectedMsg);
        h.Controller.CloseOverlay();

        int mic1Id = h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク1")).ExistingId!.Value;
        int mic2Id = h.Controller.AddMicrophoneSource(new Microphone("mic-2", "マイク2")).ExistingId!.Value;
        h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false));

        // Seed a preset to verify in-flight preset load is NOT cancelled by rejected calls.
        h.Presets.Seed("saved", PresetSerializer.Serialize(new PresetData(
            "saved",
            false,
            [new PresetSourceData("保存マイク", SourceKind.Microphone, false, "mic-1", null)],
            [],
            [])));

        // Remove mic2 so Undo is available, then start sending so Reselect would mutate RowMuted if not rejected.
        h.Controller.RemoveSource(mic2Id);
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();
        h.Controller.SetFocus(new FocusTarget(FocusArea.SourceHeader, mic1Id));

        var readEntered = new ManualResetEventSlim(false);
        var readRelease = new ManualResetEventSlim(false);
        h.Presets.ReadEntered = readEntered;
        h.Presets.BlockInRead = readRelease;

        Task loadTask = h.Controller.LoadPresetAsync("saved");
        Assert.IsTrue(readEntered.Wait(5_000));

        AppSnapshot before = h.Controller.GetSnapshot();
        Assert.IsTrue(before.CanUndo);
        Assert.IsFalse(before.Sources[0].RowMuted);

        var app = new PlayingApp(new ProcessKey(100, 1_000_000), "chat.exe");
        ActionResult addResult = h.Controller.AddAppSource(app);
        Assert.IsFalse(addResult.Succeeded);
        Assert.AreEqual(expectedMsg, addResult.Message);

        ActionResult reselectResult = h.Controller.ReselectSourceToApp(mic1Id, app);
        Assert.IsFalse(reselectResult.Succeeded);
        Assert.AreEqual(expectedMsg, reselectResult.Message);

        AppSnapshot after = h.Controller.GetSnapshot();
        Assert.HasCount(before.Sources.Count, after.Sources);
        Assert.AreEqual(SourceKind.Microphone, after.Sources[0].Kind);
        Assert.AreEqual("mic-1", after.Sources[0].Target.MicrophoneId);
        Assert.IsFalse(after.Sources[0].RowMuted);
        Assert.AreEqual(before.Focus, after.Focus);
        Assert.AreEqual(before.Notice, after.Notice);
        Assert.IsTrue(after.CanUndo);

        // Release in-flight preset load and confirm it was NOT invalidated by the rejected app operations.
        readRelease.Set();
        Assert.IsTrue(loadTask.Wait(5_000));
        AppSnapshot loaded = h.Controller.GetSnapshot();
        Assert.AreEqual("saved", loaded.PresetName);
        Assert.HasCount(1, loaded.Sources);
        Assert.AreEqual("保存マイク", loaded.Sources[0].Name);
    }

    [TestMethod]
    public void C26_RefreshOverlayMovesFocusByPreviousOrderAcrossAllOverlayKinds()
    {
        using var h = new TestHarness();
        h.SourceCatalog.Microphones.AddRange([
            new Microphone("m1", "マイク1"),
            new Microphone("m2", "マイク2"),
            new Microphone("m3", "マイク3"),
            new Microphone("m4", "マイク4")
        ]);

        // 1. AddSource: selected item and its immediate neighbor disappear -> jumps to next remaining selectable (m4)
        h.Controller.OpenAddSourceOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        h.Controller.SetFocus(new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: "mic:m2"));
        h.SourceCatalog.Microphones.RemoveAll(m => m.Id is "m2" or "m3");
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("mic:m4", h.Controller.GetSnapshot().Focus.CandidateKey);

        // 2. AddSource: last item disappears -> moves to previous selectable (m3, not first m1)
        h.SourceCatalog.Microphones.Clear();
        h.SourceCatalog.Microphones.AddRange([
            new Microphone("m1", "マイク1"),
            new Microphone("m3", "マイク3"),
            new Microphone("m4", "マイク4")
        ]);
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("mic:m4", h.Controller.GetSnapshot().Focus.CandidateKey);
        h.SourceCatalog.Microphones.RemoveAll(m => m.Id == "m4");
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("mic:m3", h.Controller.GetSnapshot().Focus.CandidateKey);

        // 3. AddSource: selected item stays in list but becomes unselectable (already added) -> moves to next, else previous
        h.SourceCatalog.Microphones.Add(new Microphone("m4", "マイク4"));
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("mic:m3", h.Controller.GetSnapshot().Focus.CandidateKey);
        Assert.IsTrue(h.Controller.AddMicrophoneSource(new Microphone("m3", "マイク3")).Succeeded);
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("mic:m4", h.Controller.GetSnapshot().Focus.CandidateKey);

        // 4. AddSource: all remaining items disappear -> moves to Close button
        h.SourceCatalog.Microphones.Clear();
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual(FocusArea.OverlayCloseButton, h.Controller.GetSnapshot().Focus.Area);
        h.Controller.CloseOverlay();

        // 5. ReselectSource: selected item disappears -> moves to next selectable
        int srcId = h.Controller.GetSnapshot().Sources[0].Id;
        h.SourceCatalog.Microphones.AddRange([
            new Microphone("m1", "マイク1"),
            new Microphone("m2", "マイク2"),
            new Microphone("m4", "マイク4")
        ]);
        h.Controller.OpenReselectSourceOverlay(srcId);
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        h.Controller.SetFocus(new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: "mic:m2"));
        h.SourceCatalog.Microphones.RemoveAll(m => m.Id == "m2");
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("mic:m4", h.Controller.GetSnapshot().Focus.CandidateKey);
        h.Controller.CloseOverlay();

        // 6. AddDestination: last item disappears -> moves to previous selectable (v2, not v1)
        h.DestCatalog.VirtualMics.AddRange([
            new OutputDeviceInfo("v1", "通話1", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("v2", "通話2", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("v3", "通話3", DestinationKind.VirtualMic, false)
        ]);
        h.Controller.OpenAddDestinationOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        h.Controller.SetFocus(new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: "vmic:v3"));
        h.DestCatalog.VirtualMics.RemoveAll(v => v.Id == "v3");
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("vmic:v2", h.Controller.GetSnapshot().Focus.CandidateKey);
        h.Controller.CloseOverlay();

        // 7. ReselectDestination: selected item disappears -> moves to next selectable
        int dstId = h.Controller.AddDestination(new OutputDeviceInfo("v1", "通話1", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        h.DestCatalog.VirtualMics.Add(new OutputDeviceInfo("v3", "通話3", DestinationKind.VirtualMic, false));
        h.Controller.OpenReselectDestinationOverlay(dstId);
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        h.Controller.SetFocus(new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: "vmic:v2"));
        h.DestCatalog.VirtualMics.RemoveAll(v => v.Id == "v2");
        h.Controller.RefreshOverlay();
        Assert.IsTrue(h.Controller.WaitForIdleTasksAsync().Wait(5_000));
        Assert.AreEqual("vmic:v3", h.Controller.GetSnapshot().Focus.CandidateKey);
        h.Controller.CloseOverlay();
    }

    [TestMethod]
    public void LegacyPresetWithOldEarName_LoadsCleanlyAndMatchesPlaybackDevice()
    {
        // Legacy saved preset JSON that uses the old display name "自分の耳" with kind "Ear" must remain loadable.
        const string legacyJson = """
            {
              "version": 1,
              "name": "legacy-ear",
              "autoReduce": true,
              "sources": [
                { "name": "マイク", "kind": "Microphone", "rowMuted": false, "microphoneId": "mic-1", "appExeName": null }
              ],
              "destinations": [
                { "name": "自分の耳", "kind": "Ear", "columnMuted": false, "deviceId": "ear-1", "targetAppSourceIndex": null }
              ],
              "cells": [
                { "sourceIndex": 0, "destinationIndex": 0, "volumePercent": 100, "muted": false, "locked": false }
              ]
            }
            """;

        Assert.IsTrue(PresetSerializer.TryDeserialize(legacyJson, out PresetData? parsed, out string? error), error);
        Assert.IsNotNull(parsed);
        Assert.HasCount(1, parsed.Destinations);
        Assert.AreEqual(DestinationKind.Ear, parsed.Destinations[0].Kind);
        Assert.AreEqual("自分の耳", parsed.Destinations[0].Name);

        using var h = new TestHarness(preConfigure: x =>
        {
            x.SourceCatalog.Microphones.Add(new Microphone("mic-1", "マイク"));
            x.DestCatalog.PlaybackDevices.Add(new OutputDeviceInfo("ear-1", "ヘッドホン", DestinationKind.Ear, false));
            x.Presets.Seed("legacy-ear", legacyJson);
        });

        Assert.IsTrue(h.Controller.LoadPresetAsync("legacy-ear").Wait(5_000));
        AppSnapshot snap = h.Controller.GetSnapshot();
        Assert.HasCount(1, snap.Destinations);
        Assert.AreEqual(DestinationKind.Ear, snap.Destinations[0].Kind);
        Assert.AreEqual("モニター出力", snap.Destinations[0].Name,
            "Legacy Ear destination named '自分の耳' must be normalized to 'モニター出力' on load.");
        Assert.IsTrue(snap.Destinations[0].Target.IsAssigned);
        Assert.AreEqual("ear-1", snap.Destinations[0].Target.DeviceId);
        Assert.AreEqual(100, snap.Cells[(snap.Sources[0].Id, snap.Destinations[0].Id)].VolumePercent);
        Assert.IsFalse(snap.Cells[(snap.Sources[0].Id, snap.Destinations[0].Id)].CellMuted);

        // User-customized alias for Ear must be preserved verbatim.
        const string customAliasJson = """
            {
              "version": 1,
              "name": "custom-ear",
              "autoReduce": true,
              "sources": [
                { "name": "マイク", "kind": "Microphone", "rowMuted": false, "microphoneId": "mic-1", "appExeName": null }
              ],
              "destinations": [
                { "name": "ヘッドホン用", "kind": "Ear", "columnMuted": false, "deviceId": "ear-1", "targetAppSourceIndex": null }
              ],
              "cells": [
                { "sourceIndex": 0, "destinationIndex": 0, "volumePercent": 100, "muted": false, "locked": false }
              ]
            }
            """;
        h.Presets.Seed("custom-ear", customAliasJson);
        Assert.IsTrue(h.Controller.LoadPresetAsync("custom-ear").Wait(5_000));
        AppSnapshot customSnap = h.Controller.GetSnapshot();
        Assert.HasCount(1, customSnap.Destinations);
        Assert.AreEqual(DestinationKind.Ear, customSnap.Destinations[0].Kind);
        Assert.AreEqual("ヘッドホン用", customSnap.Destinations[0].Name,
            "Custom Ear alias must be preserved on load.");
    }

    private sealed class ThrowOnBackgroundSupportsAppsCatalog(
        ManualResetEventSlim entered,
        ManualResetEventSlim release) : ISourceCatalog
    {
        private int fetchAttempted;

        public bool SupportsApps
        {
            get
            {
                if (Interlocked.Exchange(ref fetchAttempted, 1) == 0)
                {
                    entered.Set();
                    release.Wait();
                    throw new InvalidOperationException("Simulated unexpected catalog error");
                }
                return true;
            }
        }

        public IReadOnlyList<Microphone> GetMicrophones() => [];
        public IReadOnlyList<PlayingApp> GetApps() => [];
        public ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second) => ProcessRelation.Unrelated;
    }
}
