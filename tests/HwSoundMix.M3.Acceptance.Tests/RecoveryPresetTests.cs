namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryPresetTests
{
    // Handwritten from BuildPresetDataLocked and PresetSerializer.Serialize at 38efd8f.
    internal const string Legacy = """
        {"version":1,"name":"sample","autoReduce":false,
         "sources":[
          {"name":"mic","kind":"Microphone","rowMuted":false,"microphoneId":"m1","appExeName":null},
          {"name":"call.exe","kind":"App","rowMuted":true,"microphoneId":null,"appExeName":"call.exe"}],
         "destinations":[
          {"name":"send","kind":"VirtualMic","columnMuted":true,"deviceId":"v1","targetAppSourceIndex":1}],
         "cells":[
          {"sourceIndex":0,"destinationIndex":0,"volumePercent":75,"muted":false,"locked":true},
          {"sourceIndex":1,"destinationIndex":0,"volumePercent":40,"muted":true,"locked":false}]}
        """;

    [TestMethod]
    [DataRow("normal")]
    [DataRow("unassigned")]
    [DataRow("empty")]
    [DataRow("missing")]
    [DataRow("catalog")]
    public async Task LegacyTablesStartSilent(string scenario)
    {
        string data = scenario switch
        {
            "empty" => """{"version":1,"name":"sample","autoReduce":false,"sources":[],"destinations":[],"cells":[]}""",
            "unassigned" => Legacy.Replace("\"m1\"", "null").Replace("\"v1\"", "null"),
            _ => Legacy
        };
        using var r = new RecoveryRig(previous: data);
        if (scenario == "missing")
        {
            r.Mics = [];
            r.Virtuals = [];
        }
        r.CatalogError = scenario == "catalog";
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(0, r.Parts.Count);
        await r.Ui.LoadPresetAsync("previous").WaitAsync(Watchdog);
        r.Idle();
        var s = r.S;
        Assert.AreEqual(data, r.Files["previous"]);
        Assert.AreEqual(AppMode.Stopped, s.Mode);
        Assert.AreEqual(0, r.Parts.Count);
        Assert.AreEqual("sample", s.PresetName);
        Assert.IsFalse(s.AutoReduce);
        if (scenario == "empty")
        {
            Assert.AreEqual(0, s.Sources.Count + s.Cells.Count);
            Assert.AreEqual(DestinationKind.Ear, s.Destinations.Single().Kind);
            return;
        }
        Assert.AreEqual(2, s.Sources.Count);
        Assert.AreEqual(2, s.Destinations.Count);
        Assert.AreEqual(scenario == "normal" ? "m1" : null, s.Sources[0].Target.MicrophoneId);
        Assert.AreEqual(scenario == "normal" ? "v1" : null, s.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Target.DeviceId);
        Assert.IsFalse(s.Sources[1].Target.IsAssigned);
        Assert.AreEqual(r.B, s.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).TargetAppSourceId);
        Assert.IsFalse(s.Sources[0].RowMuted);
        Assert.IsTrue(s.Sources[1].RowMuted);
        Assert.IsTrue(s.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).ColumnMuted);
        var a = s.Cells[(r.A, r.V)];
        var b = s.Cells[(r.B, r.V)];
        Assert.AreEqual((75, false, true), (a.VolumePercent, a.CellMuted, a.Locked));
        Assert.AreEqual((40, true, false), (b.VolumePercent, b.CellMuted, b.Locked));
        if (scenario == "normal")
        {
            r.Ui.SetColumnMute(r.V, false);
            r.Start(AppMode.Checking);
            Assert.AreEqual(1, r.Creates("m1"));
            Assert.AreEqual(0, r.Creates("v1"));
        }
    }

    [TestMethod]
    [DataRow("json")]
    [DataRow("version")]
    [DataRow("range")]
    [DataRow("cell")]
    [DataRow("column")]
    [DataRow("row")]
    [DataRow("duplicate")]
    [DataRow("coordinate")]
    [DataRow("missing")]
    public async Task CurrentDamageStopsEverything(string fault)
    {
        string data = fault switch
        {
            "json" => "{",
            "version" => Legacy.Replace("\"version\":1", "\"version\":2"),
            "range" => Legacy.Replace(":75", ":999"),
            "cell" => Legacy.Replace("\"muted\":true,", ""),
            "column" => Legacy.Replace("\"columnMuted\":true,", ""),
            "row" => Legacy.Replace("\"rowMuted\":true,", ""),
            "duplicate" => Legacy.Replace("\"muted\":true", "\"muted\":true,\"muted\":false"),
            "coordinate" => Legacy.Replace("\"sourceIndex\":1", "\"sourceIndex\":0"),
            "missing" => Legacy[..Legacy.LastIndexOf("},", StringComparison.Ordinal)] + "}]}",
            _ => throw new ArgumentException()
        };
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var rec = r.Record();
        r.Files["bad"] = data;
        await r.Ui.LoadPresetAsync("bad").WaitAsync(Watchdog);
        r.Idle();
        Assert.AreEqual(data, r.Files["bad"]);
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(0, r.S.Sources.Count + r.S.Cells.Count);
        Assert.AreEqual(DestinationKind.Ear, r.S.Destinations.Single().Kind);
        Assert.IsFalse(string.IsNullOrWhiteSpace(r.S.Notice));
        Assert.IsTrue(r.Parts.All(p => p.Stops == 1));
        Level(r["v1"].Read(), 0);
        rec.Record(.5f);
        CollectionAssert.AreEqual(new[] { 1, 1, 1 }, rec.Accepted);
    }

    [TestMethod]
    [DataRow("save")]
    [DataRow("old-valid")]
    [DataRow("old-broken")]
    public async Task FailedSaveOrSupersededReadKeepsSending(string operation)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var old = r["v1"];
        string data = operation == "old-broken" ? "{" : Legacy;
        r.Files["test"] = data;
        if (operation == "save")
        {
            r.WriteError = true;
            await r.Ui.SavePresetAsync("test").WaitAsync(Watchdog);
        }
        else
        {
            var hold = r.Hold("read");
            var load = r.Ui.LoadPresetAsync("test");
            hold.Wait();
            r.Ui.SetCellVolume(r.B, r.V, 35);
            hold.Release();
            await load.WaitAsync(Watchdog);
            Assert.AreEqual(35, r.S.Cells[(r.B, r.V)].VolumePercent);
        }
        r.Sound("v1", .25f);
        Assert.AreSame(old, r["v1"]);
        Assert.AreEqual(0, old.Stops);
        Assert.AreEqual(6, r.S.Cells.Count);
        Assert.AreEqual(data, r.Files["test"]);
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
    }

    [TestMethod]
    public async Task PreviewNotPersistedInPresetAndFailedSaveOrStaleLoadKeepsPreview()
    {
        using var r = new RecoveryRig();
        r.Table();
        // Stopped reselect creates 0 parts.
        Ok(r.Ui.ReselectSourceToMicrophone(r.A, Mic(3)));
        r.Idle();
        Assert.AreEqual(0, r.Parts.Count);

        r.Start(AppMode.Preview);
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
        var oldM3 = r["m3"];

        // Save during Preview, then fail a save and run a stale load -> Preview stays active!
        await r.Ui.SavePresetAsync("pv").WaitAsync(Watchdog);
        Assert.AreEqual(AppMode.Preview, r.S.Mode);

        r.WriteError = true;
        await r.Ui.SavePresetAsync("pv-fail").WaitAsync(Watchdog);
        r.WriteError = false;
        Assert.AreEqual(AppMode.Preview, r.S.Mode);
        Assert.AreEqual(0, oldM3.Stops);

        var hold = r.Hold("read");
        var stale = r.Ui.LoadPresetAsync("pv");
        hold.Wait();
        r.Ui.SetCellVolume(r.A, r.V, 55);
        hold.Release();
        await stale.WaitAsync(Watchdog);
        Assert.AreEqual(AppMode.Preview, r.S.Mode);
        Assert.AreEqual(0, oldM3.Stops);

        // Current valid reload closes old inputs and stays Stopped (never restores Preview ON).
        await r.Ui.LoadPresetAsync("pv").WaitAsync(Watchdog);
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(1, oldM3.Stops);
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
    }
}
