using System.ComponentModel;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class OutputConnectionAcceptanceTests
{
    private sealed class Devices(RecoveryRig rig, int error) : IDosDeviceQuery, IOutputFactory
    {
        public int Opens;
        public VirtualMicOutput? MicOutput;
        public DosDeviceQueryResult Mapping = new(DosDeviceQueryStatus.Found, @"\Device\HwSoundMixMic1");

        public DosDeviceQueryResult Query(string deviceName) =>
            deviceName == "HwSoundMixMic1" ? Mapping : new(DosDeviceQueryStatus.NotFound);

        public IOutputHandle CreateEar(string id) => rig.CreateEar(id);

        public IOutputHandle CreateVirtualMic(string id) =>
            MicOutput = new VirtualMicOutput(id, this, () =>
            {
                Interlocked.Increment(ref Opens);
                throw new Win32Exception(error);
            }, rig);
    }

    [TestMethod]
    public void Cond02_OnlyCurrentMappingIsEligibleAndListingNeverOpens()
    {
        using var rig = new RecoveryRig();
        var devices = new Devices(rig, 2);
        var catalog = new LiveDestinationCatalog(() => [new("ear", "Playback")], devices);
        Assert.AreEqual("HwSoundMixMic1", catalog.GetVirtualMics().Single().Id);
        devices.Mapping = new(DosDeviceQueryStatus.NotFound);
        Assert.IsEmpty(catalog.GetVirtualMics());
        string? current = DestinationValidator.ParseFirstDosTarget("other\0\\Device\\HwSoundMixMic1\0\0");
        Assert.AreEqual("other", current);
        foreach (var mapping in new DosDeviceQueryResult[]
                 { new(DosDeviceQueryStatus.Found, current), new(DosDeviceQueryStatus.Failed, ErrorCode: 5) })
        {
            devices.Mapping = mapping;
            var failure = Assert.Throws<DestinationCatalogException>(() => catalog.GetVirtualMics());
            Assert.AreEqual("仮想マイクの一覧を取得できませんでした", failure.Message);
            Assert.AreEqual("ear", catalog.GetPlaybackDevices().Single().Id);
        }
        Assert.AreEqual(0, devices.Opens);
    }

    [TestMethod]
    [DataRow(2, "機器がありません")]
    [DataRow(1617, "機器がありません")]
    [DataRow(1306, "バージョン")]
    [DataRow(32, "使用中")]
    [DataRow(5, "拒否")]
    [DataRow(50, "形式")]
    public void Cond02_ColumnExplainsFailureAndEarKeepsRunning(int error, string reason)
    {
        using var rig = new RecoveryRig();
        var devices = new Devices(rig, error);
        var catalog = new LiveDestinationCatalog(() => [new("ear", "Playback")], devices);
        using var ui = new AppController(() => new MixEngine(() => new RecoveryTimer(rig)),
            rig, devices, rig, catalog, rig, rig);
        Ok(ui.AddMicrophoneSource(Mic(1)));
        Ok(ui.AddDestination(catalog.GetPlaybackDevices().Single()));
        Ok(ui.AddDestination(catalog.GetVirtualMics().Single()));
        ui.StartCheck();
        ui.WaitForReconcileIdle();
        Assert.IsNull(devices.MicOutput);
        Assert.AreEqual(0, devices.Opens);
        var ear = rig["ear"];

        ui.StartSend();
        ui.WaitForReconcileIdle();
        var output = devices.MicOutput!;
        Assert.IsNotNull(output);
        RecoveryRig.Until(() => !output.HasActiveWorker);
        ui.Poll();
        ui.WaitForReconcileIdle();
        ui.Poll();
        var snapshot = ui.GetSnapshot();
        var column = snapshot.Destinations.Single(d => d.Kind == DestinationKind.VirtualMic);
        Assert.AreEqual(error is 2 or 1617 ? CaptureState.Lost : CaptureState.Failed, column.RuntimeState);
        Assert.AreEqual(OutputWaitReason.None, column.WaitReason);
        Assert.AreEqual(1, devices.Opens);
        Assert.AreEqual(1, rig.Creates("ear"));
        Assert.AreEqual(0, ear.Stops);
        Assert.AreEqual(CaptureState.Running, snapshot.Destinations.Single(d => d.Kind == DestinationKind.Ear).RuntimeState);
        Assert.AreEqual(error, output.LastMicLinkError.NativeErrorCode);
        Assert.Contains(reason, column.StatusText!,
            $"Device: {output.FailureMessage}, column: {column.StatusText}, error: {column.ErrorCode:X8}");
    }
}
