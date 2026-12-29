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
}
