using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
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
            int successes = 0;
            string previous = Legacy;
            for (int i = 0; i < 20; i++)
            {
                string next = previous == Legacy ? updated : Legacy;
                try
                {
                    store.WriteJsonAtomic(Name, next);
                    previous = next;
                    successes++;
                }
                catch (Exception e) when (OperatingSystem.IsWindows() &&
                    e is UnauthorizedAccessException or IOException)
                {
                    // A concurrent open can prevent replacement even with delete sharing.
                    Assert.AreEqual(previous, store.ReadJson(Name));
                }
            }
            Assert.IsGreaterThan(0, successes, "No concurrent replacement succeeded");
        });
        try
        {
            ready.Set();
            do
            {
                // Allow replacement while the reader holds the old file open on Windows.
                string observed;
                using (var stream = File.Open(Target, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                    observed = reader.ReadToEnd();
                Thread.Yield();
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
    private static string NextPreset => Legacy.Replace(":75", ":150").Insert(1, new string(' ', Padding));

    // VSTest loads the assembly directly. Only the separately launched writer enters Main.
    public static int Main(string[] args)
    {
        if (args is not ["--write-presets", var path]) return 1;
        var store = new LocalFilePresetStore(path);
        string next = NextPreset;
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
            store.WriteJsonAtomic(Name, next);
        return 2;
    }

    private static string DotnetHost()
    {
        string exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (File.Exists(host)) return host;
        if (Environment.ProcessPath is { } process &&
            Path.GetFileName(process).Equals(exe, StringComparison.OrdinalIgnoreCase)) return process;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { } root &&
            File.Exists(Path.Combine(root, exe))) return Path.Combine(root, exe);
        return exe;
    }

    // Directory entries on Windows can report zero until close. Query metadata only,
    // without requesting read access to the exclusively opened staging file.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    private static long CurrentLength(FileInfo file)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { return file.Length; }
            catch (FileNotFoundException) { return -1; } // Already renamed.
        }
        using var handle = CreateFileW(file.FullName, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        return handle.IsInvalid ? -1 : RandomAccess.GetLength(handle);
    }

    [TestMethod]
    public async Task InterruptedWriteRestoresPreviousPreset()
    {
        var start = new ProcessStartInfo(DotnetHost())
        {
            UseShellExecute = false,
            ArgumentList = { typeof(PresetFileTests).Assembly.Location, "--write-presets", folder.FullName }
        };
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Store.WriteJsonAtomic(Name, Legacy);
            byte[] before = File.ReadAllBytes(Target);
            using var child = Process.Start(start)!;
            FileInfo? staged = null;
            try
            {
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Assert.IsFalse(child.HasExited, "Writer exited before interruption");
                    staged = folder.GetFiles().FirstOrDefault(f =>
                        f.FullName != Target && CurrentLength(f) is > 0 and < Padding);
                    if (staged != null) break;
                    Thread.Yield();
                }
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                Assert.IsTrue(child.WaitForExit(5000));
            }

            // If scheduling allowed a full replacement, verify it before retrying.
            if (new FileInfo(Target).Length != before.Length)
                Assert.AreEqual(NextPreset, Store.ReadJson(Name));
            else
            {
                CollectionAssert.AreEqual(before, File.ReadAllBytes(Target));
                staged?.Refresh();
                if (staged is { Exists: true, Length: > 0 and < Padding })
                {
                    await CheckRestart();
                    return;
                }
            }
            foreach (var file in folder.GetFiles().Where(f => f.FullName != Target))
                file.Delete();
        }
        Assert.Fail("Could not interrupt a partial write in three attempts");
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
        Assert.AreEqual(DestinationKind.Ear, r.S.Destinations.Single().Kind);
        Assert.IsEmpty(r.S.Cells);
        Assert.IsFalse(string.IsNullOrWhiteSpace(r.S.Notice));
        Assert.AreNotEqual(notice, r.S.Notice);
        CollectionAssert.AreEqual(damaged, File.ReadAllBytes(Target));
    }
}
