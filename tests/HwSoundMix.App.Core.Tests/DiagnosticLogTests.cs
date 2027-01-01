using System.Collections.Concurrent;
using System.Globalization;
using HwSoundMix.Capture;
using HwSoundMix.Engine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class DiagnosticLogTests
{
    private readonly string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    private string LogPath => Path.Combine(directory, "diagnostics.log");
    private static readonly FailureEvent Sample = new(DateTime.UnixEpoch, DiagnosticTarget.VirtualMic,
        CaptureState.Lost, FailureStage.Output, VirtualMicOutput.HResultCaptureEnded,
        AppMode.Sending, VirtualMicFailureReason.CaptureLost);
    private const string Line = "1970-01-01T00:00:00.0000000Z|VirtualMic|Lost|CaptureLost|0xA0040001|Sending\n";

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [TestMethod]
    public void Overrun_SingleTestSinkNeverFallsBackToDisk()
    {
        var summary = new OverrunSummaryEvent(DateTime.UnixEpoch, 1,
            new OverrunCounts(1, 480, 480, 0), AppMode.Sending, false);
        using (var failuresOnly = new DiagnosticLog(directory, write: _ => { }))
            Assert.IsTrue(failuresOnly.TryRecord(summary));
        using (var summariesOnly = new DiagnosticLog(directory, writeSummary: _ => { }))
            Assert.IsTrue(summariesOnly.TryRecord(Sample));
        Assert.IsFalse(File.Exists(LogPath));
    }

    [TestMethod]
    public void Overrun_RotatesAlongsideUnchangedFailureLines()
    {
        Directory.CreateDirectory(directory);
        using (var file = File.Create(LogPath))
            file.SetLength(DiagnosticLog.MaxBytes - Line.Length);
        using (var log = new DiagnosticLog(directory))
        {
            Assert.IsTrue(log.TryRecord(Sample));
            Assert.IsTrue(log.TryRecord(new OverrunSummaryEvent(DateTime.UnixEpoch, 2,
                new OverrunCounts(2, 1440, 960, 12), AppMode.Stopped, true)));
        }
        StringAssert.EndsWith(File.ReadAllText(LogPath + ".1"), Line);
        Assert.AreEqual("1970-01-01T00:00:00.0000000Z|VirtualMic|Overrun|2|2|1440|960|12|Stopped|Final\n",
            File.ReadAllText(LogPath));
    }

    [TestMethod]
    public void Controller_RecordsOnlyFixedFieldsOncePerCaptureAndDrainsOnDispose()
    {
        var captures = new FakeCaptureFactory();
        var log = new DiagnosticLog(directory);
        DateTime before = DateTime.UtcNow;
        using (var controller = CreateController(captures, log))
        {
            Assert.IsTrue(controller.AddMicrophoneSource(new Microphone("private-id", "private-name")).Succeeded);
            Assert.IsTrue(controller.AddAppSource(new PlayingApp(new ProcessKey(12345, 987654),
                @"C:\Users\private-user\private-app.exe")).Succeeded);
            controller.StartSend();
            controller.WaitForReconcileIdle();
            captures.LatestFor("mic:private-id")!.SimulateFailed(unchecked((int)0x80070005));
            captures.LatestFor("app:12345:987654")!.SimulateLost(unchecked((int)0x88890004));
            controller.Poll();
            controller.Poll();
            controller.WaitForReconcileIdle();
        }

        Assert.IsFalse(log.TryRecord(Sample));
        string[] lines = File.ReadAllLines(LogPath);
        Assert.HasCount(2, lines);
        foreach (string line in lines)
        {
            DateTime utc = DateTime.ParseExact(line.Split('|')[0], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            Assert.AreEqual(DateTimeKind.Utc, utc.Kind);
            Assert.IsTrue(utc >= before && utc <= DateTime.UtcNow);
        }
        CollectionAssert.AreEquivalent(new[]
        {
            "|Microphone|Failed|BeforeFirstFrame|0x80070005|Sending",
            "|App|Lost|BeforeFirstFrame|0x88890004|Sending"
        }, lines.Select(line => line[line.IndexOf('|')..]).ToArray());
    }

    [TestMethod]
    public void Controller_ReselectionRecordsNewFailureEvenIfStopPrecedesPoll()
    {
        var captures = new FakeCaptureFactory();
        var mic = new Microphone("private-id", "private-name");
        using (var controller = CreateController(captures, new DiagnosticLog(directory)))
        {
            int id = controller.AddMicrophoneSource(mic).ExistingId!.Value;
            controller.StartCheck();
            controller.WaitForReconcileIdle();
            var first = captures.LatestFor("mic:private-id")!;
            first.WriteAudio(TestHarness.MakeConstant(0.125f));
            first.SimulateLost();
            controller.Poll();
            controller.WaitForReconcileIdle();

            Assert.IsTrue(controller.ReselectSourceToMicrophone(id, mic).Succeeded);
            controller.WaitForReconcileIdle();
            var second = captures.LatestFor("mic:private-id")!;
            Assert.AreNotSame(first, second);
            second.SimulateLost();
            controller.StopAll();
            controller.WaitForReconcileIdle();
        }
        string[] lines = File.ReadAllLines(LogPath);
        Assert.HasCount(2, lines);
        StringAssert.EndsWith(lines[0], "|Microphone|Lost|Capture|0x00000000|Checking");
        StringAssert.EndsWith(lines[1], "|Microphone|Lost|BeforeFirstFrame|0x00000000|Stopped");
    }

    [TestMethod]
    public void Controller_CaptureStopTimeoutIsNotReportedAsStartupFailure()
    {
        var captures = new FakeCaptureFactory();
        using (var controller = CreateController(captures, new DiagnosticLog(directory)))
        {
            controller.AddMicrophoneSource(new Microphone("private-id", "private-name"));
            controller.StartCheck();
            controller.WaitForReconcileIdle();
            var mic = captures.LatestFor("mic:private-id")!;
            mic.ThrowOnStop = new TimeoutException();
            mic.SimulateFailed(unchecked((int)0x800705B4));
            controller.StopAll();
            controller.WaitForReconcileIdle();
        }
        StringAssert.EndsWith(File.ReadAllLines(LogPath).Single(), "|Microphone|Failed|Stop|0x800705B4|Stopped");
    }

    [TestMethod]
    public void Controller_StartExceptionDoesNotLeakMessageAndDoesNotRequirePoll()
    {
        var captures = new FakeCaptureFactory
        {
            Configure = h => h.ThrowOnStart = new UnauthorizedAccessException("private-user|private-path\nsecret")
        };
        using (var controller = CreateController(captures, new DiagnosticLog(directory)))
        {
            controller.AddMicrophoneSource(new Microphone("private-id", "private-name"));
            controller.StartCheck();
            controller.WaitForReconcileIdle();
        }
        string line = File.ReadAllLines(LogPath).Single();
        Assert.AreEqual("|Microphone|Failed|Start|0x80070005|Checking", line[line.IndexOf('|')..]);
    }

    [TestMethod]
    public async Task BlockedWriter_DropsOverflowWithoutBlockingAndDrainsInOrder()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var written = new ConcurrentQueue<int>();
        using var log = new DiagnosticLog(capacity: 1, write: entry =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            written.Enqueue(entry.ErrorCode);
        });
        try
        {
            Assert.IsTrue(log.TryRecord(Sample with { ErrorCode = 1 }));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
            await Task.Run(() =>
            {
                Assert.IsTrue(log.TryRecord(Sample with { ErrorCode = 2 }));
                Assert.IsFalse(log.TryRecord(Sample with { ErrorCode = 3 }));
            }).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsEmpty(written);
        }
        finally { release.Set(); }
        log.Dispose();
        CollectionAssert.AreEqual(new[] { 1, 2 }, written.ToArray());
        Assert.IsFalse(log.TryRecord(Sample));
    }

    [TestMethod]
    public async Task Dispose_StopsAcceptingEventsEvenIfWriterIsStillBlocked()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var log = new DiagnosticLog(write: _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        try
        {
            Assert.IsTrue(log.TryRecord(Sample));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
            await Task.Run(log.Dispose).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.IsFalse(log.TryRecord(Sample));
        }
        finally { release.Set(); }
    }

    [TestMethod]
    public void Writer_ContinuesAfterExceptionsAndToleratesUnwritableDirectory()
    {
        int attempts = 0;
        using (var log = new DiagnosticLog(write: _ =>
        {
            if (++attempts == 1) throw new IOException();
            if (attempts == 2) throw new UnauthorizedAccessException();
        }))
        {
            for (int i = 0; i < 3; i++) Assert.IsTrue(log.TryRecord(Sample));
        }
        Assert.AreEqual(3, attempts);
        Directory.CreateDirectory(directory);
        File.WriteAllText(LogPath, "existing");
        using (var log = new DiagnosticLog(LogPath))
            Assert.IsTrue(log.TryRecord(Sample));
        Assert.AreEqual("existing", File.ReadAllText(LogPath));
    }

    [TestMethod]
    public void Rotation_AllowsExactLimitThenRetainsOnlyOneBackup()
    {
        Directory.CreateDirectory(directory);
        using (var file = File.Create(LogPath))
            file.SetLength(DiagnosticLog.MaxBytes - Line.Length);
        using (var log = new DiagnosticLog(directory))
            Assert.IsTrue(log.TryRecord(Sample));
        Assert.AreEqual((long)DiagnosticLog.MaxBytes, new FileInfo(LogPath).Length);
        Assert.IsFalse(File.Exists(LogPath + ".1"));

        File.WriteAllText(LogPath + ".1", "older");
        using (var log = new DiagnosticLog(directory))
            Assert.IsTrue(log.TryRecord(Sample));
        Assert.HasCount(2, Directory.GetFiles(directory));
        Assert.AreEqual(Line, File.ReadAllText(LogPath));
        Assert.AreEqual((long)DiagnosticLog.MaxBytes, new FileInfo(LogPath + ".1").Length);
        StringAssert.EndsWith(File.ReadAllText(LogPath + ".1"), Line);
    }

    [TestMethod]
    [DataRow("Readd")]
    [DataRow("Reselect")]
    [DataRow("RestartSend")]
    [DataRow("Undo")]
    public void PendingOpen_RecordsOneFailurePerTransition(string operation)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var outputs = new FakeOutputFactory
        {
            Configure = _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        bool sending = operation is "RestartSend" or "Readd" or "Undo";
        var device = sending
            ? new OutputDeviceInfo(DestinationValidator.VirtualMicDeviceId, "private", DestinationKind.VirtualMic, false)
            : new OutputDeviceInfo("private-id", "private", DestinationKind.Ear, false);
        using (var controller = CreateController(new FakeCaptureFactory(), new DiagnosticLog(directory), outputs))
        {
            int id = controller.AddDestination(device).ExistingId!.Value;
            try
            {
                if (sending) controller.StartSend();
                else controller.StartCheck();
                Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
                switch (operation)
                {
                    case "Readd":
                        controller.RemoveDestination(id);
                        Assert.IsTrue(controller.AddDestination(device).Succeeded);
                        break;
                    case "Reselect":
                        Assert.IsTrue(controller.ReselectDestination(id, device).Succeeded);
                        break;
                    case "RestartSend":
                        controller.StopSend();
                        controller.StartSend();
                        break;
                    case "Undo":
                        controller.RemoveDestination(id);
                        Assert.IsTrue(controller.Undo().Succeeded);
                        // Restoring an already failed row is not another transition.
                        controller.RemoveDestination(id);
                        Assert.IsTrue(controller.Undo().Succeeded);
                        break;
                }
                Assert.IsTrue(SpinWait.SpinUntil(
                    () => controller.GetSnapshot().Destinations.Single(d => d.Kind == device.Kind).RuntimeState == CaptureState.Failed,
                    TimeSpan.FromSeconds(5)));
            }
            finally { release.Set(); }

            controller.WaitForReconcileIdle();
            controller.Poll();
            controller.Poll();
            Assert.HasCount(1, outputs.Created);
            Assert.AreEqual(CaptureState.Failed, controller.GetSnapshot().Destinations.Single(d => d.Kind == device.Kind).RuntimeState);
        }
        StringAssert.EndsWith(File.ReadAllLines(LogPath).Single(), sending
            ? "|VirtualMic|Failed|PreviousOutputPending|0x800705B4|Sending"
            : "|Ear|Failed|PreviousOutputPending|0x800705B4|Checking");
    }

    [TestMethod]
    public async Task Preset_UnconfirmedOutputRecordsNewRowOnceAfterStopFailure()
    {
        var device = new OutputDeviceInfo("private-id", "private", DestinationKind.Ear, false);
        var catalog = new FakeDestinationCatalog();
        catalog.PlaybackDevices.Add(device);
        var outputs = new FakeOutputFactory { Configure = h => h.Result = StopResult.Timeout };
        using (var controller = CreateController(new FakeCaptureFactory(), new DiagnosticLog(directory), outputs, catalog))
        {
            controller.AddDestination(device);
            await controller.SavePresetAsync("saved");
            controller.StartCheck();
            controller.WaitForReconcileIdle();
            controller.StopAll();
            controller.WaitForReconcileIdle();
            Assert.AreEqual(AppMode.Error, controller.GetSnapshot().Mode);
            controller.ReturnToStoppedFromError();
            await controller.LoadPresetAsync("saved");
            controller.Poll();
            Assert.AreEqual(CaptureState.Failed, controller.GetSnapshot().Destinations.Single().RuntimeState);
        }
        string[] lines = File.ReadAllLines(LogPath);
        Assert.HasCount(2, lines);
        StringAssert.EndsWith(lines[0], "|Ear|Failed|Stop|0x800705B4|Stopped");
        StringAssert.EndsWith(lines[1], "|Ear|Failed|PreviousOutputPending|0x800705B4|Stopped");
    }

    [TestMethod]
    public void InvalidTarget_RecordsOnceBeforeOpeningOutput()
    {
        var outputs = new FakeOutputFactory();
        using (var controller = CreateController(new FakeCaptureFactory(), new DiagnosticLog(directory), outputs))
        {
            controller.AddDestination(new OutputDeviceInfo("valid", "private", DestinationKind.Ear, false));
            // Public selection rejects embedded NULs. Simulate a corrupt target before reconciliation.
            var target = controller.GetSnapshot().Destinations.Single().Target;
            typeof(DestinationTarget).GetProperty(nameof(DestinationTarget.DeviceId))!.SetValue(target, "bad\0id");
            controller.StartCheck();
            controller.WaitForReconcileIdle();
            controller.Poll();
            Assert.IsEmpty(outputs.Created);
            Assert.AreEqual(CaptureState.Failed, controller.GetSnapshot().Destinations.Single().RuntimeState);
        }
        StringAssert.EndsWith(File.ReadAllLines(LogPath).Single(), "|Ear|Failed|InvalidTarget|0x80070057|Checking");
    }

    private static AppController CreateController(ICaptureFactory captures, DiagnosticLog log,
        IOutputFactory? outputs = null, IDestinationCatalog? catalog = null) =>
        new(() => new MixEngine(() => new FakeEngineTimer()), captures, outputs ?? new FakeOutputFactory(),
            new FakeSourceCatalog(), catalog ?? new FakeDestinationCatalog(), new InMemoryPresetStore(),
            new FakeClock(), diagnostics: log);
}
