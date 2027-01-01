using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.MicLink;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class OutputIntegrationPr5Tests
{
    private const uint CmdConnect = 0x8A5DA004;
    private const uint CmdStatus = 0x8A5D6008;
    private const uint CmdWrite = 0x8A5DA00C;

    [TestMethod]
    public void DefaultAppControllerAndWindowsFactoriesNeverUsePlaceholdersOrAutoOpenDevices()
    {
        // 1. Default AppController() starts strictly Stopped with no placeholder notice and never opens devices.
        using (var defaultController = new AppController())
        {
            AppSnapshot snap = defaultController.GetSnapshot();
            Assert.AreEqual(AppMode.Stopped, snap.Mode);
            Assert.IsFalse(snap.UsingPlaceholderOutputs);
            Assert.IsNull(snap.PlaceholderNotice);
            Assert.IsEmpty(snap.Sources);
            Assert.AreEqual(DestinationKind.Ear, snap.Destinations.Single().Kind);
        }

        // 2. WindowsOutputFactory always returns real live outputs (IsPlaceholder == false), never placeholders.
        var dosNotFound = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.NotFound, ErrorCode: 2));
        var outputFactory = new WindowsOutputFactory(dosNotFound);

        using IOutputHandle ear = outputFactory.CreateEar("ear-real-1");
        using IOutputHandle earInvalid = outputFactory.CreateEar("");
        using IOutputHandle vmic = outputFactory.CreateVirtualMic(DestinationValidator.VirtualMicDeviceId);
        using IOutputHandle vmicInvalid = outputFactory.CreateVirtualMic("invalid-id");

        Assert.IsInstanceOfType<EarOutput>(ear);
        Assert.IsInstanceOfType<EarOutput>(earInvalid);
        Assert.IsInstanceOfType<VirtualMicOutput>(vmic);
        Assert.IsInstanceOfType<VirtualMicOutput>(vmicInvalid);
        Assert.IsFalse(ear.IsPlaceholder);
        Assert.IsFalse(earInvalid.IsPlaceholder);
        Assert.IsFalse(vmic.IsPlaceholder);
        Assert.IsFalse(vmicInvalid.IsPlaceholder);

        // 3. WindowsDestinationCatalog returns IsPlaceholder == false and throws on failure (no placeholder fallback).
        var dosFound = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        var okCatalog = new WindowsDestinationCatalog(
            () => [new PlaybackEndpointCandidate("{0.0.0.00000000}.{ear-1}", "Headphones")],
            dosFound);

        IReadOnlyList<OutputDeviceInfo> vmics = okCatalog.GetVirtualMics();
        IReadOnlyList<OutputDeviceInfo> ears = okCatalog.GetPlaybackDevices();
        Assert.HasCount(1, vmics);
        Assert.HasCount(1, ears);
        Assert.IsFalse(vmics[0].IsPlaceholder);
        Assert.IsFalse(ears[0].IsPlaceholder);

        var failingCatalog = new WindowsDestinationCatalog(
            () => throw new InvalidOperationException("Simulated playback enumeration error"),
            new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Failed, ErrorCode: 5)));
        Assert.ThrowsExactly<DestinationCatalogException>(() => failingCatalog.GetVirtualMics());
        Assert.ThrowsExactly<InvalidOperationException>(() => failingCatalog.GetPlaybackDevices());
    }

    [TestMethod]
    public void Cond03_FourToneRoutingEndToEnd_ZeroLeakListeningOnlyEarAndMuteSilence()
    {
        // Four orthogonal test frequencies from docs/specs/m2-leak-test.md & docs/specs/m3-output.md Cond 3:
        // Source 1: 500 Hz (Mic)  -> routed to VirtualMic ONLY
        // Source 2: 700 Hz (App1) -> routed to BOTH VirtualMic and Ear
        // Source 3: 1100 Hz (App2)-> routed to Ear ONLY
        // Source 4: 1700 Hz (App3)-> UNSELECTED (muted everywhere) - control tone for zero-leak A/B proof!

        // Run A: Source 4 feeds active 1700 Hz sine wave (0.4f amplitude).
        FourToneRunResult runA = ExecuteFourToneScenario(unselectedToneAmplitude: 0.4f, listenCellOn500Hz: false);

        // Run B: Source 4 feeds exact 0f silence (control run).
        FourToneRunResult runB = ExecuteFourToneScenario(unselectedToneAmplitude: 0.0f, listenCellOn500Hz: false);

        // Run C: Same as Run A, EXCEPT [聴] (Listening) is active on Source 1 (500 Hz) cell!
        FourToneRunResult runC = ExecuteFourToneScenario(unselectedToneAmplitude: 0.4f, listenCellOn500Hz: true);

        const int expectedPreUnmuteFrames = 8 * MixFormat.BlockFrames;  // 3,840 frames
        const int expectedRoutedFrames = 20 * MixFormat.BlockFrames;    // 9,600 frames
        const int expectedPostMuteFrames = 6 * MixFormat.BlockFrames;   // 2,880 frames

        // 1. Before selection (initial mutes): Checking opens Ear ONLY (0 vmic opens) and all expected frames are 0.
        Assert.AreEqual(0, runA.VmicCreateCountDuringChecking, "StartCheck must never open VirtualMic.");
        foreach (FourToneRunResult run in new[] { runA, runB, runC })
        {
            Assert.HasCount(expectedPreUnmuteFrames, run.PreUnmuteEarLeft, "Pre-unmute Ear frame count mismatch.");
            Assert.HasCount(expectedPreUnmuteFrames, run.PreUnmuteVmicPcm, "Pre-unmute VirtualMic frame count mismatch.");
            Assert.IsTrue(run.PreUnmuteEarLeft.All(x => x == 0f), "Ear must output all zeros before unmuting.");
            Assert.IsTrue(run.PreUnmuteVmicPcm.All(x => x == 0), "VirtualMic must output all zeros before unmuting.");
        }

        // 2. Bit-for-bit A/B zero-leak proof: changing unselected 1700 Hz from 0.4f to 0f MUST NOT change a single sample!
        Assert.HasCount(expectedRoutedFrames, runA.RoutedEarLeft, "Routed Ear frame count mismatch.");
        Assert.HasCount(expectedRoutedFrames, runA.RoutedVmicPcm, "Routed VirtualMic frame count mismatch.");
        Assert.HasCount(expectedRoutedFrames, runB.RoutedEarLeft);
        Assert.HasCount(expectedRoutedFrames, runB.RoutedVmicPcm);
        Assert.HasCount(expectedRoutedFrames, runC.RoutedEarLeft);
        Assert.HasCount(expectedRoutedFrames, runC.RoutedVmicPcm);
        CollectionAssert.AreEqual(runB.RoutedEarLeft, runA.RoutedEarLeft,
            "Unselected 1700 Hz tone leaked into Ear float32 output.");
        CollectionAssert.AreEqual(runB.RoutedVmicPcm, runA.RoutedVmicPcm,
            "Unselected 1700 Hz tone leaked into VirtualMic int16 PCM output.");

        // 3. Spectral check: required tones arrive strongly; unselected tones have near-zero energy!
        float[] steadyEar = runA.RoutedEarLeft.Skip(2400).ToArray();
        float[] steadyVmic = runA.RoutedVmicPcm.Skip(2400).Select(s => s / 32768f).ToArray();

        // Ear should contain 700 Hz and 1100 Hz, NOT 500 Hz or 1700 Hz.
        Assert.IsGreaterThan(0.15, ToneAmplitude(steadyEar, 700), "Ear must receive 700 Hz.");
        Assert.IsGreaterThan(0.15, ToneAmplitude(steadyEar, 1100), "Ear must receive 1100 Hz.");
        Assert.IsLessThan(0.002, ToneAmplitude(steadyEar, 500), "Ear must NOT receive muted 500 Hz.");
        Assert.IsLessThan(0.002, ToneAmplitude(steadyEar, 1700), "Ear must NOT receive muted 1700 Hz.");

        // VirtualMic should contain 500 Hz and 700 Hz, NOT 1100 Hz or 1700 Hz.
        Assert.IsGreaterThan(0.15, ToneAmplitude(steadyVmic, 500), "VirtualMic must receive 500 Hz.");
        Assert.IsGreaterThan(0.15, ToneAmplitude(steadyVmic, 700), "VirtualMic must receive 700 Hz.");
        Assert.IsLessThan(0.002, ToneAmplitude(steadyVmic, 1100), "VirtualMic must NOT receive muted 1100 Hz.");
        Assert.IsLessThan(0.002, ToneAmplitude(steadyVmic, 1700), "VirtualMic must NOT receive muted 1700 Hz.");

        // 4. [聴] Listening affects Ear ONLY: VirtualMic PCM is bit-for-bit identical between Run A and Run C!
        CollectionAssert.AreEqual(runA.RoutedVmicPcm, runC.RoutedVmicPcm,
            "[聴] Listening must NOT alter VirtualMic output.");
        float[] listenedEar = runC.RoutedEarLeft.Skip(2400).ToArray();
        Assert.IsGreaterThan(0.15, ToneAmplitude(listenedEar, 500), "[聴] Ear must hear listened 500 Hz.");
        Assert.IsLessThan(0.002, ToneAmplitude(listenedEar, 700), "[聴] Ear must suppress non-listened 700 Hz.");
        Assert.IsLessThan(0.002, ToneAmplitude(listenedEar, 1100), "[聴] Ear must suppress non-listened 1100 Hz.");

        // 5. After muting and passing transition/prebuffer blocks, BOTH Ear and VirtualMic emit exact 0 for all expected frames!
        foreach (FourToneRunResult run in new[] { runA, runB, runC })
        {
            Assert.HasCount(expectedPostMuteFrames, run.PostMuteEarTail, "Post-mute Ear frame count mismatch.");
            Assert.HasCount(expectedPostMuteFrames, run.PostMuteVmicTail, "Post-mute VirtualMic frame count mismatch.");
            Assert.IsTrue(run.PostMuteEarTail.All(x => x == 0f), "Ear must reach exact 0 after mute transition.");
            Assert.IsTrue(run.PostMuteVmicTail.All(x => x == 0), "VirtualMic must reach exact 0 after mute transition.");
        }
    }

    [TestMethod]
    public async Task Cond03_PresetRestoreAndReselectWhileSendingPreserveMuteSafety()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var store = new InMemoryPresetStore();
        var earInfo = new OutputDeviceInfo("ear-real-1", "Headphones", DestinationKind.Ear, IsPlaceholder: false);
        var vmicInfo = new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId,
            DestinationValidator.VirtualMicDisplayName,
            DestinationKind.VirtualMic,
            IsPlaceholder: false);

        var destCatalog = new FakeDestinationCatalog();
        destCatalog.PlaybackDevices.Add(earInfo);
        destCatalog.VirtualMics.Add(vmicInfo);

        var srcCatalog = new FakeSourceCatalog();
        srcCatalog.Microphones.Add(new Microphone("mic-1", "Mic 1"));

        var preset = new PresetData(
            "safe-live",
            AutoReduce: true,
            Sources: [new PresetSourceData("Mic 1", SourceKind.Microphone, false, "MIC-1", null)],
            Destinations:
            [
                new PresetDestinationData("Ear", DestinationKind.Ear, false, "EAR-REAL-1", null),
                new PresetDestinationData("VMic", DestinationKind.VirtualMic, false, "hwsoundmixmic1", null)
            ],
            Cells:
            [
                new PresetCellData(0, 0, 100, Muted: false, Locked: false),
                new PresetCellData(0, 1, 100, Muted: false, Locked: false)
            ]);
        store.WriteJsonAtomic("safe-live", PresetSerializer.Serialize(preset));

        var dosFound = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        int earCreated = 0;
        int vmicCreated = 0;
        var outputFactory = new DelegateOutputFactory(
            createEar: id =>
            {
                Interlocked.Increment(ref earCreated);
                return new EarOutput(id, () => new StepRenderStream(clock, 480), clock);
            },
            createVirtualMic: id =>
            {
                Interlocked.Increment(ref vmicCreated);
                return new VirtualMicOutput(id, dosFound, () => new RecordingMicDevice(), clock, new StepOutputWaiter(clock));
            });

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            outputFactory,
            srcCatalog,
            destCatalog,
            store,
            clock);

        // Preset load adopts unique real IDs (IsPlaceholder=false) and opens ZERO outputs!
        await controller.LoadPresetAsync("safe-live");
        controller.WaitForReconcileIdle();

        Assert.AreEqual(0, earCreated);
        Assert.AreEqual(0, vmicCreated);
        AppSnapshot loaded = controller.GetSnapshot();
        Assert.AreEqual(AppMode.Stopped, loaded.Mode);
        Assert.IsFalse(loaded.UsingPlaceholderOutputs);
        DestinationSnapshot loadedEar = loaded.Destinations.Single(d => d.Kind == DestinationKind.Ear);
        DestinationSnapshot loadedVmic = loaded.Destinations.Single(d => d.Kind == DestinationKind.VirtualMic);
        Assert.AreEqual("ear-real-1", loadedEar.Target.DeviceId);
        Assert.AreEqual(DestinationValidator.VirtualMicDeviceId, loadedVmic.Target.DeviceId);
        Assert.IsFalse(loadedVmic.ColumnMuted);

        // Start sending, then reselect VirtualMic while sending -> reselected column MUST be muted for safety!
        controller.StartSend();
        controller.WaitForReconcileIdle();
        Assert.IsTrue(controller.ReselectDestination(loadedVmic.Id, vmicInfo).Succeeded);
        controller.WaitForReconcileIdle();

        DestinationSnapshot afterReselect = controller.GetSnapshot().Destinations.Single(d => d.Id == loadedVmic.Id);
        Assert.IsTrue(afterReselect.ColumnMuted, "Reselecting a column while sending must mute that column.");

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    private sealed record FourToneRunResult(
        int VmicCreateCountDuringChecking,
        float[] PreUnmuteEarLeft,
        short[] PreUnmuteVmicPcm,
        float[] RoutedEarLeft,
        short[] RoutedVmicPcm,
        float[] PostMuteEarTail,
        short[] PostMuteVmicTail);

    private static FourToneRunResult ExecuteFourToneScenario(float unselectedToneAmplitude, bool listenCellOn500Hz)
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var captureFactory = new FakeCaptureFactory();
        var earStream = new StepRenderStream(clock, bufferFrames: 480);
        var micDevice = new RecordingMicDevice();
        var micWaiter = new StepOutputWaiter(clock);
        var dosFound = new FixedDosQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));

        int vmicCreates = 0;
        var outputFactory = new DelegateOutputFactory(
            createEar: id => new EarOutput(id, () => earStream, clock),
            createVirtualMic: id =>
            {
                Interlocked.Increment(ref vmicCreates);
                return new VirtualMicOutput(id, dosFound, () => micDevice, clock, micWaiter);
            });

        var earInfo = new OutputDeviceInfo("ear-real-1", "Headphones", DestinationKind.Ear, IsPlaceholder: false);
        var vmicInfo = new OutputDeviceInfo(
            DestinationValidator.VirtualMicDeviceId,
            DestinationValidator.VirtualMicDisplayName,
            DestinationKind.VirtualMic,
            IsPlaceholder: false);

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            captureFactory,
            outputFactory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        controller.SetAutoReduce(false);

        int s1 = controller.AddMicrophoneSource(new Microphone("mic-500", "Tone 500")).ExistingId!.Value;
        int s2 = controller.AddAppSource(new PlayingApp(new ProcessKey(2001, 100), "App700.exe")).ExistingId!.Value;
        int s3 = controller.AddAppSource(new PlayingApp(new ProcessKey(2002, 200), "App1100.exe")).ExistingId!.Value;
        int s4 = controller.AddAppSource(new PlayingApp(new ProcessKey(2003, 300), "App1700.exe")).ExistingId!.Value;

        int earDest = controller.AddDestination(earInfo).ExistingId!.Value;
        int vmicDest = controller.AddDestination(vmicInfo).ExistingId!.Value;

        // Phase 1: StartCheck -> Ear opens, VirtualMic MUST NOT open!
        controller.StartCheck();
        controller.WaitForReconcileIdle();
        earStream.WaitForWaitEntryCount(1);
        int vmicDuringCheck = Volatile.Read(ref vmicCreates);

        // Phase 2: StartSend -> VirtualMic opens, transitions to Running (capturing=1 on fake device).
        controller.StartSend();
        controller.WaitForReconcileIdle();
        micWaiter.WaitForWaitEntryCount(1); // Wait after initial 1440-frame prefill -> ready for steady loop!

        FakeCaptureHandle cap1 = captureFactory.LatestFor("mic:mic-500")!;
        FakeCaptureHandle cap2 = captureFactory.LatestFor("app:2001:100")!;
        FakeCaptureHandle cap3 = captureFactory.LatestFor("app:2002:200")!;
        FakeCaptureHandle cap4 = captureFactory.LatestFor("app:2003:300")!;

        long frameCursor = 0;
        var buf1 = new float[MixFormat.BlockFrames];
        var buf2 = new float[MixFormat.BlockFrames];
        var buf3 = new float[MixFormat.BlockFrames];
        var buf4 = new float[MixFormat.BlockFrames];
        int earWaits = 1;
        int micWaits = 1;

        void StepBlocks(int count)
        {
            for (int b = 0; b < count; b++)
            {
                FillSine(buf1, frameCursor, 500.0, 0.35f);
                FillSine(buf2, frameCursor, 700.0, 0.35f);
                FillSine(buf3, frameCursor, 1100.0, 0.35f);
                FillSine(buf4, frameCursor, 1700.0, unselectedToneAmplitude);
                frameCursor += MixFormat.BlockFrames;

                cap1.WriteAudio(buf1);
                cap2.WriteAudio(buf2);
                cap3.WriteAudio(buf3);
                cap4.WriteAudio(buf4);

                timer.StepOneBlock();
                clock.AdvanceMs(10);

                earStream.TriggerRenderEvent();
                earWaits++;
                earStream.WaitForWaitEntryCount(earWaits);

                micDevice.Consume(MixFormat.BlockFrames);
                micWaiter.StepOnce();
                micWaits++;
                micWaiter.WaitForWaitEntryCount(micWaits);
            }
        }

        // Phase 2a: All cells muted -> run 8 blocks -> verify 100% zeros on both outputs.
        earStream.ClearRecorded();
        micDevice.ClearRecorded();
        StepBlocks(8);
        float[] preUnmuteEar = earStream.SnapshotLeft();
        short[] preUnmuteVmic = micDevice.SnapshotPcm();

        // Phase 3: Unmute selected routes:
        //   VirtualMic <- 500 Hz (s1) + 700 Hz (s2)
        //   Ear        <- 700 Hz (s2) + 1100 Hz (s3)
        //   1700 Hz (s4) stays muted everywhere!
        controller.SetCellMute(s1, vmicDest, false);
        controller.SetCellMute(s2, vmicDest, false);
        controller.SetCellMute(s2, earDest, false);
        controller.SetCellMute(s3, earDest, false);
        if (listenCellOn500Hz)
            Assert.IsTrue(controller.ToggleListenCell(s1, vmicDest).Succeeded);
        controller.WaitForReconcileIdle();

        earStream.ClearRecorded();
        micDevice.ClearRecorded();
        StepBlocks(20); // 200 ms = 9,600 frames
        float[] routedEar = earStream.SnapshotLeft();
        short[] routedVmic = micDevice.SnapshotPcm();

        // Phase 4: Mute everything & release [聴], step past fade + queue buffers, verify exact 0 tail!
        if (listenCellOn500Hz)
            Assert.IsTrue(controller.ToggleListenCell(s1, vmicDest).Succeeded);
        controller.SetCellMute(s1, vmicDest, true);
        controller.SetCellMute(s2, vmicDest, true);
        controller.SetCellMute(s2, earDest, true);
        controller.SetCellMute(s3, earDest, true);
        controller.WaitForReconcileIdle();

        StepBlocks(10); // Flush transition + prebuffer frames
        earStream.ClearRecorded();
        micDevice.ClearRecorded();
        StepBlocks(6);
        float[] postMuteEar = earStream.SnapshotLeft();
        short[] postMuteVmic = micDevice.SnapshotPcm();

        controller.StopAll();
        controller.WaitForReconcileIdle();

        return new FourToneRunResult(
            vmicDuringCheck,
            preUnmuteEar,
            preUnmuteVmic,
            routedEar,
            routedVmic,
            postMuteEar,
            postMuteVmic);
    }

    private static void FillSine(float[] dst, long startFrame, double freqHz, float amplitude)
    {
        if (amplitude == 0f)
        {
            Array.Clear(dst);
            return;
        }

        double omega = 2.0 * Math.PI * freqHz / MixFormat.SampleRate;
        for (int i = 0; i < dst.Length; i++)
            dst[i] = amplitude * (float)Math.Sin(omega * (startFrame + i));
    }

    private static double ToneAmplitude(float[] samples, double freqHz)
    {
        double cosSum = 0;
        double sinSum = 0;
        double omega = 2.0 * Math.PI * freqHz / MixFormat.SampleRate;
        for (int i = 0; i < samples.Length; i++)
        {
            double angle = omega * i;
            cosSum += samples[i] * Math.Cos(angle);
            sinSum += samples[i] * Math.Sin(angle);
        }

        return (2.0 / samples.Length) * Math.Sqrt(cosSum * cosSum + sinSum * sinSum);
    }

    private sealed class FixedDosQuery(DosDeviceQueryResult result) : IDosDeviceQuery
    {
        public DosDeviceQueryResult Query(string deviceName) => result;
    }

    private sealed class DelegateOutputFactory(
        Func<string, IOutputHandle> createEar,
        Func<string, IOutputHandle> createVirtualMic) : IOutputFactory
    {
        public IOutputHandle CreateEar(string deviceId) => createEar(deviceId);
        public IOutputHandle CreateVirtualMic(string deviceId) => createVirtualMic(deviceId);
    }

    private sealed class StepRenderStream : IRenderStream
    {
        private readonly FakeClock clock;
        private readonly int bufferFrames;
        private readonly float[] scratch;
        private readonly AutoResetEvent wakeSignal = new(false);
        private readonly WaitHandle[] waitHandles = new WaitHandle[2];
        private readonly object sync = new();
        private readonly List<float> recordedLeft = [];

        private bool started;
        private int waitEntryCount;

        public StepRenderStream(FakeClock clock, int bufferFrames)
        {
            this.clock = clock;
            this.bufferFrames = bufferFrames;
            scratch = new float[bufferFrames * 2];
        }

        public int LastWaitError => 0;

        public void TriggerRenderEvent() => wakeSignal.Set();

        public void ClearRecorded()
        {
            lock (sync)
                recordedLeft.Clear();
        }

        public float[] SnapshotLeft()
        {
            lock (sync)
                return recordedLeft.ToArray();
        }

        public void WaitForWaitEntryCount(int minCount, int timeoutMs = 5_000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (sync)
            {
                while (waitEntryCount < minCount)
                {
                    int rem = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (rem <= 0)
                        throw new TimeoutException($"Timed out waiting for Ear WaitEntryCount={minCount} (current={waitEntryCount}).");
                    Monitor.Wait(sync, rem);
                }
            }
        }

        public RenderOpResult Open(RenderStreamOpenRequest request) => RenderOpResult.Ok;
        public RenderOpResult GetState() => RenderOpResult.Ok;
        public RenderOpResult GetBufferSize(out int frames) { frames = bufferFrames; return RenderOpResult.Ok; }
        public RenderOpResult GetCurrentPadding(out int paddingFrames) { paddingFrames = 0; return RenderOpResult.Ok; }

        public RenderOpResult GetBuffer(int framesRequested, out Span<float> stereoBuffer)
        {
            stereoBuffer = scratch.AsSpan(0, framesRequested * 2);
            return RenderOpResult.Ok;
        }

        public RenderOpResult ReleaseBuffer(int framesWritten, bool silent)
        {
            if (started && framesWritten > 0)
            {
                lock (sync)
                {
                    for (int i = 0; i < framesWritten; i++)
                    {
                        float l = scratch[i * 2];
                        float r = scratch[i * 2 + 1];
                        Assert.AreEqual(l, r, "Stereo L/R must be identical.");
                        recordedLeft.Add(l);
                    }
                }
            }

            return RenderOpResult.Ok;
        }

        public RenderOpResult Start() { started = true; return RenderOpResult.Ok; }
        public RenderOpResult Stop() => RenderOpResult.Ok;
        public RenderOpResult Reset() => RenderOpResult.Ok;
        public RenderReleaseResult ReleaseAll() => RenderReleaseResult.Confirmed;

        public RenderWaitResult Wait(WaitHandle stopSignal, int timeoutMs)
        {
            if (waitHandles[0] is null)
            {
                waitHandles[0] = stopSignal;
                waitHandles[1] = wakeSignal;
            }

            lock (sync)
            {
                waitEntryCount++;
                Monitor.PulseAll(sync);
            }

            int idx = WaitHandle.WaitAny(waitHandles);
            return idx == 0 ? RenderWaitResult.StopRequested : RenderWaitResult.RenderEvent;
        }
    }

    private sealed class StepOutputWaiter(FakeClock clock) : IOutputWaiter
    {
        private readonly AutoResetEvent wake = new(false);
        private readonly object sync = new();
        private readonly WaitHandle[] handles = new WaitHandle[2];
        private int waitEntryCount;

        public void StepOnce() => wake.Set();

        public void WaitForWaitEntryCount(int minCount, int timeoutMs = 5_000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (sync)
            {
                while (waitEntryCount < minCount)
                {
                    int rem = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (rem <= 0)
                        throw new TimeoutException($"Timed out waiting for VirtualMic WaitEntryCount={minCount} (current={waitEntryCount}).");
                    Monitor.Wait(sync, rem);
                }
            }
        }

        public bool Wait(WaitHandle stopHandle, int milliseconds)
        {
            _ = clock;
            if (handles[0] is null)
            {
                handles[0] = stopHandle;
                handles[1] = wake;
            }

            lock (sync)
            {
                waitEntryCount++;
                Monitor.PulseAll(sync);
            }

            int idx = WaitHandle.WaitAny(handles);
            return idx == 0;
        }
    }

    private sealed class RecordingMicDevice : IMicDevice
    {
        private readonly object sync = new();
        private readonly List<short> recordedPcm = [];
        private int queued;
        private ulong consumed;
        private bool initialPrefillDone;

        public void Consume(int frames)
        {
            lock (sync)
            {
                int taken = Math.Min(frames, queued);
                queued -= taken;
                consumed += (ulong)taken;
            }
        }

        public void ClearRecorded()
        {
            lock (sync)
                recordedPcm.Clear();
        }

        public short[] SnapshotPcm()
        {
            lock (sync)
                return recordedPcm.ToArray();
        }

        public int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output)
        {
            lock (sync)
            {
                int accepted = 0;
                if (command == CmdWrite)
                {
                    int count = (int)ReadUInt32LittleEndian(input[4..]);
                    accepted = Math.Min(count, 9_600 - queued);
                    queued += accepted;

                    if (initialPrefillDone)
                    {
                        for (int i = 0; i < accepted; i++)
                            recordedPcm.Add(ReadInt16LittleEndian(input[(12 + i * 2)..]));
                    }
                    else
                    {
                        initialPrefillDone = true;
                    }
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
        }

        public void Dispose() { }
    }
}
