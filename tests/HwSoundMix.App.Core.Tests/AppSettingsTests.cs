using System.Text;
using HwSoundMix.App.Core;
using HwSoundMix.Capture;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class AppSettingsTests
{
    [TestMethod]
    public void DefaultAndRoundTripAllThreeThemePreferencesWithVersion()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "HwSoundMix-settings-test", Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "settings.json");

        try
        {
            var store = new LocalFileAppSettingsStore(filePath);
            Assert.AreEqual(ThemePreference.System, store.Load().Theme);

            foreach (ThemePreference pref in new[] { ThemePreference.Light, ThemePreference.Dark, ThemePreference.System })
            {
                store.Save(new AppSettingsData(pref));

                string raw = File.ReadAllText(filePath, Encoding.UTF8);
                Assert.Contains("\"version\": 1", raw);
                string expectedToken = pref switch
                {
                    ThemePreference.Light => "\"light\"",
                    ThemePreference.Dark => "\"dark\"",
                    _ => "\"system\""
                };
                Assert.Contains(expectedToken, raw);

                // New store instance simulates next app launch.
                var reopened = new LocalFileAppSettingsStore(filePath);
                Assert.AreEqual(pref, reopened.Load().Theme);
            }

            // No stray temp files left behind after atomic moves.
            string[] tmpFiles = Directory.GetFiles(tempDir, "*.tmp");
            Assert.IsEmpty(tmpFiles);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void RecordingDirectoryRoundTripsAndOlderSettingsStillLoad()
    {
        var settings = new AppSettingsData(ThemePreference.Dark, Path.Combine(Path.GetTempPath(), "録音 \"1\""));
        Assert.AreEqual(settings, AppSettingsSerializer.DeserializeOrDefault(AppSettingsSerializer.Serialize(settings)));

        // 保存先のない設定は、これまでと同じ形で書き、読み込む。
        string withoutDirectory = AppSettingsSerializer.Serialize(new AppSettingsData(ThemePreference.Light));
        Assert.DoesNotContain("recordingDirectory", withoutDirectory);
        foreach (string json in new[]
        {
            withoutDirectory,
            "{\"version\":1,\"theme\":\"light\"}",
            "{\"version\":1,\"theme\":\"light\",\"recordingDirectory\":null}",
            "{\"version\":1,\"theme\":\"light\",\"recordingDirectory\":\" \"}",
            "{\"version\":1,\"theme\":\"light\",\"recordingDirectory\":5}"
        })
            Assert.AreEqual(new AppSettingsData(ThemePreference.Light), AppSettingsSerializer.DeserializeOrDefault(json), json);
    }

    [TestMethod]
    public void CorruptJsonWrongVersionAndUnknownThemeValuesFallbackToSystem()
    {
        string[] invalidInputs =
        [
            "",
            "   ",
            "{broken",
            "[]",
            "null",
            "{}",
            "{\"theme\":\"dark\"}",
            "{\"version\":2,\"theme\":\"dark\"}",
            "{\"version\":\"1\",\"theme\":\"dark\"}",
            "{\"version\":1}",
            "{\"version\":1,\"theme\":\"purple\"}",
            "{\"version\":1,\"theme\":\"\"}",
            "{\"version\":1,\"theme\":123}",
            "{\"version\":1,\"theme\":null}"
        ];

        foreach (string raw in invalidInputs)
            Assert.AreEqual(ThemePreference.System, AppSettingsSerializer.DeserializeOrDefault(raw).Theme, $"Input should fall back to System: {raw}");

        string tempDir = Path.Combine(Path.GetTempPath(), "HwSoundMix-settings-test", Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(filePath, "{corrupt json", Encoding.UTF8);
            var store = new LocalFileAppSettingsStore(filePath);
            Assert.AreEqual(ThemePreference.System, store.Load().Theme);

            File.WriteAllText(filePath, "{\"version\":1,\"theme\":\"unknown-mode\"}", Encoding.UTF8);
            Assert.AreEqual(ThemePreference.System, store.Load().Theme);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void SettingsFileIsIndependentFromPresetsAndDoesNotAppearInPresetList()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "HwSoundMix-settings-test", Guid.NewGuid().ToString("N"));
        string presetsDir = Path.Combine(tempRoot, "presets");
        string settingsPath = Path.Combine(tempRoot, "settings.json");

        try
        {
            var presetStore = new LocalFilePresetStore(presetsDir);
            var settingsStore = new LocalFileAppSettingsStore(settingsPath);

            settingsStore.Save(new AppSettingsData(ThemePreference.Dark));

            string presetJson = PresetSerializer.Serialize(new PresetData("会議", true, [], [], []));
            Assert.DoesNotContain("theme", presetJson, StringComparison.OrdinalIgnoreCase);
            presetStore.WriteJsonAtomic("会議", presetJson);

            IReadOnlyList<string> names = presetStore.ListNames();
            Assert.HasCount(1, names);
            Assert.AreEqual("会議", names[0]);
            Assert.AreEqual(ThemePreference.Dark, settingsStore.Load().Theme);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void SettingsOverlayTabRingIncludesThemeGroupBetweenAutoReduceAndClose()
    {
        using var h = new TestHarness();
        h.Controller.AddMicrophoneSource(new Microphone("mic-1", "マイク"));
        h.Controller.AddDestination(new OutputDeviceInfo("vmic-1", "通話Aへ", DestinationKind.VirtualMic, false));
        h.Controller.StartSend();
        h.Controller.WaitForReconcileIdle();

        h.Controller.OpenSettingsOverlay();
        Assert.AreEqual(FocusArea.OverlayAutoReduceToggle, h.Controller.GetSnapshot().Focus.Area);

        h.Controller.MoveOverlayTab(reverse: false);
        Assert.AreEqual(FocusArea.OverlayThemeGroup, h.Controller.GetSnapshot().Focus.Area);

        h.Controller.MoveOverlayTab(reverse: false);
        Assert.AreEqual(FocusArea.OverlayCloseButton, h.Controller.GetSnapshot().Focus.Area);

        h.Controller.MoveOverlayTab(reverse: false);
        Assert.AreEqual(FocusArea.StopSendingButton, h.Controller.GetSnapshot().Focus.Area);

        h.Controller.MoveOverlayTab(reverse: false);
        Assert.AreEqual(FocusArea.StopAllButton, h.Controller.GetSnapshot().Focus.Area);

        h.Controller.MoveOverlayTab(reverse: false);
        Assert.AreEqual(FocusArea.OverlayAutoReduceToggle, h.Controller.GetSnapshot().Focus.Area);

        h.Controller.MoveOverlayTab(reverse: true);
        Assert.AreEqual(FocusArea.StopAllButton, h.Controller.GetSnapshot().Focus.Area);
    }

    [TestMethod]
    public void SaveQueueCoalescesRapidChangesToLatestAndWaitForIdleRespectsTimeout()
    {
        var enteredFirst = new ManualResetEventSlim(false);
        var releaseFirst = new ManualResetEventSlim(false);
        var savedValues = new List<ThemePreference>();
        var results = new List<bool>();
        int callCount = 0;

        var store = new DelegateAppSettingsStore(data =>
        {
            int n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                enteredFirst.Set();
                releaseFirst.Wait();
            }
            lock (savedValues)
                savedValues.Add(data.Theme);
        });

        var queue = new AppSettingsSaveQueue(store, (_, ok) =>
        {
            lock (results)
                results.Add(ok);
        });

        queue.Enqueue(new AppSettingsData(ThemePreference.Light));
        Assert.IsTrue(enteredFirst.Wait(5_000));

        // Rapid updates while first write is blocked must coalesce to the final value only.
        queue.Enqueue(new AppSettingsData(ThemePreference.Dark));
        queue.Enqueue(new AppSettingsData(ThemePreference.System));
        queue.Enqueue(new AppSettingsData(ThemePreference.Dark));

        // Bounded wait returns false while blocked (never hangs shutdown).
        Assert.IsFalse(queue.WaitForIdle(TimeSpan.FromMilliseconds(40)));

        releaseFirst.Set();
        Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(5)));

        Assert.HasCount(2, savedValues);
        Assert.AreEqual(ThemePreference.Light, savedValues[0]);
        Assert.AreEqual(ThemePreference.Dark, savedValues[1]);
        Assert.HasCount(1, results);
        Assert.IsTrue(results[0]);
    }

    [TestMethod]
    public void EnqueueDuringWorkerExitBeforeTaskCompletionStillSavesLatestAndReachesIdle()
    {
        var exitingEntered = new ManualResetEventSlim(false);
        var allowExit = new ManualResetEventSlim(false);
        var savedValues = new List<ThemePreference>();
        int exitHooks = 0;

        var store = new DelegateAppSettingsStore(data =>
        {
            lock (savedValues)
                savedValues.Add(data.Theme);
        });

        var queue = new AppSettingsSaveQueue(store);
        queue.OnBeforeWorkerExitForTests = () =>
        {
            if (Interlocked.Increment(ref exitHooks) == 1)
            {
                exitingEntered.Set();
                allowExit.Wait();
            }
        };

        try
        {
            queue.Enqueue(new AppSettingsData(ThemePreference.Light));
            Assert.IsTrue(exitingEntered.Wait(5_000), "First worker must reach exit window.");

            // Enqueue AFTER DrainLoop saw pending==null and released lock, BEFORE Task finishes!
            queue.Enqueue(new AppSettingsData(ThemePreference.Dark));
        }
        finally
        {
            allowExit.Set();
        }

        Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(1)), "Queue must process the enqueued Dark setting and become idle.");
        Assert.HasCount(2, savedValues);
        Assert.AreEqual(ThemePreference.Light, savedValues[0]);
        Assert.AreEqual(ThemePreference.Dark, savedValues[1]);
    }

    [TestMethod]
    public void SaveResultCallbackExceptionDoesNotStallSubsequentSavesOrWaitForIdle()
    {
        var savedValues = new List<ThemePreference>();
        var firstCallbackDone = new ManualResetEventSlim(false);
        int callbackCount = 0;

        var store = new DelegateAppSettingsStore(data =>
        {
            lock (savedValues)
                savedValues.Add(data.Theme);
        });

        var queue = new AppSettingsSaveQueue(store, (_, _) =>
        {
            if (Interlocked.Increment(ref callbackCount) == 1)
            {
                firstCallbackDone.Set();
                throw new InvalidOperationException("Simulated callback failure");
            }
        });

        queue.Enqueue(new AppSettingsData(ThemePreference.Light));
        Assert.IsTrue(firstCallbackDone.Wait(5_000));
        Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(1)), "WaitForIdle must not time out after callback throws.");

        queue.Enqueue(new AppSettingsData(ThemePreference.Dark));
        Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(1)), "Subsequent save must still run and complete.");
        Assert.HasCount(2, savedValues);
        Assert.AreEqual(ThemePreference.Light, savedValues[0]);
        Assert.AreEqual(ThemePreference.Dark, savedValues[1]);
    }

    private sealed class DelegateAppSettingsStore(Action<AppSettingsData> onSave) : IAppSettingsStore
    {
        public AppSettingsData Load() => AppSettingsData.Default;
        public void Save(AppSettingsData settings) => onSave(settings);
    }
}
