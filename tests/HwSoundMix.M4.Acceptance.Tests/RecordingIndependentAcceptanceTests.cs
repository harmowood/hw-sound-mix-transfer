using System.Buffers.Binary;
using HwSoundMix.Recording;
using HwSoundMix.TestTone;
using static HwSoundMix.M4.Acceptance.Tests.FiveAppsRig;

namespace HwSoundMix.M4.Acceptance.Tests;

[TestClass]
public sealed class RecordingIndependentAcceptanceTests
{
    private static readonly string[] Names =
        ["00_master.wav", "01_mic_Mic 1.wav", "02_app_voice1.exe.wav", "03_app_voice2.exe.wav"];
    private static readonly int[] Frequencies = [500, 700, 1100];
    private const string Marker = "session.complete.json";
    private const int Frames = 480;
    private static float Tone(int hz, int i) => (float)(0.1 * Math.Sin(2 * Math.PI * hz * (i % Frames) / 48000));
    private static float Signal(int hz, int i) => (i / Frames) switch
    {
        >= 5 and < 15 or >= 485 and < 495 => Tone(1000, i),
        >= 100 and < 400 => Tone(hz, i),
        _ => 0
    };

    private static void Until(Func<bool> done) => Assert.IsTrue(SpinWait.SpinUntil(done, Watchdog));

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    // 仮の機器と時計だけを共有する。音源の構成、入力、故障注入、期待波形はここで決める。
    private sealed class Session : IDisposable
    {
        public readonly DirectoryInfo Root = Directory.CreateTempSubdirectory("m4-independent-");
        public readonly FiveAppsRig Rig = new();
        public AppController Ui => Rig.Ui;
        public LiveRecordingHandle Handle = null!;
        public string Folder => Handle.SessionDirectory!;
        public readonly Storage Disk = new();

        public Session(bool sync = false, string? parent = null)
        {
            Ui.RecordingClock = new FixedClock();
            Ui.RecordingFileSystem = Disk;
            Ui.SetRecordingDirectory(parent ?? Root.FullName);
            Ui.OnRecordingHandleCreated = handle => Handle = handle;
            Ok(Ui.AddMicrophoneSource(Mic(1)));
            Ok(Ui.AddAppSource(Voice(1)));
            Ok(Ui.AddAppSource(Voice(2)));
            Ok(Ui.AddDestination(Virtual(1)));
            Ok(Ui.AddDestination(Ear(1)));
            foreach (var d in Rig.S.Destinations)
                foreach (var s in Rig.S.Sources) Ui.SetCellMute(s.Id, d.Id, false);
            for (int k = 0; k < 3; k++)
                Rig.Waves[SourceIds[k]] = Enumerable.Range(0, sync ? 500 * Frames : Frames)
                    .Select(i => sync ? Signal(Frequencies[k], i) : Tone(Frequencies[k], i)).ToArray();
            Rig.Start();
            Assert.IsFalse(Rig.S.IsRecording);
        }

        public void Record()
        {
            Ui.StartRecording();
            Assert.IsTrue(Rig.S.IsRecording, Rig.S.Notice);
        }

        public void Finish()
        {
            Ui.StopRecording();
            AwaitEnd();
            Assert.IsNull(Handle.SaveFailure);
        }

        public void AwaitEnd() => Until(() => Rig.S is { IsRecording: false, IsStoppingRecording: false });

        public void CheckAudio(int blocks, Func<int, int, float> source, int skipped = 0)
        {
            var report = RecordingCheck.Analyze(Folder);
            Assert.AreEqual(4, report.Tracks.Length);
            Assert.AreEqual(blocks * Frames, report.TotalSamples);
            Assert.AreEqual(skipped, report.SkippedBlocks);
            for (int k = 0; k < Names.Length; k++)
            {
                var wav = File.ReadAllBytes(Path.Combine(Folder, Names[k]));
                for (int i = 0; i < report.TotalSamples; i++)
                {
                    float sample = k == 0 ? source(0, i) + source(1, i) + source(2, i) : source(k - 1, i);
                    short expected = (short)MathF.Round(sample * 32767, MidpointRounding.AwayFromZero);
                    short actual = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 2 * i));
                    if (expected != actual) Assert.Fail($"track {k}, sample {i}: {expected} != {actual}");
                }
            }
        }

        public void CheckSending()
        {
            Assert.AreEqual(AppMode.Sending, Rig.S.Mode);
            foreach (string id in new[] { VirtualId(1), EarId })
            {
                Assert.AreEqual(CaptureState.Running, Rig[id].State);
                var audio = Rig.Recorded(id);
                Assert.IsTrue(audio.Length > DelayFrames);
                for (int i = DelayFrames; i < audio.Length; i++)
                {
                    float sum = Tone(500, i) + Tone(700, i) + Tone(1100, i);
                    if (Math.Abs(audio[i] - sum) > 1e-6) Assert.Fail($"output {id}, sample {i}: {audio[i]} != {sum}");
                }
            }
        }

        public void Dispose()
        {
            Rig.Dispose();
            Root.Delete(true);
        }
    }

    [TestMethod]
    public void Conditions1And2_ThreeIndependentSourcesAndEveryPair()
    {
        using var s = new Session(sync: true);
        s.Record();
        s.Rig.Pump(500);
        s.Finish();
        s.CheckAudio(500, (k, i) => Signal(Frequencies[k], i));
        for (int k = 0; k < 3; k++)
        {
            var report = RecordingCheck.Analyze(s.Folder, new(ExcludeTrack: Names[k + 1], ExcludeFreq: Frequencies[k]));
            Assert.AreEqual("pass", report.Result);
            Assert.AreEqual(-20, report.ExcludedSourceDbfs!.Value, 0.01);
            Assert.AreEqual(0L, report.MaxDriftSamples);
            Assert.IsTrue(report.SumLeakDbfs is null or <= -96);
            foreach (var track in report.Tracks)
            {
                Assert.AreEqual(2400L, track.StartSample);
                Assert.AreEqual(232800L, track.EndSample);
                Assert.IsTrue(track.LeakDbfs is null or <= -96);
            }
        }
    }

    [TestMethod]
    public void Condition3_RoutingDoesNotChangeRawTracksAndGapsShareOneTimeline()
    {
        using var s = new Session();
        s.Record();
        var r = s.Rig;
        r.Pump(10);
        s.Ui.SetRowMute(r.Source(MicId).Id, true);
        s.Ui.SetCellVolume(r.Source(AppId(1)).Id, r.Destination(EarId).Id, 25);
        r.Idle();
        r.Pump(10);
        Assert.IsFalse(r.Recorded(EarId).AsSpan(19 * Frames).SequenceEqual(r.Recorded(VirtualId(1)).AsSpan(19 * Frames)));
        r[AppId(2)].State = CaptureState.Lost;
        r.Poll();
        r.Idle();
        r.Pump(10);
        r.Timer.LateTicks = 50;
        r.Pump(11);
        s.Finish();
        Assert.AreEqual(5, r.Engine.Status.SkippedBlocks);
        // 欠番5個と、入力を再び先読みする1個は無音。
        s.CheckAudio(46, (k, i) => i / Frames is >= 30 and < 36 || (k == 2 && i >= 20 * Frames)
            ? 0 : Tone(Frequencies[k], i), skipped: 5);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Condition4_StopDuringLastCopyDrainsBeforeCommit(bool all)
    {
        using var s = new Session();
        s.Record();
        s.Rig.Pump(7);
        Until(() => s.Disk.MasterBlocks == 6);
        var copy = new StopHold();
        using var waiting = new ManualResetEventSlim();
        s.Handle.OnBeforeEnqueueForTests = copy.Visit;
        s.Handle.OnBeforeWaitForTransfersForTests = waiting.Set;
        try
        {
            s.Rig.FeedInputs();
            s.Rig.Timer.StepWithoutWaiting();
            copy.AwaitEntered();
            if (all) s.Ui.StopAll();
            else s.Ui.StopRecording();
            Assert.IsTrue(waiting.Wait(Watchdog));
            Assert.AreEqual(4, Directory.GetFiles(s.Folder, "*.wav.part").Length);
            Assert.IsFalse(File.Exists(Path.Combine(s.Folder, Marker)));
        }
        finally { copy.Release(); }
        if (all)
        {
            Until(() => s.Rig.S is { Mode: AppMode.Stopped, IsStopping: false });
            Assert.IsTrue(s.Rig.Ports.All(p => p.State == CaptureState.Stopped));
        }
        else
        {
            s.Rig.Timer.AwaitIdle();
            s.Rig.ReadOutputs();
            s.Rig.Pump(12);
            s.CheckSending();
        }
        s.AwaitEnd();
        s.CheckAudio(8, (k, i) => Tone(Frequencies[k], i));
    }

    // 実ファイルへの書き込みの一部だけを保留・失敗させる。長時間試験は進捗も観測する。
    private sealed class Storage : IRecordingFileSystem
    {
        private readonly IRecordingFileSystem disk = RealRecordingFileSystem.Instance;
        public Action? FirstWrite;
        public bool FailSecondRename, SkipSilentWrites;
        private int renames;
        public volatile int MasterBlocks;

        public bool TryCreateDirectory(string path) => disk.TryCreateDirectory(path);
        public IRecordingFile CreateFile(string path) =>
            new Track(this, disk.CreateFile(path), Path.GetFileName(path) == Names[0] + ".part");

        public void MoveFile(string sourcePath, string destinationPath)
        {
            if (FailSecondRename && ++renames == 2) throw new IOException("rename");
            disk.MoveFile(sourcePath, destinationPath);
        }

        private sealed class Track(Storage owner, IRecordingFile file, bool master) : IRecordingFile
        {
            public void WriteAt(long offset, ReadOnlySpan<byte> data)
            {
                if (offset > 0) Interlocked.Exchange(ref owner.FirstWrite, null)?.Invoke();
                // 新規ファイルの無音区間は穴のまま残す。最終ブロックは必ず書き、実長を確定する。
                if (!owner.SkipSilentWrites || offset == 0 || offset == 44 + 89999 * 960 || data.ContainsAnyExcept((byte)0))
                    file.WriteAt(offset, data);
                if (master && offset > 0) owner.MasterBlocks++;
            }

            public void FlushToDisk() => file.FlushToDisk();
            public void Dispose() => file.Dispose();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Condition5_SaveFailureKeepsBothOutputsRunning(bool full)
    {
        using var s = new Session();
        var hold = new StopHold();
        s.Disk.FirstWrite = full ? () => throw new IOException("full", unchecked((int)0x80070070)) : hold.Visit;
        s.Ui.RecordingCapacityBlocks = 4;
        s.Record();
        try
        {
            s.Rig.Pump(2);
            if (!full)
            {
                hold.AwaitEntered();
                s.Rig.Pump(6);
                Until(() => s.Rig.S.IsStoppingRecording);
                s.CheckSending();
            }
        }
        finally { hold.Release(); }
        s.AwaitEnd();
        Assert.AreEqual(full ? RecordingFailureKind.WriteFailed : RecordingFailureKind.Overflow, s.Handle.SaveFailure?.Kind);
        Assert.IsFalse(File.Exists(Path.Combine(s.Folder, Marker)));
        s.Rig.Pump(12);
        s.CheckSending();
    }

    [TestMethod]
    public void Condition5_PartlyRenamedSessionSurvivesRestart()
    {
        using var s = new Session();
        s.Disk.FailSecondRename = true;
        s.Record();
        s.Rig.Pump(6);
        s.Ui.StopRecording();
        s.AwaitEnd();
        Assert.AreEqual(RecordingFailureKind.FinalizeFailed, s.Handle.SaveFailure?.Kind);
        Assert.IsFalse(File.Exists(Path.Combine(s.Folder, Marker)));
        Assert.AreEqual(1, Directory.GetFiles(s.Folder, "*.wav").Length);
        Assert.AreEqual(3, Directory.GetFiles(s.Folder, "*.part").Length);
        var prior = Directory.GetFiles(s.Folder).ToDictionary(path => path, File.ReadAllBytes);
        Assert.ThrowsExactly<FileNotFoundException>(() => RecordingCheck.Analyze(s.Folder));
        s.Ui.StopAll();
        Until(() => !s.Rig.S.IsStopping);
        using var restart = new Session(parent: s.Root.FullName);
        restart.Record();
        restart.Rig.Pump(3);
        restart.Finish();
        Assert.IsTrue(restart.Folder == s.Folder + "_01");
        restart.CheckAudio(3, (k, i) => Tone(Frequencies[k], i));
        foreach (var (path, bytes) in prior) CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        Assert.IsFalse(File.Exists(Path.Combine(s.Folder, Marker)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Conditions5And6_FiveSecondDeadlineBlocksReentryUntilWriterExits(bool overflow)
    {
        using var s = new Session();
        var hold = new StopHold();
        s.Disk.FirstWrite = hold.Visit;
        s.Ui.RecordingCapacityBlocks = 4;
        s.Record();
        var original = s.Handle;
        var r = s.Rig;
        try
        {
            r.Pump(2);
            hold.AwaitEntered();
            if (overflow)
            {
                r.Pump(6);
                Assert.AreEqual(RecordingFailureKind.Overflow, original.FailureKind);
            }
            else s.Ui.StopRecording();
            Until(() => r.S.IsStoppingRecording);
            r.AdvanceClock(4999);
            Assert.AreEqual(AppMode.Sending, r.S.Mode);
            r.AdvanceClock(1);
            Assert.AreEqual(AppMode.Error, r.S.Mode);
            const int timeout = unchecked((int)0x800705B4);
            Assert.AreEqual(timeout, r.S.ErrorCode);
            Assert.AreEqual(new StopResult(StopOutcome.Unconfirmed, timeout), s.Ui.GetStopResult(original));
            Until(() => !r.S.IsStopping);
            s.Ui.ReturnToStoppedFromError();
            s.Ui.StartSend();
            r.Idle();
            r.Timers.Last().AwaitIdle();
            Assert.AreEqual(AppMode.Sending, r.S.Mode);
            Assert.IsFalse(r.S.CanStartRecording);
            s.Ui.StartRecording();
            Assert.AreSame(original, s.Handle);
        }
        finally { hold.Release(); }
        Until(() => r.S.CanStartRecording);
        s.Record();
        Assert.AreNotSame(original, s.Handle);
        r.Timers.Last().Step();
        s.Finish();
        Assert.AreEqual(480L, RecordingCheck.Analyze(s.Folder).TotalSamples);
    }

    [TestMethod]
    public void Condition7_FifteenMinutesWithNoSkipsDriftOrAudioThreadAllocations()
    {
        using var s = new Session();
        s.Disk.SkipSilentWrites = true;
        s.Record();
        var timer = s.Rig.Timer;
        var inputs = s.Rig.Inputs.ToArray();
        var outputs = s.Rig.Outputs.ToArray();
        float[] silent = new float[Frames], drain = new float[Frames];
        float[] pulse = Enumerable.Range(0, Frames).Select(i => Tone(1000, i)).ToArray();
        long baseline = 0;
        for (int b = 0; b < 90000; b++)
        {
            // 先読み1ブロック。最初の Feed は無音を2個積む。
            var signal = b is >= 9 and < 19 or >= 89979 and < 89989 ? pulse : silent;
            foreach (var port in inputs) port.Feed(signal);
            timer.Step();
            foreach (var port in outputs) port.Queue.Read(drain);
            if (b == 999) baseline = timer.Allocated;
            // 仮想時計だけを調整し、実時間より速い投入で書き込みを追い越さない。
            if (b % 256 == 255) Until(() => s.Disk.MasterBlocks >= b);
        }
        Assert.AreEqual(0L, timer.Allocated - baseline);
        Assert.AreEqual(0L, s.Rig.Engine.Status.SkippedBlocks);
        s.Finish();
        Assert.AreEqual(90000, s.Disk.MasterBlocks);
        var report = RecordingCheck.Analyze(s.Folder);
        Assert.AreEqual("pass", report.Result);
        Assert.AreEqual(0L, report.SkippedBlocks);
        Assert.AreEqual(4, report.Tracks.Length);
        foreach (var track in report.Tracks)
        {
            Assert.AreEqual(43200000L, track.TotalSamples);
            Assert.AreEqual(4800L, track.StartSample);
            Assert.AreEqual(43190400L, track.EndSample);
            Assert.AreEqual(0L, track.MaxDriftSamples);
        }
    }
}
