using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Documents;
using HwSoundMix.App;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.Capture;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.M3.Wpf.Acceptance.Tests;

[TestClass]
public sealed class OutputWindowTests
{
    [STATestMethod]
    public void Cond12_AnnouncementsAndDemo()
    {
        using var demo = new DemoRuntime(autoFeedAudio: false);
        var ui = demo.Controller;
        var window = new MainWindow(ui, isDemoMode: true, ownsController: false);
        window.StopPollingForTests();
        try
        {
            window.ForceApplySnapshotForTests();
            Assert.Contains("見本モード", window.Title);
            Assert.Contains("見本", window.DemoBadgeTextForTests.Text);
            Assert.IsEmpty(demo.Outputs.Created);
            var initial = ui.GetSnapshot();
            Assert.IsTrue(initial.Destinations.All(d => d.IsPlaceholder));
            var ear = initial.Destinations.Single(d => d.Kind == DestinationKind.Ear);
            ui.OpenReselectDestinationOverlay(ear.Id);
            Assert.IsTrue(SpinWait.SpinUntil(() => !ui.GetSnapshot().Overlay.IsLoading, TimeSpan.FromSeconds(10)));
            window.ForceApplySnapshotForTests();
            var advisory = window.OverlayEarOverlapAdvisoryTextForTests;
            Assert.IsNotNull(advisory);
            string advisoryVisible = string.Concat(advisory.Inlines.OfType<Run>().Select(r => r.Text));
            Assert.Contains("二重", advisoryVisible);
            Assert.IsTrue(advisory.Inlines.OfType<InlineUIContainer>().Any());
            Assert.AreEqual(DestinationValidator.EarOverlapAdvisoryText, AutomationProperties.GetName(advisory));
            ui.CloseOverlay();
            window.ForceApplySnapshotForTests();
            var mic = initial.Destinations.First(d => d.Kind == DestinationKind.VirtualMic);
            var app = initial.Sources.First(s => s.Kind == SourceKind.App);
            ui.SetColumnMute(ear.Id, false);
            ui.SetRowMute(app.Id, false);
            ui.SetCellMute(app.Id, ear.Id, false);
            var checking = ui.GetSnapshot() with { Mode = AppMode.Checking };
            // Inject snapshots without starting the OS audio stack or a dispatcher loop.
            var apply = typeof(MainWindow).GetMethod("ApplySnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
                .CreateDelegate<Action<AppSnapshot>>(window);
            apply(checking);
            Assert.AreEqual(Visibility.Visible, window.EarOverlapBannerForTests.Visibility);
            var text = window.EarOverlapBannerTextForTests;
            string bannerVisible = string.Concat(text.Inlines.OfType<Run>().Select(r => r.Text));
            Assert.IsTrue(text.Inlines.OfType<InlineUIContainer>().Any());
            Assert.Contains("二重", bannerVisible);
            Assert.DoesNotContain("［聴］", bannerVisible);
            string spoken = AutomationProperties.GetName(text);
            foreach (string word in new[] { "二重", "リスニングボタン", "モニター出力", "ミュート", "相手への音は変わりません" })
                Assert.Contains(word, spoken);
            Assert.AreEqual(DestinationValidator.EarOverlapAdvisoryText, spoken);
            Assert.Contains(spoken, window.LastPoliteAnnouncementForTests);

            void Show(CaptureState state, OutputWaitReason reason, string? message)
            {
                var changed = mic with { RuntimeState = state, WaitReason = reason, StatusText = message };
                apply(checking with { Mode = AppMode.Sending,
                    Destinations = checking.Destinations.Select(d => d.Id == mic.Id ? changed : d).ToArray() });
                var header = window.GetDestHeaderForTests(mic.Id)!;
                if (message != null)
                {
                    Assert.AreEqual(message, header.StatusTextForTests.Text);
                    Assert.Contains(message, AutomationProperties.GetName(header));
                }
                else Assert.AreEqual(Visibility.Collapsed, header.StatusTextForTests.Visibility);
            }
            Show(CaptureState.Starting, OutputWaitReason.Preparing, "開始しています");
            const string waiting = "受け手で仮想マイクを選んでください";
            Show(CaptureState.Starting, OutputWaitReason.WaitingForCapture, waiting);
            Assert.Contains(waiting, window.LastPoliteAnnouncementForTests);
            Show(CaptureState.Running, OutputWaitReason.None, null);
        }
        finally { window.Close(); }
    }
}
