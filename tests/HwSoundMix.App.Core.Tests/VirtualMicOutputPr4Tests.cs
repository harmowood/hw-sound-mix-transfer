using System.ComponentModel;
using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.MicLink;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed partial class VirtualMicOutputPr4Tests
{
    private const uint CmdConnect = 0x8A5DA004;
    private const uint CmdStatus = 0x8A5D6008;
    private const uint CmdWrite = 0x8A5DA00C;

    [TestMethod]
    public void Cond02_WindowsDosDeviceQueryHandlesMissingOldMappingBufferGrowthErrorsAndNonWindows()
    {
        // 1. NotFound (error 2) -> 0 items, no device open.
        var notFound = new WindowsDosDeviceQuery((string _, char[] _, out int err) => { err = 2; return 0; }, () => true);
        DosDeviceQueryResult rNotFound = notFound.Query(DestinationValidator.VirtualMicDeviceId);
        Assert.AreEqual(DosDeviceQueryStatus.NotFound, rNotFound.Status);
        Assert.IsEmpty(DestinationCatalogBuilder.BuildVirtualMics(rNotFound));

        // 2. Old mapping matches, current first mapping does NOT -> mismatch -> catalog failure.
        var oldOnly = new WindowsDosDeviceQuery((string name, char[] buf, out int err) =>
        {
            Assert.AreEqual(DestinationValidator.VirtualMicDeviceId, name);
            string multiSz = @"\Device\Other" + "\0" + DestinationValidator.VirtualMicDosTarget + "\0\0";
            multiSz.AsSpan().CopyTo(buf);
            err = 0;
            return (uint)multiSz.Length;
        }, () => true);
        DosDeviceQueryResult rOld = oldOnly.Query(DestinationValidator.VirtualMicDeviceId);
        Assert.AreEqual(DosDeviceQueryStatus.Found, rOld.Status);
        Assert.AreEqual(@"\Device\Other", rOld.FirstTarget);
        Assert.ThrowsExactly<DestinationCatalogException>(() => DestinationCatalogBuilder.BuildVirtualMics(rOld));

        // 3. Buffer growth on ERROR_INSUFFICIENT_BUFFER (122) succeeds and parses first target only.
        int calls = 0;
        var grows = new WindowsDosDeviceQuery((string _, char[] buf, out int err) =>
        {
            calls++;
            if (calls == 1)
            {
                err = 122;
                return 0;
            }
            string multiSz = DestinationValidator.VirtualMicDosTarget + "\0" + @"\Device\Previous" + "\0\0";
            multiSz.AsSpan().CopyTo(buf);
            err = 0;
            return (uint)multiSz.Length;
        }, () => true);
        DosDeviceQueryResult rGrew = grows.Query(DestinationValidator.VirtualMicDeviceId);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(DosDeviceQueryStatus.Found, rGrew.Status);
        IReadOnlyList<OutputDeviceInfo> items = DestinationCatalogBuilder.BuildVirtualMics(rGrew);
        Assert.HasCount(1, items);
        Assert.AreEqual(DestinationValidator.VirtualMicDeviceId, items[0].Id);
        Assert.AreEqual(DestinationValidator.VirtualMicDisplayName, items[0].Name);
        Assert.AreEqual(DestinationKind.VirtualMic, items[0].Kind);
        Assert.IsFalse(items[0].IsPlaceholder);

        // 4. Query failure (error 5) -> Failed; LiveDestinationCatalog still serves playback devices.
        var failed = new WindowsDosDeviceQuery((string _, char[] _, out int err) => { err = 5; return 0; }, () => true);
        DosDeviceQueryResult rFailed = failed.Query(DestinationValidator.VirtualMicDeviceId);
        Assert.AreEqual(DosDeviceQueryStatus.Failed, rFailed.Status);
        Assert.AreEqual(5, rFailed.ErrorCode);

        var catalog = new LiveDestinationCatalog(
            () => [new PlaybackEndpointCandidate("ear-1", "Headphones")],
            failed);
        Assert.ThrowsExactly<DestinationCatalogException>(() => catalog.GetVirtualMics());
        Assert.HasCount(1, catalog.GetPlaybackDevices());

        // 5. Non-Windows returns NotFound without invoking native query; invalid/NUL names fail without invoking native query.
        int nativeInvoked = 0;
        var nonWin = new WindowsDosDeviceQuery((string _, char[] _, out int err) => { nativeInvoked++; err = 0; return 0; }, () => false);
        Assert.AreEqual(DosDeviceQueryStatus.NotFound, nonWin.Query(DestinationValidator.VirtualMicDeviceId).Status);
        Assert.AreEqual(DosDeviceQueryStatus.Failed, nonWin.Query("").Status);
        Assert.AreEqual(DosDeviceQueryStatus.Failed, nonWin.Query("HwSoundMixMic1\0extra").Status);
        Assert.AreEqual(0, nativeInvoked);
    }

    [TestMethod]
    public void Cond02_OpenRevalidatesKindFixedIdAndCurrentDosTargetWithoutOpeningDevice()
    {
        int openCalls = 0;
        Func<IMicDevice> countingOpen = () => { openCalls++; return new ScriptedMicDevice(); };
        var validDos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));

        // Wrong kind.
        RunToExit(new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, validDos, countingOpen, targetKind: DestinationKind.Ear),
            out CaptureStatus s1, out VirtualMicFailureReason r1);
        Assert.AreEqual(CaptureState.Failed, s1.State);
        Assert.AreEqual(VirtualMicFailureReason.InvalidTarget, r1);

        // Wrong ID / path traversal / embedded NUL.
        foreach (string? badId in new[] { null, "", "other", @"HwSoundMixMic1\sub", "HwSoundMixMic1\0" })
        {
            RunToExit(new VirtualMicOutput(badId, validDos, countingOpen), out CaptureStatus s, out VirtualMicFailureReason r);
            Assert.AreEqual(CaptureState.Failed, s.State);
            Assert.AreEqual(VirtualMicFailureReason.InvalidTarget, r);
        }

        // DOS target missing at open time -> Lost.
        RunToExit(new VirtualMicOutput(
            DestinationValidator.VirtualMicDeviceId,
            new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.NotFound, ErrorCode: 2)),
            countingOpen), out CaptureStatus sMissing, out VirtualMicFailureReason rMissing);
        Assert.AreEqual(CaptureState.Lost, sMissing.State);
        Assert.AreEqual(VirtualMicFailureReason.NoDevice, rMissing);

        // DOS target points to a different device -> Failed.
        RunToExit(new VirtualMicOutput(
            DestinationValidator.VirtualMicDeviceId,
            new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, @"\Device\Other")),
            countingOpen), out CaptureStatus sMismatch, out VirtualMicFailureReason rMismatch);
        Assert.AreEqual(CaptureState.Failed, sMismatch.State);
        Assert.AreEqual(VirtualMicFailureReason.InvalidTarget, rMismatch);

        // DOS query failure -> Failed.
        RunToExit(new VirtualMicOutput(
            DestinationValidator.VirtualMicDeviceId,
            new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Failed, ErrorCode: 5)),
            countingOpen), out CaptureStatus sQueryFail, out VirtualMicFailureReason rQueryFail);
        Assert.AreEqual(CaptureState.Failed, sQueryFail.State);
        Assert.AreEqual(VirtualMicFailureReason.CatalogFailed, rQueryFail);

        Assert.AreEqual(0, openCalls, "Invalid target or failed DOS verification must never open the device.");
    }

    [TestMethod]
    [DataRow(32, CaptureState.Failed, VirtualMicFailureReason.InUse, "仮想マイクは他のアプリが使用中です")]
    [DataRow(5, CaptureState.Failed, VirtualMicFailureReason.AccessDenied, "仮想マイクへのアクセスが拒否されました")]
    [DataRow(50, CaptureState.Failed, VirtualMicFailureReason.UnsupportedFormat, "仮想マイクの形式が対応していません")]
    [DataRow(1306, CaptureState.Failed, VirtualMicFailureReason.VersionMismatch, "仮想マイクのバージョンが対応していません")]
    [DataRow(2, CaptureState.Lost, VirtualMicFailureReason.NoDevice, "仮想マイクが見つかりません")]
    [DataRow(1617, CaptureState.Lost, VirtualMicFailureReason.DeviceRemoved, "仮想マイクが取り外されました")]
    public void Cond02_OpenAndConnectWin32ErrorsDistinguishReasonStateMessageAndKeepEarRunning(
        int win32Error, CaptureState expectedState, VirtualMicFailureReason expectedReason, string expectedMessage)
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        VirtualMicOutput? vmic = null;
        var earRunning = new ManualResetEventSlim(false);

        var factory = new DelegateOutputFactory(
            createVirtualMic: id =>
            {
                vmic = new VirtualMicOutput(id, dos, () => throw new Win32Exception(win32Error), clock, new StepWaiter(clock));
                return vmic;
            },
            createEar: _ => new SimpleEarOutput(clock, earRunning));

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        int vmicId = controller.AddDestination(new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId, DestinationValidator.VirtualMicDisplayName, DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int earId = controller.AddDestination(new OutputDeviceInfo("ear-1", "Ear", DestinationKind.Ear, false)).ExistingId!.Value;

        // Check mode must NEVER open virtual mic.
        controller.StartCheck();
        Assert.IsTrue(earRunning.Wait(TimeSpan.FromSeconds(5)));
        controller.WaitForReconcileIdle();
        Assert.IsNull(vmic);

        // Send mode tries virtual mic -> fails with specific reason while Ear keeps running.
        controller.StartSend();
        Assert.IsTrue(SpinWait.SpinUntil(() => vmic is not null && vmic.Status.State == expectedState, TimeSpan.FromSeconds(5)));
        controller.Poll();
        controller.WaitForReconcileIdle();

        Assert.AreEqual(expectedReason, vmic!.FailureReason);
        Assert.AreEqual(expectedMessage, vmic.FailureMessage);
        StringAssert.Contains(vmic.FailureDetail!, "Open");
        StringAssert.Contains(vmic.FailureDetail!, win32Error.ToString());

        AppSnapshot snap = controller.GetSnapshot();
        DestinationSnapshot vmicSnap = snap.Destinations.Single(d => d.Id == vmicId);
        DestinationSnapshot earSnap = snap.Destinations.Single(d => d.Id == earId);
        Assert.AreEqual(expectedState, vmicSnap.RuntimeState);
        Assert.AreEqual(CaptureState.Running, earSnap.RuntimeState);
        if (expectedState == CaptureState.Failed)
            Assert.AreEqual(expectedMessage, vmicSnap.StatusText);

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    [DataRow(unchecked((int)0x80070020), "仮想マイクは他のアプリが使用中です")]
    [DataRow(unchecked((int)0x80070005), "仮想マイクへのアクセスが拒否されました")]
    [DataRow(unchecked((int)0x80070032), "仮想マイクの形式が対応していません")]
    [DataRow(unchecked((int)0x8007051A), "仮想マイクのバージョンが対応していません")]
    [DataRow(unchecked((int)0x8007000D), "仮想マイクの応答が正しくありません")]
    [DataRow(unchecked((int)0x80004005), "出力できません")]
    public void Cond02_AppControllerDestinationSnapshotDistinguishesVirtualMicFailureTexts(int errorCode, string expectedStatusText)
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var vmicFailed = new ManualResetEventSlim(false);
        var earFailed = new ManualResetEventSlim(false);

        var factory = new DelegateOutputFactory(
            createVirtualMic: _ => new FailingLiveOutput(clock, errorCode, vmicFailed),
            createEar: _ => new FailingLiveOutput(clock, errorCode, earFailed));

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        int vmicId = controller.AddDestination(new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId, DestinationValidator.VirtualMicDisplayName, DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int earId = controller.AddDestination(new OutputDeviceInfo("ear-1", "Ear", DestinationKind.Ear, false)).ExistingId!.Value;

        controller.StartSend();
        Assert.IsTrue(vmicFailed.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(earFailed.Wait(TimeSpan.FromSeconds(5)));
        controller.Poll();
        controller.WaitForReconcileIdle();

        AppSnapshot snap = controller.GetSnapshot();
        DestinationSnapshot vmicSnap = snap.Destinations.Single(d => d.Id == vmicId);
        DestinationSnapshot earSnap = snap.Destinations.Single(d => d.Id == earId);

        Assert.AreEqual(CaptureState.Failed, vmicSnap.RuntimeState);
        Assert.AreEqual(errorCode, vmicSnap.ErrorCode);
        Assert.AreEqual(expectedStatusText, vmicSnap.StatusText);

        Assert.AreEqual(CaptureState.Failed, earSnap.RuntimeState);
        Assert.AreEqual("出力できません", earSnap.StatusText);

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    [DataRow(-1, 55, VirtualMicFailureReason.InvalidResponse)]
    [DataRow(0, 55, VirtualMicFailureReason.InvalidResponse)]
    [DataRow(4, 2, VirtualMicFailureReason.VersionMismatch)]
    [DataRow(8, 2, VirtualMicFailureReason.InvalidResponse)]
    [DataRow(12, 0, VirtualMicFailureReason.InvalidResponse)]
    [DataRow(16, 9601, VirtualMicFailureReason.InvalidResponse)]
    [DataRow(20, 9599, VirtualMicFailureReason.InvalidResponse)]
    [DataRow(24, 4801, VirtualMicFailureReason.InvalidResponse)]
    [DataRow(28, 1, VirtualMicFailureReason.InvalidResponse)]
    public void Cond06_CorruptedMicDeviceReplyFailsAndNeverWritesAgain(int offset, int value, VirtualMicFailureReason expectedReason)
    {
        var clock = new FakeClock();
        var waiter = new StepWaiter(clock);
        var mic = new ScriptedMicDevice { Capturing = true, Generation = 11 };
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd != CmdStatus)
                return 56;
            if (offset < 0)
                return value;
            WriteUInt32LittleEndian(data[offset..], (uint)value);
            if (offset != 8 && offset != 12)
                WriteUInt32LittleEndian(data[8..], 0);
            return 56;
        };

        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter);

        RunToExit(output, out CaptureStatus status, out VirtualMicFailureReason reason);
        Assert.AreEqual(CaptureState.Failed, status.State);
        Assert.AreEqual(expectedReason, reason);
        Assert.AreEqual(1, mic.WriteCount, "Only the initial silence write before the corrupted STATUS may occur.");
        Assert.IsTrue(mic.Closed);
        Assert.AreEqual(
            expectedReason == VirtualMicFailureReason.VersionMismatch
                ? "仮想マイクのバージョンが対応していません"
                : "仮想マイクの応答が正しくありません",
            output.FailureMessage);
    }

    [TestMethod]
    public void Cond06_WaitingForCaptureTransitionsInitialSilenceConversionAndGenerationLoss()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice { Capturing = false, Generation = 0 };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));

        var connected = new ManualResetEventSlim(false);
        var initialSilenceDone = new ManualResetEventSlim(false);
        VirtualMicOutput? vmic = null;

        var factory = new DelegateOutputFactory(
            createVirtualMic: id =>
            {
                vmic = new VirtualMicOutput(id, dos, () => mic, clock, waiter)
                {
                    OnAfterConnect = () => connected.Set(),
                    OnAfterInitialSilence = () => initialSilenceDone.Set()
                };
                return vmic;
            },
            createEar: _ => new SimpleEarOutput(clock));

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        int vmicId = controller.AddDestination(new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId, DestinationValidator.VirtualMicDisplayName, DestinationKind.VirtualMic, false)).ExistingId!.Value;

        controller.StartSend();
        Assert.IsTrue(connected.Wait(TimeSpan.FromSeconds(5)));

        // Wait until output enters WaitingForCapture and pauses in first waiter.Wait.
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));
        controller.Poll();
        DestinationSnapshot waitSnap = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicId);
        Assert.AreEqual(CaptureState.Starting, waitSnap.RuntimeState);
        Assert.AreEqual(OutputWaitReason.WaitingForCapture, waitSnap.WaitReason);
        Assert.AreEqual("受け手で仮想マイクを選んでください", waitSnap.StatusText);
        Assert.AreEqual(0, mic.WriteCount);

        // Waiting > 6 seconds must NOT trigger the 5-second stop deadline!
        for (int i = 0; i < 6; i++)
        {
            waiter.StepAndWaitBlocked(advanceMs: 1_000);
            controller.CheckMonitorNow();
        }
        Assert.AreEqual(AppMode.Sending, controller.GetSnapshot().Mode);
        Assert.AreEqual(0, mic.WriteCount);

        // Capture starts with generation 42 -> transitions to Running, writes 1,440 frames of silence.
        mic.Capturing = true;
        mic.Generation = 42;
        waiter.StepAndWaitBlocked(advanceMs: 10);
        Assert.IsTrue(initialSilenceDone.Wait(TimeSpan.FromSeconds(5)));

        controller.Poll();
        DestinationSnapshot runSnap = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicId);
        Assert.AreEqual(CaptureState.Running, runSnap.RuntimeState);
        Assert.AreEqual(OutputWaitReason.None, runSnap.WaitReason);
        Assert.IsNull(runSnap.StatusText);
        Assert.AreEqual(42u, vmic!.FixedCaptureGeneration);
        Assert.AreEqual(1, mic.WriteCount);
        Assert.HasCount(VirtualMicOutput.DefaultTargetQueuedFrames, mic.Received);
        Assert.IsTrue(mic.Received.All(s => s == 0), "Initial fill must be all silence.");

        // Feed audio including NaN, +/-Infinity, out-of-range values; verify SampleConverter.ToInt16 conversion.
        int qSession = vmic.Queue.Start();
        float[] block = new float[MixFormat.BlockFrames];
        block[0] = float.NaN;
        block[1] = float.PositiveInfinity;
        block[2] = float.NegativeInfinity;
        block[3] = 2.0f;
        block[4] = -2.0f;
        block[5] = 0.5f;
        for (int i = 6; i < block.Length; i++)
            block[i] = (i % 100) / 200f;
        vmic.Queue.Write(qSession, block);
        vmic.Queue.Write(qSession, block); // 960 frames satisfies AudioQueue PrebufferFrames

        mic.Consume(480);
        waiter.StepAndWaitBlocked(advanceMs: 10);

        short[] expectedPcm = new short[MixFormat.BlockFrames];
        SampleConverter.ToInt16(block, expectedPcm);
        short[] actualPcm = mic.Received.Skip(VirtualMicOutput.DefaultTargetQueuedFrames).Take(MixFormat.BlockFrames).ToArray();
        CollectionAssert.AreEqual(expectedPcm, actualPcm);
        Assert.AreEqual((short)0, actualPcm[0]);
        Assert.AreEqual((short)0, actualPcm[1]);
        Assert.AreEqual((short)0, actualPcm[2]);
        Assert.AreEqual(short.MaxValue, actualPcm[3]);
        Assert.AreEqual((short)-32767, actualPcm[4]);

        // Change capture generation during WRITE (accepted=0 race) -> immediately Lost, NEVER switches to generation 43!
        mic.Consume(480);
        mic.BeforeControl = cmd =>
        {
            if (cmd == CmdWrite)
            {
                mic.Generation = 43;
                mic.Queued = 0;
            }
        };
        int writesBeforeChange = mic.WriteCount;
        waiter.ReleaseOne(advanceMs: 10);

        Assert.IsTrue(SpinWait.SpinUntil(() => !vmic.HasActiveWorker, TimeSpan.FromSeconds(5)));
        Assert.AreEqual(CaptureState.Lost, vmic.Status.State);
        Assert.AreEqual(writesBeforeChange + 1, mic.WriteCount, "Must not retry on the new generation.");
        Assert.IsTrue(mic.Closed);
        Assert.IsFalse(mic.SeenWriteGenerations.Contains(43u), "Must never send WRITE with generation 43.");

        controller.Poll();
        controller.WaitForReconcileIdle();
        var ended = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicId);
        Assert.AreEqual(CaptureState.Lost, ended.RuntimeState);
        Assert.AreEqual(unchecked((int)0xA0040001), ended.ErrorCode);
        Assert.IsTrue(ended.ReceiverEnded);
        Assert.IsTrue(ended.CanRewait);
        Assert.AreEqual("受け手の録音が終了しました", ended.StatusText);

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void Cond06_PartialAcceptancePrioritizesFrontRemainderSplitsWhenOverNeedAndTracksDriverCountersSeparately()
    {
        var clock = new FakeClock();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice
        {
            Capturing = false,
            Generation = 0
        };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var initialDone = new ManualResetEventSlim(false);
        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter)
        {
            OnAfterInitialSilence = () => initialDone.Set()
        };

        var root = new TransferPermit();
        root.TryActivate();
        var col = new TransferPermit(root);
        col.TryActivate();

        output.Start(col);
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

        // Pre-first-accept counters accumulate during waiting (CONNECT had 0 counters per spec).
        mic.Silence = 100;
        mic.Overrun = 50;
        mic.Capturing = true;
        mic.Generation = 9;
        waiter.StepAndWaitBlocked(advanceMs: 10);
        Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));

        // Baseline captured at first accepted write -> deltas start at 0!
        Assert.AreEqual(0UL, output.DriverSilenceFrames);
        Assert.AreEqual(0UL, output.DriverOverrunFrames);
        Assert.AreEqual(default(OverrunCounts), output.TakeOverruns());

        // Seed 3 blocks (1,440 sequential samples: 1..1440).
        int session = output.Queue.Start();
        short[] expectedSequence = Enumerable.Range(1, 1_440).Select(i => (short)i).ToArray();
        float[] floatSeq = expectedSequence.Select(s => s / 32_767f).ToArray();
        output.Queue.Write(session, floatSeq);

        // Driver consumes 600, but accepts only 150 of 600 -> 450 remain in pending.
        mic.Consume(600);
        mic.Silence += 123;
        mic.Overrun += 45;
        mic.AcceptLimit = 150;
        waiter.StepAndWaitBlocked(advanceMs: 10);

        // Next cycle: artificially shrink available need to 200 (queued = 1240 -> need = 200 < pending 450) -> MUST split pending!
        mic.Queued = VirtualMicOutput.DefaultTargetQueuedFrames - 200;
        mic.AcceptLimit = 200;
        waiter.StepAndWaitBlocked(advanceMs: 10);

        // Next cycle: driver consumes 480, accept limit large -> remaining 250 of pending sent FIRST, followed by next samples!
        mic.Consume(480);
        mic.AcceptLimit = 4_800;
        waiter.StepAndWaitBlocked(advanceMs: 10);

        // Verify exact sequential delivery with 0 duplicates and 0 gaps!
        short[] deliveredAudio = mic.Received.Skip(VirtualMicOutput.DefaultTargetQueuedFrames).ToArray();
        Assert.IsGreaterThanOrEqualTo(600, deliveredAudio.Length);
        for (int i = 0; i < deliveredAudio.Length && i < expectedSequence.Length; i++)
            Assert.AreEqual(expectedSequence[i], deliveredAudio[i], $"Sequence mismatch at sample {i}.");

        // Verify driver silence & overrun deltas are tracked SEPARATELY from first-accept baseline.
        Assert.AreEqual(123UL, output.DriverSilenceFrames);
        Assert.AreEqual(45UL, output.DriverOverrunFrames);
        Assert.AreEqual(new OverrunCounts(1, 45, 45, 123), output.TakeOverruns());
        Assert.AreEqual(CaptureState.Running, output.Status.State);

        Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(99, false)]
    [DataRow(100, true)]
    public void Cond05_RefillInterruptionAt99MsKeepsCarryAndQueueAt100MsDiscardsAndFlushes(int gapMs, bool expectDiscard)
    {
        var clock = new FakeClock();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice { Capturing = true, Generation = 5 };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var initialDone = new ManualResetEventSlim(false);
        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter)
        {
            OnAfterInitialSilence = () => initialDone.Set()
        };

        var permit = new TransferPermit();
        permit.TryActivate();
        output.Start(permit);
        Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

        // Preload 2 blocks of distinctive marker 1000..1959 (960 frames).
        int session = output.Queue.Start();
        float[] oldData = Enumerable.Range(1_000, 960).Select(i => i / 32_767f).ToArray();
        output.Queue.Write(session, oldData);

        // Consume 240 -> reads 480 (1000..1479), sends 240 (1000..1239), keeps 240 (1240..1479) in carryBuffer!
        // Also 480 (1480..1959) remain in AudioQueue.
        mic.Consume(240);
        waiter.StepAndWaitBlocked(advanceMs: 10);
        Assert.AreEqual((short)1_239, mic.Received[^1]);

        // Now pause for gapMs (99 or 100 ms), consume 480, and step!
        mic.Consume(480);
        waiter.StepAndWaitBlocked(advanceMs: gapMs);

        short[] afterGap = mic.Received.Skip(VirtualMicOutput.DefaultTargetQueuedFrames + 240).ToArray();
        Assert.HasCount(480, afterGap);

        if (!expectDiscard)
        {
            // At 99 ms: carryBuffer (1240..1479) + queued (1480..1719) are preserved in exact order!
            Assert.AreEqual((short)1_240, afterGap[0]);
            Assert.AreEqual((short)1_479, afterGap[239]);
            Assert.AreEqual((short)1_480, afterGap[240]);
            Assert.AreEqual((short)1_719, afterGap[479]);
        }
        else
        {
            // At 100 ms: carryBuffer discarded AND AudioQueue flushed -> all 480 frames are 0 (no stale samples)!
            Assert.IsTrue(afterGap.All(s => s == 0), "100 ms refill gap must discard carry and flush AudioQueue.");
        }

        Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
    }

    [TestMethod]
    [DataRow(99, false)]
    [DataRow(100, true)]
    public void Cond05_PartialAcceptPendingRemainderExpiresAt100MsEvenWithRegularTicks(int totalAgeMs, bool expectDiscard)
    {
        var clock = new FakeClock();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice { Capturing = true, Generation = 6 };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var initialDone = new ManualResetEventSlim(false);
        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter)
        {
            OnAfterInitialSilence = () => initialDone.Set()
        };

        var permit = new TransferPermit();
        permit.TryActivate();
        output.Start(permit);
        Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

        // Seed distinctive non-zero marker (10_000).
        int session = output.Queue.Start();
        float[] marker = Enumerable.Repeat(10_000 / 32_767f, 960).ToArray();
        output.Queue.Write(session, marker);

        // Tick at t=10: consume 480, accept only 100 -> 380 frames of marker stay in pending (created at t=10).
        mic.Consume(480);
        mic.AcceptLimit = 100;
        waiter.StepAndWaitBlocked(advanceMs: 10);

        // Drain the rest of the queue into silence after marker.
        output.Queue.Flush();

        // Advance in small ticks keeping lastRefillTicks fresh via 1-frame partial accepts until pending age = totalAgeMs - 10,
        // then advance final step to reach totalAgeMs!
        int elapsed = 0;
        while (elapsed + 10 < totalAgeMs)
        {
            mic.Consume(10);
            mic.AcceptLimit = 1;
            waiter.StepAndWaitBlocked(advanceMs: 10);
            elapsed += 10;
        }

        int finalStep = totalAgeMs - elapsed;
        int receivedBefore = mic.Received.Count;
        mic.Consume(480);
        mic.AcceptLimit = 4_800;
        waiter.StepAndWaitBlocked(advanceMs: finalStep);

        short[] finalWritten = mic.Received.Skip(receivedBefore).ToArray();
        Assert.IsNotEmpty(finalWritten);
        if (!expectDiscard)
            Assert.AreEqual((short)10_000, finalWritten[0], "Pending remainder at 99 ms must still be sent.");
        else
            Assert.AreEqual((short)0, finalWritten[0], "Pending remainder at 100 ms must be discarded.");

        Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
    }

    [TestMethod]
    [DataRow(0)]      // Exact rate: 0 drops, 0 silence after prebuffer
    [DataRow(200)]    // +200 ppm fast consumer: underruns filled with 0, never replays old audio
    [DataRow(-200)]   // -200 ppm slow consumer: queue trims >4800 to 960, never stalls or replays
    public void Cond05_FifteenMinuteDriftSimulationSteadyAndPlusMinus200Ppm(int ppm)
    {
        const int totalCycles = 90_000; // 15 minutes at 10 ms/cycle
        var clock = new FakeClock();
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));

        int producerSeq = 0;
        long consumedAcc = 0; // ppm-scaled fractional accumulator (unit = 1e-6 frame)

        // Lightweight streaming IMicDevice that validates every frame inline without storing 43M samples in RAM!
        var mic = new StreamingDriftMicDevice(ppm);

        int cycleCount = 0;
        float[] prodBlock = new float[MixFormat.BlockFrames];
        int qSession = 0;
        VirtualMicOutput? outputRef = null;

        var waiter = new CallbackWaiter(clock, () =>
        {
            if (cycleCount >= totalCycles)
                return true; // Stop after 15 simulated minutes!

            cycleCount++;
            clock.AdvanceMs(10);

            // Producer writes 480 frames every 10 ms at nominal 48 kHz.
            for (int i = 0; i < prodBlock.Length; i++)
            {
                producerSeq = (producerSeq % 30_000) + 1;
                prodBlock[i] = producerSeq / 32_767f;
            }
            outputRef!.Queue.Write(qSession, prodBlock);

            // Consumer drains at 480 * (1 + ppm / 1_000_000) frames per 10 ms.
            consumedAcc += 480L * (1_000_000L + ppm);
            int toConsume = (int)(consumedAcc / 1_000_000L);
            consumedAcc %= 1_000_000L;
            mic.Consume(toConsume);
            return false;
        });

        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter);
        outputRef = output;
        qSession = output.Queue.Start();

        var permit = new TransferPermit();
        permit.TryActivate();

        // Pre-seed 960 frames right after initial silence so steady state starts cleanly.
        output.OnAfterInitialSilence = () =>
        {
            for (int b = 0; b < 2; b++)
            {
                for (int i = 0; i < prodBlock.Length; i++)
                {
                    producerSeq = (producerSeq % 30_000) + 1;
                    prodBlock[i] = producerSeq / 32_767f;
                }
                output.Queue.Write(qSession, prodBlock);
            }
        };

        output.Start(permit);
        Assert.IsTrue(SpinWait.SpinUntil(() => !output.HasActiveWorker, TimeSpan.FromSeconds(15)));
        Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
        Assert.AreEqual(totalCycles, cycleCount);
        Assert.AreEqual(CaptureState.Stopped, output.Status.State);
        Assert.IsNull(mic.ReplayError, mic.ReplayError);
        Assert.IsTrue(mic.WarmupDone);
        Assert.IsGreaterThan(40_000_000, mic.NonZeroAfterWarmup);

        if (ppm == 0)
        {
            Assert.AreEqual(0, mic.ZeroAfterWarmup, "Nominal rate must have 0 underruns after prebuffer.");
            Assert.AreEqual(0L, output.QueueDroppedFrames, "Nominal rate must have 0 drops.");
            Assert.AreEqual(0L, output.QueueSilenceFrames, "Nominal rate must have 0 queue silence.");
        }
        else if (ppm > 0)
        {
            Assert.IsGreaterThan(0, mic.ZeroAfterWarmup, "+200 ppm fast consumer must fill underruns with silence.");
            Assert.AreEqual(0L, output.QueueDroppedFrames);
        }
        else
        {
            Assert.IsGreaterThan(0L, output.QueueDroppedFrames, "-200 ppm slow consumer must trim queue overruns.");
            Assert.AreEqual(0, mic.ZeroAfterWarmup);
        }
    }

    [TestMethod]
    public void Cond07_PermitDisciplineBalancesBeginAndEndAcrossDenialExceptionAndNoRetry()
    {
        var clock = new FakeClock();
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));

        // 1. Permit denied right before Write -> 0 Write IOCTLs, 0 End calls, handle closed cleanly.
        {
            var mic = new ScriptedMicDevice { Capturing = true, Generation = 3 };
            var permit = new CountingTransferPermit(allowTransfer: false);
            using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, new StepWaiter(clock));

            output.Start(permit);
            Assert.IsTrue(SpinWait.SpinUntil(() => !output.HasActiveWorker, TimeSpan.FromSeconds(5)));
            Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
            Assert.AreEqual(1, permit.TryBeginCalls);
            Assert.AreEqual(0, permit.AdmittedCalls);
            Assert.AreEqual(0, permit.EndCalls);
            Assert.AreEqual(0, mic.WriteCount);
            Assert.IsTrue(mic.Closed);
        }

        // 2. Write throws Win32Exception (indeterminate acceptance) -> End called once, NEVER retried, handle closed cleanly.
        {
            var mic = new ScriptedMicDevice
            {
                Capturing = true,
                Generation = 3,
                BeforeControl = cmd =>
                {
                    if (cmd == CmdWrite)
                        throw new Win32Exception(1617);
                }
            };
            var permit = new CountingTransferPermit(allowTransfer: true);
            using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, new StepWaiter(clock));

            output.Start(permit);
            Assert.IsTrue(SpinWait.SpinUntil(() => !output.HasActiveWorker, TimeSpan.FromSeconds(5)));
            Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
            Assert.AreEqual(1, permit.AdmittedCalls);
            Assert.AreEqual(1, permit.EndCalls);
            Assert.AreEqual(0, permit.InFlight);
            Assert.AreEqual(1, mic.WriteCount, "Indeterminate write failure must never be retried.");
            Assert.AreEqual(CaptureState.Lost, output.Status.State);
            Assert.IsTrue(mic.Closed);
        }

        // 3. Dispose throws -> Stop returns Failure (unconfirmed close!).
        {
            var mic = new ScriptedMicDevice { Capturing = true, Generation = 3, ThrowOnDispose = new IOException("stuck handle") };
            var waiter = new StepWaiter(clock, pauseEachWait: true);
            var permit = new CountingTransferPermit(allowTransfer: true);
            using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter);

            output.Start(permit);
            Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));
            StopResult stopResult = output.Stop();
            Assert.AreEqual(StopOutcome.Failed, stopResult.Outcome);
            Assert.AreEqual(permit.AdmittedCalls, permit.EndCalls);
        }
    }

    [TestMethod]
    public void Cond08_StartBoundaryExcludesPreCaptureAndWaitingAudioWhileEarStaysUnchanged()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice { Capturing = false, Generation = 0 };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var captures = new FakeCaptureFactory();
        var earRunning = new ManualResetEventSlim(false);
        var vmicInitialDone = new ManualResetEventSlim(false);
        VirtualMicOutput? vmic = null;
        SimpleEarOutput? ear = null;

        var factory = new DelegateOutputFactory(
            createVirtualMic: id =>
            {
                vmic = new VirtualMicOutput(id, dos, () => mic, clock, waiter)
                {
                    OnAfterInitialSilence = () => vmicInitialDone.Set()
                };
                return vmic;
            },
            createEar: _ =>
            {
                ear = new SimpleEarOutput(clock, earRunning);
                return ear;
            });

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            captures,
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        int srcId = controller.AddMicrophoneSource(new Microphone("mic-1", "Mic")).ExistingId!.Value;
        int earId = controller.AddDestination(new OutputDeviceInfo("ear-1", "Ear", DestinationKind.Ear, false)).ExistingId!.Value;
        int vmicId = controller.AddDestination(new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId, DestinationValidator.VirtualMicDisplayName, DestinationKind.VirtualMic, false)).ExistingId!.Value;

        controller.ToggleCellMute(srcId, earId);
        controller.ToggleCellMute(srcId, vmicId);

        // Start checking -> Ear runs, write OLD marker audio (0.25f) into source queue.
        controller.StartCheck();
        Assert.IsTrue(earRunning.Wait(TimeSpan.FromSeconds(5)));
        controller.WaitForReconcileIdle();

        FakeCaptureHandle cap = captures.Created.Single();
        float[] oldAudio = TestHarness.MakeConstant(0.25f);
        cap.WriteAudio(oldAudio);
        cap.WriteAudio(oldAudio);
        cap.WriteAudio(oldAudio);

        // Start sending -> vmic connects and stays in WaitingForCapture while engine runs 2 blocks of oldAudio!
        controller.StartSend();
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));
        controller.WaitForReconcileIdle();

        timer.StepOneBlock();
        timer.StepOneBlock();
        controller.Poll();
        Assert.AreEqual(MeterSnapshot.Empty, controller.GetSnapshot().Destinations.Single(d => d.Id == vmicId).Meter);
        Assert.AreEqual(0, mic.WriteCount);

        // Queue ONE MORE oldAudio block right before capture starts (still sitting in input queue!).
        cap.WriteAudio(oldAudio);

        // Now capture begins -> sets start boundary at current input WritePosition!
        mic.Capturing = true;
        mic.Generation = 77;
        waiter.StepAndWaitBlocked(advanceMs: 10);
        Assert.IsTrue(vmicInitialDone.Wait(TimeSpan.FromSeconds(5)));

        // Step engine over the pre-boundary oldAudio block, then write NEW audio (0.75f) and step past Mixer's 1-block lookahead.
        timer.StepOneBlock();
        float[] newAudio = TestHarness.MakeConstant(0.75f);
        cap.WriteAudio(newAudio);
        cap.WriteAudio(newAudio);
        cap.WriteAudio(newAudio);
        cap.WriteAudio(newAudio);
        timer.StepOneBlock();
        timer.StepOneBlock();
        timer.StepOneBlock();
        timer.StepOneBlock();

        // Advance virtual mic to pull 5 blocks after initial silence (past excluded old block + 1-block lookahead).
        for (int i = 0; i < 5; i++)
        {
            mic.Consume(480);
            waiter.StepAndWaitBlocked(advanceMs: 10);
        }

        short oldPcm = (short)MathF.Round(0.25f * 32_767f, MidpointRounding.AwayFromZero);
        short newPcm = (short)MathF.Round(0.75f * 32_767f, MidpointRounding.AwayFromZero);
        short[] delivered = mic.Received.Skip(VirtualMicOutput.DefaultTargetQueuedFrames).ToArray();

        // ZERO samples of oldAudio (0.25f -> ~8192) may ever reach virtual mic; newAudio (~24575) MUST arrive!
        Assert.IsFalse(delivered.Any(s => Math.Abs(s - oldPcm) <= 200),
            "Pre-capture / waiting-period audio must never leak to VirtualMicOutput.");
        Assert.IsTrue(delivered.Any(s => Math.Abs(s - newPcm) <= 200),
            "Post-boundary new audio must reach VirtualMicOutput.");

        // StopSend closes VirtualMic without draining and keeps Ear running.
        controller.StopSend();
        controller.WaitForReconcileIdle();
        Assert.IsTrue(mic.Closed);
        Assert.AreEqual(CaptureState.Running, ear!.Status.State);

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void Cond09_StallFailsAtExactly1000MsNotAt999MsAndResetsOnConsumptionProgress()
    {
        var clock = new FakeClock();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice { Capturing = true, Generation = 1 };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var initialDone = new ManualResetEventSlim(false);
        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter)
        {
            OnAfterInitialSilence = () => initialDone.Set()
        };

        var permit = new TransferPermit();
        permit.TryActivate();
        output.Start(permit);
        Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

        // Queued = 1440, consumed = 0. Advance 999 ms -> STILL Running!
        waiter.StepAndWaitBlocked(advanceMs: 999);
        Assert.AreEqual(CaptureState.Running, output.Status.State);

        // Consume 1 frame at +1 ms (total 1000 ms, progress occurred!) -> resets stall timer!
        mic.Consume(1);
        waiter.StepAndWaitBlocked(advanceMs: 1);
        Assert.AreEqual(CaptureState.Running, output.Status.State);

        // Advance another 999 ms with NO consumption -> STILL Running!
        waiter.StepAndWaitBlocked(advanceMs: 999);
        Assert.AreEqual(CaptureState.Running, output.Status.State);

        // Advance 1 more ms (1000 ms without progress while queued > 0) -> Failed!
        int writesBeforeStall = mic.WriteCount;
        waiter.ReleaseOne(advanceMs: 1);
        Assert.IsTrue(SpinWait.SpinUntil(() => !output.HasActiveWorker, TimeSpan.FromSeconds(5)));
        Assert.AreEqual(CaptureState.Failed, output.Status.State);
        Assert.AreEqual(VirtualMicFailureReason.Stalled, output.FailureReason);
        Assert.AreEqual(writesBeforeStall, mic.WriteCount, "Must not issue WRITE after stall detection.");
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    public void Cond10_BlockedVirtualMicStopTimesOutAt5000MsNot4999MsAndBlocksReopenUntilExitAndReselect()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var enteredBlockedStatus = new ManualResetEventSlim(false);
        var releaseBlockedStatus = new ManualResetEventSlim(false);
        int openCount = 0;

        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var destCatalog = new FakeDestinationCatalog();
        var vmicInfo = new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId, DestinationValidator.VirtualMicDisplayName, DestinationKind.VirtualMic, false);
        destCatalog.VirtualMics.Add(vmicInfo);

        VirtualMicOutput? firstOutput = null;
        var initialDone = new ManualResetEventSlim(false);

        var factory = new DelegateOutputFactory(
            createVirtualMic: id =>
            {
                int n = Interlocked.Increment(ref openCount);
                if (n == 1)
                {
                    var mic = new ScriptedMicDevice
                    {
                        Capturing = true,
                        Generation = 1,
                        BeforeControl = cmd =>
                        {
                            if (cmd == CmdStatus)
                            {
                                enteredBlockedStatus.Set();
                                releaseBlockedStatus.Wait();
                            }
                        }
                    };
                    firstOutput = new VirtualMicOutput(id, dos, () => mic, clock, waiter)
                    {
                        OnAfterInitialSilence = () => initialDone.Set()
                    };
                    return firstOutput;
                }

                return new VirtualMicOutput(id, dos, () => new ScriptedMicDevice { Capturing = true, Generation = 2 }, clock, new StepWaiter(clock, pauseEachWait: true));
            },
            createEar: _ => new SimpleEarOutput(clock));

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            destCatalog,
            new InMemoryPresetStore(),
            clock);

        int vmicId = controller.AddDestination(vmicInfo).ExistingId!.Value;

        try
        {
            controller.StartSend();
            Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

            // Release into STATUS IOCTL where it blocks indefinitely.
            waiter.ReleaseOne(advanceMs: 10);
            Assert.IsTrue(enteredBlockedStatus.Wait(TimeSpan.FromSeconds(5)));

            controller.StopSend();

            // 4,999 ms -> still pending.
            clock.AdvanceMs(4_999);
            controller.CheckMonitorNow();
            Assert.IsNull(controller.GetStopResult(firstOutput!));

            // 5,000 ms -> Unconfirmed (0x800705B4), Error mode, cannot reselect until worker exits!
            clock.AdvanceMs(1);
            controller.CheckMonitorNow();
            StopResult? res = controller.GetStopResult(firstOutput!);
            Assert.IsNotNull(res);
            Assert.AreEqual(StopOutcome.Unconfirmed, res.Value.Outcome);
            Assert.AreEqual(unchecked((int)0x800705B4), res.Value.ErrorCode);
            Assert.AreEqual(AppMode.Error, controller.GetSnapshot().Mode);

            controller.WaitForReconcileIdle();
            controller.ReturnToStoppedFromError();
            Assert.IsFalse(controller.ReselectDestination(vmicId, vmicInfo).Succeeded);
            Assert.AreEqual(1, Volatile.Read(ref openCount));
        }
        finally
        {
            releaseBlockedStatus.Set();
        }

        // After late exit, ReselectDestination becomes allowed (no auto-reopen before Reselect!).
        Assert.IsTrue(SpinWait.SpinUntil(() => !firstOutput!.HasActiveWorker, TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, Volatile.Read(ref openCount));
        Assert.IsTrue(SpinWait.SpinUntil(() => controller.ReselectDestination(vmicId, vmicInfo).Succeeded, TimeSpan.FromSeconds(5)));

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Cond12_SteadyStateReplenishmentAllocatesZeroBytesAcross1000Blocks(bool overrun)
    {
        var clock = new FakeClock();
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var mic = new ZeroAllocMicDevice();

        long allocBefore = 0;
        long allocAfter = 0;
        int cycles = 0;
        int qSession = 0;
        float[] block = TestHarness.MakeConstant(0.1f);
        VirtualMicOutput? outputRef = null;

        var waiter = new CallbackWaiter(clock, () =>
        {
            if (cycles == 5)
                allocBefore = GC.GetAllocatedBytesForCurrentThread();
            if (cycles == 1_005)
            {
                allocAfter = GC.GetAllocatedBytesForCurrentThread();
                return true;
            }

            cycles++;
            clock.AdvanceMs(10);
            outputRef!.Queue.Write(qSession, block);
            mic.Consume(480);
            if (overrun) mic.Overrun += 480;
            return false;
        });

        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter);
        outputRef = output;
        qSession = output.Queue.Start();
        output.OnAfterInitialSilence = () =>
        {
            output.Queue.Write(qSession, block);
            output.Queue.Write(qSession, block);
        };

        var permit = new TransferPermit();
        permit.TryActivate();
        output.Start(permit);
        Assert.IsTrue(SpinWait.SpinUntil(() => !output.HasActiveWorker, TimeSpan.FromSeconds(10)));
        Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);

        Assert.AreEqual(1_005, cycles);
        Assert.AreEqual(overrun ? 1_005UL : 0UL, output.TakeOverruns().Events);
        Assert.AreEqual(0L, allocAfter - allocBefore, "Steady-state replenishment over 1,000 blocks must allocate 0 bytes.");
    }

    [TestMethod]
    [DataRow(false)] // capturing=0 during STATUS while StopSend cancels
    [DataRow(true)]  // generation changed during STATUS while StopSend cancels
    public void ReviewFix1_StopSendConcurrentWithCaptureLossRecordsLostAndBlocksReconnectUntilReselect(bool generationChanged)
    {
        var failures = new System.Collections.Concurrent.ConcurrentQueue<FailureEvent>();
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var enteredStatus = new ManualResetEventSlim(false);
        var releaseStatus = new ManualResetEventSlim(false);
        var initialDone = new ManualResetEventSlim(false);
        int openCount = 0;

        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var vmicInfo = new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId, DestinationValidator.VirtualMicDisplayName, DestinationKind.VirtualMic, false);

        VirtualMicOutput? firstOutput = null;
        ScriptedMicDevice? firstMic = null;

        var factory = new DelegateOutputFactory(
            createVirtualMic: id =>
            {
                int n = Interlocked.Increment(ref openCount);
                if (n == 1)
                {
                    firstMic = new ScriptedMicDevice
                    {
                        Capturing = true,
                        Generation = 10,
                        BeforeControl = cmd =>
                        {
                            if (cmd == CmdStatus)
                            {
                                enteredStatus.Set();
                                releaseStatus.Wait();
                                if (generationChanged)
                                    firstMic!.Generation = 11;
                                else
                                    firstMic!.Capturing = false;
                                firstMic!.Queued = 0;
                            }
                        }
                    };
                    firstOutput = new VirtualMicOutput(id, dos, () => firstMic, clock, waiter)
                    {
                        OnAfterInitialSilence = () => initialDone.Set()
                    };
                    return firstOutput;
                }

                return new VirtualMicOutput(id, dos, () => new ScriptedMicDevice { Capturing = true, Generation = 20 }, clock, new StepWaiter(clock, pauseEachWait: true));
            },
            createEar: _ => new SimpleEarOutput(clock));

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock, diagnostics: new DiagnosticLog(write: failures.Enqueue));

        int vmicId = controller.AddDestination(vmicInfo).ExistingId!.Value;

        try
        {
            controller.StartSend();
            Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

            // Release into STATUS IOCTL and pause there.
            waiter.ReleaseOne(advanceMs: 10);
            Assert.IsTrue(enteredStatus.Wait(TimeSpan.FromSeconds(5)));

            // Cancel via StopSend() BEFORE STATUS returns capturing=0 / new generation!
            controller.StopSend();
            releaseStatus.Set();

            controller.WaitForReconcileIdle();
            Assert.IsFalse(firstOutput!.HasActiveWorker);
            Assert.IsTrue(firstMic!.Closed);
            Assert.AreEqual(CaptureState.Lost, firstOutput.Status.State);
            Assert.AreEqual(VirtualMicFailureReason.CaptureLost, firstOutput.FailureReason);

            // Even a loss reported only at stop requires an explicit recovery action.
            DestinationSnapshot snap = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicId);
            Assert.AreEqual(CaptureState.Lost, snap.RuntimeState);
            Assert.IsTrue(snap.ReceiverEnded);
            Assert.IsTrue(snap.CanRewait);
            Assert.IsTrue(snap.NeedsReselect);

            controller.StartSend();
            controller.WaitForReconcileIdle();
            Assert.AreEqual(1, Volatile.Read(ref openCount), "Lost virtual mic must not reopen on StartSend without reselect.");

            // Explicit ReselectDestination remains available from the menu.
            Assert.IsTrue(controller.ReselectDestination(vmicId, vmicInfo).Succeeded);
            controller.WaitForReconcileIdle();
            Assert.AreEqual(2, Volatile.Read(ref openCount));
        }
        finally
        {
            releaseStatus.Set();
            controller.StopAll();
            controller.WaitForReconcileIdle();
        }
        controller.Dispose();
        FailureEvent failure = failures.Single();
        Assert.AreEqual(DiagnosticTarget.VirtualMic, failure.Target);
        Assert.AreEqual(CaptureState.Lost, failure.State);
        Assert.AreEqual(VirtualMicFailureReason.CaptureLost, failure.MicReason);
        Assert.AreEqual(VirtualMicOutput.HResultCaptureEnded, failure.ErrorCode);
    }

    [TestMethod]
    public void ReviewFix2_RepeatedPartialAcceptanceDropsOnlyExpiredOldChunkAndKeepsFreshChunk()
    {
        var clock = new FakeClock();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice { Capturing = true, Generation = 15 };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var initialDone = new ManualResetEventSlim(false);
        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter)
        {
            OnAfterInitialSilence = () => initialDone.Set()
        };

        var permit = new TransferPermit();
        permit.TryActivate();
        output.Start(permit);
        Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

        // Seed 2 blocks: Marker A (10_000) then Marker B (20_000), 960 frames total satisfies AudioQueue PrebufferFrames.
        int session = output.Queue.Start();
        const short markerA = 10_000;
        const short markerB = 20_000;
        output.Queue.Write(session, Enumerable.Repeat(markerA / 32_767f, MixFormat.BlockFrames).ToArray());
        output.Queue.Write(session, Enumerable.Repeat(markerB / 32_767f, MixFormat.BlockFrames).ToArray());

        // t = 10 ms: consume 480, accept only 100 -> 380 frames of Marker A (@ 10 ms) remain in pending.
        mic.Consume(480);
        mic.AcceptLimit = 100;
        waiter.StepAndWaitBlocked(advanceMs: 10);

        // t = 100 ms (90 ms later, < 100 ms refill gap): consume 480 -> queued = 1440 - 480 + 100 - 480 = 580 -> need = 860.
        // Sends [380 of A (@ 10 ms), 480 of B (@ 100 ms)]; accept only 100 -> [280 of A (@ 10 ms), 480 of B (@ 100 ms)] remain!
        mic.Consume(480);
        mic.AcceptLimit = 100;
        waiter.StepAndWaitBlocked(advanceMs: 90);

        // Flush queue so any newly read frames would be 0 (making B unmistakable).
        output.Queue.Flush();

        // t = 110 ms: A is 100 ms old (EXPIRED -> dropped!), B is 10 ms old (FRESH -> kept!).
        int receivedBefore = mic.Received.Count;
        mic.Queued = VirtualMicOutput.DefaultTargetQueuedFrames - MixFormat.BlockFrames;
        mic.AcceptLimit = 4_800;
        waiter.StepAndWaitBlocked(advanceMs: 10);

        short[] deliveredAt110 = mic.Received.Skip(receivedBefore).ToArray();
        Assert.HasCount(MixFormat.BlockFrames, deliveredAt110);
        Assert.IsTrue(deliveredAt110.All(s => s == markerB),
            "At 110 ms, expired Marker A (100 ms old) must be dropped while fresh Marker B (10 ms old) is delivered intact.");

        Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
    }

    [TestMethod]
    [DataRow(99, false)]  // carry-derived chunk is 99 ms old -> still delivered
    [DataRow(100, true)]  // carry-derived chunk is 100 ms old -> dropped, fresh chunk delivered
    public void ReviewFix2_CarryMovedToPendingPreservesOriginalCreationTimeAndExpiresAt100Ms(int carryAgeMs, bool expectCarryDropped)
    {
        var clock = new FakeClock();
        var waiter = new StepWaiter(clock, pauseEachWait: true);
        var mic = new ScriptedMicDevice { Capturing = true, Generation = 16 };
        var dos = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var initialDone = new ManualResetEventSlim(false);
        using var output = new VirtualMicOutput(DestinationValidator.VirtualMicDeviceId, dos, () => mic, clock, waiter)
        {
            OnAfterInitialSilence = () => initialDone.Set()
        };

        var permit = new TransferPermit();
        permit.TryActivate();
        output.Start(permit);
        Assert.IsTrue(initialDone.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(waiter.WaitUntilBlocked(1, TimeSpan.FromSeconds(5)));

        // Seed 2 blocks: Marker A (10_000) then Marker B (20_000).
        int session = output.Queue.Start();
        const short markerA = 10_000;
        const short markerB = 20_000;
        output.Queue.Write(session, Enumerable.Repeat(markerA / 32_767f, MixFormat.BlockFrames).ToArray());
        output.Queue.Write(session, Enumerable.Repeat(markerB / 32_767f, MixFormat.BlockFrames).ToArray());

        // t = 10 ms: consume 240 -> reads 480 of A, sends 240, leaves 240 of A in carry (@ 10 ms).
        mic.Consume(240);
        mic.AcceptLimit = 4_800;
        waiter.StepAndWaitBlocked(advanceMs: 10);

        // t = 80 ms (+70 ms): consume 720 -> moves 240 of A (@ 10 ms) from carry + reads 480 of B (@ 80 ms) into pending.
        // Driver accepts 100 -> [140 of A (@ 10 ms), 480 of B (@ 80 ms)] remain in pending!
        mic.Consume(720);
        mic.AcceptLimit = 100;
        waiter.StepAndWaitBlocked(advanceMs: 70);

        output.Queue.Flush();

        // Advance from t = 80 ms to t = 10 + carryAgeMs (i.e. +29 ms for 99 ms, +30 ms for 100 ms).
        int deltaMs = (10 + carryAgeMs) - 80;
        int receivedBefore = mic.Received.Count;
        mic.Queued = VirtualMicOutput.DefaultTargetQueuedFrames - 620;
        mic.AcceptLimit = 4_800;
        waiter.StepAndWaitBlocked(advanceMs: deltaMs);

        short[] delivered = mic.Received.Skip(receivedBefore).ToArray();
        Assert.HasCount(620, delivered);

        if (!expectCarryDropped)
        {
            // At 99 ms: 140 of A (@ 10 ms) followed by 480 of B (@ 80 ms).
            Assert.IsTrue(delivered.Take(140).All(s => s == markerA), "Carry-derived chunk at 99 ms must still be sent.");
            Assert.IsTrue(delivered.Skip(140).Take(480).All(s => s == markerB), "Fresh chunk must follow carry-derived chunk.");
        }
        else
        {
            // At 100 ms: 140 of A (@ 10 ms) DROPPED, so 480 of B (@ 80 ms) sent first (followed by 140 silence from flushed queue).
            Assert.IsFalse(delivered.Contains(markerA), "Carry-derived chunk at 100 ms must be discarded.");
            Assert.IsTrue(delivered.Take(480).All(s => s == markerB), "Fresh chunk B (30 ms old) must be sent intact.");
            Assert.IsTrue(delivered.Skip(480).All(s => s == 0));
        }

        Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
    }

    private sealed class PairQuery(DosDeviceQueryResult first, DosDeviceQueryResult second) : IDosDeviceQuery
    {
        public List<string> Calls { get; } = [];

        public DosDeviceQueryResult Query(string name)
        {
            Calls.Add(name);
            return name switch
            {
                "HwSoundMixMic1" => first,
                "HwSoundMixMic2" => second,
                _ => throw new AssertFailedException(name)
            };
        }
    }

    private static readonly DosDeviceQueryResult One = new(DosDeviceQueryStatus.Found, @"\Device\HwSoundMixMic1");
    private static readonly DosDeviceQueryResult Two = new(DosDeviceQueryStatus.Found, @"\Device\HwSoundMixMic2");
    private static readonly DosDeviceQueryResult Failed = new(DosDeviceQueryStatus.Failed, ErrorCode: 5);

    [TestMethod]
    public void InvalidOrUnavailableTargetNeverCreatesClientOrTriesPeer()
    {
        int clients = 0;
        foreach (var (id, target, reason) in new[]
        {
            ("unknown", Two, VirtualMicFailureReason.InvalidTarget),
            ("HwSoundMixMic2", One, VirtualMicFailureReason.InvalidTarget),
            ("HwSoundMixMic2", Failed, VirtualMicFailureReason.CatalogFailed),
            ("HwSoundMixMic2", default, VirtualMicFailureReason.NoDevice)
        })
        {
            var query = new PairQuery(One, target);
            var output = VirtualMicOutput.WithClient(id, query, _ =>
            {
                clients++;
                throw new AssertFailedException();
            });
            RunToExit(output, out var status, out var actual);
            Assert.AreEqual(reason, actual);
            Assert.AreEqual(reason == VirtualMicFailureReason.NoDevice ? CaptureState.Lost : CaptureState.Failed, status.State);
            CollectionAssert.AreEqual(id == "unknown" ? Array.Empty<string>() : new[] { id }, query.Calls);
        }
        Assert.AreEqual(0, clients);
    }

    [TestMethod]
    public void CatalogChecksBothMappingsIndependently()
    {
        foreach (var first in new[] { default, One, Two, Failed })
        foreach (var second in new[] { default, One, Two, Failed })
        {
            var query = new PairQuery(first, second);
            var catalog = new LiveDestinationCatalog(() => [], query);
            var expected = new List<string>();
            if (first == One) expected.Add("HwSoundMixMic1/HW Mix Mic 1");
            if (second == Two) expected.Add("HwSoundMixMic2/HW Mix Mic 2");
            if (expected.Count == 0 && (first != default || second != default))
                Assert.ThrowsExactly<DestinationCatalogException>(() => catalog.GetVirtualMics());
            else
                CollectionAssert.AreEqual(expected, catalog.GetVirtualMics().Select(x => $"{x.Id}/{x.Name}").ToArray());
            CollectionAssert.AreEqual(new[] { "HwSoundMixMic1", "HwSoundMixMic2" }, query.Calls);
        }
    }

    [TestMethod]
    [DataRow("failed")]
    [DataRow("lost")]
    [DataRow("stop")]
    [DataRow("blocked")]
    public void IndependentMicColumnsKeepAudioAndPermission(string action)
    {
        var clock = new FakeClock();
        var first = new ScriptedMicDevice();
        var second = new ScriptedMicDevice();
        var wait1 = new StepWaiter(clock, true);
        var wait2 = new StepWaiter(clock, true);
        var root = new TransferPermit();
        var permit1 = new TransferPermit(root);
        var permit2 = new TransferPermit(root);
        Assert.IsTrue(root.TryActivate() && permit1.TryActivate() && permit2.TryActivate());
        var query1 = new PairQuery(One, Two);
        var query2 = new PairQuery(One, Two);
        IMicLinkClient Create(MicPort port) => new MicLinkClient(port, port == MicPort.Mic1 ? first : second);
        using var a = VirtualMicOutput.WithClient("HwSoundMixMic1", query1, Create, clock, wait1);
        using var b = VirtualMicOutput.WithClient("hwsoundmixmic2", query2, Create, clock, wait2);
        var timeout = TimeSpan.FromSeconds(5);
        a.Start(permit1);
        b.Start(permit2);
        Assert.IsTrue(wait1.WaitUntilBlocked(1, timeout) && wait2.WaitUntilBlocked(1, timeout));
        CollectionAssert.AreEqual(new[] { "HwSoundMixMic1" }, query1.Calls);
        CollectionAssert.AreEqual(new[] { "HwSoundMixMic2" }, query2.Calls);
        int sa = a.Queue.Start(), sb = b.Queue.Start();
        static void Pump(VirtualMicOutput output, int session, ScriptedMicDevice mic, StepWaiter waiter, short value)
        {
            int before = mic.Received.Count;
            output.Queue.Write(session, Enumerable.Repeat(value / 32767f, 960).ToArray());
            mic.Consume(960);
            waiter.StepAndWaitBlocked();
            CollectionAssert.AreEqual(Enumerable.Repeat(value, 960).ToArray(), mic.Received.Skip(before).ToArray());
        }
        Pump(a, sa, first, wait1, 2000);
        Pump(b, sb, second, wait2, -3000);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        try
        {
            if (action == "stop")
            {
                permit1.Revoke();
                Assert.AreEqual(StopOutcome.Succeeded, a.Stop().Outcome);
            }
            else
            {
                first.BeforeControl = _ =>
                {
                    if (action != "blocked") throw new Win32Exception(action == "lost" ? 1617 : 5);
                    entered.Set();
                    resume.Wait(timeout);
                };
                wait1.ReleaseOne();
                if (action == "blocked")
                    Assert.IsTrue(entered.Wait(timeout));
                else
                {
                    Assert.IsTrue(SpinWait.SpinUntil(() => !a.HasActiveWorker, timeout));
                    Assert.AreEqual(action == "lost" ? CaptureState.Lost : CaptureState.Failed, a.Status.State);
                }
            }
            Pump(b, sb, second, wait2, -4000);
            Assert.IsTrue(permit2.IsEnabled());
            Assert.AreEqual(CaptureState.Running, b.Status.State);
            Assert.IsFalse(second.Closed);
        }
        finally
        {
            resume.Set();
            a.Stop();
            b.Stop();
        }
    }

    [TestMethod]
    public async Task PresetKeepsFirstIdAndLeavesMissingSecondUnassigned()
    {
        var store = new InMemoryPresetStore();
        var preset = new PresetData("pair", true, [],
            [new PresetDestinationData("Old", DestinationKind.VirtualMic, false, "HwSoundMixMic1", null),
             new PresetDestinationData("Second", DestinationKind.VirtualMic, false, "HwSoundMixMic2", null)], []);
        store.WriteJsonAtomic("pair", PresetSerializer.Serialize(preset));
        using var controller = new AppController(() => new MixEngine(() => new FakeEngineTimer()),
            new FakeCaptureFactory(), new FakeOutputFactory(), new FakeSourceCatalog(),
            new LiveDestinationCatalog(() => [], new PairQuery(One, default)), store, new FakeClock());
        await controller.LoadPresetAsync("pair");
        var columns = controller.GetSnapshot().Destinations;
        Assert.AreEqual(3, columns.Count);
        Assert.AreEqual(DestinationKind.Ear, columns[0].Kind);
        Assert.IsFalse(columns[0].Target.IsAssigned);
        Assert.AreEqual("HwSoundMixMic1", columns[1].Target.DeviceId);
        Assert.IsFalse(columns[2].Target.IsAssigned);
    }

    private static void RunToExit(VirtualMicOutput output, out CaptureStatus status, out VirtualMicFailureReason reason)
    {
        using (output)
        {
            var permit = new TransferPermit();
            permit.TryActivate();
            output.Start(permit);
            Assert.IsTrue(SpinWait.SpinUntil(() => !output.HasActiveWorker, TimeSpan.FromSeconds(5)));
            Assert.AreEqual(StopOutcome.Succeeded, output.Stop().Outcome);
            status = output.Status;
            reason = output.FailureReason;
        }
    }

    private sealed class FixedDosQuery(DosDeviceQueryResult result) : IDosDeviceQuery
    {
        public DosDeviceQueryResult Query(string deviceName) => result;
    }

    private sealed class StepWaiter(FakeClock clock, bool pauseEachWait = false) : IOutputWaiter
    {
        private readonly object gate = new();
        private long blockedCount;
        private long releasedCount;
        private int nextAdvanceMs = 10;

        public bool WaitUntilBlocked(long expectedCount, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            lock (gate)
            {
                while (blockedCount < expectedCount)
                {
                    int rem = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (rem <= 0)
                        return false;
                    Monitor.Wait(gate, rem);
                }
                return true;
            }
        }

        public void ReleaseOne(int advanceMs = 10)
        {
            lock (gate)
            {
                nextAdvanceMs = advanceMs;
                releasedCount++;
                Monitor.PulseAll(gate);
            }
        }

        public void StepAndWaitBlocked(int advanceMs = 10)
        {
            long target;
            lock (gate)
            {
                target = blockedCount + 1;
                nextAdvanceMs = advanceMs;
                releasedCount++;
                Monitor.PulseAll(gate);
            }

            Assert.IsTrue(WaitUntilBlocked(target, TimeSpan.FromSeconds(5)),
                $"Timed out waiting for StepWaiter block #{target}.");
        }

        public bool Wait(WaitHandle stopHandle, int milliseconds)
        {
            if (stopHandle.WaitOne(0))
                return true;

            if (!pauseEachWait)
            {
                clock.AdvanceMs(milliseconds);
                return stopHandle.WaitOne(0);
            }

            int advance;
            lock (gate)
            {
                long mySeq = ++blockedCount;
                Monitor.PulseAll(gate);
                while (releasedCount < mySeq)
                {
                    if (stopHandle.WaitOne(0))
                        return true;
                    Monitor.Wait(gate, 5);
                }
                advance = nextAdvanceMs;
            }

            clock.AdvanceMs(advance);
            return stopHandle.WaitOne(0);
        }
    }

    private sealed class CallbackWaiter(FakeClock clock, Func<bool> onWait) : IOutputWaiter
    {
        public bool Wait(WaitHandle stopHandle, int milliseconds)
        {
            _ = clock;
            if (stopHandle.WaitOne(0))
                return true;
            return onWait();
        }
    }

    private sealed class ScriptedMicDevice : IMicDevice
    {
        public bool Capturing = true;
        public uint Generation = 1;
        public int Queued;
        public ulong Consumed;
        public ulong Silence;
        public ulong Overrun;
        public int AcceptLimit = 4_800;
        public bool Closed { get; private set; }
        public int WriteCount { get; private set; }
        public List<short> Received { get; } = [];
        public List<uint> SeenWriteGenerations { get; } = [];
        public Action<uint>? BeforeControl;
        public Func<uint, Span<byte>, int>? ChangeResponse;
        public Exception? ThrowOnDispose;

        public void Consume(int frames)
        {
            int taken = Math.Min(frames, Queued);
            Queued -= taken;
            Consumed += (ulong)taken;
        }

        public int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output)
        {
            Assert.IsFalse(Closed);
            if (command == CmdWrite)
                WriteCount++;
            BeforeControl?.Invoke(command);

            int accepted = 0;
            if (command == CmdWrite)
            {
                int count = checked((int)ReadUInt32LittleEndian(input[4..]));
                uint gen = ReadUInt32LittleEndian(input[8..]);
                SeenWriteGenerations.Add(gen);
                if (Capturing && gen == Generation)
                {
                    int space = 9_600 - Queued;
                    accepted = Math.Min(Math.Min(count, AcceptLimit), space);
                    for (int i = 0; i < accepted; i++)
                        Received.Add(ReadInt16LittleEndian(input[(12 + i * 2)..]));
                    Queued += accepted;
                }
            }

            WriteUInt32LittleEndian(output, 56);
            WriteUInt32LittleEndian(output[4..], 1);
            WriteUInt32LittleEndian(output[8..], Capturing ? 1u : 0u);
            WriteUInt32LittleEndian(output[12..], Generation);
            WriteUInt32LittleEndian(output[16..], (uint)Queued);
            WriteUInt32LittleEndian(output[20..], 9_600);
            WriteUInt32LittleEndian(output[24..], (uint)accepted);
            WriteUInt32LittleEndian(output[28..], 0);
            WriteUInt64LittleEndian(output[32..], Consumed);
            WriteUInt64LittleEndian(output[40..], Silence);
            WriteUInt64LittleEndian(output[48..], Overrun);

            return ChangeResponse is null ? 56 : ChangeResponse(command, output);
        }

        public void Dispose()
        {
            Closed = true;
            if (ThrowOnDispose is not null)
                throw ThrowOnDispose;
        }
    }

    private sealed class StreamingDriftMicDevice(int ppm) : IMicDevice
    {
        private int queued;
        private ulong consumed;
        private int lastSeenNonZeroSeq;

        public bool WarmupDone { get; private set; }
        public int ZeroAfterWarmup { get; private set; }
        public int NonZeroAfterWarmup { get; private set; }
        public string? ReplayError { get; private set; }

        public void Consume(int frames)
        {
            int taken = Math.Min(frames, queued);
            queued -= taken;
            consumed += (ulong)taken;
        }

        public int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output)
        {
            int accepted = 0;
            if (command == CmdWrite)
            {
                int count = (int)ReadUInt32LittleEndian(input[4..]);
                accepted = Math.Min(count, 9_600 - queued);
                for (int i = 0; i < accepted; i++)
                {
                    short sample = ReadInt16LittleEndian(input[(12 + i * 2)..]);
                    if (!WarmupDone)
                    {
                        if (sample != 0)
                        {
                            WarmupDone = true;
                            lastSeenNonZeroSeq = sample;
                            NonZeroAfterWarmup++;
                        }
                    }
                    else if (sample == 0)
                    {
                        ZeroAfterWarmup++;
                    }
                    else
                    {
                        int delta = sample - lastSeenNonZeroSeq;
                        if (delta < -15_000)
                            delta += 30_000;
                        if (delta <= 0 && ReplayError is null)
                            ReplayError = $"Sample replayed or went backwards! prev={lastSeenNonZeroSeq}, cur={sample}, ppm={ppm}";
                        lastSeenNonZeroSeq = sample;
                        NonZeroAfterWarmup++;
                    }
                }
                queued += accepted;
            }

            WriteUInt32LittleEndian(output, 56);
            WriteUInt32LittleEndian(output[4..], 1);
            WriteUInt32LittleEndian(output[8..], 1);
            WriteUInt32LittleEndian(output[12..], 1);
            WriteUInt32LittleEndian(output[16..], (uint)queued);
            WriteUInt32LittleEndian(output[20..], 9_600);
            WriteUInt32LittleEndian(output[24..], (uint)accepted);
            WriteUInt32LittleEndian(output[28..], 0);
            WriteUInt64LittleEndian(output[32..], consumed);
            WriteUInt64LittleEndian(output[40..], 0);
            WriteUInt64LittleEndian(output[48..], 0);
            return 56;
        }

        public void Dispose() { }
    }

    private sealed class ZeroAllocMicDevice : IMicDevice
    {
        private int queued;
        private ulong consumed;
        public ulong Overrun;

        public void Consume(int frames)
        {
            int taken = Math.Min(frames, queued);
            queued -= taken;
            consumed += (ulong)taken;
        }

        public int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output)
        {
            int accepted = 0;
            if (command == CmdWrite)
            {
                int count = (int)ReadUInt32LittleEndian(input[4..]);
                accepted = Math.Min(count, 9_600 - queued);
                queued += accepted;
            }

            WriteUInt32LittleEndian(output, 56);
            WriteUInt32LittleEndian(output[4..], 1);
            WriteUInt32LittleEndian(output[8..], 1);
            WriteUInt32LittleEndian(output[12..], 1);
            WriteUInt32LittleEndian(output[16..], (uint)queued);
            WriteUInt32LittleEndian(output[20..], 9_600);
            WriteUInt32LittleEndian(output[24..], (uint)accepted);
            WriteUInt32LittleEndian(output[28..], 0);
            WriteUInt64LittleEndian(output[32..], consumed);
            WriteUInt64LittleEndian(output[40..], 0);
            WriteUInt64LittleEndian(output[48..], Overrun);
            return 56;
        }

        public void Dispose() { }
    }

    private sealed class CountingTransferPermit(bool allowTransfer) : ILiveTransferPermit
    {
        public int TryBeginCalls { get; private set; }
        public int AdmittedCalls { get; private set; }
        public int EndCalls { get; private set; }
        public int InFlight => AdmittedCalls - EndCalls;

        public bool IsRevoked() => false;
        public bool IsEnabled() => true;

        public bool TryBegin()
        {
            TryBeginCalls++;
            if (!allowTransfer)
                return false;
            AdmittedCalls++;
            return true;
        }

        public void End() => EndCalls++;
    }

    private sealed class DelegateOutputFactory(
        Func<string, IOutputHandle> createVirtualMic,
        Func<string, IOutputHandle> createEar) : IOutputFactory
    {
        public IOutputHandle CreateVirtualMic(string deviceId) => createVirtualMic(deviceId);
        public IOutputHandle CreateEar(string deviceId) => createEar(deviceId);
    }

    private sealed class SimpleEarOutput(IClock clock, ManualResetEventSlim? onRunning = null)
        : LiveOutputBase(clock, "TestEar")
    {
        protected override StopResult RunAfterRegistered(LiveOutputContext context)
        {
            context.MarkRunningAndSignalStart();
            onRunning?.Set();
            context.StopWaitHandle.WaitOne();
            return StopResult.Success;
        }
    }

    private sealed class FailingLiveOutput(IClock clock, int errorCode, ManualResetEventSlim onFailed)
        : LiveOutputBase(clock, "TestFailOutput")
    {
        protected override StopResult RunAfterRegistered(LiveOutputContext context)
        {
            context.MarkFailed(errorCode);
            onFailed.Set();
            return StopResult.Success;
        }
    }
}
