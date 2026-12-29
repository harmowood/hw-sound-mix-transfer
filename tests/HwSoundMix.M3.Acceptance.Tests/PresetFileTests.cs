using System.Diagnostics;
using System.Text;
using static HwSoundMix.M3.Acceptance.Tests.RecoveryPresetTests;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class PresetFileTests
{
    private const string Name = "sample";
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("hw-preset-");
    private LocalFilePresetStore Store => new(folder.FullName);
    private string Target => Path.Combine(folder.FullName, Name + ".json");

    [TestCleanup]
    public void Cleanup() => folder.Delete(recursive: true);

    [TestMethod]
    public async Task ReadersSeeOnlyCompleteVersions()
    {
        var store = Store;
        string updated = Legacy.Replace(":75", ":150") + new string(' ', 256 * 1024);
        store.WriteJsonAtomic(Name, Legacy);
        using var ready = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            Await(ready);
            string previous = Legacy;
            for (int i = 0; i < 20; i++)
            {
                string next = previous == Legacy ? updated : Legacy;
                try
                {
                    store.WriteJsonAtomic(Name, next);
                    previous = next;
                }
                catch (Exception e) when (OperatingSystem.IsWindows() &&
                    e is UnauthorizedAccessException or IOException)
                {
                    // A concurrent open can prevent replacement even with delete sharing.
                    Assert.AreEqual(previous, store.ReadJson(Name));
                }
            }
        });
        try
        {
            ready.Set();
            do
            {
                // Allow replacement while the reader holds the old file open on Windows.
                using var stream = File.Open(Target, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                string observed = reader.ReadToEnd();
                Assert.IsTrue(observed == Legacy || observed == updated, $"Unexpected length {observed.Length}");
            }
            while (!writer.IsCompleted);
        }
        finally
        {
            await writer;
        }
        store.WriteJsonAtomic(Name, Legacy);
        Assert.AreEqual(Legacy, Store.ReadJson(Name));
        store.WriteJsonAtomic(Name, updated);
        Assert.AreEqual(updated, Store.ReadJson(Name));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task WindowsDeniedReplaceKeepsLiveSettings()
    {
        var store = Store;
        store.WriteJsonAtomic(Name, Legacy);
        byte[] before = File.ReadAllBytes(Target);
        using var r = new RecoveryRig(store: store);
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var live = r.S;
        using (File.Open(Target, FileMode.Open, FileAccess.Read, FileShare.Read))
            await r.Ui.SavePresetAsync(Name).WaitAsync(Watchdog);
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        Assert.AreEqual(live.PresetName, r.S.PresetName);
        Assert.AreEqual(live.Sources[0].Name, r.S.Sources[0].Name);
        Assert.AreEqual(live.Cells[(r.A, r.V)], r.S.Cells[(r.A, r.V)]);
        Assert.IsFalse(string.IsNullOrWhiteSpace(r.S.Notice));
        Assert.AreNotEqual(live.Notice, r.S.Notice);
        r.Sound("v1", .25f);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Target));
    }

    private const int Padding = 16 * 1024 * 1024;

    // VSTest loads the assembly directly. Only the separately launched writer enters Main.
    public static int Main(string[] args)
    {
        if (args is not ["--write-presets", var path]) return 1;
        var store = new LocalFilePresetStore(path);
        string next = Legacy.Replace(":75", ":150").Insert(1, new string(' ', Padding));
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            store.WriteJsonAtomic(Name, Legacy);
            Console.WriteLine("ready");
            store.WriteJsonAtomic(Name, next);
        }
        return 2;
    }

    [TestMethod]
    public async Task InterruptedWriteRestoresPreviousPreset()
    {
        Store.WriteJsonAtomic(Name, Legacy);
        byte[] before = File.ReadAllBytes(Target);
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            ArgumentList = { typeof(PresetFileTests).Assembly.Location, "--write-presets", folder.FullName }
        };
        using var child = Process.Start(start)!;
        try
        {
            Assert.AreEqual("ready", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            // The design requires staging under a separate name. Ignore its naming convention.
            var timer = Stopwatch.StartNew();
            while (folder.GetFiles().All(f => f.FullName == Target))
            {
                Assert.IsFalse(child.HasExited, "Writer exited before interruption");
                Assert.IsLessThan(TimeSpan.FromSeconds(10), timer.Elapsed);
                Thread.Yield();
            }
            // Directory metadata can show zero length until close on Windows.
            Thread.Sleep(2);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            Assert.IsTrue(child.WaitForExit(5000));
        }

        var partial = folder.GetFiles().Single(f => f.FullName != Target);
        Assert.IsGreaterThan(0L, partial.Length);
        Assert.IsLessThan((long)Padding, partial.Length);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Target));
        await CheckRestart();
    }

    [TestMethod]
    public async Task ExistingPresetStartsSilent()
    {
        Store.WriteJsonAtomic(Name, Legacy);
        await CheckRestart();
    }

    private async Task CheckRestart()
    {
        using var r = new RecoveryRig(store: Store);
        r.Ui.RefreshPresetNames();
        RecoveryRig.Until(() => r.S.PresetNames.Contains(Name));
        r.Idle();
        Assert.HasCount(1, r.S.PresetNames);
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(EngineState.Stopped, r.Engine.Status.State);
        Assert.IsEmpty(r.Parts);
        await r.Ui.LoadPresetAsync(Name).WaitAsync(Watchdog);
        r.Idle();
        Assert.AreEqual(Name, r.S.PresetName);
        Assert.HasCount(2, r.S.Sources);
        Assert.IsFalse(r.S.Sources[1].Target.IsAssigned);
        var cell = r.S.Cells[(r.A, r.V)];
        Assert.AreEqual((75, false, true), (cell.VolumePercent, cell.CellMuted, cell.Locked));
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.IsEmpty(r.Parts);
    }

    [TestMethod]
    [DataRow("{")]
    [DataRow("missing mute")]
    public async Task CorruptFileStopsAllAndPreservesBytes(string fault)
    {
        using var r = new RecoveryRig(store: Store);
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var recording = r.Record();
        byte[] damaged = Encoding.UTF8.GetBytes(fault == "{" ? fault : Legacy.Replace("\"muted\":true,", ""));
        File.WriteAllBytes(Target, damaged);
        var notice = r.S.Notice;
        await r.Ui.LoadPresetAsync(Name).WaitAsync(Watchdog);
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(EngineState.Stopped, r.Engine.Status.State);
        Assert.IsTrue(r.Parts.All(p => p.Stops == 1));
        Level(r["v1"].Read(), 0);
        recording.Record(.5f);
        CollectionAssert.AreEqual(new[] { 1, 1, 1 }, recording.Accepted);
        Assert.IsEmpty(r.S.Sources);
        Assert.IsEmpty(r.S.Destinations);
        Assert.IsEmpty(r.S.Cells);
        Assert.IsFalse(string.IsNullOrWhiteSpace(r.S.Notice));
        Assert.AreNotEqual(notice, r.S.Notice);
        CollectionAssert.AreEqual(damaged, File.ReadAllBytes(Target));
    }
}
