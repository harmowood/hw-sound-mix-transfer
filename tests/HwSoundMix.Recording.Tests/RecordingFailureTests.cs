using System.Diagnostics;
using static HwSoundMix.Recording.Tests.Sessions;
using static HwSoundMix.Recording.Tests.Signals;

namespace HwSoundMix.Recording.Tests;

// 条件5（あふれ、I/O例外、書込スレッドの保留、途中までの名前の変更）と、停止の順序。
[TestClass]
public sealed class RecordingFailureTests
{
    private const int DiskFull = unchecked((int)0x80070070);
    private static readonly float[] Loud = [.. Enumerable.Repeat(0.25f, 3 * Block)];
    private static readonly string[] PartFiles = [.. ThreeTrackFiles.Select(f => f + ".part")];

    [TestMethod]
    public void Cond05_SlowWriterOverflowsWithoutBlockingAudio()
    {
        using var temp = new TempFolder();
        using var release = new ManualResetEventSlim();
        var files = new FaultFileSystem((op, _) => { if (op == FileOp.Write) release.Wait(Watchdog); });
        var requests = new List<(RecordingFailureKind Kind, int Thread)>();
        using RecordingSessionCore session = Start(temp.FullPath, files,
            kind => requests.Add((kind, Environment.CurrentManagedThreadId)), capacity: 4);

        // 書き込みは止まったまま。音声側は待たされず、満杯になった呼び出しの中で停止を要求する。
        int accepted = 0;
        while (session.TryEnqueueBlock(accepted, Loud))
            accepted++;
        Assert.AreEqual(4, accepted);
        Assert.IsFalse(release.IsSet);
        CollectionAssert.AreEqual(
            new[] { (RecordingFailureKind.Overflow, Environment.CurrentManagedThreadId) }, requests);
        Assert.IsFalse(session.TryEnqueueBlock(100, Loud));

        release.Set();
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.SaveFailed, report.Outcome);
        Assert.AreEqual(RecordingFailureKind.Overflow, report.Failure);
        Assert.HasCount(1, requests);
        AssertIncomplete(session, files, PartFiles);

        // あふれる前に受け付けた音は、未完ファイルから取り出せる。
        Assert.AreEqual(4, report.Stats!.Value.TotalBlocks);
        foreach (string part in PartFiles)
            Assert.HasCount(4 * Block, Wav.Read(Path.Combine(session.SessionDirectory!, part)));
    }

    [TestMethod]
    [DataRow(FileOp.Write)]
    [DataRow(FileOp.Flush)]
    public void Cond05_DiskFullIsSaveFailure(FileOp failing)
    {
        using var temp = new TempFolder();
        int writes = 0;
        var files = new FaultFileSystem((op, _) =>
        {
            if (op == failing && (op != FileOp.Write || ++writes > 10))
                throw new IOException("disk full", DiskFull);
        });
        using var requested = new ManualResetEventSlim();
        using RecordingSessionCore session = Start(temp.FullPath, files, _ => requested.Set());

        for (int b = 0; b < 20; b++)
            session.TryEnqueueBlock(b, Loud);
        if (failing == FileOp.Write)
        {
            // 書込スレッドからも停止を要求し、Stopを待たずにファイルを閉じる。
            Assert.IsTrue(requested.Wait(Watchdog));
            WaitFor(() => session.IsWriterFinished, "書込スレッドの終了");
            Assert.AreEqual(0, files.StillOpen);
            Assert.IsFalse(session.TryEnqueueBlock(100, Loud));
        }

        bool waited = false;
        RecordingStopReport report = session.Stop(() => waited = true, Watchdog);
        Assert.IsTrue(waited);
        Assert.AreEqual(RecordingStopOutcome.SaveFailed, report.Outcome);
        Assert.AreEqual(failing == FileOp.Write ? RecordingFailureKind.WriteFailed : RecordingFailureKind.FinalizeFailed,
            report.Failure);
        Assert.AreEqual(DiskFull, report.ErrorCode);
        AssertIncomplete(session, files, PartFiles);
    }

    [TestMethod]
    public void Cond05_StuckWriterTimesOutAndCanBeConfirmedLater()
    {
        using var temp = new TempFolder();
        using var release = new ManualResetEventSlim();
        var files = new FaultFileSystem((op, _) => { if (op == FileOp.Write) release.Wait(Watchdog); });
        int requests = 0;
        using RecordingSessionCore session = Start(temp.FullPath, files,
            kind => { if (kind == RecordingFailureKind.Overflow) requests++; }, capacity: 2);
        try
        {
            int accepted = 0;
            while (session.TryEnqueueBlock(accepted, Loud))
                accepted++;
            Assert.AreEqual(1, requests, "後始末を待たずに停止を要求する");

            long started = Stopwatch.GetTimestamp();
            RecordingStopReport report = session.Stop(timeout: TimeSpan.FromMilliseconds(200));
            Assert.IsLessThan(Watchdog / 2, Stopwatch.GetElapsedTime(started));
            Assert.AreEqual(RecordingStopOutcome.TimedOut, report.Outcome);
            Assert.AreEqual(unchecked((int)0x800705B4), report.ErrorCode);
            Assert.IsNull(report.Stats);
            Assert.IsFalse(session.IsWriterFinished);
        }
        finally
        {
            release.Set();
        }

        Assert.AreEqual(RecordingStopOutcome.SaveFailed, session.Stop(timeout: Watchdog).Outcome);
        Assert.IsTrue(session.IsWriterFinished);
        AssertIncomplete(session, files, PartFiles);
    }

    [TestMethod]
    [DataRow("02_app_AppA.wav", 2)]
    [DataRow("session.complete.json", 4)]
    public void Cond05_PartialRenameStaysIncompleteAndIsNotOverwritten(string failing, int renamed)
    {
        using var temp = new TempFolder();
        var files = new FaultFileSystem((op, name) =>
        {
            if (op == FileOp.Move && name == failing)
                throw new UnauthorizedAccessException("denied");
        });
        string first;
        using (RecordingSessionCore session = Start(temp.FullPath, files))
        {
            Assert.IsTrue(session.TryEnqueueBlock(0, Loud));
            RecordingStopReport report = session.Stop(timeout: Watchdog);
            Assert.AreEqual(RecordingStopOutcome.SaveFailed, report.Outcome);
            Assert.AreEqual(RecordingFailureKind.FinalizeFailed, report.Failure);
            string[] expected = [.. ThreeTrackFiles.Take(renamed), .. PartFiles.Skip(renamed)];
            if (renamed == 4)
                expected = [.. expected, "session.complete.json.tmp"];
            AssertIncomplete(session, files, expected);
            first = session.SessionDirectory!;
        }

        // 同じ秒に始めても別のフォルダになり、未完のセッションは1バイトも変わらない。
        Dictionary<string, string> Snapshot() => Directory.GetFiles(first)
            .ToDictionary(f => f, f => Convert.ToHexString(File.ReadAllBytes(f)));
        Dictionary<string, string> before = Snapshot();
        using (RecordingSessionCore next = Start(temp.FullPath))
        {
            Assert.IsTrue(next.TryEnqueueBlock(0, Loud));
            Assert.AreEqual(RecordingStopOutcome.Succeeded, next.Stop(timeout: Watchdog).Outcome);
            Assert.AreEqual(first + "_01", next.SessionDirectory);
            Assert.IsTrue(RecordingSessionInspector.IsCompleteSession(next.SessionDirectory!));
        }
        CollectionAssert.AreEquivalent(before, Snapshot());
        Assert.IsFalse(RecordingSessionInspector.IsCompleteSession(first));
    }

    [TestMethod]
    [DataRow("01_mic_Mic.wav.part", false)]
    [DataRow("session.complete.json.tmp", false)]
    [DataRow("session.complete.json.tmp", true)]
    public void CloseFailureIsStopFailure(string failing, bool flushFailsToo)
    {
        using var temp = new TempFolder();
        var files = new FaultFileSystem((op, name) =>
        {
            if (name != failing)
                return;
            if (op == FileOp.Close)
                throw new IOException("close", DiskFull);
            if (op == FileOp.Flush && flushFailsToo)
                throw new IOException("flush");
        });
        using RecordingSessionCore session = Start(temp.FullPath, files);
        Assert.IsTrue(session.TryEnqueueBlock(0, Loud));
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.StopFailed, report.Outcome);
        Assert.AreEqual(DiskFull, report.ErrorCode);
        // 1本の失敗で、残りを開いたままにしない。
        AssertIncomplete(session, files, failing.EndsWith(".tmp", StringComparison.Ordinal)
            ? [.. ThreeTrackFiles, failing] : PartFiles);
    }

    // 事前に用意した通知先。割り当ても待機もしない。
    private sealed class PreallocatedSignal
    {
        public int Requests;
        public RecordingFailureKind Kind;

        public void Set(RecordingFailureKind kind)
        {
            Kind = kind;
            Interlocked.Increment(ref Requests);
        }
    }

    [TestMethod]
    public void RejectedBlocksDoNotAllocateOnAudioThread()
    {
        using var temp = new TempFolder();
        using var release = new ManualResetEventSlim();
        var files = new FaultFileSystem((op, _) => { if (op == FileOp.Write) release.Wait(Watchdog); });
        var signal = new PreallocatedSignal();
        using RecordingSessionCore session = Start(temp.FullPath, files, signal.Set, capacity: 4);
        for (int b = 0; b < 4; b++)
            Assert.IsTrue(session.TryEnqueueBlock(b, Loud));

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool overflowAccepted = session.TryEnqueueBlock(4, Loud);
        long overflow = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        int accepted = 0;
        for (int b = 5; b < 1_005; b++)
            if (session.TryEnqueueBlock(b, Loud))
                accepted++;
        long afterClose = GC.GetAllocatedBytesForCurrentThread() - before;
        release.Set();

        Assert.IsFalse(overflowAccepted);
        Assert.AreEqual(RecordingFailureKind.Overflow, signal.Kind);
        Assert.AreEqual(1, signal.Requests);
        Assert.AreEqual(0, accepted);
        Assert.AreEqual(0L, overflow, "あふれた呼び出しの割り当て");
        Assert.AreEqual(0L, afterClose, "受付を閉じた後の割り当て");
    }

    [TestMethod]
    public void CreateFailureRequestsStopAndClosesOpenedFiles()
    {
        using var temp = new TempFolder();
        using var requested = new ManualResetEventSlim();
        var files = new FaultFileSystem((op, name) =>
        {
            if (op == FileOp.Create && name.StartsWith("02_", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("denied");
        });
        using RecordingSessionCore session = Start(temp.FullPath, files,
            kind => { if (kind == RecordingFailureKind.CreateFailed) requested.Set(); });
        Assert.IsTrue(requested.Wait(Watchdog));
        Assert.IsFalse(session.TryEnqueueBlock(0, Loud));
        Assert.AreEqual(RecordingStopOutcome.SaveFailed, session.Stop(timeout: Watchdog).Outcome);
        AssertIncomplete(session, files, PartFiles[..2]);
    }

    [TestMethod]
    public void MissingParentFolderIsNotCreated()
    {
        using var temp = new TempFolder();
        string parent = Path.Combine(temp.FullPath, "missing");
        using RecordingSessionCore session = Start(parent);
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.SaveFailed, report.Outcome);
        Assert.AreEqual(RecordingFailureKind.CreateFailed, report.Failure);
        Assert.IsNull(session.SessionDirectory);
        Assert.IsFalse(Directory.Exists(parent));
    }

    [TestMethod]
    public void StopWaitsForAudioThenDrainsThenFinalizes()
    {
        using var temp = new TempFolder();
        int finalizing = 0;
        var files = new FaultFileSystem((op, _) =>
        {
            if (op is FileOp.Flush or FileOp.Close or FileOp.Move) Interlocked.Increment(ref finalizing);
        });
        using RecordingSessionCore session = Start(temp.FullPath, files);
        for (int b = 0; b < 50; b++)
            Assert.IsTrue(session.TryEnqueueBlock(b, Loud));

        bool rejected = false, untouched = false;
        RecordingStopReport report = session.Stop(() =>
        {
            rejected = !session.TryEnqueueBlock(50, Loud);
            WaitFor(() => session.PendingBlocks == 0, "公開済みブロックの書き込み");
            Thread.Sleep(50); // 早く確定してしまう誤りを見つけるための猶予
            untouched = Volatile.Read(ref finalizing) == 0;
        }, Watchdog);

        Assert.IsTrue(rejected, "待つ前に受付を閉じる");
        Assert.IsTrue(untouched, "音声コピーの完了前に確定しない");
        Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
        Assert.AreEqual(50, report.Stats!.Value.TotalBlocks);
        Assert.AreEqual(report, session.Stop(timeout: Watchdog)); // 何度呼んでも同じ結果
    }

    [TestMethod]
    public void AudioWaitThatHangsOrThrowsIsReported()
    {
        using var temp = new TempFolder();
        using var release = new ManualResetEventSlim();
        using (RecordingSessionCore hanging = Start(temp.FullPath))
        {
            Assert.IsTrue(hanging.TryEnqueueBlock(0, Loud));
            Assert.AreEqual(RecordingStopOutcome.TimedOut,
                hanging.Stop(() => release.Wait(Watchdog), TimeSpan.FromMilliseconds(100)).Outcome);
            release.Set();
            Assert.AreEqual(RecordingStopOutcome.Succeeded, hanging.Stop(timeout: Watchdog).Outcome);
        }

        using RecordingSessionCore throwing = Start(temp.FullPath);
        Assert.IsTrue(throwing.TryEnqueueBlock(0, Loud));
        RecordingStopReport report = throwing.Stop(() => throw new InvalidOperationException(), Watchdog);
        Assert.AreEqual(RecordingStopOutcome.StopFailed, report.Outcome);
        Assert.AreEqual(new InvalidOperationException().HResult, report.ErrorCode);
        CollectionAssert.AreEqual(PartFiles, FileNames(throwing.SessionDirectory!));
    }

    [TestMethod]
    [DataRow(5L, 3 * Block, RecordingFailureKind.NonMonotonicBlock)]
    [DataRow(4L, 3 * Block, RecordingFailureKind.NonMonotonicBlock)]
    [DataRow(-1L, 3 * Block, RecordingFailureKind.InvalidBlock)]
    [DataRow(6L, 3 * Block - 1, RecordingFailureKind.InvalidBlock)]
    public void BadBlockStopsRecording(long index, int length, RecordingFailureKind expected)
    {
        using var temp = new TempFolder();
        var requests = new List<RecordingFailureKind>();
        using RecordingSessionCore session = Start(temp.FullPath, onStop: kind =>
        {
            requests.Add(kind);
            throw new InvalidOperationException("通知先の例外は音声側へ出さない");
        });
        Assert.IsTrue(session.TryEnqueueBlock(5, Loud));
        Assert.IsFalse(session.TryEnqueueBlock(index, Loud.AsSpan(0, length)));
        CollectionAssert.AreEqual(new[] { expected }, requests);
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.SaveFailed, report.Outcome);
        Assert.AreEqual(expected, report.Failure);
        Assert.AreEqual(1, report.Stats!.Value.TotalBlocks);
    }

    [TestMethod]
    [DataRow(10L)]
    [DataRow(long.MaxValue)]
    public void SizeLimitStopsBeforeExceedingIt(long beyond)
    {
        using var temp = new TempFolder();
        using var requested = new ManualResetEventSlim();
        using RecordingSessionCore session = Start(temp.FullPath, maxBlocks: 10,
            onStop: kind => { if (kind == RecordingFailureKind.SizeLimit) requested.Set(); });
        for (int b = 0; b < 10; b++)
            Assert.IsTrue(session.TryEnqueueBlock(b, Loud));
        Assert.IsTrue(session.TryEnqueueBlock(beyond, Loud));
        Assert.IsTrue(requested.Wait(Watchdog));
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.SaveFailed, report.Outcome);
        foreach (string part in PartFiles)
            Assert.HasCount(10 * Block, Wav.Read(Path.Combine(session.SessionDirectory!, part)));
    }

    [TestMethod]
    public void EveryAcceptedBlockIsWrittenWhenStopRacesWithAudio()
    {
        for (int round = 0; round < 200; round++)
        {
            var files = new MemoryFileSystem();
            using RecordingSessionCore session = Start(Path.GetTempPath(), files);
            long accepted = 0;
            using var running = new ManualResetEventSlim();
            var audio = new Thread(() =>
            {
                var deadline = new Deadline();
                while (!deadline.Expired)
                {
                    if (session.PendingBlocks > 400)
                        continue; // あふれではなく、停止との競合だけを起こす
                    if (!session.TryEnqueueBlock(accepted, Loud))
                        return;
                    accepted++;
                    running.Set();
                }
            }) { IsBackground = true };
            audio.Start();
            Assert.IsTrue(running.Wait(Watchdog));
            RecordingStopReport report = session.Stop(timeout: Watchdog);
            Assert.IsTrue(audio.Join(Watchdog));
            Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
            Assert.AreEqual(accepted, report.Stats!.Value.TotalBlocks);
        }
    }

    private static void AssertIncomplete(RecordingSessionCore session, FaultFileSystem files, string[] expected)
    {
        Assert.AreEqual(0, files.StillOpen, "開いたままのファイル");
        Assert.IsTrue(session.IsWriterFinished);
        CollectionAssert.AreEqual(expected.Order(StringComparer.Ordinal).ToArray(), FileNames(session.SessionDirectory!));
        Assert.IsFalse(RecordingSessionInspector.IsCompleteSession(session.SessionDirectory!));
    }
}
