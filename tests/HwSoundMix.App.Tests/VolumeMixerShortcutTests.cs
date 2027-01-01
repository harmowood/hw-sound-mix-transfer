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

                // 2. Tab order follows visual layout: Table -> OpenVolumeMixerButton -> DismissEarOverlapButton (and reverse).
                AppSnapshot snap = demo.Controller.GetSnapshot();
                TableCellControl cell = window.GetCellForTests(appId, earId)!;
                Assert.IsTrue(window.TryHandleRegionTab(cell, reverse: false, snap));
                Assert.AreSame(window.OpenVolumeMixerButtonForTests, window.LastRegionTabTargetForTests);

                Assert.IsTrue(window.TryHandleRegionTab(window.OpenVolumeMixerButtonForTests, reverse: false, snap));
                Assert.AreSame(window.DismissEarOverlapButtonForTests, window.LastRegionTabTargetForTests);

                Assert.IsTrue(window.TryHandleRegionTab(window.DismissEarOverlapButtonForTests, reverse: true, snap));
                Assert.AreSame(window.OpenVolumeMixerButtonForTests, window.LastRegionTabTargetForTests);

                Assert.IsTrue(window.TryHandleRegionTab(window.OpenVolumeMixerButtonForTests, reverse: true, snap));
                Assert.AreNotSame(window.OpenVolumeMixerButtonForTests, window.LastRegionTabTargetForTests);
                Assert.AreNotSame(window.DismissEarOverlapButtonForTests, window.LastRegionTabTargetForTests);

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
    public void MonitorSelectionOverlay_EarOverlapAdvisoryButton_AccessibleTabOrderAndLaunchStates()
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
                // 1. monitor selection overlay shows the volume mixer button inside overlayEarOverlapAdvisory.
                demo.Controller.OpenReselectDestinationOverlay(demo.Controller.GetSnapshot().Destinations[0].Id);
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

                // 2. Keyboard Tab inside monitor selection overlay reaches the volume mixer button.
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
                Assert.IsTrue(reachedButton, "Tab navigation in monitor selection overlay must reach OverlayOpenVolumeMixerButton.");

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

    private sealed class MutableDestinationCatalog : IDestinationCatalog
    {
        public List<OutputDeviceInfo> VirtualMics { get; } =
        [
            new OutputDeviceInfo("test-vmic-1", "通話Aへ", DestinationKind.VirtualMic, IsPlaceholder: true)
        ];

        public List<OutputDeviceInfo> Playbacks { get; } =
        [
            new OutputDeviceInfo("test-ear-1", "ヘッドホン", DestinationKind.Ear, IsPlaceholder: true)
        ];

        public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() => VirtualMics.ToArray();
        public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() => Playbacks.ToArray();
    }

    private sealed class InMemoryPresetStore : IPresetStore
    {
        private readonly Dictionary<string, string> store = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> ListNames() => store.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
        public string? ReadJson(string name) => store.TryGetValue(name, out string? json) ? json : null;
        public void WriteJsonAtomic(string name, string json) => store[name] = json;
        public void Delete(string name) => store.Remove(name);
    }

    [TestMethod]
    public void VolumeMixerLaunchError_DoesNotSnapScrollBackOnSnapshotRefresh()
    {
        StaTestRunner.Run(() =>
        {
            var launcher = new RecordingSettingsLauncher
            {
                OverrideStarter = _ => throw new Win32Exception(2, "Simulated launch error")
            };
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                systemSettingsLauncher: launcher);
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 2.0);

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

                StaTestRunner.RunInOffscreenHost(window, 540, 420, (host, relayout) =>
                {
                    void FlushLayout()
                    {
                        host.UpdateLayout();
                        StaTestRunner.PumpDispatcher();
                        host.UpdateLayout();
                    }

                    // 1. Fail on main banner, then scroll EarOverlapScrollViewer away from the error text.
                    Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
                    InvokeButton(window, window.OpenVolumeMixerButtonForTests);
                    FlushLayout();
                    Assert.AreEqual(Visibility.Visible, window.EarOverlapLaunchErrorTextForTests.Visibility);

                    ScrollViewer earOverlapScroll = window.EarOverlapScrollViewerForTests;
                    Assert.IsGreaterThan(0.0, earOverlapScroll.ScrollableHeight, "EarOverlapScrollViewer should be scrollable at 540x420 @ 200% text.");
                    earOverlapScroll.ScrollToVerticalOffset(0.0);
                    FlushLayout();
                    double bannerOffsetBefore = earOverlapScroll.VerticalOffset;

                    for (int i = 0; i < 3; i++)
                    {
                        window.ForceApplySnapshotForTests();
                        FlushLayout();
                    }

                    Assert.AreEqual(bannerOffsetBefore, earOverlapScroll.VerticalOffset, 0.5,
                        "Periodic snapshot refresh must not snap EarOverlapScrollViewer back to error text.");

                    // 2. Keep banner visible, open monitor selection overlay, fail inside overlay, scroll overlay away.
                    demo.Controller.OpenReselectDestinationOverlay(demo.Controller.GetSnapshot().Destinations[0].Id);
                    Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
                    window.ForceApplySnapshotForTests();
                    FlushLayout();

                    Button? overlayBtn = window.OverlayOpenVolumeMixerButtonForTests;
                    Assert.IsNotNull(overlayBtn);
                    InvokeButton(window, overlayBtn);
                    FlushLayout();
                    Assert.IsNotNull(window.OverlayEarOverlapErrorTextForTests);
                    Assert.AreEqual(Visibility.Visible, window.OverlayEarOverlapErrorTextForTests.Visibility);

                    ScrollViewer? overlayScroll = window.OverlayBodyPanel.Parent as ScrollViewer;
                    Assert.IsNotNull(overlayScroll);
                    Assert.IsGreaterThan(0.0, overlayScroll.ScrollableHeight, "Overlay ScrollViewer should be scrollable at 540x420 @ 200% text.");

                    overlayScroll.ScrollToVerticalOffset(0.0);
                    FlushLayout();
                    double overlayOffsetBefore = overlayScroll.VerticalOffset;

                    // Scroll to a clearly different offset (bottom) if 0.0 already matched.
                    double movedTarget = overlayOffsetBefore > 1.0 ? 0.0 : overlayScroll.ScrollableHeight;
                    overlayScroll.ScrollToVerticalOffset(movedTarget);
                    FlushLayout();
                    double expectedOverlayOffset = overlayScroll.VerticalOffset;

                    for (int i = 0; i < 3; i++)
                    {
                        window.ForceApplySnapshotForTests();
                        FlushLayout();
                    }

                    Assert.AreEqual(expectedOverlayOffset, overlayScroll.VerticalOffset, 0.5,
                        "Periodic snapshot refresh must not snap overlay ScrollViewer back to error text.");
                    Assert.AreEqual(bannerOffsetBefore, earOverlapScroll.VerticalOffset, 0.5,
                        "Periodic snapshot refresh must not snap EarOverlapScrollViewer while overlay is open.");

                    demo.Controller.CloseOverlay();
                    window.ForceApplySnapshotForTests();
                });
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
    public void VolumeMixerLaunchError_ClearsAcrossOverlayOpenClose_PreservesOnOverlayRefresh()
    {
        StaTestRunner.Run(() =>
        {
            var launcher = new RecordingSettingsLauncher
            {
                OverrideStarter = _ => throw new Win32Exception(2, "Simulated launch error")
            };
            var destCatalog = new MutableDestinationCatalog();
            using var controller = new AppController(
                new DemoCaptureFactory(autoFeedAudio: false),
                new DemoOutputFactory(),
                new DemoSourceCatalog(),
                destCatalog,
                new InMemoryPresetStore());

            int appId = controller.AddAppSource(new HwSoundMix.Capture.PlayingApp(DemoSourceCatalog.CallAKey, "CallAppA.exe")).ExistingId!.Value;
            int earId = controller.AddDestination(destCatalog.Playbacks[0]).ExistingId!.Value;

            var window = new MainWindow(
                controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                systemSettingsLauncher: launcher);
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 1.0);

            try
            {
                controller.SetCellMute(appId, earId, false);
                controller.StartCheck();
                Assert.IsTrue(SpinWait.SpinUntil(
                    () => controller.GetSnapshot().Mode == AppMode.Checking && !controller.GetSnapshot().IsStarting,
                    5_000));
                window.ForceApplySnapshotForTests();

                // 1. Fail on main banner -> error visible on banner.
                Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
                InvokeButton(window, window.OpenVolumeMixerButtonForTests);
                Assert.AreEqual(Visibility.Visible, window.EarOverlapLaunchErrorTextForTests.Visibility);

                // 2. Open monitor selection overlay -> previous banner error is cleared (not carried into overlay).
                controller.OpenReselectDestinationOverlay(earId);
                Assert.IsTrue(SpinWait.SpinUntil(() => !controller.GetSnapshot().Overlay.IsLoading, 5_000));
                window.ForceApplySnapshotForTests();

                Assert.IsNotNull(window.OverlayEarOverlapErrorTextForTests);
                Assert.AreEqual(Visibility.Collapsed, window.OverlayEarOverlapErrorTextForTests.Visibility);
                Assert.AreEqual(Visibility.Collapsed, window.EarOverlapLaunchErrorTextForTests.Visibility);

                // 3. Fail inside monitor selection overlay -> error visible inside overlay.
                Button? overlayBtn = window.OverlayOpenVolumeMixerButtonForTests;
                Assert.IsNotNull(overlayBtn);
                InvokeButton(window, overlayBtn);
                Assert.AreEqual(Visibility.Visible, window.OverlayEarOverlapErrorTextForTests.Visibility);
                Assert.AreEqual(MainWindow.VolumeMixerOpenFailedMessage, window.OverlayEarOverlapErrorTextForTests.Text);

                // 4. Refresh overlay list (rebuild) -> error inside overlay must be preserved.
                destCatalog.Playbacks.Add(new OutputDeviceInfo(
                    "test-ear-refreshed",
                    "更新後のヘッドホン",
                    DestinationKind.Ear,
                    IsPlaceholder: true));
                controller.RefreshOverlay();
                Assert.IsTrue(SpinWait.SpinUntil(() => !controller.GetSnapshot().Overlay.IsLoading, 5_000));
                window.ForceApplySnapshotForTests();

                Assert.IsNotNull(window.OverlayEarOverlapErrorTextForTests);
                Assert.AreEqual(Visibility.Visible, window.OverlayEarOverlapErrorTextForTests.Visibility);
                Assert.AreEqual(MainWindow.VolumeMixerOpenFailedMessage, window.OverlayEarOverlapErrorTextForTests.Text);

                // 5. Close overlay while main banner is still visible -> error is cleared and does not leak to banner.
                controller.CloseOverlay();
                window.ForceApplySnapshotForTests();

                Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
                Assert.AreEqual(Visibility.Collapsed, window.EarOverlapLaunchErrorTextForTests.Visibility);
                Assert.AreEqual(string.Empty, window.EarOverlapLaunchErrorTextForTests.Text);
            }
            finally
            {
                controller.StopAll();
                SpinWait.SpinUntil(() => !controller.GetSnapshot().IsStopping, 5_000);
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
