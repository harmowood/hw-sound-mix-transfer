using System.Collections.Concurrent;
using HwSoundMix.Capture;
using HwSoundMix.Engine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

public sealed partial class VirtualMicOutputPr4Tests
{
    private static readonly TimeSpan LogTimeout = TimeSpan.FromSeconds(5);

    // Step audio separately from the controller's rate-limit and stop-deadline clock.
    private sealed class MicSession
    {
        public readonly ScriptedMicDevice Device = new();
        public readonly StepWaiter Waiter;
        public readonly VirtualMicOutput Output;

        public MicSession(string id)
        {
            var clock = new FakeClock();
            Waiter = new StepWaiter(clock, true);
            Output = new VirtualMicOutput(id, new PairQuery(One, Two), () => Device, clock, Waiter);
        }

        public void Advance(ulong frames, ulong silence = 0)
        {
            Device.Consume(480);
            Device.Overrun += frames;
            Device.Silence += silence;
            Waiter.StepAndWaitBlocked();
            Assert.AreEqual(CaptureState.Running, Output.Status.State);
        }
    }

    private sealed class LogRig : IDisposable
    {
        public readonly FakeClock Clock = new();
        public readonly ConcurrentQueue<OverrunSummaryEvent> Summaries = new();
        public readonly ConcurrentQueue<FailureEvent> Failures = new();
        public readonly AppController Controller;
        public readonly int FirstId;
        private readonly ConcurrentDictionary<string, MicSession> sessions = new();

        public LogRig(bool pair = false, DiagnosticLog? log = null)
        {
            var factory = new DelegateOutputFactory(
                id => (sessions[id] = new MicSession(id)).Output, _ => new SimpleEarOutput(Clock));
            Controller = new AppController(() => new MixEngine(() => new FakeEngineTimer()),
                new FakeCaptureFactory(), factory, new FakeSourceCatalog(), new FakeDestinationCatalog(),
                new InMemoryPresetStore(), Clock,
                diagnostics: log ?? new DiagnosticLog(write: Failures.Enqueue, writeSummary: Summaries.Enqueue));
            FirstId = Controller.AddDestination(Device(1)).ExistingId!.Value;
            if (pair) Assert.IsTrue(Controller.AddDestination(Device(2)).Succeeded);
            Controller.StartSend();
        }

        public static OutputDeviceInfo Device(int number) =>
            new($"HwSoundMixMic{number}", @"C:\Users\private-name\record", DestinationKind.VirtualMic, false);

        public MicSession Ready(int number = 1)
        {
            Controller.WaitForReconcileIdle();
            var session = sessions[Device(number).Id];
            Assert.IsTrue(session.Waiter.WaitUntilBlocked(1, LogTimeout));
            return session;
        }

        public void Dispose() => Controller.Dispose();
    }

    [TestMethod]
    public async Task Overrun_ConcurrentPublicationAndCollectionPreserveEveryIncrement()
    {
        var accumulator = new OverrunAccumulator();
        const int repetitions = 50_000;
        using var start = new ManualResetEventSlim();
        Task writer = Task.Run(() =>
        {
            start.Wait();
            for (int i = 0; i < repetitions; i++)
            {
                accumulator.Add(480, 1);
                accumulator.Add(0, 2);
                accumulator.Add(960, 0);
            }
        });
        OverrunCounts total = default;
        start.Set();
        while (!writer.IsCompleted)
        {
            total = total.Merge(accumulator.Take());
            Thread.Yield();
        }
        await writer;
        total = total.Merge(accumulator.Take());
        Assert.AreEqual(new OverrunCounts(2 * repetitions, 1440 * repetitions, 960, 3 * repetitions), total);
        Assert.AreEqual(default(OverrunCounts), accumulator.Take());
    }

    [TestMethod]
    public void Overrun_PollUsesSuccessfulBatchesAndStopFlushesOnlyTheRemainder()
    {
        using var rig = new LogRig();
        var mic = rig.Ready();
        mic.Advance(0, 10);
        rig.Controller.Poll();
        mic.Device.BeforeControl = cmd => { if (cmd == CmdWrite) mic.Device.Overrun += 960; };
        mic.Advance(480, 20);
        mic.Device.BeforeControl = null;
        rig.Controller.Poll();
        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Summaries.Count == 1, LogTimeout));
        mic.Advance(240, 5);
        rig.Clock.AdvanceMs(59_000);
        rig.Controller.Poll();
        mic.Advance(120);
        rig.Clock.AdvanceMs(1_000);
        rig.Controller.Poll();
        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Summaries.Count == 2, LogTimeout));
        mic.Advance(42);
        rig.Controller.Poll();
        rig.Controller.StopSend();
        rig.Controller.WaitForReconcileIdle();
        rig.Dispose();

        var rows = rig.Summaries.ToArray();
        Assert.HasCount(3, rows);
        Assert.AreEqual(new OverrunCounts(2, 1440, 960, 30), rows[0].Counts);
        Assert.AreEqual(new OverrunCounts(2, 360, 240, 5), rows[1].Counts);
        Assert.AreEqual(new OverrunCounts(1, 42, 42, 0), rows[2].Counts);
        Assert.IsFalse(rows[0].Final || rows[1].Final);
        Assert.IsTrue(rows[2].Final);
        Assert.AreEqual(AppMode.Checking, rows[2].Mode);
        Assert.IsEmpty(rig.Failures);
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("reselect")]
    [DataRow("stopAll")]
    [DataRow("dispose")]
    public async Task Overrun_StalePollCannotDuplicateFinalBatch(string action)
    {
        using var rig = new LogRig();
        rig.Ready().Advance(480);
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var controller = rig.Controller;
        controller.OnBeforePollApply = () => { paused.Set(); resume.Wait(LogTimeout); };
        Task poll = Task.Run(controller.Poll);
        try
        {
            Assert.IsTrue(paused.Wait(LogTimeout));
            switch (action)
            {
                case "remove": controller.RemoveDestination(rig.FirstId); break;
                case "reselect": Assert.IsTrue(controller.ReselectDestination(rig.FirstId, LogRig.Device(2)).Succeeded); break;
                case "stopAll": controller.StopAll(); break;
                case "dispose": controller.Dispose(); break;
            }
            if (action != "dispose") controller.WaitForReconcileIdle();
        }
        finally { resume.Set(); }
        await poll.WaitAsync(LogTimeout);
        rig.Dispose();
        var row = rig.Summaries.Single();
        Assert.AreEqual(1, row.MicNumber);
        Assert.IsTrue(row.Final);
        Assert.AreEqual(new OverrunCounts(1, 480, 480, 0), row.Counts);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Overrun_TerminalFlushIsSeparateFromFailureAndRewaitStartsFresh(bool lost)
    {
        using var rig = new LogRig();
        var mic = rig.Ready();
        mic.Advance(960);
        rig.Controller.Poll();
        mic.Advance(480);
        if (lost) { mic.Device.Capturing = false; mic.Device.Queued = 0; }
        else mic.Device.ChangeResponse = (_, _) => 0;
        mic.Waiter.ReleaseOne();
        Assert.IsTrue(SpinWait.SpinUntil(() => !mic.Output.HasActiveWorker, LogTimeout));
        rig.Controller.Poll();
        rig.Controller.WaitForReconcileIdle();
        rig.Controller.Poll();
        if (lost)
        {
            Assert.IsTrue(rig.Controller.RewaitDestination(rig.FirstId).Succeeded);
            var next = rig.Ready();
            Assert.AreNotSame(mic.Output, next.Output);
            next.Advance(120);
            rig.Controller.Poll();
        }
        rig.Dispose();
        Assert.AreEqual(lost ? CaptureState.Lost : CaptureState.Failed, rig.Failures.Single().State);
        var rows = rig.Summaries.ToArray();
        Assert.HasCount(lost ? 3 : 2, rows);
        Assert.IsTrue(rows[1].Final);
        Assert.AreEqual(new OverrunCounts(1, 480, 480, 0), rows[1].Counts);
        if (lost)
        {
            Assert.IsFalse(rows[2].Final);
            Assert.AreEqual(new OverrunCounts(1, 120, 120, 0), rows[2].Counts);
        }
    }

    [TestMethod]
    public void Overrun_DisposeFlushesEvenIfStopMonitorHasNotReachedDeadline()
    {
        using var rig = new LogRig();
        var mic = rig.Ready();
        mic.Advance(480);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        mic.Device.BeforeControl = _ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(20)); };
        mic.Waiter.ReleaseOne();
        try
        {
            Assert.IsTrue(entered.Wait(LogTimeout));
            // Keep the monitor's fake clock frozen while Dispose's real five-second wait expires.
            rig.Dispose();
            Assert.IsTrue(mic.Output.HasActiveWorker);
            Assert.IsNull(rig.Controller.GetStopResult(mic.Output));
            Assert.IsTrue(rig.Summaries.Single().Final);
            Assert.AreEqual(480UL, rig.Summaries.Single().Counts.OverrunFrames);
        }
        finally { release.Set(); }
        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Controller.GetStopResult(mic.Output) is not null, LogTimeout));
        Assert.HasCount(1, rig.Summaries);
    }

    [TestMethod]
    public void Overrun_UnconfirmedFlushDoesNotWaitForBlockedStatusOrCollectAgain()
    {
        using var rig = new LogRig();
        var mic = rig.Ready();
        mic.Advance(480);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        mic.Device.BeforeControl = _ => { entered.Set(); release.Wait(LogTimeout); };
        mic.Waiter.ReleaseOne();
        try
        {
            Assert.IsTrue(entered.Wait(LogTimeout));
            rig.Controller.StopAll();
            rig.Clock.AdvanceMs(5_001);
            rig.Controller.CheckMonitorNow();
            Assert.AreEqual(StopResult.Timeout, rig.Controller.GetStopResult(mic.Output));
            Assert.IsTrue(SpinWait.SpinUntil(() => !rig.Summaries.IsEmpty, LogTimeout));
            Assert.IsTrue(mic.Output.HasActiveWorker);
        }
        finally { release.Set(); }
        Assert.IsTrue(SpinWait.SpinUntil(() => !mic.Output.HasActiveWorker, LogTimeout));
        rig.Dispose();
        Assert.IsTrue(rig.Summaries.Single().Final);
        Assert.AreEqual(480UL, rig.Summaries.Single().Counts.OverrunFrames);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Overrun_FullQueueRetriesOnPollButDoesNotWaitAtStop(bool retry)
    {
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var drained = new ManualResetEventSlim();
        var entries = new ConcurrentQueue<OverrunSummaryEvent>();
        using var log = new DiagnosticLog(capacity: 1, write: e =>
        {
            if (e.ErrorCode == 1) { blocked.Set(); release.Wait(LogTimeout); }
            else drained.Set();
        }, writeSummary: entries.Enqueue);
        using var rig = new LogRig(log: log);
        var mic = rig.Ready();
        var failure = new FailureEvent(DateTime.UtcNow, DiagnosticTarget.Ear, CaptureState.Failed,
            FailureStage.Output, 1, AppMode.Sending);
        try
        {
            Assert.IsTrue(log.TryRecord(failure));
            Assert.IsTrue(blocked.Wait(LogTimeout));
            Assert.IsTrue(log.TryRecord(failure with { ErrorCode = 2 }));
            mic.Advance(480);
            rig.Controller.Poll();
            mic.Advance(960);
            if (retry)
            {
                release.Set();
                Assert.IsTrue(drained.Wait(LogTimeout));
                rig.Controller.Poll();
            }
            rig.Controller.StopAll();
            rig.Controller.WaitForReconcileIdle();
            if (!retry) Assert.IsFalse(drained.IsSet);
        }
        finally { release.Set(); }
        rig.Dispose();
        if (!retry) Assert.IsEmpty(entries);
        else
        {
            Assert.IsFalse(entries.Single().Final);
            Assert.AreEqual(new OverrunCounts(2, 1440, 960, 0), entries.Single().Counts);
        }
    }

    [TestMethod]
    public void Overrun_TwoColumnsWriteOnlyFixedFields()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            using (var rig = new LogRig(pair: true, log: new DiagnosticLog(directory)))
            {
                rig.Ready(1).Advance(480);
                rig.Ready(2).Advance(960, 8);
                rig.Controller.Poll();
                rig.Controller.Poll();
            }
            string[] lines = File.ReadAllLines(Path.Combine(directory, "diagnostics.log"));
            CollectionAssert.AreEquivalent(new[]
            {
                "|VirtualMic|Overrun|1|1|480|480|0|Sending|Poll",
                "|VirtualMic|Overrun|2|1|960|960|8|Sending|Poll"
            }, lines.Select(line => line[line.IndexOf('|')..]).ToArray());
            foreach (string line in lines)
                Assert.IsTrue(DateTimeOffset.TryParseExact(line.Split('|')[0], "O",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
