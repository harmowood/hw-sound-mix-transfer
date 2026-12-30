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
        CaptureState.Lost, FailureStage.Output, VirtualMicOutput.HResultDeviceRemoved,
        AppMode.Sending, VirtualMicFailureReason.CaptureLost);
    private const string Line = "1970-01-01T00:00:00.0000000Z|VirtualMic|Lost|CaptureLost|0x80070651|Sending\n";

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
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

    private static AppController CreateController(ICaptureFactory captures, DiagnosticLog log) =>
        new(() => new MixEngine(() => new FakeEngineTimer()), captures, new FakeOutputFactory(),
            new FakeSourceCatalog(), new FakeDestinationCatalog(), new InMemoryPresetStore(),
            new FakeClock(), diagnostics: log);
}
