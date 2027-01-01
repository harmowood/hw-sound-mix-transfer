using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using HwSoundMix.App.Controls;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.App.Theme;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Tests;

[TestClass]
public sealed class UiPolishIssue88Tests
{
    private sealed class FailingSettingsLauncher : ISystemSettingsLauncher
    {
        public SystemSettingsLaunchResult OpenVolumeMixer() =>
            new WindowsSystemSettingsLauncher(_ => throw new Win32Exception(2, "Simulated failure")).OpenVolumeMixer();
    }

    [TestMethod]
    public void EarOverlapBanner_ToggleAndErrorDisplay_DoesNotShiftMixerTableOrButtonsVertically()
    {
        StaTestRunner.Run(() =>
        {
            foreach (double textScale in new[] { 1.0, 2.0 })
            {
                using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
                var window = new MainWindow(
                    demo.Controller,
                    isDemoMode: true,
                    ownsController: false,
                    onShutdownRequestedAsync: null,
                    systemSettingsLauncher: new FailingSettingsLauncher());
                window.StopPollingForTests();
                window.ApplyTheme(AppThemeMode.Light, textScale);

                try
                {
                    AppSnapshot initial = demo.Controller.GetSnapshot();
                    int appId = initial.Sources.First(s => s.Kind == SourceKind.App).Id;
                    int earId = initial.Destinations.First(d => d.Kind == DestinationKind.Ear).Id;

                    // Start in Checking with all app->ear cells muted so EarOverlapBanner is initially collapsed.
                    foreach (SourceSnapshot src in initial.Sources.Where(s => s.Kind == SourceKind.App))
                        demo.Controller.SetCellMute(src.Id, earId, true);
                    demo.Controller.StartCheck();
                    Assert.IsTrue(SpinWait.SpinUntil(
                        () => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStarting,
                        5_000));
                    window.ForceApplySnapshotForTests();

                    StaTestRunner.RunInOffscreenHost(window, 1280, 780, (host, _) =>
                    {
                        void Flush()
                        {
                            host.UpdateLayout();
                            StaTestRunner.PumpDispatcher();
                            host.UpdateLayout();
                        }

                        Flush();
                        Assert.AreEqual(Visibility.Collapsed, window.EarOverlapBannerForTests.Visibility);
                        Assert.AreEqual(Visibility.Visible, window.EarOverlapScrollViewerForTests.Visibility);

                        DestinationHeaderControl destHeader = window.GetDestHeaderForTests(earId)!;
                        SourceHeaderControl srcHeader = window.GetSourceHeaderForTests(appId)!;
                        TableCellControl cell = window.GetCellForTests(appId, earId)!;

                        double tableY0 = window.TableFrameContainerForTests.TranslatePoint(new Point(0, 0), host).Y;
                        double tableH0 = window.TableFrameContainerForTests.ActualHeight;
                        double slotH0 = window.EarOverlapScrollViewerForTests.ActualHeight;
                        double destY0 = destHeader.TranslatePoint(new Point(0, 0), host).Y;
                        double srcY0 = srcHeader.TranslatePoint(new Point(0, 0), host).Y;
                        double cellY0 = cell.TranslatePoint(new Point(0, 0), host).Y;
                        double muteBtnY0 = cell.MuteButton.TranslatePoint(new Point(0, 0), host).Y;
                        double listenBtnY0 = cell.ListenButton.TranslatePoint(new Point(0, 0), host).Y;

                        // 1. Show EarOverlapBanner (unmute app -> ear).
                        demo.Controller.SetCellMute(appId, earId, false);
                        window.ForceApplySnapshotForTests();
                        Flush();
                        Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
                        Assert.AreEqual(Visibility.Visible, window.EarOverlapScrollViewerForTests.Visibility);

                        Assert.AreEqual(tableY0, window.TableFrameContainerForTests.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Table Y shifted on show (scale={textScale}).");
                        Assert.AreEqual(tableH0, window.TableFrameContainerForTests.ActualHeight, 0.01, $"Table height shifted on show (scale={textScale}).");
                        Assert.AreEqual(slotH0, window.EarOverlapScrollViewerForTests.ActualHeight, 0.01, $"EarOverlap slot height shifted on show (scale={textScale}).");
                        Assert.AreEqual(destY0, destHeader.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"DestHeader Y shifted on show (scale={textScale}).");
                        Assert.AreEqual(srcY0, srcHeader.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"SourceHeader Y shifted on show (scale={textScale}).");
                        Assert.AreEqual(cellY0, cell.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Cell Y shifted on show (scale={textScale}).");
                        Assert.AreEqual(muteBtnY0, cell.MuteButton.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Mute button Y shifted on show (scale={textScale}).");
                        Assert.AreEqual(listenBtnY0, cell.ListenButton.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Listen button Y shifted on show (scale={textScale}).");

                        // 2. Show EarOverlapLaunchErrorText inside EarOverlapBanner.
                        InvokeButton(window, window.OpenVolumeMixerButtonForTests);
                        Flush();
                        Assert.AreEqual(Visibility.Visible, window.EarOverlapLaunchErrorTextForTests.Visibility);

                        Assert.AreEqual(tableY0, window.TableFrameContainerForTests.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Table Y shifted on launch error (scale={textScale}).");
                        Assert.AreEqual(tableH0, window.TableFrameContainerForTests.ActualHeight, 0.01, $"Table height shifted on launch error (scale={textScale}).");
                        Assert.AreEqual(slotH0, window.EarOverlapScrollViewerForTests.ActualHeight, 0.01, $"EarOverlap slot height shifted on launch error (scale={textScale}).");
                        Assert.AreEqual(destY0, destHeader.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"DestHeader Y shifted on launch error (scale={textScale}).");
                        Assert.AreEqual(srcY0, srcHeader.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"SourceHeader Y shifted on launch error (scale={textScale}).");
                        Assert.AreEqual(cellY0, cell.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Cell Y shifted on launch error (scale={textScale}).");
                        Assert.AreEqual(muteBtnY0, cell.MuteButton.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Mute button Y shifted on launch error (scale={textScale}).");
                        Assert.AreEqual(listenBtnY0, cell.ListenButton.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Listen button Y shifted on launch error (scale={textScale}).");

                        // 3. Dismiss EarOverlapBanner -> Y and heights remain identical.
                        InvokeButton(window, window.DismissEarOverlapButtonForTests);
                        Flush();
                        Assert.AreEqual(Visibility.Collapsed, window.EarOverlapBannerForTests.Visibility);
                        Assert.AreEqual(Visibility.Visible, window.EarOverlapScrollViewerForTests.Visibility);

                        Assert.AreEqual(tableY0, window.TableFrameContainerForTests.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Table Y shifted on dismiss (scale={textScale}).");
                        Assert.AreEqual(tableH0, window.TableFrameContainerForTests.ActualHeight, 0.01, $"Table height shifted on dismiss (scale={textScale}).");
                        Assert.AreEqual(slotH0, window.EarOverlapScrollViewerForTests.ActualHeight, 0.01, $"EarOverlap slot height shifted on dismiss (scale={textScale}).");
                        Assert.AreEqual(cellY0, cell.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Cell Y shifted on dismiss (scale={textScale}).");
                        Assert.AreEqual(muteBtnY0, cell.MuteButton.TranslatePoint(new Point(0, 0), host).Y, 0.01, $"Mute button Y shifted on dismiss (scale={textScale}).");
                    });
                }
                finally
                {
                    demo.Controller.StopAll();
                    SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().IsStopping, 5_000);
                    window.Close();
                }
            }
        });
    }

    [TestMethod]
    public void EarOverlapBanner_ScrolledToBottom_ToggleAndErrorDisplay_DoesNotShiftBottomRowOrViewportHeight()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            // Add extra app sources so the mixer table has a clear vertical scrollbar at 1280x780.
            for (int i = 0; i < 8; i++)
            {
                demo.Controller.AddAppSource(new HwSoundMix.Capture.PlayingApp(
                    new HwSoundMix.Capture.ProcessKey(9000 + i, 1000 + i),
                    $"ExtraApp{i}.exe"));
            }

            var window = new MainWindow(
                demo.Controller,
                isDemoMode: true,
                ownsController: false,
                onShutdownRequestedAsync: null,
                systemSettingsLauncher: new FailingSettingsLauncher());
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 1.0);

            try
            {
                AppSnapshot initial = demo.Controller.GetSnapshot();
                int earId = initial.Destinations.First(d => d.Kind == DestinationKind.Ear).Id;
                int bottomAppId = initial.Sources.Last(s => s.Kind == SourceKind.App).Id;

                foreach (SourceSnapshot src in initial.Sources.Where(s => s.Kind == SourceKind.App))
                    demo.Controller.SetCellMute(src.Id, earId, true);

                demo.Controller.StartCheck();
                Assert.IsTrue(SpinWait.SpinUntil(
                    () => demo.Controller.GetSnapshot().Mode == AppMode.Checking && !demo.Controller.GetSnapshot().IsStarting,
                    5_000));
                window.ForceApplySnapshotForTests();

                StaTestRunner.RunInOffscreenHost(window, 1280, 780, (host, _) =>
                {
                    void Flush()
                    {
                        host.UpdateLayout();
                        StaTestRunner.PumpDispatcher();
                        host.UpdateLayout();
                    }

                    Flush();
                    ScrollViewer bodyScroll = window.BodyScrollViewerForTests;
                    Assert.IsGreaterThan(0.0, bodyScroll.ScrollableHeight, "Table must be vertically scrollable for bottom-row test.");

                    // Scroll mixer table all the way to the bottom.
                    bodyScroll.ScrollToBottom();
                    Flush();
                    Assert.IsGreaterThan(0.0, bodyScroll.VerticalOffset);

                    SourceHeaderControl bottomSrcHeader = window.GetSourceHeaderForTests(bottomAppId)!;
                    TableCellControl bottomCell = window.GetCellForTests(bottomAppId, earId)!;

                    double viewportH0 = bodyScroll.ViewportHeight;
                    double scrollOffset0 = bodyScroll.VerticalOffset;
                    double tableH0 = window.TableFrameContainerForTests.ActualHeight;
                    double bottomSrcY0 = bottomSrcHeader.TranslatePoint(new Point(0, 0), host).Y;
                    double bottomCellY0 = bottomCell.TranslatePoint(new Point(0, 0), host).Y;
                    double bottomMuteY0 = bottomCell.MuteButton.TranslatePoint(new Point(0, 0), host).Y;
                    double bottomListenY0 = bottomCell.ListenButton.TranslatePoint(new Point(0, 0), host).Y;

                    // 1. Show EarOverlapBanner -> bottom row and viewport height must not move.
                    demo.Controller.SetCellMute(bottomAppId, earId, false);
                    window.ForceApplySnapshotForTests();
                    Flush();
                    Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
                    Assert.AreEqual(tableH0, window.TableFrameContainerForTests.ActualHeight, 0.01);
                    Assert.AreEqual(viewportH0, bodyScroll.ViewportHeight, 0.01);
                    Assert.AreEqual(scrollOffset0, bodyScroll.VerticalOffset, 0.01);
                    Assert.AreEqual(bottomSrcY0, bottomSrcHeader.TranslatePoint(new Point(0, 0), host).Y, 0.01);
                    Assert.AreEqual(bottomCellY0, bottomCell.TranslatePoint(new Point(0, 0), host).Y, 0.01);
                    Assert.AreEqual(bottomMuteY0, bottomCell.MuteButton.TranslatePoint(new Point(0, 0), host).Y, 0.01);
                    Assert.AreEqual(bottomListenY0, bottomCell.ListenButton.TranslatePoint(new Point(0, 0), host).Y, 0.01);

                    // 2. Show launch error inside EarOverlapBanner -> still zero shift.
                    InvokeButton(window, window.OpenVolumeMixerButtonForTests);
                    Flush();
                    Assert.AreEqual(Visibility.Visible, window.EarOverlapLaunchErrorTextForTests.Visibility);
                    Assert.AreEqual(tableH0, window.TableFrameContainerForTests.ActualHeight, 0.01);
                    Assert.AreEqual(viewportH0, bodyScroll.ViewportHeight, 0.01);
                    Assert.AreEqual(scrollOffset0, bodyScroll.VerticalOffset, 0.01);
                    Assert.AreEqual(bottomCellY0, bottomCell.TranslatePoint(new Point(0, 0), host).Y, 0.01);
                    Assert.AreEqual(bottomMuteY0, bottomCell.MuteButton.TranslatePoint(new Point(0, 0), host).Y, 0.01);

                    // 3. Dismiss EarOverlapBanner -> bottom row must not jump down.
                    InvokeButton(window, window.DismissEarOverlapButtonForTests);
                    Flush();
                    Assert.AreEqual(Visibility.Collapsed, window.EarOverlapBannerForTests.Visibility);
                    Assert.AreEqual(tableH0, window.TableFrameContainerForTests.ActualHeight, 0.01);
                    Assert.AreEqual(viewportH0, bodyScroll.ViewportHeight, 0.01);
                    Assert.AreEqual(scrollOffset0, bodyScroll.VerticalOffset, 0.01);
                    Assert.AreEqual(bottomSrcY0, bottomSrcHeader.TranslatePoint(new Point(0, 0), host).Y, 0.01);
                    Assert.AreEqual(bottomCellY0, bottomCell.TranslatePoint(new Point(0, 0), host).Y, 0.01);
                    Assert.AreEqual(bottomMuteY0, bottomCell.MuteButton.TranslatePoint(new Point(0, 0), host).Y, 0.01);
                    Assert.AreEqual(bottomListenY0, bottomCell.ListenButton.TranslatePoint(new Point(0, 0), host).Y, 0.01);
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
    public void EarOverlapAdvisory_EmbedsHeadphoneIconWithDynamicResourceAndNaturalUiaName()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            window.StopPollingForTests();

            try
            {
                demo.Controller.OpenReselectDestinationOverlay(demo.Controller.GetSnapshot().Destinations[0].Id);
                Assert.IsTrue(SpinWait.SpinUntil(() => !demo.Controller.GetSnapshot().Overlay.IsLoading, 5_000));
                window.ForceApplySnapshotForTests();

                StaTestRunner.RunInOffscreenHost(window, 1280, 780, (host, _) =>
                {
                    foreach (AppThemeMode theme in new[] { AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.HighContrast })
                    {
                        window.ApplyTheme(theme, 1.0);
                        host.UpdateLayout();
                        StaTestRunner.PumpDispatcher();
                        host.UpdateLayout();

                        var expectedBrush = window.Resources["BannerFgBrush"] as Brush;
                        Assert.IsNotNull(expectedBrush, $"BannerFgBrush must exist in {theme} theme.");

                        TextBlock mainText = window.EarOverlapBannerTextForTests;
                        TextBlock? overlayText = window.OverlayEarOverlapAdvisoryTextForTests;
                        Assert.IsNotNull(overlayText);

                        VerifyAdvisoryTextBlock(mainText, expectedBrush, $"MainBanner/{theme}");
                        VerifyAdvisoryTextBlock(overlayText, expectedBrush, $"Overlay/{theme}");
                    }
                });

                demo.Controller.CloseOverlay();
                window.ForceApplySnapshotForTests();
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(490.0, 490.0)]
    [DataRow(600.0, 600.0)]
    [DataRow(1040.0, 600.0)]
    [DataRow(0.0, 600.0)]
    [DataRow(-1.0, 600.0)]
    [DataRow(double.NaN, 600.0)]
    [DataRow(double.PositiveInfinity, 600.0)]
    [DataRow(double.NegativeInfinity, 600.0)]
    public void ComputeEffectiveMinHeight_ClampsToValidWorkArea(double height, double expected)
    {
        Assert.AreEqual(expected, MainWindow.ComputeEffectiveMinHeight(height));
    }

    [TestMethod]
    public void ShortWorkArea_KeepsFooterAndOverlapSlotInsideWindow()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(demo.Controller, ownsController: false);
            try
            {
                window.StopPollingForTests();
                window.ApplyWorkAreaHeight(490);
                Assert.AreEqual(490.0, window.MinHeight);
                Assert.AreEqual(490.0, window.Height);
                window.ForceApplySnapshotForTests();
                StaTestRunner.RunInOffscreenHost(window, 960, window.Height, (host, _) =>
                {
                    foreach (FrameworkElement element in new FrameworkElement[] { window.UndoButton, window.EarOverlapScrollViewerForTests })
                    {
                        double top = element.TranslatePoint(new Point(), host).Y;
                        Assert.IsGreaterThan(0.0, element.ActualHeight);
                        Assert.IsTrue(top >= 0 && top + element.ActualHeight <= host.ActualHeight, element.Name);
                    }
                });
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void MinWindowSize_At100PercentTextScale_KeepsSourceRowViewportVisible()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(demo.Controller, isDemoMode: false, ownsController: false);
            window.StopPollingForTests();
            window.ApplyTheme(AppThemeMode.Light, 1.0);
            window.ForceApplySnapshotForTests();

            try
            {
                window.ApplyWorkAreaHeight(1040);
                double vpAtMin = 0;
                StaTestRunner.RunInOffscreenHost(window, window.MinWidth, window.MinHeight, (host, _) =>
                {
                    vpAtMin = window.BodyScrollViewerForTests.ViewportHeight;
                });

                Assert.IsGreaterThanOrEqualTo(50.0, vpAtMin,
                    $"At min size ({window.MinWidth}x{window.MinHeight}, 100% text), BodyScrollViewer.ViewportHeight must be >= 50px (actual: {vpAtMin:F2}px).");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void MonitorOutputWording_UnifiedAcrossUiAndCore()
    {
        StaTestRunner.Run(() =>
        {
            using var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: false);
            var window = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false);
            window.StopPollingForTests();
            window.ForceApplySnapshotForTests();

            try
            {
                Assert.AreEqual("モニター出力で確認", AutomationProperties.GetName(window.StartCheckButtonForTests));

                DestinationSnapshot ear = demo.Controller.GetSnapshot().Destinations.Single(d => d.Kind == DestinationKind.Ear);
                Assert.AreEqual("モニター出力", ear.Name);
                string headerAccessibleName = DestinationHeaderControl.BuildAccessibleName(ear, isListening: false);
                Assert.Contains("モニター出力", headerAccessibleName);
                Assert.DoesNotContain("自分の耳", headerAccessibleName);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void VerifyAdvisoryTextBlock(TextBlock textBlock, Brush expectedBrush, string context)
    {
        string visibleText = string.Concat(textBlock.Inlines.OfType<Run>().Select(r => r.Text));
        Assert.DoesNotContain("［聴］", visibleText, $"{context}: literal ［聴］ must be replaced by headphone icon.");
        Assert.DoesNotContain("自分の耳", visibleText, $"{context}: old wording must not appear.");
        Assert.Contains("モニター出力", visibleText, $"{context}: new wording must appear.");

        string uiaName = AutomationProperties.GetName(textBlock);
        Assert.AreEqual(DestinationValidator.EarOverlapAdvisoryText, uiaName, $"{context}: UIA name must match natural spoken text.");
        Assert.Contains("リスニングボタン", uiaName, $"{context}: UIA name must use natural Japanese for listen button.");
        Assert.Contains("モニター出力", uiaName, $"{context}: UIA name must use モニター出力.");
        Assert.DoesNotContain("［聴］", uiaName, $"{context}: UIA name must not contain ［聴］.");

        InlineUIContainer[] containers = textBlock.Inlines.OfType<InlineUIContainer>().ToArray();
        Assert.HasCount(1, containers, $"{context}: expected exactly one embedded headphone icon.");
        Assert.IsInstanceOfType<Viewbox>(containers[0].Child);
        var viewbox = (Viewbox)containers[0].Child;
        Assert.IsInstanceOfType<Canvas>(viewbox.Child);
        var canvas = (Canvas)viewbox.Child;
        Path? path = canvas.Children.OfType<Path>().FirstOrDefault();
        Assert.IsNotNull(path, $"{context}: headphone icon Path missing.");
        Assert.AreSame(Icons.Headphones, path.Data, $"{context}: icon geometry must be Icons.Headphones.");
        Assert.AreEqual(expectedBrush.ToString(), path.Stroke?.ToString(), $"{context}: icon stroke must follow DynamicResource BannerFgBrush.");
    }

    private static void InvokeButton(MainWindow window, Button button)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(button)!;
        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!;
        invoke.Invoke();
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Input);
    }
}
