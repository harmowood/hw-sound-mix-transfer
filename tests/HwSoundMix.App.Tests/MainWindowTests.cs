using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using HwSoundMix.App.Controls;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.App.Input;
using HwSoundMix.App.Theme;
using HwSoundMix.Capture;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Tests;

[TestClass]
public sealed class MainWindowTests
{
    private const string ScreenshotEnvVar = "HW_UI_SCREENSHOT_DIR";

    [TestMethod]
    public void RendersAllModesOverlaysErrorAndMax16x8WithoutException()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 1.0);

            // 1. Stopped
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
            RenderTargetBitmap bmpStopped = StaTestRunner.RenderWindowOffscreen(window, 1280, 780);
            Assert.IsGreaterThan(0, bmpStopped.PixelWidth);

            // 2. Checking
            demo.Controller.StartCheck();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            window.ForceApplySnapshotForTests();
            StaTestRunner.RenderWindowOffscreen(window, 1280, 780);

            // 3. Sending with mutes, lock, listening, AutoReduce, Clipping, lost source & dest
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            AppSnapshot snap = demo.Controller.GetSnapshot();
            int micId = snap.Sources[0].Id;
            int callBId = snap.Sources[2].Id;
            int vAId = snap.Destinations[0].Id;
            int vBId = snap.Destinations[1].Id;

            demo.Controller.SetColumnMute(vBId, true);
            Assert.IsTrue(demo.Controller.ToggleListenCell(callBId, vAId).Succeeded);
            demo.Controller.SetCellVolume(micId, vAId, 200); // locked -> stays 100%
            demo.Controller.ToggleCellLock(micId, vAId);
            demo.Controller.SetCellVolume(micId, vAId, 200); // now 200% -> drives AutoReduce

            DemoCaptureHandle? micCap = demo.Captures.LatestFor("mic:demo-mic-1");
            Assert.IsNotNull(micCap);
            for (int i = 0; i < 6; i++)
                micCap.WriteBlock(0.85f);
            Thread.Sleep(60);
            demo.Controller.Poll();

            demo.Controller.SetAutoReduce(false);
            for (int i = 0; i < 6; i++)
                micCap.WriteBlock(0.95f);
            Thread.Sleep(60);
            demo.Controller.Poll();

            demo.Captures.LatestFor($"app:{DemoSourceCatalog.CallCKey.ProcessId}:{DemoSourceCatalog.CallCKey.StartTime}")?.SimulateLost();
            demo.Outputs.LatestFor("demo-vmic-c")?.SimulateLost();
            demo.Controller.Poll();

            window.ForceApplySnapshotForTests();
            StaTestRunner.RenderWindowOffscreen(window, 1280, 780);

            // 4. Overlays: AddSource (with AppsSupported=false), AddDestination, Settings
            demo.SourceCatalog.SupportsApps = false;
            demo.Controller.OpenAddSourceOverlay();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
            window.ForceApplySnapshotForTests();
            StaTestRunner.RenderWindowOffscreen(window, 1280, 780);
            demo.Controller.CloseOverlay();

            demo.SourceCatalog.SupportsApps = true;
            demo.Controller.OpenAddDestinationOverlay();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
            window.ForceApplySnapshotForTests();
            StaTestRunner.RenderWindowOffscreen(window, 1280, 780);
            demo.Controller.CloseOverlay();

            demo.Controller.OpenSettingsOverlay();
            window.ForceApplySnapshotForTests();
            StaTestRunner.RenderWindowOffscreen(window, 1280, 780);
            demo.Controller.CloseOverlay();

            demo.Controller.StopAll();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));

            // 5. Error state (with CanReturnToStopped)
            using var errStore = new FailingOutputRuntime();
            var errWin = new MainWindow(errStore.Controller, isDemoMode: true, ownsController: false);
            errWin.StopPollingForTests();
            errWin.ApplyTheme(AppThemeMode.Light, 1.0);
            errStore.TriggerError();
            errWin.ForceApplySnapshotForTests();
            Assert.AreEqual(AppMode.Error, errStore.Controller.GetSnapshot().Mode);
            Assert.IsTrue(errStore.Controller.GetSnapshot().CanReturnToStopped);
            StaTestRunner.RenderWindowOffscreen(errWin, 1280, 780);

            // 6. 16 sources x 8 destinations
            using var bigDemo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            for (int i = 1; i <= MixFormat.MaxSources; i++)
                Assert.IsTrue(bigDemo.Controller.AddMicrophoneSource(new Microphone($"m-{i}", $"音源 {i:D2}")).Succeeded);
            for (int j = 1; j < MixFormat.MaxOutputs; j++)
                Assert.IsTrue(bigDemo.Controller.AddDestination(new OutputDeviceInfo($"v-{j}", $"通話 {j} へ", DestinationKind.VirtualMic, true)).Succeeded);
            Assert.IsTrue(bigDemo.Controller.AddDestination(new OutputDeviceInfo("e-1", "自分の耳", DestinationKind.Ear, true)).Succeeded);

            var bigWin = new MainWindow(bigDemo.Controller, isDemoMode: true, ownsController: false);
            bigWin.StopPollingForTests();
            bigWin.ApplyTheme(AppThemeMode.Light, 1.0);
            bigWin.ForceApplySnapshotForTests();
            RenderTargetBitmap bigBmp = StaTestRunner.RenderWindowOffscreen(bigWin, 1280, 780);
            Assert.IsGreaterThan(0, bigBmp.PixelWidth);

            window.Close();
            errWin.Close();
            bigWin.Close();
        });
    }

    [TestMethod]
    public void LayoutAlignmentWithinOnePixelAcross16x8ScrollWheelBringIntoViewText200LostAndRename()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            int[] srcIds = new int[MixFormat.MaxSources];
            for (int i = 0; i < MixFormat.MaxSources; i++)
                srcIds[i] = demo.Controller.AddMicrophoneSource(new Microphone($"m-{i + 1}", $"音源 {i + 1:D2}")).ExistingId!.Value;

            int[] dstIds = new int[MixFormat.MaxOutputs];
            for (int j = 0; j < MixFormat.MaxOutputs - 1; j++)
                dstIds[j] = demo.Controller.AddDestination(new OutputDeviceInfo($"v-{j + 1}", $"通話 {j + 1} へ", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            dstIds[^1] = demo.Controller.AddDestination(new OutputDeviceInfo("e-1", "自分の耳", DestinationKind.Ear, true)).ExistingId!.Value;

            var win = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            win.StopPollingForTests();
            win.ApplyTheme(AppThemeMode.Light, 1.0);
            win.ForceApplySnapshotForTests();

            StaTestRunner.RunInOffscreenHost(win, 1280, 780, (host, relayout) =>
            {
                void AssertAllAligned(string context)
                {
                    double cornerH = win.CornerCell.ActualHeight;
                    for (int c = 0; c < dstIds.Length; c++)
                    {
                        DestinationHeaderControl dh = win.GetDestHeaderForTests(dstIds[c])!;
                        Assert.IsLessThanOrEqualTo(1.0, Math.Abs(cornerH - dh.ActualHeight), $"{context}: cornerH={cornerH:F1} vs destHeader[{c}]H={dh.ActualHeight:F1}");

                        TableCellControl topCell = win.GetCellForTests(srcIds[0], dstIds[c])!;
                        double xDh = dh.TransformToAncestor(host).Transform(new Point(0, 0)).X;
                        double xCell = topCell.TransformToAncestor(host).Transform(new Point(0, 0)).X;
                        Assert.IsLessThanOrEqualTo(1.0, Math.Abs(xDh - xCell), $"{context}: col {c} X drift {xDh:F1} vs {xCell:F1}");
                    }

                    for (int r = 0; r < srcIds.Length; r++)
                    {
                        SourceHeaderControl sh = win.GetSourceHeaderForTests(srcIds[r])!;
                        TableCellControl leftCell = win.GetCellForTests(srcIds[r], dstIds[0])!;
                        double ySh = sh.TransformToAncestor(host).Transform(new Point(0, 0)).Y;
                        double yCell = leftCell.TransformToAncestor(host).Transform(new Point(0, 0)).Y;
                        Assert.IsLessThanOrEqualTo(1.0, Math.Abs(ySh - yCell), $"{context}: row {r} Y drift {ySh:F1} vs {yCell:F1}");
                        Assert.IsLessThanOrEqualTo(1.0, Math.Abs(sh.ActualHeight - leftCell.ActualHeight), $"{context}: row {r} H drift {sh.ActualHeight:F1} vs {leftCell.ActualHeight:F1}");
                    }
                }

                // 1. 16x8 initial
                AssertAllAligned("16x8 initial");

                // 2. Scrolled to bottom-right (gutter compensation prevents bottom/right drift!)
                win.BodyScrollViewer.ScrollToEnd();
                win.BodyScrollViewer.ScrollToRightEnd();
                host.UpdateLayout();
                StaTestRunner.PumpDispatcher();
                host.UpdateLayout();
                Assert.IsGreaterThan(0.0, win.BodyScrollViewer.VerticalOffset, "Body should scroll vertically.");
                Assert.IsGreaterThan(0.0, win.BodyScrollViewer.HorizontalOffset, "Body should scroll horizontally.");
                Assert.IsLessThanOrEqualTo(0.5, Math.Abs(win.BodyScrollViewer.VerticalOffset - win.SourceHeaderScrollViewer.VerticalOffset), "VOffset must match.");
                Assert.IsLessThanOrEqualTo(0.5, Math.Abs(win.BodyScrollViewer.HorizontalOffset - win.DestHeaderScrollViewer.HorizontalOffset), "HOffset must match.");
                AssertAllAligned("16x8 bottom-right");

                // 3. MouseWheel on SourceHeaderScrollViewer drives BodyScrollViewer (never desyncs!)
                win.BodyScrollViewer.ScrollToHome();
                host.UpdateLayout();
                StaTestRunner.PumpDispatcher();
                SourceHeaderControl firstSh = win.GetSourceHeaderForTests(srcIds[0])!;
                var wheelArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = firstSh
                };
                firstSh.RaiseEvent(wheelArgs);
                host.UpdateLayout();
                StaTestRunner.PumpDispatcher();
                host.UpdateLayout();
                Assert.IsTrue(wheelArgs.Handled, "Wheel on SourceHeader must be handled and forwarded to BodyScrollViewer.");
                Assert.IsGreaterThan(0.0, win.BodyScrollViewer.VerticalOffset, "Wheel on SourceHeader must scroll body.");
                Assert.IsLessThanOrEqualTo(0.5, Math.Abs(win.BodyScrollViewer.VerticalOffset - win.SourceHeaderScrollViewer.VerticalOffset), "Wheel must keep offsets synced.");

                // 4. BringIntoView on row 16 SourceHeader AND col 8 DestHeader scrolls BodyScrollViewer (never desyncs!)
                win.BodyScrollViewer.ScrollToHome();
                host.UpdateLayout();
                StaTestRunner.PumpDispatcher();
                SourceHeaderControl lastSh = win.GetSourceHeaderForTests(srcIds[^1])!;
                lastSh.BringIntoView();
                DestinationHeaderControl lastDh = win.GetDestHeaderForTests(dstIds[^1])!;
                lastDh.BringIntoView();
                host.UpdateLayout();
                StaTestRunner.PumpDispatcher();
                host.UpdateLayout();
                Assert.IsGreaterThan(0.0, win.BodyScrollViewer.VerticalOffset, "BringIntoView on row 16 must scroll body vertically.");
                Assert.IsGreaterThan(0.0, win.BodyScrollViewer.HorizontalOffset, "BringIntoView on col 8 must scroll body horizontally.");
                Assert.IsLessThanOrEqualTo(0.5, Math.Abs(win.BodyScrollViewer.VerticalOffset - win.SourceHeaderScrollViewer.VerticalOffset), "BringIntoView must keep vertical offsets synced.");
                Assert.IsLessThanOrEqualTo(0.5, Math.Abs(win.BodyScrollViewer.HorizontalOffset - win.DestHeaderScrollViewer.HorizontalOffset), "BringIntoView must keep horizontal offsets synced.");
                AssertAllAligned("16x8 BringIntoView row 16 + col 8");

                // 5. Lost source row ([選び直す]) + Inline rename active + Text Scale 200%
                demo.Controller.StartSend();
                Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
                demo.Captures.LatestFor("mic:m-3")?.SimulateLost();
                demo.Controller.Poll();
                win.ApplyTheme(AppThemeMode.Light, 2.0);
                win.ForceApplySnapshotForTests();
                win.GetSourceHeaderForTests(srcIds[0])!.BeginRename();
                win.SyncRowAndHeaderHeights();
                relayout(1280, 820);
                AssertAllAligned("16x8 text 200% + lost row + inline rename");
            });

            demo.Controller.StopAll();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            win.Close();
        });
    }

    [TestMethod]
    public void ButtonsAndKeyboardRouteToExactTargetIdsAndRespectLockWheelAndRename()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            int s1 = demo.Controller.AddMicrophoneSource(new Microphone("m1", "マイク1")).ExistingId!.Value;
            int s2 = demo.Controller.AddMicrophoneSource(new Microphone("m2", "マイク2")).ExistingId!.Value;
            int v1 = demo.Controller.AddDestination(new OutputDeviceInfo("v1", "通話Aへ", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            int v2 = demo.Controller.AddDestination(new OutputDeviceInfo("v2", "通話Bへ", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            int ear = demo.Controller.AddDestination(new OutputDeviceInfo("e1", "自分の耳", DestinationKind.Ear, true)).ExistingId!.Value;

            demo.Controller.StartCheck();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            var window = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            window.StopPollingForTests();
            window.ForceApplySnapshotForTests();

            TableCellControl cell12 = window.GetCellForTests(s1, v2)!;
            TableCellControl cell21 = window.GetCellForTests(s2, v1)!;
            SourceHeaderControl sh2 = window.GetSourceHeaderForTests(s2)!;
            DestinationHeaderControl dh2 = window.GetDestHeaderForTests(v2)!;

            // 1. Direct button clicks route to exact target IDs
            InvokeButton(cell12.MuteButton);
            Assert.IsFalse(demo.Controller.GetSnapshot().Cells[(s1, v2)].CellMuted);
            Assert.IsTrue(demo.Controller.GetSnapshot().Cells[(s2, v1)].CellMuted);

            InvokeButton(cell21.LockButton);
            Assert.IsTrue(demo.Controller.GetSnapshot().Cells[(s2, v1)].Locked);
            Assert.IsFalse(demo.Controller.GetSnapshot().Cells[(s1, v2)].Locked);

            InvokeButton(cell12.ListenButton);
            Assert.AreEqual(new ListeningTarget(ListeningKind.Cell, s1, v2), demo.Controller.GetSnapshot().Listening);

            InvokeButton(sh2.MuteButton);
            Assert.IsTrue(demo.Controller.GetSnapshot().Sources.First(s => s.Id == s2).RowMuted);
            Assert.IsFalse(demo.Controller.GetSnapshot().Sources.First(s => s.Id == s1).RowMuted);

            InvokeButton(dh2.MuteButton);
            Assert.IsTrue(demo.Controller.GetSnapshot().Destinations.First(d => d.Id == v2).ColumnMuted);
            Assert.IsFalse(demo.Controller.GetSnapshot().Destinations.First(d => d.Id == v1).ColumnMuted);

            InvokeButton(dh2.ListenButton);
            Assert.AreEqual(new ListeningTarget(ListeningKind.Destination, 0, v2), demo.Controller.GetSnapshot().Listening);

            // 2. VolumeBar 5% step + Lock blocks volume changes + MouseWheel does NOT change volume
            cell12.VolumeBar.SetVolumeFromAutomation(113); // rounds to 115%
            Assert.AreEqual(115, demo.Controller.GetSnapshot().Cells[(s1, v2)].VolumePercent);

            var wheelArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = cell12.VolumeBar
            };
            cell12.VolumeBar.RaiseEvent(wheelArgs);
            Assert.AreEqual(115, demo.Controller.GetSnapshot().Cells[(s1, v2)].VolumePercent, "Mouse wheel must not change volume.");

            // Locked cell blocks VolumeBar changes AND keyboard '+'/'-'/'0' routed from actual cell
            cell21.VolumeBar.SetVolumeFromAutomation(150);
            Assert.AreEqual(100, demo.Controller.GetSnapshot().Cells[(s2, v1)].VolumePercent);

            Assert.IsTrue(window.DispatchTextInput("+", cell21));
            Assert.AreEqual(100, demo.Controller.GetSnapshot().Cells[(s2, v1)].VolumePercent);
            Assert.IsTrue(window.DispatchTextInput("0", cell21));
            Assert.AreEqual(100, demo.Controller.GetSnapshot().Cells[(s2, v1)].VolumePercent);

            // Unlocked cell responds to '+'/'-'/'0' via DispatchTextInput (Japanese layout)
            Assert.IsTrue(window.DispatchTextInput("+", cell12));
            Assert.AreEqual(120, demo.Controller.GetSnapshot().Cells[(s1, v2)].VolumePercent);
            Assert.IsTrue(window.DispatchTextInput("-", cell12));
            Assert.AreEqual(115, demo.Controller.GetSnapshot().Cells[(s1, v2)].VolumePercent);
            Assert.IsTrue(window.DispatchTextInput("0", cell12));
            Assert.AreEqual(100, demo.Controller.GetSnapshot().Cells[(s1, v2)].VolumePercent);

            // 3. Inline rename: letter keys do NOT trigger table shortcuts, while Ctrl+Shift+S STILL stops all
            sh2.BeginRename();
            Assert.IsTrue(window.IsInlineRenaming);
            bool mutedBeforeRenameKey = demo.Controller.GetSnapshot().Sources.First(s => s.Id == s2).RowMuted;
            Assert.IsFalse(window.DispatchKeyDown(Key.M, ctrl: false, shift: false, sh2.RenameTextBox),
                "Letter keys during rename must not be swallowed by table shortcuts.");
            Assert.AreEqual(mutedBeforeRenameKey, demo.Controller.GetSnapshot().Sources.First(s => s.Id == s2).RowMuted);

            Assert.IsTrue(window.DispatchKeyDown(Key.S, ctrl: true, shift: true, sh2.RenameTextBox));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);

            // 4. Ear destination header must NOT show Listen button
            DestinationHeaderControl dhEar = window.GetDestHeaderForTests(ear)!;
            Assert.AreEqual(Visibility.Collapsed, dhEar.ListenButton.Visibility);

            window.Close();
        });
    }

    [TestMethod]
    public void ActualFocusKeyboardRoutingTabSingleStopOverlaysSaveAsAndContextMenuStop()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            int s1 = demo.Controller.AddMicrophoneSource(new Microphone("m1", "マイク1")).ExistingId!.Value;
            int s2 = demo.Controller.AddMicrophoneSource(new Microphone("m2", "マイク2")).ExistingId!.Value;
            int v1 = demo.Controller.AddDestination(new OutputDeviceInfo("v1", "通話Aへ", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            int v2 = demo.Controller.AddDestination(new OutputDeviceInfo("v2", "通話Bへ", DestinationKind.VirtualMic, true)).ExistingId!.Value;

            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            var win = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            win.StopPollingForTests();
            win.AllowFocusSyncForTests = true;
            win.ForceApplySnapshotForTests();

            TableCellControl cell12 = win.GetCellForTests(s1, v2)!;
            SourceHeaderControl sh2 = win.GetSourceHeaderForTests(s2)!;
            DestinationHeaderControl dh2 = win.GetDestHeaderForTests(v2)!;

            // Shortcuts must obey the actually focused UI control, never stale controller.Focus.
            demo.Controller.SetFocus(new FocusTarget(FocusArea.Cell, s1, v2));
            bool cellMutedBefore = demo.Controller.GetSnapshot().Cells[(s1, v2)].CellMuted;

            // Focused on AddSourceButton: Space MUST NOT toggle stale cell12 mute!
            Assert.IsFalse(win.DispatchKeyDown(Key.Space, ctrl: false, shift: false, win.AddSourceButton));
            Assert.AreEqual(cellMutedBefore, demo.Controller.GetSnapshot().Cells[(s1, v2)].CellMuted);
            Assert.IsFalse(win.DispatchTextInput("+", win.AddSourceButton));

            // Focused on null: table shortcuts MUST NOT fire!
            Assert.IsFalse(win.DispatchKeyDown(Key.M, ctrl: false, shift: false, null));
            Assert.AreEqual(cellMutedBefore, demo.Controller.GetSnapshot().Cells[(s1, v2)].CellMuted);

            // Controller thinks focus is SourceHeader s2, but actual focus is AddDestinationButton: Delete MUST NOT delete s2!
            demo.Controller.SetFocus(new FocusTarget(FocusArea.SourceHeader, s2));
            Assert.IsFalse(win.DispatchKeyDown(Key.Delete, ctrl: false, shift: false, win.AddDestinationButton));
            Assert.HasCount(2, demo.Controller.GetSnapshot().Sources);

            // Actual focus IS cell12: Space toggles cell12 even if controller had stale s2!
            Assert.IsTrue(win.DispatchKeyDown(Key.Space, ctrl: false, shift: false, cell12));
            Assert.AreNotEqual(cellMutedBefore, demo.Controller.GetSnapshot().Cells[(s1, v2)].CellMuted);

            // Settings overlay: Space on StopAllButton MUST NOT toggle AutoReduce; Space on OverlayAutoReduceButton DOES!
            demo.Controller.OpenSettingsOverlay();
            win.ForceApplySnapshotForTests();
            Assert.IsNotNull(win.OverlayAutoReduceButtonForTests);
            bool autoReduceBefore = demo.Controller.GetSnapshot().AutoReduce;

            Assert.IsFalse(win.DispatchKeyDown(Key.Space, ctrl: false, shift: false, win.StopAllButton));
            Assert.AreEqual(autoReduceBefore, demo.Controller.GetSnapshot().AutoReduce);

            Assert.IsTrue(win.DispatchKeyDown(Key.Space, ctrl: false, shift: false, win.OverlayAutoReduceButtonForTests));
            Assert.AreNotEqual(autoReduceBefore, demo.Controller.GetSnapshot().AutoReduce);
            // After Settings rebuild, focus target still resolves to the new AutoReduce button.
            Assert.AreSame(win.OverlayAutoReduceButtonForTests, win.ResolveFocusElementForSnapshot(demo.Controller.GetSnapshot()));
            demo.Controller.CloseOverlay();
            win.ForceApplySnapshotForTests();

            // Table is a single Tab stop (all cells/headers/corner buttons have IsTabStop=false).
            Assert.IsFalse(KeyboardNavigation.GetIsTabStop(cell12));
            Assert.IsFalse(KeyboardNavigation.GetIsTabStop(sh2));
            Assert.IsFalse(KeyboardNavigation.GetIsTabStop(dh2));
            Assert.IsFalse(win.AddSourceButton.IsTabStop);
            Assert.IsFalse(win.AddDestinationButton.IsTabStop);

            // Tab from last TopBar button (StopAllButton) enters table at remembered cell12
            Assert.IsTrue(win.TryHandleRegionTab(win.StopAllButton, reverse: false, demo.Controller.GetSnapshot()));
            Assert.AreSame(cell12, win.LastRegionTabTargetForTests);

            // Next Tab from cell12 exits the ENTIRE table in ONE stop to TopBar/Footer!
            Assert.IsTrue(win.TryHandleRegionTab(cell12, reverse: false, demo.Controller.GetSnapshot()));
            Assert.IsNotNull(win.LastRegionTabTargetForTests);
            Assert.AreNotSame(cell12, win.LastRegionTabTargetForTests);
            Assert.AreNotEqual(FocusedUiKind.Cell, win.ResolveActualFocusTarget(win.LastRegionTabTargetForTests).Kind);

            // Empty table enters AddSourceButton
            using (var emptyDemo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false))
            {
                var emptyWin = new MainWindow(emptyDemo.Controller, isDemoMode: true, ownsController: false);
                emptyWin.StopPollingForTests();
                emptyWin.ForceApplySnapshotForTests();
                Assert.AreEqual(new FocusTarget(FocusArea.AddSourceButton), emptyWin.ResolveTableEntryFocus(emptyDemo.Controller.GetSnapshot()));
                emptyWin.Close();
            }

            // Overlay async load resolves focus to first candidate button.
            demo.Controller.OpenAddSourceOverlay();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
            win.ForceApplySnapshotForTests();
            UIElement? candEl = win.ResolveFocusElementForSnapshot(demo.Controller.GetSnapshot());
            Assert.IsInstanceOfType<Button>(candEl);
            demo.Controller.CloseOverlay();
            win.ForceApplySnapshotForTests();

            // In-window SaveAs overlay stays below Header Row 0 so StopAll stays clickable.
            Assert.AreEqual(1, Grid.GetRow(win.OverlayVeil), "OverlayVeil must start at Row 1 below Header Row 0.");
            win.OpenSaveAsOverlay("テスト案");
            Assert.IsTrue(win.IsSaveAsOverlayOpen);
            Assert.IsTrue(win.StopAllButton.IsEnabled, "StopAllButton must remain enabled while SaveAs overlay is open.");
            Assert.IsNotNull(win.SaveAsInputBoxForTests);
            // Ctrl+Shift+S stops all even while typing inside SaveAs overlay!
            Assert.IsTrue(win.DispatchKeyDown(Key.S, ctrl: true, shift: true, win.SaveAsInputBoxForTests));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
            // Esc closes SaveAs overlay
            Assert.IsTrue(win.DispatchKeyDown(Key.Escape, ctrl: false, shift: false, win.SaveAsInputBoxForTests));
            Assert.IsFalse(win.IsSaveAsOverlayOpen);

            // ContextMenus handle Ctrl+Shift+S.
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            win.ForceApplySnapshotForTests();

            ContextMenu srcMenu = sh2.BuildMenu()!;
            Assert.IsTrue(SourceHeaderControl.TryHandleMenuEmergencyStop(srcMenu, Key.S, ctrl: true, shift: true, () => demo.Controller.StopAll()));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);

            // Rename menu item defers BeginRename until ContextMenu finishes closing.
            MenuItem renameItem = srcMenu.Items.OfType<MenuItem>().First(mi => ((string)mi.Header).StartsWith("名前の変更"));
            renameItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            StaTestRunner.PumpDispatcher();
            Assert.IsTrue(sh2.IsRenaming, "Deferred BeginRename from menu must enter rename mode.");

            // Lost source updates header icon color.
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            win.ForceApplySnapshotForTests();
            object? iconBefore = sh2.IconHostForTests.Content;
            demo.Captures.LatestFor("mic:m2")?.SimulateLost();
            demo.Controller.Poll();
            win.ForceApplySnapshotForTests();
            Assert.AreNotSame(iconBefore, sh2.IconHostForTests.Content, "Lost source must recreate header icon with WarnBrush.");

            demo.Controller.StopAll();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            win.Close();
        });
    }

    [TestMethod]
    public void AutomationPeersAndAnnouncementsRespectFocusDbSnapshotSimultaneousLossAndWarnings()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            AppSnapshot snap0 = demo.Controller.GetSnapshot();
            int mic = snap0.Sources[0].Id;
            int callB = snap0.Sources[2].Id;
            int v1 = snap0.Destinations[0].Id;

            demo.Controller.SetCellVolume(mic, v1, 125);
            demo.Controller.ToggleCellLock(mic, v1); // unlock first
            demo.Controller.SetCellVolume(mic, v1, 125);
            demo.Controller.ToggleCellLock(mic, v1); // lock again
            demo.Controller.SetRowMute(mic, true);
            demo.Controller.SetCellMute(mic, v1, true);

            DemoCaptureHandle micCap = demo.Captures.LatestFor("mic:demo-mic-1")!;
            for (int i = 0; i < 6; i++)
                micCap.WriteBlock(0.5f);
            Thread.Sleep(60);
            demo.Controller.Poll();

            var window = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            window.StopPollingForTests();
            window.ForceApplySnapshotForTests();

            // 1. Cell AutomationPeer distinguishes cell mute ("ミュート") and row mute ("行でミュート中") + lock + volume
            TableCellControl cell = window.GetCellForTests(mic, v1)!;
            AutomationPeer cellPeer = UIElementAutomationPeer.CreatePeerForElement(cell);
            string cellName = cellPeer.GetName();
            Assert.Contains("自分のマイクを通話Aへ", cellName);
            Assert.Contains("125%", cellName);
            Assert.Contains("ロック中", cellName);
            Assert.Contains("ミュート", cellName);
            Assert.Contains("行でミュート中", cellName);

            // 2. VolumeBar AutomationPeer exposes IRangeValueProvider with IsReadOnly=true when locked
            AutomationPeer sliderPeer = UIElementAutomationPeer.CreatePeerForElement(cell.VolumeBar);
            var range = sliderPeer.GetPattern(PatternInterface.RangeValue) as IRangeValueProvider;
            Assert.IsNotNull(range);
            Assert.AreEqual(125.0, range.Value);
            Assert.IsTrue(range.IsReadOnly);
            Assert.AreEqual(5.0, range.SmallChange);
            Assert.AreEqual(0.0, range.Minimum);
            Assert.AreEqual(200.0, range.Maximum);

            // 3. Source header AutomationPeer reads current dB, and does not mutate while focused on meter ticks.
            SourceHeaderControl sh = window.GetSourceHeaderForTests(mic)!;
            AutomationPeer srcPeer = UIElementAutomationPeer.CreatePeerForElement(sh);
            string srcNameBeforeFocus = srcPeer.GetName();
            Assert.Contains("自分のマイク", srcNameBeforeFocus);
            Assert.Contains("行でミュート中", srcNameBeforeFocus);
            Assert.Contains("dB", srcNameBeforeFocus);

            sh.SimulateFocusSnapshotForTests("-6 dB");
            string nameAtFocus = AutomationProperties.GetName(sh);
            Assert.Contains("-6 dB", nameAtFocus);

            // Feed quieter audio & poll (only meter changes, no structural change) -> AutomationProperties.Name stays pinned!
            for (int i = 0; i < 6; i++)
                micCap.WriteBlock(0.05f);
            Thread.Sleep(60);
            demo.Controller.Poll();
            window.ForceApplySnapshotForTests();
            Assert.AreEqual(nameAtFocus, AutomationProperties.GetName(sh), "Meter tick must NOT overwrite focused header AutomationProperties.Name.");

            // 4. Simultaneous loss of two sources announces both names.
            demo.Captures.LatestFor($"app:{DemoSourceCatalog.CallBKey.ProcessId}:{DemoSourceCatalog.CallBKey.StartTime}")!.SimulateLost();
            demo.Captures.LatestFor($"app:{DemoSourceCatalog.CallCKey.ProcessId}:{DemoSourceCatalog.CallCKey.StartTime}")!.SimulateLost();
            demo.Controller.Poll();
            window.ForceApplySnapshotForTests();
            Assert.Contains("通話Bの声", window.LastAssertiveAnnouncementForTests);
            Assert.Contains("通話Cの声", window.LastAssertiveAnnouncementForTests);

            // 5. Self-loopback warning triggers polite live announcement.
            int callA = snap0.Sources[1].Id;
            demo.Controller.SetDestinationTargetApp(v1, callA);
            demo.Controller.SetCellMute(callA, v1, false);
            window.ForceApplySnapshotForTests();
            Assert.Contains("戻ります", window.LastPoliteAnnouncementForTests);

            // 6. Parent-child warning triggers polite live announcement.
            demo.SourceCatalog.ProcessRelationOverride = (a, b) =>
                (a == DemoSourceCatalog.CallAKey && b == DemoSourceCatalog.ExtraCallKey) ||
                (a == DemoSourceCatalog.ExtraCallKey && b == DemoSourceCatalog.CallAKey)
                    ? ProcessRelation.Related
                    : ProcessRelation.Unrelated;
            Assert.IsTrue(demo.Controller.AddAppSource(new PlayingApp(DemoSourceCatalog.ExtraCallKey, "通話子プロセス")).Succeeded);
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Sources.Any(s => s.HasParentChildWarning), 5_000));
            window.ForceApplySnapshotForTests();
            Assert.Contains("親子関係", window.LastPoliteAnnouncementForTests);

            demo.Controller.StopAll();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            window.Close();
        });
    }

    [TestMethod]
    public void DemoModeStartsStoppedUsesTempPresetsAndNeverUsesRealDevices()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            AppSnapshot snap = demo.Controller.GetSnapshot();

            Assert.AreEqual(AppMode.Stopped, snap.Mode);
            Assert.IsEmpty(demo.Captures.Created);
            Assert.IsEmpty(demo.Outputs.Created);
            Assert.HasCount(6, snap.Sources);
            Assert.HasCount(4, snap.Destinations);
            Assert.AreEqual("座談会", snap.PresetName);
            Assert.IsTrue(snap.UsingPlaceholderOutputs);

            var window = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            window.StopPollingForTests();
            window.ForceApplySnapshotForTests();
            Assert.Contains("見本モード", window.Title);
            window.Close();
        });
    }

    [TestMethod]
    public void KeyRepeatImeEmergencyStopBackdropClickAndListeningInnerFocusRing()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            int s1 = demo.Controller.AddMicrophoneSource(new Microphone("m1", "マイク1")).ExistingId!.Value;
            int s2 = demo.Controller.AddMicrophoneSource(new Microphone("m2", "マイク2")).ExistingId!.Value;
            int v1 = demo.Controller.AddDestination(new OutputDeviceInfo("v1", "通話Aへ", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            int v2 = demo.Controller.AddDestination(new OutputDeviceInfo("v2", "通話Bへ", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            demo.Controller.AddDestination(new OutputDeviceInfo("e1", "自分の耳", DestinationKind.Ear, true));

            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            var win = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            win.StopPollingForTests();
            win.AllowFocusSyncForTests = true;
            win.ForceApplySnapshotForTests();

            TableCellControl cell11 = win.GetCellForTests(s1, v1)!;
            SourceHeaderControl sh2 = win.GetSourceHeaderForTests(s2)!;
            DestinationHeaderControl dh1 = win.GetDestHeaderForTests(v1)!;

            // 1. Key repeat on toggle/delete/menu/rename/undo/settings-Space is swallowed without executing.
            bool cellMuted0 = demo.Controller.GetSnapshot().Cells[(s1, v1)].CellMuted;
            bool cellLocked0 = demo.Controller.GetSnapshot().Cells[(s1, v1)].Locked;
            Assert.IsTrue(win.DispatchKeyDown(Key.Space, ctrl: false, shift: false, cell11, isRepeat: true));
            Assert.IsTrue(win.DispatchKeyDown(Key.M, ctrl: false, shift: false, cell11, isRepeat: true));
            Assert.IsTrue(win.DispatchKeyDown(Key.K, ctrl: false, shift: false, cell11, isRepeat: true));
            Assert.IsTrue(win.DispatchKeyDown(Key.L, ctrl: false, shift: false, cell11, isRepeat: true));
            Assert.AreEqual(cellMuted0, demo.Controller.GetSnapshot().Cells[(s1, v1)].CellMuted);
            Assert.AreEqual(cellLocked0, demo.Controller.GetSnapshot().Cells[(s1, v1)].Locked);
            Assert.AreEqual(ListeningKind.None, demo.Controller.GetSnapshot().Listening.Kind);

            Assert.IsTrue(win.DispatchKeyDown(Key.Delete, ctrl: false, shift: false, sh2, isRepeat: true));
            Assert.IsTrue(win.DispatchKeyDown(Key.Enter, ctrl: false, shift: false, sh2, isRepeat: true));
            Assert.IsTrue(win.DispatchKeyDown(Key.F2, ctrl: false, shift: false, sh2, isRepeat: true));
            Assert.HasCount(2, demo.Controller.GetSnapshot().Sources);
            Assert.IsFalse(sh2.IsRenaming);

            // Repeat Ctrl+Z does not undo.
            demo.Controller.RemoveSource(s2);
            win.ForceApplySnapshotForTests();
            Assert.IsTrue(demo.Controller.GetSnapshot().CanUndo);
            Assert.IsTrue(win.DispatchKeyDown(Key.Z, ctrl: true, shift: false, cell11, isRepeat: true));
            Assert.HasCount(1, demo.Controller.GetSnapshot().Sources);
            Assert.IsTrue(win.DispatchKeyDown(Key.Z, ctrl: true, shift: false, cell11, isRepeat: false));
            Assert.HasCount(2, demo.Controller.GetSnapshot().Sources);

            // Repeat Space on Settings AutoReduce toggle is swallowed without toggling.
            demo.Controller.OpenSettingsOverlay();
            win.ForceApplySnapshotForTests();
            bool autoReduce0 = demo.Controller.GetSnapshot().AutoReduce;
            Assert.IsTrue(win.DispatchKeyDown(Key.Space, ctrl: false, shift: false, win.OverlayAutoReduceButtonForTests, isRepeat: true));
            Assert.AreEqual(autoReduce0, demo.Controller.GetSnapshot().AutoReduce);
            demo.Controller.CloseOverlay();
            win.ForceApplySnapshotForTests();

            // Repeat IS allowed for Arrows, '+', '-', Tab, and Ctrl+Shift+S.
            int vol0 = demo.Controller.GetSnapshot().Cells[(s1, v1)].VolumePercent;
            Assert.IsTrue(win.DispatchKeyDown(Key.Add, ctrl: false, shift: false, cell11, isRepeat: true));
            Assert.AreEqual(vol0 + 5, demo.Controller.GetSnapshot().Cells[(s1, v1)].VolumePercent);
            Assert.IsTrue(win.DispatchKeyDown(Key.Subtract, ctrl: false, shift: false, cell11, isRepeat: true));
            Assert.AreEqual(vol0, demo.Controller.GetSnapshot().Cells[(s1, v1)].VolumePercent);
            Assert.IsTrue(win.DispatchKeyDown(Key.Right, ctrl: false, shift: false, cell11, isRepeat: true));
            Assert.AreEqual(new FocusTarget(FocusArea.Cell, s1, v2), demo.Controller.GetSnapshot().Focus);
            Assert.IsTrue(win.DispatchKeyDown(Key.S, ctrl: true, shift: true, cell11, isRepeat: true));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);

            // 2. IME composition: Ctrl+Shift+S via Key.ImeProcessed + ImeProcessedKey.S stops all; IME Enter/Esc stay unhandled.
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            win.ForceApplySnapshotForTests();
            sh2 = win.GetSourceHeaderForTests(s2)!;

            sh2.BeginRename();
            Assert.IsFalse(sh2.TryHandleRenameKeyDown(Key.ImeProcessed, Key.Enter, ctrl: false, shift: false));
            Assert.IsFalse(sh2.TryHandleRenameKeyDown(Key.ImeProcessed, Key.Escape, ctrl: false, shift: false));
            Assert.IsTrue(sh2.IsRenaming);
            Assert.IsTrue(sh2.TryHandleRenameKeyDown(Key.ImeProcessed, Key.S, ctrl: true, shift: true));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
            Assert.IsTrue(sh2.TryHandleRenameKeyDown(Key.Escape, Key.None, ctrl: false, shift: false));

            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            win.ForceApplySnapshotForTests();
            dh1.BeginRename();
            Assert.IsFalse(dh1.TryHandleRenameKeyDown(Key.ImeProcessed, Key.Enter, ctrl: false, shift: false));
            Assert.IsTrue(dh1.TryHandleRenameKeyDown(Key.ImeProcessed, Key.S, ctrl: true, shift: true));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
            Assert.IsTrue(dh1.TryHandleRenameKeyDown(Key.Escape, Key.None, ctrl: false, shift: false));

            // ContextMenu IME Ctrl+Shift+S
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            win.ForceApplySnapshotForTests();
            ContextMenu srcMenu = sh2.BuildMenu()!;
            Assert.IsTrue(SourceHeaderControl.TryHandleMenuEmergencyStop(srcMenu, Key.ImeProcessed, ctrl: true, shift: true, () => demo.Controller.StopAll(), Key.S));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);

            // SaveAs overlay IME Ctrl+Shift+S (and IME Esc does NOT close SaveAs)
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            win.ForceApplySnapshotForTests();
            win.OpenSaveAsOverlay("編集中の名前");
            Assert.IsFalse(win.DispatchKeyDown(Key.ImeProcessed, ctrl: false, shift: false, win.SaveAsInputBoxForTests, imeProcessedKey: Key.Escape));
            Assert.IsTrue(win.IsSaveAsOverlayOpen);
            Assert.IsTrue(win.DispatchKeyDown(Key.ImeProcessed, ctrl: true, shift: true, win.SaveAsInputBoxForTests, imeProcessedKey: Key.S));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);

            // 3. Backdrop click on OverlayVeil does NOT close SaveAs, AddSource, or Settings, and marks Handled=true.
            var clickSaveAs = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = win.OverlayVeil
            };
            win.OverlayVeil.RaiseEvent(clickSaveAs);
            Assert.IsTrue(clickSaveAs.Handled);
            Assert.IsTrue(win.IsSaveAsOverlayOpen);
            Assert.AreEqual("編集中の名前", win.SaveAsInputBoxForTests!.Text);
            Assert.IsTrue(win.DispatchKeyDown(Key.Escape, ctrl: false, shift: false, win.SaveAsInputBoxForTests));
            Assert.IsFalse(win.IsSaveAsOverlayOpen);

            demo.Controller.OpenAddSourceOverlay();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
            win.ForceApplySnapshotForTests();
            var clickAdd = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = win.OverlayVeil
            };
            win.OverlayVeil.RaiseEvent(clickAdd);
            Assert.IsTrue(clickAdd.Handled);
            Assert.IsTrue(demo.Controller.GetSnapshot().Overlay.IsOpen);
            demo.Controller.CloseOverlay();

            demo.Controller.OpenSettingsOverlay();
            win.ForceApplySnapshotForTests();
            var clickSettings = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = win.OverlayVeil
            };
            win.OverlayVeil.RaiseEvent(clickSettings);
            Assert.IsTrue(clickSettings.Handled);
            Assert.IsTrue(demo.Controller.GetSnapshot().Overlay.IsOpen);
            demo.Controller.CloseOverlay();
            win.ForceApplySnapshotForTests();

            // 4. Listening + Focused shows distinct inner focus ring on Cell and DestinationHeader (including High Contrast).
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            Assert.IsTrue(demo.Controller.ToggleListenCell(s1, v1).Succeeded);
            demo.Controller.SetFocus(new FocusTarget(FocusArea.Cell, s1, v1));
            win.ApplyTheme(AppThemeMode.HighContrast, 1.0);
            win.ForceApplySnapshotForTests();

            Assert.AreNotEqual(Brushes.Transparent, cell11.OuterRingForTests.BorderBrush);
            Assert.AreNotEqual(Brushes.Transparent, cell11.InnerFocusRingForTests.BorderBrush);
            Assert.AreNotEqual(
                ((SolidColorBrush)cell11.OuterRingForTests.BorderBrush).Color,
                ((SolidColorBrush)cell11.InnerFocusRingForTests.BorderBrush).Color,
                "HighContrast listening outer ring and inner focus ring must have distinct colors.");

            // Move focus away -> inner ring hides while outer listening ring remains.
            demo.Controller.SetFocus(new FocusTarget(FocusArea.Cell, s1, v2));
            win.ForceApplySnapshotForTests();
            Assert.AreNotEqual(Brushes.Transparent, cell11.OuterRingForTests.BorderBrush);
            Assert.AreEqual(Brushes.Transparent, cell11.InnerFocusRingForTests.BorderBrush);

            // Destination header listening + focused shows distinct inner focus ring.
            Assert.IsTrue(demo.Controller.ToggleListenDestination(v1).Succeeded);
            demo.Controller.SetFocus(new FocusTarget(FocusArea.DestinationHeader, v1));
            win.ForceApplySnapshotForTests();
            Assert.AreNotEqual(Brushes.Transparent, dh1.OuterRingForTests.BorderBrush);
            Assert.AreNotEqual(Brushes.Transparent, dh1.InnerFocusRingForTests.BorderBrush);

            demo.Controller.StopAll();
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            win.Close();
        });
    }

    [TestMethod]
    public void RenderTargetBitmapCapturesAll12ReviewStatesWhenOutputDirSpecified()
    {
        string? outDir = Environment.GetEnvironmentVariable(ScreenshotEnvVar);

        StaTestRunner.Run(() =>
        {
            // 1. Stopped (Light)
            using (var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false))
            {
                var win = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
                win.StopPollingForTests();
                win.ApplyTheme(AppThemeMode.Light, 1.0);
                win.ForceApplySnapshotForTests();
                RenderTargetBitmap bmp = StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "01-stopped.png");
                Assert.AreEqual(2560, bmp.PixelWidth);
                win.Close();
            }

            // 2-5, 7-8, 10-12: Sending scenario matching light.png with LIVE audio fed before each active capture!
            using (var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false))
            {
                demo.Controller.StartSend();
                Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));

                AppSnapshot s0 = demo.Controller.GetSnapshot();
                int callBId = s0.Sources[2].Id;
                int vAId = s0.Destinations[0].Id;

                DemoCaptureHandle micCap = demo.Captures.LatestFor("mic:demo-mic-1")!;
                DemoCaptureHandle callACap = demo.Captures.LatestFor($"app:{DemoSourceCatalog.CallAKey.ProcessId}:{DemoSourceCatalog.CallAKey.StartTime}")!;
                DemoCaptureHandle callBCap = demo.Captures.LatestFor($"app:{DemoSourceCatalog.CallBKey.ProcessId}:{DemoSourceCatalog.CallBKey.StartTime}")!;
                DemoCaptureHandle callCCap = demo.Captures.LatestFor($"app:{DemoSourceCatalog.CallCKey.ProcessId}:{DemoSourceCatalog.CallCKey.StartTime}")!;
                DemoCaptureHandle bgmCap = demo.Captures.LatestFor($"app:{DemoSourceCatalog.BgmKey.ProcessId}:{DemoSourceCatalog.BgmKey.StartTime}")!;

                void FeedLiveAudio(bool callCLost = false)
                {
                    for (int i = 0; i < 6; i++)
                    {
                        micCap.WriteBlock(0.75f);
                        callACap.WriteBlock(0.28f);
                        callBCap.WriteBlock(0.35f);
                        if (!callCLost)
                            callCCap.WriteBlock(0.20f);
                        bgmCap.WriteBlock(0.18f);
                    }
                    Thread.Sleep(40);
                    demo.Controller.Poll();
                }

                var win = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
                win.StopPollingForTests();

                // 2. Sending (Light)
                FeedLiveAudio();
                win.ApplyTheme(AppThemeMode.Light, 1.0);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "02-sending-light.png");

                // 3. Sending (Dark)
                FeedLiveAudio();
                win.ApplyTheme(AppThemeMode.Dark, 1.0);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "03-sending-dark.png");

                // 4. Listening (Light)
                Assert.IsTrue(demo.Controller.ToggleListenCell(callBId, vAId).Succeeded);
                FeedLiveAudio();
                win.ApplyTheme(AppThemeMode.Light, 1.0);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "04-listening.png");

                // 5. Lost Row (Call C lost)
                callCCap.SimulateLost();
                FeedLiveAudio(callCLost: true);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "05-lost-row.png");

                // 7. Add Source Overlay
                demo.Controller.OpenAddSourceOverlay();
                Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
                FeedLiveAudio(callCLost: true);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "07-add-source.png");
                demo.Controller.CloseOverlay();

                // 8. Settings Overlay
                demo.Controller.OpenSettingsOverlay();
                FeedLiveAudio(callCLost: true);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "08-settings.png");
                demo.Controller.CloseOverlay();

                // 10. Narrow Window (680 x 760)
                FeedLiveAudio(callCLost: true);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 680, 760, outDir, "10-narrow-window.png");

                // 11. Text Scale 200%
                FeedLiveAudio(callCLost: true);
                win.ApplyTheme(AppThemeMode.Light, 2.0);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 820, outDir, "11-text-200.png");

                // 12. High Contrast
                FeedLiveAudio(callCLost: true);
                win.ApplyTheme(AppThemeMode.HighContrast, 1.0);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "12-high-contrast.png");

                demo.Controller.StopAll();
                Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
                win.Close();
            }

            // 6. Error
            using (var errRuntime = new FailingOutputRuntime())
            {
                errRuntime.TriggerError();
                var errWin = new MainWindow(errRuntime.Controller, isDemoMode: true, ownsController: false);
                errWin.StopPollingForTests();
                errWin.ApplyTheme(AppThemeMode.Light, 1.0);
                errWin.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(errWin, 1280, 780, outDir, "06-error.png");
                errWin.Close();
            }

            // 9. 16x8 Grid
            using (var big = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false))
            {
                for (int i = 1; i <= MixFormat.MaxSources; i++)
                    big.Controller.AddMicrophoneSource(new Microphone($"m-{i}", $"音源 {i:D2}"));
                for (int j = 1; j < MixFormat.MaxOutputs; j++)
                    big.Controller.AddDestination(new OutputDeviceInfo($"v-{j}", $"通話 {j} へ", DestinationKind.VirtualMic, true));
                big.Controller.AddDestination(new OutputDeviceInfo("e-1", "自分の耳", DestinationKind.Ear, true));

                var bigWin = new MainWindow(big.Controller, isDemoMode: true, ownsController: false);
                bigWin.StopPollingForTests();
                bigWin.ApplyTheme(AppThemeMode.Light, 1.0);
                bigWin.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(bigWin, 1280, 780, outDir, "09-grid-16x8.png");
                bigWin.Close();
            }
        });
    }

    private static void InvokeButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        var invoker = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
        invoker.Invoke();
        StaTestRunner.PumpDispatcher();
    }

    private sealed class FailingOutputRuntime : IDisposable
    {
        private readonly FailingOutputHandle failingOutput = new();
        public AppController Controller { get; }

        public FailingOutputRuntime()
        {
            Controller = new AppController(
                new DemoCaptureFactory(autoFeedAudio: false),
                new SingleOutputFactory(failingOutput),
                new DemoSourceCatalog(),
                new DemoDestinationCatalog(),
                new InMemoryStore());

            Controller.AddMicrophoneSource(new Microphone("demo-mic-1", "自分のマイク"));
            Controller.AddDestination(new OutputDeviceInfo("demo-vmic-a", "通話Aへ", DestinationKind.VirtualMic, true));
            Controller.AddDestination(new OutputDeviceInfo("demo-ear-1", "自分の耳", DestinationKind.Ear, true));
        }

        public void TriggerError()
        {
            Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => Controller.GetSnapshot().Mode == AppMode.Sending && !Controller.GetSnapshot().IsStarting, 5_000));
            failingOutput.ThrowOnStop = true;
            Controller.StopAll();
            Assert.IsTrue(SpinWait.SpinUntil(() => Controller.GetSnapshot().Mode == AppMode.Error && Controller.GetSnapshot().CanReturnToStopped, 5_000));
        }

        public void Dispose() => Controller.Dispose();

        private sealed class SingleOutputFactory(FailingOutputHandle handle) : IOutputFactory
        {
            public IOutputHandle CreateVirtualMic(string deviceId) => handle;
            public IOutputHandle CreateEar(string deviceId) => new DemoOutputHandle(deviceId, DestinationKind.Ear);
        }

        private sealed class FailingOutputHandle : IOutputHandle
        {
            public AudioQueue Queue { get; } = new();
            public bool IsPlaceholder => true;
            public bool ThrowOnStop { get; set; }
            public CaptureStatus Status => new(CaptureState.Running, 0, 0, 0);
            public void Start(ITransferPermit permit) { }
            public StopResult Stop()
            {
                if (ThrowOnStop)
                    throw new TimeoutException("Output stop timed out.");
                return StopResult.Success;
            }
            public void Dispose() { }
        }

        private sealed class InMemoryStore : IPresetStore
        {
            public IReadOnlyList<string> ListNames() => [];
            public string? ReadJson(string name) => null;
            public void WriteJsonAtomic(string name, string json) { }
            public void Delete(string name) { }
        }
    }
}
