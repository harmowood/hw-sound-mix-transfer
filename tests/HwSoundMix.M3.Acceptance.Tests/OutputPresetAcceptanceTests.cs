namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class OutputPresetAcceptanceTests
{
    // Version 1 stored the ID without a separate marker for demo or placeholder devices.
    [TestMethod]
    [DataRow("ear-a", "ear-b", "ear-a", "ear-a")]
    [DataRow("EAR-A", "ear-a", "ear-b", "ear-a")]
    [DataRow("ear-a", "ear-b", "ear-c", null)]
    [DataRow("ear-a", "ear-a", "EAR-A", null)]
    [DataRow("placeholder-ear-1", "ear-a", "ear-b", null)]
    [DataRow("demo-ear-1", "ear-a", "ear-b", null)]
    [DataRow("placeholder-ear-1", "placeholder-ear-1", "ear-b", null)]
    [DataRow("demo-ear-1", "ear-a", "demo-ear-1", null)]
    public async Task Cond01_OnlyUniqueNonLegacyPlaybackIdCanStart(
        string saved, string first, string second, string? expected)
    {
        using var rig = new RecoveryRig();
        rig.Files["old"] = $$"""
            {"version":1,"name":"old","autoReduce":false,
             "sources":[{"name":"mic","kind":"Microphone","rowMuted":false,
                         "microphoneId":"m1","appExeName":null}],
             "destinations":[{"name":"ear","kind":"Ear","columnMuted":false,
                              "deviceId":"{{saved}}","targetAppSourceIndex":null}],
             "cells":[{"sourceIndex":0,"destinationIndex":0,"volumePercent":75,
                       "muted":false,"locked":false}]}
            """;
        rig.Ears = DestinationCatalogBuilder.BuildPlaybackDevices(
            [new(first, "Headphones"), new(second, "Headphones")]).ToArray();
        Assert.AreNotEqual(rig.Ears[0].Name, rig.Ears[1].Name);
        Assert.IsEmpty(rig.Parts);

        await rig.Ui.LoadPresetAsync("old").WaitAsync(Watchdog);
        rig.Idle();
        Assert.IsEmpty(rig.Parts);
        var snapshot = rig.S;
        var ear = snapshot.Destinations.Single();
        var cell = snapshot.Cells[(snapshot.Sources.Single().Id, ear.Id)];
        Assert.AreEqual((75, false, false), (cell.VolumePercent, cell.CellMuted, ear.ColumnMuted));

        rig.Start(AppMode.Checking);
        var opened = rig.Parts.Where(p => !p.Input).Select(p => p.Id).ToArray();
        CollectionAssert.AreEqual(expected is null ? Array.Empty<string>() : new[] { expected }, opened,
            $"Saved '{saved}', restored '{ear.Target.DeviceId}', opened [{string.Join(", ", opened)}]");
        Assert.AreEqual(expected, ear.Target.DeviceId);
        if (expected is null)
        {
            Assert.AreEqual("機器を選んでください", ear.StatusText);
            return;
        }
        rig.Sound(expected, .1875f);
    }
}
