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
        public Exception? Error { get; set; }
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

    [TestMethod]
    public void R01_BlockedRemoveOutputStillSignalsStopOnTimeout()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness(onBeforeRemoveVirtualMic: () =>
        {
            entered.Set();
            release.Wait();
        });
        Start(h);
        var ui = h.Controller;
        var vmic = Output(h, "v");
        try
        {
            ui.StopSend();
            Await(entered);
            h.Clock.AdvanceMs(5000);
            Until(() => ui.GetSnapshot().Mode == AppMode.Error);
            Until(() => vmic.StopCalls == 1);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(vmic));
        }
        finally { release.Set(); }
        Until(() => vmic.DisposeCalls == 1);
    }

    [TestMethod]
    public void R01_ExceptionInRemoveOutputStillSignalsStopAndDisposes()
    {
        using var h = new TestHarness(onBeforeRemoveVirtualMic: () => throw new InvalidOperationException("remove failed"));
        Start(h);
        var ui = h.Controller;
        var vmic = Output(h, "v");
        ui.StopSend();
        Until(() => ui.GetSnapshot().Mode == AppMode.Error && !ui.GetSnapshot().IsStopping);
        Assert.AreEqual(1, vmic.StopCalls);
        Assert.AreEqual(1, vmic.DisposeCalls);
    }

    [TestMethod]
    public void R02_StopSendDuringOutputStartAllowsRestartAfterCleanup()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        var ui = h.Controller;
        int src = ui.AddMicrophoneSource(new("m", "m")).ExistingId!.Value;
        int peer = ui.AddDestination(Mic("v")).ExistingId!.Value;
        ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false));
        ui.SetCellMute(src, peer, false);

        h.Outputs.Configure = o =>
        {
            if (o.DeviceId == "v")
            {
                o.StartEntered = entered;
                o.BlockInStart = release;
            }
        };

        try
        {
            ui.StartSend();
            Await(entered);
            h.Outputs.Configure = null;
            ui.StopSend();
        }
        finally { release.Set(); }

        ui.WaitForReconcileIdle();
        var destSnap = ui.GetSnapshot().Destinations.Single(d => d.Id == peer);
        Assert.AreNotEqual(CaptureState.Failed, destSnap.RuntimeState);
        Assert.IsNull(destSnap.StatusText);

        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(2, h.Outputs.Created.Count(o => o.DeviceId == "v"));
        Assert.AreEqual(1, Output(h, "v").StartCalls);
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
    }

    [TestMethod]
    public void R03_RemovingSourceBlockedInStartFreesReconcilerForNewSource()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;

        h.Captures.Configure = c =>
        {
            if (c.Tag == "mic:slow")
            {
                c.StartEntered = entered;
                c.BlockInStart = release;
            }
        };

        int slowId = ui.AddMicrophoneSource(new("slow", "slow")).ExistingId!.Value;
        try
        {
            Await(entered);
            h.Captures.Configure = null;
            ui.RemoveSource(slowId);
            Assert.IsTrue(ui.AddMicrophoneSource(new("fast", "fast")).Succeeded);
            Until(() => h.Captures.LatestFor("mic:fast")?.StartCalls == 1);
            Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        }
        finally { release.Set(); }

        ui.WaitForReconcileIdle();
        var slow = h.Captures.LatestFor("mic:slow")!;
        Assert.AreEqual(1, slow.StopCalls);
        Assert.AreEqual(1, slow.DisposeCalls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void C07_ReservedStartRunsOnlyAfterStopAndExcludesOldMutedDeletedAudio(bool stopAgain)
    {
        using var release = new ManualResetEventSlim();
        using var stopEntered = new ManualResetEventSlim();
        using var h = new TestHarness();
        var ui = h.Controller;
        int keepId = ui.AddMicrophoneSource(new("keep", "keep")).ExistingId!.Value;
        int mutedId = ui.AddMicrophoneSource(new("muted", "muted")).ExistingId!.Value;
        int deletedId = ui.AddMicrophoneSource(new("deleted", "deleted")).ExistingId!.Value;
        int peerId = ui.AddDestination(Mic("v")).ExistingId!.Value;
        ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false));
        foreach (int sid in new[] { keepId, mutedId, deletedId })
            foreach (var d in ui.GetSnapshot().Destinations)
                ui.SetCellMute(sid, d.Id, false);

        ui.StartSend();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        foreach (var o in h.Outputs.Created) o.Queue.Flush();

        var oldKeep = h.Captures.LatestFor("mic:keep")!;
        var oldMuted = h.Captures.LatestFor("mic:muted")!;
        var oldDeleted = h.Captures.LatestFor("mic:deleted")!;
        var oldVmic = Output(h, "v");

        for (int i = 0; i < 7; i++)
        {
            oldKeep.WriteAudio(TestHarness.MakeConstant(0.125f, 960 - oldKeep.Queue.Stats.QueuedFrames));
            oldMuted.WriteAudio(TestHarness.MakeConstant(0.25f, 960 - oldMuted.Queue.Stats.QueuedFrames));
            oldDeleted.WriteAudio(TestHarness.MakeConstant(0.5f, 960 - oldDeleted.Queue.Stats.QueuedFrames));
            h.CurrentTimer.StepOneBlock();
            var sent = Read(oldVmic);
            if (i >= 4) TestHarness.AssertBitEqual(TestHarness.MakeConstant(0.875f), sent);
        }

        oldVmic.StopEntered = stopEntered;
        oldVmic.BlockInStop = release;
        int outputsBefore = h.Outputs.Created.Count;
        int capturesBefore = h.Captures.Created.Count;

        try
        {
            ui.SetRowMute(mutedId, true);
            ui.RemoveSource(deletedId);
            ui.StopAll();
            Await(stopEntered);

            // Push stale audio into old queues during stop.
            oldKeep.WriteAudio(TestHarness.MakeConstant(0.75f, MixFormat.BlockFrames));
            oldMuted.WriteAudio(TestHarness.MakeConstant(0.75f, MixFormat.BlockFrames));
            oldDeleted.WriteAudio(TestHarness.MakeConstant(0.75f, MixFormat.BlockFrames));

            ui.StartSend();
            Assert.IsTrue(ui.GetSnapshot().IsStopping);
            Assert.AreEqual(outputsBefore, h.Outputs.Created.Count);
            Assert.AreEqual(capturesBefore, h.Captures.Created.Count);

            if (stopAgain)
                ui.StopAll();
        }
        finally { release.Set(); }

        ui.WaitForReconcileIdle();
        if (stopAgain)
        {
            Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
            Assert.AreEqual(outputsBefore, h.Outputs.Created.Count);
            Assert.AreEqual(capturesBefore, h.Captures.Created.Count);
            return;
        }

        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        var newKeep = h.Captures.LatestFor("mic:keep")!;
        var newMuted = h.Captures.LatestFor("mic:muted")!;
        var newVmic = Output(h, "v");
        Assert.AreNotSame(oldKeep, newKeep);
        Assert.AreNotSame(oldMuted, newMuted);
        Assert.AreNotSame(oldVmic, newVmic);
        Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag == "mic:deleted"));

        h.CurrentTimer.WaitForWorkerWaiting(1);
        for (int i = 0; i < 8; i++)
        {
            int mk = 960 - newKeep.Queue.Stats.QueuedFrames;
            if (mk > 0) newKeep.WriteAudio(TestHarness.MakeConstant(0.125f, mk));
            int mm = 960 - newMuted.Queue.Stats.QueuedFrames;
            if (mm > 0) newMuted.WriteAudio(TestHarness.MakeConstant(0.25f, mm));
            h.CurrentTimer.StepOneBlock();

            var sent = Read(newVmic);
            // From the very first block: never > 0.125f (no pre-stop 0.75f, deleted 0.5f, or muted 0.25f).
            Assert.IsTrue(sent.All(x => x >= 0f && x <= 0.125f + 1e-6f),
                $"Unexpected sample at block {i}: max={sent.Max()}");
            if (i >= 4)
                TestHarness.AssertBitEqual(TestHarness.MakeConstant(0.125f), sent);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void C14_EngineFailureStopsWithoutPollAndRecoversWithFreshParts(bool overlapUserStop)
    {
        using var stopEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var oldEngine = h.CurrentEngine;
        var oldCapture = h.Captures.LatestFor("mic:m")!;
        var oldVmic = Output(h, "v");
        var oldEar = Output(h, "ear");

        oldVmic.StopEntered = stopEntered;
        oldVmic.BlockInStop = release;

        try
        {
            // Do NOT call ui.Poll(); EngineStatus observer thread must detect failure on its own.
            h.CurrentTimer.FailNextWait(unchecked((int)0x80004005));
            if (overlapUserStop)
            {
                Until(() => oldEngine.Status.State == EngineState.Failed);
                ui.StopAll();
            }

            Await(stopEntered);
            Until(() => ui.GetSnapshot().Mode == AppMode.Error);

            var errSnap = ui.GetSnapshot();
            Assert.IsTrue(errSnap.IsStopping);
            Assert.IsFalse(errSnap.CanReturnToStopped);

            // Cannot return to stopped before stop completes.
            ui.ReturnToStoppedFromError();
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.HasCount(1, h.Engines);
        }
        finally { release.Set(); }

        Until(() => !ui.GetSnapshot().IsStopping);
        Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
        Assert.IsTrue(ui.GetSnapshot().CanReturnToStopped);
        Assert.AreEqual(1, oldCapture.StopCalls);
        Assert.AreEqual(1, oldVmic.StopCalls);
        Assert.AreEqual(1, oldEar.StopCalls);

        int capturesAfterErr = h.Captures.Created.Count;
        int outputsAfterErr = h.Outputs.Created.Count;
        ui.ReturnToStoppedFromError();
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        Assert.HasCount(2, h.Engines);
        Assert.AreNotSame(oldEngine, h.CurrentEngine);
        Assert.AreEqual(capturesAfterErr, h.Captures.Created.Count);
        Assert.AreEqual(outputsAfterErr, h.Outputs.Created.Count);

        ui.StartSend();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        Assert.AreNotSame(oldCapture, h.Captures.LatestFor("mic:m"));
        Assert.AreNotSame(oldVmic, Output(h, "v"));
        Assert.AreNotSame(oldEar, Output(h, "ear"));
        CheckAudio(h, .25f, .25f);
    }

    [TestMethod]
    public void C15_TwoCaptureStopExceptionsWithQueueStoppedStayStopped()
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        int m1Id = ui.AddMicrophoneSource(new("m1", "m1")).ExistingId!.Value;
        int m2Id = ui.AddMicrophoneSource(new("m2", "m2")).ExistingId!.Value;
        ui.AddDestination(Mic("v"));
        ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false));
        ui.StartSend();
        ui.WaitForReconcileIdle();

        var c1 = h.Captures.LatestFor("mic:m1")!;
        var c2 = h.Captures.LatestFor("mic:m2")!;
        var vmic = Output(h, "v");
        var ear = Output(h, "ear");
        c1.ThrowOnStop = new InvalidOperationException("c1 stop");
        c2.ThrowOnStop = new InvalidOperationException("c2 stop");

        ui.StopAll();
        ui.WaitForReconcileIdle();

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, snap.Mode);
        Assert.AreEqual(CaptureState.Failed, snap.Sources.Single(s => s.Id == m1Id).RuntimeState);
        Assert.AreEqual(CaptureState.Failed, snap.Sources.Single(s => s.Id == m2Id).RuntimeState);
        Assert.AreEqual(StopOutcome.Unconfirmed, ui.GetStopResult(c1)?.Outcome);
        Assert.AreEqual(StopOutcome.Unconfirmed, ui.GetStopResult(c2)?.Outcome);
        Assert.IsTrue(snap.HasUnconfirmedInputs);
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(vmic));
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(ear));
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(h.CurrentEngine));
        Assert.AreEqual(1, vmic.StopCalls);
        Assert.AreEqual(1, ear.StopCalls);
    }

    [TestMethod]
    public void C15_CaptureStopQueueFailureTriggersError()
    {
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var cap = h.Captures.LatestFor("mic:m")!;
        var vmic = Output(h, "v");
        cap.ThrowOnStop = new InvalidOperationException("cap stop");
        cap.ThrowOnStopQueue = new IOException("queue stop");

        ui.StopAll();
        Until(() => !ui.GetSnapshot().IsStopping);

        Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
        Assert.AreEqual(StopOutcome.Unconfirmed, ui.GetStopResult(cap)?.Outcome);
        Assert.IsTrue(ui.GetSnapshot().HasUnconfirmedInputs);
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(vmic));
        Assert.AreEqual(1, vmic.StopCalls);
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, false)]
    [DataRow(true, true, true)]
    public void C15_OutputAndRecordingExceptionsPreserveWarningsInBothOrders(
        bool failOutput, bool failRecording, bool recordingFinishesFirst)
    {
        using var outEntered = new ManualResetEventSlim();
        using var outRelease = new ManualResetEventSlim();
        using var recRelease = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var cap = h.Captures.LatestFor("mic:m")!;
        var vmic = Output(h, "v");
        var ear = Output(h, "ear");
        var rec = new Recording();
        ui.StartRecording(rec);

        if (failOutput) vmic.ThrowOnStop = new IOException("out stop");
        if (failRecording) rec.Error = new IOException("rec stop");

        if (failOutput && failRecording)
        {
            vmic.StopEntered = outEntered;
            vmic.BlockInStop = outRelease;
            rec.Release = recRelease;
        }

        try
        {
            ui.StopAll();
            if (failOutput && failRecording)
            {
                Await(outEntered);
                Await(rec.Entered);
                if (recordingFinishesFirst)
                {
                    recRelease.Set();
                    Until(() => ui.GetStopResult(rec) != null);
                    outRelease.Set();
                }
                else
                {
                    outRelease.Set();
                    Until(() => ui.GetStopResult(vmic) != null);
                    recRelease.Set();
                }
            }

            Until(() => !ui.GetSnapshot().IsStopping);
        }
        finally
        {
            outRelease.Set();
            recRelease.Set();
        }

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Error, snap.Mode);
        Assert.AreEqual(1, cap.StopCalls);
        Assert.AreEqual(1, vmic.StopCalls);
        Assert.AreEqual(1, ear.StopCalls);
        Assert.AreEqual(1, rec.Stops);
        Assert.AreEqual(failOutput ? StopOutcome.Failed : StopOutcome.Succeeded, ui.GetStopResult(vmic)?.Outcome);
        Assert.AreEqual(failRecording ? StopOutcome.Failed : StopOutcome.Succeeded, ui.GetStopResult(rec)?.Outcome);
        Assert.AreEqual(failOutput, snap.NeedsAudioCheckWarning);
        if (failOutput)
            StringAssert.Contains(snap.ErrorMessage, "相手へ音が届いていないか確かめてください");
        if (failRecording)
            StringAssert.Contains(snap.ErrorMessage, "録音の終了と保存結果を確認できません");
    }

    [TestMethod]
    [DataRow(StopOutcome.Failed, StopOutcome.Unconfirmed)]
    [DataRow(StopOutcome.Unconfirmed, StopOutcome.Failed)]
    public void C15_OutputAndRecordingReturnFailedAndUnconfirmedAreDistinguished(
        StopOutcome outputOutcome, StopOutcome recordingOutcome)
    {
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var vmic = Output(h, "v");
        var rec = new Recording();
        ui.StartRecording(rec);

        vmic.Result = new StopResult(outputOutcome, unchecked((int)0x80070005));
        rec.Result = new StopResult(recordingOutcome, unchecked((int)0x8007000E));

        ui.StopAll();
        Until(() => !ui.GetSnapshot().IsStopping);

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Error, snap.Mode);
        Assert.IsTrue(snap.NeedsAudioCheckWarning);
        Assert.AreEqual(new StopResult(outputOutcome, unchecked((int)0x80070005)), ui.GetStopResult(vmic));
        Assert.AreEqual(new StopResult(recordingOutcome, unchecked((int)0x8007000E)), ui.GetStopResult(rec));
        StringAssert.Contains(snap.ErrorMessage, "相手へ音が届いていないか確かめてください");
        StringAssert.Contains(snap.ErrorMessage, "録音の終了と保存結果を確認できません");
    }

    [TestMethod]
    public void C16_EarlierStopDeadlineIsPreservedAndDisposeTimeoutIsDetected()
    {
        using var stopEntered = new ManualResetEventSlim();
        using var releaseStop = new ManualResetEventSlim();
        using var disposeEntered = new ManualResetEventSlim();
        using var releaseDispose = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h, second: true);
        var ui = h.Controller;
        var vmic = Output(h, "v");
        var other = Output(h, "other");
        var ear = Output(h, "ear");

        vmic.StopEntered = stopEntered;
        vmic.BlockInStop = releaseStop;
        other.OnDispose = () => { disposeEntered.Set(); releaseDispose.Wait(); };

        try
        {
            // t = 0: StopSend sets deadline = 5000ms for vmic and other.
            ui.StopSend();
            Await(stopEntered);
            Await(disposeEntered);

            // t = 3000ms: StopAll must NOT extend vmic/other's 5000ms deadline.
            h.Clock.AdvanceMs(3000);
            ui.StopAll();

            // t = 4999ms: just before deadline -> still stopping.
            h.Clock.AdvanceMs(1999);
            Assert.IsNull(ui.GetStopResult(vmic));
            Assert.IsNull(ui.GetStopResult(other));

            // t = 5000ms: exact deadline -> vmic and other time out, ear succeeds.
            h.Clock.AdvanceMs(1);
            Until(() => !ui.GetSnapshot().IsStopping);
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(vmic));
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(other));
            Assert.AreEqual(StopResult.Success, ui.GetStopResult(ear));
        }
        finally
        {
            releaseStop.Set();
            releaseDispose.Set();
        }
        Until(() => vmic.DisposeCalls == 1 && other.DisposeCalls == 1);
    }

    [TestMethod]
    public async Task C16_UnconfirmedBlocksReaddPresetOverlayAndAllowsReselectAfterLateSuccess()
    {
        using var stopEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        var ui = h.Controller;
        var vmicInfo = Mic("v");
        var earInfo = new OutputDeviceInfo("ear", "ear", DestinationKind.Ear, false);
        h.SourceCatalog.Microphones.Add(new("m", "m"));
        h.DestCatalog.VirtualMics.Add(vmicInfo);
        h.DestCatalog.PlaybackDevices.Add(earInfo);

        var (_, peerId, _) = Start(h);
        await ui.SavePresetAsync("saved");

        var oldVmic = Output(h, "v");
        oldVmic.StopEntered = stopEntered;
        oldVmic.BlockInStop = release;

        try
        {
            ui.StopAll();
            Await(stopEntered);
            h.Clock.AdvanceMs(5000);
            Until(() => !ui.GetSnapshot().IsStopping);
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(oldVmic));

            const string expectedMsg = "前の出力の終了を確認できません。相手側を確認し、終了後に選び直してください";
            var errDest = ui.GetSnapshot().Destinations.Single(d => d.Id == peerId);
            Assert.AreEqual(CaptureState.Failed, errDest.RuntimeState);
            Assert.AreEqual(expectedMsg, errDest.StatusText);

            // Recover to Stopped while oldVmic is STILL stuck.
            ui.ReturnToStoppedFromError();
            Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);

            // ReselectDestination rejects with design message.
            var reselectWhileStuck = ui.ReselectDestination(peerId, vmicInfo);
            Assert.IsFalse(reselectWhileStuck.Succeeded);
            Assert.AreEqual(expectedMsg, reselectWhileStuck.Message);

            // Overlay candidate is unselectable while stuck.
            ui.OpenReselectDestinationOverlay(peerId);
            await ui.WaitForIdleTasksAsync();
            var cand = ui.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == "v");
            Assert.IsFalse(cand.CanSelect);
            Assert.AreEqual(expectedMsg, cand.DisabledReason);
            ui.CloseOverlay();

            // Delete & re-add same kind/ID: column stays Failed and factory is NOT called.
            ui.RemoveDestination(peerId);
            int readdedId = ui.AddDestination(vmicInfo).ExistingId!.Value;
            var readdedSnap = ui.GetSnapshot().Destinations.Single(d => d.Id == readdedId);
            Assert.AreEqual(CaptureState.Failed, readdedSnap.RuntimeState);
            Assert.AreEqual(expectedMsg, readdedSnap.StatusText);

            ui.StartSend();
            ui.WaitForReconcileIdle();
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "v"));
            ui.StopAll();
            ui.WaitForReconcileIdle();

            // Load preset containing the same kind/ID: immediately Failed and factory is NOT called.
            await ui.LoadPresetAsync("saved");
            var loadedDest = ui.GetSnapshot().Destinations.Single(d => d.Kind == DestinationKind.VirtualMic);
            Assert.AreEqual(CaptureState.Failed, loadedDest.RuntimeState);
            Assert.AreEqual(expectedMsg, loadedDest.StatusText);

            ui.StartSend();
            ui.WaitForReconcileIdle();
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "v"));
            ui.StopAll();
            ui.WaitForReconcileIdle();

            // Late success: release stuck Stop. Must NOT auto-start or clear Failed state.
            release.Set();
            Until(() => oldVmic.DisposeCalls == 1);
            Until(() =>
            {
                var r = ui.ReselectDestination(loadedDest.Id, vmicInfo);
                return r.Succeeded;
            });

            // After explicit reselect, StartSend creates a fresh output.
            ui.StartSend();
            ui.WaitForReconcileIdle();
            Assert.AreEqual(2, h.Outputs.Created.Count(o => o.DeviceId == "v"));
            Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        }
        finally { release.Set(); }
    }

    [TestMethod]
    public void C16_LateSuccessDoesNotClearErrorModeOrAutoRestart()
    {
        using var stopEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        var (_, peerId, _) = Start(h);
        var ui = h.Controller;
        var oldVmic = Output(h, "v");
        oldVmic.StopEntered = stopEntered;
        oldVmic.BlockInStop = release;

        try
        {
            ui.StopAll();
            Await(stopEntered);
            h.Clock.AdvanceMs(5001);
            Until(() => !ui.GetSnapshot().IsStopping);
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(oldVmic));

            // Release late -> Stop returns Success after timeout.
            release.Set();
            Until(() => oldVmic.DisposeCalls == 1);
            // Error mode and Timeout result must NOT be overwritten by late success.
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(oldVmic));
            Assert.AreEqual(CaptureState.Failed, ui.GetSnapshot().Destinations.Single(d => d.Id == peerId).RuntimeState);
        }
        finally { release.Set(); }
    }

    [TestMethod]
    public void R10_BlockedRemoveOutputThenStopAllTimesOutAndRecovers()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness(onBeforeRemoveVirtualMic: () =>
        {
            entered.Set();
            release.Wait();
        });
        Start(h);
        var ui = h.Controller;
        var oldVmic = Output(h, "v");

        try
        {
            ui.StopSend();
            Await(entered);

            ui.StopAll();
            // Output Stop runs without waiting for RemoveOutputs.
            Until(() => oldVmic.StopCalls == 1 && oldVmic.DisposeCalls == 1);
            // Stop must NOT finish as Stopped while RemoveOutputs is still blocked.
            Assert.IsTrue(ui.GetSnapshot().IsStopping);
            Assert.IsNull(ui.GetStopResult(oldVmic));

            h.Clock.AdvanceMs(5000);
            Until(() => !ui.GetSnapshot().IsStopping);
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(oldVmic));

            // ReturnToStoppedFromError replaces registration thread so StartCheck succeeds while old RemoveOutputs is still blocked.
            ui.ReturnToStoppedFromError();
            ui.StartCheck();
            ui.WaitForReconcileIdle();
            var snap = ui.GetSnapshot();
            Assert.AreEqual(AppMode.Checking, snap.Mode);
            Assert.IsFalse(snap.IsStarting);
        }
        finally { release.Set(); }
    }

    [TestMethod]
    public async Task R11_DetachedOutputCleanupRefreshesOpenAddOverlay()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var h = new TestHarness();
        var lateInfo = Mic("late");
        h.DestCatalog.VirtualMics.Add(lateInfo);
        Start(h);
        var ui = h.Controller;

        h.Outputs.Configure = o =>
        {
            if (o.DeviceId == "late")
            {
                o.StartEntered = entered;
                o.BlockInStart = release;
            }
        };

        int lateId = ui.AddDestination(lateInfo).ExistingId!.Value;
        try
        {
            Await(entered);
            h.Outputs.Configure = null;
            ui.RemoveDestination(lateId);

            ui.OpenAddDestinationOverlay();
            await ui.WaitForIdleTasksAsync();
            var before = ui.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == "late");
            Assert.IsFalse(before.CanSelect);

            release.Set();
            Until(() => ui.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == "late").CanSelect);
            var after = ui.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == "late");
            Assert.IsTrue(after.CanSelect);
            Assert.IsNull(after.DisabledReason);
        }
        finally { release.Set(); }
    }

    [TestMethod]
    [DataRow("capture-create", false)]
    [DataRow("capture-create", true)]
    [DataRow("capture-start", false)]
    [DataRow("capture-start", true)]
    [DataRow("output-create", false)]
    [DataRow("output-create", true)]
    [DataRow("output-start", false)]
    [DataRow("output-start", true)]
    [DataRow("add-output", false)]
    [DataRow("add-output", true)]
    [DataRow("remove-output", false)]
    [DataRow("remove-output", true)]
    [DataRow("engine-start", false)]
    [DataRow("engine-start", true)]
    public void C06_StopAllWhileOperationBlockedHandlesReleaseAndTimeout(string phase, bool expire)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool blockRemove = false;
        bool blockEngineStart = false;

        using var h = new TestHarness(onBeforeRemoveVirtualMic: () =>
        {
            if (blockRemove)
            {
                entered.Set();
                release.Wait();
            }
        });
        var ui = h.Controller;

        FakeCaptureHandle? oldCapture = null;
        FakeOutputHandle? oldVmic = null;
        FakeOutputHandle? oldEar = null;
        FakeCaptureHandle? lateCapture = null;
        FakeOutputHandle? lateOutput = null;

        try
        {
            if (phase == "engine-start")
            {
                int s = ui.AddMicrophoneSource(new("m", "m")).ExistingId!.Value;
                int v = ui.AddDestination(Mic("v")).ExistingId!.Value;
                int e = ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false)).ExistingId!.Value;
                ui.SetCellMute(s, v, false);
                ui.SetCellMute(s, e, false);
                blockEngineStart = true;
                h.ConfigureTimer = t =>
                {
                    if (blockEngineStart)
                    {
                        t.TryOpenEntered = entered;
                        t.BlockInTryOpen = release;
                    }
                };
                ui.StartSend();
                Await(entered);
                blockEngineStart = false;
                h.ConfigureTimer = null;
                oldCapture = h.Captures.LatestFor("mic:m");
            }
            else
            {
                Start(h);
                oldCapture = h.Captures.LatestFor("mic:m");
                oldVmic = Output(h, "v");
                oldEar = Output(h, "ear");

                switch (phase)
                {
                    case "capture-create":
                        h.Captures.Configure = c => { if (c.Tag == "mic:late") { lateCapture = c; entered.Set(); release.Wait(); } };
                        ui.AddMicrophoneSource(new("late", "late"));
                        break;
                    case "capture-start":
                        h.Captures.Configure = c => { if (c.Tag == "mic:late") { lateCapture = c; c.StartEntered = entered; c.BlockInStart = release; } };
                        ui.AddMicrophoneSource(new("late", "late"));
                        break;
                    case "output-create":
                        h.Outputs.Configure = o => { if (o.DeviceId == "late") { lateOutput = o; entered.Set(); release.Wait(); } };
                        ui.AddDestination(Mic("late"));
                        break;
                    case "output-start":
                        h.Outputs.Configure = o => { if (o.DeviceId == "late") { lateOutput = o; o.StartEntered = entered; o.BlockInStart = release; } };
                        ui.AddDestination(Mic("late"));
                        break;
                    case "add-output":
                        h.Outputs.Configure = o => { if (o.DeviceId == "late") lateOutput = o; };
                        h.OnAddOutput = () => { entered.Set(); release.Wait(); };
                        ui.AddDestination(Mic("late"));
                        break;
                    case "remove-output":
                        blockRemove = true;
                        ui.StopSend();
                        break;
                }

                Await(entered);
                h.Captures.Configure = null;
                h.Outputs.Configure = null;
                h.OnAddOutput = null;
                blockRemove = false;
            }

            // StopAll must return immediately without blocking on the stuck operation.
            var stopThread = new Thread(ui.StopAll) { IsBackground = true };
            stopThread.Start();
            Assert.IsTrue(stopThread.Join(Watchdog));

            // Every unblocked old part stops, disposes, and has its permit revoked.
            if (oldCapture != null)
                Until(() => oldCapture.StopCalls == 1 && oldCapture.DisposeCalls == 1);
            if (oldEar != null)
            {
                Until(() => oldEar.StopCalls == 1 && oldEar.DisposeCalls == 1);
                Assert.IsFalse(oldEar.Permit.TryBegin());
            }
            if (oldVmic != null)
            {
                Until(() => oldVmic.StopCalls == 1 && oldVmic.DisposeCalls == 1);
                Assert.IsFalse(oldVmic.Permit.TryBegin());
            }

            if (!expire)
            {
                release.Set();
                Until(() => !ui.GetSnapshot().IsStopping);
                Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);

                ui.StartSend();
                ui.WaitForReconcileIdle();
                Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
            }
            else
            {
                h.Clock.AdvanceMs(5000);
                Until(() => !ui.GetSnapshot().IsStopping);
                Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);

                // After ReturnToStoppedFromError, StartCheck succeeds even while the old operation is still stuck.
                ui.ReturnToStoppedFromError();
                ui.StartCheck();
                ui.WaitForReconcileIdle();
                Assert.AreEqual(AppMode.Checking, ui.GetSnapshot().Mode);
                Assert.IsFalse(ui.GetSnapshot().IsStarting);

                // Release late: late output is disposed once with revoked permit and does not alter new state.
                release.Set();
                if (lateOutput != null)
                {
                    Until(() => lateOutput.DisposeCalls == 1);
                    Assert.AreEqual(1, lateOutput.DisposeCalls);
                    if (lateOutput.Permit != null) Assert.IsFalse(lateOutput.Permit.TryBegin());
                }
                else if (lateCapture != null)
                {
                    Until(() => lateCapture.DisposeCalls == 1);
                }

                Assert.AreEqual(AppMode.Checking, ui.GetSnapshot().Mode);
            }
        }
        finally { release.Set(); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void C15_EngineStopExceptionTriggersErrorAloneAndWithOutputException(bool failOutput)
    {
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var eng = h.CurrentEngine;
        var cap = h.Captures.LatestFor("mic:m")!;
        var vmic = Output(h, "v");
        var ear = Output(h, "ear");

        h.CurrentTimer.ThrowOnSignalStop = new InvalidOperationException("engine stop failed");
        if (failOutput)
            vmic.ThrowOnStop = new IOException("output stop failed");

        ui.StopAll();
        Until(() => !ui.GetSnapshot().IsStopping);

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Error, snap.Mode);
        Assert.AreEqual(StopOutcome.Failed, ui.GetStopResult(eng)?.Outcome);
        Assert.AreEqual(1, cap.StopCalls);
        Assert.AreEqual(1, vmic.StopCalls);
        Assert.AreEqual(1, ear.StopCalls);
        if (failOutput)
        {
            Assert.AreEqual(StopOutcome.Failed, ui.GetStopResult(vmic)?.Outcome);
            Assert.IsTrue(snap.NeedsAudioCheckWarning);
            StringAssert.Contains(snap.ErrorMessage, "相手へ音が届いていないか確かめてください");
        }
        else
        {
            Assert.AreEqual(StopResult.Success, ui.GetStopResult(vmic));
        }
    }

    [TestMethod]
    public void C15_CaptureAndOutputStopExceptionsTogetherTriggerErrorAndFailRow()
    {
        using var h = new TestHarness();
        var (srcId, _, _) = Start(h);
        var ui = h.Controller;
        var cap = h.Captures.LatestFor("mic:m")!;
        var vmic = Output(h, "v");
        var ear = Output(h, "ear");

        cap.ThrowOnStop = new InvalidOperationException("cap stop failed");
        vmic.ThrowOnStop = new IOException("output stop failed");

        ui.StopAll();
        Until(() => !ui.GetSnapshot().IsStopping);

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Error, snap.Mode);
        Assert.IsTrue(snap.NeedsAudioCheckWarning);
        Assert.AreEqual(CaptureState.Failed, snap.Sources.Single(s => s.Id == srcId).RuntimeState);
        Assert.AreEqual(StopOutcome.Unconfirmed, ui.GetStopResult(cap)?.Outcome);
        Assert.AreEqual(StopOutcome.Failed, ui.GetStopResult(vmic)?.Outcome);
        Assert.IsTrue(snap.HasUnconfirmedInputs);
        Assert.AreEqual(StopResult.Success, ui.GetStopResult(ear));
        StringAssert.Contains(snap.ErrorMessage, "相手へ音が届いていないか確かめてください");
    }

    [TestMethod]
    public void R12_UnregisterExceptionAllowsReopenAfterReturnToStopped()
    {
        bool throwOnRemove = true;
        using var h = new TestHarness(onBeforeRemoveVirtualMic: () =>
        {
            if (throwOnRemove) throw new InvalidOperationException("remove failed");
        });
        var (_, peerId, _) = Start(h);
        var ui = h.Controller;
        var oldVmic = Output(h, "v");

        ui.StopSend();
        Until(() => ui.GetSnapshot().Mode == AppMode.Error && !ui.GetSnapshot().IsStopping);
        Assert.AreEqual(StopOutcome.Failed, ui.GetStopResult(oldVmic)?.Outcome);
        Assert.AreEqual(1, oldVmic.StopCalls);
        Assert.AreEqual(1, oldVmic.DisposeCalls);

        throwOnRemove = false;
        ui.ReturnToStoppedFromError();
        var destAfterRecover = ui.GetSnapshot().Destinations.Single(d => d.Id == peerId);
        Assert.AreNotEqual(CaptureState.Failed, destAfterRecover.RuntimeState);
        Assert.IsNull(destAfterRecover.StatusText);

        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        Assert.AreEqual(2, h.Outputs.Created.Count(o => o.DeviceId == "v"));
        Assert.AreNotSame(oldVmic, Output(h, "v"));
    }

    [TestMethod]
    public void R12_UnregisterExceptionAfterTimeoutClearsUnavailableWithoutBreakingNewState()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool blockAndThrow = true;
        using var h = new TestHarness(onBeforeRemoveVirtualMic: () =>
        {
            if (blockAndThrow)
            {
                entered.Set();
                release.Wait();
                throw new InvalidOperationException("late remove failed");
            }
        });
        var (_, peerId, _) = Start(h);
        var ui = h.Controller;
        var oldVmic = Output(h, "v");

        try
        {
            ui.StopSend();
            Await(entered);
            blockAndThrow = false;

            ui.StopAll();
            Until(() => oldVmic.StopCalls == 1 && oldVmic.DisposeCalls == 1);

            h.Clock.AdvanceMs(5000);
            Until(() => !ui.GetSnapshot().IsStopping);
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(oldVmic));

            ui.ReturnToStoppedFromError();
            ui.StartCheck();
            ui.WaitForReconcileIdle();
            Assert.AreEqual(AppMode.Checking, ui.GetSnapshot().Mode);

            // Still unavailable before the stuck removal returns.
            Assert.IsFalse(ui.ReselectDestination(peerId, Mic("v")).Succeeded);

            // Unblock so removal throws after timeout -> unavailable clears, new state stays Checking.
            release.Set();
            Until(() => ui.ReselectDestination(peerId, Mic("v")).Succeeded);
            Assert.AreEqual(AppMode.Checking, ui.GetSnapshot().Mode);

            ui.StartSend();
            ui.WaitForReconcileIdle();
            Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
            Assert.AreEqual(2, h.Outputs.Created.Count(o => o.DeviceId == "v"));
        }
        finally { release.Set(); }
    }

    [TestMethod]
    [DataRow("same-name-new-pid")]
    [DataRow("same-pid-new-start")]
    [DataRow("child-only")]
    public void C08_LostAppDoesNotAutoOpenReplacementProcessAcrossRestartAndErrorRecovery(string variant)
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        var originalKey = new ProcessKey(100, 1000);
        var replacementKey = variant switch
        {
            "same-name-new-pid" => new ProcessKey(200, 1000),
            "same-pid-new-start" => new ProcessKey(100, 2000),
            _ => new ProcessKey(300, 1005)
        };
        if (variant == "child-only")
            h.SourceCatalog.RelationResolver = (a, b) =>
                (a == originalKey && b == replacementKey) || (a == replacementKey && b == originalKey)
                    ? ProcessRelation.Related : ProcessRelation.Unrelated;

        int appRowId = ui.AddAppSource(new PlayingApp(originalKey, "chat.exe")).ExistingId!.Value;
        int micRowId = ui.AddMicrophoneSource(new("m", "m")).ExistingId!.Value;
        int peerId = ui.AddDestination(Mic("v")).ExistingId!.Value;
        ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false));
        foreach (int sid in new[] { appRowId, micRowId })
            foreach (var d in ui.GetSnapshot().Destinations)
                ui.SetCellMute(sid, d.Id, false);

        ui.StartSend();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        foreach (var o in h.Outputs.Created) o.Queue.Flush();

        var oldAppCap = h.Captures.LatestFor("app:100:1000")!;
        var micCap = h.Captures.LatestFor("mic:m")!;
        for (int i = 0; i < 7; i++)
        {
            int ma = 960 - oldAppCap.Queue.Stats.QueuedFrames;
            if (ma > 0) oldAppCap.WriteAudio(TestHarness.MakeConstant(0.25f, ma));
            int mm = 960 - micCap.Queue.Stats.QueuedFrames;
            if (mm > 0) micCap.WriteAudio(TestHarness.MakeConstant(0.125f, mm));
            h.CurrentTimer.StepOneBlock();
            var sent = Read(Output(h, "v"));
            if (i >= 4) TestHarness.AssertBitEqual(TestHarness.MakeConstant(0.375f), sent);
        }

        Assert.IsTrue(ui.ToggleListenCell(appRowId, peerId).Succeeded);
        ui.WaitForReconcileIdle();

        // Replacement process appears in catalog while original exits.
        h.SourceCatalog.Apps.Clear();
        h.SourceCatalog.Apps.Add(new PlayingApp(replacementKey, "chat.exe"));
        oldAppCap.SimulateLost();
        ui.Poll();
        ui.WaitForReconcileIdle();

        var snap = ui.GetSnapshot();
        Assert.AreEqual(CaptureState.Lost, snap.Sources.Single(s => s.Id == appRowId).RuntimeState);
        Assert.AreEqual(MeterSnapshot.Empty, snap.Sources.Single(s => s.Id == appRowId).Meter);
        Assert.AreEqual(ListeningKind.None, snap.Listening.Kind);
        Assert.AreEqual(1, oldAppCap.StopCalls);
        Assert.AreEqual(1, oldAppCap.DisposeCalls);
        Assert.AreEqual(0, h.Captures.Created.Count(c => c.Tag == $"app:{replacementKey.ProcessId}:{replacementKey.StartTime}"));

        // Other source keeps sending cleanly (only mic = 0.125f).
        for (int i = 0; i < 7; i++)
        {
            int mm = 960 - micCap.Queue.Stats.QueuedFrames;
            if (mm > 0) micCap.WriteAudio(TestHarness.MakeConstant(0.125f, mm));
            h.CurrentTimer.StepOneBlock();
            var sent = Read(Output(h, "v"));
            if (i >= 4) TestHarness.AssertBitEqual(TestHarness.MakeConstant(0.125f), sent);
        }

        // StopAll + StartSend must NOT reopen the lost app row.
        ui.StopAll();
        ui.WaitForReconcileIdle();
        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(CaptureState.Lost, ui.GetSnapshot().Sources.Single(s => s.Id == appRowId).RuntimeState);
        Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag.StartsWith("app:", StringComparison.Ordinal)));

        // Error recovery + StartSend must NOT reopen the lost app row either.
        var eng = h.CurrentEngine;
        h.CurrentTimer.FailNextWait(unchecked((int)0x80004005));
        Until(() => eng.Status.State == EngineState.Failed);
        Until(() => ui.GetSnapshot().Mode == AppMode.Error && !ui.GetSnapshot().IsStopping);
        ui.ReturnToStoppedFromError();
        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(CaptureState.Lost, ui.GetSnapshot().Sources.Single(s => s.Id == appRowId).RuntimeState);
        Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag.StartsWith("app:", StringComparison.Ordinal)));

        // Only explicit reselect opens the replacement process.
        Assert.IsTrue(ui.ReselectSourceToApp(appRowId, new PlayingApp(replacementKey, "chat.exe")).Succeeded);
        ui.SetRowMute(appRowId, false);
        ui.WaitForReconcileIdle();
        Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag == $"app:{replacementKey.ProcessId}:{replacementKey.StartTime}"));
        Assert.AreEqual(CaptureState.Running, ui.GetSnapshot().Sources.Single(s => s.Id == appRowId).RuntimeState);
    }

    [TestMethod]
    [DataRow("mic")]
    [DataRow("ear")]
    [DataRow("vmic")]
    public async Task C09_IndividualDeviceLossStopsOnlyThatPathAndNeverAutoReconnects(string lostTarget)
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        int m1Id = ui.AddMicrophoneSource(new("m1", "Mic 1")).ExistingId!.Value;
        int m2Id = ui.AddMicrophoneSource(new("m2", "Mic 2")).ExistingId!.Value;
        int v1Id = ui.AddDestination(new("v1", "VMic 1", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int v2Id = ui.AddDestination(new("v2", "VMic 2", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int earId = ui.AddDestination(new("ear1", "Ear 1", DestinationKind.Ear, false)).ExistingId!.Value;
        foreach (int sid in new[] { m1Id, m2Id })
            foreach (var d in ui.GetSnapshot().Destinations)
                ui.SetCellMute(sid, d.Id, false);

        ui.StartSend();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        foreach (var o in h.Outputs.Created) o.Queue.Flush();

        if (lostTarget == "mic") Assert.IsTrue(ui.ToggleListenCell(m1Id, v1Id).Succeeded);
        else Assert.IsTrue(ui.ToggleListenDestination(v1Id).Succeeded);
        ui.WaitForReconcileIdle();

        var m1 = h.Captures.LatestFor("mic:m1")!;
        var m2 = h.Captures.LatestFor("mic:m2")!;
        var v1 = Output(h, "v1");
        var v2 = Output(h, "v2");
        var ear = Output(h, "ear1");

        // Same-name different-ID device becomes default (first), AND same-ID device also returns.
        h.SourceCatalog.Microphones.Add(new("m1-other", "Mic 1"));
        h.SourceCatalog.Microphones.Add(new("m1", "Mic 1"));
        h.DestCatalog.VirtualMics.Add(new("v1-other", "VMic 1", DestinationKind.VirtualMic, false));
        h.DestCatalog.VirtualMics.Add(new("v1", "VMic 1", DestinationKind.VirtualMic, false));
        h.DestCatalog.PlaybackDevices.Add(new("ear1-other", "Ear 1", DestinationKind.Ear, false));
        h.DestCatalog.PlaybackDevices.Add(new("ear1", "Ear 1", DestinationKind.Ear, false));

        if (lostTarget == "mic") m1.SimulateLost();
        else if (lostTarget == "ear") ear.SimulateLost();
        else v1.SimulateLost();

        ui.Poll();
        ui.WaitForReconcileIdle();

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Sending, snap.Mode);
        Assert.AreEqual(ListeningKind.None, snap.Listening.Kind);

        if (lostTarget == "mic")
        {
            Assert.AreEqual(CaptureState.Lost, snap.Sources.Single(s => s.Id == m1Id).RuntimeState);
            Assert.AreEqual(MeterSnapshot.Empty, snap.Sources.Single(s => s.Id == m1Id).Meter);
            Assert.AreEqual(1, m1.StopCalls);
            Assert.AreEqual(1, m1.DisposeCalls);
            Assert.AreEqual(0, m2.StopCalls);
            Assert.AreEqual(0, v1.StopCalls);
            Assert.AreEqual(0, ear.StopCalls);
            Assert.AreEqual(0, h.Captures.Created.Count(c => c.Tag == "mic:m1-other"));
            Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag == "mic:m1"));
        }
        else if (lostTarget == "ear")
        {
            Assert.AreEqual(CaptureState.Lost, snap.Destinations.Single(d => d.Id == earId).RuntimeState);
            Assert.AreEqual(MeterSnapshot.Empty, snap.Destinations.Single(d => d.Id == earId).Meter);
            Assert.AreEqual(1, ear.StopCalls);
            Assert.AreEqual(1, ear.DisposeCalls);
            Assert.AreEqual(0, v1.StopCalls);
            Assert.AreEqual(0, v2.StopCalls);
            Assert.AreEqual(0, h.Outputs.Created.Count(o => o.DeviceId == "ear1-other"));
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "ear1"));
        }
        else
        {
            Assert.AreEqual(CaptureState.Lost, snap.Destinations.Single(d => d.Id == v1Id).RuntimeState);
            Assert.AreEqual(MeterSnapshot.Empty, snap.Destinations.Single(d => d.Id == v1Id).Meter);
            Assert.AreEqual(1, v1.StopCalls);
            Assert.AreEqual(1, v1.DisposeCalls);
            Assert.AreEqual(0, v2.StopCalls);
            Assert.AreEqual(0, ear.StopCalls);
            Assert.AreEqual(0, h.Outputs.Created.Count(o => o.DeviceId == "v1-other"));
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "v1"));
        }

        // Remaining active path (m2 -> v2) keeps delivering audio.
        for (int i = 0; i < 7; i++)
        {
            int mm = 960 - m2.Queue.Stats.QueuedFrames;
            if (mm > 0) m2.WriteAudio(TestHarness.MakeConstant(0.25f, mm));
            h.CurrentTimer.StepOneBlock();
            var sent = Read(v2);
            if (i >= 4) TestHarness.AssertBitEqual(TestHarness.MakeConstant(0.25f), sent);
        }

        // StopAll + StartSend still does NOT auto-reconnect the lost target.
        ui.StopAll();
        ui.WaitForReconcileIdle();
        ui.StartSend();
        ui.WaitForReconcileIdle();
        if (lostTarget == "mic")
            Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag == "mic:m1"));
        else if (lostTarget == "ear")
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "ear1"));
        else
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "v1"));

        // Returned same-ID device can be explicitly reselected through the overlay.
        if (lostTarget == "mic")
        {
            ui.OpenReselectSourceOverlay(m1Id);
            await ui.WaitForIdleTasksAsync();
            var cand = ui.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == "m1");
            Assert.IsTrue(cand.CanSelect);
            Assert.IsTrue(ui.SelectOverlayCandidate(cand.CandidateKey).Succeeded);
        }
        else
        {
            int targetDestId = lostTarget == "ear" ? earId : v1Id;
            string expectedId = lostTarget == "ear" ? "ear1" : "v1";
            ui.OpenReselectDestinationOverlay(targetDestId);
            await ui.WaitForIdleTasksAsync();
            var cand = ui.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == expectedId);
            Assert.IsTrue(cand.CanSelect);
            Assert.IsTrue(ui.SelectOverlayCandidate(cand.CandidateKey).Succeeded);
        }
        ui.WaitForReconcileIdle();
    }

    [TestMethod]
    [DataRow("mic", false)]
    [DataRow("ear", false)]
    [DataRow("vmic", false)]
    [DataRow("vmic", true)]
    public void C09_StopBeforePollPreservesLostStateAndBlocksAutoReregister(string lostTarget, bool stopSendOnly)
    {
        using var h = new TestHarness();
        var (srcId, peerId, earId) = Start(h);
        var ui = h.Controller;
        var cap = h.Captures.LatestFor("mic:m")!;
        var vmic = Output(h, "v");
        var ear = Output(h, "ear");

        // Trigger loss WITHOUT calling ui.Poll() before stopping!
        if (lostTarget == "mic") cap.SimulateLost();
        else if (lostTarget == "ear") ear.SimulateLost();
        else vmic.SimulateLost();

        if (stopSendOnly) ui.StopSend();
        else ui.StopAll();
        ui.WaitForReconcileIdle();

        var snap = ui.GetSnapshot();
        Assert.AreEqual(stopSendOnly ? AppMode.Checking : AppMode.Stopped, snap.Mode);
        if (lostTarget == "mic")
            Assert.AreEqual(CaptureState.Lost, snap.Sources.Single(s => s.Id == srcId).RuntimeState);
        else if (lostTarget == "ear")
            Assert.AreEqual(CaptureState.Lost, snap.Destinations.Single(d => d.Id == earId).RuntimeState);
        else
            Assert.AreEqual(CaptureState.Lost, snap.Destinations.Single(d => d.Id == peerId).RuntimeState);

        // Restarting without reselect must NOT re-open the lost target.
        ui.StartSend();
        ui.WaitForReconcileIdle();
        if (lostTarget == "mic")
            Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag == "mic:m"));
        else if (lostTarget == "ear")
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "ear"));
        else
            Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "v"));
    }

    [TestMethod]
    [DataRow("stopped", true)]
    [DataRow("checking", true)]
    [DataRow("sending", true)]
    [DataRow("stopping-send", true)]
    [DataRow("stopped", false)]
    [DataRow("checking", false)]
    [DataRow("sending", false)]
    [DataRow("stopping-send", false)]
    public void C10_ReselectMutesOnlyDuringSendingAndStoppingSend(string state, bool reselectSource)
    {
        using var stopEntered = new ManualResetEventSlim();
        using var releaseStop = new ManualResetEventSlim();
        using var h = new TestHarness();
        var ui = h.Controller;
        int srcId = ui.AddMicrophoneSource(new("m1", "m1")).ExistingId!.Value;
        int peerId = ui.AddDestination(Mic("v1")).ExistingId!.Value;
        ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false));
        foreach (var d in ui.GetSnapshot().Destinations)
            ui.SetCellMute(srcId, d.Id, false);

        if (state == "checking")
        {
            ui.StartCheck();
            ui.WaitForReconcileIdle();
        }
        else if (state is "sending" or "stopping-send")
        {
            ui.StartSend();
            ui.WaitForReconcileIdle();
            h.CurrentTimer.WaitForWorkerWaiting(1);
            foreach (var o in h.Outputs.Created) o.Queue.Flush();
        }

        try
        {
            if (state == "stopping-send")
            {
                var oldVmic = Output(h, "v1");
                oldVmic.StopEntered = stopEntered;
                oldVmic.BlockInStop = releaseStop;
                ui.StopSend();
                Await(stopEntered);
                Assert.IsTrue(ui.GetSnapshot().IsStoppingSend);
            }

            if (reselectSource)
                Assert.IsTrue(ui.ReselectSourceToMicrophone(srcId, new("m2", "m2")).Succeeded);
            else
                Assert.IsTrue(ui.ReselectDestination(peerId, Mic("v2")).Succeeded);

            bool expectMuted = state is "sending" or "stopping-send";
            var snap = ui.GetSnapshot();
            if (reselectSource)
                Assert.AreEqual(expectMuted, snap.Sources.Single(s => s.Id == srcId).RowMuted);
            else
                Assert.AreEqual(expectMuted, snap.Destinations.Single(d => d.Id == peerId).ColumnMuted);
            // Cell mute setting itself is preserved (false).
            Assert.IsFalse(snap.Cells[(srcId, peerId)].CellMuted);
        }
        finally { releaseStop.Set(); }

        if (state == "stopping-send")
        {
            ui.WaitForReconcileIdle();
            ui.StartSend();
        }
        ui.WaitForReconcileIdle();

        if (state is "sending" or "stopping-send")
        {
            h.CurrentTimer.WaitForWorkerWaiting(1);
            var activeCap = h.Captures.LatestFor(reselectSource ? "mic:m2" : "mic:m1")!;
            var activeVmic = Output(h, reselectSource ? "v1" : "v2");
            for (int i = 0; i < 7; i++)
            {
                int m = 960 - activeCap.Queue.Stats.QueuedFrames;
                if (m > 0) activeCap.WriteAudio(TestHarness.MakeConstant(0.25f, m));
                h.CurrentTimer.StepOneBlock();
                var sent = Read(activeVmic);
                if (i >= 4) TestHarness.AssertAllZero(sent);
            }

            if (reselectSource) ui.SetRowMute(srcId, false);
            else ui.SetColumnMute(peerId, false);
            ui.WaitForReconcileIdle();

            for (int i = 0; i < 7; i++)
            {
                int m = 960 - activeCap.Queue.Stats.QueuedFrames;
                if (m > 0) activeCap.WriteAudio(TestHarness.MakeConstant(0.25f, m));
                h.CurrentTimer.StepOneBlock();
                var sent = Read(activeVmic);
                if (i >= 4) TestHarness.AssertBitEqual(TestHarness.MakeConstant(0.25f), sent);
            }
        }
        else if (state == "checking" && reselectSource)
        {
            h.CurrentTimer.WaitForWorkerWaiting(1);
            var activeCap = h.Captures.LatestFor("mic:m2")!;
            var ear = Output(h, "ear");
            for (int i = 0; i < 7; i++)
            {
                int m = 960 - activeCap.Queue.Stats.QueuedFrames;
                if (m > 0) activeCap.WriteAudio(TestHarness.MakeConstant(0.25f, m));
                h.CurrentTimer.StepOneBlock();
                var monitor = Read(ear);
                if (i >= 4) TestHarness.AssertBitEqual(TestHarness.MakeConstant(0.25f), monitor);
            }
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void C10_DelayedOldLossNotificationDoesNotStopNewSelection(bool testSource)
    {
        using var stopEntered = new ManualResetEventSlim();
        using var releaseStop = new ManualResetEventSlim();
        using var h = new TestHarness();
        var (srcId, peerId, _) = Start(h);
        var ui = h.Controller;
        var oldCap = h.Captures.LatestFor("mic:m")!;
        var oldVmic = Output(h, "v");

        if (testSource)
        {
            oldCap.StopEntered = stopEntered;
            oldCap.BlockInStop = releaseStop;
        }
        else
        {
            oldVmic.StopEntered = stopEntered;
            oldVmic.BlockInStop = releaseStop;
        }

        try
        {
            if (testSource)
            {
                Assert.IsTrue(ui.ReselectSourceToMicrophone(srcId, new("m2", "m2")).Succeeded);
                ui.SetRowMute(srcId, false);
            }
            else
            {
                Assert.IsTrue(ui.ReselectDestination(peerId, Mic("v2")).Succeeded);
                ui.SetColumnMute(peerId, false);
            }

            Await(stopEntered);
            // Old handle becomes Lost AFTER the user already reselected to the new device.
            if (testSource) oldCap.SimulateLost();
            else oldVmic.SimulateLost();
        }
        finally { releaseStop.Set(); }

        ui.WaitForReconcileIdle();
        ui.Poll();

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Sending, snap.Mode);
        if (testSource)
        {
            Assert.AreEqual(CaptureState.Running, snap.Sources.Single(s => s.Id == srcId).RuntimeState);
            var newCap = h.Captures.LatestFor("mic:m2")!;
            Assert.AreEqual(0, newCap.StopCalls);
        }
        else
        {
            Assert.AreEqual(CaptureState.Running, snap.Destinations.Single(d => d.Id == peerId).RuntimeState);
            var newVmic = Output(h, "v2");
            Assert.AreEqual(0, newVmic.StopCalls);
        }
    }

    [TestMethod]
    public async Task C11_StartupAndPresetLoadNeverAutoStartAndLeaveUnmatchedDevicesUnassigned()
    {
        using var h = new TestHarness(preConfigure: harness =>
        {
            harness.Presets.Seed("v1-normal", PresetV1Fixtures.Normal);
            harness.SourceCatalog.Microphones.Add(new("syn-mic-1", "マイクA"));
            harness.DestCatalog.VirtualMics.Add(new("syn-vmic-1", "通話先A", DestinationKind.VirtualMic, false));
            harness.DestCatalog.PlaybackDevices.Add(new("syn-ear-1", "モニター出力", DestinationKind.Ear, false));
        });
        var ui = h.Controller;

        // Startup with saved preset present: Stopped, empty table, 0 captures/outputs started.
        var startup = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, startup.Mode);
        Assert.IsEmpty(startup.Sources);
        Assert.AreEqual(DestinationKind.Ear, startup.Destinations.Single().Kind);
        Assert.IsEmpty(h.Captures.Created);
        Assert.IsEmpty(h.Outputs.Created);

        // 1. Load normal preset: still 0 captures/outputs started; app is unassigned; devices assigned.
        await ui.LoadPresetAsync("v1-normal");
        var loaded = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, loaded.Mode);
        Assert.IsEmpty(h.Captures.Created);
        Assert.IsEmpty(h.Outputs.Created);
        Assert.IsTrue(loaded.Sources[0].Target.IsAssigned);
        Assert.IsFalse(loaded.Sources[1].Target.IsAssigned);
        Assert.IsTrue(loaded.Destinations[0].Target.IsAssigned);
        Assert.IsTrue(loaded.Destinations[1].Target.IsAssigned);

        // Checking mode must NOT open virtual mic (only mic + ear).
        ui.StartCheck();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Checking, ui.GetSnapshot().Mode);
        Assert.AreEqual(1, h.Captures.Created.Count(c => c.Tag == "mic:syn-mic-1"));
        Assert.AreEqual(1, h.Outputs.Created.Count(o => o.DeviceId == "syn-ear-1"));
        Assert.AreEqual(0, h.Outputs.Created.Count(o => o.DeviceId == "syn-vmic-1"));
        ui.StopAll();
        ui.WaitForReconcileIdle();

        // 2. Missing devices -> all unassigned.
        h.SourceCatalog.Microphones.Clear();
        h.DestCatalog.VirtualMics.Clear();
        h.DestCatalog.PlaybackDevices.Clear();
        await ui.LoadPresetAsync("v1-normal");
        var missing = ui.GetSnapshot();
        Assert.IsTrue(missing.Sources.All(s => !s.Target.IsAssigned));
        Assert.IsTrue(missing.Destinations.All(d => !d.Target.IsAssigned));

        // 3. Ambiguous (non-unique) device IDs -> unassigned.
        h.SourceCatalog.Microphones.Add(new("syn-mic-1", "A1"));
        h.SourceCatalog.Microphones.Add(new("SYN-MIC-1", "A2"));
        h.DestCatalog.VirtualMics.Add(new("syn-vmic-1", "V1", DestinationKind.VirtualMic, false));
        h.DestCatalog.VirtualMics.Add(new("SYN-VMIC-1", "V2", DestinationKind.VirtualMic, false));
        h.DestCatalog.PlaybackDevices.Add(new("syn-ear-1", "E1", DestinationKind.Ear, false));
        h.DestCatalog.PlaybackDevices.Add(new("SYN-EAR-1", "E2", DestinationKind.Ear, false));
        await ui.LoadPresetAsync("v1-normal");
        var ambiguous = ui.GetSnapshot();
        Assert.IsTrue(ambiguous.Sources.All(s => !s.Target.IsAssigned));
        Assert.IsTrue(ambiguous.Destinations.All(d => !d.Target.IsAssigned));

        // 4. Catalog fetch failures -> unassigned, no crash, no auto-start.
        h.SourceCatalog.ThrowOnGetMicrophones = new IOException("mic list failed");
        h.DestCatalog.ThrowOnGetVirtualMics = new IOException("vmic list failed");
        h.DestCatalog.ThrowOnGetPlaybackDevices = new IOException("ear list failed");
        await ui.LoadPresetAsync("v1-normal");
        var failedCatalog = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, failedCatalog.Mode);
        Assert.IsTrue(failedCatalog.Sources.All(s => !s.Target.IsAssigned));
        Assert.IsTrue(failedCatalog.Destinations.All(d => !d.Target.IsAssigned));
        Assert.AreEqual(1, h.Captures.Created.Count);
        Assert.AreEqual(1, h.Outputs.Created.Count);
    }

    [TestMethod]
    [DataRow("corrupt-json")]
    [DataRow("wrong-version")]
    [DataRow("out-of-range-volume")]
    [DataRow("missing-cell-muted")]
    [DataRow("missing-row-muted")]
    [DataRow("missing-column-muted")]
    [DataRow("duplicate-mic")]
    [DataRow("duplicate-cell")]
    [DataRow("missing-cells")]
    [DataRow("source-field-contradiction")]
    public async Task C12_InvalidPresetWhileSendingStopsAllClearsTableNotifiesAndPreservesFile(string caseName)
    {
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var oldCap = h.Captures.LatestFor("mic:m")!;
        var oldVmic = Output(h, "v");
        var oldEar = Output(h, "ear");

        string badJson = caseName switch
        {
            "corrupt-json" => "{ not valid json",
            "wrong-version" => """
                {"version":2,"name":"bad","autoReduce":true,"sources":[],"destinations":[],"cells":[]}
                """,
            "out-of-range-volume" => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[{"name":"M","kind":"Microphone","rowMuted":false,"microphoneId":"m","appExeName":null}],
                 "destinations":[{"name":"V","kind":"VirtualMic","columnMuted":false,"deviceId":"v","targetAppSourceIndex":null}],
                 "cells":[{"sourceIndex":0,"destinationIndex":0,"volumePercent":205,"muted":true,"locked":false}]}
                """,
            "missing-cell-muted" => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[{"name":"M","kind":"Microphone","rowMuted":false,"microphoneId":"m","appExeName":null}],
                 "destinations":[{"name":"V","kind":"VirtualMic","columnMuted":false,"deviceId":"v","targetAppSourceIndex":null}],
                 "cells":[{"sourceIndex":0,"destinationIndex":0,"volumePercent":100,"locked":false}]}
                """,
            "missing-row-muted" => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[{"name":"M","kind":"Microphone","microphoneId":"m","appExeName":null}],
                 "destinations":[],
                 "cells":[]}
                """,
            "missing-column-muted" => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[],
                 "destinations":[{"name":"V","kind":"VirtualMic","deviceId":"v","targetAppSourceIndex":null}],
                 "cells":[]}
                """,
            "duplicate-mic" => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[
                   {"name":"M1","kind":"Microphone","rowMuted":false,"microphoneId":"m","appExeName":null},
                   {"name":"M2","kind":"Microphone","rowMuted":false,"microphoneId":"M","appExeName":null}
                 ],
                 "destinations":[],
                 "cells":[]}
                """,
            "duplicate-cell" => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[{"name":"M","kind":"Microphone","rowMuted":false,"microphoneId":"m","appExeName":null}],
                 "destinations":[{"name":"V","kind":"VirtualMic","columnMuted":false,"deviceId":"v","targetAppSourceIndex":null}],
                 "cells":[
                   {"sourceIndex":0,"destinationIndex":0,"volumePercent":100,"muted":true,"locked":false},
                   {"sourceIndex":0,"destinationIndex":0,"volumePercent":100,"muted":false,"locked":false}
                 ]}
                """,
            "missing-cells" => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[{"name":"M","kind":"Microphone","rowMuted":false,"microphoneId":"m","appExeName":null}],
                 "destinations":[
                   {"name":"V","kind":"VirtualMic","columnMuted":false,"deviceId":"v","targetAppSourceIndex":null},
                   {"name":"E","kind":"Ear","columnMuted":false,"deviceId":"ear","targetAppSourceIndex":null}
                 ],
                 "cells":[{"sourceIndex":0,"destinationIndex":0,"volumePercent":100,"muted":true,"locked":false}]}
                """,
            _ => """
                {"version":1,"name":"bad","autoReduce":true,
                 "sources":[{"name":"M","kind":"Microphone","rowMuted":false,"microphoneId":"m","appExeName":"oops.exe"}],
                 "destinations":[],
                 "cells":[]}
                """
        };

        h.Presets.Seed("bad", badJson);
        await ui.LoadPresetAsync("bad");
        ui.WaitForReconcileIdle();

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, snap.Mode);
        Assert.IsEmpty(snap.Sources);
        Assert.AreEqual(DestinationKind.Ear, snap.Destinations.Single().Kind);
        Assert.IsEmpty(snap.Cells);
        Assert.IsFalse(string.IsNullOrWhiteSpace(snap.Notice));
        Assert.AreEqual(badJson, h.Presets.GetRaw("bad"));
        Assert.AreEqual(1, oldCap.StopCalls);
        Assert.AreEqual(1, oldVmic.StopCalls);
        Assert.AreEqual(1, oldEar.StopCalls);
    }

    [TestMethod]
    public async Task C12_SaveFailureAndStaleLoadDoNotChangeTableOrRunningState()
    {
        using var readEntered = new ManualResetEventSlim();
        using var releaseRead = new ManualResetEventSlim();
        using var h = new TestHarness();
        var (srcId, _, _) = Start(h);
        var ui = h.Controller;
        var vmic = Output(h, "v");

        await ui.SavePresetAsync("keep");
        string savedBefore = h.Presets.GetRaw("keep")!;

        // Save failure leaves table, running state, and existing file intact.
        ui.RenameSource(srcId, "modified");
        h.Presets.ThrowOnWrite = new IOException("disk full");
        await ui.SavePresetAsync("keep");
        h.Presets.ThrowOnWrite = null;

        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        Assert.AreEqual("modified", ui.GetSnapshot().Sources.Single().Name);
        Assert.AreEqual(savedBefore, h.Presets.GetRaw("keep"));
        Assert.AreEqual(0, vmic.StopCalls);

        // Stale load (even of broken JSON) is discarded if table changed while reading.
        h.Presets.Seed("stale-bad", "{ broken");
        h.Presets.ReadEntered = readEntered;
        h.Presets.BlockInRead = releaseRead;
        try
        {
            Task staleLoad = ui.LoadPresetAsync("stale-bad");
            Await(readEntered);
            ui.RenameSource(srcId, "after-edit");
            releaseRead.Set();
            await staleLoad;
        }
        finally
        {
            releaseRead.Set();
            h.Presets.ReadEntered = null;
            h.Presets.BlockInRead = null;
        }

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Sending, snap.Mode);
        Assert.AreEqual("after-edit", snap.Sources.Single().Name);
        Assert.AreEqual(0, vmic.StopCalls);
    }

    [TestMethod]
    public async Task C12_Loads38efd8fFixturesVerbatimAndMatchesRoutesVolumeMuteLock()
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        h.SourceCatalog.Microphones.Add(new("syn-mic-1", "マイクA"));
        h.DestCatalog.VirtualMics.Add(new("syn-vmic-1", "通話先A", DestinationKind.VirtualMic, false));
        h.DestCatalog.PlaybackDevices.Add(new("syn-ear-1", "モニター出力", DestinationKind.Ear, false));

        h.Presets.Seed("v1-normal", PresetV1Fixtures.Normal);
        h.Presets.Seed("v1-unassigned", PresetV1Fixtures.Unassigned);
        h.Presets.Seed("v1-empty", PresetV1Fixtures.Empty);

        // 1. Normal fixture
        await ui.LoadPresetAsync("v1-normal");
        var normal = ui.GetSnapshot();
        Assert.AreEqual("v1-normal", normal.PresetName);
        Assert.IsFalse(normal.AutoReduce);
        Assert.HasCount(2, normal.Sources);
        Assert.HasCount(2, normal.Destinations);
        Assert.AreEqual("マイクA", normal.Sources[0].Name);
        Assert.IsTrue(normal.Sources[0].Target.IsAssigned);
        Assert.IsFalse(normal.Sources[0].RowMuted);
        Assert.AreEqual("sample-app.exe", normal.Sources[1].Name);
        Assert.IsFalse(normal.Sources[1].Target.IsAssigned);
        Assert.IsTrue(normal.Sources[1].RowMuted);
        Assert.AreEqual("通話先A", normal.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Name);
        Assert.IsTrue(normal.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Target.IsAssigned);
        Assert.IsFalse(normal.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).ColumnMuted);
        Assert.AreEqual(normal.Sources[1].Id, normal.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).TargetAppSourceId);
        Assert.AreEqual("モニター出力", normal.Destinations.Single(d => d.Kind == DestinationKind.Ear).Name);
        Assert.IsTrue(normal.Destinations.Single(d => d.Kind == DestinationKind.Ear).Target.IsAssigned);
        Assert.IsTrue(normal.Destinations.Single(d => d.Kind == DestinationKind.Ear).ColumnMuted);
        Assert.IsNull(normal.Destinations.Single(d => d.Kind == DestinationKind.Ear).TargetAppSourceId);

        var c00 = normal.Cells[(normal.Sources[0].Id, normal.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id)];
        var c01 = normal.Cells[(normal.Sources[0].Id, normal.Destinations.Single(d => d.Kind == DestinationKind.Ear).Id)];
        var c10 = normal.Cells[(normal.Sources[1].Id, normal.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id)];
        var c11 = normal.Cells[(normal.Sources[1].Id, normal.Destinations.Single(d => d.Kind == DestinationKind.Ear).Id)];
        Assert.AreEqual((135, false, true), (c00.VolumePercent, c00.CellMuted, c00.Locked));
        Assert.AreEqual((100, true, false), (c01.VolumePercent, c01.CellMuted, c01.Locked));
        Assert.AreEqual((100, true, false), (c10.VolumePercent, c10.CellMuted, c10.Locked));
        Assert.AreEqual((80, false, false), (c11.VolumePercent, c11.CellMuted, c11.Locked));

        // 2. Unassigned fixture
        await ui.LoadPresetAsync("v1-unassigned");
        var unassigned = ui.GetSnapshot();
        Assert.AreEqual("v1-unassigned", unassigned.PresetName);
        Assert.IsTrue(unassigned.AutoReduce);
        Assert.HasCount(2, unassigned.Sources);
        Assert.HasCount(2, unassigned.Destinations);
        Assert.IsTrue(unassigned.Sources.All(s => !s.Target.IsAssigned));
        Assert.IsTrue(unassigned.Destinations.All(d => !d.Target.IsAssigned));
        Assert.AreEqual(unassigned.Sources[1].Id, unassigned.Destinations.First(d => d.Kind == DestinationKind.VirtualMic).TargetAppSourceId);
        var u01 = unassigned.Cells[(unassigned.Sources[0].Id, unassigned.Destinations.Single(d => d.Kind == DestinationKind.Ear).Id)];
        Assert.AreEqual((90, false, true), (u01.VolumePercent, u01.CellMuted, u01.Locked));

        // 3. Empty fixture
        await ui.LoadPresetAsync("v1-empty");
        var empty = ui.GetSnapshot();
        Assert.AreEqual("v1-empty", empty.PresetName);
        Assert.IsTrue(empty.AutoReduce);
        Assert.IsEmpty(empty.Sources);
        Assert.AreEqual(DestinationKind.Ear, empty.Destinations.Single().Kind);
        Assert.IsEmpty(empty.Cells);
    }

    [TestMethod]
    [DataRow("duplicate-cell-muted")]
    [DataRow("duplicate-auto-reduce")]
    public async Task C12_DuplicateJsonPropertyIsRejected(string variant)
    {
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;

        string dupJson = variant == "duplicate-cell-muted"
            ? """
              {"version":1,"name":"dup","autoReduce":true,
               "sources":[{"name":"M","kind":"Microphone","rowMuted":false,"microphoneId":"m","appExeName":null}],
               "destinations":[{"name":"V","kind":"VirtualMic","columnMuted":false,"deviceId":"v","targetAppSourceIndex":null}],
               "cells":[{"sourceIndex":0,"destinationIndex":0,"volumePercent":100,"muted":true,"muted":false,"locked":false}]}
              """
            : """
              {"version":1,"name":"dup","autoReduce":true,"autoReduce":false,"sources":[],"destinations":[],"cells":[]}
              """;

        h.Presets.Seed("dup", dupJson);
        await ui.LoadPresetAsync("dup");
        ui.WaitForReconcileIdle();

        var snap = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, snap.Mode);
        Assert.IsEmpty(snap.Sources);
        Assert.AreEqual(DestinationKind.Ear, snap.Destinations.Single().Kind);
        Assert.IsEmpty(snap.Cells);
        Assert.IsNull(snap.PresetName);
        Assert.IsFalse(string.IsNullOrWhiteSpace(snap.Notice));
        Assert.AreEqual(dupJson, h.Presets.GetRaw("dup"));
    }

    [TestMethod]
    [DataRow("sending", "auto-only")]
    [DataRow("sending", "suspend-only")]
    [DataRow("sending", "auto-then-suspend")]
    [DataRow("sending", "suspend-then-auto")]
    [DataRow("sending", "duplicate-suspend-and-resume")]
    [DataRow("starting", "auto-only")]
    public void C13_SuspendAndResumeVariantsHandleBothKindsOrdersDuplicatesAndManualRestart(
        string startState, string sequence)
    {
        using var startEntered = new ManualResetEventSlim();
        using var releaseStart = new ManualResetEventSlim();
        using var stopEntered = new ManualResetEventSlim();
        using var releaseStop = new ManualResetEventSlim();
        using var h = new TestHarness();
        var ui = h.Controller;
        FakeOutputHandle? oldVmic = null;
        Recording? rec = null;

        try
        {
            if (startState == "starting")
            {
                int src = ui.AddMicrophoneSource(new("m", "m")).ExistingId!.Value;
                int dst = ui.AddDestination(Mic("v")).ExistingId!.Value;
                ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false));
                ui.SetCellMute(src, dst, false);
                h.Outputs.Configure = o =>
                {
                    if (o.DeviceId == "v")
                    {
                        o.StartEntered = startEntered;
                        o.BlockInStart = releaseStart;
                    }
                };
                ui.StartSend();
                Await(startEntered);
                h.Outputs.Configure = null;
                oldVmic = Output(h, "v");
            }
            else
            {
                var (src, dst, _) = Start(h);
                Assert.IsTrue(ui.ToggleListenCell(src, dst).Succeeded);
                ui.WaitForReconcileIdle();
                rec = new Recording();
                ui.StartRecording(rec);
                oldVmic = Output(h, "v");
                oldVmic.StopEntered = stopEntered;
                oldVmic.BlockInStop = releaseStop;
            }

            // Suspend must return immediately and block starting until resumed AND stop completes.
            var suspendThread = new Thread(ui.OnPowerSuspend) { IsBackground = true };
            suspendThread.Start();
            Assert.IsTrue(suspendThread.Join(Watchdog));

            if (startState == "sending")
            {
                Await(stopEntered);
                Assert.IsFalse(oldVmic!.Permit.TryBegin());
                Assert.IsFalse(rec!.Permit.TryBegin());
            }

            // Duplicate suspend must not change stop count or state.
            if (sequence == "duplicate-suspend-and-resume")
                ui.OnPowerSuspend();

            // Start is rejected while suspended.
            Assert.IsFalse(ui.GetSnapshot().CanStartSend);
            ui.StartSend();
            Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);

            // Resume while stop is still in progress: still cannot start until stop completes.
            if (sequence == "auto-only")
                ui.OnPowerResume(PowerResumeKind.Automatic);
            else if (sequence == "suspend-only")
                ui.OnPowerResume(PowerResumeKind.Suspend);
            else if (sequence == "auto-then-suspend")
            {
                ui.OnPowerResume(PowerResumeKind.Automatic);
                ui.OnPowerResume(PowerResumeKind.Suspend);
            }
            else if (sequence == "suspend-then-auto")
            {
                ui.OnPowerResume(PowerResumeKind.Suspend);
                ui.OnPowerResume(PowerResumeKind.Automatic);
            }
            else
            {
                ui.OnPowerResume(PowerResumeKind.Automatic);
                ui.OnPowerResume(PowerResumeKind.Automatic);
                ui.OnPowerResume(PowerResumeKind.Suspend);
            }

            Assert.IsFalse(ui.GetSnapshot().CanStartSend);
            ui.StartSend();
            Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        }
        finally
        {
            releaseStart.Set();
            releaseStop.Set();
        }

        ui.WaitForReconcileIdle();
        var afterStop = ui.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, afterStop.Mode);
        Assert.AreEqual(ListeningKind.None, afterStop.Listening.Kind);
        Assert.IsTrue(afterStop.CanStartSend);
        Assert.AreEqual(1, oldVmic!.StopCalls);
        if (rec != null) Assert.AreEqual(1, rec.Stops);

        // Manual start works with fresh parts after resume + stop completion.
        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        Assert.AreNotSame(oldVmic, Output(h, "v"));
    }

    [TestMethod]
    [DataRow(PowerResumeKind.Automatic)]
    [DataRow(PowerResumeKind.Suspend)]
    public void C13_ResumeWithoutPriorSuspendStopsAllAndSharesResultAcrossDuplicates(PowerResumeKind firstKind)
    {
        using var stopEntered = new ManualResetEventSlim();
        using var releaseStop = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var oldVmic = Output(h, "v");
        oldVmic.StopEntered = stopEntered;
        oldVmic.BlockInStop = releaseStop;

        var otherKind = firstKind == PowerResumeKind.Automatic ? PowerResumeKind.Suspend : PowerResumeKind.Automatic;
        try
        {
            ui.OnPowerResume(firstKind);
            Await(stopEntered);
            Assert.IsFalse(oldVmic.Permit.TryBegin());

            // Advance 3s and deliver duplicate / other-kind resume: must NOT extend deadline or double-stop.
            h.Clock.AdvanceMs(3000);
            ui.OnPowerResume(otherKind);
            ui.OnPowerResume(firstKind);
            Assert.IsTrue(ui.GetSnapshot().IsStopping);
            Assert.IsNull(ui.GetStopResult(oldVmic));
        }
        finally { releaseStop.Set(); }

        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        Assert.AreEqual(1, oldVmic.StopCalls);

        // Manual restart works after stop completes.
        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
    }

    [TestMethod]
    public void C13_SuspendTimeoutDuringSleepIsDetectedOnResume()
    {
        using var stopEntered = new ManualResetEventSlim();
        using var releaseStop = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var oldVmic = Output(h, "v");
        oldVmic.StopEntered = stopEntered;
        oldVmic.BlockInStop = releaseStop;

        try
        {
            ui.OnPowerSuspend();
            Await(stopEntered);
            h.Clock.AdvanceMs(5000);
            ui.OnPowerResume(PowerResumeKind.Automatic);
            Until(() => !ui.GetSnapshot().IsStopping);

            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
            Assert.AreEqual(StopResult.Timeout, ui.GetStopResult(oldVmic));

            // Duplicate resume must not clear Error state.
            ui.OnPowerResume(PowerResumeKind.Suspend);
            Assert.AreEqual(AppMode.Error, ui.GetSnapshot().Mode);
        }
        finally { releaseStop.Set(); }
        Until(() => oldVmic.DisposeCalls == 1);
    }

    [TestMethod]
    [DataRow(4999, false)]
    [DataRow(5000, false)]
    [DataRow(5000, true)]
    public void C13_WatchdogGapBoundaryAndMonitorVsOutputRace(int advanceMs, bool outputFirst)
    {
        using var h = new TestHarness(enableMonitorGapStop: true);
        Start(h);
        var ui = h.Controller;
        var vmic = Output(h, "v");

        // Establish a clean baseline heartbeat before advancing the clock.
        ui.CheckMonitorNow();
        Assert.IsTrue(vmic.Permit.TryBegin());
        vmic.Permit.End();

        h.Clock.AdvanceMs(advanceMs);

        if (advanceMs < 5000)
        {
            ui.CheckMonitorNow();
            Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
            Assert.IsTrue(vmic.Permit.TryBegin());
            vmic.Permit.End();
            Assert.AreEqual(0, vmic.StopCalls);
            return;
        }

        if (outputFirst)
        {
            // Output runs before monitor: TryBegin rejects immediately (0 transfers) and wakes monitor without erasing gap.
            Assert.IsFalse(vmic.Permit.TryBegin());
            Until(() => ui.GetSnapshot().Mode == AppMode.Stopped && !ui.GetSnapshot().IsStopping);
        }
        else
        {
            // Monitor runs before output: revokes permit and stops all; subsequent TryBegin rejects (0 transfers).
            ui.CheckMonitorNow();
            Assert.IsFalse(vmic.Permit.TryBegin());
            ui.WaitForReconcileIdle();
        }

        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        Assert.AreEqual(1, vmic.StopCalls);
        Assert.IsFalse(vmic.Permit.TryBegin());

        // Subsequent power notification after watchdog stop must not re-stop or auto-start.
        ui.OnPowerSuspend();
        ui.OnPowerResume(PowerResumeKind.Automatic);
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        Assert.AreEqual(1, vmic.StopCalls);
    }

    [TestMethod]
    public async Task C13_R1_SuspendWhileOverlayLoadingDoesNotLeaveOverlayStuckLoading()
    {
        using var fetchEntered = new ManualResetEventSlim();
        using var releaseFetch = new ManualResetEventSlim();
        using var h = new TestHarness();
        h.SourceCatalog.Microphones.Add(new("m2", "m2"));
        h.SourceCatalog.GetMicrophonesEntered = fetchEntered;
        h.SourceCatalog.BlockInGetMicrophones = releaseFetch;
        Start(h);
        var ui = h.Controller;

        try
        {
            ui.OpenAddSourceOverlay();
            Await(fetchEntered);
            Assert.IsTrue(ui.GetSnapshot().Overlay.IsLoading);

            ui.OnPowerSuspend();
            releaseFetch.Set();
            await ui.WaitForIdleTasksAsync();

            var snap = ui.GetSnapshot();
            Assert.IsFalse(snap.Overlay.IsLoading);
            Assert.AreEqual(OverlayKind.None, snap.Overlay.Kind);
        }
        finally
        {
            releaseFetch.Set();
            h.SourceCatalog.GetMicrophonesEntered = null;
            h.SourceCatalog.BlockInGetMicrophones = null;
        }
    }

    [TestMethod]
    [DataRow(PowerResumeKind.Automatic, PowerResumeKind.Suspend)]
    [DataRow(PowerResumeKind.Suspend, PowerResumeKind.Automatic)]
    public void C13_R2_SecondResumeKindAfterManualStartDoesNotStopButSameKindDoes(
        PowerResumeKind firstKind, PowerResumeKind secondKind)
    {
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;

        // Suspend -> first resume kind -> stop completes -> user manually starts.
        ui.OnPowerSuspend();
        ui.OnPowerResume(firstKind);
        ui.WaitForReconcileIdle();
        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        var activeVmic = Output(h, "v");

        // The other kind from the same resume wave arrives late: must NOT stop.
        ui.OnPowerResume(secondKind);
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        Assert.AreEqual(0, activeVmic.StopCalls);

        // The already-seen kind arriving again after manual start is a new resume without suspend: MUST stop all.
        ui.OnPowerResume(firstKind);
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        Assert.AreEqual(1, activeVmic.StopCalls);
    }

    [TestMethod]
    public void C13_R3_PowerRegistrationFailureReasonPersistsAcrossStopAllUntilRegistered()
    {
        using var h = new TestHarness();
        var ui = h.Controller;
        const string reason = "スリープ・復帰の通知を登録できませんでした（エラーコード: 5）。再登録するまで開始できません。";

        ui.SetPowerNotificationRegistrationFailed(reason);
        Assert.AreEqual(reason, ui.GetSnapshot().Notice);
        Assert.IsFalse(ui.GetSnapshot().CanStartSend);

        // StopAll must NOT clear the registration failure reason while still unregistered.
        ui.StopAll();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(reason, ui.GetSnapshot().Notice);
        Assert.IsFalse(ui.GetSnapshot().CanStartSend);

        // Once registration succeeds, the reason clears and start is allowed again.
        ui.SetPowerNotificationRegistered();
        Assert.IsNull(ui.GetSnapshot().Notice);
        Assert.IsTrue(ui.GetSnapshot().CanStartSend);
    }

    [TestMethod]
    [DataRow("output-throws")]
    [DataRow("capture-throws")]
    [DataRow("output-blocks")]
    public void R12_StatusErrorOrHangNeverPreventsStopCall(string variant)
    {
        using var statusEntered = new ManualResetEventSlim();
        using var releaseStatus = new ManualResetEventSlim();
        using var h = new TestHarness();
        Start(h);
        var ui = h.Controller;
        var cap = h.Captures.LatestFor("mic:m")!;
        var vmic = Output(h, "v");

        try
        {
            if (variant == "output-throws")
                vmic.ThrowOnStatus = new System.Runtime.InteropServices.COMException("status com error");
            else if (variant == "capture-throws")
                cap.ThrowOnStatus = new System.Runtime.InteropServices.COMException("status com error");
            else
            {
                vmic.StatusEntered = statusEntered;
                vmic.BlockInStatus = releaseStatus;
            }

            ui.StopAll();
            if (variant == "output-blocks")
            {
                Await(statusEntered);
                Assert.AreEqual(1, vmic.StopCalls);
                releaseStatus.Set();
            }

            ui.WaitForReconcileIdle();
            Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
            Assert.AreEqual(1, cap.StopCalls);
            Assert.AreEqual(1, vmic.StopCalls);
            Assert.AreEqual(1, cap.DisposeCalls);
            Assert.AreEqual(1, vmic.DisposeCalls);
        }
        finally { releaseStatus.Set(); }
    }

    [TestMethod]
    public void R13_GapDetectedByOutputStopsEvenIfMonitorReadEarlierTimestampAndDoesNotStopNextSession()
    {
        using var h = new TestHarness(enableMonitorGapStop: true);
        Start(h);
        var ui = h.Controller;
        var vmic = Output(h, "v");

        ui.CheckMonitorNow();
        h.Clock.AdvanceMs(4999);

        // Simulate exact race: monitor reads 4999ms; before monitor writes lastMonitorTicks,
        // clock reaches 5000ms and output TryBegin detects the gap and revokes the permit.
        bool raced = false;
        h.Clock.InterceptGetTimestamp = current =>
        {
            if (raced) return current;
            raced = true;
            h.Clock.InterceptGetTimestamp = null;
            h.Clock.AdvanceMs(1);
            Assert.IsFalse(vmic.Permit.TryBegin());
            return current; // Monitor receives the earlier 4999ms timestamp!
        };

        ui.CheckMonitorNow();
        ui.CheckMonitorNow();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        Assert.AreEqual(1, vmic.StopCalls);

        // Next manual session must NOT be stopped by the previous session's gap detection record.
        ui.StartSend();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        ui.CheckMonitorNow();
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        var newVmic = Output(h, "v");
        Assert.IsTrue(newVmic.Permit.TryBegin());
        newVmic.Permit.End();
    }

    [TestMethod]
    public void Preview_ZeroOutputs_StatusTexts_OverlayStop_And_BitExactSwitch()
    {
        using var h = new TestHarness();
        var ui = h.Controller;

        // Empty table: CanStartPreview is false and StartPreview is ignored.
        Assert.IsFalse(ui.GetSnapshot().CanStartPreview);
        ui.StartPreview();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);

        int micId = ui.AddMicrophoneSource(new("m", "m")).ExistingId!.Value;
        int peerId = ui.AddDestination(Mic("v")).ExistingId!.Value;
        int earId = ui.AddDestination(new("ear", "ear", DestinationKind.Ear, false)).ExistingId!.Value;
        ui.SetCellMute(micId, peerId, false);
        ui.SetCellMute(micId, earId, false);
        ui.SetAutoReduce(false);

        var stoppedSnap = ui.GetSnapshot();
        Assert.IsTrue(stoppedSnap.CanStartPreview);
        Assert.AreEqual("未取得", stoppedSnap.Sources[0].StatusText);
        Assert.AreEqual("", stoppedSnap.Sources[0].Meter.DisplayDb);

        // Open overlay -> CanStartPreview becomes false; close -> true again.
        ui.OpenSettingsOverlay();
        Assert.IsFalse(ui.GetSnapshot().CanStartPreview);
        ui.StartPreview();
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        ui.CloseOverlay();
        Assert.IsTrue(ui.GetSnapshot().CanStartPreview);

        // StartPreview: 0 outputs created, double StartPreview is ignored.
        ui.StartPreview();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        Assert.AreEqual(AppMode.Preview, ui.GetSnapshot().Mode);
        Assert.AreEqual("入力メーター動作中", ui.GetSnapshot().StatusText);
        Assert.IsFalse(ui.GetSnapshot().CanStartPreview);
        Assert.IsTrue(ui.GetSnapshot().CanStartCheck);
        Assert.IsTrue(ui.GetSnapshot().CanStartSend);
        Assert.IsEmpty(h.Outputs.Created);
        ui.StartPreview();
        Assert.AreEqual(1, h.Captures.Created.Count);

        // Feed +0.25 in Preview -> meter reads -12 dB, outputs still 0.
        for (int i = 0; i < 4; i++) Tick(h, .25f);
        ui.Poll();
        Assert.AreEqual("−12 dB", ui.GetSnapshot().Sources[0].Meter.DisplayDb);
        Assert.IsNull(ui.GetSnapshot().Sources[0].StatusText);
        Assert.IsEmpty(h.Outputs.Created);

        // Overlay open during Preview: StopAll works immediately and closes nothing unexpectedly.
        ui.OpenAddSourceOverlay();
        Assert.IsTrue(ui.GetSnapshot().Overlay.IsOpen);
        Assert.IsFalse(ui.GetSnapshot().CanStartCheck);
        Assert.IsFalse(ui.GetSnapshot().CanStartSend);
        Assert.IsTrue(ui.GetSnapshot().CanStopAll);
        ui.StopAll();
        ui.WaitForReconcileIdle();
        Assert.AreEqual(AppMode.Stopped, ui.GetSnapshot().Mode);
        Assert.AreEqual("未取得", ui.GetSnapshot().Sources[0].StatusText);
        Assert.AreEqual("", ui.GetSnapshot().Sources[0].Meter.DisplayDb);
        ui.CloseOverlay();

        // Switch Preview -> Sending and verify bit-exact equality with a fresh control fed only +0.0625!
        ui.StartPreview();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        for (int i = 0; i < 4; i++) Tick(h, .25f);
        ui.Poll();
        Assert.AreEqual("−12 dB", ui.GetSnapshot().Sources[0].Meter.DisplayDb);

        ui.StartSend();
        ui.WaitForReconcileIdle();
        h.CurrentTimer.WaitForWorkerWaiting(1);
        Assert.AreEqual(AppMode.Sending, ui.GetSnapshot().Mode);
        foreach (var o in h.Outputs.Created) o.Queue.Flush();

        var switchedPeer = new List<float[]>();
        var switchedEar = new List<float[]>();
        for (int i = 0; i < 7; i++)
        {
            Tick(h, .0625f);
            switchedPeer.Add(Read(Output(h, "v")));
            switchedEar.Add(Read(Output(h, "ear")));
        }

        using var control = new TestHarness();
        var (cs, cp, ce) = Start(control);
        control.Controller.SetAutoReduce(false);
        control.Controller.WaitForReconcileIdle();
        for (int i = 0; i < 7; i++)
        {
            Tick(control, .0625f);
            TestHarness.AssertBitEqual(Read(Output(control, "v")), switchedPeer[i]);
            TestHarness.AssertBitEqual(Read(Output(control, "ear")), switchedEar[i]);
        }
    }
}
