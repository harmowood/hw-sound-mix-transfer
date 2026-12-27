using HwSoundMix.Capture;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class AppCorePresetAndValidationTests
{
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
        int earId = h.Controller.AddDestination(new OutputDeviceInfo("ear-1", "自分の耳", DestinationKind.Ear, false)).ExistingId!.Value;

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
        DestinationSnapshot d0 = loaded.Destinations[0];
        DestinationSnapshot d1 = loaded.Destinations[1];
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
        Assert.IsEmpty(snap1.Destinations);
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
        Assert.IsEmpty(snap2.Destinations);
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
}
