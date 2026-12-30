using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.App.Theme;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Tests;

[TestClass]
public sealed class PowerNotificationAndShutdownTests
{
    private sealed class FakePowerRegistrar : IPowerNotificationRegistrar
    {
        public int RegisterCalls { get; private set; }
        public int UnregisterCalls { get; private set; }
        public nint LastRegisteredHwnd { get; private set; }
        public nint LastUnregisteredHandle { get; private set; }
        public Queue<(nint Handle, int ErrorCode)> Results { get; } = new();

        public nint Register(nint hwnd, out int errorCode)
        {
            RegisterCalls++;
            LastRegisteredHwnd = hwnd;
            if (Results.Count > 0)
            {
                var next = Results.Dequeue();
                errorCode = next.ErrorCode;
                return next.Handle;
            }
            errorCode = 0;
            return new nint(0x1234);
        }

        public bool Unregister(nint registrationHandle)
        {
            UnregisterCalls++;
            LastUnregisteredHandle = registrationHandle;
            return true;
        }
    }

    [TestMethod]
    public void C13_PowerNotificationRegistersOnceHandlesMessagesAndUnregistersOnClose()
    {
        StaTestRunner.Run(() =>
        {
            var registrar = new FakePowerRegistrar();
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                powerNotificationRegistrar: registrar);
            window.StopPollingForTests();

            nint hwnd = new WindowInteropHelper(window).EnsureHandle();
            Assert.AreNotEqual(nint.Zero, hwnd);
            Assert.AreEqual(1, registrar.RegisterCalls);
            Assert.AreEqual(hwnd, registrar.LastRegisteredHwnd);
            Assert.IsTrue(window.PowerBridgeForTests.IsRegistered);
            Assert.IsTrue(window.PowerBridgeForTests.IsHookAttached);

            // Start sending, then deliver WM_POWERBROADCAST / PBT_APMSUSPEND via bridge.
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            Assert.IsTrue(window.PowerBridgeForTests.HandleWindowMessage(
                PowerNotificationBridge.WmPowerBroadcast,
                PowerNotificationBridge.PbtApmSuspend));
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Stopped && !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.IsFalse(demo.Controller.GetSnapshot().CanStartSend);

            // Deliver PBT_APMRESUMEAUTOMATIC -> Stopped, no auto-start, manual start allowed again.
            Assert.IsTrue(window.PowerBridgeForTests.HandleWindowMessage(
                PowerNotificationBridge.WmPowerBroadcast,
                PowerNotificationBridge.PbtApmResumeAutomatic));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
            Assert.IsTrue(demo.Controller.GetSnapshot().CanStartSend);

            // Closing unregisters handle, detaches hook, and prevents post-shutdown resume from enabling start.
            window.Close();
            Assert.AreEqual(1, registrar.UnregisterCalls);
            Assert.AreEqual(new nint(0x1234), registrar.LastUnregisteredHandle);
            Assert.IsFalse(window.PowerBridgeForTests.IsRegistered);
            Assert.IsFalse(window.PowerBridgeForTests.IsHookAttached);

            Assert.IsFalse(window.PowerBridgeForTests.HandleWindowMessage(
                PowerNotificationBridge.WmPowerBroadcast,
                PowerNotificationBridge.PbtApmResumeAutomatic));
            demo.Controller.OnPowerResume(PowerResumeKind.Automatic);
            Assert.IsFalse(demo.Controller.GetSnapshot().CanStartSend);
            demo.Controller.StartSend();
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
        });
    }

    [TestMethod]
    public void C13_PowerNotificationRegistrationFailureBlocksStartUntilRetrySucceeds()
    {
        StaTestRunner.Run(() =>
        {
            var registrar = new FakePowerRegistrar();
            registrar.Results.Enqueue((nint.Zero, 5));
            registrar.Results.Enqueue((new nint(0x5678), 0));

            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                powerNotificationRegistrar: registrar);
            window.StopPollingForTests();

            _ = new WindowInteropHelper(window).EnsureHandle();
            Assert.AreEqual(1, registrar.RegisterCalls);
            Assert.IsFalse(window.PowerBridgeForTests.IsRegistered);
            Assert.IsFalse(window.PowerBridgeForTests.IsHookAttached);

            var failedSnap = demo.Controller.GetSnapshot();
            Assert.IsFalse(failedSnap.CanStartPreview);
            Assert.IsFalse(failedSnap.CanStartCheck);
            Assert.IsFalse(failedSnap.CanStartSend);
            Assert.IsFalse(string.IsNullOrWhiteSpace(failedSnap.Notice));
            demo.Controller.StartPreview();
            demo.Controller.StartSend();
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
            Assert.IsEmpty(demo.Captures.Created);

            // Retry succeeds -> registration alone must NOT auto-start preview, and manual start is now allowed.
            Assert.IsTrue(window.RetryPowerNotificationRegistration());
            Assert.AreEqual(2, registrar.RegisterCalls);
            Assert.IsTrue(window.PowerBridgeForTests.IsRegistered);
            Assert.IsTrue(window.PowerBridgeForTests.IsHookAttached);
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
            Assert.IsEmpty(demo.Captures.Created);
            Assert.IsTrue(demo.Controller.GetSnapshot().CanStartPreview);
            Assert.IsTrue(demo.Controller.GetSnapshot().CanStartCheck);
            Assert.IsTrue(demo.Controller.GetSnapshot().CanStartSend);

            demo.Controller.StartCheck();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            window.Close();
            Assert.AreEqual(1, registrar.UnregisterCalls);
            Assert.AreEqual(new nint(0x5678), registrar.LastUnregisteredHandle);
        });
    }

    [TestMethod]
    public void C13_UnhandledExceptionShutdownMessageWarnsBeforeStopResultIsConfirmed()
    {
        using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
        AppSnapshot stoppedSnap = demo.Controller.GetSnapshot();
        AppSnapshot stoppingSnap = stoppedSnap with { IsStopping = true };
        AppSnapshot errorSnap = stoppedSnap with { Mode = AppMode.Error };

        string whileStopping = App.FormatUnhandledExceptionMessage(stoppingSnap);
        StringAssert.Contains(whileStopping, "停止を要求しました。相手へ音が届いていないか確かめてください");

        string whenNull = App.FormatUnhandledExceptionMessage(null);
        StringAssert.Contains(whenNull, "停止を要求しました。相手へ音が届いていないか確かめてください");

        string whenError = App.FormatUnhandledExceptionMessage(errorSnap);
        StringAssert.Contains(whenError, "停止を要求しました。相手へ音が届いていないか確かめてください");

        string whenStopped = App.FormatUnhandledExceptionMessage(stoppedSnap);
        StringAssert.Contains(whenStopped, "音声を停止しました");
    }

    [TestMethod]
    public void C13_RetryPowerRegisterButtonAppearsOnlyOnFailureRetriesAndFitsThemesAndTextScale()
    {
        StaTestRunner.Run(() =>
        {
            var registrar = new FakePowerRegistrar();
            registrar.Results.Enqueue((nint.Zero, 5));
            registrar.Results.Enqueue((nint.Zero, 14));
            registrar.Results.Enqueue((new nint(0x9999), 0));

            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                powerNotificationRegistrar: registrar);
            window.StopPollingForTests();

            var retryBtn = window.RetryPowerRegisterButtonForTests;
            // Hidden when registration has not failed.
            Assert.AreEqual(Visibility.Collapsed, retryBtn.Visibility);
            Assert.IsFalse(string.IsNullOrWhiteSpace(AutomationProperties.GetName(retryBtn)));

            // First registration fails (error 5) -> button becomes visible with reason.
            _ = new WindowInteropHelper(window).EnsureHandle();
            Assert.AreEqual(Visibility.Visible, retryBtn.Visibility);
            Assert.IsTrue(retryBtn.IsEnabled);
            StringAssert.Contains(window.FooterNoticeTextForTests.Text, "5");

            // Check rendering and non-clipping across Light/Dark themes and text scales (1.0x, 1.5x, 2.0x).
            foreach (var (theme, scale) in new[]
            {
                (AppThemeMode.Light, 1.0),
                (AppThemeMode.Dark, 1.0),
                (AppThemeMode.Light, 1.5),
                (AppThemeMode.Dark, 2.0)
            })
            {
                window.ApplyTheme(theme, scale);
                var bmp = StaTestRunner.RenderWindowOffscreen(window, 1000, 700);
                Assert.IsGreaterThan(0, bmp.PixelWidth);
                Assert.IsGreaterThan(0, retryBtn.ActualWidth);
                Assert.IsGreaterThan(0, retryBtn.ActualHeight);
                var root = (FrameworkElement)window.Content;
                Point topLeft = retryBtn.TransformToAncestor(root).Transform(new Point(0, 0));
                Assert.IsGreaterThanOrEqualTo(0, topLeft.X);
                Assert.IsGreaterThanOrEqualTo(0, topLeft.Y);
                Assert.IsLessThanOrEqualTo(root.ActualWidth + 1.0, topLeft.X + retryBtn.ActualWidth);
                Assert.IsLessThanOrEqualTo(root.ActualHeight + 1.0, topLeft.Y + retryBtn.ActualHeight);
            }

            // Invoke via AutomationPeer (keyboard/accessibility activation): 2nd attempt fails (error 14) -> button stays, reason updates!
            var peer = new ButtonAutomationPeer(retryBtn);
            var invoker = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
            invoker.Invoke();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Input);
            Assert.AreEqual(Visibility.Visible, retryBtn.Visibility);
            StringAssert.Contains(window.FooterNoticeTextForTests.Text, "14");
            Assert.IsFalse(demo.Controller.GetSnapshot().CanStartCheck);

            // 3rd attempt succeeds -> button collapses and user can start!
            invoker.Invoke();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Input);
            Assert.AreEqual(Visibility.Collapsed, retryBtn.Visibility);
            Assert.IsTrue(demo.Controller.GetSnapshot().CanStartCheck);
            demo.Controller.StartCheck();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            window.Close();
            Assert.AreEqual(1, registrar.UnregisterCalls);
            Assert.AreEqual(new nint(0x9999), registrar.LastUnregisteredHandle);
        });
    }
}
