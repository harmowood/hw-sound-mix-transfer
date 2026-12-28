using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class StopRecoveryTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private static void Await(ManualResetEventSlim signal) => Assert.IsTrue(signal.Wait(Watchdog));
    private static void Until(Func<bool> condition) => Assert.IsTrue(SpinWait.SpinUntil(condition, Watchdog));
    private static OutputDeviceInfo Mic(string id) => new(id, id, DestinationKind.VirtualMic, false);
    private static FakeOutputHandle Output(TestHarness h, string id = "v") => h.Outputs.LatestFor(id)!;

    private sealed class Recording : IRecordingHandle
    {
        public ITransferPermit Permit { get; private set; } = null!;
        public readonly List<float>[] Tracks = [[], [], []];
        public readonly ManualResetEventSlim Entered = new();
        public ManualResetEventSlim? Release;
        public StopResult Result = StopResult.Success;
        public Exception? Error;
        public int Starts, Stops, Disposals;

        public void Start(ITransferPermit permit)
        {
            Permit = permit;
            Starts++;
        }

        public void Write(float value)
        {
            foreach (var track in Tracks)
            {
                if (!Permit.TryBegin()) continue;
                try { track.Add(value); }
                finally { Permit.End(); }
            }
        }

        public StopResult Stop()
        {
            Stops++;
            Entered.Set();
            Release?.Wait();
            if (Error != null) throw Error;
            return Result;
        }

        public void Dispose() => Disposals++;
    }

    private static (int Source, int Peer, int Ear) Start(TestHarness h, bool second = false)
    {
        var ui = h.Controller;
        int source = ui.AddMicrophoneSource(new("m", "m")).ExistingId!.Value;
        int peer = ui.AddDestination(Mic("v")).ExistingId!.Value;
        int ear = ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false)).ExistingId!.Value;
        if (second) ui.AddDestination(Mic("other"));
        foreach (var d in ui.GetSnapshot().Destinations) ui.SetCellMute(source, d.Id, false);
        ui.StartSend();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        foreach (var output in h.Outputs.Created) output.Queue.Flush();
        return (source, peer, ear);
    }

    private static float[] Read(FakeOutputHandle output)
    {
        var block = new float[MixFormat.BlockFrames];
        output.Queue.Read(block);
        if (!output.Permit.TryBegin()) return new float[block.Length];
        try { return block; }
        finally { output.Permit.End(); }
    }

    private static void Tick(TestHarness h, float value)
    {
        var capture = h.Captures.LatestFor("mic:m")!;
        int missing = 960 - capture.Queue.Stats.QueuedFrames;
        if (missing > 0) capture.WriteAudio(TestHarness.MakeConstant(value, missing));
        h.CurrentTimer.StepOneBlock();
    }

    private static void CheckAudio(TestHarness h, float ear, float peer, Recording? recording = null)
    {
        for (int i = 0; i < 7; i++)
        {
            Tick(h, .25f);
            recording?.Write(.25f);
            var monitor = Read(Output(h, "ear"));
            var sent = Read(Output(h));
            if (i < 4) continue; // consume the prebuffer and gain transition
            TestHarness.AssertBitEqual(TestHarness.MakeConstant(ear), monitor);
            TestHarness.AssertBitEqual(TestHarness.MakeConstant(peer), sent);
        }
    }

    [TestMethod]
    public void C01_StoppingSendRevokesBothPeersBeforeRestart()
    {
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        var (s, v, _) = Start(h, true);
        var ui = h.Controller;
        var rec = new Recording();
        ui.StartRecording(rec);
        Assert.IsTrue(ui.ToggleListenCell(s, v).Succeeded);
        ui.WaitForReconcileIdle();
        var first = Output(h);
        var other = Output(h, "other");
        var ear = Output(h, "ear");
        for (int i = 0; i < 7; i++)
        {
            Tick(h, .25f);
            foreach (var o in h.Outputs.Created)
            {
                var samples = Read(o);
                if (i >= 4) Assert.IsTrue(samples.All(x => x == .25f));
            }
        }
        first.BlockInStop = release;
        first.StopEntered = new();
        try
        {
            ui.StopSend();
            Assert.IsFalse(first.Permit.TryBegin());
            Assert.IsFalse(other.Permit.TryBegin());
            ui.StartSend();
            Await(first.StopEntered);
            Until(() => ui.GetStopResult(other) == StopResult.Success);
            Assert.IsTrue(ui.GetSnapshot().IsStoppingSend);
            Assert.HasCount(3, h.Outputs.Created);
            rec.Write(.5f);
            Assert.IsTrue(rec.Tracks.All(t => t.SequenceEqual([.5f])));
            Assert.AreEqual(ListeningKind.Cell, ui.GetSnapshot().Listening.Kind);
            Tick(h, .25f);
            Assert.IsTrue(Read(ear).All(x => x == .25f));
            Assert.AreEqual(0, h.Captures.Created.Single().StopCalls);
        }
        finally { release.Set(); }
        ui.WaitForReconcileIdle();
        Assert.AreNotSame(first, Output(h));
        Assert.AreNotSame(other, Output(h, "other"));
        Assert.AreSame(ear, Output(h, "ear"));
        Assert.AreEqual(1, first.DisposeCalls);
        Assert.IsFalse(first.Permit.TryBegin());
        CheckAudio(h, .25f, .25f);
    }

    [TestMethod]
    [DataRow("capture", false)]
    [DataRow("factory", false)]
    [DataRow("output", false)]
    [DataRow("capture", true)]
    [DataRow("output", true)]
    public void C01_C06_PartialStopDoesNotWaitForPreparation(string wait, bool delete)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        var (_, v, _) = Start(h, true);
        var ui = h.Controller;
        var old = Output(h);
        var other = Output(h, "other");
        int adds = 0;
        h.OnAddOutput = () => Interlocked.Increment(ref adds);
        h.Captures.Configure = c => { c.StartEntered = entered; c.BlockInStart = release; };
        h.Outputs.Configure = o =>
        {
            if (wait == "factory") { entered.Set(); release.Wait(); }
            else { o.StartEntered = entered; o.BlockInStart = release; }
        };
        try
        {
            if (wait == "capture") ui.AddMicrophoneSource(new("late", "late"));
            else ui.AddDestination(Mic("late"));
            Await(entered);
            if (delete) ui.RemoveDestination(v);
            else ui.StopSend();
            Until(() => ui.GetStopResult(old) == StopResult.Success && !ui.GetSnapshot().IsStoppingSend);
            Assert.IsFalse(old.Permit.TryBegin());
            if (delete)
            {
                Assert.IsTrue(other.Permit.TryBegin());
                other.Permit.End();
            }
            else Assert.AreEqual(StopResult.Success, ui.GetStopResult(other));
            for (int i = 0; i < 102; i++) { h.Clock.AdvanceMs(50); ui.Poll(); }
            Assert.AreEqual(delete ? AppMode.Sending : AppMode.Checking, ui.GetSnapshot().Mode);
        }
        finally { release.Set(); }
        ui.WaitForReconcileIdle();
        if (!delete && wait != "capture")
        {
            Assert.AreEqual(0, adds);
            var late = Output(h, "late");
            Assert.AreEqual(1, late.DisposeCalls);
            if (wait == "factory") Assert.AreEqual(0, late.StartCalls);
            else Assert.IsFalse(late.Permit.TryBegin());
        }
    }

    [TestMethod]
    [DataRow(ListeningKind.None)]
    [DataRow(ListeningKind.Cell)]
    [DataRow(ListeningKind.Destination)]
    public void C02_MutingEarAffectsOnlyMonitor(ListeningKind kind)
    {
        using var h = new TestHarness();
        var (s, v, ear) = Start(h);
        var ui = h.Controller;
        var rec = new Recording();
        ui.StartRecording(rec);
        if (kind == ListeningKind.Cell) Assert.IsTrue(ui.ToggleListenCell(s, v).Succeeded);
        if (kind == ListeningKind.Destination) Assert.IsTrue(ui.ToggleListenDestination(v).Succeeded);
        foreach (bool mute in new[] { false, true, false })
        {
            ui.SetColumnMute(ear, mute);
            ui.WaitForReconcileIdle();
            Assert.AreEqual(kind, ui.GetSnapshot().Listening.Kind);
            CheckAudio(h, mute ? 0 : .25f, .25f, rec);
        }
        Assert.IsTrue(rec.Tracks.All(t => t.SequenceEqual(Enumerable.Repeat(.25f, 21))));
        Assert.AreEqual(0, rec.Stops);
        Assert.IsTrue(h.Outputs.Created.All(o => o.StopCalls == 0));
    }

    [TestMethod]
    public void C03_RecordingStopsAllTracksAndCannotOverlap()
    {
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var old = new Recording { Release = release };
        var next = new Recording();
        ui.StartRecording(old);
        old.Write(.125f);
        try
        {
            ui.StopRecording();
            Await(old.Entered);
            ui.StopRecording();
            ui.StartRecording(next);
            Assert.AreEqual(0, next.Starts);
            Assert.IsNull(ui.GetStopResult(old));
            CheckAudio(h, .25f, .25f, old);
        }
        finally { release.Set(); }
        ui.WaitForReconcileIdle();
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(old));
        Assert.AreEqual(1, old.Stops);
        Assert.AreEqual(1, old.Disposals);
        ui.StartRecording(next);
        old.Write(.25f);
        next.Write(.5f);
        Assert.IsTrue(old.Tracks.All(t => t.SequenceEqual([.125f])));
        Assert.IsTrue(next.Tracks.All(t => t.SequenceEqual([.5f])));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void C04_C16_All26StopsEnterBeforeAnyCanFinish(bool expire)
    {
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        var ui = h.Controller;
        for (int i = 0; i < 16; i++) Assert.IsTrue(ui.AddMicrophoneSource(new($"m{i}", $"m{i}")).Succeeded);
        for (int i = 0; i < 7; i++) Assert.IsTrue(ui.AddDestination(Mic($"v{i}")).Succeeded);
        Assert.IsTrue(ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false)).Succeeded);
        ui.StartSend();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        var rec = new Recording { Release = release };
        ui.StartRecording(rec);
        var entries = new Dictionary<IDisposable, ManualResetEventSlim> { [rec] = rec.Entered };
        var timer = h.CurrentTimer;
        timer.BlockInStop = release;
        entries[h.CurrentEngine] = timer.StopEntered = new();
        foreach (var c in h.Captures.Created)
        {
            entries[c] = c.StopEntered = new();
            c.BlockInStop = release;
        }
        foreach (var o in h.Outputs.Created)
        {
            entries[o] = o.StopEntered = new();
            o.BlockInStop = release;
        }
        try
        {
            Assert.HasCount(26, entries);
            var request = new Thread(ui.StopAll) { IsBackground = true };
            request.Start();
            Assert.IsTrue(request.Join(Watchdog));
            foreach (var e in entries.Values) Await(e);
            h.Clock.AdvanceMs(4999);
            ui.StopAll();
            foreach (var part in entries.Keys) Assert.IsNull(ui.GetStopResult(part));
            if (expire) h.Clock.AdvanceMs(1);
            else release.Set();
            Until(() => !ui.GetSnapshot().IsStopping);
            foreach (var part in entries.Keys)
                Assert.AreEqual(expire ? StopResult.Timeout : StopResult.Success, ui.GetStopResult(part));
            Assert.AreEqual(expire ? AppMode.Error : AppMode.Stopped, ui.GetSnapshot().Mode);
        }
        finally { release.Set(); }
        Until(() => rec.Disposals == 1 && h.Captures.Created.All(x => x.DisposeCalls == 1)
            && h.Outputs.Created.All(x => x.DisposeCalls == 1));
    }

    [TestMethod]
    [DataRow(AppMode.Stopped, false)]
    [DataRow(AppMode.Checking, false)]
    [DataRow(AppMode.Checking, true)]
    [DataRow(AppMode.Sending, false)]
    [DataRow(AppMode.Sending, true)]
    public void C04_StopAllClearsListeningMetersAndEveryPermit(AppMode mode, bool record)
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        var rec = new Recording();
        if (mode != AppMode.Stopped)
        {
            var (_, v, _) = Start(h);
            Assert.IsTrue(ui.ToggleListenDestination(v).Succeeded);
            ui.WaitForReconcileIdle();
            CheckAudio(h, .25f, .25f);
            ui.Poll();
            Assert.AreNotEqual(MeterSnapshot.Empty, ui.GetSnapshot().Sources.Single().Meter);
            if (mode == AppMode.Checking) { ui.StopSend(); ui.WaitForReconcileIdle(); }
            if (record) { ui.StartRecording(rec); rec.Write(.25f); }
        }
        ui.StopAll();
        ui.StopAll();
        if (record) rec.Write(.5f);
        ui.WaitForReconcileIdle();
        var snapshot = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, snapshot.Mode);
        Assert.AreEqual(ListeningKind.None, snapshot.Listening.Kind);
        Assert.IsTrue(snapshot.Sources.All(x => x.Meter == MeterSnapshot.Empty));
        Assert.IsTrue(snapshot.Destinations.All(x => x.Meter == MeterSnapshot.Empty));
        Assert.AreEqual(record ? 1 : 0, rec.Stops);
        if (record) Assert.IsTrue(rec.Tracks.All(t => t.SequenceEqual([.25f])));
        foreach (var o in h.Outputs.Created)
        {
            Assert.AreEqual(1, o.StopCalls);
            Assert.AreEqual(1, o.DisposeCalls);
            Assert.IsFalse(o.Permit.TryBegin());
            TestHarness.AssertAllZero(Read(o));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void C05_OnlyTransfersAdmittedBeforeRevocationMayFinish(bool admitted)
    {
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var rec = new Recording();
        ui.StartRecording(rec);
        CheckAudio(h, .25f, .25f);
        Tick(h, .25f);
        var output = Output(h);
        var pending = new float[480];
        output.Queue.Read(pending);
        Assert.IsTrue(pending.All(x => x == .25f));
        var permits = new[] { output.Permit, rec.Permit };
        if (admitted) foreach (var p in permits) Assert.IsTrue(p.TryBegin());
        try
        {
            ui.StopAll();
            Await(rec.Entered);
            Until(() => output.StopCalls == 1);
            foreach (var p in permits) Assert.IsFalse(p.TryBegin());
            if (admitted)
            {
                Assert.IsNull(ui.GetStopResult(output));
                Assert.IsNull(ui.GetStopResult(rec));
                Assert.AreEqual(0, output.DisposeCalls);
                Assert.AreEqual(0, rec.Disposals);
            }
        }
        finally
        {
            if (admitted)
                foreach (var p in permits)
                {
                    try { throw new IOException(); }
                    catch (IOException) { /* partial write */ }
                    finally { p.End(); }
                }
        }
        ui.WaitForReconcileIdle();
        foreach (var p in permits)
        {
            Assert.IsFalse(p.TryBegin());
            Assert.AreEqual(0, ((TransferPermit)p).InFlight);
            Assert.IsFalse(((TransferPermit)p).TryActivate());
        }
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(output));
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(rec));
    }

    [TestMethod]
    [DataRow("before", true)]
    [DataRow("during", true)]
    [DataRow("after", true)]
    [DataRow("before", false)]
    [DataRow("during", false)]
    [DataRow("after", false)]
    public void C06_CancelAroundAddOutput(string phase, bool delete)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        int adds = 0;
        h.OnAddOutput = () =>
        {
            Interlocked.Increment(ref adds);
            if (phase == "during") { entered.Set(); release.Wait(); }
        };
        if (phase == "before")
            h.Outputs.Configure = o => { o.StartEntered = entered; o.BlockInStart = release; };
        int id = ui.AddDestination(Mic("late")).ExistingId!.Value;
        try
        {
            if (phase == "after") ui.WaitForReconcileIdle();
            else Await(entered);
            var late = Output(h, "late");
            if (phase != "after") Assert.IsFalse(late.Permit.TryBegin());
            if (delete) ui.RemoveDestination(id);
            else ui.StopSend();
            Assert.IsFalse(late.Permit.TryBegin());
            if (phase == "during") Assert.AreEqual(0, late.StopCalls);
        }
        finally { release.Set(); }
        ui.WaitForReconcileIdle();
        var removed = Output(h, "late");
        Assert.AreEqual(phase == "before" ? 0 : 1, adds);
        Assert.AreEqual(1, removed.StopCalls);
        Assert.AreEqual(1, removed.DisposeCalls);
        Assert.IsFalse(removed.Permit.TryBegin());
        Assert.AreEqual(delete ? AppMode.Sending : AppMode.Checking, ui.GetSnapshot().Mode);
        if (delete) ui.AddDestination(Mic("late"));
        else { ui.ReselectDestination(id, Mic("late")); ui.StartSend(); }
        ui.WaitForReconcileIdle();
        Assert.AreNotSame(removed, Output(h, "late"));
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
    }
}
