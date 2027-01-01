using HwSoundMix.Recording;
using static HwSoundMix.M4.Acceptance.Tests.FiveAppsRig;
using static HwSoundMix.M4.Acceptance.Tests.RecordingRig;
using static HwSoundMix.M4.Acceptance.Tests.Signals;

namespace HwSoundMix.M4.Acceptance.Tests;

// docs/specs/m4-recording.md の「機器を使わない確認条件」3〜6。合成と画面の制御をつないで確かめる。
[TestClass]
public sealed class RecordingTests
{
    private const int Block = MixFormat.BlockFrames;
    private const int Sources = AppCount + 1;
    private const int DiskFull = unchecked((int)0x80070070);

    public TestContext TestContext { get; set; } = null!;

    // 渡した音の、指定した位置からの1区間。startがnullなら無音。
    private readonly record struct Part(int? Start, int Frames);

    private static float[] Sound(int source, params Part[] parts) =>
        [.. parts.SelectMany(p => Enumerable.Range(0, p.Frames)
            .Select(n => p.Start is int start ? Tones[source][(start + n) % MixFormat.SampleRate] : 0f))];

    private static short[] ToInt16(float[] samples)
    {
        var result = new short[samples.Length];
        SampleConverter.ToInt16(samples, result);
        return result;
    }

    // 音源別は渡した音そのもの、全体はその均等な和と、全サンプルで一致する。
    private static void AssertRecorded(short[][] files, Func<int, float[]> expected)
    {
        float[][] stems = [.. Enumerable.Range(0, Sources).Select(expected)];
        var sum = new float[stems[0].Length];
        for (int s = 0; s < Sources; s++)
        {
            Assert.IsTrue(files[s + 1].AsSpan().SequenceEqual(ToInt16(stems[s])), WavNames[s + 1]);
            for (int n = 0; n < sum.Length; n++) sum[n] += stems[s][n];
        }
        Assert.IsTrue(files[0].AsSpan().SequenceEqual(ToInt16(sum)), WavNames[0]);
    }

    private static Part Blocks(int from, int count) => new(from * Block, count * Block);
    private static Part Silent(int count) => new(null, count * Block);

    [TestMethod]
    public void Cond03_RoutesDoNotChangeRecordedSound()
    {
        using var r = new RecordingRig();
        r.StartSendingAndRecording();
        r.Rig.Pump(10);
        int mic = r.Rig.Source(MicId).Id, app = r.Rig.Source(AppId(1)).Id, ear = r.Rig.Destination(EarId).Id;
        r.Ui.SetCellMute(mic, ear, true);
        r.Ui.SetRowMute(app, true);
        r.Ui.SetColumnMute(ear, true);
        r.Ui.SetColumnMute(r.Rig.Destination(VirtualId(1)).Id, true);
        r.Ui.SetCellVolume(r.Rig.Source(AppId(2)).Id, r.Rig.Destination(VirtualId(3)).Id, 30);
        r.Rig.Idle();
        r.Rig.Pump(20);
        Assert.IsTrue(r.Rig.Recorded(EarId)[^Block..].All(x => x == 0), "経路のミュートが効いていません");
        r.Ui.SetRowMute(app, false);
        r.Rig.Idle();
        r.Rig.Pump(10);
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();

        AssertRecorded(r.ReadComplete(r.Last, 40), s => Sound(s, Blocks(10, 40)));
    }

    [TestMethod]
    public void Cond03_LostSourceIsPaddedWithSilence()
    {
        using var r = new RecordingRig();
        r.StartSendingAndRecording();
        r.Rig.Pump(10);
        r.Rig[AppId(2)].State = CaptureState.Lost;
        r.Rig.Poll();
        r.Rig.Idle();
        Assert.AreEqual(CaptureState.Lost, r.Rig.Source(AppId(2)).RuntimeState);
        r.Rig.Pump(20);
        Assert.IsTrue(r.S.IsRecording);
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();

        AssertRecorded(r.ReadComplete(r.Last, 30),
            s => s == 2 ? Sound(s, Blocks(10, 10), Silent(20)) : Sound(s, Blocks(10, 30)));
    }

    [TestMethod]
    public void Cond03_SkippedBlocksKeepEveryTrackAligned()
    {
        using var r = new RecordingRig();
        r.StartSendingAndRecording();
        r.Rig.Pump(10);
        r.Rig.Timer.LateTicks = 50;
        r.Rig.Pump(1);
        // 遅れを検出したブロックでは、たまった音を捨てる。次からは捨てた後の音が続く。
        int resumed = r.Rig[MicId].Fed;
        Assert.IsTrue(r.Rig.Inputs.All(p => p.Fed == resumed));
        r.Rig.Pump(10);
        Assert.AreEqual(5, r.Rig.Engine.Status.SkippedBlocks);
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();

        short[][] files = r.ReadComplete(r.Last, blocks: 26, skipped: 5);
        AssertRecorded(files, s => Sound(s, Blocks(10, 10), Silent(6), new Part(resumed, 10 * Block)));
        TestContext.WriteLine($"全{files.Length}ファイル {files[0].Length}サンプル、欠番5ブロック、ずれ0サンプル");
    }

    [TestMethod]
    public void Cond03_AddedSourceDoesNotJoinEvenInReusedSlot()
    {
        using var r = new RecordingRig();
        r.StartSendingAndRecording();
        r.Rig.Pump(10);
        // マイクの行を消し、空いた場所に別のマイクを入れる。
        r.Ui.RemoveSource(r.Rig.Source(MicId).Id);
        r.Rig.Idle();
        r.Rig.Waves["m2"] = Tones[^1];
        Ok(r.Ui.AddMicrophoneSource(Mic(2)));
        r.Rig.Idle();
        Assert.AreEqual(CaptureState.Running, r.Rig.Source("m2").RuntimeState);
        r.Rig.Pump(20);
        Assert.IsGreaterThan(0, r.Rig["m2"].Fed);
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();

        AssertRecorded(r.ReadComplete(r.Last, 30),
            s => s == 0 ? Sound(s, Blocks(10, 10), Silent(20)) : Sound(s, Blocks(10, 30)));
    }

    [TestMethod]
    public void Cond04_StopRecordingKeepsSending()
    {
        using var r = new RecordingRig();
        Assert.IsFalse(r.S.CanStartRecording);
        r.Rig.Start();
        r.Rig.Pump(10);
        Assert.IsTrue(r.S is { CanStartRecording: true, IsRecording: false, CanStopRecording: false });
        Assert.AreEqual(r.Parent, r.S.RecordingDirectory);
        r.Record();
        Assert.IsTrue(r.S is { CanStartRecording: false, IsRecording: true, CanStopRecording: true });
        r.Ui.StartRecording(); // 重ねて始めない
        Assert.HasCount(1, r.Handles);
        r.Rig.Pump(30);
        r.Ui.StopRecording();
        r.Rig.Pump(20);
        r.AwaitRecordingEnded();

        AssertRecorded(r.ReadComplete(r.Last, 30), s => Sound(s, Blocks(10, 30)));
        r.Rig.Pump(10);
        r.AssertSendingUninterrupted();
        Assert.IsNull(r.S.Notice);
        Assert.IsTrue(r.S.CanStartRecording);
        Assert.IsEmpty(r.CloseAndReadRecordingLog());
    }

    [TestMethod]
    public void Cond04_StopAllCompletesRecordingAndStopsEverything()
    {
        using var r = new RecordingRig();
        r.StartSendingAndRecording();
        r.Rig.Pump(30);
        r.Ui.StopAll();
        r.Ui.WaitForIdleTasksAsync().Wait(Watchdog);

        Assert.IsTrue(r.S is { Mode: AppMode.Stopped, IsStopping: false, IsRecording: false, IsStoppingRecording: false });
        Assert.IsTrue(r.Rig.Ports.All(p => p is { Stops: 1, Disposals: 1 }));
        AssertRecorded(r.ReadComplete(r.Last, 30), s => Sound(s, Blocks(10, 30)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Cond04_StopDuringCopyKeepsTheAdmittedBlock(bool stopAll)
    {
        using var r = new RecordingRig();
        var hold = new StopHold();
        int copies = 0;
        Thread? waiting = null;
        r.OnCreated = handle =>
        {
            handle.OnBeforeEnqueueForTests = () => { if (++copies == 5) hold.Visit(); };
            handle.OnBeforeWaitForTransfersForTests = () => Volatile.Write(ref waiting, Thread.CurrentThread);
        };
        r.StartSendingAndRecording();
        r.Rig.Pump(4);
        r.Rig.FeedInputs();
        r.Rig.Timer.StepWithoutWaiting();
        hold.AwaitEntered();
        try
        {
            if (stopAll) r.Ui.StopAll();
            else r.Ui.StopRecording();
            // 停止側がコピーの完了を待つところまで進めてから、まだ確定していないことを確かめる。
            WaitFor(() => r.Files.StillOpen == WavNames.Length, "未完ファイルの作成");
            WaitFor(() => Volatile.Read(ref waiting) is { } t && t.ThreadState.HasFlag(ThreadState.WaitSleepJoin),
                "コピー完了の待機開始");
            Assert.IsTrue(r.S.IsStoppingRecording);
            CollectionAssert.AreEqual(WavNames.Select(n => n + ".part").ToArray(), r.FileNames(r.Last));
        }
        finally
        {
            hold.Release();
        }
        r.AwaitRecordingEnded();
        if (stopAll) r.Ui.WaitForIdleTasksAsync().Wait(Watchdog);

        AssertRecorded(r.ReadComplete(r.Last, 5), s => Sound(s, Blocks(10, 5)));
        Assert.AreEqual(stopAll ? AppMode.Stopped : AppMode.Sending, r.S.Mode);
    }

    // 入力を読んだ後に録音を始めても、そのブロックは入れず、次のブロックから入れる。
    [TestMethod]
    public void Cond03_RecordingStartsFromTheNextBlock()
    {
        using var r = new RecordingRig();
        var hold = new StopHold();
        r.Rig.Start();
        r.Rig.Pump(10);
        r.Rig.Engine.OnAfterReadInputsForTests = hold.Visit;
        r.Rig.FeedInputs();
        r.Rig.Timer.StepWithoutWaiting();
        hold.AwaitEntered();
        try
        {
            r.Record();
            Assert.IsTrue(r.S.IsRecording);
        }
        finally
        {
            r.Rig.Engine.OnAfterReadInputsForTests = null;
            hold.Release();
        }
        r.Rig.Timer.AwaitIdle();
        r.Rig.ReadOutputs();
        r.Rig.Pump(5);
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();

        AssertRecorded(r.ReadComplete(r.Last, 5), s => Sound(s, Blocks(11, 5)));
        r.AssertSendingUninterrupted();
    }

    // アプリの終了開始後と、電源通知を登録できないときは、新しい録音だけを断る。
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Cond04_PowerBlockRefusesNewRecordingButCompletesCurrentOne(bool shutdown)
    {
        using var r = new RecordingRig();
        r.StartSendingAndRecording();
        r.Rig.Pump(4);
        if (shutdown) r.Ui.BeginShutdown();
        else r.Ui.SetPowerNotificationRegistrationFailed("電源通知を登録できません");
        Assert.IsTrue(r.S is { IsRecording: true, CanStopRecording: true, CanStartRecording: false });
        r.Rig.Pump(4);
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();
        AssertRecorded(r.ReadComplete(r.Last, 8), s => Sound(s, Blocks(10, 8)));

        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        Assert.IsFalse(r.S.CanStartRecording);
        r.Ui.StartRecording();
        Assert.HasCount(1, r.Handles);
        Assert.IsFalse(r.S.IsRecording);
        if (shutdown) return;
        Assert.AreEqual("電源通知を登録できません", r.S.Notice);
        r.Ui.SetPowerNotificationRegistered();
        Assert.IsTrue(r.S.CanStartRecording);
        r.Record();
    }

    [TestMethod]
    public void Cond05_OverflowStopsOnlyRecording()
    {
        using var r = new RecordingRig(capacity: 4);
        using var release = new ManualResetEventSlim();
        r.Files.Before = (step, _) => { if (step == FileStep.Write) release.Wait(Watchdog); };
        r.StartSendingAndRecording();
        r.Rig.Pump(2);
        long before = r.Rig.Timer.Allocated;
        r.Rig.Pump(4); // 5ブロック目であふれる
        long allocated = r.Rig.Timer.Allocated - before;
        WaitFor(() => r.S.IsStoppingRecording, "あふれによる停止開始");
        r.Rig.Pump(10); // 書き込みが止まったままでも、合成と送信は進む
        release.Set();
        r.AwaitRecordingEnded();

        TestContext.WriteLine($"あふれを含む4ブロックの割り当て: {allocated}バイト");
        Assert.AreEqual(0L, allocated);
        r.AssertIncomplete(r.Last);
        AssertOnlyRecordingFailed(r);
        CollectionAssert.AreEqual(new[] { "Recording|SaveFailed|Overflow|0x00000000|Sending" }, r.CloseAndReadRecordingLog());
    }

    [TestMethod]
    public void Cond05_DiskFullStopsOnlyRecording()
    {
        using var r = new RecordingRig();
        int writes = 0;
        r.Files.Before = (step, _) =>
        {
            if (step == FileStep.Write && ++writes > 30) throw new IOException($"{r.Parent} is full", DiskFull);
        };
        r.StartSendingAndRecording();
        r.Rig.Pump(20);
        r.AwaitRecordingEnded(); // 停止を押さなくても終わる

        r.AssertIncomplete(r.Last);
        AssertOnlyRecordingFailed(r);
        CollectionAssert.AreEqual(new[] { "Recording|SaveFailed|WriteFailed|0x80070070|Sending" }, r.CloseAndReadRecordingLog());
    }

    // 送信と耳は途切れず、利用者に知らせ、次の録音を始められる。
    private static void AssertOnlyRecordingFailed(RecordingRig r)
    {
        r.Rig.Pump(10);
        r.AssertSendingUninterrupted();
        Assert.AreEqual(FailedNotice + "。送信とモニター出力は継続中です。", r.S.Notice);
        LiveRecordingHandle failed = r.Last;
        string[] kept = r.FileNames(failed);

        r.Files.Before = null;
        int from = r.Rig.Blocks;
        r.Record();
        Assert.IsNull(r.S.Notice);
        r.Rig.Pump(4);
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();
        AssertRecorded(r.ReadComplete(r.Last, 4), s => Sound(s, Blocks(from, 4)));
        Assert.AreEqual(failed.SessionDirectory + "_01", r.Last.SessionDirectory);
        CollectionAssert.AreEqual(kept, r.FileNames(failed));
        r.AssertSendingUninterrupted();
    }

    [TestMethod]
    public void Cond05_UnusableFolderStopsOnlyRecording()
    {
        using var r = new RecordingRig();
        r.Ui.StartCheck();
        r.Rig.Idle();
        r.Ui.SetRecordingDirectory(Path.Combine(r.Parent, "missing"));
        r.Ui.StartRecording();
        r.AwaitRecordingEnded();
        Assert.AreEqual(AppMode.Checking, r.S.Mode);
        Assert.AreEqual(FailedNotice + "。モニター出力は継続中です。", r.S.Notice);

        // 録音コアが開始を拒んだ場合も同じ。
        r.Ui.SetRecordingDirectory(r.Parent);
        r.Ui.RecordingCapacityBlocks = 0;
        r.Ui.StartRecording();
        r.AwaitRecordingEnded();
        Assert.AreEqual(AppMode.Checking, r.S.Mode);
        Assert.AreEqual(FailedNotice + "。モニター出力は継続中です。", r.S.Notice);
        Assert.HasCount(2, r.Handles);
        string[] log = r.CloseAndReadRecordingLog();
        Assert.HasCount(2, log);
        Assert.IsTrue(log.All(l => l.StartsWith("Recording|SaveFailed|CreateFailed|0x8", StringComparison.Ordinal)
            || l.StartsWith("Recording|SaveFailed|CreateFailed|0x0", StringComparison.Ordinal)), string.Join(",", log));
    }

    [TestMethod]
    public void Cond05_ExceptionWhileCopyingStopsOnlyRecording()
    {
        using var r = new RecordingRig();
        int copies = 0;
        r.OnCreated = handle => handle.OnBeforeEnqueueForTests =
            () => { if (++copies == 3) throw new InvalidOperationException(); };
        r.StartSendingAndRecording();
        r.Rig.Pump(10);
        r.AwaitRecordingEnded();
        r.AssertIncomplete(r.Last); // 欠けたブロックのある録音を、完了にしない
        r.AssertSendingUninterrupted();
        CollectionAssert.AreEqual(new[] { "Recording|SaveFailed|InvalidBlock|0x00000000|Sending" }, r.CloseAndReadRecordingLog());
    }

    [TestMethod]
    public void Cond05_StuckWriterAfterOverflowBecomesErrorAfterFiveSeconds()
    {
        using var r = new RecordingRig(capacity: 2);
        using var release = new ManualResetEventSlim();
        r.Files.Before = (step, _) => { if (step == FileStep.Write) release.Wait(Watchdog); };
        try
        {
            r.StartSendingAndRecording();
            r.Rig.Pump(4);
            WaitFor(() => r.S.IsStoppingRecording, "あふれによる停止開始");
            AssertUnconfirmedAfterFiveSeconds(r);
            AssertBlockedUntilConfirmed(r, release);
        }
        finally
        {
            release.Set();
        }
        CollectionAssert.AreEqual(new[] { "Recording|TimedOut|Overflow|0x800705B4|Sending" }, r.CloseAndReadRecordingLog());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Cond06_StuckStopBecomesErrorAndBlocksNextRecording(bool handleTimesOutFirst)
    {
        using var r = new RecordingRig();
        using var release = new ManualResetEventSlim();
        r.Files.Before = (step, _) => { if (step == FileStep.Flush) release.Wait(Watchdog); };
        if (handleTimesOutFirst) r.OnCreated = handle => handle.StopTimeout = TimeSpan.FromMilliseconds(100);
        try
        {
            r.StartSendingAndRecording();
            r.Rig.Pump(4);
            r.Ui.StopRecording();
            if (handleTimesOutFirst) WaitFor(() => r.S.Mode == AppMode.Error, "録音側の時間切れ");
            else AssertUnconfirmedAfterFiveSeconds(r);
            AssertBlockedUntilConfirmed(r, release);
        }
        finally
        {
            release.Set();
        }
    }

    private static void AssertUnconfirmedAfterFiveSeconds(RecordingRig r)
    {
        r.Rig.AdvanceClock(4_999);
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        r.Rig.AdvanceClock(1);
        Assert.AreEqual(AppMode.Error, r.S.Mode);
    }

    private static void AssertBlockedUntilConfirmed(RecordingRig r, ManualResetEventSlim release)
    {
        LiveRecordingHandle stuck = r.Last;
        Assert.AreEqual(TimeoutCode, r.S.ErrorCode);
        Assert.Contains("録音の終了と保存結果を確認できません", r.S.ErrorMessage!);
        Assert.AreEqual(new StopResult(StopOutcome.Unconfirmed, TimeoutCode), r.Ui.GetStopResult(stuck));

        // 停止中に戻して送信を再開しても、書込スレッドの終了を確かめるまでは録音できない。
        WaitFor(() => !r.S.IsStopping, "全体の停止");
        r.OnCreated = null;
        r.Ui.ReturnToStoppedFromError();
        r.Ui.StartSend();
        r.Rig.Idle();
        r.Rig.Timers.Last().AwaitIdle();
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        Assert.IsFalse(r.S.CanStartRecording);
        r.Ui.StartRecording();
        Assert.HasCount(1, r.Handles);
        Assert.Contains("前の録音の終了を確認できない", r.S.Notice!);

        release.Set();
        WaitFor(() => r.S.CanStartRecording, "書込スレッドの終了");
        r.Ui.CheckMonitorNow();
        Assert.IsNull(r.S.Notice);
        r.Record();
        r.Rig.Timers.Last().Step();
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();
        Assert.IsTrue(RecordingSessionInspector.IsCompleteSession(r.Last.SessionDirectory!));
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
    }

    // 閉じる前に失敗すると、ファイルは開いたまま残る。どちらの失敗でも、以後の録音を断る。
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Cond06_CloseFailureIsWholeErrorAndBlocksNextRecording(bool beforeClose)
    {
        FileStep failing = beforeClose ? FileStep.BeforeClose : FileStep.Close;
        using var r = new RecordingRig();
        r.Files.Before = (step, name) =>
        {
            if (step == failing && name.StartsWith("02_", StringComparison.Ordinal)) throw new IOException("close", DiskFull);
        };
        r.StartSendingAndRecording();
        r.Rig.Pump(4);
        r.Ui.StopRecording();
        WaitFor(() => r.S.Mode == AppMode.Error, "全体エラー");
        Assert.AreEqual(DiskFull, r.S.ErrorCode);
        Assert.Contains("録音の終了と保存結果を確認できません", r.S.ErrorMessage!);
        if (beforeClose) Assert.AreEqual(1, r.Files.StillOpen);
        else r.AssertIncomplete(r.Last);

        r.Files.Before = null;
        WaitFor(() => !r.S.IsStopping, "全体の停止");
        r.Ui.ReturnToStoppedFromError();
        r.Ui.StartSend();
        r.Rig.Idle();
        r.Rig.Timers.Last().AwaitIdle();
        for (int i = 0; i < 3; i++) r.Ui.CheckMonitorNow();
        Assert.AreEqual(AppMode.Sending, r.S.Mode);
        Assert.IsFalse(r.S.CanStartRecording);
        r.Ui.StartRecording();
        Assert.HasCount(1, r.Handles);
        Assert.Contains("前の録音の終了を確認できない", r.S.Notice!);
        r.Ui.CheckMonitorNow();
        Assert.Contains("アプリを開き直してください", r.S.Notice!);
        CollectionAssert.AreEqual(new[] { "Recording|StopFailed|None|0x80070070|Sending" }, r.CloseAndReadRecordingLog());
    }

    [TestMethod]
    public void Cond06_LateRequestFromOldRecordingIsIgnored()
    {
        using var r = new RecordingRig();
        r.StartSendingAndRecording();
        r.Ui.StopRecording();
        r.AwaitRecordingEnded();
        LiveRecordingHandle old = r.Last;
        r.Record();
        old.StopRequest!(RecordingFailureKind.Overflow);
        r.Ui.CheckMonitorNow();
        Assert.IsTrue(r.S.IsRecording);
        r.Rig.Pump(4);

        r.Last.StopRequest!(RecordingFailureKind.Overflow);
        old.StopRequest!(RecordingFailureKind.Overflow); // 監視が読む前に重なっても、新しい合図を巻き戻さない
        r.Ui.CheckMonitorNow();
        Assert.IsFalse(r.S.IsRecording);
        r.AwaitRecordingEnded();
        r.ReadComplete(r.Last, 4);
    }

    // 後始末に時間がかかっても、その間のミュートは送信に届く。
    [TestMethod]
    public void MuteWorksWhileRecordingIsFinishing()
    {
        using var r = new RecordingRig();
        using var release = new ManualResetEventSlim();
        r.Files.Before = (step, _) => { if (step == FileStep.Flush) release.Wait(Watchdog); };
        try
        {
            r.StartSendingAndRecording();
            r.Rig.Pump(4);
            r.Ui.StopRecording();
            r.Ui.SetColumnMute(r.Rig.Destination(VirtualId(1)).Id, true);
            WaitFor(() =>
            {
                r.Rig.Pump(1);
                return r.Rig.Recorded(VirtualId(1))[^Block..].All(x => x == 0);
            }, "録音の後始末中のミュート");
            Assert.IsTrue(r.S.IsStoppingRecording);
        }
        finally
        {
            release.Set();
        }
        r.AwaitRecordingEnded();
        r.ReadComplete(r.Last, 4);
    }

    private sealed class ThrowingSink : IMixRecordingSink
    {
        public int Calls;
        public void OnBlock(long blockIndex, ReadOnlySpan<float> inputBuffer, ReadOnlySpan<int> sourceGenerations)
        {
            Calls++;
            throw new InvalidOperationException();
        }
    }

    [TestMethod]
    public void ThrowingSinkIsDetachedWithoutStoppingEngine()
    {
        using var r = new RecordingRig();
        r.Rig.Start();
        var sink = new ThrowingSink();
        r.Rig.Engine.SetRecordingSink(sink);
        r.Rig.Engine.ClearRecordingSink(new ThrowingSink()); // 別の録音の渡し先は外さない
        r.Rig.Pump(5);
        Assert.AreEqual(1, sink.Calls);
        r.AssertSendingUninterrupted();
    }

    [TestMethod]
    public void RecordingStartsOnlyWhenItCanBeUseful()
    {
        using var r = new RecordingRig();
        void AssertNotStarted(string? notice)
        {
            Assert.IsFalse(r.S.CanStartRecording);
            r.Ui.StartRecording();
            Assert.IsEmpty(r.Handles);
            Assert.IsFalse(r.S.IsRecording);
            if (notice is not null) Assert.Contains(notice, r.S.Notice!);
        }

        AssertNotStarted(null); // 停止中
        r.Ui.StartPreview();
        r.Rig.Idle();
        Assert.AreEqual(AppMode.Preview, r.S.Mode);
        AssertNotStarted(null);
        r.Ui.StopAll();
        r.Ui.WaitForIdleTasksAsync().Wait(Watchdog);

        r.Ui.SetRecordingDirectory(" ");
        Assert.IsNull(r.S.RecordingDirectory);
        r.Ui.StartCheck();
        r.Rig.Idle();
        AssertNotStarted("保存先を設定");
        r.Ui.SetRecordingDirectory("relative");
        Assert.IsNull(r.S.RecordingDirectory);
        Assert.Contains("保存先は", r.S.Notice!);

        r.Ui.SetRecordingDirectory(r.Parent);
        Assert.IsNull(r.S.Notice);
        Assert.IsTrue(r.S.CanStartRecording);
        foreach (string id in SourceIds.Take(Sources)) r.Ui.RemoveSource(r.Rig.Source(id).Id);
        r.Rig.Idle();
        Assert.AreEqual(AppMode.Checking, r.S.Mode);
        AssertNotStarted("取得中の音源がない");
        Assert.IsEmpty(Directory.GetFileSystemEntries(r.Parent));
        Ok(r.Ui.AddMicrophoneSource(Mic(1)));
        r.Rig.Idle();
        r.Ui.CheckMonitorNow();
        Assert.IsNull(r.S.Notice);
        Assert.IsTrue(r.S.CanStartRecording);
    }

    // 録音の通知は、直した時点で消す。別の通知は消さない。
    [TestMethod]
    public void RecordingNoticeIsClearedOnlyWhenResolved()
    {
        using var r = new RecordingRig();
        r.Rig.Start();
        r.Ui.SetRecordingDirectory(null);
        r.Ui.StartRecording();
        Assert.Contains("保存先を設定", r.S.Notice!);
        r.Ui.SetRecordingDirectory("relative");
        Assert.Contains("保存先は", r.S.Notice!);
        r.Ui.SetRecordingDirectory(null);
        Assert.IsNull(r.S.Notice);
        r.Ui.StartRecording();
        r.Ui.SetRecordingDirectory(r.Parent);
        Assert.IsNull(r.S.Notice);

        r.Ui.AddMicrophoneSource(Mic(1));
        string other = r.S.Notice!;
        Assert.Contains("すでに追加", other);
        r.Ui.SetRecordingDirectory(r.Parent);
        r.Record();
        r.Ui.CheckMonitorNow();
        Assert.AreEqual(other, r.S.Notice);
    }

    // 保存に失敗した後の案内は、いま続いている出力だけを挙げる。
    [TestMethod]
    public void SaveFailureNoticeFollowsActualOutputs()
    {
        using var r = new RecordingRig();
        r.Rig.Start();
        r.Ui.ClearMonitorDevice(r.Rig.Destination(EarId).Id);
        r.Rig.Idle();
        r.Ui.SetRecordingDirectory(Path.Combine(r.Parent, "missing"));
        r.Ui.StartRecording();
        r.AwaitRecordingEnded();
        Assert.AreEqual(FailedNotice + "。送信は継続中です。", r.S.Notice);

        Ok(r.Ui.ReselectDestination(r.S.Destinations.Single(d => d.Kind == DestinationKind.Ear).Id, Ear(1)));
        r.Rig.Idle();
        r.Ui.StartRecording();
        r.AwaitRecordingEnded();
        Assert.AreEqual(FailedNotice + "。送信とモニター出力は継続中です。", r.S.Notice);

        // 後から出力が失われれば、案内も変わる。
        foreach (Port output in r.Rig.Outputs) output.State = CaptureState.Lost;
        r.Rig.Poll();
        r.Rig.Idle();
        Assert.AreEqual(FailedNotice + "。", r.S.Notice);
    }
}
