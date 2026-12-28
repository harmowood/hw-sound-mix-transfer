using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using HwSoundMix.App.Controls;
using HwSoundMix.App.Core;
using HwSoundMix.App.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.M3.Wpf.Acceptance.Tests;

[TestClass]
public sealed class WpfTests
{
    [STATestMethod]
    public void VolumeAutomation()
    {
        var bar = new VolumeBarControl { VolumePercent = 65 };
        var peer = UIElementAutomationPeer.CreatePeerForElement(bar)!;
        var range = (IRangeValueProvider)peer.GetPattern(PatternInterface.RangeValue)!;
        var changes = new List<int>();
        bar.VolumeChanged += changes.Add;
        Assert.AreEqual(5d, range.SmallChange);
        Assert.AreEqual(0d, range.Minimum);
        Assert.AreEqual(200d, range.Maximum);
        range.SetValue(75);
        bar.IsLocked = true;
        Assert.IsTrue(range.IsReadOnly);
        try { range.SetValue(100); }
        catch (InvalidOperationException) { /* UI Automation can reject a read-only write. */ }
        Assert.AreEqual(75d, range.Value);
        CollectionAssert.AreEqual(new[] { 75 }, changes);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void MuteAnnouncement(bool muted)
    {
        var cell = new CellSnapshot(1, 2, 65, muted, true, true, true, true,
            "行でミュート中、列でミュート中", false, false, true, null);
        string text = TableCellControl.BuildAccessibleName(cell, "音源A", "送り先B", null);
        foreach (string part in new[] { "音源A", "送り先B", "65%", "ロック中", "行でミュート中", "列でミュート中" })
            Assert.Contains(part, text);
        Assert.AreEqual(muted, text.Split('、').Contains("ミュート"));
    }

    [TestMethod]
    [DataRow(OverlayKind.AddSource)]
    [DataRow(OverlayKind.ReselectSource)]
    [DataRow(OverlayKind.AddDestination)]
    [DataRow(OverlayKind.ReselectDestination)]
    [DataRow(OverlayKind.Settings)]
    public void OverlayKeys(OverlayKind overlay)
    {
        RoutedKeyAction Route(Key key, bool ctrl = false, bool shift = false, Key ime = Key.None) =>
            TableKeyboardRouter.RouteKeyDown(key, ctrl, shift, new(FocusedUiKind.OverlayOther),
                AppMode.Sending, overlay, false, imeProcessedKey: ime);
        foreach (var key in new[] { Key.M, Key.K, Key.L, Key.Delete, Key.Right, Key.D0, Key.Add })
            Assert.IsTrue(Route(key).Kind is RoutedKeyActionKind.None or RoutedKeyActionKind.Swallow);
        Assert.AreEqual(RoutedKeyActionKind.StopAll, Route(Key.S, true, true).Kind);
        Assert.AreEqual(RoutedKeyActionKind.StopAll, Route(Key.ImeProcessed, true, true, Key.S).Kind);
        Assert.AreEqual(RoutedKeyActionKind.CloseOverlay, Route(Key.Escape).Kind);
        Assert.AreEqual(RoutedKeyActionKind.MoveOverlayTab, Route(Key.Tab).Kind);
        Assert.IsTrue(Route(Key.Tab, shift: true).Shift);
    }
}
