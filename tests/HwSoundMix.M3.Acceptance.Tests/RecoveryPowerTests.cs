using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryPowerTests
{
    [TestMethod]
    [DataRow(false, "SA")]
    [DataRow(false, "SR")]
    [DataRow(false, "A")]
    [DataRow(false, "R")]
    [DataRow(false, "SSARRA")]
    [DataRow(false, "SRA")]
    [DataRow(true, "SA")]
    [DataRow(true, "SR")]
    [DataRow(true, "A")]
    [DataRow(true, "R")]
    [DataRow(true, "SAR")]
    [DataRow(true, "SSRRAA")]
    public void ResumeWave(bool starting, string sequence)
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        Pause? open = null;
        if (starting)
        {
            open = r.Hold("open");
            r.Ui.StartSend();
            open.Wait();
        }
        else
        {
            r.Start();
            r.Sound("v1", .25f);
            r.Record();
        }
        var old = r.Parts.ToArray();
        var stop = r.Hold("stop:m1");
        foreach (char c in sequence)
        {
            if (c == 'S') r.Ui.OnPowerSuspend();
            else r.Ui.OnPowerResume(c == 'A' ? PowerResumeKind.Automatic : PowerResumeKind.Suspend);
            stop.Wait();
            Assert.IsFalse(r.S.CanStartSend);
        }
        open?.Release();
        stop.Release();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        foreach (var p in old)
        {
            Assert.AreEqual(1, p.Stops);
            Assert.AreEqual(StopOutcome.Succeeded, r.Result(p));
        }
        r.Start();
        r.Sound("v1", .25f);
        Assert.AreEqual(starting ? 0 : 1, r.Creates("rec"));
    }

    [TestMethod]
    [DataRow(false, 4999)]
    [DataRow(true, 4999)]
    [DataRow(false, 5000)]
    [DataRow(true, 5000)]
    public void GapAtTransferOrMonitor(bool monitorFirst, int ms)
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        var rec = r.Record();
        var p = r["v1"];
        int count = p.Begins;
        r.Tick();
        if (monitorFirst) r.Advance(ms);
        else r.AdvanceOnNextRead(ms);
        Level(p.Read(), ms == 4999 ? .25f : 0);
        rec.Record(.5f);
        Assert.AreEqual(count + (ms == 4999 ? 1 : 0), p.Begins);
        Assert.IsTrue(rec.Accepted.All(n => n == (ms == 4999 ? 2 : 1)));
        if (ms == 5000) Until(() => p.Stops == 1);
        r.Idle();
        Assert.AreEqual(ms == 4999 ? AppMode.Sending : AppMode.Stopped, r.S.Mode);
    }

    [TestMethod]
    [DataRow(4999)]
    [DataRow(5000)]
    public void GapDuringStart(int ms)
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        var hold = r.Hold("open");
        r.Ui.StartSend();
        hold.Wait();
        r.Advance(ms);
        if (ms == 5000) Until(() => r["m1"].Stops == 1);
        hold.Release();
        r.Idle();
        Assert.AreEqual(ms == 4999 ? AppMode.Sending : AppMode.Stopped, r.S.Mode);
        if (ms == 4999) r.Sound("v1", .25f);
        else Assert.IsTrue(r.Parts.All(p => p.Begins == 0 && p.Stops == 1));
    }

    [TestMethod]
    public void SuspendCancelsPendingRestart()
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        r.Start();
        var hold = r.Hold("stop:v1");
        r.Ui.StopAll();
        hold.Wait();
        r.Ui.StartSend();
        r.Ui.OnPowerSuspend();
        r.Ui.OnPowerResume(PowerResumeKind.Automatic);
        hold.Release();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(1, r.Creates("v1"));
    }

    [TestMethod]
    public void DuplicatesKeepFirstDeadline()
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        r.Start();
        var hold = r.Hold("stop:v1");
        var p = r["v1"];
        r.Ui.OnPowerSuspend();
        hold.Wait();
        Until(() => r.Parts.Where(q => q != p).All(q => r.Result(q) != null));
        r.Advance(4999);
        r.Ui.OnPowerSuspend();
        r.Ui.OnPowerResume(PowerResumeKind.Automatic);
        r.Ui.OnPowerResume(PowerResumeKind.Suspend);
        Assert.IsNull(r.Result(p));
        r.Advance(1);
        Until(() => r.Result(p) != null);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(p));
        r.Ui.OnPowerResume(PowerResumeKind.Automatic);
        hold.Release();
        Until(() => p.Disposals == 1);
        Assert.AreEqual(1, p.Stops);
        Assert.AreEqual(AppMode.Error, r.S.Mode);
        Assert.AreEqual(StopOutcome.Unconfirmed, r.Result(p));
    }

    [TestMethod]
    [DataRow("starting", "SA")]
    [DataRow("preview", "SA")]
    [DataRow("preview", "A")]
    [DataRow("preview", "SSRRAA")]
    [DataRow("switching", "SA")]
    [DataRow("switching", "R")]
    public void PreviewPowerEventsWithoutOutputs(string phase, string sequence)
    {
        using var r = new RecoveryRig(gaps: true);
        Ok(r.Ui.AddMicrophoneSource(Mic(1)));
        Pause? hold = null;

        if (phase == "starting")
        {
            hold = r.Hold("start:m1");
            r.Ui.StartPreview();
            hold.Wait();
        }
        else
        {
            r.Start(AppMode.Preview);
            if (phase == "switching")
            {
                hold = r.Hold("stop:m1");
                r.Ui.StartCheck();
                hold.Wait();
            }
        }

        foreach (char c in sequence)
        {
            if (c == 'S') r.Ui.OnPowerSuspend();
            else r.Ui.OnPowerResume(c == 'A' ? PowerResumeKind.Automatic : PowerResumeKind.Suspend);
        }

        hold?.Release();
        r.Idle();
        Assert.AreEqual(AppMode.Stopped, r.S.Mode);
        Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
        Assert.IsTrue(r.S.CanStartPreview);

        // Only explicit manual start works after resume.
        r.Start(AppMode.Preview);
        Assert.AreEqual(AppMode.Preview, r.S.Mode);
    }

    [TestMethod]
    [DataRow(4999, "monitor")]
    [DataRow(5000, "monitor")]
    [DataRow(5000, "poll-first")]
    [DataRow(5000, "switch-first")]
    public void PreviewWatchdogGapBeforeMonitorPollAndSwitch(int ms, string trigger)
    {
        using var r = new RecoveryRig(gaps: true);
        r.Table();
        r.Start(AppMode.Preview);
        r.Tick(.25f, -.125f);
        r.Ui.Poll();
        Assert.AreEqual("−12 dB", r.S.Sources[0].Meter.DisplayDb);

        // Deterministic clock jump INSIDE Poll() / StartSend() under stateLock so monitorThread cannot go first!
        r.Tick(.5f, -.25f);
        if (trigger == "monitor")
        {
            r.Advance(ms, monitor: true);
        }
        else if (trigger == "poll-first")
        {
            r.Ui.OnBeforePollApply = () => r.AdvanceOnNextRead(ms);
            try
            {
                r.Ui.Poll();
            }
            finally
            {
                r.Ui.OnBeforePollApply = null;
            }
            Assert.AreEqual(AppMode.Stopped, r.S.Mode, "Poll() itself must trigger watchdog stop synchronously before applying stale peak.");
            Assert.AreEqual(MeterSnapshot.Empty, r.S.Sources[0].Meter);
        }
        else if (trigger == "switch-first")
        {
            r.AdvanceOnNextRead(ms);
            r.Ui.StartSend();
            Assert.AreEqual(AppMode.Stopped, r.S.Mode, "StartSend() itself must trigger watchdog stop synchronously and reject switch.");
        }

        r.Idle();
        if (ms == 4999)
        {
            Assert.AreEqual(AppMode.Preview, r.S.Mode);
        }
        else
        {
            Assert.AreEqual(AppMode.Stopped, r.S.Mode);
            Assert.AreEqual(MeterSnapshot.Empty, r.S.Sources[0].Meter);
            Assert.AreEqual(0, r.Parts.Count(p => !p.Input));
        }
    }
}
