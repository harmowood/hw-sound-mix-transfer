using static HwSoundMix.M3.Acceptance.Tests.RecoveryRig;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class OutputLifecycleTests
{
    private sealed class Worker(OutputWaitReason phase) : LiveOutputBase
    {
        internal readonly ManualResetEventSlim Ready = new();
        protected override StopResult RunAfterRegistered(LiveOutputContext context)
        {
            if (phase == OutputWaitReason.WaitingForCapture) context.SetWaitingForCapture();
            if (phase == OutputWaitReason.None) context.MarkRunningAndSignalStart();
            Ready.Set();
            context.StopWaitHandle.WaitOne();
            return StopResult.Success;
        }
    }

    private sealed class Factory(OutputWaitReason phase) : IOutputFactory
    {
        public Worker Current = null!;
        public IOutputHandle CreateEar(string id) => throw new InvalidOperationException();
        public IOutputHandle CreateVirtualMic(string id) =>
            Current = new Worker(Current == null ? phase : OutputWaitReason.None);
    }

    [TestMethod]
    [DataRow("send", OutputWaitReason.Preparing)]
    [DataRow("send", OutputWaitReason.WaitingForCapture)]
    [DataRow("send", OutputWaitReason.None)]
    [DataRow("all", OutputWaitReason.Preparing)]
    [DataRow("all", OutputWaitReason.WaitingForCapture)]
    [DataRow("all", OutputWaitReason.None)]
    [DataRow("remove", OutputWaitReason.Preparing)]
    [DataRow("remove", OutputWaitReason.WaitingForCapture)]
    [DataRow("remove", OutputWaitReason.None)]
    public async Task Cond12_StalePoll(string stop, OutputWaitReason phase)
    {
        using var rig = new RecoveryRig();
        var factory = new Factory(phase);
        using var ui = new AppController(() => new MixEngine(() => new RecoveryTimer(rig)),
            rig, factory, rig, rig, rig, rig);
        Ok(ui.AddMicrophoneSource(Mic(1)));
        Ok(ui.AddDestination(Virtual(1)));
        ui.StartSend();
        ui.WaitForReconcileIdle();
        var old = factory.Current;
        Await(old.Ready);
        ui.Poll();
        var d = ui.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic);
        Assert.AreEqual(phase, d.WaitReason);
        Assert.AreEqual(phase switch
        {
            OutputWaitReason.Preparing => "開始しています",
            OutputWaitReason.WaitingForCapture => "受け手で仮想マイクを選んでください",
            _ => null
        }, d.StatusText);
        var pause = new Pause();
        pause.Arm();
        ui.OnBeforePollApply = pause.Visit;
        var poll = Run(ui.Poll);
        try
        {
            pause.Wait();
            if (stop == "send") ui.StopSend();
            if (stop == "all") ui.StopAll();
            if (stop == "remove") ui.RemoveDestination(d.Id);
            Until(() => !old.HasActiveWorker);
            ui.WaitForReconcileIdle();
            if (stop == "remove") Assert.AreEqual(DestinationKind.Ear, ui.GetSnapshot().Destinations.Single().Kind);
            else
            {
                var stopped = ui.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic);
                Assert.AreEqual((CaptureState.Stopped, OutputWaitReason.None), (stopped.RuntimeState, stopped.WaitReason));
            }
            if (stop == "remove") Ok(ui.AddDestination(Virtual(1)));
            else if (stop == "send") ui.StartSend();
            if (stop != "all")
            {
                ui.WaitForReconcileIdle();
                Assert.AreNotSame(old, factory.Current);
                Await(factory.Current.Ready);
                ui.Poll();
            }
        }
        finally { pause.Release(); }
        await poll.WaitAsync(Watchdog);
        var after = ui.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic);
        Assert.AreEqual(stop == "all" ? CaptureState.Stopped : CaptureState.Running, after.RuntimeState);
        Assert.AreEqual(OutputWaitReason.None, after.WaitReason);
    }

    [TestMethod]
    [DataRow("before")]
    [DataRow("during")]
    [DataRow("after")]
    public async Task Cond07_SignalLifetime(string stage)
    {
        var parent = new TransferPermit();
        var permit = new TransferPermit(parent);
        var signal = new RegistrationSignal();
        using var worker = new Worker(OutputWaitReason.None);
        worker.AttachRegistration(signal, new OutputStartFlag());
        worker.Start(permit);
        Assert.AreEqual(OutputWaitReason.Preparing, worker.ReadStatus().WaitReason);
        var hold = new Pause();
        Task setter = Task.CompletedTask;
        try
        {
            if (stage != "before")
            {
                Assert.IsTrue(parent.TryActivate() && permit.TryActivate());
                Assert.IsTrue(signal.TryReserveForSignal());
                if (stage == "during") hold.Arm();
                signal.OnBeforeSet = hold.Visit;
                setter = Run(signal.SignalReserved);
                if (stage == "during") hold.Wait();
                else Await(worker.Ready);
            }
            parent.Revoke();
            signal.CloseReservations();
            Assert.AreEqual(StopResult.Success, worker.Stop());
            Assert.AreEqual(stage == "after", worker.Ready.IsSet);
            if (stage == "during") Assert.IsFalse(signal.IsDisposed);
            Assert.IsFalse(permit.TryBegin());
        }
        finally { hold.Release(); }
        await setter.WaitAsync(Watchdog);
        Assert.AreEqual(1, signal.DisposeCount);
    }

    [TestMethod]
    [DataRow("create:v3")]
    [DataRow("start:v3")]
    public void Cond01_10_DetachedIdMustBeReselected(string stage)
    {
        using var rig = new RecoveryRig();
        rig.Table();
        rig.Start();
        var hold = rig.Hold(stage);
        Ok(rig.Ui.AddDestination(Virtual(3)));
        hold.Wait();
        int old = rig.S.Destinations.Last().Id;
        rig.Ui.RemoveDestination(old);
        Ok(rig.Ui.AddDestination(Virtual(3)));
        var added = rig.S.Destinations.Last();
        Assert.AreNotEqual(old, added.Id);
        Assert.AreEqual(CaptureState.Failed, added.RuntimeState);
        Assert.Contains("選び直", added.StatusText!);
        Assert.IsFalse(rig.Ui.ReselectDestination(added.Id, Virtual(3)).Succeeded);
        rig.Ui.OpenReselectDestinationOverlay(added.Id);
        Until(() => !rig.S.Overlay.IsLoading);
        Assert.IsFalse(rig.S.Overlay.Candidates.Single(c => c.DeviceId == "v3").CanSelect);
        rig.Ui.CloseOverlay();
        hold.Release();
        Until(() => rig["v3"].Disposals == 1);
        rig.Idle();
        Assert.AreEqual(1, rig.Creates("v3"));
        Ok(rig.Ui.ReselectDestination(added.Id, Virtual(3)));
        rig.Idle();
        Assert.AreEqual(2, rig.Creates("v3"));
    }
}
