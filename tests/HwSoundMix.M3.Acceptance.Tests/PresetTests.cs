using System.Text.Json.Nodes;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class PresetTests
{
    private static (int, bool, bool)[] Settings(AppSnapshot s) =>
        (from row in s.Sources
         from column in s.Destinations
         let cell = s.Cells[(row.Id, column.Id)]
         select (cell.VolumePercent, cell.CellMuted, cell.Locked)).ToArray();

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LoadWhileSending(bool missing)
    {
        using var b = new Bench();
        Ok(b.Ui.AddMicrophoneSource(Mic(1)));
        Ok(b.Ui.AddAppSource(Call(1) with { Name = @"C:\private-folder\call.exe" }));
        Ok(b.Ui.AddDestination(Virtual(1)));
        Ok(b.Ui.AddDestination(Ear(1)));
        b.Ui.RenameSource(b.A, "voice");
        b.Ui.RenameSource(b.B, "guest");
        b.Ui.RenameDestination(b.V, "send");
        b.Ui.RenameDestination(b.E, "monitor");
        b.Ui.ToggleRowMute(b.B);
        b.Ui.ToggleColumnMute(b.E);
        b.Ui.SetAutoReduce(false);
        Ok(b.Ui.SetDestinationTargetApp(b.V, b.B));
        b.Ui.SetCellVolume(b.A, b.V, 65);
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Ui.ToggleCellLock(b.A, b.V);
        b.Ui.SetCellVolume(b.B, b.E, 200);
        var expected = Settings(b.S);
        await b.Ui.SavePresetAsync("studio");
        string json = b.Files["studio"];
        foreach (string forbidden in new[] { "824601", "private-folder", "processId", "startTime" })
            Assert.IsFalse(json.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
        b.Ui.SetAutoReduce(true);
        b.Ui.RenameSource(b.A, "changed");
        b.Ui.ToggleCellLock(b.A, b.V);
        b.Ui.SetCellVolume(b.A, b.V, 0);
        b.Start();
        if (missing)
        {
            b.Mics = [];
            b.Outputs = [];
        }
        await b.Ui.LoadPresetAsync("studio");
        b.Idle();
        var s = b.S;
        Assert.AreEqual(AppMode.Stopped, s.Mode);
        Assert.IsTrue(b.Ports.All(p => p.Stops > 0));
        Assert.AreEqual("studio", s.PresetName);
        Assert.IsFalse(s.AutoReduce);
        Assert.HasCount(2, s.Sources);
        Assert.HasCount(2, s.Destinations);
        var mic = s.Sources[0];
        var app = s.Sources[1];
        var output = s.Destinations.First(d => d.Kind == DestinationKind.VirtualMic);
        var ear = s.Destinations.Single(d => d.Kind == DestinationKind.Ear);
        Assert.AreEqual(("voice", SourceKind.Microphone, false), (mic.Name, mic.Kind, mic.RowMuted));
        Assert.AreEqual(("guest", SourceKind.App, true), (app.Name, app.Kind, app.RowMuted));
        Assert.AreEqual("call.exe", app.Target.AppExeName);
        Assert.IsFalse(app.Target.IsAssigned);
        Assert.AreEqual("アプリを選んでください", app.StatusText);
        Assert.AreEqual(("send", DestinationKind.VirtualMic, false), (output.Name, output.Kind, output.ColumnMuted));
        Assert.AreEqual(("monitor", DestinationKind.Ear, true), (ear.Name, ear.Kind, ear.ColumnMuted));
        Assert.AreEqual(app.Id, output.TargetAppSourceId);
        Assert.AreEqual("e1", ear.Target.DeviceId);
        Assert.AreEqual(!missing, mic.Target.IsAssigned);
        Assert.AreEqual(!missing, output.Target.IsAssigned);
        Assert.AreEqual("m1", mic.Target.MicrophoneId ?? mic.Target.SavedMicrophoneId);
        Assert.AreEqual("v1", output.Target.DeviceId ?? output.Target.SavedDeviceId);
        if (missing)
        {
            Assert.AreEqual("機器を選んでください", mic.StatusText);
            Assert.AreEqual("機器を選んでください", output.StatusText);
        }
        CollectionAssert.AreEqual(expected, Settings(s));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(-5)]
    [DataRow(205)]
    [DataRow(102)]
    public async Task BadFile(int? volume)
    {
        using var b = new Bench();
        b.Table();
        await b.Ui.SavePresetAsync("bad");
        var doc = JsonNode.Parse(b.Files["bad"])!;
        doc["cells"]![0]!["volumePercent"] = volume;
        string damaged = volume == null ? "{invalid" : doc.ToJsonString();
        b.Files["bad"] = damaged;
        await b.Ui.LoadPresetAsync("bad");
        b.Idle();
        Assert.IsEmpty(b.S.Sources);
        Assert.AreEqual(DestinationKind.Ear, b.S.Destinations.Single().Kind);
        Assert.IsEmpty(b.S.Cells);
        Assert.IsFalse(string.IsNullOrEmpty(b.S.Notice));
        Assert.AreEqual(damaged, b.Files["bad"]);
    }

    [TestMethod]
    [DataRow("write")]
    [DataRow("replace")]
    public async Task FailedSave(string stage)
    {
        using var b = new Bench();
        b.Table();
        await b.Ui.SavePresetAsync("old");
        string original = b.Files["old"];
        b.Ui.RenameSource(b.A, "live");
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start();
        var before = b.S;
        b.FailSave = stage;
        await b.Ui.SavePresetAsync("old");
        Assert.AreEqual(original, b.Files["old"]);
        Assert.AreEqual("live", b.S.Sources[0].Name);
        Assert.AreEqual(before.PresetName, b.S.PresetName);
        Assert.AreEqual(before.Mode, b.S.Mode);
        CollectionAssert.AreEqual(Settings(before), Settings(b.S));
        Assert.IsFalse(string.IsNullOrEmpty(b.S.Notice));
        Assert.AreNotEqual(before.Notice, b.S.Notice);
        b.Expect("v1", .25f);
    }
}
