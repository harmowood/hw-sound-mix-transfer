using System.IO;
using System.Text;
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
    public void ReceiverEndedShowsOneNoticeAndRewaitKeepsTableFocus()
    {
        StaTestRunner.Run(() =>
        {
            using var ended = new ManualResetEventSlim();
            using var waiting = new ManualResetEventSlim();
            using var remove = new ManualResetEventSlim();
            using var removed = new ManualResetEventSlim();
            int opens = 0;
            var factory = new ScriptedLiveOutputFactory(
                () => throw new InvalidOperationException(),
                () => new ScriptedTestLiveOutput(ctx =>
                {
                    if (Interlocked.Increment(ref opens) == 1)
                    {
                        ctx.MarkRunningAndSignalStart();
                        ctx.MarkLost(VirtualMicOutput.HResultCaptureEnded);
                        ended.Set();
                    }
                    else
                    {
                        ctx.SetWaitingForCapture();
                        waiting.Set();
                        if (WaitHandle.WaitAny([ctx.StopWaitHandle, remove.WaitHandle]) == 1)
                        {
                            ctx.MarkLost(VirtualMicOutput.HResultDeviceRemoved);
                            removed.Set();
                        }
                    }
                    return StopResult.Success;
                }));
            using var ui = new AppController(new DemoCaptureFactory(false), factory,
                new DemoSourceCatalog(), new ScriptedDestinationCatalog(), new InMemoryPresetStoreForUi());
            int row = ui.AddMicrophoneSource(new Microphone("m", "マイク")).ExistingId!.Value;
            int id = ui.AddDestination(new("v", "仮想マイク 1", DestinationKind.VirtualMic, false)).ExistingId!.Value;
            var win = new MainWindow(ui, isDemoMode: false, ownsController: false);
            win.StopPollingForTests();
            try
            {
                win.ForceApplySnapshotForTests();
                int count = win.AssertiveAnnouncementCountForTests;
                ui.StartSend();
                Assert.IsTrue(ended.Wait(5000));
                ui.Poll();
                ui.WaitForReconcileIdle();
                win.ForceApplySnapshotForTests();
                var header = win.GetDestHeaderForTests(id)!;
                var cell = win.GetCellForTests(row, id)!;
                var button = header.ReselectButton;
                const string message = "仮想マイク 1：受け手の録音が終了しました。続けるには［再接続待ち］を押してください";
                Assert.AreEqual(message, win.FooterNoticeTextForTests.Text);
                Assert.AreEqual(message, win.LastAssertiveAnnouncementForTests);
                Assert.DoesNotContain("録音が終了", win.LastPoliteAnnouncementForTests);
                Assert.AreEqual("受け手の録音が終了しました", header.StatusTextForTests.Text);
                Assert.IsTrue(FindAllTextBlocks(cell).Any(t => t.Text == "録音終了"));
                Assert.AreEqual("再接続待ち", button.Content);
                Assert.AreEqual("受け手の次の録音を待ちます", button.ToolTip);
                Assert.AreEqual("仮想マイク 1の再接続待ち", AutomationProperties.GetName(button));
                var menu = header.BuildMenu()!;
                Assert.IsTrue(menu.Items.OfType<MenuItem>().Any(i => Equals(i.Header, "選び直す")));
                ui.SetExternalOverlayOpen(true);
                win.ForceApplySnapshotForTests();
                Assert.IsFalse(button.IsEnabled);
                Assert.IsTrue(ToolTipService.GetShowOnDisabled(button));
                Assert.AreEqual("受け手の次の録音を待ちます", button.ToolTip);
                Assert.Contains("使えるようになってから", win.FooterNoticeTextForTests.Text);
                int polite = win.PoliteAnnouncementCountForTests;
                ui.SetExternalOverlayOpen(false);
                win.ForceApplySnapshotForTests();
                Assert.IsTrue(button.IsEnabled);
                Assert.AreEqual(message, win.FooterNoticeTextForTests.Text);
                Assert.AreEqual(polite, win.PoliteAnnouncementCountForTests);

                // 文字倍率ごとの最小列幅で、ミュート表示が増えてもメニューと重ならない。
                foreach (var (theme, scale, width, height) in new[]
                    { (AppThemeMode.Light, 1, 752, 640), (AppThemeMode.Dark, 2, 1240, 960) })
                {
                    win.ApplyTheme(theme, scale);
                    foreach (bool muted in new[] { false, true })
                    {
                        if (ui.GetSnapshot().Destinations.Single(d => d.Id == id).ColumnMuted != muted)
                            ui.ToggleColumnMute(id);
                        win.ForceApplySnapshotForTests();
                        StaTestRunner.RenderWindowOffscreen(win, width, height,
                            muted ? Environment.GetEnvironmentVariable(ScreenshotEnvVar) : null,
                            $"receiver-ended-{theme}-{scale * 100}.png");
                        Assert.AreEqual((double)win.FindResource("DestColumnWidth"), header.ActualWidth, 1);
                        Rect Bounds(FrameworkElement el) =>
                            new(el.TranslatePoint(new Point(), header), el.RenderSize);
                        var bounds = Bounds(button);
                        Assert.IsTrue(bounds.Width > 0 && bounds.Height > 0);
                        Assert.IsTrue(new Rect(header.RenderSize).Contains(bounds));
                        foreach (var other in new[] { header.MuteButton, header.ListenButton, header.MoreButton })
                            Assert.IsFalse(bounds.IntersectsWith(Bounds(other)));
                        Assert.IsTrue(Bounds(header.MoreButton).Right <= header.ActualWidth);
                    }
                }
                Assert.AreEqual(count + 1, win.AssertiveAnnouncementCountForTests);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsTrue(waiting.Wait(5000));
                ui.Poll();
                win.ForceApplySnapshotForTests();
                Assert.AreEqual(2, opens);
                Assert.AreEqual("仮想マイク 1：再接続待ちを受け付けました", win.FooterNoticeTextForTests.Text);
                Assert.AreEqual(Visibility.Collapsed, button.Visibility);
                Assert.AreEqual("受け手で仮想マイクを選んでください", header.StatusTextForTests.Text);
                Assert.AreEqual(new FocusTarget(FocusArea.DestinationHeader, id), ui.GetSnapshot().Focus);
                Assert.IsTrue(win.TryHandleRegionTab(header, false, ui.GetSnapshot()));
                Assert.IsTrue(win.TryHandleRegionTab(win.LastRegionTabTargetForTests, true, ui.GetSnapshot()));
                Assert.AreSame(header, win.LastRegionTabTargetForTests);
                remove.Set();
                Assert.IsTrue(removed.Wait(5000));
                ui.Poll();
                ui.WaitForReconcileIdle();
                win.ForceApplySnapshotForTests();
                Assert.AreEqual("機器がありません", header.StatusTextForTests.Text);
                Assert.AreEqual("選び直す", button.Content);
                Assert.IsNull(button.ToolTip);
                Assert.IsTrue(FindAllTextBlocks(cell).Any(t => t.Text == "機器なし"));
                Assert.AreEqual("仮想マイク 1は機器がありません", win.FooterNoticeTextForTests.Text);
            }
            finally { win.Close(); }
        });
    }

    [TestMethod]
    public void ReceiverEndSupersedesOldNoticeButAllowsNewAndRepeatedNotices()
    {
        StaTestRunner.Run(() =>
        {
            using var ended = new ManualResetEventSlim();
            var factory = new ScriptedLiveOutputFactory(
                () => throw new InvalidOperationException(),
                () => new ScriptedTestLiveOutput(ctx =>
                {
                    ctx.MarkLost(VirtualMicOutput.HResultCaptureEnded);
                    ended.Set();
                    return StopResult.Success;
                }));
            using var ui = new AppController(new DemoCaptureFactory(false), factory,
                new DemoSourceCatalog(), new ScriptedDestinationCatalog(), new InMemoryPresetStoreForUi(failSave: true));
            int row = ui.AddMicrophoneSource(new Microphone("m", "マイク")).ExistingId!.Value;
            int id = ui.AddDestination(new("v", "仮想マイク", DestinationKind.VirtualMic, false)).ExistingId!.Value;
            var win = new MainWindow(ui, isDemoMode: false, ownsController: false);
            win.StopPollingForTests();
            try
            {
                const string failure = "プリセットを保存できませんでした。";
                ui.StartSend();
                Assert.IsTrue(ended.Wait(5000));
                // Poll が終了を取り込む前の失敗通知は、終了案内を隠さない。
                void FailSave() => Assert.IsTrue(ui.SavePresetAsync("test").Wait(5000));
                FailSave();
                win.ForceApplySnapshotForTests();
                Assert.AreEqual(failure, win.FooterNoticeTextForTests.Text);
                int before = win.AssertiveAnnouncementCountForTests;
                ui.Poll();
                ui.WaitForReconcileIdle();
                win.ForceApplySnapshotForTests();
                Assert.Contains("受け手の録音が終了しました", win.FooterNoticeTextForTests.Text);
                Assert.AreEqual(before + 1, win.AssertiveAnnouncementCountForTests);

                void CheckNotice(Action action, string expected)
                {
                    int polite = win.PoliteAnnouncementCountForTests;
                    action();
                    win.ForceApplySnapshotForTests();
                    win.ForceApplySnapshotForTests();
                    Assert.AreEqual(expected, win.FooterNoticeTextForTests.Text);
                    Assert.AreEqual(expected, win.LastPoliteAnnouncementForTests);
                    Assert.AreEqual(polite + 1, win.PoliteAnnouncementCountForTests);
                    Assert.AreEqual(before + 1, win.AssertiveAnnouncementCountForTests);
                    Assert.AreEqual("再接続待ち", win.GetDestHeaderForTests(id)!.ReselectButton.Content);
                }
                CheckNotice(FailSave, failure);
                CheckNotice(FailSave, failure);
                CheckNotice(() => Assert.IsTrue(ui.ReselectSourceToMicrophone(row,
                    new Microphone("m2", "別のマイク")).Succeeded), "ミュートを解除すると送信します");

                const string powerFailure = "電源通知を登録できませんでした。";
                CheckNotice(() => ui.SetPowerNotificationRegistrationFailed(powerFailure), powerFailure);
                int count = win.PoliteAnnouncementCountForTests;
                FailSave();
                win.ForceApplySnapshotForTests();
                Assert.AreEqual(powerFailure, win.FooterNoticeTextForTests.Text);
                Assert.AreEqual(count, win.PoliteAnnouncementCountForTests);
            }
            finally { win.Close(); }
        });
    }

    [TestMethod]
    public void VirtualMicTooltipsSeparateColumnNameFromDeviceGuidance()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            var ui = demo.Controller;
            int id = ui.AddDestination(new("v", "Input", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            string name = "通話Aの配信用に付けた長い列名（機器名とは異なります）";
            ui.RenameDestination(id, name);
            var mic = ui.GetSnapshot().Destinations.Single(d => d.Id == id);
            var header = new DestinationHeaderControl(id, mic.Kind);
            void Check(DestinationSnapshot snapshot, string expected)
            {
                header.Update(snapshot, false, false, []);
                var labels = FindAllTextBlocks(header).ToList();
                Assert.AreEqual(name, labels.Single(t => t.Text == name).ToolTip);
                Assert.AreEqual(header.ToolTip, labels.Single(t => t.Text == "通話・配信アプリのマイクに選ぶ").ToolTip);
                Assert.Contains(expected, (string)header.ToolTip);
                Assert.DoesNotContain(name, (string)header.ToolTip);
            }
            Check(mic, "「Input」");
            Check(mic with { Target = mic.Target with { DeviceName = "  " } }, "この仮想マイク");
            Check(mic with
            {
                Target = DestinationTarget.Unassigned(mic.Kind, "v"),
                NeedsReselect = true
            }, "［選び直す］");
        });
    }

    [TestMethod]
    public void MonitorColumnGuidanceAndLayoutAtDoubleTextScale()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            var ui = demo.Controller;
            var win = new MainWindow(ui, isDemoMode: true, ownsController: false);
            win.StopPollingForTests();
            try
            {
                win.ApplyTheme(AppThemeMode.Light, 2);
                win.ForceApplySnapshotForTests();
                int id = ui.GetSnapshot().Destinations.Single().Id;
                var header = win.GetDestHeaderForTests(id)!;
                Assert.AreEqual(1, FindAllTextBlocks(header).Count(t => t.Text == "機器を選んでください"));
                Assert.AreEqual("仮想マイクを追加", AutomationProperties.GetName(win.AddDestinationButton));
                Assert.AreEqual("仮想マイクを追加", win.AddDestinationButton.ToolTip);
                Assert.IsTrue(FindAllTextBlocks(win.AddDestinationButton).Any(t => t.Text == "仮想マイク"));

                void CheckTitle(string title)
                {
                    Assert.IsTrue(ui.WaitForIdleTasksAsync().Wait(5000));
                    win.ForceApplySnapshotForTests();
                    Assert.AreEqual(title, win.OverlayTitleText.Text);
                    ui.CloseOverlay();
                    win.ForceApplySnapshotForTests();
                }
                ui.OpenAddDestinationOverlay();
                CheckTitle("仮想マイクを追加");
                ui.OpenReselectDestinationOverlay(id);
                CheckTitle("機器を選ぶ");
                Assert.IsTrue(ui.AddDestination(new("e", "Headphones", DestinationKind.Ear, true)).Succeeded);
                int v = ui.AddDestination(new("v", "Input", DestinationKind.VirtualMic, true)).ExistingId!.Value;
                ui.OpenReselectDestinationOverlay(id);
                CheckTitle("送り先を選び直す");
                var mic = win.GetDestHeaderForTests(v)!;
                Assert.Contains("マイク（入力）", (string)mic.ToolTip);
                var monitor = ui.GetSnapshot().Destinations[0];
                string name = DestinationHeaderControl.BuildAccessibleName(monitor, false);
                Assert.DoesNotContain("モニター出力、モニター出力", name);
                Assert.Contains("自分で聴く：Headphones", name);
                var renamed = monitor with { Target = monitor.Target with { DeviceName = "New" } };
                header.Update(renamed, false, false, []);
                Assert.IsTrue(FindAllTextBlocks(header).Any(t => t.Text == "自分で聴く：New"));
                header.Update(monitor, false, false, []);
                StaTestRunner.RenderWindowOffscreen(win, 540, 600,
                    Environment.GetEnvironmentVariable(ScreenshotEnvVar), "monitor-540-double.png");
                Assert.IsTrue(win.TableFrameContainer.ActualHeight >= win.CornerCell.ActualHeight);
                Assert.AreEqual("音源（取り込む音）↓", win.SourceAxisLabel.Text);
                Assert.AreEqual("送り先（届ける先）→", win.DestinationAxisLabel.Text);
                foreach (var label in new[] { win.SourceAxisLabel, win.DestinationAxisLabel })
                {
                    Assert.AreEqual(label.Text[..^1], AutomationProperties.GetName(label));
                    Assert.IsTrue(label.ActualWidth > 0 && label.ActualWidth < win.CornerCell.ActualWidth);
                }
                Assert.IsTrue(win.SourceAxisLabel.TranslatePoint(new Point(0, win.SourceAxisLabel.ActualHeight), win.CornerCell).Y
                    <= win.DestinationAxisLabel.TranslatePoint(new Point(), win.CornerCell).Y);
                foreach (var (control, text) in new[] { (header, "自分で聴く：Headphones"), (mic, "通話・配信アプリのマイクに選ぶ") })
                {
                    var detail = FindAllTextBlocks(control).Single(t => t.Text == text);
                    Assert.IsTrue(detail.ActualHeight > 0);
                    Assert.IsTrue(detail.TranslatePoint(new Point(0, detail.ActualHeight), control).Y <= control.ActualHeight);
                }
            }
            finally { win.Close(); }
        });
    }

    [TestMethod]
    public void MonitorColorsFollowThemeAndListeningWarningMutePriority()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            var ui = demo.Controller;
            int row = ui.AddMicrophoneSource(new Microphone("m", "Mic")).ExistingId!.Value;
            var win = new MainWindow(ui, isDemoMode: true, ownsController: false);
            win.StopPollingForTests();
            try
            {
                win.ForceApplySnapshotForTests();
                var snap = ui.GetSnapshot();
                var ear = snap.Destinations.Single();
                var header = win.GetDestHeaderForTests(ear.Id)!;
                var cell = win.GetCellForTests(row, ear.Id)!;
                var muted = snap.Cells[(row, ear.Id)];
                void Show(CellSnapshot state, DestinationSnapshot dest) =>
                    cell.Update(state, "Mic", dest.Name, snap.Sources.Single(), dest, false);
                var ready = ear with { Target = new DestinationTarget(DestinationKind.Ear, "e", false), NeedsReselect = false, StatusText = null };
                var active = muted with { CellMuted = false, EffectivelyMuted = false };
                static Border RightEdge(Border owner) =>
                    ((DockPanel)owner.Child).Children.OfType<Border>().Single(b => DockPanel.GetDock(b) == Dock.Right);

                foreach (var (theme, head, normal, dim, edge) in new[]
                {
                    (AppThemeMode.Light, "#E3EEFA", "#F3F8FE", "#EEF4FB", "#1557A0"),
                    (AppThemeMode.Dark, "#1D3B5A", "#1A2C40", "#182636", "#76B8FF"),
                    (AppThemeMode.HighContrast, "#000000", "#000000", "#000000", "#FFFFFF")
                })
                {
                    win.ApplyTheme(theme);
                    header.Update(ear, false, false, []);
                    Show(muted, ear);
                    Assert.AreEqual(new Thickness(0, 0, 0, 1), header.BorderThickness);
                    Assert.AreSame(win.FindResource("EdgeBrush"), header.BorderBrush);
                    foreach (var strip in new[] { RightEdge(header), RightEdge(cell) })
                    {
                        Assert.AreEqual(3.0, strip.Width);
                        Assert.AreEqual(Visibility.Visible, strip.Visibility);
                        Assert.IsFalse(strip.IsHitTestVisible);
                        Assert.AreSame(win.FindResource("MonitorEdgeBrush"), strip.Background);
                    }
                    Assert.AreEqual(header.BorderThickness, cell.BorderThickness);
                    Assert.AreSame(header.BorderBrush, cell.BorderBrush);
                    Assert.AreSame(win.FindResource("MonitorHeadBrush"), header.Background);
                    Assert.AreSame(win.FindResource("MonitorOffBrush"), cell.Background);
                    if (!SystemParameters.HighContrast)
                    {
                        Assert.AreEqual(ColorConverter.ConvertFromString(head), ((SolidColorBrush)header.Background).Color);
                        Assert.AreEqual(ColorConverter.ConvertFromString(edge), ((SolidColorBrush)RightEdge(cell).Background).Color);
                        Assert.AreEqual(ColorConverter.ConvertFromString(dim), ((SolidColorBrush)cell.Background).Color);
                    }
                    if (theme == AppThemeMode.HighContrast || SystemParameters.HighContrast)
                    {
                        Assert.AreSame(win.FindResource("HeadBrush"), header.Background);
                        Assert.AreSame(win.FindResource("EdgeBrush"), header.BorderBrush);
                        Assert.AreSame(win.FindResource("OffBrush"), cell.Background);
                    }
                    Show(active, ready);
                    if (!SystemParameters.HighContrast)
                        Assert.AreEqual(ColorConverter.ConvertFromString(normal), ((SolidColorBrush)cell.Background).Color);
                    var lost = ready with { RuntimeState = CaptureState.Lost, NeedsReselect = true, StatusText = "機器がありません" };
                    Show(muted, lost);
                    header.Update(lost, false, false, []);
                    Assert.AreSame(win.FindResource("GoldBrush"), cell.Background);
                    Assert.AreSame(cell.Background, header.Background);
                    Show(muted with { IsListening = true }, lost);
                    Assert.AreSame(win.FindResource("LavBrush"), cell.Background);
                    Show(active, ready with { Kind = DestinationKind.VirtualMic });
                    Assert.AreEqual(Visibility.Collapsed, RightEdge(cell).Visibility);
                    Assert.AreEqual(new Thickness(0, 0, 1, 1), cell.BorderThickness);
                    Assert.AreSame(win.FindResource("EdgeBrush"), cell.BorderBrush);
                }
            }
            finally { win.Close(); }
        });
    }

    [TestMethod]
    public void MonitorHeaderOffersSelectionAndClearButRejectsDelete()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            var ui = demo.Controller;
            var window = new MainWindow(ui, isDemoMode: true, ownsController: false);
            window.StopPollingForTests();
            try
            {
                window.ForceApplySnapshotForTests();
                int id = ui.GetSnapshot().Destinations.Single().Id;
                var header = window.GetDestHeaderForTests(id)!;
                MenuItem ClearItem()
                {
                    var items = header.BuildMenu()!.Items.OfType<MenuItem>().ToList();
                    Assert.IsFalse(items.Any(item => item.Header.ToString()!.Contains("削除")));
                    return items.Single(item => (string)item.Header == "機器の選択を解除（音を止める）");
                }

                Assert.IsFalse(ClearItem().IsEnabled);
                Assert.AreEqual("機器を選ぶ", header.ReselectButton.Content);
                Assert.AreEqual(Visibility.Visible, header.ReselectButton.Visibility);
                Assert.AreEqual(Visibility.Visible, window.EmptyTableHint.Visibility);
                Assert.IsTrue(window.TryHandleRegionTab(window.StopAllButton, false, ui.GetSnapshot()));
                Assert.AreSame(window.AddSourceButton, window.LastRegionTabTargetForTests);

                var monitorFocus = new FocusTarget(FocusArea.DestinationHeader, id);
                ui.SetFocus(monitorFocus);
                window.ForceApplySnapshotForTests();
                Assert.AreEqual(monitorFocus, window.ResolveTableEntryFocus(ui.GetSnapshot()));

                Assert.IsTrue(ui.AddDestination(new OutputDeviceInfo("ear", "Ear", DestinationKind.Ear, true)).Succeeded);
                window.ForceApplySnapshotForTests();
                Assert.IsTrue(window.DispatchKeyDown(Key.Delete, ctrl: false, shift: false, header));
                Assert.Contains("モニター出力の列は削除できません", window.FooterNoticeTextForTests.Text);
                Assert.AreEqual("ear", ui.GetSnapshot().Destinations.Single().Target.DeviceId);
                var clear = ClearItem();
                Assert.IsTrue(clear.IsEnabled);
                clear.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.AreEqual("モニター出力の機器の選択を解除しました", window.FooterNoticeTextForTests.Text);
                Assert.AreEqual(DestinationTarget.Unassigned(DestinationKind.Ear, null), ui.GetSnapshot().Destinations.Single().Target);
                Assert.IsFalse(ClearItem().IsEnabled);
            }
            finally { window.Close(); }
        });
    }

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
            int vAId = snap.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;
            int vBId = snap.Destinations.Last().Id;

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
            Assert.IsTrue(bigDemo.Controller.AddDestination(new OutputDeviceInfo("e-1", "モニター出力", DestinationKind.Ear, true)).Succeeded);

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
                dstIds[j + 1] = demo.Controller.AddDestination(new OutputDeviceInfo($"v-{j + 1}", $"通話 {j + 1} へ", DestinationKind.VirtualMic, true)).ExistingId!.Value;
            dstIds[0] = demo.Controller.AddDestination(new OutputDeviceInfo("e-1", "モニター出力", DestinationKind.Ear, true)).ExistingId!.Value;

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
            int ear = demo.Controller.AddDestination(new OutputDeviceInfo("e1", "モニター出力", DestinationKind.Ear, true)).ExistingId!.Value;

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
            int v1 = snap0.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;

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
    public void ThemeSettingSwitchRestoreSaveFailurePresetIndependenceSystemTrackingHighContrastKeyboardAndAccessibility()
    {
        StaTestRunner.Run(() =>
        {
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HwSoundMix-ui-theme-test", Guid.NewGuid().ToString("N"));
            string settingsPath = System.IO.Path.Combine(tempDir, "settings.json");

            try
            {
                var fakeSystem = new FakeSystemThemeReader
                {
                    IsHighContrast = false,
                    IsAppsUseDarkTheme = false,
                    TextScaleFactor = 1.0
                };
                var fileStore = new LocalFileAppSettingsStore(settingsPath);

                // 1. Default is System (follows fakeSystem Light), live switch Light/Dark/System affects window, Settings, and menus without touching audio/listening/presets!
                using (var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false))
                {
                    demo.Controller.StartSend();
                    Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
                    AppSnapshot snap0 = demo.Controller.GetSnapshot();
                    int callBId = snap0.Sources[2].Id;
                    int vAId = snap0.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;
                    Assert.IsTrue(demo.Controller.ToggleListenCell(callBId, vAId).Succeeded);
                    demo.Controller.OpenSettingsOverlay();

                    var win = new MainWindow(
                        demo.Controller,
                        isDemoMode: true,
                        ownsController: false,
                        onShutdownRequestedAsync: null,
                        powerNotificationRegistrar: null,
                        settingsStore: fileStore,
                        initialThemePreference: null,
                        systemThemeReader: fakeSystem);
                    win.StopPollingForTests();
                    win.AllowFocusSyncForTests = true;
                    win.ForceApplySnapshotForTests();

                    Assert.AreEqual(ThemePreference.System, win.CurrentThemePreference);
                    Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);
                    Assert.AreEqual(Color.FromRgb(0xEE, 0xF2, 0xF6), ((SolidColorBrush)win.Resources["BgBrush"]).Color);

                    // Accessibility: RadioButton control type, name, IsSelected, PositionInSet (1..3), SizeOfSet (3)
                    RadioButton rbSystem = win.OverlayThemeButtonsForTests[ThemePreference.System];
                    RadioButton rbLight = win.OverlayThemeButtonsForTests[ThemePreference.Light];
                    RadioButton rbDark = win.OverlayThemeButtonsForTests[ThemePreference.Dark];

                    RadioButton[] radios = [rbSystem, rbLight, rbDark];
                    string[] labels = ["システム", "ライト", "ダーク"];
                    for (int i = 0; i < radios.Length; i++)
                    {
                        AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(radios[i]);
                        Assert.AreEqual(AutomationControlType.RadioButton, peer.GetAutomationControlType());
                        Assert.Contains("表示モード", peer.GetName());
                        Assert.Contains(labels[i], peer.GetName());
                        Assert.AreEqual(i + 1, peer.GetPositionInSet());
                        Assert.AreEqual(3, peer.GetSizeOfSet());
                        var sel = peer.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider;
                        Assert.IsNotNull(sel);
                        Assert.AreEqual(i == 0, sel.IsSelected);
                    }

                    // Switch to Dark via UI selection -> reflects immediately on window, Settings, and ContextMenus; audio/listening/preset unchanged!
                    win.SelectThemePreference(ThemePreference.Dark, focusOption: true);
                    Assert.AreEqual(ThemePreference.Dark, win.CurrentThemePreference);
                    Assert.AreEqual(AppThemeMode.Dark, win.CurrentEffectiveTheme);
                    Assert.AreEqual(Color.FromRgb(0x10, 0x15, 0x1D), ((SolidColorBrush)win.Resources["BgBrush"]).Color);
                    ContextMenu darkMenu = win.BuildPresetPickerMenu();
                    Assert.AreEqual(Color.FromRgb(0x1B, 0x24, 0x30), ((SolidColorBrush)darkMenu.FindResource("PaperBrush")).Color);
                    Assert.IsTrue(rbDark.IsChecked == true);
                    Assert.IsTrue(((ISelectionItemProvider)UIElementAutomationPeer.CreatePeerForElement(rbDark).GetPattern(PatternInterface.SelectionItem)!).IsSelected);
                    Assert.IsFalse(((ISelectionItemProvider)UIElementAutomationPeer.CreatePeerForElement(rbSystem).GetPattern(PatternInterface.SelectionItem)!).IsSelected);

                    AppSnapshot afterDark = demo.Controller.GetSnapshot();
                    Assert.AreEqual(AppMode.Sending, afterDark.Mode);
                    Assert.AreEqual(new ListeningTarget(ListeningKind.Cell, callBId, vAId), afterDark.Listening);
                    Assert.AreEqual("座談会", afterDark.PresetName);

                    // Switch to Light -> reflects immediately on window and ContextMenus
                    win.SelectThemePreference(ThemePreference.Light, focusOption: true);
                    Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);
                    Assert.AreEqual(Color.FromRgb(0xEE, 0xF2, 0xF6), ((SolidColorBrush)win.Resources["BgBrush"]).Color);
                    ContextMenu lightMenu = win.BuildPresetSaveMenu();
                    Assert.AreEqual(Color.FromRgb(0xFF, 0xFF, 0xFF), ((SolidColorBrush)lightMenu.FindResource("PaperBrush")).Color);

                    // 2. Preset independence: Save preset while Dark, switch to Light, Load preset -> theme stays Light!
                    win.SelectThemePreference(ThemePreference.Dark);
                    Assert.IsTrue(demo.Controller.SavePresetAsync("テスト案").Wait(5_000));
                    win.SelectThemePreference(ThemePreference.Light);
                    Assert.IsTrue(demo.Controller.LoadPresetAsync("テスト案").Wait(5_000));
                    win.ForceApplySnapshotForTests();
                    Assert.AreEqual(ThemePreference.Light, win.CurrentThemePreference);
                    Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);

                    // 3. System tracking ONLY when System is selected
                    demo.Controller.OpenSettingsOverlay();
                    win.ForceApplySnapshotForTests();

                    // Light ignores Windows dark toggle
                    fakeSystem.IsAppsUseDarkTheme = true;
                    win.HandleSystemPreferenceChanged();
                    Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);

                    // Dark ignores Windows light toggle
                    win.SelectThemePreference(ThemePreference.Dark);
                    fakeSystem.IsAppsUseDarkTheme = false;
                    win.HandleSystemPreferenceChanged();
                    Assert.AreEqual(AppThemeMode.Dark, win.CurrentEffectiveTheme);

                    // System follows Windows dark/light changes live
                    win.SelectThemePreference(ThemePreference.System);
                    Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);
                    fakeSystem.IsAppsUseDarkTheme = true;
                    win.HandleSystemPreferenceChanged();
                    Assert.AreEqual(AppThemeMode.Dark, win.CurrentEffectiveTheme);
                    fakeSystem.IsAppsUseDarkTheme = false;
                    win.HandleSystemPreferenceChanged();
                    Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);

                    // 4. High Contrast priority over System, Light, AND Dark + HC-to-HC palette refresh + notice + restoration!
                    foreach (ThemePreference pref in new[] { ThemePreference.System, ThemePreference.Light, ThemePreference.Dark })
                    {
                        win.SelectThemePreference(pref);
                        fakeSystem.IsHighContrast = true;
                        win.HandleSystemPreferenceChanged();
                        Assert.AreEqual(AppThemeMode.HighContrast, win.CurrentEffectiveTheme, $"HC must override {pref}");
                        Assert.AreEqual(Visibility.Visible, win.OverlayHighContrastNoteForTests!.Visibility);

                        // Switching between two High Contrast palettes (IsHighContrast stays true) MUST still re-apply theme resources!
                        int appliesBeforeHcSwitch = win.ThemeApplyCountForTests;
                        win.HandleSystemPreferenceChanged();
                        Assert.AreEqual(appliesBeforeHcSwitch + 1, win.ThemeApplyCountForTests, "HC-to-HC color change must refresh brushes.");

                        fakeSystem.IsHighContrast = false;
                        win.HandleSystemPreferenceChanged();
                        AppThemeMode expectedRestored = pref == ThemePreference.Dark ? AppThemeMode.Dark : AppThemeMode.Light;
                        Assert.AreEqual(expectedRestored, win.CurrentEffectiveTheme, $"Disabling HC must restore {pref}");
                        Assert.AreEqual(Visibility.Collapsed, win.OverlayHighContrastNoteForTests!.Visibility);
                    }

                    // 5. Keyboard navigation: Tab moves AutoReduce -> ThemeGroup -> Close -> StopAll; Arrows select & wrap; repeat swallowed; Ctrl+Shift+S stops all!
                    demo.Controller.CloseOverlay();
                    demo.Controller.StartSend();
                    Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
                    demo.Controller.OpenSettingsOverlay();
                    win.ForceApplySnapshotForTests();
                    win.SelectThemePreference(ThemePreference.System);

                    Assert.AreSame(win.OverlayAutoReduceButtonForTests, win.ResolveFocusElementForSnapshot(demo.Controller.GetSnapshot()));
                    Assert.IsTrue(win.DispatchKeyDown(Key.Tab, ctrl: false, shift: false, win.OverlayAutoReduceButtonForTests));
                    Assert.AreEqual(FocusArea.OverlayThemeGroup, demo.Controller.GetSnapshot().Focus.Area);
                    Assert.AreSame(win.OverlayThemeButtonsForTests[ThemePreference.System], win.ResolveFocusElementForSnapshot(demo.Controller.GetSnapshot()));

                    // Arrow Right: System -> Light -> Dark -> System; repeat ignored
                    Assert.IsTrue(win.DispatchKeyDown(Key.Right, ctrl: false, shift: false, win.OverlayThemeButtonsForTests[ThemePreference.System], isRepeat: true));
                    Assert.AreEqual(ThemePreference.System, win.CurrentThemePreference);
                    Assert.IsTrue(win.DispatchKeyDown(Key.Right, ctrl: false, shift: false, win.OverlayThemeButtonsForTests[ThemePreference.System]));
                    Assert.AreEqual(ThemePreference.Light, win.CurrentThemePreference);
                    Assert.IsTrue(win.DispatchKeyDown(Key.Right, ctrl: false, shift: false, win.OverlayThemeButtonsForTests[ThemePreference.Light]));
                    Assert.AreEqual(ThemePreference.Dark, win.CurrentThemePreference);
                    Assert.IsTrue(win.DispatchKeyDown(Key.Right, ctrl: false, shift: false, win.OverlayThemeButtonsForTests[ThemePreference.Dark]));
                    Assert.AreEqual(ThemePreference.System, win.CurrentThemePreference);
                    Assert.IsTrue(win.DispatchKeyDown(Key.Left, ctrl: false, shift: false, win.OverlayThemeButtonsForTests[ThemePreference.System]));
                    Assert.AreEqual(ThemePreference.Dark, win.CurrentThemePreference);

                    // Tab from Theme option -> Close -> StopSend -> StopAll
                    Assert.IsTrue(win.DispatchKeyDown(Key.Tab, ctrl: false, shift: false, win.OverlayThemeButtonsForTests[ThemePreference.Dark]));
                    Assert.AreEqual(FocusArea.OverlayCloseButton, demo.Controller.GetSnapshot().Focus.Area);
                    Assert.IsTrue(win.DispatchKeyDown(Key.Tab, ctrl: false, shift: false, win.OverlayCloseButton));
                    Assert.AreEqual(FocusArea.StopSendingButton, demo.Controller.GetSnapshot().Focus.Area);
                    Assert.IsTrue(win.DispatchKeyDown(Key.Tab, ctrl: false, shift: false, win.StopSendButton));
                    Assert.AreEqual(FocusArea.StopAllButton, demo.Controller.GetSnapshot().Focus.Area);

                    // Ctrl+Shift+S from Theme radio option stops all immediately while keeping Settings open
                    Assert.IsTrue(win.DispatchKeyDown(Key.S, ctrl: true, shift: true, win.OverlayThemeButtonsForTests[ThemePreference.Dark]));
                    Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
                    Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);
                    Assert.IsTrue(demo.Controller.GetSnapshot().Overlay.IsOpen);

                    Assert.IsTrue(win.WaitForSettingsSave(TimeSpan.FromSeconds(5)));
                    StaTestRunner.PumpDispatcher();
                    win.Close();
                }

                // 6. Restart restoration from saved settings.json (last saved was Dark!)
                using (var demo2 = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false))
                {
                    var reopenedWin = new MainWindow(
                        demo2.Controller,
                        isDemoMode: true,
                        ownsController: false,
                        onShutdownRequestedAsync: null,
                        powerNotificationRegistrar: null,
                        settingsStore: new LocalFileAppSettingsStore(settingsPath),
                        initialThemePreference: null,
                        systemThemeReader: fakeSystem);
                    reopenedWin.StopPollingForTests();
                    Assert.AreEqual(ThemePreference.Dark, reopenedWin.CurrentThemePreference);
                    Assert.AreEqual(AppThemeMode.Dark, reopenedWin.CurrentEffectiveTheme);
                    Assert.AreEqual(Color.FromRgb(0x10, 0x15, 0x1D), ((SolidColorBrush)reopenedWin.Resources["BgBrush"]).Color);
                    reopenedWin.Close();
                }

                // 7. Corrupt settings file falls back cleanly to System on startup
                File.WriteAllText(settingsPath, "{broken", Encoding.UTF8);
                using (var demo3 = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false))
                {
                    var fallbackWin = new MainWindow(
                        demo3.Controller,
                        isDemoMode: true,
                        ownsController: false,
                        onShutdownRequestedAsync: null,
                        powerNotificationRegistrar: null,
                        settingsStore: new LocalFileAppSettingsStore(settingsPath),
                        initialThemePreference: null,
                        systemThemeReader: fakeSystem);
                    fallbackWin.StopPollingForTests();
                    Assert.AreEqual(ThemePreference.System, fallbackWin.CurrentThemePreference);
                    fallbackWin.Close();
                }

                // 8. Save failure still changes display, shows sanitized notice without file path, and clears on next success!
                var flakyStore = new FlakyAppSettingsStore
                {
                    ThrowOnSave = new IOException(@"Access to C:\Users\secret\HwSoundMix\settings.json denied")
                };
                using (var demo4 = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false))
                {
                    demo4.Controller.OpenSettingsOverlay();
                    var errWin = new MainWindow(
                        demo4.Controller,
                        isDemoMode: true,
                        ownsController: false,
                        onShutdownRequestedAsync: null,
                        powerNotificationRegistrar: null,
                        settingsStore: flakyStore,
                        initialThemePreference: null,
                        systemThemeReader: fakeSystem);
                    errWin.StopPollingForTests();
                    errWin.ForceApplySnapshotForTests();

                    errWin.SelectThemePreference(ThemePreference.Dark);
                    Assert.AreEqual(ThemePreference.Dark, errWin.CurrentThemePreference);
                    Assert.AreEqual(AppThemeMode.Dark, errWin.CurrentEffectiveTheme);
                    Assert.IsTrue(errWin.WaitForSettingsSave(TimeSpan.FromSeconds(5)));
                    StaTestRunner.PumpDispatcher();
                    Assert.AreEqual(Visibility.Visible, errWin.OverlayThemeErrorBannerForTests!.Visibility);
                    string? notice = errWin.ThemeSaveErrorNoticeForTests;
                    Assert.IsNotNull(notice);
                    Assert.Contains("保存できませんでした", notice);
                    Assert.DoesNotContain("secret", notice);
                    Assert.DoesNotContain(@"C:\", notice);
                    Assert.DoesNotContain("settings.json", notice);
                    Assert.AreEqual(notice, errWin.LastPoliteAnnouncementForTests);

                    flakyStore.ThrowOnSave = null;
                    errWin.SelectThemePreference(ThemePreference.Light);
                    Assert.IsTrue(errWin.WaitForSettingsSave(TimeSpan.FromSeconds(5)));
                    StaTestRunner.PumpDispatcher();
                    Assert.IsNull(errWin.ThemeSaveErrorNoticeForTests);
                    Assert.AreEqual(Visibility.Collapsed, errWin.OverlayThemeErrorBannerForTests!.Visibility);
                    errWin.Close();
                }

                // 9. DemoRuntime isolates settings inside temp folder and cleans up on Dispose!
                string demoTempRoot;
                using (var isolatedDemo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false))
                {
                    demoTempRoot = isolatedDemo.TempRootDirForTests;
                    isolatedDemo.SettingsStore.Save(new AppSettingsData(ThemePreference.Dark));
                    Assert.IsTrue(File.Exists(System.IO.Path.Combine(demoTempRoot, "settings.json")));
                }
                Assert.IsFalse(Directory.Exists(demoTempRoot));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        });
    }

    private sealed class FakeSystemThemeReader : ISystemThemeReader
    {
        public bool IsHighContrast { get; set; }
        public bool IsAppsUseDarkTheme { get; set; }
        public double TextScaleFactor { get; set; } = 1.0;
    }

    private sealed class FlakyAppSettingsStore : IAppSettingsStore
    {
        private AppSettingsData saved = AppSettingsData.Default;
        public Exception? ThrowOnSave { get; set; }
        public AppSettingsData Load() => saved;
        public void Save(AppSettingsData settings)
        {
            if (ThrowOnSave is not null)
                throw ThrowOnSave;
            saved = settings;
        }
    }

    [TestMethod]
    public void SlowSettingsSaveNeverBlocksEmergencyStopsAndCoalescesToLatest()
    {
        StaTestRunner.Run(() =>
        {
            var saveEntered = new ManualResetEventSlim(false);
            var saveRelease = new ManualResetEventSlim(false);
            var savedHistory = new List<ThemePreference>();
            int saveCalls = 0;

            var blockingStore = new BlockingAppSettingsStore(data =>
            {
                int n = Interlocked.Increment(ref saveCalls);
                if (n == 1)
                {
                    saveEntered.Set();
                    saveRelease.Wait();
                }
                lock (savedHistory)
                    savedHistory.Add(data.Theme);
            });

            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            demo.Controller.OpenSettingsOverlay();

            var win = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                powerNotificationRegistrar: null,
                settingsStore: blockingStore);
            win.StopPollingForTests();
            win.ForceApplySnapshotForTests();

            try
            {
                // 1. Trigger a theme change whose disk write is blocked -> UI thread returns immediately!
                win.SelectThemePreference(ThemePreference.Light);
                Assert.IsTrue(saveEntered.Wait(5_000), "Background save worker must enter Save().");
                Assert.IsFalse(win.WaitForSettingsSave(TimeSpan.FromMilliseconds(20)), "Save must still be blocked.");

                // 2. While save is STILL blocked: [送信を停止] completes immediately!
                InvokeButton(win.StopSendButton);
                Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStoppingSend, 5_000));

                // 3. While save is STILL blocked: [すべて停止] completes immediately!
                InvokeButton(win.StopAllButton);
                Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Stopped && !demo.Controller.GetSnapshot().IsStopping, 5_000));

                // 4. While save is STILL blocked: Ctrl+Shift+S stops Sending immediately!
                demo.Controller.CloseOverlay();
                demo.Controller.StartSend();
                Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));
                demo.Controller.OpenSettingsOverlay();
                win.ForceApplySnapshotForTests();

                Assert.IsTrue(win.DispatchKeyDown(Key.S, ctrl: true, shift: true, win.OverlayThemeButtonsForTests[ThemePreference.Light]));
                Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Stopped && !demo.Controller.GetSnapshot().IsStopping, 5_000));

                // 5. Coalesce rapid updates while blocked -> only latest (Dark) is written after release!
                win.SelectThemePreference(ThemePreference.Dark);
                win.SelectThemePreference(ThemePreference.System);
                win.SelectThemePreference(ThemePreference.Dark);
            }
            finally
            {
                saveRelease.Set();
            }

            Assert.IsTrue(win.WaitForSettingsSave(TimeSpan.FromSeconds(5)));
            Assert.HasCount(2, savedHistory);
            Assert.AreEqual(ThemePreference.Light, savedHistory[0]);
            Assert.AreEqual(ThemePreference.Dark, savedHistory[1]);
            win.Close();
        });
    }

    [TestMethod]
    public void StaleSaveResultQueuedOnDispatcherNeverOverwritesNewerSelectionNotice()
    {
        StaTestRunner.Run(() =>
        {
            var secondSaveEntered = new ManualResetEventSlim(false);
            var secondSaveRelease = new ManualResetEventSlim(false);
            int callNo = 0;

            var store = new BlockingAppSettingsStore(data =>
            {
                int n = Interlocked.Increment(ref callNo);
                if (n == 1)
                    throw new IOException("first save fails");
                if (n == 2)
                {
                    secondSaveEntered.Set();
                    secondSaveRelease.Wait();
                }
            });

            using var demo = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
            demo.Controller.OpenSettingsOverlay();

            var win = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                powerNotificationRegistrar: null,
                settingsStore: store);
            win.StopPollingForTests();
            win.ForceApplySnapshotForTests();

            try
            {
                // 1. First selection (Light) fails and queues a Dispatcher callback (NOT yet pumped).
                win.SelectThemePreference(ThemePreference.Light);
                Assert.IsTrue(win.WaitForSettingsSave(TimeSpan.FromSeconds(5)));

                // 2. Before Dispatcher processes the stale failure, user selects Dark (save #2 is in-flight).
                win.SelectThemePreference(ThemePreference.Dark);
                Assert.IsTrue(secondSaveEntered.Wait(5_000));

                // 3. Now Dispatcher runs the queued stale failure callback from Light!
                //    Because Dark is now the active selection, the stale failure MUST NOT appear.
                StaTestRunner.PumpDispatcher();
                Assert.IsNull(win.ThemeSaveErrorNoticeForTests, "Stale failure from an older selection must not show after a newer selection.");
                Assert.AreEqual(Visibility.Collapsed, win.OverlayThemeErrorBannerForTests!.Visibility);
            }
            finally
            {
                secondSaveRelease.Set();
            }

            Assert.IsTrue(win.WaitForSettingsSave(TimeSpan.FromSeconds(5)));
            StaTestRunner.PumpDispatcher();
            Assert.IsNull(win.ThemeSaveErrorNoticeForTests);

            // 4. Reverse direction: after a newer failing selection displays its error, a stale success from an older generation MUST NOT clear it!
            int callNo2 = 0;
            var failOnSecond = new BlockingAppSettingsStore(_ =>
            {
                if (Interlocked.Increment(ref callNo2) == 2)
                    throw new IOException("second save fails");
            });

            var win2 = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                powerNotificationRegistrar: null,
                settingsStore: failOnSecond);
            win2.StopPollingForTests();
            win2.ForceApplySnapshotForTests();

            win2.SelectThemePreference(ThemePreference.Light); // gen 1 -> succeeds
            Assert.IsTrue(win2.WaitForSettingsSave(TimeSpan.FromSeconds(5)));
            StaTestRunner.PumpDispatcher();

            win2.SelectThemePreference(ThemePreference.Dark); // gen 2 -> fails
            Assert.IsTrue(win2.WaitForSettingsSave(TimeSpan.FromSeconds(5)));
            StaTestRunner.PumpDispatcher();
            Assert.IsNotNull(win2.ThemeSaveErrorNoticeForTests);
            Assert.AreEqual(Visibility.Visible, win2.OverlayThemeErrorBannerForTests!.Visibility);

            // Simulate delayed stale success for gen 1 arriving after gen 2's error is shown.
            win2.ApplySettingsSaveResult(generation: 1, succeeded: true);
            Assert.IsNotNull(win2.ThemeSaveErrorNoticeForTests, "Stale success from an older generation must not clear a newer failure notice.");
            Assert.AreEqual(Visibility.Visible, win2.OverlayThemeErrorBannerForTests!.Visibility);

            win2.Close();
            win.Close();
        });
    }

    [TestMethod]
    public void MenuActualTemplateRenderingHighlightSubmenuLongListScrollAndEmergencyStop()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            // Seed 30 presets to verify long menu list scrolling!
            for (int i = 1; i <= 30; i++)
                Assert.IsTrue(demo.Controller.SavePresetAsync($"プリセット {i:D2}").Wait(5_000));

            demo.Controller.StartSend();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Sending && !demo.Controller.GetSnapshot().IsStarting, 5_000));

            var win = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            win.StopPollingForTests();
            win.ApplyTheme(AppThemeMode.HighContrast, 1.0);
            win.ForceApplySnapshotForTests();

            // 1. Verify DestinationHeader menu real ControlTemplate in High Contrast:
            //    normal background/foreground, highlighted background+border+foreground+SubArrow, and submenu items!
            int vAId = demo.Controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;
            DestinationHeaderControl dh = win.GetDestHeaderForTests(vAId)!;
            ContextMenu destMenu = dh.BuildMenu()!;
            destMenu.Resources.MergedDictionaries.Add(win.Resources);

            MenuItem targetAppMenu = destMenu.Items.OfType<MenuItem>().First(mi => (string)mi.Header == "相手のアプリを指定");
            MenuItem renameItem = destMenu.Items.OfType<MenuItem>().First(mi => ((string)mi.Header).StartsWith("名前の変更"));

            // Highlight targetAppMenu and measure/arrange ContextMenu directly as its own root visual!
            SetMenuItemHighlightedForTests(targetAppMenu, true);

            destMenu.Measure(new Size(340, 420));
            destMenu.Arrange(new Rect(0, 0, Math.Max(220, destMenu.DesiredSize.Width), destMenu.DesiredSize.Height));
            destMenu.UpdateLayout();

            Border? menuFrame = FindVisualDescendant<Border>(destMenu);
            Assert.IsNotNull(menuFrame);
            Assert.AreEqual(Color.FromRgb(0x00, 0x00, 0x00), ((SolidColorBrush)menuFrame.Background).Color);

            // Unhighlighted item: transparent over black menu, white foreground
            Border? normalBd = FindVisualDescendant<Border>(renameItem, "Bd");
            Assert.IsNotNull(normalBd);
            Assert.AreEqual(Brushes.Transparent, normalBd.Background);
            Assert.AreEqual(Color.FromRgb(0xFF, 0xFF, 0xFF), ((SolidColorBrush)renameItem.Foreground).Color);

            // Highlighted submenu header item: cyan background (#1AEBFF) + white border (#FFFFFF) + black text & SubArrow (#000000)!
            Border? hiBd = FindVisualDescendant<Border>(targetAppMenu, "Bd");
            TextBlock? subArrow = FindVisualDescendant<TextBlock>(targetAppMenu, "SubArrow");
            Assert.IsNotNull(hiBd);
            Assert.IsNotNull(subArrow);
            Assert.AreEqual(MenuItemRole.SubmenuHeader, targetAppMenu.Role);
            Assert.AreEqual(Visibility.Visible, subArrow.Visibility);
            Assert.AreEqual(Color.FromRgb(0x1A, 0xEB, 0xFF), ((SolidColorBrush)hiBd.Background).Color);
            Assert.AreEqual(Color.FromRgb(0xFF, 0xFF, 0xFF), ((SolidColorBrush)hiBd.BorderBrush).Color);
            Assert.AreEqual(Color.FromRgb(0x00, 0x00, 0x00), ((SolidColorBrush)targetAppMenu.Foreground).Color);
            Assert.AreEqual(Color.FromRgb(0x00, 0x00, 0x00), ((SolidColorBrush)subArrow.Foreground).Color);

            // Submenu contains "指定しない" + app items, with CheckMark visible on selected target app!
            List<MenuItem> subItems = targetAppMenu.Items.OfType<MenuItem>().ToList();
            Assert.IsGreaterThanOrEqualTo(3, subItems.Count);
            MenuItem checkedSubItem = subItems.First(mi => mi.IsChecked);
            Assert.AreEqual("通話Aの声", (string)checkedSubItem.Header);

            // 2. Verify checked MenuItem checkmark color switches cleanly to MenuHighlightFgBrush when highlighted!
            ContextMenu presetMenu = win.BuildPresetPickerMenu();
            MenuItem checkedPreset = presetMenu.Items.OfType<MenuItem>().First(mi => mi.IsChecked);
            SetMenuItemHighlightedForTests(checkedPreset, true);

            presetMenu.Measure(new Size(340, 420));
            presetMenu.Arrange(new Rect(0, 0, Math.Max(220, presetMenu.DesiredSize.Width), Math.Min(420, presetMenu.DesiredSize.Height)));
            presetMenu.UpdateLayout();

            TextBlock? checkMark = FindVisualDescendant<TextBlock>(checkedPreset, "CheckMark");
            Assert.IsNotNull(checkMark);
            Assert.AreEqual(Visibility.Visible, checkMark.Visibility);
            Assert.AreEqual(Color.FromRgb(0x00, 0x00, 0x00), ((SolidColorBrush)checkMark.Foreground).Color);

            // 3. Long list (30+ presets) scrolls inside ContextMenu's ScrollViewer!
            ScrollViewer? menuScroll = FindVisualDescendant<ScrollViewer>(presetMenu);
            Assert.IsNotNull(menuScroll);
            Assert.IsLessThanOrEqualTo(360.5, menuScroll.ActualHeight);
            Assert.IsGreaterThan(0.0, menuScroll.ScrollableHeight);
            Assert.AreEqual(Visibility.Visible, menuScroll.ComputedVerticalScrollBarVisibility);
            menuScroll.ScrollToEnd();
            presetMenu.UpdateLayout();
            Assert.IsGreaterThan(0.0, menuScroll.VerticalOffset);

            // 4. Emergency stop (Ctrl+Shift+S, including IME) works on menu!
            Assert.IsTrue(SourceHeaderControl.TryHandleMenuEmergencyStop(
                presetMenu, Key.ImeProcessed, ctrl: true, shift: true, () => demo.Controller.StopAll(), Key.S));
            Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000));
            Assert.AreEqual(AppMode.Stopped, demo.Controller.GetSnapshot().Mode);

            win.Close();
        });
    }

    private sealed class BlockingAppSettingsStore(Action<AppSettingsData> onSave) : IAppSettingsStore
    {
        public AppSettingsData Load() => AppSettingsData.Default;
        public void Save(AppSettingsData settings) => onSave(settings);
    }

    private static void SetMenuItemHighlightedForTests(MenuItem item, bool highlighted)
    {
        var prop = typeof(MenuItem).GetProperty("IsHighlighted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        prop!.SetValue(item, highlighted);
    }

    private static T? FindVisualDescendant<T>(DependencyObject root, string? name = null) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && (name is null || typed.Name == name))
                return typed;
            T? nested = FindVisualDescendant<T>(child, name);
            if (nested is not null)
                return nested;
        }
        return null;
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
            demo.Controller.AddDestination(new OutputDeviceInfo("e1", "モニター出力", DestinationKind.Ear, true));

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
                int vAId = s0.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id;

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

                // 8. Settings Overlay (Light & Dark 2x review screenshots)
                demo.Controller.OpenSettingsOverlay();
                FeedLiveAudio(callCLost: true);
                win.ApplyTheme(AppThemeMode.Light, 1.0);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "08-settings.png");

                FeedLiveAudio(callCLost: true);
                win.ApplyTheme(AppThemeMode.Dark, 1.0);
                win.ForceApplySnapshotForTests();
                StaTestRunner.RenderWindowOffscreen(win, 1280, 780, outDir, "08-settings-dark.png");

                win.ApplyTheme(AppThemeMode.Light, 1.0);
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

                // 13. High Contrast with Open Menu (highlighted submenu header + preset checked menu)
                if (!string.IsNullOrWhiteSpace(outDir))
                {
                    DestinationHeaderControl dhMenuOwner = win.GetDestHeaderForTests(vAId)!;
                    ContextMenu hcMenu = dhMenuOwner.BuildMenu()!;
                    hcMenu.Resources.MergedDictionaries.Add(win.Resources);
                    MenuItem hcSubHeader = hcMenu.Items.OfType<MenuItem>().First(mi => (string)mi.Header == "相手のアプリを指定");
                    SetMenuItemHighlightedForTests(hcSubHeader, true);
                    RenderWindowWithOverlayMenuOffscreen(win, hcMenu, left: 320, top: 185, outDir, "13-high-contrast-menu.png");
                }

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
                big.Controller.AddDestination(new OutputDeviceInfo("e-1", "モニター出力", DestinationKind.Ear, true));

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

    private static void RenderWindowWithOverlayMenuOffscreen(
        MainWindow window,
        ContextMenu menu,
        double left,
        double top,
        string outputDirectory,
        string fileName)
    {
        const double width = 1280;
        const double height = 780;
        const double scale = 2.0;

        RenderTargetBitmap baseBmp = StaTestRunner.RenderWindowOffscreen(window, width, height);

        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(menu, TextRenderingMode.Grayscale);
        menu.Measure(new Size(360, 420));
        double menuW = Math.Ceiling(Math.Max(220, menu.DesiredSize.Width));
        double menuH = Math.Ceiling(Math.Min(420, menu.DesiredSize.Height));
        menu.Arrange(new Rect(0, 0, menuW, menuH));
        menu.UpdateLayout();

        var menuBmp = new RenderTargetBitmap(
            (int)Math.Ceiling(menuW * scale),
            (int)Math.Ceiling(menuH * scale),
            96.0 * scale,
            96.0 * scale,
            PixelFormats.Pbgra32);
        menuBmp.Render(menu);

        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.DrawImage(baseBmp, new Rect(0, 0, width, height));
            dc.DrawImage(menuBmp, new Rect(left, top, menuW, menuH));
        }

        var composite = new RenderTargetBitmap(
            (int)Math.Ceiling(width * scale),
            (int)Math.Ceiling(height * scale),
            96.0 * scale,
            96.0 * scale,
            PixelFormats.Pbgra32);
        composite.Render(dv);

        Directory.CreateDirectory(outputDirectory);
        string fullPath = System.IO.Path.Combine(outputDirectory, fileName);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(composite));
        using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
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
            Controller.AddDestination(new OutputDeviceInfo("demo-ear-1", "モニター出力", DestinationKind.Ear, true));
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

    [TestMethod]
    public void Cond12_RealModeVsDemoMode_EarOverlapAdvisory_WaitStatesAndAccessibility()
    {
        StaTestRunner.Run(() =>
        {
            // 1. Real mode (isDemoMode: false, real non-placeholder destinations) vs Demo mode distinction.
            var earInfo = new OutputDeviceInfo("{0.0.0.00000000}.{ear-real-1}", "ヘッドホン", DestinationKind.Ear, IsPlaceholder: false);
            var vmicInfo = new OutputDeviceInfo(
                DestinationValidator.VirtualMicDeviceId,
                DestinationValidator.VirtualMicDisplayName,
                DestinationKind.VirtualMic,
                IsPlaceholder: false);

            var destCatalog = new ScriptedDestinationCatalog
            {
                Playbacks = [earInfo],
                VirtualMics = [] // Initially missing virtual mic -> verifies exact NotFound message!
            };

            var enteredPreparing = new ManualResetEventSlim(false);
            var toWaitCapture = new ManualResetEventSlim(false);
            var enteredWaitCapture = new ManualResetEventSlim(false);
            var toRunning = new ManualResetEventSlim(false);
            var enteredRunning = new ManualResetEventSlim(false);

            var outputFactory = new ScriptedLiveOutputFactory(
                createEar: () => new ScriptedTestLiveOutput(ctx =>
                {
                    ctx.MarkRunningAndSignalStart();
                    ctx.StopWaitHandle.WaitOne();
                    return StopResult.Success;
                }),
                createVirtualMic: () => new ScriptedTestLiveOutput(ctx =>
                {
                    enteredPreparing.Set();
                    toWaitCapture.Wait();
                    if (!ctx.ShouldContinue()) return StopResult.Success;

                    ctx.SetWaitingForCapture();
                    enteredWaitCapture.Set();
                    toRunning.Wait();
                    if (!ctx.ShouldContinue()) return StopResult.Success;

                    ctx.MarkRunningAndSignalStart();
                    enteredRunning.Set();
                    ctx.StopWaitHandle.WaitOne();
                    return StopResult.Success;
                }));

            using var realController = new AppController(
                new DemoCaptureFactory(autoFeedAudio: false),
                outputFactory,
                new DemoSourceCatalog(),
                destCatalog,
                new InMemoryPresetStoreForUi());

            var realWin = new MainWindow(realController, isDemoMode: false, ownsController: false);
            realWin.StopPollingForTests();
            realWin.ApplyTheme(AppThemeMode.Light, 1.0);

            try
            {
                // Real mode title and info strip MUST NOT show Demo or Placeholder badges!
                Assert.DoesNotContain("見本モード", realWin.Title);
                Assert.AreEqual(Visibility.Collapsed, realWin.InfoStripBannerForTests.Visibility);
                Assert.AreEqual(Visibility.Collapsed, realWin.DemoBadgeTextForTests.Visibility);
                Assert.AreEqual(Visibility.Collapsed, realWin.PlaceholderBannerTextForTests.Visibility);

                // Compare with Demo mode window: MUST show [見本モード] and both Demo & Placeholder notices.
                using (var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false))
                {
                    var demoWin = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
                    demoWin.StopPollingForTests();
                    demoWin.ForceApplySnapshotForTests();
                    Assert.Contains("見本モード", demoWin.Title);
                    Assert.AreEqual(Visibility.Visible, demoWin.InfoStripBannerForTests.Visibility);
                    Assert.AreEqual(Visibility.Visible, demoWin.DemoBadgeTextForTests.Visibility);
                    Assert.AreEqual(DemoRuntime.DemoBannerText, demoWin.DemoBadgeTextForTests.Text);
                    Assert.AreEqual(Visibility.Visible, demoWin.PlaceholderBannerTextForTests.Visibility);
                    demoWin.Close();
                }

                // 2. AddDestination overlay: virtual mic only.
                realController.OpenAddDestinationOverlay();
                Assert.IsTrue(SpinWait.SpinUntil(() => !realController.GetSnapshot().Overlay.IsLoading, 5_000));
                realWin.ForceApplySnapshotForTests();

                Assert.IsNull(realWin.OverlayEarOverlapAdvisoryForTests);
                Assert.IsFalse(FindAllTextBlocks(realWin).Any(tb => tb.Text == "再生機器（モニター出力）"));
                Assert.IsFalse(realController.GetSnapshot().Overlay.Candidates.Any(c => c.IsPlaybackDevice));

                // Check virtual mic empty message text inside OverlayBodyPanel.
                bool foundNotFoundMsg = FindAllTextBlocks(realWin).Any(tb => tb.Text == DestinationValidator.VirtualMicNotFoundMessage);
                Assert.IsTrue(foundNotFoundMsg, "AddDestination overlay must show exact VirtualMicNotFoundMessage.");
                realController.CloseOverlay();
                realWin.ForceApplySnapshotForTests();

                // Add Mic, App, Ear, and VirtualMic (real IsPlaceholder = false).
                destCatalog.VirtualMics = [vmicInfo];
                int micId = realController.AddMicrophoneSource(new Microphone("mic-1", "自分のマイク")).ExistingId!.Value;
                int appId = realController.AddAppSource(new PlayingApp(DemoSourceCatalog.GameKey, "Game.exe")).ExistingId!.Value;
                int earId = realController.AddDestination(earInfo).ExistingId!.Value;
                int vmicId = realController.AddDestination(vmicInfo).ExistingId!.Value;
                realWin.ForceApplySnapshotForTests();

                // ReselectDestination overlay for Ear also shows the Ear overlap advisory!
                realController.OpenReselectDestinationOverlay(earId);
                Assert.IsTrue(SpinWait.SpinUntil(() => !realController.GetSnapshot().Overlay.IsLoading, 5_000));
                realWin.ForceApplySnapshotForTests();
                Assert.IsNotNull(realWin.OverlayEarOverlapAdvisoryTextForTests);
                Assert.IsTrue(realWin.OverlayEarOverlapAdvisoryTextForTests.Inlines.OfType<System.Windows.Documents.InlineUIContainer>().Any());
                Assert.AreEqual(
                    DestinationValidator.EarOverlapAdvisoryText,
                    AutomationProperties.GetName(realWin.OverlayEarOverlapAdvisoryTextForTests));
                realController.CloseOverlay();
                realWin.ForceApplySnapshotForTests();

                // 3. Wait states: StartSend -> Preparing -> WaitingForCapture -> Running -> Stopped.
                realController.StartSend();
                Assert.IsTrue(enteredPreparing.Wait(TimeSpan.FromSeconds(5)));
                realController.Poll();
                realWin.ForceApplySnapshotForTests();

                DestinationHeaderControl vmicHeader = realWin.GetDestHeaderForTests(vmicId)!;
                Assert.AreEqual(Visibility.Visible, vmicHeader.StatusTextForTests.Visibility);
                Assert.AreEqual("開始しています", vmicHeader.StatusTextForTests.Text);
                Assert.Contains("開始しています", AutomationProperties.GetName(vmicHeader));

                toWaitCapture.Set();
                Assert.IsTrue(enteredWaitCapture.Wait(TimeSpan.FromSeconds(5)));
                realController.Poll();
                realWin.ForceApplySnapshotForTests();

                Assert.AreEqual(Visibility.Visible, vmicHeader.StatusTextForTests.Visibility);
                Assert.AreEqual("受け手で仮想マイクを選んでください", vmicHeader.StatusTextForTests.Text);
                Assert.Contains("受け手で仮想マイクを選んでください", AutomationProperties.GetName(vmicHeader));
                Assert.Contains("受け手で仮想マイクを選んでください", realWin.LastPoliteAnnouncementForTests);
                StaTestRunner.RenderWindowOffscreen(realWin, 1280, 780);

                toRunning.Set();
                Assert.IsTrue(enteredRunning.Wait(TimeSpan.FromSeconds(5)));
                realController.Poll();
                realWin.ForceApplySnapshotForTests();

                Assert.AreEqual(Visibility.Collapsed, vmicHeader.StatusTextForTests.Visibility);
                Assert.DoesNotContain("受け手で仮想マイクを選んでください", AutomationProperties.GetName(vmicHeader));

                // 4. Hearing App audio in Ear shows EarOverlapBanner + polite announcement, preserving HeadphoneBanner!
                Assert.AreEqual(Visibility.Collapsed, realWin.EarOverlapBannerForTests.Visibility);
                Assert.AreEqual(Visibility.Collapsed, realWin.HeadphoneBannerForTests.Visibility);

                // Unmute App -> Ear cell -> EarOverlapBanner appears with exact spec text and AutomationProperties.Name.
                realController.SetCellMute(appId, earId, false);
                realWin.ForceApplySnapshotForTests();
                Assert.AreEqual(Visibility.Visible, realWin.EarOverlapBannerForTests.Visibility);
                Assert.IsTrue(realWin.EarOverlapBannerTextForTests.Inlines.OfType<System.Windows.Documents.InlineUIContainer>().Any());
                Assert.AreEqual(
                    DestinationValidator.EarOverlapAdvisoryText,
                    AutomationProperties.GetName(realWin.EarOverlapBannerTextForTests));
                Assert.AreEqual(DestinationValidator.EarOverlapAdvisoryText, realWin.LastPoliteAnnouncementForTests);
                StaTestRunner.RenderWindowOffscreen(realWin, 1280, 780);

                // Trigger existing microphone howling advisory ([聴] on mic), then switch [聴] to App -> BOTH banners coexist!
                Assert.IsTrue(realController.ToggleListenCell(micId, vmicId).Succeeded);
                realWin.ForceApplySnapshotForTests();
                Assert.AreEqual(Visibility.Visible, realWin.HeadphoneBannerForTests.Visibility);
                Assert.AreEqual(Visibility.Collapsed, realWin.EarOverlapBannerForTests.Visibility,
                    "Listening only to own mic must hide App overlap banner.");

                Assert.IsTrue(realController.ToggleListenCell(appId, vmicId).Succeeded);
                realWin.ForceApplySnapshotForTests();
                Assert.AreEqual(Visibility.Visible, realWin.HeadphoneBannerForTests.Visibility,
                    "Existing headphone howling notice must remain preserved.");
                Assert.AreEqual(Visibility.Visible, realWin.EarOverlapBannerForTests.Visibility,
                    "Listening to App cell must show Ear overlap advisory.");

                // Follow advisory: turn off [聴] and mute App's Ear cell -> EarOverlapBanner hides automatically!
                Assert.IsTrue(realController.ToggleListenCell(appId, vmicId).Succeeded);
                realController.SetCellMute(appId, earId, true);
                realWin.ForceApplySnapshotForTests();
                Assert.AreEqual(Visibility.Collapsed, realWin.EarOverlapBannerForTests.Visibility);
                Assert.AreEqual(Visibility.Visible, realWin.HeadphoneBannerForTests.Visibility);
            }
            finally
            {
                toWaitCapture.Set();
                toRunning.Set();
                realController.StopAll();
                SpinWait.SpinUntil(() => !realController.GetSnapshot().IsStopping, 5_000);
                realWin.Close();
            }
        });
    }

    [TestMethod]
    public void Fix1_Fix2_EarOverlapKeyboardTabDismissAndSimultaneousPoliteAnnouncements()
    {
        StaTestRunner.Run(() =>
        {
            var earInfo = new OutputDeviceInfo("{0.0.0.00000000}.{ear-real-1}", "ヘッドホン", DestinationKind.Ear, IsPlaceholder: false);
            var vmicInfo = new OutputDeviceInfo(
                DestinationValidator.VirtualMicDeviceId,
                DestinationValidator.VirtualMicDisplayName,
                DestinationKind.VirtualMic,
                IsPlaceholder: false);

            var destCatalog = new ScriptedDestinationCatalog
            {
                Playbacks = [earInfo],
                VirtualMics = [vmicInfo]
            };

            var toWaitCapture = new ManualResetEventSlim(false);
            var enteredWaitCapture = new ManualResetEventSlim(false);
            var outputFactory = new ScriptedLiveOutputFactory(
                createEar: () => new ScriptedTestLiveOutput(ctx =>
                {
                    ctx.MarkRunningAndSignalStart();
                    ctx.StopWaitHandle.WaitOne();
                    return StopResult.Success;
                }),
                createVirtualMic: () => new ScriptedTestLiveOutput(ctx =>
                {
                    toWaitCapture.Wait();
                    if (!ctx.ShouldContinue()) return StopResult.Success;
                    ctx.SetWaitingForCapture();
                    enteredWaitCapture.Set();
                    ctx.StopWaitHandle.WaitOne();
                    return StopResult.Success;
                }));

            using var controller = new AppController(
                new DemoCaptureFactory(autoFeedAudio: false),
                outputFactory,
                new DemoSourceCatalog(),
                destCatalog,
                new InMemoryPresetStoreForUi());

            var window = new MainWindow(controller, isDemoMode: false, ownsController: false)
            {
                AllowFocusSyncForTests = true
            };
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 1.0);

            try
            {
                int appId = controller.AddAppSource(new PlayingApp(DemoSourceCatalog.CallAKey, "CallAppA.exe")).ExistingId!.Value;
                int earId = controller.AddDestination(earInfo).ExistingId!.Value;
                int vmicId = controller.AddDestination(vmicInfo).ExistingId!.Value;
                controller.RenameSource(appId, "通話Aの声");
                controller.SetDestinationTargetApp(vmicId, appId);

                controller.StartSend();
                Assert.IsTrue(SpinWait.SpinUntil(() => controller.GetSnapshot().Mode == AppMode.Sending, 5_000));
                controller.Poll();
                window.ForceApplySnapshotForTests();

                // Fix 2a: Simultaneous self-loopback warning + Ear overlap advisory + WaitingForCapture in ONE update tick!
                // While listening to VirtualMic column, unmute TargetApp cell AND enter WaitingForCapture before ApplySnapshot.
                Assert.IsTrue(controller.ToggleListenDestination(vmicId).Succeeded);
                window.ForceApplySnapshotForTests();
                Assert.AreEqual(Visibility.Collapsed, window.EarOverlapBannerForTests.Visibility);

                toWaitCapture.Set();
                Assert.IsTrue(enteredWaitCapture.Wait(TimeSpan.FromSeconds(5)));
                controller.Poll();
                controller.SetCellMute(appId, vmicId, false); // triggers self-loopback AND hearing app in Ear!
                window.ForceApplySnapshotForTests();

                Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
                string announced = window.LastPoliteAnnouncementForTests;
                Assert.Contains("戻ります", announced, "Self-loopback warning must be included.");
                Assert.Contains("受け手で仮想マイクを選んでください", announced, "WaitingForCapture must not be dropped.");
                Assert.Contains(DestinationValidator.EarOverlapAdvisoryText, announced, "Ear overlap advisory must not be dropped.");

                // Fix 1: Keyboard Tab / Shift+Tab follows visual order: Table <-> OpenVolumeMixerButton <-> DismissEarOverlapButton <-> Footer!
                AppSnapshot snap = controller.GetSnapshot();
                TableCellControl cell = window.GetCellForTests(appId, vmicId)!;
                Assert.IsTrue(window.TryHandleRegionTab(cell, reverse: false, snap),
                    "Tab from table should move to below-table OpenVolumeMixerButton.");
                Assert.AreSame(window.OpenVolumeMixerButtonForTests, window.LastRegionTabTargetForTests,
                    "Tab from table must land on OpenVolumeMixerButton when EarOverlapBanner is visible.");

                Assert.IsTrue(window.TryHandleRegionTab(window.OpenVolumeMixerButtonForTests, reverse: false, snap));
                Assert.AreSame(window.DismissEarOverlapButtonForTests, window.LastRegionTabTargetForTests,
                    "Tab from OpenVolumeMixerButton must land on DismissEarOverlapButton.");

                // Reverse Shift+Tab: DismissEarOverlapButton -> OpenVolumeMixerButton -> Table.
                Assert.IsTrue(window.TryHandleRegionTab(window.DismissEarOverlapButtonForTests, reverse: true, snap));
                Assert.AreSame(window.OpenVolumeMixerButtonForTests, window.LastRegionTabTargetForTests);

                Assert.IsTrue(window.TryHandleRegionTab(window.OpenVolumeMixerButtonForTests, reverse: true, snap));
                Assert.AreNotSame(window.OpenVolumeMixerButtonForTests, window.LastRegionTabTargetForTests);
                Assert.AreNotSame(window.DismissEarOverlapButtonForTests, window.LastRegionTabTargetForTests);

                // Keyboard / UIA Invoke on DismissEarOverlapButton closes the banner (ButtonAutomationPeer.Invoke dispatches Click asynchronously).
                var peer = UIElementAutomationPeer.CreatePeerForElement(window.DismissEarOverlapButtonForTests)!;
                var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!;
                invoke.Invoke();
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Input);
                Assert.AreEqual(Visibility.Collapsed, window.EarOverlapBannerForTests.Visibility);
            }
            finally
            {
                toWaitCapture.Set();
                controller.StopAll();
                SpinWait.SpinUntil(() => !controller.GetSnapshot().IsStopping, 5_000);
                window.Close();
            }
        });
    }

    [TestMethod]
    public void SettingsThemeRadioFocusNotPulledBackBySnapshotPollingAndSwitchesOnFirstClick()
    {
        StaTestRunner.Run(() =>
        {
            var fakeSystem = new FakeSystemThemeReader
            {
                IsAppsUseDarkTheme = false,
                IsHighContrast = false,
                TextScaleFactor = 1.0
            };

            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);

            var win = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                powerNotificationRegistrar: null,
                settingsStore: null,
                initialThemePreference: ThemePreference.System,
                systemThemeReader: fakeSystem)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false
            };
            win.StopPollingForTests();
            win.AllowFocusSyncForTests = true;

            try
            {
                win.Show();
                win.ForceApplySnapshotForTests();
                demo.Controller.OpenSettingsOverlay();
                win.ForceApplySnapshotForTests();
                win.UpdateLayout();
                win.OverlayAutoReduceButtonForTests!.Focus();
                StaTestRunner.PumpDispatcher();

                static IInputElement? GetFocusedElement(Window w) =>
                    Keyboard.FocusedElement ?? FocusManager.GetFocusedElement(w);

                Assert.AreEqual(FocusArea.OverlayAutoReduceToggle, demo.Controller.GetSnapshot().Focus.Area);
                Assert.AreEqual(ThemePreference.System, win.CurrentThemePreference);
                Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);
                Assert.AreSame(win.OverlayAutoReduceButtonForTests, GetFocusedElement(win));

                RadioButton rbLight = win.OverlayThemeButtonsForTests[ThemePreference.Light];
                RadioButton rbDark = win.OverlayThemeButtonsForTests[ThemePreference.Dark];

                // 1. Focus unselected Dark button (simulating mouse down before release) and run 50ms poll snapshot sync.
                rbDark.Focus();
                StaTestRunner.PumpDispatcher();
                if (demo.Controller.GetSnapshot().Focus.Area != FocusArea.OverlayThemeGroup)
                    demo.Controller.SetFocus(new FocusTarget(FocusArea.OverlayThemeGroup));

                Assert.AreSame(rbDark, GetFocusedElement(win));
                Assert.AreEqual(FocusArea.OverlayThemeGroup, demo.Controller.GetSnapshot().Focus.Area);

                win.ForceApplySnapshotForTests();
                StaTestRunner.PumpDispatcher();

                Assert.AreSame(
                    rbDark,
                    GetFocusedElement(win),
                    "Snapshot sync must not pull focus from Dark back to the currently selected System radio button.");

                // First Click on Dark immediately switches theme.
                rbDark.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, rbDark));
                StaTestRunner.PumpDispatcher();

                Assert.AreEqual(ThemePreference.Dark, win.CurrentThemePreference);
                Assert.AreEqual(AppThemeMode.Dark, win.CurrentEffectiveTheme);
                Assert.IsTrue(rbDark.IsChecked == true);
                Assert.AreSame(rbDark, GetFocusedElement(win));

                // 2. Return focus to OverlayAutoReduceToggle, then focus unselected Light button and run snapshot sync.
                demo.Controller.SetFocus(new FocusTarget(FocusArea.OverlayAutoReduceToggle));
                win.ForceApplySnapshotForTests();
                StaTestRunner.PumpDispatcher();
                Assert.AreSame(win.OverlayAutoReduceButtonForTests, GetFocusedElement(win));

                rbLight.Focus();
                StaTestRunner.PumpDispatcher();
                if (demo.Controller.GetSnapshot().Focus.Area != FocusArea.OverlayThemeGroup)
                    demo.Controller.SetFocus(new FocusTarget(FocusArea.OverlayThemeGroup));

                win.ForceApplySnapshotForTests();
                StaTestRunner.PumpDispatcher();

                Assert.AreSame(
                    rbLight,
                    GetFocusedElement(win),
                    "Snapshot sync must not pull focus from Light back to the currently selected Dark radio button.");

                rbLight.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, rbLight));
                StaTestRunner.PumpDispatcher();

                Assert.AreEqual(ThemePreference.Light, win.CurrentThemePreference);
                Assert.AreEqual(AppThemeMode.Light, win.CurrentEffectiveTheme);
                Assert.IsTrue(rbLight.IsChecked == true);

                // 3. Entering OverlayThemeGroup from another area (OverlayAutoReduceToggle via Tab/snapshot) still focuses the currently selected radio button (Light).
                demo.Controller.SetFocus(new FocusTarget(FocusArea.OverlayAutoReduceToggle));
                win.ForceApplySnapshotForTests();
                StaTestRunner.PumpDispatcher();
                Assert.AreSame(win.OverlayAutoReduceButtonForTests, GetFocusedElement(win));

                demo.Controller.MoveOverlayTab(reverse: false);
                Assert.AreEqual(FocusArea.OverlayThemeGroup, demo.Controller.GetSnapshot().Focus.Area);
                win.ForceApplySnapshotForTests();
                StaTestRunner.PumpDispatcher();

                Assert.AreSame(
                    rbLight,
                    GetFocusedElement(win),
                    "Entering OverlayThemeGroup from another control via snapshot must focus the currently selected theme radio button.");
            }
            finally
            {
                win.Close();
            }
        });
    }

    [TestMethod]
    public void Pr1_CheckButtonNaming_Guidance_DemoPrefix_And_PoliteAnnouncements()
    {
        StaTestRunner.Run(() =>
        {
            var destCatalog = new ScriptedDestinationCatalog
            {
                Playbacks = [new OutputDeviceInfo("real-ear-1", "モニター出力", DestinationKind.Ear, IsPlaceholder: false)],
                VirtualMics = [new OutputDeviceInfo("real-vmic-1", "通話Aへ", DestinationKind.VirtualMic, IsPlaceholder: false)]
            };
            using var realController = new AppController(
                new DemoCaptureFactory(autoFeedAudio: false),
                new DemoOutputFactory(),
                new DemoSourceCatalog(),
                destCatalog,
                new InMemoryPresetStoreForUi());

            var realWin = new MainWindow(realController, isDemoMode: false, ownsController: false);
            realWin.StopPollingForTests();
            realWin.ApplyTheme(AppThemeMode.Light, 1.0);

            var applyReal = typeof(MainWindow)
                .GetMethod("ApplySnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .CreateDelegate<Action<AppSnapshot>>(realWin);

            try
            {
                // 1. Button label, AutomationProperties.Name, HelpText == ToolTip (Normal mode, Ear missing)
                Assert.AreEqual("モニター出力で確認", AutomationProperties.GetName(realWin.StartCheckButtonForTests));
                string buttonText = string.Concat(FindAllTextBlocks(realWin.StartCheckButtonForTests).Select(tb => tb.Text));
                Assert.AreEqual("モニター出力で確認", buttonText);

                string tipNoEar = (string)realWin.StartCheckButtonForTests.ToolTip;
                Assert.AreEqual(tipNoEar, AutomationProperties.GetHelpText(realWin.StartCheckButtonForTests));
                Assert.Contains("入力の音量を表示し、選んだ再生機器で音を聴けます。相手には送りません", tipNoEar);
                Assert.Contains("『モニター出力』の列で［機器を選ぶ］", tipNoEar);

                // Add Ear (muted initially? ColumnMuted defaults to false, let's test both muted and unmuted, plus Lost)
                int earId = realController.AddDestination(destCatalog.Playbacks[0]).ExistingId!.Value;
                realWin.ForceApplySnapshotForTests();
                string tipEarReady = (string)realWin.StartCheckButtonForTests.ToolTip;
                Assert.AreEqual(tipEarReady, AutomationProperties.GetHelpText(realWin.StartCheckButtonForTests));
                Assert.DoesNotContain("［＋送り先］", tipEarReady);
                Assert.DoesNotContain("ミュート", tipEarReady);

                realController.SetColumnMute(earId, true);
                realWin.ForceApplySnapshotForTests();
                string tipEarMuted = (string)realWin.StartCheckButtonForTests.ToolTip;
                Assert.AreEqual(tipEarMuted, AutomationProperties.GetHelpText(realWin.StartCheckButtonForTests));
                Assert.Contains("ミュート", tipEarMuted);
                Assert.IsTrue(realController.GetSnapshot().Destinations.Single(d => d.Id == earId).ColumnMuted,
                    "Guidance must never auto-unmute Ear column.");

                AppSnapshot baseSnap = realController.GetSnapshot();
                DestinationSnapshot unassignedEar = baseSnap.Destinations.Single(d => d.Id == earId) with
                {
                    NeedsReselect = true,
                    Target = DestinationTarget.Unassigned(DestinationKind.Ear, "missing-ear-id"),
                    StatusText = "機器を選んでください"
                };
                applyReal(baseSnap with { Destinations = [unassignedEar] });
                Assert.AreEqual("選び直す", realWin.GetDestHeaderForTests(earId)!.ReselectButton.Content);
                string tipEarUnassigned = (string)realWin.StartCheckButtonForTests.ToolTip;
                Assert.AreEqual(tipEarUnassigned, AutomationProperties.GetHelpText(realWin.StartCheckButtonForTests));
                Assert.Contains("［選び直す］", tipEarUnassigned);
                Assert.DoesNotContain("［＋送り先］", tipEarUnassigned);

                DestinationSnapshot lostEar = baseSnap.Destinations.Single(d => d.Id == earId) with
                {
                    RuntimeState = CaptureState.Lost,
                    NeedsReselect = true,
                    StatusText = "機器がありません"
                };
                applyReal(baseSnap with { Destinations = [lostEar] });
                Assert.AreEqual("選び直す", realWin.GetDestHeaderForTests(earId)!.ReselectButton.Content);
                string tipEarLost = (string)realWin.StartCheckButtonForTests.ToolTip;
                Assert.AreEqual(tipEarLost, AutomationProperties.GetHelpText(realWin.StartCheckButtonForTests));
                Assert.Contains("［選び直す］", tipEarLost);

                // StopSendButton tooltip & HelpText in normal mode
                string realStopSendTip = (string)realWin.StopSendButtonForTests.ToolTip;
                Assert.AreEqual("モニター出力には引き続き聞こえます", realStopSendTip);
                Assert.AreEqual(realStopSendTip, AutomationProperties.GetHelpText(realWin.StopSendButtonForTests));

                // Restore stopped baseline snapshot
                applyReal(baseSnap);
                Assert.AreEqual("停止中", realWin.StatusTextBlockForTests.Text);
                Assert.DoesNotContain("見本・", realWin.StatusTextBlockForTests.Text);
                Assert.AreEqual(Visibility.Visible, realWin.StatusGuidanceBannerForTests.Visibility);
                Assert.Contains("音は取り込んでいません。音量だけ見るには［入力メーターを開始］、相手に送らずに聴くには［モニター出力で確認］を押してください", realWin.StatusGuidanceTextForTests.Text);
                Assert.Contains("［＋音源］で音源を追加するか、行で選び直してください", realWin.StatusGuidanceTextForTests.Text);

                // 2. Polite announcements: only on status change, never on repeated same-state updates, never duplicated with Assertive on Error.
                int politeBefore = realWin.PoliteAnnouncementCountForTests;
                int assertiveBefore = realWin.AssertiveAnnouncementCountForTests;

                // Repeated polls / meter changes in same Stopped state must NOT announce.
                applyReal(baseSnap);
                applyReal(baseSnap);
                Assert.AreEqual(politeBefore, realWin.PoliteAnnouncementCountForTests);

                var startingSnap = baseSnap with { IsStarting = true, StatusText = "開始しています" };
                applyReal(startingSnap);
                Assert.AreEqual(politeBefore + 1, realWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual("開始しています", realWin.StatusTextBlockForTests.Text);
                Assert.AreEqual("開始しています", realWin.LastPoliteAnnouncementForTests);
                Assert.Contains("開始しています", realWin.StatusGuidanceTextForTests.Text);

                var checkingSnap = baseSnap with { Mode = AppMode.Checking, StatusText = "確認中（相手へは送っていません）" };
                applyReal(checkingSnap);
                Assert.AreEqual(politeBefore + 2, realWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual("確認中（相手へは送っていません）", realWin.StatusTextBlockForTests.Text);
                Assert.AreEqual("確認中（相手へは送っていません）", realWin.LastPoliteAnnouncementForTests);
                Assert.Contains("入力の音量と『モニター出力』に流す音を確認できます", realWin.StatusGuidanceTextForTests.Text);
                Assert.Contains("相手へは送っていません", realWin.StatusGuidanceTextForTests.Text);

                var sendingSnap = baseSnap with { Mode = AppMode.Sending, StatusText = "送信中" };
                applyReal(sendingSnap);
                Assert.AreEqual(politeBefore + 3, realWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual("送信中", realWin.StatusTextBlockForTests.Text);
                Assert.AreEqual("送信中", realWin.LastPoliteAnnouncementForTests);
                Assert.Contains("仮想マイクごとの状態を列で確認してください", realWin.StatusGuidanceTextForTests.Text);
                Assert.Contains("送信を止めても入力とモニター出力は続きます", realWin.StatusGuidanceTextForTests.Text);

                var stoppingSendSnap = baseSnap with { Mode = AppMode.Sending, IsStoppingSend = true, StatusText = "送信を停止しています" };
                applyReal(stoppingSendSnap);
                Assert.AreEqual(politeBefore + 4, realWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual("送信を停止しています", realWin.StatusTextBlockForTests.Text);
                Assert.AreEqual("送信を停止しています", realWin.LastPoliteAnnouncementForTests);
                Assert.Contains("送信を停止しています", realWin.StatusGuidanceTextForTests.Text);

                var stoppingAllSnap = baseSnap with { Mode = AppMode.Stopped, IsStopping = true, StatusText = "停止しています" };
                applyReal(stoppingAllSnap);
                Assert.AreEqual(politeBefore + 5, realWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual("停止しています", realWin.StatusTextBlockForTests.Text);
                Assert.AreEqual("停止しています", realWin.LastPoliteAnnouncementForTests);
                Assert.Contains("停止しています", realWin.StatusGuidanceTextForTests.Text);

                // Error transition WITH stopping phase (Error+IsStopping=true -> Error+IsStopping=false):
                // Assertive ONLY on entry; Polite count must NOT increase during stopping completion.
                var errorStoppingSnap = baseSnap with
                {
                    Mode = AppMode.Error,
                    IsStopping = true,
                    StatusText = "停止しています",
                    ErrorMessage = "テスト用の失敗"
                };
                applyReal(errorStoppingSnap);
                Assert.AreEqual(politeBefore + 5, realWin.PoliteAnnouncementCountForTests,
                    "Error entry (with IsStopping=true) must not duplicate announcement to PoliteLiveRegion.");
                Assert.AreEqual(assertiveBefore + 1, realWin.AssertiveAnnouncementCountForTests);
                Assert.AreEqual("停止しています", realWin.StatusTextBlockForTests.Text);
                Assert.IsTrue(
                    realWin.LastAssertiveAnnouncementForTests.StartsWith("停止しています。", StringComparison.Ordinal),
                    $"Assertive announcement must match displayed status text. Actual: '{realWin.LastAssertiveAnnouncementForTests}'");
                Assert.Contains("テスト用の失敗", realWin.LastAssertiveAnnouncementForTests);

                var errorSnap = baseSnap with { Mode = AppMode.Error, IsStopping = false, StatusText = "エラー", ErrorMessage = "テスト用の失敗" };
                applyReal(errorSnap);
                Assert.AreEqual(politeBefore + 5, realWin.PoliteAnnouncementCountForTests,
                    "Completing stop while remaining in Error must not emit a second Polite announcement.");
                Assert.AreEqual(assertiveBefore + 1, realWin.AssertiveAnnouncementCountForTests);
                Assert.AreEqual("エラー", realWin.StatusTextBlockForTests.Text);

                // Returning from Error to Stopped announces Stopped via Polite once.
                applyReal(baseSnap);
                Assert.AreEqual(politeBefore + 6, realWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual("停止中", realWin.LastPoliteAnnouncementForTests);
            }
            finally
            {
                realWin.Close();
            }

            // 3. Demo mode: prefix "見本・" applied ONLY by MainWindow across ALL states, never in AppSnapshot.StatusText,
            // and demo guidance/tooltip never claim microphone usage or actual listening.
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var demoWin = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            demoWin.StopPollingForTests();
            demoWin.ApplyTheme(AppThemeMode.Light, 1.0);

            var applyDemo = typeof(MainWindow)
                .GetMethod("ApplySnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .CreateDelegate<Action<AppSnapshot>>(demoWin);

            try
            {
                AppSnapshot demoBase = demo.Controller.GetSnapshot();
                Assert.DoesNotContain("見本・", demoBase.StatusText, "AppSnapshot.StatusText must not include demo prefix.");

                Assert.AreEqual("モニター出力で確認", AutomationProperties.GetName(demoWin.StartCheckButtonForTests));
                string demoTip = (string)demoWin.StartCheckButtonForTests.ToolTip;
                Assert.AreEqual(demoTip, AutomationProperties.GetHelpText(demoWin.StartCheckButtonForTests));
                Assert.Contains("確認中の表示を試せます。実際の音は出ません", demoTip);
                Assert.DoesNotContain("音を聴けます", demoTip);
                Assert.DoesNotContain("マイクを使用", demoTip);

                // StopSendButton tooltip & HelpText in demo mode must not suggest actual playback.
                string demoStopSendTip = (string)demoWin.StopSendButtonForTests.ToolTip;
                Assert.AreEqual(demoStopSendTip, AutomationProperties.GetHelpText(demoWin.StopSendButtonForTests));
                Assert.Contains("確認中の表示に戻ります。実際の音は出ません", demoStopSendTip);
                Assert.DoesNotContain("聞こえます", demoStopSendTip);

                Assert.AreEqual("見本・停止中", demoWin.StatusTextBlockForTests.Text);
                Assert.Contains("合成音の見本です。実際の再生・送信はありません", demoWin.StatusGuidanceTextForTests.Text);
                Assert.Contains("［入力メーターを開始］", demoWin.StatusGuidanceTextForTests.Text);
                Assert.DoesNotContain("音を聴けます", demoWin.StatusGuidanceTextForTests.Text);
                Assert.DoesNotContain("マイクを使用", demoWin.StatusGuidanceTextForTests.Text);

                (AppSnapshot snap, string expectedStatus)[] demoTransitions =
                [
                    (demoBase with { Mode = AppMode.Preview, IsStarting = true, StatusText = "入力メーターを開始しています" }, "見本・入力メーターを開始しています"),
                    (demoBase with { Mode = AppMode.Preview, StatusText = "入力メーター動作中" }, "見本・入力メーター動作中"),
                    (demoBase with { IsStarting = true, StatusText = "開始しています" }, "見本・開始しています"),
                    (demoBase with { Mode = AppMode.Checking, StatusText = "確認中（相手へは送っていません）" }, "見本・確認中（相手へは送っていません）"),
                    (demoBase with { Mode = AppMode.Sending, StatusText = "送信中" }, "見本・送信中"),
                    (demoBase with { Mode = AppMode.Sending, IsStoppingSend = true, StatusText = "送信を停止しています" }, "見本・送信を停止しています"),
                    (demoBase with { Mode = AppMode.Stopped, IsStopping = true, StatusText = "停止しています" }, "見本・停止しています"),
                    (demoBase with { Mode = AppMode.Stopped, StatusText = "停止中" }, "見本・停止中")
                ];

                int demoPolite = demoWin.PoliteAnnouncementCountForTests;
                foreach ((AppSnapshot nextSnap, string expectedStatus) in demoTransitions)
                {
                    applyDemo(nextSnap);
                    demoPolite++;
                    Assert.AreEqual(expectedStatus, demoWin.StatusTextBlockForTests.Text);
                    Assert.AreEqual(demoPolite, demoWin.PoliteAnnouncementCountForTests);
                    Assert.IsTrue(
                        demoWin.LastPoliteAnnouncementForTests.StartsWith(expectedStatus, StringComparison.Ordinal),
                        $"Expected polite announcement to start with '{expectedStatus}', actual: '{demoWin.LastPoliteAnnouncementForTests}'.");
                    Assert.Contains("合成音の見本です。実際の再生・送信はありません", demoWin.StatusGuidanceTextForTests.Text);
                    Assert.DoesNotContain("音を聴けます", demoWin.StatusGuidanceTextForTests.Text);
                    Assert.DoesNotContain("マイクを使用", demoWin.StatusGuidanceTextForTests.Text);
                }

                // Demo Error state (with stopping phase -> Error) matches displayed status text in AssertiveLiveRegion without Polite duplication.
                int demoAssertive = demoWin.AssertiveAnnouncementCountForTests;
                applyDemo(demoBase with { Mode = AppMode.Error, IsStopping = true, StatusText = "停止しています", ErrorMessage = "見本エラー" });
                Assert.AreEqual("見本・停止しています", demoWin.StatusTextBlockForTests.Text);
                Assert.AreEqual(demoPolite, demoWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual(demoAssertive + 1, demoWin.AssertiveAnnouncementCountForTests);
                Assert.IsTrue(
                    demoWin.LastAssertiveAnnouncementForTests.StartsWith("見本・停止しています。", StringComparison.Ordinal),
                    $"Demo assertive announcement must match displayed status text. Actual: '{demoWin.LastAssertiveAnnouncementForTests}'");
                Assert.Contains("見本エラー", demoWin.LastAssertiveAnnouncementForTests);

                applyDemo(demoBase with { Mode = AppMode.Error, IsStopping = false, StatusText = "エラー", ErrorMessage = "見本エラー" });
                Assert.AreEqual("見本・エラー", demoWin.StatusTextBlockForTests.Text);
                Assert.AreEqual(demoPolite, demoWin.PoliteAnnouncementCountForTests);
                Assert.AreEqual(demoAssertive + 1, demoWin.AssertiveAnnouncementCountForTests);
            }
            finally
            {
                demoWin.Close();
            }
        });
    }

    [TestMethod]
    public void Pr1_ResponsiveLayout_NarrowAndWide_TextScale100And200_AllThreeThemes()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var win = new MainWindow(demo.Controller, isDemoMode: false, ownsController: false);
            win.StopPollingForTests();

            try
            {
                AppThemeMode[] themes = [AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.HighContrast];
                (double width, double height)[] sizes = [(540, 420), (1280, 780)];
                double[] scales = [1.0, 2.0];

                foreach (AppThemeMode theme in themes)
                {
                    foreach (double scale in scales)
                    {
                        win.ApplyTheme(theme, scale);
                        foreach ((double width, double height) in sizes)
                        {
                            win.Width = width;
                            win.Height = height;
                            win.UpdateResponsiveHeaderPlacement(width);
                            win.UpdateBannerScrollMaxHeight();
                            StaTestRunner.RenderWindowOffscreen(win, (int)width, (int)height);

                            // StopAll button MUST remain visible and inside the window bounds.
                            Button stopAll = win.StopAllButtonForTests;
                            Assert.AreEqual(Visibility.Visible, stopAll.Visibility);
                            Assert.IsGreaterThan(0.0, stopAll.ActualWidth, $"StopAll width must be > 0 ({theme}, {scale}, {width}x{height}).");
                            Assert.IsGreaterThan(0.0, stopAll.ActualHeight, $"StopAll height must be > 0 ({theme}, {scale}, {width}x{height}).");
                            Visual root = (Visual)win.Content;
                            Point stopTopLeft = stopAll.TransformToAncestor(root).Transform(new Point(0, 0));
                            Assert.IsGreaterThanOrEqualTo(0.0, stopTopLeft.X, $"StopAll left clipped ({theme}, {scale}, {width}x{height}).");
                            Assert.IsLessThanOrEqualTo(width + 1.0, stopTopLeft.X + stopAll.ActualWidth,
                                $"StopAll right clipped ({theme}, {scale}, {width}x{height}).");

                            // Status guidance banner MUST remain visible with positive dimensions and bounded BannerScrollViewer.MaxHeight.
                            Assert.AreEqual(Visibility.Visible, win.StatusGuidanceBannerForTests.Visibility);
                            Assert.IsGreaterThan(0.0, win.StatusGuidanceTextForTests.ActualWidth,
                                $"Guidance text width must be > 0 ({theme}, {scale}, {width}x{height}).");
                            Assert.IsGreaterThan(0.0, win.StatusGuidanceTextForTests.ActualHeight,
                                $"Guidance text height must be > 0 ({theme}, {scale}, {width}x{height}).");
                            Assert.IsGreaterThan(0.0, win.BannerScrollViewerForTests.MaxHeight);
                            Assert.IsLessThanOrEqualTo(height, win.BannerScrollViewerForTests.ActualHeight + 1.0);
                        }
                    }
                }
            }
            finally
            {
                win.Close();
            }

            // Verify narrow 540x420 at 200% text scale in Demo Checking mode ("見本・確認中（相手へは送っていません）"):
            // status text wraps cleanly without clipping, StopAll stays visible, and sticky table header retains positive area.
            using var demoNarrow = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var demoWin = new MainWindow(demoNarrow.Controller, isDemoMode: true, ownsController: false);
            demoWin.StopPollingForTests();
            var applyDemo = typeof(MainWindow)
                .GetMethod("ApplySnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .CreateDelegate<Action<AppSnapshot>>(demoWin);

            try
            {
                AppSnapshot checkingSnap = demoNarrow.Controller.GetSnapshot() with
                {
                    Mode = AppMode.Checking,
                    StatusText = "確認中（相手へは送っていません）"
                };
                applyDemo(checkingSnap);
                Assert.AreEqual("見本・確認中（相手へは送っていません）", demoWin.StatusTextBlockForTests.Text);

                AppThemeMode[] themes = [AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.HighContrast];
                foreach (AppThemeMode theme in themes)
                {
                    demoWin.ApplyTheme(theme, 2.0);
                    demoWin.Width = 540;
                    demoWin.Height = 420;
                    demoWin.UpdateResponsiveHeaderPlacement(540);
                    demoWin.UpdateBannerScrollMaxHeight();
                    StaTestRunner.RenderWindowOffscreen(demoWin, 540, 420);

                    Visual root = (Visual)demoWin.Content;
                    TextBlock statusTb = demoWin.StatusTextBlockForTests;
                    Assert.AreEqual(TextWrapping.Wrap, statusTb.TextWrapping);
                    Assert.IsGreaterThan(0.0, statusTb.ActualWidth);
                    Assert.IsGreaterThan(0.0, statusTb.ActualHeight);
                    Point statusTopLeft = statusTb.TransformToAncestor(root).Transform(new Point(0, 0));
                    Assert.IsGreaterThanOrEqualTo(0.0, statusTopLeft.X, $"Demo status left clipped ({theme}).");
                    Assert.IsLessThanOrEqualTo(541.0, statusTopLeft.X + statusTb.ActualWidth,
                        $"Demo status right clipped ({theme}): X={statusTopLeft.X}, W={statusTb.ActualWidth}.");

                    Button stopAll = demoWin.StopAllButtonForTests;
                    Point stopTopLeft = stopAll.TransformToAncestor(root).Transform(new Point(0, 0));
                    Assert.IsGreaterThanOrEqualTo(0.0, stopTopLeft.X);
                    Assert.IsLessThanOrEqualTo(541.0, stopTopLeft.X + stopAll.ActualWidth);

                    Assert.IsGreaterThan(0.0, demoWin.StatusGuidanceTextForTests.ActualHeight);
                    Assert.IsGreaterThan(0.0, demoWin.DestHeaderScrollViewerForTests.ActualHeight,
                        $"Sticky destination header must retain visible height ({theme}).");
                }
            }
            finally
            {
                demoWin.Close();
            }
        });
    }

    [TestMethod]
    public void Pr2_PreviewButtons_Focus_Shortcuts_Overlay_StaleDb_Permission_Unconfirmed_And_Themes()
    {
        StaTestRunner.Run(() =>
        {
            var destCatalog = new ScriptedDestinationCatalog
            {
                Playbacks = [new OutputDeviceInfo("real-ear-1", "モニター出力", DestinationKind.Ear, IsPlaceholder: false)],
                VirtualMics = [new OutputDeviceInfo("real-vmic-1", "通話Aへ", DestinationKind.VirtualMic, IsPlaceholder: false)]
            };
            var captureFactory = new ScriptedUiCaptureFactory();
            var outputFactory = new DemoOutputFactory();
            using var ctrl = new AppController(
                captureFactory,
                outputFactory,
                new DemoSourceCatalog(),
                destCatalog,
                new InMemoryPresetStoreForUi());

            var win = new MainWindow(ctrl, isDemoMode: false, ownsController: false)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                AllowFocusSyncForTests = true
            };
            win.StopPollingForTests();
            win.ApplyTheme(AppThemeMode.Light, 1.0);

            var applySnap = typeof(MainWindow)
                .GetMethod("ApplySnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .CreateDelegate<Action<AppSnapshot>>(win);

            static void ClickButton(Button btn) =>
                btn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, btn));
            static IInputElement? GetFocused(Window w) =>
                Keyboard.FocusedElement ?? FocusManager.GetFocusedElement(w);

            try
            {
                win.Show();
                win.ForceApplySnapshotForTests();

                // 0. Empty table: Preview button disabled, guidance prompts adding a source.
                Assert.IsFalse(win.PreviewMeterButtonForTests.IsEnabled);
                Assert.AreEqual("入力メーターを開始", AutomationProperties.GetName(win.PreviewMeterButtonForTests));
                Assert.AreEqual((string)win.PreviewMeterButtonForTests.ToolTip, AutomationProperties.GetHelpText(win.PreviewMeterButtonForTests));
                Assert.Contains("［＋音源］で音源を追加するか、行で選び直してください", win.StatusGuidanceTextForTests.Text);

                // Add Mic + App + Ear + VirtualMic.
                int micId = ctrl.AddMicrophoneSource(new Microphone("mic-1", "自分のマイク")).ExistingId!.Value;
                int appId = ctrl.AddAppSource(new PlayingApp(DemoSourceCatalog.CallAKey, "CallAppA.exe")).ExistingId!.Value;
                int earId = ctrl.AddDestination(destCatalog.Playbacks[0]).ExistingId!.Value;
                int vmicId = ctrl.AddDestination(destCatalog.VirtualMics[0]).ExistingId!.Value;
                win.ForceApplySnapshotForTests();

                // Stopped state: Mic-in-use notice present in normal mode, rows show 未取得 with hidden empty dB!
                Assert.IsTrue(win.PreviewMeterButtonForTests.IsEnabled);
                string startTip = (string)win.PreviewMeterButtonForTests.ToolTip;
                Assert.AreEqual(startTip, AutomationProperties.GetHelpText(win.PreviewMeterButtonForTests));
                Assert.Contains("マイクを使用します。Windowsに使用中と表示されることがあります", startTip);
                Assert.Contains("ミュート中の行も対象", startTip);
                Assert.Contains("マイクを使用します。Windowsに使用中と表示されることがあります", win.StatusGuidanceTextForTests.Text);

                SourceHeaderControl micHeader = win.GetSourceHeaderForTests(micId)!;
                Assert.AreEqual("未取得", micHeader.StatusTextForTests.Text);
                Assert.AreEqual("", micHeader.DbTextForTests.Text);
                Assert.AreEqual(Visibility.Hidden, micHeader.DbTextForTests.Visibility);

                // TopBar Tab ring order includes PreviewMeterButton between Settings and StartCheck, and Shift+Tab reverses!
                AppSnapshot stoppedSnap = ctrl.GetSnapshot();
                Assert.IsTrue(win.TryHandleRegionTab(win.PreviewMeterButtonForTests, reverse: false, stoppedSnap));
                Assert.AreSame(win.StartCheckButtonForTests, win.LastRegionTabTargetForTests);
                Assert.IsTrue(win.TryHandleRegionTab(win.StartCheckButtonForTests, reverse: true, stoppedSnap));
                Assert.AreSame(win.PreviewMeterButtonForTests, win.LastRegionTabTargetForTests);

                // 1. Click [入力メーターを開始] -> enters Preview, 0 outputs, focus STAYS on PreviewMeterButton (now [入力メーターを停止])!
                win.PreviewMeterButtonForTests.Focus();
                StaTestRunner.PumpDispatcher();
                ClickButton(win.PreviewMeterButtonForTests);
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Preview && !ctrl.GetSnapshot().IsStarting, 5_000));
                win.ForceApplySnapshotForTests();
                StaTestRunner.PumpDispatcher();

                Assert.IsEmpty(outputFactory.Created, "Preview must create 0 outputs.");
                Assert.AreEqual("入力メーター動作中", win.StatusTextBlockForTests.Text);
                Assert.AreEqual("入力メーターを停止", AutomationProperties.GetName(win.PreviewMeterButtonForTests));
                Assert.AreEqual("入力メーターを停止", string.Concat(FindAllTextBlocks(win.PreviewMeterButtonForTests).Select(tb => tb.Text)));
                Assert.AreEqual("音の取り込みを止めます", (string)win.PreviewMeterButtonForTests.ToolTip);
                Assert.AreEqual("音の取り込みを止めます", AutomationProperties.GetHelpText(win.PreviewMeterButtonForTests));
                Assert.Contains("音量だけを表示しています。モニター出力にも相手にも送りません", win.StatusGuidanceTextForTests.Text);
                Assert.AreSame(win.PreviewMeterButtonForTests, GetFocused(win),
                    "Starting preview must keep focus on the same button position ([入力メーターを停止]).");

                // Preview disables L / Shift+L with exact guidance!
                TableCellControl cell = win.GetCellForTests(micId, vmicId)!;
                Assert.IsFalse(ctrl.GetSnapshot().Cells[(micId, vmicId)].CanListen);
                Assert.AreEqual("聴くには［モニター出力で確認］を押してください", ctrl.GetSnapshot().Cells[(micId, vmicId)].ListenDisabledReason);
                Assert.IsTrue(win.DispatchKeyDown(Key.L, ctrl: false, shift: false, cell));
                Assert.AreEqual(ListeningTarget.None, ctrl.GetSnapshot().Listening);
                Assert.IsTrue(win.DispatchKeyDown(Key.L, ctrl: false, shift: true, cell));
                Assert.AreEqual(ListeningTarget.None, ctrl.GetSnapshot().Listening);

                // Overlay open during Preview: shows candidate notice banner, disables Preview/Check/Send, Ctrl+Shift+S stops all!
                ctrl.OpenAddSourceOverlay();
                Assert.IsTrue(SpinWait.SpinUntil(() => !ctrl.GetSnapshot().Overlay.IsLoading, 5_000));
                win.ForceApplySnapshotForTests();
                Assert.IsNotNull(win.OverlayPreviewNoticeBannerForTests);
                Assert.AreEqual("選ぶと入力メーターで音を取り込みます。", win.OverlayPreviewNoticeTextForTests!.Text);
                Assert.IsFalse(win.PreviewMeterButtonForTests.IsEnabled);
                Assert.IsFalse(win.StartCheckButtonForTests.IsEnabled);
                Assert.IsFalse(win.StartSendButtonForTests.IsEnabled);
                Assert.IsTrue(win.StopAllButtonForTests.IsEnabled);

                Assert.IsTrue(win.DispatchKeyDown(Key.S, ctrl: true, shift: true, win.OverlayPreviewNoticeBannerForTests));
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Stopped && !ctrl.GetSnapshot().IsStopping, 5_000));
                ctrl.CloseOverlay();
                win.ForceApplySnapshotForTests();

                // 2. Click [入力メーターを開始], then click [入力メーターを停止] -> focus explicitly moves to [すべて停止]!
                win.PreviewMeterButtonForTests.Focus();
                ClickButton(win.PreviewMeterButtonForTests);
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Preview && !ctrl.GetSnapshot().IsStarting, 5_000));
                win.ForceApplySnapshotForTests();
                ClickButton(win.PreviewMeterButtonForTests);
                StaTestRunner.PumpDispatcher();
                Assert.AreSame(win.StopAllButtonForTests, GetFocused(win),
                    "Stopping preview via [入力メーターを停止] must move focus to [すべて停止].");
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Stopped && !ctrl.GetSnapshot().IsStopping, 5_000));
                win.ForceApplySnapshotForTests();

                // 3. Click [モニター出力で確認] from Preview -> focus moves to [すべて停止] (NEVER StartSendButton)!
                ClickButton(win.PreviewMeterButtonForTests);
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Preview && !ctrl.GetSnapshot().IsStarting, 5_000));
                win.ForceApplySnapshotForTests();
                win.StartCheckButtonForTests.Focus();
                ClickButton(win.StartCheckButtonForTests);
                StaTestRunner.PumpDispatcher();
                Assert.AreSame(win.StopAllButtonForTests, GetFocused(win),
                    "Clicking [モニター出力で確認] must move focus to [すべて停止], never to StartSendButton.");
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Checking && !ctrl.GetSnapshot().IsStarting, 5_000));
                win.ForceApplySnapshotForTests();

                // Click [送信を開始] -> focus moves to [すべて停止]!
                win.StartSendButtonForTests.Focus();
                ClickButton(win.StartSendButtonForTests);
                StaTestRunner.PumpDispatcher();
                Assert.AreSame(win.StopAllButtonForTests, GetFocused(win),
                    "Clicking [送信を開始] must move focus to [すべて停止].");
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Sending && !ctrl.GetSnapshot().IsStarting, 5_000));
                ctrl.StopAll();
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Stopped && !ctrl.GetSnapshot().IsStopping, 5_000));
                win.ForceApplySnapshotForTests();

                // 4. Stale focused dB clearing on SourceHeaderControl (Stop, Loss, Re-registration) + Starting empty dB vs Running 無音!
                AppSnapshot baseSnap = ctrl.GetSnapshot();
                SourceSnapshot runningMicWithDb = baseSnap.Sources.Single(s => s.Id == micId) with
                {
                    RuntimeState = CaptureState.Running,
                    StatusText = null,
                    NeedsReselect = false,
                    Meter = new MeterSnapshot(-12f, "−12 dB", false, false)
                };
                SourceSnapshot startingApp = baseSnap.Sources.Single(s => s.Id == appId) with
                {
                    RuntimeState = CaptureState.Starting,
                    StatusText = "開始しています",
                    NeedsReselect = false,
                    Meter = MeterSnapshot.Empty
                };
                applySnap(baseSnap with { Mode = AppMode.Preview, StatusText = "入力メーター動作中", Sources = [runningMicWithDb, startingApp] });

                SourceHeaderControl appHeader = win.GetSourceHeaderForTests(appId)!;
                Assert.AreEqual("開始しています", appHeader.StatusTextForTests.Text);
                Assert.AreEqual("", appHeader.DbTextForTests.Text);
                Assert.AreEqual(Visibility.Hidden, appHeader.DbTextForTests.Visibility);

                // Focus micHeader while showing -12 dB; verify accessible name reads -12 dB.
                micHeader.Focus();
                micHeader.SimulateFocusSnapshotForTests("−12 dB");
                Assert.Contains("−12 dB", AutomationProperties.GetName(micHeader));

                // Stop clears focused dB immediately even while micHeader stays focused!
                SourceSnapshot stoppedMic = runningMicWithDb with
                {
                    RuntimeState = CaptureState.Stopped,
                    StatusText = "未取得",
                    Meter = MeterSnapshot.Empty
                };
                applySnap(baseSnap with { Mode = AppMode.Stopped, StatusText = "停止中", Sources = [stoppedMic, startingApp] });
                Assert.DoesNotContain("−12 dB", AutomationProperties.GetName(micHeader),
                    "Stop must clear stale focused dB from SourceHeaderControl accessible name.");

                // Re-apply -12 dB, then simulate Loss -> clears stale focused dB!
                applySnap(baseSnap with { Mode = AppMode.Preview, StatusText = "入力メーター動作中", Sources = [runningMicWithDb, startingApp] });
                micHeader.SimulateFocusSnapshotForTests("−12 dB");
                SourceSnapshot lostMic = runningMicWithDb with
                {
                    RuntimeState = CaptureState.Lost,
                    StatusText = "機器がありません",
                    NeedsReselect = true,
                    Meter = MeterSnapshot.Empty
                };
                applySnap(baseSnap with { Mode = AppMode.Preview, StatusText = "入力メーター動作中", Sources = [lostMic, startingApp] });
                Assert.DoesNotContain("−12 dB", AutomationProperties.GetName(micHeader),
                    "Loss must clear stale focused dB.");

                // Re-registration with new target / Running silence -> reads 無音, never old -12 dB!
                applySnap(baseSnap with { Mode = AppMode.Preview, StatusText = "入力メーター動作中", Sources = [runningMicWithDb, startingApp] });
                micHeader.SimulateFocusSnapshotForTests("−12 dB");
                SourceSnapshot reregisteredMic = runningMicWithDb with
                {
                    Target = SourceTarget.ForMicrophone("mic-2"),
                    Meter = new MeterSnapshot(-60f, "無音", false, false)
                };
                applySnap(baseSnap with { Mode = AppMode.Preview, StatusText = "入力メーター動作中", Sources = [reregisteredMic, startingApp] });
                Assert.DoesNotContain("−12 dB", AutomationProperties.GetName(micHeader),
                    "Re-registration must clear stale focused dB.");
                Assert.Contains("無音", AutomationProperties.GetName(micHeader));

                // 5. Permission denied texts (Microphone vs App) & Unconfirmed Input warning persisting even after row delete!
                SourceSnapshot micDenied = runningMicWithDb with
                {
                    RuntimeState = CaptureState.Failed,
                    ErrorCode = unchecked((int)0x80070005),
                    StatusText = "マイクの使用許可を確認してから選び直してください",
                    NeedsReselect = true,
                    Meter = MeterSnapshot.Empty
                };
                SourceSnapshot appDenied = startingApp with
                {
                    RuntimeState = CaptureState.Failed,
                    ErrorCode = unchecked((int)0x80070005),
                    StatusText = "アプリの音を取得できません。選び直してください",
                    NeedsReselect = true,
                    Meter = MeterSnapshot.Empty
                };
                applySnap(baseSnap with { Mode = AppMode.Stopped, StatusText = "停止中", Sources = [micDenied, appDenied] });
                Assert.AreEqual("マイクの使用許可を確認してから選び直してください", micHeader.StatusTextForTests.Text);
                Assert.AreEqual("アプリの音を取得できません。選び直してください", appHeader.StatusTextForTests.Text);

                int assertiveBefore = win.AssertiveAnnouncementCountForTests;
                int politeBefore = win.PoliteAnnouncementCountForTests;
                applySnap(baseSnap with { Mode = AppMode.Stopped, StatusText = "停止中", Sources = [], HasUnconfirmedInputs = true });
                Assert.AreEqual(assertiveBefore + 1, win.AssertiveAnnouncementCountForTests,
                    "Unconfirmed input transition must announce via AssertiveLiveRegion.");
                Assert.AreEqual(politeBefore, win.PoliteAnnouncementCountForTests,
                    "Unconfirmed input transition must not duplicate to PoliteLiveRegion.");
                Assert.Contains("入力の終了を確認できません。解消しない場合はこのミキサーを終了してください", win.StatusGuidanceTextForTests.Text);
                Assert.DoesNotContain("音は取り込んでいません", win.StatusGuidanceTextForTests.Text,
                    "Must not claim no audio is captured while unconfirmed inputs exist, even after row deletion.");

                // 6. Responsive layout in Preview across widths 540 & 1280, text 100% & 200%, 3 themes:
                // StopAll unclipped, StatusIconHost uses PreviewBrush (HC matches InkBrush), sticky headers positive, BannerScrollViewer scrollable!
                applySnap(baseSnap with { Mode = AppMode.Preview, StatusText = "入力メーター動作中", Sources = [runningMicWithDb] });
                foreach (AppThemeMode theme in new[] { AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.HighContrast })
                {
                    foreach (double scale in new[] { 1.0, 2.0 })
                    {
                        win.ApplyTheme(theme, scale);
                        if (theme == AppThemeMode.HighContrast)
                        {
                            var previewBrush = (SolidColorBrush)win.Resources["PreviewBrush"];
                            var inkBrush = (SolidColorBrush)win.Resources["InkBrush"];
                            Assert.AreEqual(inkBrush.Color, previewBrush.Color, "HighContrast PreviewBrush must match system/ink text color.");
                        }
                        foreach ((double w, double h) in new[] { (540.0, 420.0), (1280.0, 780.0) })
                        {
                            win.Width = w;
                            win.Height = h;
                            win.UpdateResponsiveHeaderPlacement(w);
                            win.UpdateBannerScrollMaxHeight();
                            StaTestRunner.RenderWindowOffscreen(win, (int)w, (int)h);

                            Visual root = (Visual)win.Content;
                            Button stopAll = win.StopAllButtonForTests;
                            Point stopPos = stopAll.TransformToAncestor(root).Transform(new Point(0, 0));
                            Assert.IsGreaterThan(0.0, stopAll.ActualWidth);
                            Assert.IsGreaterThanOrEqualTo(0.0, stopPos.X);
                            Assert.IsLessThanOrEqualTo(w + 1.0, stopPos.X + stopAll.ActualWidth);
                            Assert.IsNotNull(win.StatusIconHostForTests.Content);
                            Assert.IsGreaterThan(0.0, win.DestHeaderScrollViewerForTests.ActualHeight);
                            Assert.IsGreaterThan(0.0, win.BannerScrollViewerForTests.MaxHeight);
                            win.BannerScrollViewerForTests.ScrollToBottom();
                            Assert.IsGreaterThan(0.0, win.StatusGuidanceTextForTests.ActualHeight);
                        }
                    }
                }
            }
            finally
            {
                ctrl.StopAll();
                SpinWait.SpinUntil(() => !ctrl.GetSnapshot().IsStopping, 5_000);
                win.Close();
            }

            // 7. DemoRuntime startup creates 0 captures & 0 outputs; Preview creates captures and 0 outputs!
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            Assert.IsEmpty(demo.Captures.Created, "DemoRuntime initialization must not start capture timers.");
            Assert.IsEmpty(demo.Outputs.Created, "DemoRuntime initialization must not create outputs.");
            demo.Controller.StartPreview();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Preview && !demo.Controller.GetSnapshot().IsStarting, 5_000));
            Assert.IsNotEmpty(demo.Captures.Created);
            Assert.IsEmpty(demo.Outputs.Created, "Demo Preview must never create DemoOutputHandle.");
            demo.Controller.StopAll();
            Assert.IsTrue(SpinWait.SpinUntil(() => demo.Controller.GetSnapshot().Mode == AppMode.Stopped && !demo.Controller.GetSnapshot().IsStopping, 5_000));
        });
    }

    private sealed class ScriptedUiCaptureFactory : ICaptureFactory
    {
        public Action<DemoCaptureHandle>? Configure { get; set; }
        public ICaptureHandle CreateForMicrophone(string deviceId)
        {
            var h = new DemoCaptureHandle($"mic:{deviceId}", 0f, 440f, autoFeedAudio: false);
            Configure?.Invoke(h);
            return h;
        }
        public ICaptureHandle CreateForApp(ProcessKey appKey)
        {
            var h = new DemoCaptureHandle($"app:{appKey.ProcessId}", 0f, 440f, autoFeedAudio: false);
            Configure?.Invoke(h);
            return h;
        }
    }

    private sealed class BlockingStopUiCaptureHandle : ICaptureHandle
    {
        public HwSoundMix.Mixing.AudioQueue Queue { get; } = new();
        public ManualResetEventSlim StopEntered { get; } = new(false);
        public ManualResetEventSlim ReleaseStop { get; } = new(false);
        private CaptureState state = CaptureState.Stopped;
        public CaptureStatus Status => new(state, 0, 0, 0);
        public void Start() { Queue.Start(); state = CaptureState.Running; }
        public void Stop()
        {
            StopEntered.Set();
            ReleaseStop.Wait();
            Queue.Stop();
            state = CaptureState.Stopped;
        }
        public void Dispose() { Queue.Stop(); state = CaptureState.Stopped; }
    }

    private sealed class BlockingStopUiCaptureFactory : ICaptureFactory
    {
        public BlockingStopUiCaptureHandle? LastCreated { get; private set; }
        public ICaptureHandle CreateForMicrophone(string deviceId) => LastCreated = new BlockingStopUiCaptureHandle();
        public ICaptureHandle CreateForApp(ProcessKey appKey) => LastCreated = new BlockingStopUiCaptureHandle();
    }

    [TestMethod]
    public void Pr2_SaveAsOverlayCancelsPreviewSwitchAndBlocksStartEvenAfterClosing()
    {
        StaTestRunner.Run(() =>
        {
            var destCatalog = new ScriptedDestinationCatalog
            {
                Playbacks = [new OutputDeviceInfo("real-ear-1", "モニター出力", DestinationKind.Ear, IsPlaceholder: false)],
                VirtualMics = [new OutputDeviceInfo("real-vmic-1", "通話Aへ", DestinationKind.VirtualMic, IsPlaceholder: false)]
            };
            var captureFactory = new BlockingStopUiCaptureFactory();
            var outputFactory = new DemoOutputFactory();
            using var ctrl = new AppController(
                captureFactory,
                outputFactory,
                new DemoSourceCatalog(),
                destCatalog,
                new InMemoryPresetStoreForUi());

            var win = new MainWindow(ctrl, isDemoMode: false, ownsController: false);
            win.StopPollingForTests();

            try
            {
                ctrl.AddMicrophoneSource(new Microphone("mic-1", "自分のマイク"));
                ctrl.AddDestination(destCatalog.Playbacks[0]);
                ctrl.AddDestination(destCatalog.VirtualMics[0]);

                // Case 1: Open SaveAs while preview->send switch is waiting on input stop; complete stop while SaveAs is STILL open.
                ctrl.StartPreview();
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Preview && !ctrl.GetSnapshot().IsStarting, 5_000));
                BlockingStopUiCaptureHandle cap1 = captureFactory.LastCreated!;
                ctrl.StartSend();
                Assert.IsTrue(cap1.StopEntered.Wait(TimeSpan.FromSeconds(5)));

                win.OpenSaveAsOverlay("my-preset");
                Assert.IsTrue(win.IsSaveAsOverlayOpen);
                AppSnapshot whileOpen = ctrl.GetSnapshot();
                Assert.IsFalse(whileOpen.CanStartPreview);
                Assert.IsFalse(whileOpen.CanStartCheck);
                Assert.IsFalse(whileOpen.CanStartSend);
                Assert.IsFalse(win.PreviewMeterButtonForTests.IsEnabled);
                Assert.IsFalse(win.StartCheckButtonForTests.IsEnabled);
                Assert.IsFalse(win.StartSendButtonForTests.IsEnabled);

                // Complete input stop while SaveAs is open -> must stay Stopped (never start Sending!).
                cap1.ReleaseStop.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => !ctrl.GetSnapshot().IsStopping, 5_000));
                Assert.AreEqual(AppMode.Stopped, ctrl.GetSnapshot().Mode);
                Assert.IsEmpty(outputFactory.Created);

                // Direct start calls while SaveAs is open must also be rejected!
                ctrl.StartPreview();
                ctrl.StartCheck();
                ctrl.StartSend();
                Assert.AreEqual(AppMode.Stopped, ctrl.GetSnapshot().Mode);

                // Close SaveAs via Escape -> now manual start works again.
                Assert.IsTrue(win.DispatchKeyDown(Key.Escape, ctrl: false, shift: false, win.SaveAsInputBoxForTests));
                Assert.IsFalse(win.IsSaveAsOverlayOpen);
                Assert.IsTrue(ctrl.GetSnapshot().CanStartPreview);

                // Case 2: Open SaveAs AND close it BEFORE input stop completes -> reservation must NOT revive!
                ctrl.StartPreview();
                Assert.IsTrue(SpinWait.SpinUntil(() => ctrl.GetSnapshot().Mode == AppMode.Preview && !ctrl.GetSnapshot().IsStarting, 5_000));
                BlockingStopUiCaptureHandle cap2 = captureFactory.LastCreated!;
                ctrl.StartSend();
                Assert.IsTrue(cap2.StopEntered.Wait(TimeSpan.FromSeconds(5)));

                win.OpenSaveAsOverlay("my-preset-2");
                Assert.IsTrue(win.IsSaveAsOverlayOpen);
                Assert.IsTrue(win.DispatchKeyDown(Key.Escape, ctrl: false, shift: false, win.SaveAsInputBoxForTests));
                Assert.IsFalse(win.IsSaveAsOverlayOpen);

                cap2.ReleaseStop.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => !ctrl.GetSnapshot().IsStopping, 5_000));
                Assert.AreEqual(AppMode.Stopped, ctrl.GetSnapshot().Mode);
                Assert.IsEmpty(outputFactory.Created, "Closing SaveAs must not revive the cancelled switch reservation.");
            }
            finally
            {
                captureFactory.LastCreated?.ReleaseStop.Set();
                ctrl.StopAll();
                SpinWait.SpinUntil(() => !ctrl.GetSnapshot().IsStopping, 5_000);
                win.Close();
            }
        });
    }

    private static IEnumerable<TextBlock> FindAllTextBlocks(DependencyObject root)
    {
        foreach (object childObj in LogicalTreeHelper.GetChildren(root))
        {
            if (childObj is TextBlock tb)
                yield return tb;
            if (childObj is DependencyObject childDep)
            {
                foreach (TextBlock nested in FindAllTextBlocks(childDep))
                    yield return nested;
            }
        }
    }

    private sealed class ScriptedDestinationCatalog : IDestinationCatalog
    {
        public IReadOnlyList<OutputDeviceInfo> VirtualMics { get; set; } = [];
        public IReadOnlyList<OutputDeviceInfo> Playbacks { get; set; } = [];
        public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() => VirtualMics;
        public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() => Playbacks;
    }

    private sealed class ScriptedLiveOutputFactory(
        Func<IOutputHandle> createEar,
        Func<IOutputHandle> createVirtualMic) : IOutputFactory
    {
        public IOutputHandle CreateEar(string deviceId) => createEar();
        public IOutputHandle CreateVirtualMic(string deviceId) => createVirtualMic();
    }

    private sealed class ScriptedTestLiveOutput(Func<LiveOutputContext, StopResult> run) : LiveOutputBase
    {
        protected override StopResult RunAfterRegistered(LiveOutputContext context) => run(context);
    }

    private sealed class InMemoryPresetStoreForUi(bool failSave = false) : IPresetStore
    {
        public IReadOnlyList<string> ListNames() => [];
        public string? ReadJson(string name) => null;
        public void WriteJsonAtomic(string name, string json)
        {
            if (failSave) throw new IOException();
        }
        public void Delete(string name) { }
    }
}
