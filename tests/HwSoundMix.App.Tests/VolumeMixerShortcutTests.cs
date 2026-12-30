using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using HwSoundMix.App.Controls;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.App.Theme;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Tests;

[TestClass]
public sealed class VolumeMixerShortcutTests
{
    private sealed class RecordingSettingsLauncher : ISystemSettingsLauncher
    {
        public List<ProcessStartInfo> StartInfos { get; } = [];
        public Func<ProcessStartInfo, Process?>? OverrideStarter { get; set; }

        public SystemSettingsLaunchResult OpenVolumeMixer()
        {
            var launcher = new WindowsSystemSettingsLauncher(info =>
            {
                StartInfos.Add(info);
                if (OverrideStarter is not null)
                    return OverrideStarter(info);
                return null;
            });
            return launcher.OpenVolumeMixer();
        }
    }

    [TestMethod]
    public void WindowsSystemSettingsLauncher_OpenVolumeMixer_StartsFixedUriWithShellExecute()
    {
        ProcessStartInfo? captured = null;
        var launcher = new WindowsSystemSettingsLauncher(info =>
        {
            captured = info;
            return null;
        });

        SystemSettingsLaunchResult result = launcher.OpenVolumeMixer();

        Assert.IsTrue(result.Succeeded);
        Assert.IsNull(result.ErrorKind);
        Assert.IsNotNull(captured);
        Assert.AreEqual(WindowsSystemSettingsLauncher.VolumeMixerUri, captured.FileName);
        Assert.IsTrue(captured.UseShellExecute);
        Assert.AreEqual(string.Empty, captured.Arguments);
    }

    [TestMethod]
    public void WindowsSystemSettingsLauncher_HandlesStartExceptionsWithoutCrashing()
    {
        (Exception Ex, string ExpectedKind)[] cases =
        [
            (new Win32Exception(2, "Simulated failure"), "Win32Exception"),
            (new InvalidOperationException("Simulated invalid state"), "InvalidOperationException"),
            (new PlatformNotSupportedException("Simulated unsupported platform"), "PlatformNotSupportedException"),
            (new NotSupportedException("Simulated not supported"), "NotSupportedException")
        ];

        foreach ((Exception ex, string expectedKind) in cases)
        {
            var launcher = new WindowsSystemSettingsLauncher(_ => throw ex);
            SystemSettingsLaunchResult result = launcher.OpenVolumeMixer();
            Assert.IsFalse(result.Succeeded, $"Expected failure for {expectedKind}.");
            Assert.AreEqual(expectedKind, result.ErrorKind);
        }
    }

    [TestMethod]
    public void WindowsSystemSettingsLauncher_RejectsDisallowedUrisWithoutStartingProcess()
    {
        int calls = 0;
        var launcher = new WindowsSystemSettingsLauncher(_ =>
        {
            calls++;
            return null;
        });

        string?[] disallowed =
        [
            null,
            string.Empty,
            "   ",
            "ms-settings:sound",
            "ms-settings:apps-volume?extra=1",
            "ms-settings:apps-volume ",
            "MS-SETTINGS:APPS-VOLUME",
            "calc.exe",
            "https://example.com"
        ];

        foreach (string? uri in disallowed)
        {
            Assert.IsFalse(WindowsSystemSettingsLauncher.IsAllowedSettingsUri(uri), $"URI should be rejected: {uri ?? "<null>"}");
            SystemSettingsLaunchResult result = launcher.LaunchAllowedUri(uri);
            Assert.IsFalse(result.Succeeded, $"Launch should fail for: {uri ?? "<null>"}");
            Assert.AreEqual("DisallowedUri", result.ErrorKind);
        }

        Assert.AreEqual(0, calls, "Disallowed URIs must never invoke processStarter.");
        Assert.IsTrue(WindowsSystemSettingsLauncher.IsAllowedSettingsUri(WindowsSystemSettingsLauncher.VolumeMixerUri));
    }

    [TestMethod]
    public void EarOverlapBanner_OpenVolumeMixerButton_VisibleAccessibleTabOrderAndLaunchSuccessAndFailure()
    {
        StaTestRunner.Run(() =>
        {
            var launcher = new RecordingSettingsLauncher();
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                systemSettingsLauncher: launcher)
            {
                AllowFocusSyncForTests = true
            };
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 1.0);

            try
            {
                AppSnapshot initial = demo.Controller.GetSnapshot();
                int appId = initial.Sources.First(s => s.Kind == SourceKind.App).Id;
                int earId = initial.Destinations.First(d => d.Kind == DestinationKind.Ear).Id;

                demo.Controller.SetCellMute(appId, earId, false);
                demo.Controller.StartCheck();
                Assert.IsTrue(SpinWait.SpinUntil(
                    () => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStarting,
                    5_000));
                window.ForceApplySnapshotForTests();

                // 1. Button is visible, enabled, and has AutomationProperties.Name.
                Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
                Assert.AreEqual(Visibility.Visible, window.OpenVolumeMixerButtonForTests.Visibility);
                Assert.IsTrue(window.OpenVolumeMixerButtonForTests.IsEnabled);
                Assert.AreEqual("Windowsの音量ミキサーを開く", AutomationProperties.GetName(window.OpenVolumeMixerButtonForTests));
                Assert.AreEqual(Visibility.Collapsed, window.EarOverlapLaunchErrorTextForTests.Visibility);

                // 2. Tab order includes OpenVolumeMixerButton right before DismissEarOverlapButton.
                AppSnapshot snap = demo.Controller.GetSnapshot();
                TableCellControl cell = window.GetCellForTests(appId, earId)!;
                Assert.IsTrue(window.TryHandleRegionTab(cell, reverse: true, snap));
                Assert.AreSame(window.DismissEarOverlapButtonForTests, window.LastRegionTabTargetForTests);

                Assert.IsTrue(window.TryHandleRegionTab(window.DismissEarOverlapButtonForTests, reverse: true, snap));
                Assert.AreSame(window.OpenVolumeMixerButtonForTests, window.LastRegionTabTargetForTests);

                Assert.IsTrue(window.TryHandleRegionTab(window.OpenVolumeMixerButtonForTests, reverse: false, snap));
                Assert.AreSame(window.DismissEarOverlapButtonForTests, window.LastRegionTabTargetForTests);

                // 3. UIA Invoke triggers ms-settings:apps-volume and shows no error on success.
                InvokeButton(window, window.OpenVolumeMixerButtonForTests);
                Assert.HasCount(1, launcher.StartInfos);
                Assert.AreEqual(WindowsSystemSettingsLauncher.VolumeMixerUri, launcher.StartInfos[0].FileName);
                Assert.IsTrue(launcher.StartInfos[0].UseShellExecute);
                Assert.AreEqual(Visibility.Collapsed, window.EarOverlapLaunchErrorTextForTests.Visibility);

                // 4. Launch failure does not crash, displays manual guidance, and announces via live region.
                int announceBeforeFail = window.PoliteAnnouncementCountForTests;
                launcher.OverrideStarter = _ => throw new Win32Exception(2, "Simulated launch error");
                InvokeButton(window, window.OpenVolumeMixerButtonForTests);

                Assert.HasCount(2, launcher.StartInfos);
                Assert.AreEqual(Visibility.Visible, window.EarOverlapLaunchErrorTextForTests.Visibility);
                Assert.AreEqual(MainWindow.VolumeMixerOpenFailedMessage, window.EarOverlapLaunchErrorTextForTests.Text);
                Assert.AreEqual(
                    MainWindow.VolumeMixerOpenFailedMessage,
                    AutomationProperties.GetName(window.EarOverlapLaunchErrorTextForTests));
                Assert.IsGreaterThan(announceBeforeFail, window.PoliteAnnouncementCountForTests);
                Assert.AreEqual(MainWindow.VolumeMixerOpenFailedMessage, window.LastPoliteAnnouncementForTests);

                // Render with error banner visible to ensure layout has no exceptions.
                StaTestRunner.RenderWindowOffscreen(window, 1280, 780);

                // 5. Subsequent success clears previous failure guidance.
                launcher.OverrideStarter = null;
                InvokeButton(window, window.OpenVolumeMixerButtonForTests);
                Assert.HasCount(3, launcher.StartInfos);
                Assert.AreEqual(Visibility.Collapsed, window.EarOverlapLaunchErrorTextForTests.Visibility);
                Assert.AreEqual(string.Empty, window.EarOverlapLaunchErrorTextForTests.Text);
            }
            finally
            {
                demo.Controller.StopAll();
                SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000);
                window.Close();
            }
        });
    }

    [TestMethod]
    public void AddDestinationAndReselectOverlays_EarOverlapAdvisoryButton_AccessibleTabOrderAndLaunchStates()
    {
        StaTestRunner.Run(() =>
        {
            var launcher = new RecordingSettingsLauncher();
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                systemSettingsLauncher: launcher)
            {
                AllowFocusSyncForTests = true
            };
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 1.0);

            try
            {
                // 1. AddDestination overlay shows the volume mixer button inside overlayEarOverlapAdvisory.
                demo.Controller.OpenAddDestinationOverlay();
                Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
                window.ForceApplySnapshotForTests();

                Button? overlayBtn = window.OverlayOpenVolumeMixerButtonForTests;
                TextBlock? overlayErr = window.OverlayEarOverlapErrorTextForTests;
                Assert.IsNotNull(window.OverlayEarOverlapAdvisoryForTests);
                Assert.IsNotNull(overlayBtn);
                Assert.IsNotNull(overlayErr);
                Assert.AreEqual(Visibility.Visible, overlayBtn.Visibility);
                Assert.IsTrue(overlayBtn.IsEnabled);
                Assert.AreEqual("Windowsの音量ミキサーを開く", AutomationProperties.GetName(overlayBtn));
                Assert.AreEqual(Visibility.Collapsed, overlayErr.Visibility);

                // 2. Keyboard Tab inside AddDestination overlay reaches the volume mixer button.
                UIElement? current = window.OverlayRefreshButton;
                bool reachedButton = false;
                for (int i = 0; i < 16; i++)
                {
                    Assert.IsTrue(window.DispatchKeyDown(Key.Tab, ctrl: false, shift: false, current));
                    current = window.LastOverlayTabTargetForTests;
                    if (ReferenceEquals(current, overlayBtn))
                    {
                        reachedButton = true;
                        break;
                    }
                }
                Assert.IsTrue(reachedButton, "Tab navigation in AddDestination overlay must reach OverlayOpenVolumeMixerButton.");

                // Shift+Tab from the button moves away, and forward Tab returns to it.
                Assert.IsTrue(window.DispatchKeyDown(Key.Tab, ctrl: false, shift: true, overlayBtn));
                UIElement? prevEl = window.LastOverlayTabTargetForTests;
                Assert.IsNotNull(prevEl);
                Assert.AreNotSame(overlayBtn, prevEl);
                Assert.IsTrue(window.DispatchKeyDown(Key.Tab, ctrl: false, shift: false, prevEl));
                Assert.AreSame(overlayBtn, window.LastOverlayTabTargetForTests);

                // 3. Failure inside overlay displays manual guidance inside overlay and announces it.
                int announceBefore = window.PoliteAnnouncementCountForTests;
                launcher.OverrideStarter = _ => throw new PlatformNotSupportedException("Simulated overlay failure");
                InvokeButton(window, overlayBtn);

                Assert.HasCount(1, launcher.StartInfos);
                Assert.AreEqual(WindowsSystemSettingsLauncher.VolumeMixerUri, launcher.StartInfos[0].FileName);
                Assert.AreEqual(Visibility.Visible, overlayErr.Visibility);
                Assert.AreEqual(MainWindow.VolumeMixerOpenFailedMessage, overlayErr.Text);
                Assert.IsGreaterThan(announceBefore, window.PoliteAnnouncementCountForTests);
                Assert.AreEqual(MainWindow.VolumeMixerOpenFailedMessage, window.LastPoliteAnnouncementForTests);

                StaTestRunner.RenderWindowOffscreen(window, 1280, 780);

                // 4. Success clears overlay error guidance.
                launcher.OverrideStarter = null;
                InvokeButton(window, overlayBtn);
                Assert.HasCount(2, launcher.StartInfos);
                Assert.AreEqual(Visibility.Collapsed, overlayErr.Visibility);

                demo.Controller.CloseOverlay();
                window.ForceApplySnapshotForTests();
                Assert.IsNull(window.OverlayOpenVolumeMixerButtonForTests);

                // 5. ReselectDestination overlay for Ear also exposes the volume mixer button.
                int earId = demo.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.Ear).Id;
                demo.Controller.OpenReselectDestinationOverlay(earId);
                Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
                window.ForceApplySnapshotForTests();

                Button? reselectBtn = window.OverlayOpenVolumeMixerButtonForTests;
                Assert.IsNotNull(reselectBtn);
                Assert.AreEqual(Visibility.Visible, reselectBtn.Visibility);
                Assert.IsTrue(reselectBtn.IsEnabled);
                InvokeButton(window, reselectBtn);
                Assert.HasCount(3, launcher.StartInfos);
                Assert.AreEqual(WindowsSystemSettingsLauncher.VolumeMixerUri, launcher.StartInfos[2].FileName);

                demo.Controller.CloseOverlay();
                window.ForceApplySnapshotForTests();
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void InvokeButton(MainWindow window, Button button)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(button)!;
        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!;
        invoke.Invoke();
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Input);
    }
}
