using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Capture.Tests;

[TestClass]
public sealed class AudioCaptureTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void C01_CreatedWithoutStartOpensNothingAndQueueIsSilent()
    {
        int factoryCalls = 0;
        using var capture = new AudioCapture(() =>
        {
            Interlocked.Increment(ref factoryCalls);
            return new FakeCaptureStream();
        });

        Assert.AreEqual(0, factoryCalls);
        Assert.AreEqual(new CaptureStatus(CaptureState.Stopped, 0, 0, 0), capture.Status);

        var block = new float[Block];
        Array.Fill(block, 1f);
        capture.Queue.Read(block);
        AssertAllZero(block);
    }

    [TestMethod]
    public void C02_MixedPacketSizesAndSilentFlagPreserveOrderAndZeroOutSilentRegions()
    {
        var stream = new FakeCaptureStream();
        var done = new ManualResetEventSlim(false);
        int released = 0;
        stream.OnPacketAfterRelease = () =>
        {
            if (Interlocked.Increment(ref released) == 5)
                done.Set();
        };

        var expected = new List<float>();

        void AddNormal(int frames, int startSeq)
        {
            byte[] bytes = FakeCaptureStream.CreateStereoFloatBytes(frames, i =>
            {
                float l = (startSeq + i) * 0.0001f;
                float r = (startSeq + i) * 0.0003f;
                expected.Add(l * 0.5f + r * 0.5f);
                return (l, r);
            });
            stream.EnqueuePacket(new FakePacket(bytes, frames, Silent: false, Discontinuity: false));
        }

        void AddSilentWithGarbage(int frames)
        {
            byte[] garbage = FakeCaptureStream.CreateConstantStereoBytes(frames, 0.99f);
            for (int i = 0; i < frames; i++)
                expected.Add(0f);
            stream.EnqueuePacket(new FakePacket(garbage, frames, Silent: true, Discontinuity: false));
        }

        // 480 + 441 + silent(120) + 1 + 1500 = 2542 frames
        AddNormal(480, 1);
        AddNormal(441, 481);
        AddSilentWithGarbage(120);
        AddNormal(1, 922);
        AddNormal(1_500, 923);

        using var capture = new AudioCapture(() => stream);
        capture.Start();
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(5)));

        WaitUntil(() => capture.Status.CapturedFrames == expected.Count);
        Assert.AreEqual(expected.Count, capture.Status.CapturedFrames);

        var actual = new List<float>();
        var block = new float[Block];
        int fullBlocks = expected.Count / Block;
        for (int b = 0; b < fullBlocks; b++)
        {
            capture.Queue.Read(block);
            actual.AddRange(block);
        }

        int remainder = expected.Count % Block;
        if (remainder > 0)
        {
            capture.Queue.Read(block);
            for (int i = 0; i < remainder; i++)
                actual.Add(block[i]);
            for (int i = remainder; i < Block; i++)
                Assert.AreEqual(0f, block[i]);
        }

        Assert.AreEqual(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
            Assert.AreEqual(expected[i], actual[i], 1e-6f, $"Mismatch at frame {i}.");

        capture.Stop();
    }

    [TestMethod]
    public void C03_OpenFailuresClassifyStateErrorCodeAndKeepQueueSilent()
    {
        var cases = new (StreamError Error, CaptureState ExpectedState, int ExpectedCode)[]
        {
            (new StreamError(StreamErrorKind.OpenProcessInvalidParameter), CaptureState.Lost, CaptureHResult.E_INVALIDARG),
            (new StreamError(StreamErrorKind.ProcessExitedOrStartTimeMismatch), CaptureState.Lost, 0),
            (new StreamError(StreamErrorKind.DeviceNotFound), CaptureState.Lost, CaptureHResult.E_NOTFOUND),
            (new StreamError(StreamErrorKind.DeviceNotActive), CaptureState.Lost, CaptureHResult.AudclntDeviceInvalidated),
            (StreamError.FromHResult(CaptureHResult.AudclntDeviceInvalidated), CaptureState.Lost, CaptureHResult.AudclntDeviceInvalidated),
            (StreamError.FromHResult(CaptureHResult.E_ACCESSDENIED), CaptureState.Failed, CaptureHResult.E_ACCESSDENIED),
            (new StreamError(StreamErrorKind.InvalidTarget), CaptureState.Failed, CaptureHResult.E_INVALIDARG),
            (new StreamError(StreamErrorKind.Timeout), CaptureState.Failed, CaptureHResult.ErrorTimeout),
            (StreamError.FromHResult(unchecked((int)0x88890008)), CaptureState.Failed, unchecked((int)0x88890008))
        };

        var block = new float[Block];
        foreach ((StreamError error, CaptureState expectedState, int expectedCode) in cases)
        {
            var errStream = new FakeCaptureStream
            {
                OnOpen = (_, _, _) => error
            };
            using var capture = new AudioCapture(() => errStream);

            capture.Start();
            WaitUntil(() => capture.Status.State == expectedState);
            WaitUntil(() => errStream.CloseCalls == 1);

            Assert.AreEqual(expectedState, capture.Status.State);
            Assert.AreEqual(expectedCode, capture.Status.ErrorCode);
            Assert.AreEqual(1, errStream.CloseCalls);

            Array.Fill(block, 1f);
            capture.Queue.Read(block);
            AssertAllZero(block);
        }

        // Exception thrown during Open must transition to Failed and still invoke Close once.
        {
            var throwingStream = new FakeCaptureStream
            {
                OnOpen = (_, _, _) => throw new InvalidOperationException("Simulated Open failure")
            };
            using var capture = new AudioCapture(() => throwingStream);

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Failed);
            WaitUntil(() => throwingStream.CloseCalls == 1);

            Assert.AreEqual(CaptureState.Failed, capture.Status.State);
            Assert.AreNotEqual(0, capture.Status.ErrorCode);
            Assert.AreEqual(1, throwingStream.CloseCalls);

            Array.Fill(block, 1f);
            capture.Queue.Read(block);
            AssertAllZero(block);
        }
    }

    [TestMethod]
    public void C04_RuntimeErrorsAndTimeoutProbesIsolateFailureWithoutAutoRestart()
    {
        // Healthy sibling capture keeps running throughout all error scenarios.
        var siblingStream = new FakeCaptureStream();
        using var sibling = new AudioCapture(() => siblingStream);
        sibling.Start();
        WaitUntil(() => sibling.Status.State == CaptureState.Running);

        var runtimeCases = new (Action<FakeCaptureStream> Trigger, CaptureState ExpectedState, int ExpectedCode)[]
        {
            (s => s.SignalProcessExited(), CaptureState.Lost, 0),
            (s =>
            {
                s.NextGetPacketError = StreamError.FromHResult(CaptureHResult.AudclntDeviceInvalidated);
                s.EnqueuePacket(new FakePacket([], 0, false, false));
            }, CaptureState.Lost, CaptureHResult.AudclntDeviceInvalidated),
            (s =>
            {
                s.NextGetPacketError = StreamError.FromHResult(unchecked((int)0x88890010)); // AUDCLNT_E_SERVICE_NOT_RUNNING
                s.EnqueuePacket(new FakePacket([], 0, false, false));
            }, CaptureState.Failed, unchecked((int)0x88890010)),
        };

        foreach ((Action<FakeCaptureStream> trigger, CaptureState expectedState, int expectedCode) in runtimeCases)
        {
            int openCount = 0;
            var stream = new FakeCaptureStream();
            using var capture = new AudioCapture(() =>
            {
                Interlocked.Increment(ref openCount);
                return stream;
            });

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            trigger(stream);
            WaitUntil(() => capture.Status.State == expectedState);

            Assert.AreEqual(expectedCode, capture.Status.ErrorCode);
            Assert.AreEqual(1, openCount);
            Assert.AreEqual(CaptureState.Running, sibling.Status.State);
        }

        // Timeout probe 3 cases: (1) Lost, (2) HasData (continues), (3) NoData -> Failed(0x800705B4)
        // (1) Timeout probe detects Lost (device inactive)
        {
            var probeStream = new FakeCaptureStream
            {
                OnWait = (stop, _) => stop.WaitOne(0)
                    ? (CaptureWaitResult.StopRequested, StreamError.None)
                    : (CaptureWaitResult.TimedOut, StreamError.None),
                OnProbeOnTimeout = () => (TimeoutProbeResult.Lost, new StreamError(StreamErrorKind.DeviceNotActive))
            };
            using var capture = new AudioCapture(() => probeStream);
            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Lost);
            Assert.AreEqual(CaptureHResult.AudclntDeviceInvalidated, capture.Status.ErrorCode);
        }

        // (2) Timeout probe detects HasData -> continues capturing frames
        {
            int waitCalls = 0;
            var gotFrames = new ManualResetEventSlim(false);
            var probeStream = new FakeCaptureStream();
            probeStream.OnWait = (stop, _) =>
            {
                if (stop.WaitOne(0))
                    return (CaptureWaitResult.StopRequested, StreamError.None);
                if (Interlocked.Increment(ref waitCalls) == 1)
                {
                    probeStream.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(480, 0.25f), 480, false, false));
                    return (CaptureWaitResult.TimedOut, StreamError.None);
                }

                stop.WaitOne();
                return (CaptureWaitResult.StopRequested, StreamError.None);
            };
            probeStream.OnProbeOnTimeout = () => (TimeoutProbeResult.HasData, StreamError.None);
            probeStream.OnPacketAfterRelease = () => gotFrames.Set();

            using var capture = new AudioCapture(() => probeStream);
            capture.Start();
            Assert.IsTrue(gotFrames.Wait(TimeSpan.FromSeconds(5)));
            WaitUntil(() => capture.Status.CapturedFrames == 480);
            Assert.AreEqual(CaptureState.Running, capture.Status.State);
            capture.Stop();
        }

        // (3) Timeout probe detects NoData -> Failed (0x800705B4)
        {
            var probeStream = new FakeCaptureStream
            {
                OnWait = (stop, _) => stop.WaitOne(0)
                    ? (CaptureWaitResult.StopRequested, StreamError.None)
                    : (CaptureWaitResult.TimedOut, StreamError.None),
                OnProbeOnTimeout = () => (TimeoutProbeResult.NoData, StreamError.None)
            };
            using var capture = new AudioCapture(() => probeStream);
            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Failed);
            Assert.AreEqual(CaptureHResult.ErrorTimeout, capture.Status.ErrorCode);
        }

        // Sibling still running and accepts audio.
        siblingStream.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.5f), 960, false, false));
        WaitUntil(() => sibling.Status.CapturedFrames == 960);
        Assert.AreEqual(CaptureState.Running, sibling.Status.State);
        sibling.Stop();
    }

    [TestMethod]
    public void C05_StopAndRestartPreventsOldAudioLeaksIncludingMidOpenMidPacketAndAfterLost()
    {
        // Part A: Stop while blocked in Open, then restart cleanly.
        {
            var inOpen = new ManualResetEventSlim(false);
            int run = 0;
            FakeCaptureStream? secondStream = null;
            using var capture = new AudioCapture(() =>
            {
                int current = Interlocked.Increment(ref run);
                if (current == 1)
                {
                    return new FakeCaptureStream
                    {
                        OnOpen = (stop, _, _) =>
                        {
                            inOpen.Set();
                            stop.WaitOne();
                            return StreamError.None;
                        }
                    };
                }

                secondStream = new FakeCaptureStream();
                return secondStream;
            });

            capture.Start();
            Assert.IsTrue(inOpen.Wait(TimeSpan.FromSeconds(5)));
            capture.Stop();
            Assert.AreEqual(CaptureState.Stopped, capture.Status.State);

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            secondStream!.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.7f), 960, false, false));
            WaitUntil(() => capture.Status.CapturedFrames == 960);

            var block = new float[Block];
            capture.Queue.Read(block);
            foreach (float s in block)
                Assert.AreEqual(0.7f, s, 1e-6f);
            capture.Stop();
        }

        // Part B1: Stop mid-packet after Stop has actually signaled stop, with old audio already queued.
        {
            var inPacket2 = new ManualResetEventSlim(false);
            bool sawStopSignalInPacket = false;
            int packetCount = 0;
            int run = 0;
            FakeCaptureStream? s1 = null;
            FakeCaptureStream? s2 = null;

            using var capture = new AudioCapture(() =>
            {
                if (Interlocked.Increment(ref run) == 1)
                {
                    s1 = new FakeCaptureStream();
                    s1.OnPacketBeforeReturn = () =>
                    {
                        if (Interlocked.Increment(ref packetCount) == 2)
                        {
                            inPacket2.Set();
                            sawStopSignalInPacket = s1.StopSignal!.WaitOne(TimeSpan.FromSeconds(5));
                        }
                    };
                    return s1;
                }

                s2 = new FakeCaptureStream();
                return s2;
            });

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            s1!.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.2f), 960, false, false));
            WaitUntil(() => capture.Queue.Stats.QueuedFrames == 960);

            s1.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.3f), 960, false, false));
            Assert.IsTrue(inPacket2.Wait(TimeSpan.FromSeconds(5)));

            capture.Stop();
            Assert.IsTrue(sawStopSignalInPacket, "Stop signal was not observed while paused mid-packet.");

            // After Stop returns, queue must remain completely empty/silent.
            Assert.AreEqual(0, capture.Queue.Stats.QueuedFrames);
            var block = new float[Block];
            Array.Fill(block, 9f);
            capture.Queue.Read(block);
            AssertAllZero(block);

            // Restart with different audio (0.8f); old 0.2f/0.3f must never appear.
            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            s2!.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.8f), 960, false, false));
            WaitUntil(() => capture.Status.CapturedFrames == 960);
            capture.Queue.Read(block);
            foreach (float s in block)
                Assert.AreEqual(0.8f, s, 1e-6f);
            capture.Stop();
        }

        // Part B2: Stop right after part of a drain (first packet written to Queue) while a second packet is still pending.
        {
            var afterFirstWrite = new ManualResetEventSlim(false);
            bool sawStopSignalAfterWrite = false;
            int run = 0;
            FakeCaptureStream? s1 = null;
            FakeCaptureStream? s2 = null;

            using var capture = new AudioCapture(() =>
            {
                if (Interlocked.Increment(ref run) == 1)
                {
                    s1 = new FakeCaptureStream();
                    s1.OnPacketAfterRelease = () =>
                    {
                        if (s1.ReleaseCalls == 1)
                        {
                            afterFirstWrite.Set();
                            sawStopSignalAfterWrite = s1.StopSignal!.WaitOne(TimeSpan.FromSeconds(5));
                        }
                    };
                    return s1;
                }

                s2 = new FakeCaptureStream();
                return s2;
            });

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            s1!.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.25f), 960, false, false));
            s1.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(1_500, 0.45f), 1_500, false, false));
            Assert.IsTrue(afterFirstWrite.Wait(TimeSpan.FromSeconds(5)));

            capture.Stop();
            Assert.IsTrue(sawStopSignalAfterWrite, "Stop signal was not observed after writing first packet.");
            Assert.AreEqual(1, s1.ReleaseCalls, "Second pending packet must not be read after Stop signal.");
            Assert.AreEqual(0, capture.Queue.Stats.QueuedFrames);

            var block = new float[Block];
            Array.Fill(block, 9f);
            capture.Queue.Read(block);
            AssertAllZero(block);

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            s2!.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.9f), 960, false, false));
            WaitUntil(() => capture.Status.CapturedFrames == 960);
            capture.Queue.Read(block);
            foreach (float s in block)
                Assert.AreEqual(0.9f, s, 1e-6f);
            capture.Stop();
        }

        // Part B3: Stop while a single multi-chunk packet (48,000 frames) is writing chunks to Queue.
        {
            int run = 0;
            FakeCaptureStream? s1 = null;
            FakeCaptureStream? s2 = null;

            using var capture = new AudioCapture(() =>
            {
                if (Interlocked.Increment(ref run) == 1)
                {
                    s1 = new FakeCaptureStream();
                    return s1;
                }

                s2 = new FakeCaptureStream();
                return s2;
            });

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            s1!.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(48_000, 0.35f), 48_000, false, false));
            WaitUntil(() => capture.Queue.Stats.QueuedFrames > 0);
            capture.Stop();

            Assert.AreEqual(0, capture.Queue.Stats.QueuedFrames);
            var block = new float[Block];
            Array.Fill(block, 9f);
            capture.Queue.Read(block);
            AssertAllZero(block);

            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);
            s2!.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.65f), 960, false, false));
            WaitUntil(() => capture.Status.CapturedFrames == 960);
            capture.Queue.Read(block);
            foreach (float s in block)
                Assert.AreEqual(0.65f, s, 1e-6f);
            capture.Stop();
        }

        // Part C: Stop after Lost preserves Lost state and ErrorCode.
        {
            var stream = new FakeCaptureStream();
            using var capture = new AudioCapture(() => stream);
            capture.Start();
            WaitUntil(() => capture.Status.State == CaptureState.Running);

            stream.NextGetPacketError = StreamError.FromHResult(CaptureHResult.AudclntDeviceInvalidated);
            stream.EnqueuePacket(new FakePacket([], 0, false, false));
            WaitUntil(() => capture.Status.State == CaptureState.Lost);
            Assert.AreEqual(CaptureHResult.AudclntDeviceInvalidated, capture.Status.ErrorCode);

            capture.Stop();
            Assert.AreEqual(CaptureState.Lost, capture.Status.State);
            Assert.AreEqual(CaptureHResult.AudclntDeviceInvalidated, capture.Status.ErrorCode);
        }
    }

    [TestMethod]
    public void C06_ConcurrentStartStopAndLostRaceMaintainInvariants()
    {
        int activeOpens = 0;
        int maxConcurrentOpens = 0;
        int totalOpens = 0;
        int totalCloses = 0;

        using var capture = new AudioCapture(() =>
        {
            var stream = new FakeCaptureStream();
            stream.OnOpen = (_, _, _) =>
            {
                int now = Interlocked.Increment(ref activeOpens);
                Interlocked.Increment(ref totalOpens);
                while (true)
                {
                    int seen = Volatile.Read(ref maxConcurrentOpens);
                    if (now <= seen || Interlocked.CompareExchange(ref maxConcurrentOpens, now, seen) == seen)
                        break;
                }

                return StreamError.None;
            };
            stream.OnClose = () =>
            {
                Interlocked.Decrement(ref activeOpens);
                Interlocked.Increment(ref totalCloses);
            };
            return stream;
        });

        using var stopReader = new CancellationTokenSource();
        Task reader = Task.Run(() =>
        {
            while (!stopReader.IsCancellationRequested)
            {
                CaptureStatus s = capture.Status;
                Assert.IsTrue(Enum.IsDefined(s.State));
            }
        });

        Task t1 = Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                capture.Start();
                capture.Stop();
            }
        });

        Task t2 = Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                capture.Start();
                capture.Stop();
            }
        });

        Assert.IsTrue(Task.WaitAll([t1, t2], TimeSpan.FromSeconds(30)));
        stopReader.Cancel();
        Assert.IsTrue(reader.Wait(TimeSpan.FromSeconds(5)));

        capture.Stop();
        Assert.IsLessThanOrEqualTo(1, maxConcurrentOpens);
        Assert.AreEqual(totalOpens, totalCloses);
        Assert.AreEqual(0, activeOpens);

        // Deterministic ordering A: Stop happens FIRST, then stream reports Lost -> MUST end as Stopped (ErrorCode 0).
        {
            var inWait = new ManualResetEventSlim(false);
            var stream = new FakeCaptureStream
            {
                OnWait = (stop, _) =>
                {
                    inWait.Set();
                    Assert.IsTrue(stop.WaitOne(TimeSpan.FromSeconds(5)));
                    return (CaptureWaitResult.Error, StreamError.FromHResult(CaptureHResult.AudclntDeviceInvalidated));
                }
            };

            using var stopFirstCapture = new AudioCapture(() => stream);
            stopFirstCapture.Start();
            WaitUntil(() => stopFirstCapture.Status.State == CaptureState.Running);
            Assert.IsTrue(inWait.Wait(TimeSpan.FromSeconds(5)));

            stopFirstCapture.Stop();
            Assert.AreEqual(CaptureState.Stopped, stopFirstCapture.Status.State);
            Assert.AreEqual(0, stopFirstCapture.Status.ErrorCode);
        }

        // Deterministic ordering B: Lost happens FIRST, then Stop runs while Close is in progress -> MUST remain Lost.
        {
            var inClose = new ManualResetEventSlim(false);
            var allowClose = new ManualResetEventSlim(false);
            var stream = new FakeCaptureStream();
            stream.OnClose = () =>
            {
                inClose.Set();
                allowClose.Wait(TimeSpan.FromSeconds(5));
            };

            using var lostFirstCapture = new AudioCapture(() => stream);
            try
            {
                lostFirstCapture.Start();
                WaitUntil(() => lostFirstCapture.Status.State == CaptureState.Running);

                stream.NextGetPacketError = StreamError.FromHResult(CaptureHResult.AudclntDeviceInvalidated);
                stream.EnqueuePacket(new FakePacket([], 0, false, false));
                Assert.IsTrue(inClose.Wait(TimeSpan.FromSeconds(5)));
                WaitUntil(() => lostFirstCapture.Status.State == CaptureState.Lost);

                Task stopTask = Task.Run(() => lostFirstCapture.Stop());
                Assert.IsTrue(stream.StopSignal!.WaitOne(TimeSpan.FromSeconds(5)));
                allowClose.Set();
                Assert.IsTrue(stopTask.Wait(TimeSpan.FromSeconds(5)));

                Assert.AreEqual(CaptureState.Lost, lostFirstCapture.Status.State);
                Assert.AreEqual(CaptureHResult.AudclntDeviceInvalidated, lostFirstCapture.Status.ErrorCode);
            }
            finally
            {
                allowClose.Set();
            }
        }

        // Simultaneous Lost and Stop race: final state must be deterministic (Lost or Stopped, matching whichever won).
        for (int i = 0; i < 20; i++)
        {
            var stream = new FakeCaptureStream();
            using var raceCapture = new AudioCapture(() => stream);
            raceCapture.Start();
            WaitUntil(() => raceCapture.Status.State == CaptureState.Running);

            using var barrier = new Barrier(2);
            Task loseTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                stream.SignalProcessExited();
            });
            Task stopTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                raceCapture.Stop();
            });

            Assert.IsTrue(Task.WaitAll([loseTask, stopTask], TimeSpan.FromSeconds(5)));
            CaptureStatus final = raceCapture.Status;
            Assert.IsTrue(final.State is CaptureState.Lost or CaptureState.Stopped);
            Assert.AreEqual(0, final.ErrorCode);
        }
    }

    [TestMethod]
    public void C07_HungCloseTimesOutOnStopAndStartKeepsQueueSilentAndStatusReadable()
    {
        // Case A: Hung Close during Stop()
        using (var releaseClose = new ManualResetEventSlim(false))
        {
            var inClose = new ManualResetEventSlim(false);
            var stream = new FakeCaptureStream
            {
                OnClose = () =>
                {
                    inClose.Set();
                    releaseClose.Wait(TimeSpan.FromSeconds(10));
                }
            };

            var capture = new AudioCapture(() => stream, stopTimeout: TimeSpan.FromMilliseconds(150));
            try
            {
                capture.Start();
                WaitUntil(() => capture.Status.State == CaptureState.Running);
                stream.EnqueuePacket(new FakePacket(FakeCaptureStream.CreateConstantStereoBytes(960, 0.5f), 960, false, false));
                WaitUntil(() => capture.Status.CapturedFrames == 960);

                bool statusReadableDuringStop = false;
                bool queueSilentDuringStop = false;

                Task observer = Task.Run(() =>
                {
                    Assert.IsTrue(inClose.Wait(TimeSpan.FromSeconds(5)));
                    _ = capture.Status;
                    statusReadableDuringStop = true;

                    var block = new float[Block];
                    Array.Fill(block, 1f);
                    capture.Queue.Read(block);
                    queueSilentDuringStop = block.All(x => x == 0f);
                });

                Assert.ThrowsExactly<TimeoutException>(() => capture.Stop());
                Assert.IsTrue(observer.Wait(TimeSpan.FromSeconds(5)));
                Assert.IsTrue(statusReadableDuringStop);
                Assert.IsTrue(queueSilentDuringStop);

                Assert.AreEqual(CaptureState.Failed, capture.Status.State);
                Assert.AreEqual(CaptureHResult.ErrorTimeout, capture.Status.ErrorCode);

                // Subsequent Stop and Dispose return immediately and keep Failed.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                capture.Stop();
                Assert.AreEqual(CaptureState.Failed, capture.Status.State);
                Assert.ThrowsExactly<InvalidOperationException>(() => capture.Start());
                capture.Dispose();
                Assert.IsLessThan(100, sw.ElapsedMilliseconds);
                Assert.AreEqual(CaptureState.Failed, capture.Status.State);
                Assert.ThrowsExactly<ObjectDisposedException>(() => capture.Start());
            }
            finally
            {
                releaseClose.Set();
                capture.Dispose();
            }
        }

        // Case B: Hung Close after self-exit (Lost) when Start() waits for previous thread
        using (var releaseClose = new ManualResetEventSlim(false))
        {
            var inClose = new ManualResetEventSlim(false);
            var stream = new FakeCaptureStream
            {
                OnClose = () =>
                {
                    inClose.Set();
                    releaseClose.Wait(TimeSpan.FromSeconds(10));
                }
            };

            var capture = new AudioCapture(() => stream, stopTimeout: TimeSpan.FromMilliseconds(150));
            try
            {
                capture.Start();
                WaitUntil(() => capture.Status.State == CaptureState.Running);
                stream.SignalProcessExited();
                Assert.IsTrue(inClose.Wait(TimeSpan.FromSeconds(5)));
                WaitUntil(() => capture.Status.State == CaptureState.Lost);

                bool statusReadableDuringStart = false;
                Task observer = Task.Run(() =>
                {
                    _ = capture.Status;
                    statusReadableDuringStart = true;
                });

                Assert.ThrowsExactly<TimeoutException>(() => capture.Start());
                Assert.IsTrue(observer.Wait(TimeSpan.FromSeconds(5)));
                Assert.IsTrue(statusReadableDuringStart);

                Assert.AreEqual(CaptureState.Failed, capture.Status.State);
                Assert.AreEqual(CaptureHResult.ErrorTimeout, capture.Status.ErrorCode);

                var block = new float[Block];
                Array.Fill(block, 1f);
                capture.Queue.Read(block);
                AssertAllZero(block);

                Assert.ThrowsExactly<InvalidOperationException>(() => capture.Start());
                capture.Stop();
                Assert.AreEqual(CaptureState.Failed, capture.Status.State);
            }
            finally
            {
                releaseClose.Set();
                capture.Dispose();
            }
        }
    }

    [TestMethod]
    public void C08_ProcessTreeTraversalAndAncestorChecksFollowAllRules()
    {
        const int selfPid = 500;
        var processes = new Dictionary<int, ProcessNode>
        {
            // Ancestor chain of self: explorer(10) -> terminal(100) -> self(500)
            [10] = new(10, 1, 100, @"C:\Windows\explorer.exe", true),
            [100] = new(100, 10, 200, @"C:\Program Files\Terminal\wt.exe", true),
            [500] = new(500, 100, 300, @"C:\Apps\HwSoundMix.exe", true),

            // Child spawned by self with same exe (e.g. Check program child): stops before self
            [501] = new(501, 500, 400, @"C:\Apps\HwSoundMix.exe", true),
            [502] = new(502, 501, 450, @"C:\Apps\HwSoundMix.exe", true),

            // Multi-process browser: root(200) -> audio child(201), parent is explorer(10) (different exe)
            [200] = new(200, 10, 150, @"C:\Program Files\Browser\browser.exe", true),
            [201] = new(201, 200, 160, @"C:\Program Files\Browser\browser.exe", true),

            // Parent exited: deadParent(300) -> child(301)
            [300] = new(300, 10, 150, @"C:\Apps\app.exe", false),
            [301] = new(301, 300, 160, @"C:\Apps\app.exe", true),

            // Parent PID reused (reusedParent StartTime > child StartTime): reused(400) <- child(401)
            [400] = new(400, 10, 900, @"C:\Apps\reused.exe", true),
            [401] = new(401, 400, 500, @"C:\Apps\reused.exe", true),

            // Cycle with equal StartTime: 600 <-> 601
            [600] = new(600, 601, 500, @"C:\Apps\cycle.exe", true),
            [601] = new(601, 600, 500, @"C:\Apps\cycle.exe", true),

            // Unreadable parent (missing 700) -> child(701) must still appear as 701
            [701] = new(701, 700, 500, @"C:\Apps\orphan.exe", true),

            // Exited session process (800) must be excluded
            [800] = new(800, 10, 500, @"C:\Apps\exited.exe", false),

            // Unreadable session process (801, null exe) must be excluded
            [801] = new(801, 10, 500, null, true),

            // Child of self's ancestor with SAME exe as terminal(100): must stop before ancestor(100)
            [101] = new(101, 100, 250, @"C:\Program Files\Terminal\wt.exe", true),
        };

        IReadOnlyList<PlayingApp> apps = ProcessTree.CollectApps(
            [10, 100, 500, 501, 502, 201, 200, 301, 401, 600, 701, 800, 801, 101],
            selfPid,
            processes);

        var byKey = apps.ToDictionary(a => a.Key);

        // Self (500), ancestors (10, 100), exited (800), unreadable (801) are excluded.
        Assert.IsFalse(byKey.ContainsKey(new ProcessKey(10, 100)));
        Assert.IsFalse(byKey.ContainsKey(new ProcessKey(100, 200)));
        Assert.IsFalse(byKey.ContainsKey(new ProcessKey(500, 300)));
        Assert.IsFalse(byKey.ContainsKey(new ProcessKey(800, 500)));

        // Self's child and grandchild merge to 501 (stopping before self 500).
        Assert.AreEqual("HwSoundMix.exe", byKey[new ProcessKey(501, 400)].Name);
        Assert.IsFalse(byKey.ContainsKey(new ProcessKey(502, 450)));

        // Browser child 201 walks up to 200 and deduplicates with 200.
        Assert.AreEqual("browser.exe", byKey[new ProcessKey(200, 150)].Name);
        Assert.IsFalse(byKey.ContainsKey(new ProcessKey(201, 160)));

        // Exited parent stops at 301.
        Assert.AreEqual("app.exe", byKey[new ProcessKey(301, 160)].Name);

        // Reused parent PID stops at 401.
        Assert.AreEqual("reused.exe", byKey[new ProcessKey(401, 500)].Name);

        // Cycle terminates and produces one of the cycle nodes (601 after walking 600 -> 601 -> stops before 600).
        Assert.IsTrue(byKey.ContainsKey(new ProcessKey(601, 500)));

        // Unreadable parent stops at 701.
        Assert.AreEqual("orphan.exe", byKey[new ProcessKey(701, 500)].Name);

        // Child of ancestor (101) stops before ancestor (100).
        Assert.AreEqual("wt.exe", byKey[new ProcessKey(101, 250)].Name);

        // Ancestor rejection checks (ForApp step 2)
        Assert.IsTrue(ProcessTree.IsSelfOrAncestor(new ProcessKey(500, 300), selfPid, processes));
        Assert.IsTrue(ProcessTree.IsSelfOrAncestor(new ProcessKey(100, 200), selfPid, processes));
        Assert.IsTrue(ProcessTree.IsSelfOrAncestor(new ProcessKey(10, 100), selfPid, processes));
        Assert.IsFalse(ProcessTree.IsSelfOrAncestor(new ProcessKey(501, 400), selfPid, processes));
        Assert.IsFalse(ProcessTree.IsSelfOrAncestor(new ProcessKey(200, 150), selfPid, processes));

        // Unrelated process reusing self's dead parent's PID must NOT be mistaken for an ancestor.
        var reusedParentMap = new Dictionary<int, ProcessNode>
        {
            [50] = new(50, 1, 900, @"C:\Apps\unrelated.exe", true), // created AFTER self (300)
            [500] = new(500, 50, 300, @"C:\Apps\HwSoundMix.exe", true)
        };
        Assert.IsFalse(ProcessTree.IsSelfOrAncestor(new ProcessKey(50, 900), selfPid, reusedParentMap));

        // Ancestor cycle must terminate safely.
        var cycleAncestorMap = new Dictionary<int, ProcessNode>
        {
            [500] = new(500, 501, 300, null, true),
            [501] = new(501, 500, 300, null, true)
        };
        Assert.IsTrue(ProcessTree.IsSelfOrAncestor(new ProcessKey(501, 300), selfPid, cycleAncestorMap));
        Assert.IsFalse(ProcessTree.IsSelfOrAncestor(new ProcessKey(999, 100), selfPid, cycleAncestorMap));
    }

    [TestMethod]
    public void C09_CaptureThreadAllocatesZeroBytesAcross1000Packets()
    {
        const int warmupPackets = 20;
        const int measuredPackets = 1_000;
        byte[] sampleBytes = FakeCaptureStream.CreateConstantStereoBytes(480, 0.25f);

        int packetIndex = 0;
        long bytesBefore = 0;
        long bytesAfter = 0;
        var finished = new ManualResetEventSlim(false);

        var stream = new ZeroAllocCaptureStream(sampleBytes, () =>
        {
            int n = ++packetIndex;
            if (n == warmupPackets)
            {
                bytesBefore = GC.GetAllocatedBytesForCurrentThread();
            }
            else if (n == warmupPackets + measuredPackets)
            {
                bytesAfter = GC.GetAllocatedBytesForCurrentThread();
                finished.Set();
                return false;
            }

            return true;
        });

        using var capture = new AudioCapture(() => stream);
        capture.Start();
        Assert.IsTrue(finished.Wait(TimeSpan.FromSeconds(10)));
        capture.Stop();

        Assert.AreEqual(0L, bytesAfter - bytesBefore);
    }

    [TestMethod]
    public void C10_DiscontinuitySkipsFirstFramePacketAndCountsSubsequentOnes()
    {
        var stream = new FakeCaptureStream();
        var done = new ManualResetEventSlim(false);
        int released = 0;
        stream.OnPacketAfterRelease = () =>
        {
            if (Interlocked.Increment(ref released) == 5)
                done.Set();
        };

        byte[] data = FakeCaptureStream.CreateConstantStereoBytes(480, 0.1f);
        // 0-frame packet with discontinuity does NOT count as the first received frame packet.
        stream.EnqueuePacket(new FakePacket([], 0, Silent: false, Discontinuity: true));
        // 1st real packet with discontinuity -> excluded.
        stream.EnqueuePacket(new FakePacket(data, 480, Silent: false, Discontinuity: true));
        // 2nd real packet without discontinuity -> 0.
        stream.EnqueuePacket(new FakePacket(data, 480, Silent: false, Discontinuity: false));
        // 3rd real packet with discontinuity -> +1.
        stream.EnqueuePacket(new FakePacket(data, 480, Silent: false, Discontinuity: true));
        // 4th real packet (silent) with discontinuity -> +1.
        stream.EnqueuePacket(new FakePacket([], 480, Silent: true, Discontinuity: true));

        using var capture = new AudioCapture(() => stream);
        capture.Start();
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(5)));
        WaitUntil(() => capture.Status.CapturedFrames == 480 * 4);

        Assert.AreEqual(2L, capture.Status.Discontinuities);
        capture.Stop();
    }

    [TestMethod]
    public void C11_InvalidArgumentsNonWindowsAndPostDisposeOperationsMatchSpec()
    {
        // Platform guard helpers work identically on both Windows and Linux.
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => CaptureSources.EnsureWindows(false));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => CaptureSources.EnsureAppsSupported(false));

        if (!OperatingSystem.IsWindows())
        {
            Assert.IsFalse(CaptureSources.SupportsApps);
            Assert.ThrowsExactly<PlatformNotSupportedException>(() => CaptureSources.GetMicrophones());
            Assert.ThrowsExactly<PlatformNotSupportedException>(() => CaptureSources.GetApps());
            Assert.ThrowsExactly<PlatformNotSupportedException>(() => AudioCapture.ForMicrophone("mic-1"));
            Assert.ThrowsExactly<PlatformNotSupportedException>(() => AudioCapture.ForApp(new ProcessKey(1234, 1)));
        }
        else
        {
            Assert.ThrowsExactly<ArgumentException>(() => AudioCapture.ForMicrophone(""));
            Assert.ThrowsExactly<ArgumentException>(() => AudioCapture.ForMicrophone("   "));
            Assert.ThrowsExactly<ArgumentException>(() => AudioCapture.ForMicrophone(null!));

            if (CaptureSources.SupportsApps)
            {
                Assert.ThrowsExactly<ArgumentException>(() => AudioCapture.ForApp(new ProcessKey(0, 1)));
                Assert.ThrowsExactly<ArgumentException>(() => AudioCapture.ForApp(new ProcessKey(-5, 1)));
            }
            else
            {
                Assert.ThrowsExactly<PlatformNotSupportedException>(() => CaptureSources.GetApps());
                Assert.ThrowsExactly<PlatformNotSupportedException>(() => AudioCapture.ForApp(new ProcessKey(1234, 1)));
            }
        }

        // Post-Dispose behavior
        var capture = new AudioCapture(() => new FakeCaptureStream());
        capture.Dispose();
        capture.Dispose(); // idempotent
        capture.Stop();    // no-op after Dispose
        Assert.ThrowsExactly<ObjectDisposedException>(() => capture.Start());
    }

    [TestMethod]
    public void C12_LateAndSimultaneousActivationCompletionReleasesExactlyOnceWithoutExceptions()
    {
        // Part A: Completion arrives AFTER Wait abandoned (stopped & timed out).
        foreach (bool stopImmediately in new[] { true, false })
        {
            int releaseCount = 0;
            var waiter = new ActivationWaiter<object>(_ => Interlocked.Increment(ref releaseCount));
            using var stopEvent = new ManualResetEvent(stopImmediately);

            ActivationWaitStatus status = waiter.Wait(
                stopEvent,
                stopImmediately ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(1),
                out _,
                out object? value,
                out bool hasValue);

            Assert.AreEqual(stopImmediately ? ActivationWaitStatus.Stopped : ActivationWaitStatus.TimedOut, status);
            Assert.IsFalse(hasValue);
            Assert.IsNull(value);
            Assert.AreEqual(0, releaseCount);

            // Late callback delivers COM object after waiter already disposed its event.
            waiter.Complete(CaptureHResult.S_OK, new object(), true);
            Assert.AreEqual(1, releaseCount);
        }

        // Part B: Simultaneous completion and stop/abandon race across many iterations.
        for (int i = 0; i < 200; i++)
        {
            int releaseCount = 0;
            var waiter = new ActivationWaiter<object>(_ => Interlocked.Increment(ref releaseCount));
            using var stopEvent = new ManualResetEvent(false);
            using var barrier = new Barrier(2);

            Task completeTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                waiter.Complete(CaptureHResult.S_OK, new object(), true);
            });

            Task waitTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                stopEvent.Set();
                ActivationWaitStatus status = waiter.Wait(
                    stopEvent,
                    TimeSpan.FromSeconds(5),
                    out _,
                    out object? value,
                    out bool hasValue);
                if (status == ActivationWaitStatus.Completed && hasValue && value is not null)
                    Interlocked.Increment(ref releaseCount);
            });

            Assert.IsTrue(Task.WaitAll([completeTask, waitTask], TimeSpan.FromSeconds(5)));
            Assert.AreEqual(1, releaseCount, $"Expected exactly 1 release at iteration {i}, got {releaseCount}.");
        }
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 5_000)
    {
        bool ok = SpinWait.SpinUntil(predicate, timeoutMs);
        Assert.IsTrue(ok, "Condition was not satisfied within timeout.");
    }

    private static void AssertAllZero(ReadOnlySpan<float> samples)
    {
        foreach (float s in samples)
            Assert.AreEqual(0f, s);
    }

    private sealed class ZeroAllocCaptureStream : ICaptureStream
    {
        private readonly byte[] sampleBytes;
        private readonly Func<bool> onPacket;
        private bool packetPending = true;
        private bool stopLoop;

        public ZeroAllocCaptureStream(byte[] sampleBytes, Func<bool> onPacket)
        {
            this.sampleBytes = sampleBytes;
            this.onPacket = onPacket;
        }

        public StreamError Open(WaitHandle stopSignal, Func<bool> isStopRequested, TimeSpan openTimeout) =>
            StreamError.None;

        public StreamError Start() => StreamError.None;

        public CaptureWaitResult Wait(WaitHandle stopSignal, TimeSpan timeout, out StreamError error)
        {
            error = StreamError.None;
            if (stopLoop || stopSignal.WaitOne(0))
                return CaptureWaitResult.StopRequested;

            packetPending = true;
            return CaptureWaitResult.DataReady;
        }

        public TimeoutProbeResult ProbeOnTimeout(out StreamError error)
        {
            error = StreamError.None;
            return TimeoutProbeResult.NoData;
        }

        public PacketResult GetPacket(out CapturePacket packet, out StreamError error)
        {
            error = StreamError.None;
            if (!packetPending)
            {
                packet = default;
                return PacketResult.Empty;
            }

            packetPending = false;
            packet = new CapturePacket(sampleBytes, 480, silent: false, discontinuity: false);
            return PacketResult.Packet;
        }

        public StreamError ReleasePacket(int frames)
        {
            if (!onPacket())
                stopLoop = true;
            return StreamError.None;
        }

        public void Close()
        {
        }
    }
}
